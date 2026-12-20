// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using C3Gameplay;
using Unity.Collections;
using Unity.Mathematics;

namespace C3World
{
    // Builds replay checkpoints from the feed itself, off the match: it
    // follows every record the recorder kept and writes, at a batch's end,
    // what a client needs to hold that moment's replica. That is every
    // entity's spawn and latest state, each walker's movement keys since its
    // last path and exact pose, every player's resources, the market, the
    // roster, the results and the world view, as a snapshot and a frame at that tick.
    // Combat changes are merged into whole states.
    //
    // It runs on playback's cache worker; the main thread does nothing for a checkpoint.
    internal sealed class C3ReplayCompactor : IDisposable
    {
        private const ulong SnapshotId = 1;
        // A seek presents no further back than this before the checkpoint's
        // tick: a key whose successor is older than that is never sampled.
        private const ulong ReachedKeyTicks = 64;

        private readonly Dictionary<ulong, Replica> replicas = new();
        private readonly Dictionary<uint, byte[]> resources = new();
        private readonly Dictionary<uint, C3StatisticsAccumulator> statistics = new();
        private readonly Dictionary<uint, C3EconomyState> economies = new();
        private readonly Dictionary<int, C3RecordedPlayerView> playerViews = new();
        private readonly Dictionary<C3ReplayRecordKind, byte[]> latest = new();
        // Keys a replica dropped, to hold the next ones: following a battle
        // allocates little.
        private readonly Stack<MovementKey> spareKeys = new();
        private readonly List<float2> path = new();
        // Reused by every checkpoint, so one costs the heap little.
        private readonly List<Replica> spawned = new();
        // Checkpoint scratch only: WriteKeys clears every list before reading
        // replicas again, so releasing a replaced replica's keys is safe.
        private readonly SortedDictionary<ulong, List<(Replica Replica, int Key)>> keysByTick = new();
        private C3WireWriter packet = new(64 * 1024, Allocator.Persistent);
        private byte[] output = new byte[1024 * 1024];
        private int length;
        private ushort ticksPerSecond;
        private ulong tick;
        // The tick the server last stamped a snapshot or frame with.
        private ulong serverTick;

        public ulong Tick => tick;

        // An editor replay keeps each Play's join on the tick the Play began,
        // which the server's own snapshot ticks may pass: a checkpoint's
        // snapshot and frames take the server's tick, which the replica's
        // clock and keys run on.
        internal bool ServerClock { get; set; }

        private ulong Shown => ServerClock ? serverTick : tick;

        // Follows one feed batch, the first `count` bytes of `batch`.
        public void Add(byte[] batch, int count, CancellationToken cancellation = default)
        {
            C3ReplayFeedCursor records = new(batch, count);
            while (records.MoveNext())
            {
                cancellation.ThrowIfCancellationRequested();
                tick = records.Tick;
                Apply(records.Kind, records.Payload);
            }
        }

        // The checkpoint at the last record followed, in the feed's batch
        // format; valid until the next.
        public ReadOnlySpan<byte> Checkpoint()
        {
            length = 0;
            C3ReplayFeed.WriteVarUInt(ref output, ref length, tick);
            foreach (byte[] tagged in latest.Values) Write(KindOf(tagged), tagged.AsSpan(1));
            spawned.Clear();
            spawned.AddRange(replicas.Values);
            int batchCount = (spawned.Count + C3ReplicationProtocol.MaximumRecordsPerBatch - 1) /
                C3ReplicationProtocol.MaximumRecordsPerBatch;
            packet.Clear();
            new C3SnapshotBeginHeader
            {
                SnapshotId = SnapshotId, Tick = Shown, TicksPerSecond = ticksPerSecond, Entities = (uint)spawned.Count,
                Batches = (uint)batchCount
            }.Marshal(ref packet);
            Write(C3ReplayRecordKind.EntitySnapshotBegin, packet.AsSpan());
            for (int batchIndex = 0; batchIndex < batchCount; batchIndex++)
            {
                int first = batchIndex * C3ReplicationProtocol.MaximumRecordsPerBatch;
                int count = Math.Min(C3ReplicationProtocol.MaximumRecordsPerBatch, spawned.Count - first);
                packet.Clear();
                new C3SnapshotBatchHeader
                {
                    SnapshotId = SnapshotId, BatchIndex = (uint)batchIndex, Records = (uint)count
                }.Marshal(ref packet);
                for (int index = first; index < first + count; index++) spawned[index].WriteSpawn(ref packet);
                Write(C3ReplayRecordKind.EntitySnapshotBatch, packet.AsSpan());
            }

            packet.Clear();
            new C3SnapshotEndHeader { SnapshotId = SnapshotId }.Marshal(ref packet);
            Write(C3ReplayRecordKind.EntitySnapshotEnd, packet.AsSpan());
            WriteFrames();
            WriteKeys();
            foreach (C3EconomyState economy in economies.Values)
            {
                packet.Clear();
                economy.Marshal(ref packet);
                Write(C3ReplayRecordKind.EconomyState, packet.AsSpan());
            }
            foreach (byte[] payload in resources.Values) Write(C3ReplayRecordKind.ResourceState, payload);
            foreach (C3StatisticsAccumulator accumulated in statistics.Values)
            {
                packet.Clear();
                accumulated.Marshal(ref packet);
                Write(C3ReplayRecordKind.StatisticsState, packet.AsSpan());
            }
            foreach (var player in playerViews)
                foreach (C3PlayerViewSample sample in player.Value.Checkpoint(player.Key))
                {
                    packet.Clear();
                    sample.Marshal(ref packet);
                    Write(C3ReplayRecordKind.RecordedPlayerView, packet.AsSpan());
                }
            return output.AsSpan(0, length);
        }

        public void Dispose() => packet.Dispose();

        private void Apply(C3ReplayRecordKind kind, ReadOnlySpan<byte> payload)
        {
            switch (kind)
            {
                case C3ReplayRecordKind.RecordedPlayerView:
                    C3PlayerViewCodec.Apply(playerViews, payload);
                    return;
                case C3ReplayRecordKind.EntitySnapshotBegin:
                {
                    // A continued match's server starts over with its own
                    // snapshot, as a client's replica resets for it. The
                    // match goes on: its scores and statistics hold until
                    // the server sends its own.
                    foreach (Replica replica in replicas.Values) replica.Release();
                    replicas.Clear();
                    economies.Clear();
                    C3WireReader reader = new(payload);
                    C3SnapshotBeginHeader begin = C3SnapshotBeginHeader.Unmarshal(ref reader);
                    ticksPerSecond = checked((ushort)begin.TicksPerSecond);
                    serverTick = begin.Tick;
                    return;
                }
                case C3ReplayRecordKind.EntitySnapshotBatch:
                {
                    C3WireReader reader = new(payload);
                    uint count = C3SnapshotBatchHeader.Unmarshal(ref reader).Records;
                    for (uint index = 0; index < count; index++) ApplyRecord(payload, ref reader);
                    return;
                }
                case C3ReplayRecordKind.ReplicationFrame:
                {
                    C3WireReader reader = new(payload);
                    C3FrameHeader header = C3FrameHeader.Unmarshal(ref reader);
                    ticksPerSecond = checked((ushort)header.TicksPerSecond);
                    serverTick = Math.Max(serverTick, header.Tick);
                    uint count = header.Records;
                    for (uint index = 0; index < count; index++) ApplyRecord(payload, ref reader);
                    return;
                }
                case C3ReplayRecordKind.MovementFrame:
                    ApplyKeys(payload);
                    return;
                case C3ReplayRecordKind.EconomyState:
                {
                    var reader = new C3WireReader(payload);
                    C3EconomyState state = C3EconomyState.Unmarshal(ref reader);
                    reader.EnsureComplete();
                    economies[state.Slot] = C3EconomyStateCodec.Merge(
                        economies.TryGetValue(state.Slot, out C3EconomyState held) ? held : null, state);
                    return;
                }
                case C3ReplayRecordKind.ResourceState:
                {
                    uint slot = new C3WireReader(payload).ReadVarUInt32();
                    resources.TryGetValue(slot, out byte[]? held);
                    resources[slot] = Overwrite(held, payload);
                    return;
                }
                case C3ReplayRecordKind.StatisticsState:
                {
                    uint slot = new C3WireReader(payload).ReadVarUInt32();
                    if (!statistics.TryGetValue(slot, out C3StatisticsAccumulator held))
                        statistics.Add(slot, held = new C3StatisticsAccumulator());
                    held.Apply(payload);
                    return;
                }
                case C3ReplayRecordKind.MarketRates:
                case C3ReplayRecordKind.Diplomacy:
                case C3ReplayRecordKind.PlayerScores:
                case C3ReplayRecordKind.MatchRosterChanged:
                case C3ReplayRecordKind.MatchResults:
                case C3ReplayRecordKind.WorldView:
                    latest[kind] = Tagged(kind, payload);
                    return;
            }
        }

        // A spawn is read whole; any other record only as far as its entity
        // and what the compactor keeps of it, without allocating, in the
        // layout C3ReplicaStateRecord.Unmarshal reads.
        private void ApplyRecord(ReadOnlySpan<byte> payload, ref C3WireReader reader)
        {
            int start = reader.Offset;
            C3ReplicaStateRecordKind kind = (C3ReplicaStateRecordKind)payload[start];
            if (kind is C3ReplicaStateRecordKind.Spawn or C3ReplicaStateRecordKind.ProjectileSpawn)
            {
                C3ReplicaStateRecord record = C3ReplicaStateRecord.Unmarshal(ref reader);
                if (replicas.Count == C3ReplicationProtocol.MaximumSnapshotEntities && !replicas.ContainsKey(record.EntityId))
                    throw new C3WireFormatException("The replay checkpoint has too many replicas.");
                if (replicas.TryGetValue(record.EntityId, out Replica previous)) previous.Release();
                replicas[record.EntityId] = new Replica(payload.Slice(start, reader.Offset - start).ToArray(), record,
                    spareKeys);
                return;
            }

            reader.ReadByte();
            ulong entityId = reader.ReadVarUInt64();
            C3ReplicatedCombatState combat = default;
            C3CombatFields fields = default;
            bool queue = false;
            switch (kind)
            {
                case C3ReplicaStateRecordKind.Despawn:
                case C3ReplicaStateRecordKind.LeaveInterest:
                    if (replicas.Remove(entityId, out Replica gone)) gone.Release();
                    return;
                case C3ReplicaStateRecordKind.CombatStateRemoved:
                    break;
                case C3ReplicaStateRecordKind.UnitActivity:
                    C3ReplicatedUnitActivityStep.Unmarshal(ref reader);
                    break;
                case C3ReplicaStateRecordKind.UnitCargo:
                    C3ReplicatedUnitCargoStep.Unmarshal(ref reader);
                    break;
                case C3ReplicaStateRecordKind.NavigationObstacle:
                    C3ReplicatedNavigationObstacleState.Unmarshal(ref reader);
                    break;
                case C3ReplicaStateRecordKind.CombatState:
                    combat = C3ReplicatedCombatState.Unmarshal(ref reader, out fields);
                    break;
                case C3ReplicaStateRecordKind.ProjectileState:
                    C3ReplicatedProjectileState.Unmarshal(ref reader);
                    break;
                case C3ReplicaStateRecordKind.ConstructionState:
                    queue = C3ReplicatedConstructionState.Unmarshal(ref reader).ProductionMode ==
                        C3ReplicatedProductionMode.Queue;
                    break;
                case C3ReplicaStateRecordKind.SurfaceResourceState:
                    C3ReplicatedSurfaceResourceState.Unmarshal(ref reader);
                    break;
                case C3ReplicaStateRecordKind.FieldGrowthState:
                    C3ReplicatedFieldGrowthState.Unmarshal(ref reader);
                    break;
                case C3ReplicaStateRecordKind.Ownership:
                    C3ReplicatedOwnershipState.Unmarshal(ref reader);
                    break;
                default:
                    throw new C3WireFormatException("The replica state record kind is unknown.");
            }

            if (replicas.TryGetValue(entityId, out Replica replica))
            {
                replica.Apply(kind, payload.Slice(start, reader.Offset - start), combat, fields, queue,
                    ticksPerSecond);
            }
        }

        // The bytes in the held array when they fit its length, else in a
        // new one.
        private static byte[] Overwrite(byte[]? held, ReadOnlySpan<byte> bytes)
        {
            if (held == null || held.Length != bytes.Length) held = new byte[bytes.Length];
            bytes.CopyTo(held);
            return held;
        }

        private void ApplyKeys(ReadOnlySpan<byte> payload)
        {
            C3WireReader reader = new(payload);
            C3FrameHeader header = C3FrameHeader.Unmarshal(ref reader);
            (ulong frameTick, uint count) = (header.Tick, header.Records);
            serverTick = Math.Max(serverTick, frameTick);
            for (uint index = 0; index < count; index++)
            {
                ulong entityId = reader.ReadVarUInt64();
                int start = reader.Offset;
                path.Clear();
                C3MovementKey key = C3MovementKey.Unmarshal(ref reader, frameTick, path);
                if (replicas.TryGetValue(entityId, out Replica replica))
                {
                    replica.AddKey(key, path, payload.Slice(start, reader.Offset - start));
                }
            }
        }

        // Every replica's tracks, as frames at the checkpoint's tick.
        private void WriteFrames()
        {
            int records = 0;
            foreach (Replica replica in spawned) records += replica.TrackCount;
            int batchCount = Math.Max(1, (records + C3ReplicationProtocol.MaximumRecordsPerBatch - 1) /
                C3ReplicationProtocol.MaximumRecordsPerBatch);
            int batchIndex = 0;
            int inBatch = 0;
            foreach (Replica replica in spawned)
            {
                for (int track = 0; track < replica.TrackCount; track++)
                {
                    if (inBatch == 0) BeginFrame(batchIndex, batchCount, records);
                    replica.WriteTrack(ref packet, track);
                    if (++inBatch == C3ReplicationProtocol.MaximumRecordsPerBatch)
                    {
                        Write(C3ReplayRecordKind.ReplicationFrame, packet.AsSpan());
                        batchIndex++;
                        inBatch = 0;
                    }
                }
            }

            // A checkpoint without tracks still has its frame: the replica's
            // clock starts at it.
            if (records == 0) BeginFrame(0, 1, 0);
            if (inBatch != 0 || records == 0) Write(C3ReplayRecordKind.ReplicationFrame, packet.AsSpan());
        }

        private void BeginFrame(int batchIndex, int batchCount, int records)
        {
            packet.Clear();
            new C3FrameHeader
            {
                Tick = Shown, TicksPerSecond = ticksPerSecond, BatchIndex = (uint)batchIndex, BatchCount = (uint)batchCount,
                Records = (uint)Math.Min(C3ReplicationProtocol.MaximumRecordsPerBatch,
                    records - batchIndex * C3ReplicationProtocol.MaximumRecordsPerBatch)
            }.Marshal(ref packet);
        }

        // Keys go in frames at the ticks they were sent at, oldest first:
        // a key without a pose of its own takes the tick of its frame.
        private void WriteKeys()
        {
            foreach (List<(Replica, int)> keys in keysByTick.Values) keys.Clear();
            foreach (Replica replica in spawned)
            {
                for (int key = 0; key < replica.KeyCount; key++)
                {
                    ulong keyTick = replica.KeyTick(key);
                    if (!keysByTick.TryGetValue(keyTick, out List<(Replica, int)> keys))
                    {
                        keysByTick.Add(keyTick, keys = new List<(Replica, int)>());
                    }

                    keys.Add((replica, key));
                }
            }

            List<ulong>? unused = null;
            foreach ((ulong keyTick, List<(Replica Replica, int Key)> keys) in keysByTick)
            {
                if (keys.Count == 0)
                {
                    (unused ??= new List<ulong>()).Add(keyTick);
                    continue;
                }

                int batchCount = (keys.Count + C3ReplicationProtocol.MaximumMovementKeysPerBatch - 1) /
                    C3ReplicationProtocol.MaximumMovementKeysPerBatch;
                for (int batchIndex = 0; batchIndex < batchCount; batchIndex++)
                {
                    int first = batchIndex * C3ReplicationProtocol.MaximumMovementKeysPerBatch;
                    int count = Math.Min(C3ReplicationProtocol.MaximumMovementKeysPerBatch, keys.Count - first);
                    packet.Clear();
                    new C3FrameHeader
                    {
                        Tick = keyTick, TicksPerSecond = ticksPerSecond, BatchIndex = (uint)batchIndex,
                        BatchCount = (uint)batchCount, Records = (uint)count
                    }.Marshal(ref packet);
                    for (int index = first; index < first + count; index++)
                    {
                        packet.WriteVarUInt64(keys[index].Replica.EntityId);
                        keys[index].Replica.WriteKey(ref packet, keys[index].Key);
                    }

                    Write(C3ReplayRecordKind.MovementFrame, packet.AsSpan());
                }
            }

            if (unused != null) foreach (ulong keyTick in unused) keysByTick.Remove(keyTick);
        }

        private void Write(C3ReplayRecordKind kind, ReadOnlySpan<byte> payload)
        {
            if (payload.Length > C3MatchDatabase.MaximumBlobBytes - length - 16)
                throw new InvalidDataException("The rebuilt replay checkpoint exceeds its size limit.");
            C3ReplayFeed.WriteRecord(ref output, ref length, 0, kind, payload);
        }

        // A kept payload carries its kind in front.
        private static byte[] Tagged(C3ReplayRecordKind kind, ReadOnlySpan<byte> payload)
        {
            byte[] tagged = new byte[payload.Length + 1];
            tagged[0] = (byte)kind;
            payload.CopyTo(tagged.AsSpan(1));
            return tagged;
        }

        private static C3ReplayRecordKind KindOf(byte[] tagged) => (C3ReplayRecordKind)tagged[0];

        // A kept key, refilled in place when a replica drops it and another
        // takes it.
        private sealed class MovementKey
        {
            private float2[] pathPoints = Array.Empty<float2>();
            private int pathLength = -1;
            private byte[] bytes = Array.Empty<byte>();
            private int byteLength;

            // As the client holds it: with the height and speeds it inherits.
            public C3MovementKey Key { get; private set; }
            public bool HasPath => pathLength >= 0;
            public ReadOnlySpan<float2> Path => pathPoints.AsSpan(0, Math.Max(0, pathLength));
            public float2[] PathArray => pathPoints;
            public int PathLength => pathLength;
            public ReadOnlySpan<byte> Bytes => bytes.AsSpan(0, byteLength);

            public void Fill(C3MovementKey key, List<float2>? path, ReadOnlySpan<byte> sent)
            {
                Key = key;
                pathLength = path?.Count ?? -1;
                if (path != null)
                {
                    if (pathPoints.Length < path.Count) pathPoints = new float2[path.Count];
                    path.CopyTo(pathPoints);
                }

                if (bytes.Length < sent.Length) bytes = new byte[sent.Length];
                sent.CopyTo(bytes);
                byteLength = sent.Length;
            }
        }

        private sealed class Replica
        {
            private readonly Dictionary<C3ReplicaStateRecordKind, byte[]> tracks = new();
            // A queue's last whole state, which progress-only changes keep,
            // and whether the latest construction state is that one.
            private byte[]? productionQueue;
            private bool constructionIsQueue;
            private readonly Stack<MovementKey> spareKeys;
            private C3ReplicatedCombatState? combat;
            private readonly List<MovementKey> keys = new();
            // What a key without a pose or speeds of its own takes from the
            // key before the first kept one.
            private C3MovementKey inherited;
            private readonly C3ReplicatedUnitMovement? movement;
            // Where the walker died: its key then, walked to its death tick.
            private C3MovementState? corpse;

            public Replica(byte[] spawn, C3ReplicaStateRecord record, Stack<MovementKey> spareKeys)
            {
                this.spareKeys = spareKeys;
                Spawn = spawn;
                EntityId = record.EntityId;
                if (record.HasCombat) combat = record.Combat;
                movement = record.Movement;
                if (movement != null) inherited = movement.Key;
            }

            public byte[] Spawn { get; }
            public ulong EntityId { get; }

            // The spawn at the walker's pose, as a joiner's would be at its
            // current pose: a replica that never samples its keys, a corpse,
            // stays at its spawn's pose. A corpse lies where it died; a
            // walker takes its last key's pose, which its keys then move.
            public void WriteSpawn(ref C3WireWriter writer)
            {
                bool dead = combat is { LifeKind: C3LifeKind.Corpse };
                C3MovementState pose;
                if (dead && corpse is { } died)
                {
                    pose = died;
                }
                else if (!dead && keys.Count != 0)
                {
                    pose = keys[^1].Key.State;
                }
                else
                {
                    writer.WriteBytes(Spawn);
                    return;
                }

                C3WireReader reader = new(Spawn);
                C3ReplicaStateRecord record = C3ReplicaStateRecord.Unmarshal(ref reader);
                C3ReplicatedEntityBaseline baseline = record.Baseline;
                baseline.Position = pose.Position;
                baseline.Rotation = pose.Rotation;
                C3ReplicaStateRecord.Spawn(baseline, record.Activity, record.HasActivity, record.Combat,
                    record.HasCombat, record.Construction, record.HasConstruction, record.Cargo,
                    record.HasCargoTrack, record.Movement).Marshal(ref writer);
            }

            // Tracks in the order they go: a queue's whole state before a
            // later progress-only one, then the merged combat state.
            public int TrackCount =>
                tracks.Count + (QueueBeforeConstruction ? 1 : 0) + (combat != null ? 1 : 0);

            private bool QueueBeforeConstruction =>
                productionQueue != null && !constructionIsQueue &&
                tracks.ContainsKey(C3ReplicaStateRecordKind.ConstructionState);

            public void WriteTrack(ref C3WireWriter writer, int index)
            {
                foreach ((C3ReplicaStateRecordKind kind, byte[] bytes) in tracks)
                {
                    if (kind == C3ReplicaStateRecordKind.ConstructionState && QueueBeforeConstruction && index-- == 0)
                    {
                        writer.WriteBytes(productionQueue);
                        return;
                    }

                    if (index-- == 0)
                    {
                        writer.WriteBytes(bytes);
                        return;
                    }
                }

                C3ReplicaStateRecord.CombatStateTrack(EntityId, combat!.Value).Marshal(ref writer);
            }

            public int KeyCount => keys.Count;

            public ulong KeyTick(int index) => keys[index].Key.Tick;

            // A kept key as sent, the first with a path made exact, at the
            // height and speeds it had, so it needs none of the keys before it.
            // A later one carries the speeds and the height a dropped key
            // between changed: a key without them takes the kept one's before.
            public void WriteKey(ref C3WireWriter writer, int index)
            {
                MovementKey kept = keys[index];
                const C3MovementKeyFlags whole = C3MovementKeyFlags.Exact | C3MovementKeyFlags.Speeds;
                if (index != 0)
                {
                    C3MovementKey before = keys[index - 1].Key;
                    C3MovementKey restated = kept.Key;
                    if (!restated.Has(C3MovementKeyFlags.Speeds) && (restated.MoveSpeed != before.MoveSpeed ||
                            restated.TurnSpeedRadians != before.TurnSpeedRadians))
                        restated.Flags |= C3MovementKeyFlags.Speeds;
                    if (!restated.Has(C3MovementKeyFlags.Exact) &&
                        restated.State.Position.y != before.State.Position.y)
                        restated.Flags |= C3MovementKeyFlags.Exact;
                    if (restated.Flags == kept.Key.Flags)
                    {
                        writer.WriteBytes(kept.Bytes);
                        return;
                    }

                    restated.Marshal(ref writer, kept.Path);
                    return;
                }

                if (!kept.HasPath || (kept.Key.Flags & whole) == whole)
                {
                    writer.WriteBytes(kept.Bytes);
                    return;
                }

                C3MovementKey exact = kept.Key;
                exact.Flags |= whole;
                exact.Marshal(ref writer, kept.Path);
            }

            public void Apply(C3ReplicaStateRecordKind kind, ReadOnlySpan<byte> bytes,
                in C3ReplicatedCombatState state, C3CombatFields fields, bool queue, ushort ticksPerSecond)
            {
                switch (kind)
                {
                    case C3ReplicaStateRecordKind.CombatState:
                        if (fields != C3CombatFields.All)
                        {
                            // As the client: a change needs the record it lands on.
                            if (combat == null)
                                throw new C3WireFormatException("A combat change has no previous record.");
                            combat = C3ReplicatedCombatState.Merge(combat.Value, state, fields);
                            if (!combat.Value.IsValid)
                                throw new C3WireFormatException("The replicated combat state is invalid.");
                        }
                        else
                        {
                            combat = state;
                        }
                        tracks.Remove(C3ReplicaStateRecordKind.CombatStateRemoved);
                        if (combat.Value.LifeKind != C3LifeKind.Corpse)
                        {
                            corpse = null;
                        }
                        else if (corpse == null && movement != null && ticksPerSecond != 0)
                        {
                            corpse = Walk(combat.Value.DeathTick, 1f / ticksPerSecond);
                        }

                        return;
                    case C3ReplicaStateRecordKind.CombatStateRemoved:
                        combat = null;
                        Store(kind, bytes);
                        return;
                    case C3ReplicaStateRecordKind.ConstructionState:
                        constructionIsQueue = queue;
                        if (queue) productionQueue = Overwrite(productionQueue, bytes);
                        Store(kind, bytes);
                        return;
                    default:
                        Store(kind, bytes);
                        return;
                }
            }

            private void Store(C3ReplicaStateRecordKind kind, ReadOnlySpan<byte> bytes)
            {
                tracks.TryGetValue(kind, out byte[]? held);
                tracks[kind] = Overwrite(held, bytes);
            }

            // Its keys go back for other replicas.
            public void Release()
            {
                foreach (MovementKey key in keys) spareKeys.Push(key);
                keys.Clear();
            }

            // The pose at `until` of the last key before it, walked as the
            // client walks it.
            private C3MovementState Walk(ulong until, float deltaTime)
            {
                int selected = keys.Count - 1;
                while (selected >= 0 && keys[selected].Key.Tick > until) selected--;
                C3MovementKey key = selected >= 0 ? keys[selected].Key : movement!.Key;
                float2[] points = movement!.Path;
                int count = points.Length;
                for (int index = selected; index >= 0; index--)
                {
                    if (keys[index].HasPath)
                    {
                        points = keys[index].PathArray;
                        count = keys[index].PathLength;
                        break;
                    }
                }

                C3UnitLocomotion locomotion = movement.Locomotion;
                locomotion.MoveSpeed = key.MoveSpeed;
                locomotion.TurnSpeedRadians = key.TurnSpeedRadians;
                C3MovementState state = key.State;
                ArrayPath walked = new() { Points = points, Count = count };
                // The feed carries no map, so this walk goes unclamped: a
                // unit that died sliding along terrain since its last key
                // lies past where its replica's clamp held it.
                for (ulong at = key.Tick; at < until && state.Moving; at++)
                {
                    C3MovementEvaluation.Advance(ref state, ref walked, key, locomotion, default, deltaTime);
                }

                return state;
            }

            private struct ArrayPath : IC3UnitPath
            {
                public float2[] Points;
                public int Count;

                public int Length => Count;

                public float2 Waypoint(int index) => Points[index];

                public void SkipVisible(float2 position, ref int cursor)
                {
                }
            }

            // Keys from the last that carried a path on, as the client keeps
            // them: an older key than the last is dropped, one at a tick
            // already held replaces it and walks its path, and one without a
            // pose or speeds takes them from the key before. Until a key
            // carries a path, the spawn's does. Of the keys since, those a
            // seek's view no longer reaches go: a walker that never repaths
            // would otherwise keep every key of the match.
            public void AddKey(C3MovementKey key, List<float2> path, ReadOnlySpan<byte> bytes)
            {
                if (keys.Count != 0 && keys[^1].Key.Tick > key.Tick) return;

                MovementKey? replaced = null;
                if (keys.Count != 0 && keys[^1].Key.Tick == key.Tick)
                {
                    replaced = keys[^1];
                    keys.RemoveAt(keys.Count - 1);
                }

                C3MovementKey before = replaced?.Key ?? (keys.Count != 0 ? keys[^1].Key : inherited);
                if (!key.Has(C3MovementKeyFlags.Exact)) key.State.Position.y = before.State.Position.y;
                if (!key.Has(C3MovementKeyFlags.Speeds))
                {
                    key.MoveSpeed = before.MoveSpeed;
                    key.TurnSpeedRadians = before.TurnSpeedRadians;
                }

                // A catch-up key brings a path and the tick's own key, in the
                // same frame, walks it: the kept key carries that path, or a
                // joiner walks the one before it.
                C3WireWriter restated = default;
                if (!key.Has(C3MovementKeyFlags.NewPath) && replaced is { HasPath: true })
                {
                    path.Clear();
                    foreach (float2 point in replaced.Path) path.Add(point);
                    key.TargetDirection = replaced.Key.TargetDirection;
                    key.Flags |= C3MovementKeyFlags.NewPath | (replaced.Key.Flags &
                        (C3MovementKeyFlags.SquadCell | C3MovementKeyFlags.NoTargetDirection));
                    // The recorder compacts on its own thread, which takes
                    // no Temp memory.
                    restated = new C3WireWriter(256, Allocator.Persistent);
                    key.Marshal(ref restated, replaced.Path);
                    bytes = restated.AsSpan();
                }

                if (replaced != null) spareKeys.Push(replaced);
                bool newPath = key.Has(C3MovementKeyFlags.NewPath);
                MovementKey kept = spareKeys.Count != 0 ? spareKeys.Pop() : new MovementKey();
                kept.Fill(key, newPath ? path : null, bytes);
                restated.Dispose();
                keys.Add(kept);
                if (newPath && keys.Count > 1)
                {
                    inherited = keys[^2].Key;
                    for (int index = 0; index < keys.Count - 1; index++) spareKeys.Push(keys[index]);
                    keys.RemoveRange(0, keys.Count - 1);
                }

                while (keys.Count > 2 && keys[2].Key.Tick + ReachedKeyTicks <= key.Tick)
                {
                    spareKeys.Push(keys[1]);
                    keys.RemoveAt(1);
                }
            }
        }
    }
}
