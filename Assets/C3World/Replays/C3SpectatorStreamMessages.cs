// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Collections;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace C3World
{
    public enum C3SpectatorRejectReason : byte
    {
        Disabled = 1,
        WrongPassword = 2,
        Full = 3,
        BuildMismatch = 4,
        Unavailable = 5,
        // The host removed this watcher.
        Kicked = 6
    }

    internal enum C3SpectatorChunkKind : byte
    {
        Bootstrap = 1,
        Checkpoint = 2,
        Batch = 3
    }

    internal readonly struct C3SpectatorJoin
    {
        public C3SpectatorJoin(int protocol, string build, string name, string password)
        {
            Protocol = protocol;
            Build = build ?? string.Empty;
            Name = name ?? string.Empty;
            Password = password ?? string.Empty;
        }

        public int Protocol { get; }
        public string Build { get; }
        public string Name { get; }
        public string Password { get; }
    }

    internal readonly struct C3SpectatorAccepted
    {
        public C3SpectatorAccepted(uint delaySeconds, ushort ticksPerSecond, ulong allowedTick, bool matchEnded,
            byte[] metaJson, ulong[] checkpointTicks)
        {
            DelaySeconds = delaySeconds;
            TicksPerSecond = ticksPerSecond;
            AllowedTick = allowedTick;
            MatchEnded = matchEnded;
            MetaJson = metaJson ?? Array.Empty<byte>();
            CheckpointTicks = checkpointTicks ?? Array.Empty<ulong>();
        }

        public uint DelaySeconds { get; }
        public ushort TicksPerSecond { get; }
        public ulong AllowedTick { get; }
        public bool MatchEnded { get; }
        public byte[] MetaJson { get; }
        public ulong[] CheckpointTicks { get; }
    }

    internal readonly struct C3SpectatorRejected
    {
        public C3SpectatorRejected(C3SpectatorRejectReason reason) => Reason = reason;
        public C3SpectatorRejectReason Reason { get; }
    }

    internal readonly struct C3SpectatorWorldRequest
    {
        public C3SpectatorWorldRequest(uint transfer) => Transfer = transfer;
        public uint Transfer { get; }
    }

    internal readonly struct C3SpectatorStreamRequest
    {
        public const ulong LiveEdge = ulong.MaxValue;

        public C3SpectatorStreamRequest(uint requestId, ulong targetTick, bool includeBootstrap)
        {
            RequestId = requestId;
            TargetTick = targetTick;
            IncludeBootstrap = includeBootstrap;
        }

        public uint RequestId { get; }
        public ulong TargetTick { get; }
        public bool IncludeBootstrap { get; }
    }

    internal readonly struct C3SpectatorSeekRejected
    {
        public C3SpectatorSeekRejected(uint requestId, ulong allowedTick)
        {
            RequestId = requestId;
            AllowedTick = allowedTick;
        }

        public uint RequestId { get; }
        public ulong AllowedTick { get; }
    }

    internal readonly struct C3SpectatorStatus
    {
        public C3SpectatorStatus(ulong allowedTick, bool matchEnded, ulong[] checkpointTicks)
        {
            AllowedTick = allowedTick;
            MatchEnded = matchEnded;
            CheckpointTicks = checkpointTicks ?? Array.Empty<ulong>();
        }

        public ulong AllowedTick { get; }
        public bool MatchEnded { get; }
        public ulong[] CheckpointTicks { get; }
    }

    internal readonly struct C3SpectatorChatSend
    {
        public C3SpectatorChatSend(string text) => Text = text ?? string.Empty;
        public string Text { get; }
    }

    public readonly struct C3SpectatorChat
    {
        public C3SpectatorChat(string sender, string text, bool rateLimited = false)
        {
            Sender = sender ?? string.Empty;
            Text = text ?? string.Empty;
            RateLimited = rateLimited;
        }

        public string Sender { get; }
        public string Text { get; }
        public bool RateLimited { get; }
    }

    internal readonly struct C3SpectatorChunk
    {
        public C3SpectatorChunk(uint requestId, C3SpectatorChunkKind kind, ulong tick, int sequence, byte[] payload)
        {
            RequestId = requestId;
            Kind = kind;
            Tick = tick;
            Sequence = sequence;
            Payload = payload;
        }

        public uint RequestId { get; }
        public C3SpectatorChunkKind Kind { get; }
        public ulong Tick { get; }
        public int Sequence { get; }
        public byte[] Payload { get; }
    }

    internal static class C3SpectatorStreamProtocol
    {
        public const int MaximumBuildBytes = 128;
        public const int MaximumNameBytes = 64;
        public const int MaximumPasswordBytes = 64;
        public const int MaximumChatBytes = 256;
        public const int MaximumMetaBytes = 128 * 1024;
        public const int MaximumCheckpoints = 4096;
        public const int MaximumChunkRawBytes = 64 * 1024 * 1024;
        public const int MaximumChunkCompressedBytes = 32 * 1024 * 1024;
    }

    internal static class C3SpectatorJoinCodec
    {
        public static byte[] Packet(in C3SpectatorJoin message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorJoin, message, static (in C3SpectatorJoin m, ref C3WireWriter writer) =>
            {
                C3NetworkProtocol.WriteVersion(ref writer, m.Protocol);
                writer.WriteClippedString(m.Build, C3SpectatorStreamProtocol.MaximumBuildBytes);
                writer.WriteClippedString(m.Name, C3SpectatorStreamProtocol.MaximumNameBytes);
                writer.WriteClippedString(m.Password, C3SpectatorStreamProtocol.MaximumPasswordBytes);
            }, 128);

        // The protocol goes first so a strict server refuses another version before reading the rest.
        public static int ReadProtocol(ReadOnlySpan<byte> payload)
        {
            C3WireReader reader = new(payload);
            return C3NetworkProtocol.ReadVersion(ref reader);
        }

        public static C3SpectatorJoin Unmarshal(ref C3WireReader reader)
        {
            int protocol = C3NetworkProtocol.ReadVersion(ref reader);
            string build = reader.ReadString(C3SpectatorStreamProtocol.MaximumBuildBytes);
            string name = reader.ReadString(C3SpectatorStreamProtocol.MaximumNameBytes);
            string password = reader.ReadString(C3SpectatorStreamProtocol.MaximumPasswordBytes);
            reader.EnsureComplete();
            return new C3SpectatorJoin(protocol, build, name, password);
        }
    }

    internal static class C3SpectatorAcceptedCodec
    {
        public static byte[] Packet(in C3SpectatorAccepted message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorAccepted, message,
            static (in C3SpectatorAccepted m, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt32(m.DelaySeconds);
                writer.WriteVarUInt32(m.TicksPerSecond);
                writer.WriteVarUInt64(m.AllowedTick);
                writer.WriteBoolean(m.MatchEnded);
                writer.WriteVarUInt32((uint)m.MetaJson.Length);
                writer.WriteBytes(m.MetaJson);
                int count = Math.Min(m.CheckpointTicks.Length, C3SpectatorStreamProtocol.MaximumCheckpoints);
                writer.WriteVarUInt32((uint)count);
                for (int index = 0; index < count; index++) writer.WriteVarUInt64(m.CheckpointTicks[index]);
            }, 128);

        public static C3SpectatorAccepted Unmarshal(ref C3WireReader reader)
        {
            uint delaySeconds = reader.ReadVarUInt32();
            uint tps = reader.ReadVarUInt32();
            if (tps is 0 or > ushort.MaxValue) throw new C3WireFormatException("The spectator tick rate is invalid.");
            ulong allowedTick = reader.ReadVarUInt64();
            bool matchEnded = reader.ReadBoolean();
            uint metaLength = reader.ReadVarUInt32();
            if (metaLength > C3SpectatorStreamProtocol.MaximumMetaBytes)
                throw new C3WireFormatException("The spectator metadata is too large.");
            byte[] metaJson = reader.ReadBytes((int)metaLength);
            uint count = reader.ReadVarUInt32();
            if (count > C3SpectatorStreamProtocol.MaximumCheckpoints)
                throw new C3WireFormatException("The spectator checkpoint list is too long.");
            ulong[] checkpoints = new ulong[count];
            for (int index = 0; index < checkpoints.Length; index++) checkpoints[index] = reader.ReadVarUInt64();
            reader.EnsureComplete();
            return new C3SpectatorAccepted(delaySeconds, (ushort)tps, allowedTick, matchEnded, metaJson, checkpoints);
        }
    }

    internal static class C3SpectatorRejectedCodec
    {
        public static byte[] Packet(in C3SpectatorRejected message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorRejected, message,
            static (in C3SpectatorRejected m, ref C3WireWriter writer) => writer.WriteByte((byte)m.Reason), 8);

        public static C3SpectatorRejected Unmarshal(ref C3WireReader reader)
        {
            C3SpectatorRejectReason reason = reader.ReadEnum<C3SpectatorRejectReason>("spectator rejection reason");
            reader.EnsureComplete();
            return new C3SpectatorRejected(reason);
        }
    }

    internal static class C3SpectatorWorldRequestCodec
    {
        public static byte[] Packet(in C3SpectatorWorldRequest message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorWorldRequest, message,
            static (in C3SpectatorWorldRequest m, ref C3WireWriter writer) => writer.WriteVarUInt32(m.Transfer), 16);

        public static C3SpectatorWorldRequest Unmarshal(ref C3WireReader reader)
        {
            uint transfer = reader.ReadVarUInt32();
            reader.EnsureComplete();
            return new C3SpectatorWorldRequest(transfer);
        }
    }

    internal static class C3SpectatorStreamRequestCodec
    {
        public static byte[] Packet(in C3SpectatorStreamRequest message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorStreamRequest, message,
            static (in C3SpectatorStreamRequest m, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt32(m.RequestId);
                writer.WriteVarUInt64(m.TargetTick);
                writer.WriteBoolean(m.IncludeBootstrap);
            });

        public static C3SpectatorStreamRequest Unmarshal(ref C3WireReader reader)
        {
            uint requestId = reader.ReadVarUInt32();
            ulong targetTick = reader.ReadVarUInt64();
            bool includeBootstrap = reader.ReadBoolean();
            reader.EnsureComplete();
            return new C3SpectatorStreamRequest(requestId, targetTick, includeBootstrap);
        }
    }

    internal static class C3SpectatorSeekRejectedCodec
    {
        public static byte[] Packet(in C3SpectatorSeekRejected message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorSeekRejected, message,
            static (in C3SpectatorSeekRejected m, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt32(m.RequestId);
                writer.WriteVarUInt64(m.AllowedTick);
            });

        public static C3SpectatorSeekRejected Unmarshal(ref C3WireReader reader)
        {
            uint requestId = reader.ReadVarUInt32();
            ulong allowedTick = reader.ReadVarUInt64();
            reader.EnsureComplete();
            return new C3SpectatorSeekRejected(requestId, allowedTick);
        }
    }

    internal static class C3SpectatorStatusCodec
    {
        public static byte[] Packet(in C3SpectatorStatus message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorStatus, message,
            static (in C3SpectatorStatus m, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt64(m.AllowedTick);
                writer.WriteBoolean(m.MatchEnded);
                int count = Math.Min(m.CheckpointTicks.Length, C3SpectatorStreamProtocol.MaximumCheckpoints);
                writer.WriteVarUInt32((uint)count);
                for (int index = 0; index < count; index++) writer.WriteVarUInt64(m.CheckpointTicks[index]);
            }, 128);

        public static C3SpectatorStatus Unmarshal(ref C3WireReader reader)
        {
            ulong allowedTick = reader.ReadVarUInt64();
            bool matchEnded = reader.ReadBoolean();
            uint count = reader.ReadVarUInt32();
            if (count > C3SpectatorStreamProtocol.MaximumCheckpoints)
                throw new C3WireFormatException("The spectator checkpoint list is too long.");
            ulong[] checkpoints = new ulong[count];
            for (int index = 0; index < checkpoints.Length; index++) checkpoints[index] = reader.ReadVarUInt64();
            reader.EnsureComplete();
            return new C3SpectatorStatus(allowedTick, matchEnded, checkpoints);
        }
    }

    internal static class C3SpectatorChatCodec
    {
        public static byte[] SendPacket(in C3SpectatorChatSend message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorChatSend, message,
            static (in C3SpectatorChatSend m, ref C3WireWriter writer) =>
                writer.WriteClippedString(m.Text, C3SpectatorStreamProtocol.MaximumChatBytes), 128);

        public static C3SpectatorChatSend UnmarshalSend(ref C3WireReader reader)
        {
            string text = reader.ReadString(C3SpectatorStreamProtocol.MaximumChatBytes);
            reader.EnsureComplete();
            return new C3SpectatorChatSend(text);
        }

        public static byte[] ChatPacket(in C3SpectatorChat message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.SpectatorChat, message,
            static (in C3SpectatorChat m, ref C3WireWriter writer) =>
            {
                writer.WriteClippedString(m.Sender, C3SpectatorStreamProtocol.MaximumNameBytes);
                writer.WriteClippedString(m.Text, C3SpectatorStreamProtocol.MaximumChatBytes);
                writer.WriteBoolean(m.RateLimited);
            }, 128);

        public static C3SpectatorChat UnmarshalChat(ref C3WireReader reader)
        {
            string sender = reader.ReadString(C3SpectatorStreamProtocol.MaximumNameBytes);
            string text = reader.ReadString(C3SpectatorStreamProtocol.MaximumChatBytes);
            bool rateLimited = reader.ReadBoolean();
            reader.EnsureComplete();
            return new C3SpectatorChat(sender, text, rateLimited);
        }
    }

    internal static class C3SpectatorChunkCodec
    {
        public static byte[] Pack(uint requestId, C3SpectatorChunkKind kind, ulong tick, int sequence,
            ReadOnlySpan<byte> payload)
        {
            if (payload.Length > C3SpectatorStreamProtocol.MaximumChunkRawBytes)
                throw new InvalidDataException("The spectator chunk exceeds the maximum size.");
            using var compressor = new Compressor(1);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            byte[] compressed;
            byte[] rented = ArrayPool<byte>.Shared.Rent(Compressor.GetCompressBound(payload.Length));
            try
            {
                int written = compressor.Wrap(payload, rented);
                compressed = rented.AsSpan(0, written).ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            C3WireWriter writer = new(32 + compressed.Length, Allocator.Persistent);
            try
            {
                writer.WriteVarUInt32(requestId);
                writer.WriteByte((byte)kind);
                writer.WriteVarUInt64(tick);
                writer.WriteVarInt32(sequence);
                writer.WriteVarUInt32((uint)payload.Length);
                writer.WriteVarUInt32((uint)compressed.Length);
                writer.WriteBytes(compressed);
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }

        public static C3SpectatorChunk Unpack(byte[] blob)
        {
            C3WireReader reader = new(blob);
            uint requestId = reader.ReadVarUInt32();
            C3SpectatorChunkKind kind = reader.ReadEnum<C3SpectatorChunkKind>("spectator chunk kind");
            ulong tick = reader.ReadVarUInt64();
            int sequence = reader.ReadVarInt32();
            uint rawLength = reader.ReadVarUInt32();
            uint compressedLength = reader.ReadVarUInt32();
            if (rawLength > C3SpectatorStreamProtocol.MaximumChunkRawBytes ||
                compressedLength > C3SpectatorStreamProtocol.MaximumChunkCompressedBytes)
                throw new C3WireFormatException("The spectator chunk is oversized.");
            byte[] compressed = reader.ReadBytes((int)compressedLength);
            reader.EnsureComplete();
            using Decompressor decompressor = C3MatchContainer.NewDecompressor();
            byte[] payload = C3MatchContainer.Inflate(decompressor, compressed, rawLength);
            return new C3SpectatorChunk(requestId, kind, tick, sequence, payload);
        }
    }

    // Server-side enforcement boundary for delayed external spectators:
    // strips players' chat and pings and drops every record past the allowed tick.
    internal static class C3SpectatorFeedFilter
    {
        public static byte[]? FilterBatch(byte[] rawBatch, ulong? afterTickExclusive, ulong maxTickInclusive,
            out ulong lastKeptTick, out bool truncatedAfterMax)
        {
            lastKeptTick = 0;
            truncatedAfterMax = false;
            C3ReplayFeedCursor records = new(rawBatch);
            byte[]? output = null;
            int length = 0;
            ulong prevTick = 0;
            bool any = false;
            while (records.MoveNext())
            {
                ulong tick = records.Tick;
                if (tick > maxTickInclusive)
                {
                    truncatedAfterMax = true;
                    break;
                }
                if (afterTickExclusive is { } after && tick <= after) continue;
                if (records.Kind is C3ReplayRecordKind.MatchChat or C3ReplayRecordKind.MatchPing) continue;
                if (!any)
                {
                    output = new byte[Math.Max(256, Math.Min(rawBatch.Length, 1024 * 1024))];
                    C3ReplayFeed.WriteVarUInt(ref output, ref length, tick);
                    prevTick = tick;
                    any = true;
                }
                C3ReplayFeed.WriteRecord(ref output!, ref length, tick - prevTick, records.Kind, records.Payload);
                prevTick = tick;
                lastKeptTick = tick;
            }

            if (!any) return null;
            byte[] result = new byte[length];
            Buffer.BlockCopy(output!, 0, result, 0, length);
            return result;
        }

        public static byte[] FilterCheckpoint(byte[] rawCheckpoint, ulong maxTickInclusive)
        {
            byte[]? filtered = FilterBatch(rawCheckpoint, null, maxTickInclusive, out _, out _);
            if (filtered != null) return filtered;
            byte[] empty = new byte[10];
            int length = 0;
            C3ReplayFeed.WriteVarUInt(ref empty, ref length, maxTickInclusive);
            byte[] result = new byte[length];
            Buffer.BlockCopy(empty, 0, result, 0, length);
            return result;
        }

        public static C3MatchMeta SanitizeMeta(C3MatchMeta source, ulong allowedTick, ushort ticksPerSecond)
        {
            C3MatchMeta meta = source.Clone();
            meta.gameSeconds = (double)allowedTick / Math.Max(1, (int)ticksPerSecond);
            meta.screenshot = string.Empty;
            meta.minimap = string.Empty;
            foreach (C3MatchFilePlayer player in meta.players)
            {
                player.result = C3PlayerResult.Playing;
                player.score = 0;
            }
            return meta;
        }
    }
}
