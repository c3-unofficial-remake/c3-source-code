// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using C3Runtime;
using Unity.Collections;
using Unity.Mathematics;

namespace C3World
{
    // A replay's world feed: what the server sent its recording spectator,
    // packet by packet, stamped with the server tick it was sent after. The
    // archive holds it as a sequence of batch entries, each self-contained:
    //
    //   batch  := varint baseTick, record*
    //   record := varint tickDelta, byte kind, varint length, payload
    //
    // tickDelta is from the previous record, or from baseTick for the first.
    // Storage may share scalar columns across batches in a value block;
    // reconstruction keeps these packet boundaries.
    internal static class C3ReplayFeed
    {
        public const string Section = "replay";
        public const int SectionVersion = 8;
        // The oldest version this build plays: its dropped ids keep a legacy
        // type, which the golden replay's layout table guards.
        public const int MinimumSectionVersion = SectionVersion;
        public const string BootstrapEntry = "replay/bootstrap.bin";
        // The wire layouts the feed was written in (C3WireLayoutTable), once.
        public const string LayoutsEntry = "replay/layouts.bin";
        private const string BatchPrefix = "replay/feed/";
        private const string CheckpointPrefix = "replay/checkpoints/";
        // Game seconds between replay checkpoints, the recorder's stored ones
        // and playback's own alike. It trades the recorder's cost and the
        // file's size against how far a seek replays past its checkpoint.
        public const int CheckpointSeconds = 150;

        private const double MaximumGameSeconds = C3MatchMeta.MaximumGameSeconds;

        // A recording's n-th batch: its base tick, then n, so two batches that
        // start on one tick (saves while paused) keep apart, in order.
        public static string BatchEntry(ulong baseTick, int sequence) =>
            BatchPrefix + baseTick.ToString("D10", CultureInfo.InvariantCulture) + "-" +
            sequence.ToString("D6", CultureInfo.InvariantCulture) + ".bin";

        public static bool TryBatchTick(string name, out ulong baseTick)
        {
            baseTick = 0;
            if (!IsBatchEntry(name)) return false;
            int dash = name.IndexOf('-', BatchPrefix.Length);
            return dash > BatchPrefix.Length &&
                name.EndsWith(".bin", StringComparison.Ordinal) &&
                int.TryParse(name.Substring(dash + 1, name.Length - dash - 5), NumberStyles.None,
                    CultureInfo.InvariantCulture, out _) &&
                ulong.TryParse(name.Substring(BatchPrefix.Length, dash - BatchPrefix.Length), NumberStyles.None,
                    CultureInfo.InvariantCulture, out baseTick);
        }

        public static bool IsBatchEntry(string name) =>
            name.StartsWith(BatchPrefix, StringComparison.Ordinal);

        public static int BatchSequence(string name)
        {
            int dash = name.IndexOf('-', BatchPrefix.Length);
            return int.Parse(name.AsSpan(dash + 1, name.Length - dash - 5), NumberStyles.None, CultureInfo.InvariantCulture);
        }

        // A replay checkpoint: the records a fresh spectator received up to
        // its first live frame, at this tick.
        public static string CheckpointEntry(ulong liveTick) =>
            CheckpointPrefix + liveTick.ToString("D10", CultureInfo.InvariantCulture) + ".bin";

        public static bool TryCheckpointTick(string name, out ulong liveTick)
        {
            liveTick = 0;
            return name.StartsWith(CheckpointPrefix, StringComparison.Ordinal) && name.EndsWith(".bin", StringComparison.Ordinal) &&
                ulong.TryParse(name.Substring(CheckpointPrefix.Length, name.Length - CheckpointPrefix.Length - 4),
                    NumberStyles.None, CultureInfo.InvariantCulture, out liveTick);
        }

        // A replay's metadata. An unfinished recording's length is its last
        // record's tick, whatever stale metadata says. The batches come in sequence order.
        public static C3MatchMeta ReadMeta(C3MatchContainerReader archive, out List<string> batches)
        {
            batches = new List<string>();
            foreach (string name in archive.Names)
            {
                if (IsBatchEntry(name)) batches.Add(name);
            }

            batches.Sort((left, right) => BatchSequence(left).CompareTo(BatchSequence(right)));
            C3MatchMeta meta = archive.Meta.Clone();
            RequireReplay(meta);
            if (batches.Count == 0)
            {
                throw new InvalidDataException("The replay has no feed.");
            }

            if (archive.Unfinished)
            {
                C3ReplayFeedCursor last = new(archive.Read(batches[batches.Count - 1]));
                while (last.MoveNext())
                {
                }

                meta.gameSeconds = (double)last.Tick / meta.ticksPerSecond;
                if (meta.gameSeconds > MaximumGameSeconds)
                {
                    throw new InvalidDataException($"The replay's last tick {last.Tick} is out of range.");
                }
            }

            return meta;
        }

        public static void RequireReplay(C3MatchMeta meta)
        {
            if (!meta.Has(Section) || meta.ticksPerSecond is <= 0 or > ushort.MaxValue ||
                !(meta.gameSeconds is >= 0 and <= MaximumGameSeconds))
            {
                throw new InvalidDataException($"The archive has no replay (build {meta.build}).");
            }

            RequireOpenable(meta);
        }

        // Why a build refuses a file before it opens one, or null: it opens the feed versions it reads. The feed's
        // version is its layout table's; the world and each checkpoint are
        // judged by their own manifests as they decode (C3MatchWorldCodec,
        // C3WorldSnapshot.Unloadable).
        internal static string? Unopenable(C3MatchMeta meta) =>
            meta.Has(Section) ? Problem(meta.replayVersion, MinimumSectionVersion, SectionVersion) : null;

        // The refusals a player reads, which the UI localizes (C3UiText.Refusal).
        public const string VersionText = "This file is version {0}; this build opens version {1} to {2}.";
        public const string SingleVersionText = "This file is version {0}; this build opens version {1}.";

        internal static string? Problem(long version, long oldest, long current) =>
            version >= oldest && version <= current ? null
                : oldest == current ? string.Format(CultureInfo.InvariantCulture, SingleVersionText, version, current)
                : string.Format(CultureInfo.InvariantCulture, VersionText, version, oldest, current);

        // A payload's own version, judged as its file is (Refuses).
        internal static void RequireVersion(long version, long oldest, long current)
        {
            if (Problem(version, oldest, current) is { } problem && Refuses(C3Build.Kind, problem))
                throw new InvalidDataException(problem);
        }

        // Development and Nightly only warn, and still try (Refuses).
        public static void RequireOpenable(C3MatchMeta meta)
        {
            if (Unopenable(meta) is { } problem && Refuses(C3Build.Kind, problem))
                throw new InvalidDataException(problem);
        }

        internal static bool Refuses(C3BuildKind kind, string problem)
        {
            if (kind == C3BuildKind.Production) return true;
            UnityEngine.Debug.LogWarning($"C3 opens the file anyway: {problem}");
            return false;
        }

        // The replay's wire layouts, when they are not this build's: its
        // batches then read through Current. A file with a feed holds its
        // layout table. legacies: a test's, for C3WireTypes.Legacies.
        public static C3WireOlderLayouts? OlderLayouts(C3MatchContainerReader archive,
            IReadOnlyList<C3WireLegacy>? legacies = null) =>
            !archive.Meta.Has(Section) ? null
            : archive.Contains(LayoutsEntry) ? C3WireOlderLayouts.For(C3WireLayoutTable.Read(archive.Read(LayoutsEntry)), legacies)
            : throw new InvalidDataException("The replay has no layout table.");

        // The feed's version as a list reads it, from the layout table alone;
        // -1 when the file has none.
        internal static int ListedVersion(C3MatchDatabase db) =>
            ListedLayouts(db) is { } table ? C3WireLayoutTable.Version(table) : -1;

        // The feed's layout table from a listing connection, or null.
        internal static byte[]? ListedLayouts(C3MatchDatabase db)
        {
            byte[]? table = null;
            db.Query("SELECT raw_size,length(data),data FROM parts WHERE name=@p1", row =>
            {
                long raw = row.GetInt64(0);
                if (raw is < 4 or > MaximumLayoutBytes || row.GetInt64(1) > MaximumLayoutBytes)
                    throw new InvalidDataException("The replay's layout table is oversized.");
                using ZstdSharp.Decompressor decompressor = C3MatchContainer.NewDecompressor();
                table = C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(2), raw);
            }, LayoutsEntry);
            return table;
        }

        private const int MaximumLayoutBytes = 16 << 20;

        // A feed batch or checkpoint in this build's wire layouts. A
        // recording of another layout is decoded by its own and written in
        // this build's, on the reader's worker.
        public static byte[] Current(byte[] batch, C3WireOlderLayouts? older)
        {
            if (older == null) return batch;
            byte[] output = new byte[batch.Length + 64];
            int length = 0;
            C3ReplayFeedCursor records = new(batch);
            ulong tick = records.Tick;
            WriteVarUInt(ref output, ref length, tick);
            C3WireWriter packet = new(64 * 1024, Allocator.Persistent);
            List<float2> path = new();
            try
            {
                while (records.MoveNext())
                {
                    ReadOnlySpan<byte> payload = records.Payload;
                    if (NeedsTranscode(records.Kind, older))
                    {
                        packet.Clear();
                        Transcode(records.Kind, payload, older, ref packet, path);
                        payload = packet.AsSpan();
                    }

                    WriteRecord(ref output, ref length, records.Tick - tick, records.Kind, payload);
                    tick = records.Tick;
                }
            }
            finally
            {
                packet.Dispose();
            }

            return output.AsSpan(0, length).ToArray();
        }

        // One record's payload of a kind Current transcodes, in this
        // build's wire layouts: what a file keeps beside its feed (snapshot
        // economies, statistics).
        public static byte[] Current(C3ReplayRecordKind kind, byte[] payload, C3WireOlderLayouts? older)
        {
            if (older == null || !NeedsTranscode(kind, older)) return payload;
            C3WireWriter packet = new(payload.Length + 64, Allocator.Persistent);
            try
            {
                Transcode(kind, payload, older, ref packet, new List<float2>());
                return packet.AsSpan().ToArray();
            }
            finally
            {
                packet.Dispose();
            }
        }

        private static bool NeedsTranscode(C3ReplayRecordKind kind, C3WireOlderLayouts older) => kind switch
        {
            C3ReplayRecordKind.MatchRosterChanged or C3ReplayRecordKind.MatchChat or C3ReplayRecordKind.MatchResults or
                C3ReplayRecordKind.WorldView or C3ReplayRecordKind.MatchPing => false,
            C3ReplayRecordKind.MovementFrame => older.Reads("frame-header") || older.Reads("movement-key"),
            _ => true
        };

        private static void Transcode(C3ReplayRecordKind kind, ReadOnlySpan<byte> payload, C3WireOlderLayouts older,
            ref C3WireWriter writer, List<float2> path)
        {
            C3WireReader reader = new(payload, older);
            switch (kind)
            {
                case C3ReplayRecordKind.EventBatch:
                {
                    uint count = reader.ReadVarUInt32();
                    writer.WriteVarUInt32(count);
                    C3ReplicatedEvent previous = default;
                    for (uint index = 0; index < count; index++)
                    {
                        C3ReplicatedEvent value = C3ReplicatedEvent.Unmarshal(ref reader, previous);
                        value.Marshal(ref writer, previous);
                        previous = value;
                    }

                    break;
                }
                case C3ReplayRecordKind.EconomyState:
                    C3EconomyState.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.ResourceState:
                    C3ResourceState.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.MarketRates:
                    C3MarketRatesState.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.Diplomacy:
                    C3DiplomacyState.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.PlayerScores:
                    C3PlayerScoresState.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.EntitySnapshotBegin:
                    C3SnapshotBeginHeader.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.EntitySnapshotEnd:
                    C3SnapshotEndHeader.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.StatisticsState:
                    C3StatisticsState.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.RecordedPlayerView:
                    C3PlayerViewSample.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                case C3ReplayRecordKind.MovementFrame:
                {
                    C3FrameHeader header = C3FrameHeader.Unmarshal(ref reader);
                    header.Marshal(ref writer);
                    ulong frameTick = header.Tick;
                    for (uint index = 0; index < header.Records; index++)
                    {
                        writer.WriteVarUInt64(reader.ReadVarUInt64());
                        path.Clear();
                        C3MovementKey.Unmarshal(ref reader, frameTick, path).Marshal(ref writer, path.ToArray());
                    }

                    break;
                }
                case C3ReplayRecordKind.EntitySnapshotBatch:
                {
                    C3SnapshotBatchHeader header = C3SnapshotBatchHeader.Unmarshal(ref reader);
                    header.Marshal(ref writer);
                    for (uint index = 0; index < header.Records; index++)
                        C3ReplicaStateRecord.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                }
                case C3ReplayRecordKind.ReplicationFrame:
                {
                    C3FrameHeader header = C3FrameHeader.Unmarshal(ref reader);
                    header.Marshal(ref writer);
                    for (uint index = 0; index < header.Records; index++)
                        C3ReplicaStateRecord.Unmarshal(ref reader).Marshal(ref writer);
                    break;
                }
            }

            reader.EnsureComplete();
        }

        // Appends to a buffer, growing it by doubling.
        public static void WriteVarUInt(ref byte[] buffer, ref int length, ulong value)
        {
            Reserve(ref buffer, length, 10);
            while (value >= 0x80)
            {
                buffer[length++] = (byte)(value | 0x80);
                value >>= 7;
            }

            buffer[length++] = (byte)value;
        }

        public static void WriteRecord(ref byte[] buffer, ref int length, ulong tickDelta,
            C3ReplayRecordKind kind, ReadOnlySpan<byte> payload)
        {
            WriteVarUInt(ref buffer, ref length, tickDelta);
            Reserve(ref buffer, length, 1 + 5 + payload.Length);
            buffer[length++] = (byte)kind;
            WriteVarUInt(ref buffer, ref length, (ulong)payload.Length);
            payload.CopyTo(buffer.AsSpan(length));
            length += payload.Length;
        }

        private static void Reserve(ref byte[] buffer, int length, int count)
        {
            if (length + count <= buffer.Length)
            {
                return;
            }

            // The shared pool keeps nothing over 1 MiB; the caller keeps the
            // grown buffer instead.
            byte[] larger = new byte[Math.Max(buffer.Length * 2, length + count)];
            Buffer.BlockCopy(buffer, 0, larger, 0, length);
            buffer = larger;
        }
    }

    // A feed record's kind: the packets playback uses, and the recorder's
    // own player views and world views, numbered apart from the network's
    // packet kinds. Additive only.
    internal enum C3ReplayRecordKind : byte
    {
        EntitySnapshotBegin = 1,
        EntitySnapshotBatch = 2,
        EntitySnapshotEnd = 3,
        ReplicationFrame = 4,
        MovementFrame = 5,
        EventBatch = 6,
        ResourceState = 7,
        EconomyState = 8,
        StatisticsState = 9,
        MarketRates = 10,
        PlayerScores = 11,
        MatchRosterChanged = 12,
        MatchChat = 13,
        MatchResults = 14,
        RecordedPlayerView = 15,
        // What every client is shown of the world's edits: the sky with its
        // clock anchor (C3WorldSky) and the fog state (C3FogState).
        WorldView = 16,
        Diplomacy = 17,
        MatchPing = 18,
    }

    internal static class C3ReplayRecords
    {
        // By record kind; a player view is no packet, and a world view is
        // what a world edit shows (C3WorldEditCodec.View).
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly C3NetworkPacketKind[] Packets =
        {
            default,
            C3NetworkPacketKind.EntitySnapshotBegin,
            C3NetworkPacketKind.EntitySnapshotBatch,
            C3NetworkPacketKind.EntitySnapshotEnd,
            C3NetworkPacketKind.ReplicationFrame,
            C3NetworkPacketKind.MovementFrame,
            C3NetworkPacketKind.EventBatch,
            C3NetworkPacketKind.ResourceState,
            C3NetworkPacketKind.EconomyState,
            C3NetworkPacketKind.StatisticsState,
            C3NetworkPacketKind.MarketRates,
            C3NetworkPacketKind.PlayerScores,
            C3NetworkPacketKind.MatchRosterChanged,
            C3NetworkPacketKind.MatchChat,
            C3NetworkPacketKind.MatchResults,
            default,
            C3NetworkPacketKind.WorldEdited,
            C3NetworkPacketKind.Diplomacy,
            C3NetworkPacketKind.MatchPing
        };

        public static C3NetworkPacketKind Packet(C3ReplayRecordKind kind) => Packets[(int)kind];

        // What the recorder keeps of a packet; null for what playback never
        // uses (pause, speed, the end, the recorder's own reveal).
        public static C3ReplayRecordKind? Of(C3NetworkPacketKind kind)
        {
            int index = Array.IndexOf(Packets, kind, 1, Packets.Length - 1);
            return index > 0 ? (C3ReplayRecordKind)index : null;
        }
    }

    // Walks one feed batch, record by record.
    internal struct C3ReplayFeedCursor
    {
        private readonly byte[] batch;
        private readonly int end;
        private int offset;
        private int payloadOffset;
        private int payloadLength;

        public C3ReplayFeedCursor(byte[] batch) : this(batch, batch.Length)
        {
        }

        // A batch in the first `length` bytes of `batch`.
        public C3ReplayFeedCursor(byte[] batch, int length)
        {
            this.batch = batch;
            end = length;
            offset = 0;
            payloadOffset = 0;
            payloadLength = 0;
            Kind = default;
            Tick = 0;
            Tick = ReadVarUInt();
        }

        // The batch's base tick until the first MoveNext, then the record's.
        public ulong Tick { get; private set; }
        public C3ReplayRecordKind Kind { get; private set; }
        public ReadOnlySpan<byte> Payload => batch.AsSpan(payloadOffset, payloadLength);

        // A default cursor has no batch and no records.
        public bool MoveNext()
        {
            if (batch == null || offset == end)
            {
                return false;
            }

            ulong delta = ReadVarUInt();
            if (delta > ulong.MaxValue - Tick)
                throw new InvalidDataException("The replay feed tick overflows.");
            Tick += delta;
            if (offset == end)
            {
                throw new InvalidDataException("The replay feed record is truncated.");
            }

            byte kind = batch[offset++];
            if (kind is 0 or > (byte)C3ReplayRecordKind.MatchPing)
                throw new InvalidDataException($"The replay feed record kind {kind} is unknown.");
            Kind = (C3ReplayRecordKind)kind;
            ulong length = ReadVarUInt();
            if (length > (ulong)(end - offset))
            {
                throw new InvalidDataException("The replay feed record is truncated.");
            }

            payloadOffset = offset;
            payloadLength = (int)length;
            offset += payloadLength;
            return true;
        }

        private ulong ReadVarUInt()
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                if (offset == end || shift > 63)
                {
                    throw new InvalidDataException("The replay feed varint is invalid.");
                }

                byte next = batch[offset++];
                if (shift == 63 && next > 1)
                    throw new InvalidDataException("The replay feed varint is invalid.");
                value |= (ulong)(next & 0x7F) << shift;
                if ((next & 0x80) == 0)
                {
                    return value;
                }
            }
        }
    }
}
