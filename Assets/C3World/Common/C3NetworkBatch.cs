// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3World
{
    // Network batches. One message carries the
    // packets a connection gets on one lane in a tick. Its first byte holds
    // its flags; match control messages, which start with the protocol
    // magic, never look like one. Then come blocks: a varint of the stored
    // length shifted left by one, with the low bit set for an LZ4 block
    // (C3Lz4), then for an LZ4 block the varint length of its packets, then
    // the stored bytes. A Whole message is one stored block to its end,
    // without the block's varint. Packets follow each other in a block: the
    // kind byte, the payload length as a varint, the payload. A Streamed
    // batch continues its connection lane's stream: its LZ4 blocks may match
    // the packets of the lane's earlier streamed batches, which the receiver
    // keeps. Only reliable messages are streamed. Version and build checks
    // happen in the handshake, before any batch.
    internal static class C3NetworkBatch
    {
        public const byte Streamed = 1;
        public const byte Whole = 2;
        public const int HeaderSize = 1;
        // Independent blocks this small are stored: LZ4 rarely gains on them.
        public const int CompressionThreshold = 64;
        // Packet bytes a message holds before the next one starts; GNS
        // fragments a message and delivers it whole. A receiver decodes no
        // more than this from one message, and a larger packet is never sent.
        public const int MessagePacketBytes = 256 * 1024;
        // Packets a message holds before the next one starts; a receiver
        // refuses a message with more, before it creates any of them.
        public const int MaximumPacketsPerMessage = 1024;
        // An unreliable message's packets: one link packet's worth.
        public const int UnreliableMessageBytes = 1200;
        // An LZ4 block decodes to at most this many bytes per stored byte
        // (a length extension byte of 255 adds 255 bytes), plus a sequence.
        private const int MaximumExpansion = 255;

        public static bool IsBatch(ReadOnlySpan<byte> message) =>
            message.Length > HeaderSize && message[0] <= (Streamed | Whole);

        public static bool IsStreamed(ReadOnlySpan<byte> message) => (message[0] & Streamed) != 0;

        // Decodes a batch's blocks onto the end of stream: the lane's earlier
        // packets for a streamed batch, else nothing. Its packets start at
        // start. Every length is checked against what the message can hold
        // before anything is allocated.
        public static unsafe bool TryDecode(ReadOnlySpan<byte> message, NativeList<byte> stream, out int start)
        {
            start = stream.Length;
            if (!IsBatch(message)) return false;
            if (!IsStreamed(message) && start != 0)
            {
                throw new InvalidOperationException("An independent batch decodes onto an empty stream.");
            }

            bool whole = (message[0] & Whole) != 0;
            int offset = HeaderSize;
            while (offset < message.Length)
            {
                uint stored = (uint)(message.Length - offset);
                bool compressed = false;
                uint length = stored;
                if (!whole)
                {
                    if (!TryReadLength(message, ref offset, out stored)) return false;
                    compressed = (stored & 1) != 0;
                    stored >>= 1;
                    length = stored;
                    if (compressed && !TryReadLength(message, ref offset, out length)) return false;
                }

                if (length == 0 || stored > (uint)(message.Length - offset) ||
                    compressed && length > (ulong)stored * MaximumExpansion + 16 ||
                    length > (uint)(MessagePacketBytes - (stream.Length - start)))
                {
                    return false;
                }

                int at = stream.Length;
                stream.ResizeUninitialized(at + (int)length);
                ReadOnlySpan<byte> block = message.Slice(offset, (int)stored);
                fixed (byte* source = block)
                {
                    byte* destination = stream.GetUnsafePtr() + at;
                    if (compressed)
                    {
                        if (C3Lz4.DecompressBlock(source, block.Length, destination, (int)length, at) == 0) return false;
                    }
                    else
                    {
                        UnsafeUtility.MemCpy(destination, source, length);
                    }
                }

                offset += (int)stored;
            }

            return true;
        }

        // Keeps the window of a stream that its next batch may match, and
        // gives back memory a large batch made it take.
        public static unsafe void TrimHistory(NativeList<byte> stream)
        {
            if (stream.Length > 2 * C3Lz4.MaximumOffset)
            {
                int keep = C3Lz4.MaximumOffset;
                byte* bytes = stream.GetUnsafePtr();
                UnsafeUtility.MemMove(bytes, bytes + stream.Length - keep, keep);
                stream.ResizeUninitialized(keep);
            }

            // Capacities round up, so only well past the bound.
            if (stream.Capacity > 2 * HistoryCapacity) stream.Capacity = HistoryCapacity;
        }

        // A stream's window and a full message: what a stream holds while it
        // decodes one.
        public const int HistoryCapacity = 2 * C3Lz4.MaximumOffset + MessagePacketBytes;

        // Checks every packet of a decoded batch before any is used: each
        // whole, at most MaximumPacketsPerMessage of them. Returns their
        // count.
        public static int CheckPackets(ReadOnlySpan<byte> packets)
        {
            int count = 0;
            int offset = 0;
            while (TryReadPacket(packets, ref offset, out _, out _, out _))
            {
                if (++count > MaximumPacketsPerMessage)
                {
                    throw new C3WireFormatException("The batch holds too many packets.");
                }
            }

            return count;
        }

        // The next packet of decoded blocks: its kind byte unchecked, and the
        // payload's start and length.
        public static bool TryReadPacket(ReadOnlySpan<byte> packets, ref int offset, out byte kind, out int start,
            out int length)
        {
            kind = 0;
            start = 0;
            length = 0;
            if (offset >= packets.Length) return false;
            kind = packets[offset++];
            if (!TryReadLength(packets, ref offset, out uint value) || value > (uint)(packets.Length - offset))
            {
                throw new C3WireFormatException("A batched packet is truncated.");
            }

            start = offset;
            length = (int)value;
            offset += length;
            return true;
        }

        private static bool TryReadLength(ReadOnlySpan<byte> bytes, ref int offset, out uint value)
        {
            value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                if (offset == bytes.Length) return false;
                byte next = bytes[offset++];
                if (shift == 28 && next > 0x0F) return false;
                value |= (uint)(next & 0x7F) << shift;
                if ((next & 0x80) == 0) return true;
            }

            return false;
        }
    }

    // Builds a tick's batches: Add the packets in send order, Build, then
    // send each message. Each connection lane's packets go into its own
    // messages, streamed on reliable lanes. A packet several connections get
    // the same (Shared, nonzero) is one independent block compressed once for
    // all of them; a connection's other packets between shared ones are one
    // block. Blocks compress in parallel, one job per stream.
    internal sealed unsafe class C3NetworkBatcher : IDisposable
    {
        private readonly Dictionary<(int Connection, byte Lane, bool Reliable), int> groupIndices = new();
        private readonly List<(int Connection, byte Lane, bool Reliable)> groups = new();
        private readonly Dictionary<(int Connection, byte Lane), int> streamIndices = new();
        private readonly Stack<int> freeStreams = new();
        private NativeList<int> groupStreams = new(16, Allocator.Persistent);
        private NativeList<Stream> streams = new(16, Allocator.Persistent);
        // Each stream compressed this Build and the range of blocks of its
        // group, which holds the stream's blocks.
        private NativeList<int3> usedStreams = new(16, Allocator.Persistent);
        private NativeList<Packet> packets = new(256, Allocator.Persistent);
        // Payloads given as spans are copied here.
        private NativeList<byte> staged = new(4096, Allocator.Persistent);
        // Independent blocks' packets.
        private NativeList<byte> raw = new(64 * 1024, Allocator.Persistent);
        private NativeList<Block> blocks = new(64, Allocator.Persistent);
        private NativeList<int> blockReferences = new(64, Allocator.Persistent);
        private NativeList<Message> messages = new(32, Allocator.Persistent);
        private NativeList<byte> compressed = new(64 * 1024, Allocator.Persistent);
        private NativeList<byte> output = new(64 * 1024, Allocator.Persistent);
        private NativeHashMap<uint, int> sharedBlocks = new(16, Allocator.Persistent);

        public int MessageCount => messages.Length;

        public int PacketCount => packets.Length;

        // The packets' framed bytes before compression, shared ones counted
        // once per connection.
        public long PacketBytes { get; private set; }

        // Distinct blocks compressed in the last Build.
        public int BlockCount => blocks.Length;

        // A packet that would not fit one message on its own is refused. The
        // payload stays valid and unchanged until Build returns.
        public bool Add(int connection, byte lane, bool reliable, C3NetworkPacketKind kind, uint shared,
            NativeArray<byte> payload)
        {
            if (!Fits(payload.Length)) return false;
            Add(connection, lane, reliable, kind, shared, (byte*)payload.GetUnsafeReadOnlyPtr(), -1, payload.Length);
            return true;
        }

        public bool Add(int connection, byte lane, bool reliable, C3NetworkPacketKind kind, uint shared,
            ReadOnlySpan<byte> payload)
        {
            if (!Fits(payload.Length)) return false;
            int start = staged.Length;
            staged.ResizeUninitialized(start + payload.Length);
            payload.CopyTo(new Span<byte>(staged.GetUnsafePtr() + start, payload.Length));
            Add(connection, lane, reliable, kind, shared, null, start, payload.Length);
            return true;
        }

        public void Build()
        {
            raw.Clear();
            blocks.Clear();
            blockReferences.Clear();
            messages.Clear();
            sharedBlocks.Clear();
            usedStreams.Clear();
            output.Clear();
            PacketBytes = 0;
            packets.Sort(new GroupOrder());
            for (int index = 0; index < packets.Length;)
            {
                int group = packets[index].Group;
                int stream = groupStreams[group];
                int firstBlock = blocks.Length;
                int messageBytes = 0;
                int messagePackets = 0;
                int local = -1;
                BeginMessage(group);
                for (; index < packets.Length && packets[index].Group == group; index++)
                {
                    Packet packet = packets[index];
                    int framed = Framed(packet.Length);
                    // An unreliable message stays within one link packet.
                    int limit = stream >= 0 ? C3NetworkBatch.MessagePacketBytes : C3NetworkBatch.UnreliableMessageBytes;
                    if (messageBytes != 0 && messageBytes + framed > limit ||
                        messagePackets == C3NetworkBatch.MaximumPacketsPerMessage)
                    {
                        EndBlock(ref local, stream);
                        EndMessage();
                        BeginMessage(group);
                        messageBytes = 0;
                        messagePackets = 0;
                    }

                    messageBytes += framed;
                    messagePackets++;
                    PacketBytes += framed;
                    ref UnsafeList<byte> bytes = ref StreamBytes(stream);
                    if (packet.Shared == 0)
                    {
                        if (local < 0) local = bytes.Length;
                        WritePacket(ref bytes, packet);
                        continue;
                    }

                    EndBlock(ref local, stream);
                    if (!sharedBlocks.TryGetValue(packet.Shared, out int block))
                    {
                        int start = raw.Length;
                        WritePacket(ref *raw.GetUnsafeList(), packet);
                        block = AddBlock(-1, start, raw.Length - start);
                        sharedBlocks.Add(packet.Shared, block);
                    }

                    blockReferences.Add(block);
                    // The receiver keeps the shared packet in the lane's stream.
                    if (stream >= 0) WritePacket(ref bytes, packet);
                }

                EndBlock(ref local, stream);
                EndMessage();
                if (stream >= 0) usedStreams.Add(new int3(stream, firstBlock, blocks.Length));
            }

            int capacity = 0;
            for (int index = 0; index < blocks.Length; index++)
            {
                Block block = blocks[index];
                block.Output = capacity;
                blocks[index] = block;
                capacity += C3Lz4.Bound(block.Length);
            }

            compressed.ResizeUninitialized(capacity);
            JobHandle independent = new CompressBlocksJob
            {
                Raw = raw.AsArray(),
                Compressed = compressed.AsArray(),
                Blocks = blocks.AsArray()
            }.Schedule(blocks.Length, 1);
            new CompressStreamsJob
            {
                Streams = streams.AsArray(),
                Used = usedStreams.AsArray(),
                Compressed = compressed.AsArray(),
                Blocks = blocks.AsArray()
            }.Schedule(usedStreams.Length, 1, independent).Complete();
            for (int index = 0; index < messages.Length; index++)
            {
                Message message = messages[index];
                message.Start = output.Length;
                byte flags = groupStreams[message.Group] >= 0 ? C3NetworkBatch.Streamed : (byte)0;
                bool whole = message.ReferenceCount == 1 && blocks[blockReferences[message.FirstReference]].Stored < 0;
                output.Add(whole ? (byte)(flags | C3NetworkBatch.Whole) : flags);
                for (int reference = message.FirstReference;
                     reference < message.FirstReference + message.ReferenceCount;
                     reference++)
                {
                    Block block = blocks[blockReferences[reference]];
                    bool isCompressed = block.Stored >= 0;
                    int stored = isCompressed ? block.Stored : block.Length;
                    if (!whole)
                    {
                        WriteLength(output, (uint)stored << 1 | (isCompressed ? 1u : 0u));
                        if (isCompressed) WriteLength(output, (uint)block.Length);
                    }

                    int at = output.Length;
                    output.ResizeUninitialized(at + stored);
                    UnsafeUtility.MemCpy(output.GetUnsafePtr() + at,
                        isCompressed
                            ? compressed.GetUnsafeReadOnlyPtr() + block.Output
                            : StreamBytes(block.Stream).Ptr + block.Start,
                        stored);
                }

                message.Length = output.Length - message.Start;
                messages[index] = message;
            }

            foreach (int3 used in usedStreams)
            {
                ref Stream state = ref streams.ElementAt(used.x);
                if (state.Bytes.Length <= 2 * C3Lz4.MaximumOffset) continue;
                state.Bytes.Length = C3Lz4.SlideHistory(state.Bytes.Ptr, state.Bytes.Length, C3Lz4.MaximumOffset,
                    state.Hashes, C3Lz4.StreamHashLog);
            }
        }

        public (int Connection, byte Lane, bool Reliable) Target(int message) => groups[messages[message].Group];

        // Valid until the next Clear.
        public NativeArray<byte> Bytes(int message) =>
            output.AsArray().GetSubArray(messages[message].Start, messages[message].Length);

        public void Clear()
        {
            packets.Clear();
            staged.Clear();
            messages.Clear();
            groups.Clear();
            groupIndices.Clear();
            groupStreams.Clear();
        }

        // The connection is gone: its streams end.
        public void Forget(int connection)
        {
            foreach (var (key, stream) in new List<KeyValuePair<(int, byte), int>>(streamIndices))
            {
                if (key.Item1 != connection) continue;
                streamIndices.Remove(key);
                Free(ref streams.ElementAt(stream));
                freeStreams.Push(stream);
            }
        }

        public void Dispose()
        {
            foreach (int stream in streamIndices.Values) Free(ref streams.ElementAt(stream));
            groupStreams.Dispose();
            streams.Dispose();
            usedStreams.Dispose();
            packets.Dispose();
            staged.Dispose();
            raw.Dispose();
            blocks.Dispose();
            blockReferences.Dispose();
            messages.Dispose();
            compressed.Dispose();
            output.Dispose();
            sharedBlocks.Dispose();
        }

        private void Add(int connection, byte lane, bool reliable, C3NetworkPacketKind kind, uint shared,
            byte* payload, int stagedStart, int length)
        {
            var key = (connection, lane, reliable);
            if (!groupIndices.TryGetValue(key, out int group))
            {
                group = groups.Count;
                groups.Add(key);
                groupIndices.Add(key, group);
                groupStreams.Add(reliable ? StreamOf(connection, lane) : -1);
            }

            packets.Add(new Packet
            {
                Group = group,
                Order = packets.Length,
                Kind = (byte)kind,
                Shared = shared,
                Payload = payload,
                Staged = stagedStart,
                Length = length
            });
        }

        private int StreamOf(int connection, byte lane)
        {
            if (streamIndices.TryGetValue((connection, lane), out int stream)) return stream;
            var state = new Stream
            {
                Bytes = new UnsafeList<byte>(4 * C3Lz4.MaximumOffset, Allocator.Persistent),
                Hashes = (int*)UnsafeUtility.Malloc(sizeof(int) << C3Lz4.StreamHashLog, 16, Allocator.Persistent)
            };
            UnsafeUtility.MemSet(state.Hashes, 0xFF, sizeof(int) << C3Lz4.StreamHashLog);
            if (freeStreams.TryPop(out stream))
            {
                streams[stream] = state;
            }
            else
            {
                stream = streams.Length;
                streams.Add(state);
            }

            streamIndices.Add((connection, lane), stream);
            return stream;
        }

        private static void Free(ref Stream stream)
        {
            stream.Bytes.Dispose();
            UnsafeUtility.Free(stream.Hashes, Allocator.Persistent);
            stream.Hashes = null;
        }

        private ref UnsafeList<byte> StreamBytes(int stream) =>
            ref stream >= 0 ? ref streams.ElementAt(stream).Bytes : ref *raw.GetUnsafeList();

        private void BeginMessage(int group) => messages.Add(new Message
        {
            Group = group,
            FirstReference = blockReferences.Length
        });

        private void EndMessage()
        {
            Message message = messages[messages.Length - 1];
            message.ReferenceCount = blockReferences.Length - message.FirstReference;
            messages[messages.Length - 1] = message;
        }

        private void EndBlock(ref int local, int stream)
        {
            if (local < 0) return;
            blockReferences.Add(AddBlock(stream, local, StreamBytes(stream).Length - local));
            local = -1;
        }

        private int AddBlock(int stream, int start, int length)
        {
            blocks.Add(new Block { Stream = stream, Start = start, Length = length });
            return blocks.Length - 1;
        }

        private void WritePacket(ref UnsafeList<byte> bytes, Packet packet)
        {
            bytes.Add(packet.Kind);
            for (uint value = (uint)packet.Length; ; value >>= 7)
            {
                if (value < 0x80)
                {
                    bytes.Add((byte)value);
                    break;
                }

                bytes.Add((byte)(value & 0x7F | 0x80));
            }

            byte* payload = packet.Payload != null ? packet.Payload : staged.GetUnsafeReadOnlyPtr() + packet.Staged;
            bytes.AddRange(payload, packet.Length);
        }

        private static void WriteLength(NativeList<byte> bytes, uint value)
        {
            for (; value >= 0x80; value >>= 7) bytes.Add((byte)(value & 0x7F | 0x80));
            bytes.Add((byte)value);
        }

        internal static bool Fits(int payload) => Framed(payload) <= C3NetworkBatch.MessagePacketBytes;

        private static int Framed(int payload) => 1 + VarSize((uint)payload) + payload;

        private static int VarSize(uint value)
        {
            int size = 1;
            for (; value >= 0x80; value >>= 7) size++;
            return size;
        }

        [BurstCompile]
        private struct CompressBlocksJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<byte> Raw;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Compressed;
            [NativeDisableParallelForRestriction] public NativeArray<Block> Blocks;

            public void Execute(int index)
            {
                Block block = Blocks[index];
                if (block.Stream >= 0) return;
                block.Stored = -1;
                if (block.Length >= C3NetworkBatch.CompressionThreshold)
                {
                    int* hashes = stackalloc int[C3Lz4.HashEntries];
                    int length = C3Lz4.Compress((byte*)Raw.GetUnsafeReadOnlyPtr() + block.Start, block.Length,
                        (byte*)Compressed.GetUnsafePtr() + block.Output, C3Lz4.Bound(block.Length), hashes);
                    if (length > 0 && length < block.Length) block.Stored = length;
                }

                Blocks[index] = block;
            }
        }

        // Each stream's blocks in order: a block matches the ones before it.
        [BurstCompile]
        private struct CompressStreamsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Stream> Streams;
            [ReadOnly] public NativeArray<int3> Used;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Compressed;
            [NativeDisableParallelForRestriction] public NativeArray<Block> Blocks;

            public void Execute(int index)
            {
                int stream = Used[index].x;
                Stream state = Streams[stream];
                for (int blockIndex = Used[index].y; blockIndex < Used[index].z; blockIndex++)
                {
                    Block block = Blocks[blockIndex];
                    if (block.Stream != stream) continue;
                    int length = C3Lz4.CompressRange(state.Bytes.Ptr, block.Start, block.Start + block.Length,
                        (byte*)Compressed.GetUnsafePtr() + block.Output, C3Lz4.Bound(block.Length), state.Hashes,
                        C3Lz4.StreamHashLog);
                    block.Stored = length > 0 && length < block.Length ? length : -1;
                    Blocks[blockIndex] = block;
                }
            }
        }

        // A reliable connection lane's stream: its bytes, the window the next
        // block may match plus this tick's, and the hash of their positions.
        private struct Stream
        {
            public UnsafeList<byte> Bytes;
            public int* Hashes;
        }

        private struct Packet
        {
            public int Group;
            public int Order;
            public byte Kind;
            public uint Shared;
            public byte* Payload;
            public int Staged;
            public int Length;
        }

        private struct Block
        {
            // The stream holding the block's packets, or -1 for an
            // independent block.
            public int Stream;
            public int Start;
            public int Length;
            public int Output;
            // The LZ4 block's length, or -1 when the block is stored.
            public int Stored;
        }

        private struct Message
        {
            public int Group;
            public int FirstReference;
            public int ReferenceCount;
            public int Start;
            public int Length;
        }

        private struct GroupOrder : IComparer<Packet>
        {
            public int Compare(Packet left, Packet right)
            {
                int group = left.Group.CompareTo(right.Group);
                return group != 0 ? group : left.Order.CompareTo(right.Order);
            }
        }
    }
}
