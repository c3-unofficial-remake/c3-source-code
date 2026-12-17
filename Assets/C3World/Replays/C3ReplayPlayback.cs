// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Net;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Entities;
using C3Replication;

namespace C3World
{
    // Plays a replay archive into a client world: what the recording
    // spectator received, in order, each packet once the playback reaches
    // the server tick after the one it was sent at. The client replicates
    // it as from a live server; nothing simulates.
    //
    // The viewer watches through one player's eyes, or sees everything: the
    // client draws that player's fog and resources. The recorder's own
    // reveal never reaches it.
    //
    // Seeking reads, on a worker, the last replay checkpoint before the
    // target (or the recording's start) and the batches after it up to the
    // target. Once they are in, it resets the replica and delivers them,
    // without their past events and chat; the replica keeps the entities
    // the target still holds (C3ClientReplicaStateApplier.Retire).
    //
    // A continued match's replay goes on from its own server's first
    // snapshot: the replica resets there as for a seek.
    internal sealed class C3ReplayPlayback : IDisposable
    {
        internal C3ReplayRecorderPart Recorder { get; private set; } = new();
        private bool ownsRecorder;
        private readonly C3MatchContainerReader? archive;
        private readonly C3SpectatorStreamClient? stream;
        private readonly List<string> batches;
        private readonly byte[] bootstrap;
        // The wire layouts the recording was written in, when not this build's.
        private readonly C3WireOlderLayouts? older;
        private readonly List<ulong> batchBases = new();
        // By tick: the tick each checkpoint's replica is complete at.
        // NextBatch: the batch after it in the archive, where the feed goes
        // on. A save while paused can start that batch at the checkpoint's
        // own tick, so ticks alone cannot tell.
        private readonly List<(ulong Tick, string Name, int NextBatch)> checkpoints = new();
        internal C3ReplayCheckpointCache? CheckpointCache { get; }
        // Every player's latest resources, by slot.
        private readonly Dictionary<uint, byte[]> resources = new();
        private readonly Dictionary<uint, C3StatisticsAccumulator> statistics = new();
        // The match's latest scores, and whether a mid-feed snapshot's end
        // shows them and the statistics again.
        private byte[]? scores;
        private bool carryingMatch;
        private readonly Dictionary<int, C3RecordedPlayerView> playerViews = new();
        public IReadOnlyDictionary<int, C3RecordedPlayerView> PlayerViews => playerViews;
        private int nextBatch;
        // The batch at prefetchedIndex, inflated on a worker while the one
        // before plays: a big battle's batch is tens of MB.
        private Task<byte[]>? prefetched;
        private int prefetchedIndex = -1;
        // Batches a seek read ahead, from nextBatch on.
        private readonly Queue<byte[]> preread = new();
        // Every read on a worker, so Dispose waits for them.
        private readonly List<Task> reads = new();
        private PendingSeek? seeking;
        private PendingStreamSeek? streamSeeking;
        private byte[]? initialCheckpoint;
        private ulong initialCheckpointTick;
        private ulong highestStreamTick;
        private C3ReplayFeedCursor cursor;
        private bool hasRecord;
        private C3NetworkTransportSystem? transport;
        // The replica has a snapshot since its last reset: another one is a
        // continued match's server starting over.
        private bool snapshotDelivered;
        private volatile bool disposed;

        private C3ReplayPlayback(C3MatchContainerReader archive, string working, int checkpointSeconds,
            IReadOnlyList<C3WireLegacy>? legacies)
        {
            this.archive = archive;
            Meta = C3ReplayFeed.ReadMeta(archive, out batches);
            bootstrap = archive.Read(C3ReplayFeed.BootstrapEntry);
            older = C3ReplayFeed.OlderLayouts(archive, legacies);
            Minimap = new C3ReplayMinimapSamples(archive, older);
            foreach (string batch in batches)
            {
                if (!C3ReplayFeed.TryBatchTick(batch, out ulong baseTick))
                {
                    throw new InvalidDataException($"The replay batch {batch} has no tick.");
                }

                batchBases.Add(baseTick);
            }

            foreach (var checkpoint in archive.Checkpoints)
                checkpoints.Add((checkpoint.Tick, checkpoint.Name, checkpoint.ResumeSequence));

            checkpoints.Sort((left, right) => left.Tick.CompareTo(right.Tick));
            preread.Enqueue(Read(batches[0]));
            CheckpointCache = C3ReplayCheckpointCache.Start(archive, batches, TicksPerSecond, checkpointSeconds,
                checkpoints.Count == 0 ? null : (checkpoints[^1].Name, checkpoints[^1].Tick, checkpoints[^1].NextBatch),
                working, older, ServerClock);
        }

        // An editor replay keeps each Play's join on the tick the Play began,
        // which the server's own snapshot ticks may pass (C3EditorReplay).
        private bool ServerClock => Meta.kind == C3EditorReplay.Kind;

        // Whether a seek to target folds a record of this tick in. An editor
        // replay's records of one tick are one change, a server it swapped
        // in whole among them: a seek there shows the change done.
        private bool Before(ulong record, ulong target) => ServerClock ? record <= target : record < target;

        // The terrain the client shows: the world's, then each map snapshot's
        // the playhead passed (C3SnapshotKind.Map). Null until the first.
        private C3ReplayTerrain? terrain;
        private WorldTerrainBlueprint? worldTerrain;
        private ulong[]? mapTicks;
        // The map snapshots shown so far.
        private int mapsShown;

        // The ticks of the file's terrain snapshots, in order.
        private ulong[] MapTicks => mapTicks ??= archive == null ? Array.Empty<ulong>() : archive.TerrainTicks.ToArray();

        // The feed's snapshots already place their replicas on this terrain.
        // Only the changed region is applied, without moving those poses.
        // False while the worker is still reading the terrain ahead.
        private bool ShowMaps(C3NetworkTransportSystem client, ulong through)
        {
            if (MapTicks.Length == 0) return true;
            int last = mapsShown;
            while (last < MapTicks.Length && MapTicks[last] <= through) last++;
            if (last == mapsShown)
            {
                if (mapRead == null && mapsShown < MapTicks.Length) ReadMap(mapsShown);
                return true;
            }
            Task<WorldTerrainBlueprint?> read = ReadMap(last - 1);
            if (!read.IsCompleted) return false;
            mapsShown = last;
            if (read.GetAwaiter().GetResult() is { } now) Show(client, now);
            if (mapsShown < MapTicks.Length) ReadMap(mapsShown);
            return true;
        }

        // The map snapshots up to a tick show at once, under replicas whose
        // poses already stand on them.
        private void ShowMapsUnder(C3NetworkTransportSystem client, ulong through)
        {
            int last = mapsShown;
            while (last < MapTicks.Length && MapTicks[last] <= through) last++;
            if (last == mapsShown) return;
            mapsShown = last;
            if (ReadMap(last - 1).GetAwaiter().GetResult() is { } now) Show(client, now);
        }

        private (int Index, Task<WorldTerrainBlueprint?> Read)? mapRead;

        // The map snapshot's terrain at an index, read on a worker.
        private Task<WorldTerrainBlueprint?> ReadMap(int index)
        {
            if (mapRead is { } pending && pending.Index == index) return pending.Read;
            ulong tick = MapTicks[index];
            C3MatchContainerReader file = archive!;
            Task<WorldTerrainBlueprint?> read = Task.Run(() => disposed ? null : file.Terrain(tick));
            reads.RemoveAll(done => done.IsCompleted);
            reads.Add(read);
            mapRead = (index, read);
            return read;
        }

        private void Show(C3NetworkTransportSystem client, WorldTerrainBlueprint now)
        {
            if (terrain == null)
            {
                if (WorldTerrain is not { } world) return;
                terrain = C3ReplayTerrain.From(world);
            }
            if (terrain.Take(now) && terrain.Changes() is { } region)
                C3TerrainPatchQueue.Of(client.World.EntityManager).Pending.Enqueue(region.At(0, shiftsGround: false));
        }

        // The replay's world's terrain, decoded once.
        internal WorldTerrainBlueprint? WorldTerrain => archive == null ? null : worldTerrain ??= C3MatchWorldCodec.DecodeTerrain(archive);

        private C3ReplayPlayback(C3SpectatorStreamClient stream, byte[] bootstrap, C3SpectatorChunk? checkpoint,
            IReadOnlyList<C3SpectatorChunk> initialBatches)
        {
            this.stream = stream;
            batches = new List<string>();
            Meta = stream.Meta!.Clone();
            this.bootstrap = bootstrap;
            if (checkpoint is { } cp)
            {
                initialCheckpoint = cp.Payload;
                initialCheckpointTick = cp.Tick;
                highestStreamTick = Math.Max(highestStreamTick, cp.Tick);
            }
            foreach (C3SpectatorChunk batch in initialBatches)
            {
                preread.Enqueue(batch.Payload);
                highestStreamTick = Math.Max(highestStreamTick, batch.Tick);
            }
            stream.SeekRejected += OnStreamSeekRejected;
        }

        public static C3ReplayPlayback OpenStream(C3SpectatorStreamClient stream, byte[] bootstrap,
            C3SpectatorChunk? checkpoint, IReadOnlyList<C3SpectatorChunk> initialBatches) =>
            new(stream, bootstrap, checkpoint, initialBatches);

        public bool IsLiveStream => stream != null;
        public uint DelaySeconds => stream?.DelaySeconds ?? 0;
        internal C3SpectatorStreamClient? Stream => stream;

        // The ticks the checkpoints complete their replicas at, in order.
        public IReadOnlyList<ulong> CheckpointTicks => stream != null
            ? stream.CheckpointTicks
            : checkpoints.Select(checkpoint => checkpoint.Tick)
                .Concat(CheckpointCache!.Ticks).Distinct().OrderBy(tick => tick).ToArray();

        public C3MatchMeta Meta { get; }
        internal C3ReplayMinimapSamples? Minimap { get; }

        internal Task<C3ReplayMinimapSamples.Sample> ReadMinimap(C3ReplayMinimapSamples.Key key, bool background)
        {
            if (disposed) throw new ObjectDisposedException(nameof(C3ReplayPlayback));
            if (Minimap == null) return Task.FromResult(default(C3ReplayMinimapSamples.Sample));
            reads.RemoveAll(read => read.IsCompleted);
            var read = Task.Run(() => Minimap.Read(key, background));
            reads.Add(read);
            return read;
        }

        // The recording was never finished: its server crashed or still runs.
        public bool Unfinished => archive?.Unfinished ?? true;

        public ushort TicksPerSecond => stream != null ? stream.TicksPerSecond : (ushort)Meta.ticksPerSecond;

        // The feed's last server tick.
        public ulong EndTick => stream != null
            ? Math.Max(stream.AllowedTick, highestStreamTick)
            : (ulong)Math.Round(Meta.gameSeconds * TicksPerSecond);

        // Every record has been delivered.
        public bool Finished => stream != null
            ? (stream.MatchEnded || stream.Failure != null) && !hasRecord && preread.Count == 0
            : !hasRecord && nextBatch == batches.Count;

        // Caught up to the live delayed edge and waiting for the next server chunk.
        public bool WaitingForStream => stream != null && !Finished && !hasRecord && preread.Count == 0;

        // The player whose eyes the viewer watches through; invalid sees all.
        public PlayerSlotId Watched { get; private set; }

        // legacies: the wire types' older ids a test reads through
        // (C3WireTypes.Legacies); migrations: a test's ladder (C3MatchDatabase);
        // working: where checkpoints spill (C3UserData.Working).
        public static C3ReplayPlayback Open(string path, string working, int checkpointSeconds = C3ReplayFeed.CheckpointSeconds,
            IReadOnlyList<C3WireLegacy>? legacies = null, IReadOnlyList<string>? migrations = null,
            C3ReplayRecorderPart? recorder = null)
        {
            bool owns = recorder == null;
            C3MatchContainerReader? archive = null;
            try
            {
                archive = C3MatchContainerReader.Open(path, migrations: migrations);
                byte[]? data = recorder?.Data ?? (archive.Contains(C3ReplayRecorderPart.Entry) ? archive.Read(C3ReplayRecorderPart.Entry) : null);
                recorder ??= C3ReplayRecorderPart.Open(path, archive.Meta, data, migrations);
                recorder.Data ??= data;
                return new C3ReplayPlayback(archive, working, checkpointSeconds, legacies) { Recorder = recorder, ownsRecorder = owns };
            }
            catch
            {
                archive?.Dispose();
                if (owns) recorder?.Dispose();
                throw;
            }
        }

        // Makes the transport's server this recording and sends it the
        // replica bootstrap, as a server sends a joiner.
        // terrain: the replay's world terrain, which its bootstrap leaves out;
        // without it, decoded from the file here.
        public void Attach(C3NetworkTransportSystem client, WorldTerrainBlueprint? terrain = null)
        {
            if (transport != null)
            {
                throw new InvalidOperationException("The playback already has a client.");
            }

            transport = client;
            client.ConnectPlayback();
            Watch(default);
            byte[] packed = C3Lz4.Pack(C3ReplicaBootstrap.WithTerrain(bootstrap,
                () => terrain ?? C3MatchWorldCodec.DecodeTerrain(archive!)));
            new C3TransferSender(1, C3TransferKind.ReplicaBootstrap, new MemoryStream(packed, writable: false),
                packed.Length, (message, length) =>
                {
                    client.DeliverRecordedTransfer(message, length);
                    return true;
                }).Update();
        }

        // A client that has its bootstrap and world already plays the
        // recording in place of its server (C3InPlaceReplay).
        internal void AttachInPlace(C3NetworkTransportSystem client)
        {
            if (transport != null) throw new InvalidOperationException("The playback already has a client.");
            transport = client;
            client.StartInPlacePlayback();
            Watch(default);
        }

        // Delivers the initial snapshot and what came before it; returns the
        // tick playback continues from.
        public ulong DeliverInitial() => DeliverInitial(past: false);

        // Delivers every record sent at a server tick before this one.
        public void DeliverUntil(ulong tick) => DeliverUntil(tick, past: false);

        public void PollStream()
        {
            if (stream == null) return;
            stream.Update();
            while (stream.TryTakeEndCountdown(out byte[] countdown))
                transport?.DeliverRecorded(C3NetworkPacketKind.MatchEndsIn, countdown);
            while (stream.TryTakeChunk(out C3SpectatorChunk chunk))
            {
                if (chunk.Kind == C3SpectatorChunkKind.Bootstrap) continue;
                highestStreamTick = Math.Max(highestStreamTick, chunk.Tick);
                if (streamSeeking is { } pending && chunk.RequestId == pending.RequestId)
                {
                    if (chunk.Kind == C3SpectatorChunkKind.Checkpoint)
                    {
                        pending.Checkpoint = chunk.Payload;
                        pending.HasSnapshot = true;
                        pending.HighestTick = Math.Max(pending.HighestTick, chunk.Tick);
                    }
                    else if (chunk.Kind == C3SpectatorChunkKind.Batch)
                    {
                        pending.Batches.Add(chunk.Payload);
                        pending.HighestTick = Math.Max(pending.HighestTick, chunk.Tick);
                        if (!pending.HasSnapshot && ContainsSnapshotEnd(chunk.Payload)) pending.HasSnapshot = true;
                    }
                    pending.LastChunkAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    continue;
                }

                if (chunk.Kind == C3SpectatorChunkKind.Batch)
                {
                    preread.Enqueue(chunk.Payload);
                }
            }
        }

        private static bool ContainsSnapshotEnd(byte[] batch)
        {
            C3ReplayFeedCursor records = new(batch);
            while (records.MoveNext())
                if (records.Kind == C3ReplayRecordKind.EntitySnapshotEnd) return true;
            return false;
        }

        private void OnStreamSeekRejected(uint requestId, ulong allowedTick)
        {
            if (streamSeeking is { } pending && pending.RequestId == requestId)
                pending.RejectedAllowedTick = allowedTick;
        }

        // Starts rebuilding the replica at a tick: CompleteSeek finishes it
        // once the reads are in, and playback continues from there.
        public void Seek(ulong tick)
        {
            if (stream != null)
            {
                uint requestId = stream.RequestStream(tick, includeBootstrap: false);
                streamSeeking = new PendingStreamSeek(requestId, tick);
                return;
            }
            // The records are walked here too, so a corrupt one fails the
            // seek before the replica is touched.
            Task<(byte[]? Checkpoint, int FirstBatch, List<byte[]> Batches)> read = Task.Run(async () =>
            {
                // A playback disposed meanwhile reads nothing more.
                if (disposed) throw new OperationCanceledException();
                // A stored checkpoint serves at once; the cache's own, closer
                // ones once it has followed the feed that far.
                ulong included = ServerClock || tick == 0 ? tick : tick - 1;
                int checkpoint = checkpoints.FindLastIndex(each => each.Tick <= included);
                if (checkpoint >= 0 && CheckpointCache!.Ready(included) > checkpoints[checkpoint].Tick) checkpoint = -1;
                string? checkpointName = checkpoint < 0 ? null : checkpoints[checkpoint].Name;
                Task<byte[]?> stored = Task.FromResult<byte[]?>(null);
                byte[]? checkpointBytes = null;
                int first;
                if (checkpointName != null) first = checkpoints[checkpoint].NextBatch;
                else (checkpointBytes, first) = await CheckpointCache!.Read(included).ConfigureAwait(false);
                List<string> needed = new();
                for (int index = first; index < batches.Count && (index == first || Before(batchBases[index - 1], tick)); index++) needed.Add(batches[index]);
                archive!.ValidateDecodeBudget(checkpointName == null ? needed : new[] { checkpointName }.Concat(needed),
                    checkpointName == null ? checkpointBytes?.LongLength ?? 0 : 0);
                // The checkpoint and the tail usually sit in different value
                // blocks: decode them side by side.
                if (disposed) throw new OperationCanceledException();
                if (checkpointName != null) stored = Task.Run<byte[]?>(() => Walked(Read(checkpointName)));
                Task<List<byte[]>> tailRead = Task.Run(() =>
                    archive.ReadBatches(needed).ConvertAll(batch => Walked(C3ReplayFeed.Current(batch, older))));
                await Task.WhenAll(stored, tailRead).ConfigureAwait(false);
                checkpointBytes ??= stored.Result;
                List<byte[]> tail = tailRead.Result;
                using var compactor = new C3ReplayCompactor { ServerClock = ServerClock };
                bool initialComplete = checkpointBytes != null;
                if (checkpointBytes != null) compactor.Add(checkpointBytes, checkpointBytes.Length);
                foreach (byte[] batch in tail)
                {
                    var records = new C3ReplayFeedCursor(batch);
                    int through = 0;
                    while (records.MoveNext() && Before(records.Tick, tick))
                    {
                        if (records.Kind == C3ReplayRecordKind.EntitySnapshotEnd) initialComplete = true;
                        ((ReadOnlySpan<byte>)batch).Overlaps(records.Payload, out int offset);
                        through = offset + records.Payload.Length;
                    }
                    if (through != 0) compactor.Add(batch, through);
                }
                return (initialComplete ? compactor.Checkpoint().ToArray() : null, first, tail);
            });
            reads.Add(read);
            prefetched = null;
            prefetchedIndex = -1;
            seeking = new PendingSeek(tick, read);
            // The terrain the seek shows, read beside the feed.
            seekMaps = MapTicks.Length == 0 ? 0 : Array.FindLastIndex(MapTicks, at => Before(at, tick)) + 1;
            seekTerrain = seekMaps == 0 ? null : ReadMap(seekMaps - 1);
        }

        private int seekMaps;
        private Task<WorldTerrainBlueprint?>? seekTerrain;

        public bool Seeking => seeking != null || streamSeeking != null;

        // Progress of the expensive checkpoint prefix, not replica drawing.
        // Stored checkpoints need no prefix rebuild.
        public double? SeekCheckpointProgress => seeking is { } pending && CheckpointCache != null &&
            !checkpoints.Any(checkpoint => checkpoint.Tick <= pending.Target)
                ? Math.Min(1d, CheckpointCache.FollowedTick / (double)Math.Max(1UL, pending.Target))
                : null;

        // Finishes a seek whose reads are in; true while one still reads. A
        // seek whose reads failed throws, leaving the replica and the feed
        // where they were.
        public bool CompleteSeek()
        {
            if (streamSeeking is { } pendingStream) return CompleteStreamSeek(pendingStream);
            if (seeking == null) return false;
            if (!seeking.Read.IsCompleted || seekTerrain is { IsCompleted: false }) return true;
            PendingSeek done = seeking;
            seeking = null;
            byte[]? checkpoint;
            List<byte[]> read;
            int first;
            try
            {
                (checkpoint, first, read) = done.Read.GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or
                C3WireFormatException)
            {
                throw new InvalidDataException($"The replay cannot seek to tick {done.Target}: {exception.Message}",
                    exception);
            }

            C3NetworkTransportSystem client = transport ??
                throw new InvalidOperationException("The playback has no client.");
            ResetReplica();
            nextBatch = first;
            cursor = default;
            hasRecord = false;
            preread.Clear();
            foreach (byte[] batch in read) preread.Enqueue(batch);
            if (checkpoint == null)
            {
                DeliverInitial(past: true);
            }
            else
            {
                C3ReplayFeedCursor records = new(checkpoint);
                while (records.MoveNext())
                {
                    Deliver(records.Kind, records.Payload, past: true);
                }
            }
            // The terrain as the latest map snapshot left it, under replicas
            // whose poses already stand on it.
            if (MapTicks.Length > 0)
            {
                mapsShown = seekMaps;
                WorldTerrainBlueprint? shown = seekTerrain == null ? WorldTerrain : seekTerrain.GetAwaiter().GetResult();
                seekTerrain = null;
                if (shown != null) Show(client, shown);
                if (mapsShown < MapTicks.Length) ReadMap(mapsShown);
            }

            // The worker already folded the tail into the target checkpoint.
            // Keep the cursor at the first future record for resumed playback.
            while (NextRecord() && Before(cursor.Tick, done.Target)) hasRecord = false;
            if (Watched.IsValid && resources.TryGetValue(Watched.Value, out byte[] latest))
            {
                client.DeliverRecorded(C3NetworkPacketKind.ResourceState, latest);
            }
            DeliverStatistics();

            return false;
        }

        // keepMatch: a snapshot the feed holds mid-way, of the same match
        // going on, whose scores and statistics hold until its own come.
        private void ResetReplica(bool keepMatch = false)
        {
            // What was delivered before and the client has not yet taken is
            // the old stream's: the snapshot that follows holds it.
            using (EntityQuery inbound = transport!.World.EntityManager.CreateEntityQuery(
                       ComponentType.ReadOnly<C3InboundNetworkPacket>()))
                transport.RecycleInboundPackets(inbound);
            transport.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().ResetReplica();
            if (!keepMatch)
            {
                statistics.Clear();
                scores = null;
            }
            carryingMatch = keepMatch;
            playerViews.Clear();
            snapshotDelivered = false;
        }

        private bool CompleteStreamSeek(PendingStreamSeek pending)
        {
            if (pending.RejectedAllowedTick.HasValue)
            {
                streamSeeking = null;
                throw new InvalidDataException("Cannot seek past the spectator delay.",
                    new IOException("Spectator seek rejected by server."));
            }

            if (stream?.Failure is { } failure)
            {
                streamSeeking = null;
                throw new InvalidDataException(failure, new IOException(failure));
            }

            double sinceLast = pending.LastChunkAt == 0
                ? 0
                : (System.Diagnostics.Stopwatch.GetTimestamp() - pending.LastChunkAt) /
                  (double)System.Diagnostics.Stopwatch.Frequency;
            bool settled = pending.HasSnapshot && (pending.HighestTick >= pending.Target || sinceLast >= 0.3);
            if (!settled) return true;

            streamSeeking = null;
            C3NetworkTransportSystem client = transport ??
                throw new InvalidOperationException("The playback has no client.");
            ResetReplica();
            cursor = default;
            hasRecord = false;
            preread.Clear();
            foreach (byte[] batch in pending.Batches) preread.Enqueue(batch);
            if (pending.Checkpoint == null)
            {
                DeliverInitial(past: true);
            }
            else
            {
                C3ReplayFeedCursor records = new(pending.Checkpoint);
                while (records.MoveNext())
                {
                    Deliver(records.Kind, records.Payload, past: true);
                }
            }

            DeliverUntil(pending.Target, past: true);
            if (Watched.IsValid && resources.TryGetValue(Watched.Value, out byte[] latest))
            {
                client.DeliverRecorded(C3NetworkPacketKind.ResourceState, latest);
            }
            DeliverStatistics();
            return false;
        }

        private sealed class PendingStreamSeek
        {
            public PendingStreamSeek(uint requestId, ulong target)
            {
                RequestId = requestId;
                Target = target;
            }

            public uint RequestId { get; }
            public ulong Target { get; }
            public byte[]? Checkpoint;
            public readonly List<byte[]> Batches = new();
            public bool HasSnapshot;
            public ulong HighestTick;
            public long LastChunkAt;
            public ulong? RejectedAllowedTick;
        }

        // A feed batch or stored checkpoint in this build's layouts.
        private byte[] Read(string name) => C3ReplayFeed.Current(archive!.Read(name), older);

        // A player controlling a country: their roster index, whether the
        // view holds a track of theirs, its camera and its screen height.
        internal readonly struct ViewOf
        {
            public ViewOf(int player, bool tracked, C3PlayerCamera? camera, int? viewportHeight = null)
            {
                Player = player;
                Tracked = tracked;
                Camera = camera;
                ViewportHeight = viewportHeight;
            }

            public readonly int Player;
            public readonly bool Tracked;
            public readonly C3PlayerCamera? Camera;
            public readonly int? ViewportHeight;
        }

        // The view of a country once the playback, standing at since,
        // reaches at: read on a worker without touching the replica or the
        // feed. A stream has no recording ahead to read: null task.
        internal Task<ViewOf?>? ReadPlayerCamera(IReadOnlyList<ViewOf> players, ulong since, ulong at, CancellationToken cancel)
        {
            if (archive == null) return null;
            if (disposed) throw new ObjectDisposedException(nameof(C3ReplayPlayback));
            int first = FirstBatch(batchBases, since);
            int last = batchBases.FindLastIndex(tick => tick <= at);
            reads.RemoveAll(read => read.IsCompleted);
            Task<ViewOf?> read = Observed(Task.Run(() =>
            {
                IEnumerable<byte[]> Batches()
                {
                    for (int index = first; index <= last; index++)
                    {
                        if (disposed) throw new OperationCanceledException();
                        yield return Read(batches[index]);
                    }
                }
                return ViewCamera(Batches(), players, since, at, ServerClock, cancel);
            }, cancel));
            reads.Add(read);
            return read;
        }

        // The batch a read from since starts at: the last starting before it.
        // Records at since itself may follow in it, and a save while paused
        // starts several batches at one tick: any starting at since may hold
        // some.
        internal static int FirstBatch(List<ulong> bases, ulong since) => Math.Max(0, bases.FindLastIndex(tick => tick < since));

        // A read ahead a stopped run drops: its failure is seen, never left
        // for the finalizer to report.
        internal static Task<T> Observed<T>(Task<T> task)
        {
            task.ContinueWith(done => _ = done.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }

        // Over the batches, in order: the view of the first player in roster
        // order the view holds a track of at at, as C3RecordedPlayerView
        // tracks appear with a player's first record: their last camera and
        // screen height recorded from since to at, else those they had at
        // since. Null with no such player or camera, and where the roster
        // changes in between, which may give the country to other players.
        // A continued match's server starting over empties the tracks, as
        // playback does.
        internal static ViewOf? ViewCamera(IEnumerable<byte[]> batches, IReadOnlyList<ViewOf> players, ulong since,
            ulong at, bool serverClock, CancellationToken cancel)
        {
            bool Before(ulong record, ulong target) => serverClock ? record <= target : record < target;
            var views = new ViewOf[players.Count];
            for (int index = 0; index < players.Count; index++) views[index] = players[index];
            foreach (byte[] batch in batches)
            {
                cancel.ThrowIfCancellationRequested();
                var records = new C3ReplayFeedCursor(batch);
                while (records.MoveNext() && Before(records.Tick, at))
                {
                    if (Before(records.Tick, since)) continue;
                    if (records.Kind == C3ReplayRecordKind.MatchRosterChanged) return null;
                    if (records.Kind == C3ReplayRecordKind.EntitySnapshotBegin)
                    {
                        for (int index = 0; index < views.Length; index++) views[index] = new ViewOf(views[index].Player, false, null);
                        continue;
                    }
                    if (records.Kind != C3ReplayRecordKind.RecordedPlayerView) continue;
                    C3WireReader reader = new(records.Payload);
                    C3PlayerViewSample sample = C3PlayerViewSample.Unmarshal(ref reader);
                    for (int index = 0; index < views.Length; index++)
                    {
                        ViewOf view = views[index];
                        if (view.Player != (int)sample.Player) continue;
                        views[index] = new ViewOf(view.Player, true,
                            sample.Has(C3PlayerViewFields.Camera) ? sample.Camera : view.Camera,
                            sample.Has(C3PlayerViewFields.Viewport) ? sample.ViewportHeight : view.ViewportHeight);
                    }
                }
            }
            foreach (ViewOf view in views)
                if (view.Tracked) return view.Camera != null ? view : null;
            return null;
        }

        private static byte[] Walked(byte[] batch)
        {
            C3ReplayFeedCursor records = new(batch);
            while (records.MoveNext())
            {
            }

            return batch;
        }

        private sealed class PendingSeek
        {
            public PendingSeek(ulong target, Task<(byte[]? Checkpoint, int FirstBatch, List<byte[]> Batches)> read)
            {
                Target = target;
                Read = read;
            }

            public ulong Target { get; }
            public Task<(byte[]? Checkpoint, int FirstBatch, List<byte[]> Batches)> Read { get; }
        }

        // Waits for the batches it needs: a recording's first batches can
        // end before its snapshot begins (a save at its start).
        private ulong DeliverInitial(bool past)
        {
            if (initialCheckpoint != null)
            {
                byte[] checkpoint = initialCheckpoint;
                ulong tick = initialCheckpointTick;
                initialCheckpoint = null;
                C3ReplayFeedCursor records = new(checkpoint);
                while (records.MoveNext())
                {
                    Deliver(records.Kind, records.Payload, past: true);
                }
                ulong target = stream != null ? Math.Max(tick + 1, stream.AllowedTick) : tick + 1;
                if (target > tick + 1) DeliverUntil(target, past: true);
                DeliverStatistics();
                return target;
            }

            while (NextRecord(wait: true))
            {
                bool end = cursor.Kind == C3ReplayRecordKind.EntitySnapshotEnd;
                ulong tick = cursor.Tick;
                hasRecord = false;
                Deliver(cursor.Kind, cursor.Payload, past);
                if (end)
                {
                    // The terrain the snapshot's replicas already stand on.
                    if (!past && archive != null) ShowMapsUnder(transport!, tick);
                    if (stream != null && stream.AllowedTick > tick + 1)
                    {
                        DeliverUntil(stream.AllowedTick, past: true);
                        DeliverStatistics();
                        return stream.AllowedTick;
                    }
                    return tick + 1;
                }
            }

            throw new InvalidDataException("The replay has no complete snapshot.");
        }

        private void DeliverUntil(ulong tick, bool past)
        {
            while (NextRecord() && cursor.Tick < tick)
            {
                // The terrain goes before what stands on it, as a live client gets it.
                if (!past && !ShowMaps(transport!, cursor.Tick)) return;
                hasRecord = false;
                Deliver(cursor.Kind, cursor.Payload, past);
            }
            if (!past && tick > 0) ShowMaps(transport!, tick - 1);
        }

        public void Watch(PlayerSlotId slot)
        {
            C3NetworkTransportSystem client = transport ??
                throw new InvalidOperationException("The playback has no client.");
            Watched = slot;
            WriteLocalPlayer(client);
            client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().WatchLocalResources();
            if (slot.IsValid && resources.TryGetValue(slot.Value, out byte[] latest))
            {
                client.DeliverRecorded(C3NetworkPacketKind.ResourceState, latest);
            }
        }

        // The viewer turned the fog off, whoever is watched.
        public bool HidesFog { get; private set; }

        public void HideFog(bool hidden)
        {
            HidesFog = hidden;
            WriteLocalPlayer(transport ?? throw new InvalidOperationException("The playback has no client."));
        }

        private void WriteLocalPlayer(C3NetworkTransportSystem client)
        {
            EntityManager entities = client.World.EntityManager;
            C3LocalPlayer local = new()
            {
                IsSpectator = true,
                Sight = Watched.IsValid ? C3ControlSet.Of(Watched) : default,
                PrimarySlot = Watched,
                HidesFog = HidesFog
            };
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadWrite<C3LocalPlayer>());
            if (query.IsEmptyIgnoreFilter) entities.CreateSingleton(local);
            else query.SetSingleton(local);
        }

        // A replay shows every player's statistics whoever is watched.
        private void DeliverStatistics()
        {
            foreach (var row in statistics)
                DeliverStatistics(row.Key, row.Value.Encode());
        }

        private void DeliverStatistics(uint slot, ReadOnlySpan<byte> state)
        {
            if (state.Length <= C3StatisticsChunks.DataBytes)
            {
                transport!.DeliverRecorded(C3NetworkPacketKind.StatisticsState, state);
                return;
            }
            var chunk = new C3WireWriter(C3StatisticsChunks.DataBytes + 24, Allocator.Temp);
            try
            {
                for (int offset = 0; offset < state.Length; offset += C3StatisticsChunks.DataBytes)
                {
                    C3StatisticsChunks.Write(ref chunk, slot, 0, state, offset);
                    transport!.DeliverRecorded(C3NetworkPacketKind.StatisticsState, chunk.AsSpan());
                }
            }
            finally { chunk.Dispose(); }
        }

        // Past records are those a seek passes over: their events and chat
        // are not shown. Authorized owner economy and resource records still
        // reach the client so inspection is complete after the seek.
        private void Deliver(C3ReplayRecordKind kind, ReadOnlySpan<byte> payload, bool past)
        {
            C3NetworkTransportSystem client = transport ??
                throw new InvalidOperationException("The playback has no client.");
            switch (kind)
            {
                case C3ReplayRecordKind.RecordedPlayerView:
                    C3PlayerViewCodec.Apply(playerViews, payload);
                    return;
                case C3ReplayRecordKind.EventBatch or C3ReplayRecordKind.MatchChat or C3ReplayRecordKind.MatchPing when past:
                    return;
                // External spectators never see players' match chat or pings.
                case C3ReplayRecordKind.MatchChat or C3ReplayRecordKind.MatchPing when stream != null:
                    return;
                case C3ReplayRecordKind.EntitySnapshotBegin:
                    if (snapshotDelivered) ResetReplica(keepMatch: true);
                    snapshotDelivered = true;
                    client.DeliverRecorded(C3ReplayRecords.Packet(kind), payload);
                    return;
                case C3ReplayRecordKind.EntitySnapshotEnd:
                    client.DeliverRecorded(C3ReplayRecords.Packet(kind), payload);
                    if (!carryingMatch) return;
                    // The replica the reset emptied shows the match's scores
                    // and statistics as they were.
                    carryingMatch = false;
                    if (scores != null) client.DeliverRecorded(C3NetworkPacketKind.PlayerScores, scores);
                    DeliverStatistics();
                    return;
                case C3ReplayRecordKind.PlayerScores:
                    scores = payload.ToArray();
                    client.DeliverRecorded(C3ReplayRecords.Packet(kind), payload);
                    return;
                // What a replica needs; anything else, such as the recorded
                // match's pause, speed and end or the recorder's own reveal,
                // never reaches the viewer, who owns pause and speed.
                case C3ReplayRecordKind.EntitySnapshotBatch:
                case C3ReplayRecordKind.ReplicationFrame:
                case C3ReplayRecordKind.MovementFrame:
                case C3ReplayRecordKind.EventBatch:
                case C3ReplayRecordKind.MarketRates:
                case C3ReplayRecordKind.Diplomacy:
                case C3ReplayRecordKind.EconomyState:
                case C3ReplayRecordKind.MatchRosterChanged:
                case C3ReplayRecordKind.MatchChat:
                case C3ReplayRecordKind.MatchPing:
                case C3ReplayRecordKind.MatchResults:
                    client.DeliverRecorded(C3ReplayRecords.Packet(kind), payload);
                    return;
                case C3ReplayRecordKind.StatisticsState:
                {
                    uint owner = C3StatisticsCodec.Slot(payload);
                    if (!statistics.TryGetValue(owner, out var held))
                        statistics.Add(owner, held = new C3StatisticsAccumulator());
                    held.Apply(payload);
                    if (!past) DeliverStatistics(owner, payload);
                    return;
                }
                case C3ReplayRecordKind.WorldView:
                {
                    (C3WorldSky sky, ulong tick, C3FogState? fog) = C3WorldEditCodec.ReadView(payload);
                    client.DeliverRecordedView(sky, tick, fog);
                    return;
                }
                case C3ReplayRecordKind.ResourceState:
                    uint slot = new C3WireReader(payload).ReadVarUInt32();
                    resources[slot] = payload.ToArray();
                    client.DeliverRecorded(C3ReplayRecords.Packet(kind), payload);

                    return;
                default:
                    return;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            Recorder.Flush();
            disposed = true;
            if (stream != null)
            {
                stream.SeekRejected -= OnStreamSeekRejected;
                stream.Dispose();
            }
            CheckpointCache?.Cancel();
            // Workers never need Unity's thread. Cancellation stops compaction;
            // joining readers here releases the archive before Dispose returns.
            IEnumerable<Task> all = CheckpointCache != null ? reads.Append(CheckpointCache.Completion) : reads;
            Task pending = Task.WhenAll(all);
            try
            {
                pending.Wait();
            }
            catch (AggregateException)
            {
                // Read/rebuild failures are reported by seeking. Shutdown still
                // releases the file, including when the worker was cancelled.
            }
            finally
            {
                CheckpointCache?.Dispose();
                archive?.Dispose();
                if (ownsRecorder) Recorder.Dispose();
            }
        }

        private void Prefetch()
        {
            reads.RemoveAll(read => read.IsCompleted);
            prefetched = null;
            prefetchedIndex = nextBatch;
            if (preread.Count == 0 && nextBatch < batches.Count)
            {
                string name = batches[nextBatch];
                prefetched = Task.Run(() => Read(name));
                reads.Add(prefetched);
            }
        }

        private bool NextRecord(bool wait = false)
        {
            while (!hasRecord)
            {
                if (cursor.MoveNext())
                {
                    hasRecord = true;
                }
                else if (preread.Count != 0)
                {
                    byte[] batch = preread.Dequeue();
                    cursor = new C3ReplayFeedCursor(batch);
                    if (stream == null)
                    {
                        nextBatch++;
                        Prefetch();
                    }
                }
                else if (stream == null && nextBatch < batches.Count)
                {
                    if (prefetched == null || prefetchedIndex != nextBatch) Prefetch();
                    if (!wait && !prefetched!.IsCompleted) return false;
                    byte[] batch = prefetched!.GetAwaiter().GetResult();
                    cursor = new C3ReplayFeedCursor(batch);
                    nextBatch++;
                    Prefetch();
                }
                else
                {
                    return false;
                }
            }

            return true;
        }
    }
}
