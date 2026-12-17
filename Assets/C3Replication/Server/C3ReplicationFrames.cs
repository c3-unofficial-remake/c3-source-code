// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using C3Net;
using C3World;

namespace C3Replication
{
    // Replication and movement frames built from records encoded once a tick: a connection's frame copies the encodings it
    // gets, and connections that get the same encodings share the frame's
    // batches. Interest, congestion and redaction choose a connection's encodings
    // before they reach here, so only identical content is ever shared.
    // Shared batches carry a shared key, so the transport compresses each
    // once (C3NetworkBatcher).
    internal sealed class C3ReplicationFrames : IDisposable
    {
        private C3WireWriter shared = new(4096, Allocator.Persistent);
        private C3WireWriter local = new(1024, Allocator.Persistent);
        private C3WireWriter payloads = new(4096, Allocator.Persistent);
        private NativeList<Segment> segments = new(256, Allocator.Persistent);
        private NativeList<Segment> sentSegments = new(256, Allocator.Persistent);
        // Start and length of each sent batch in payloads.
        private NativeList<int2> batches = new(16, Allocator.Persistent);
        // The packets that first sent each batch, which take the batch's
        // shared key once another connection reuses it; zero until then.
        private NativeList<Entity> batchPackets = new(16, Allocator.Persistent);
        private NativeList<uint> batchKeys = new(16, Allocator.Persistent);
        private NativeList<SentFrame> sentFrames = new(16, Allocator.Persistent);
        private NativeList<int> ends = new(4, Allocator.Persistent);
        private NativeReference<int> found = new(Allocator.Persistent);
        // A datagram connection's items (C3StateDatagram), with the entity
        // each is for.
        private NativeList<Item> items = new(256, Allocator.Persistent);
        private C3WireWriter datagram = new(C3StateDatagram.MaximumBytes, Allocator.Persistent);

        // The tick's encodings, for every connection.
        public ref C3WireWriter Shared => ref shared;

        // The current connection's own encodings.
        public ref C3WireWriter Local => ref local;

        public int Count => segments.Length;

        // Frames that reused another connection's batches.
        public int SharedFrames { get; private set; }

        public void BeginTick()
        {
            shared.Clear();
            payloads.Clear();
            sentSegments.Clear();
            batches.Clear();
            batchPackets.Clear();
            batchKeys.Clear();
            sentFrames.Clear();
        }

        public void BeginFrame()
        {
            local.Clear();
            segments.Clear();
            items.Clear();
        }

        public int ItemCount => items.Length;

        public void AddSharedItem(int2 encoding, byte tag, ulong entityId) => items.Add(new Item
        {
            Start = encoding.x, Length = encoding.y, Shared = true, Tag = tag, EntityId = entityId
        });

        // Adds what Local gained since start as an item.
        public void AddLocalItem(int start, byte tag, ulong entityId) => items.Add(new Item
        {
            Start = start, Length = local.Length - start, Tag = tag, EntityId = entityId
        });

        public ulong ItemEntity(int item) => items[item].EntityId;

        public byte ItemTag(int item) => items[item].Tag;

        // The items as at most datagrams datagrams, each as many as fit,
        // under the next sequences; each datagram's entities go to entities,
        // and its sequence, first entity, entity count and bytes to sent.
        // Returns the first item not sent.
        public int SendDatagrams(EntityManager entityManager, int peerId, ulong tick, uint ticksPerSecond,
            ref ushort sequence, int datagrams, NativeList<ulong> entities, NativeList<int4> sent)
        {
            int first = 0;
            for (; first < items.Length && datagrams-- > 0;)
            {
                int end = first;
                int bytes = C3StateDatagram.HeaderBytes;
                while (end < items.Length &&
                       (end == first || bytes + 1 + items[end].Length <= C3StateDatagram.MaximumBytes))
                {
                    bytes += 1 + items[end].Length;
                    end++;
                }

                datagram.Clear();
                datagram.WriteFixedUInt16(sequence);
                datagram.WriteVarUInt64(tick);
                datagram.WriteVarUInt32(ticksPerSecond);
                datagram.WriteVarUInt32((uint)(end - first));
                int firstEntity = entities.Length;
                for (int index = first; index < end; index++)
                {
                    Item item = items[index];
                    datagram.WriteByte(item.Tag);
                    datagram.WriteBytes((item.Shared ? shared : local).AsArray().AsReadOnlySpan()
                        .Slice(item.Start, item.Length));
                    entities.Add(item.EntityId);
                }

                C3NetworkOutbox.Enqueue(entityManager, C3NetworkPacketKind.StateDatagram, C3NetworkTarget.Peer, peerId, ref datagram);
                sent.Add(new int4(sequence, firstEntity, end - first, datagram.Length));
                sequence++;
                first = end;
            }

            return first;
        }

        public void AddShared(int2 encoding) =>
            segments.Add(new Segment { Start = encoding.x, Length = encoding.y, Shared = true });

        public void AddShared(NativeArray<int2> encodings) =>
            new AddSharedJob { Segments = segments, Encodings = encodings }.Run();

        // Adds what Local gained since start.
        public void AddLocal(int start) =>
            segments.Add(new Segment { Start = start, Length = local.Length - start });

        // Batches of at most perBatch encodings and
        // C3ReplicationProtocol.MaximumBatchBytes of them, each headed by the
        // tick, the rate, its index, the batch count and its encoding count.
        // An empty frame is one empty batch when sendEmpty, else nothing.
        public void Send(
            EntityManager entityManager,
            int peerId,
            C3NetworkPacketKind kind,
            int perBatch,
            ulong tick,
            uint ticksPerSecond,
            bool sendEmpty)
        {
            int count = segments.Length;
            new PlanJob
            {
                Segments = segments.AsArray(),
                SentSegments = sentSegments.AsArray(),
                SentFrames = sentFrames.AsArray(),
                Kind = kind,
                PerBatch = perBatch,
                Ends = ends,
                Found = found
            }.Run();
            int batchCount = ends.Length;
            if (batchCount == 0)
            {
                if (!sendEmpty) return;
                batchCount = 1;
            }

            int sent = found.Value;
            bool allShared = sent != NotShared;
            int firstBatch;
            if (sent >= 0)
            {
                SharedFrames++;
                SentFrame frame = sentFrames[sent];
                firstBatch = frame.FirstBatch;
                for (int batch = firstBatch; batch < firstBatch + frame.BatchCount; batch++)
                {
                    if (batchKeys[batch] != 0) continue;
                    batchKeys[batch] = C3NetworkOutbox.NextSharedKey(entityManager.World);
                    C3OutboundNetworkPacket packet =
                        entityManager.GetComponentData<C3OutboundNetworkPacket>(batchPackets[batch]);
                    packet.Shared = batchKeys[batch];
                    entityManager.SetComponentData(batchPackets[batch], packet);
                }
            }
            else
            {
                firstBatch = batches.Length;
                new AssembleBatchesJob
                {
                    Payloads = payloads,
                    Batches = batches,
                    Shared = shared.AsArray(),
                    Local = local.AsArray(),
                    Segments = segments.AsArray(),
                    Ends = ends.AsArray(),
                    Tick = tick,
                    TicksPerSecond = ticksPerSecond,
                    BatchCount = batchCount
                }.Run();

                if (allShared)
                {
                    sentFrames.Add(new SentFrame
                    {
                        Kind = kind,
                        FirstSegment = sentSegments.Length,
                        SegmentCount = count,
                        FirstBatch = firstBatch,
                        BatchCount = batchCount
                    });
                    sentSegments.AddRange(segments.AsArray());
                }
            }

            using var packets = new NativeArray<Entity>(batchCount, Allocator.TempJob);
            using var keys = new NativeArray<uint>(batchCount, Allocator.TempJob);
            if (sent >= 0) NativeArray<uint>.Copy(batchKeys.AsArray(), firstBatch, keys, 0, batchCount);
            C3NetworkOutbox.Enqueue(entityManager, kind, peerId, payloads.AsArray(),
                batches.AsArray().GetSubArray(firstBatch, batchCount), keys, packets);
            if (sent >= 0) return;
            batchPackets.AddRange(packets);
            batchKeys.AddRange(keys);
        }

        // Found when the frame has local encodings, so cannot be shared.
        private const int NotShared = -2;

        // The frame's batch ends: at most perBatch encodings and
        // C3ReplicationProtocol.MaximumBatchBytes of them each. Found is the
        // frame sent this tick with the same encodings in the same order,
        // -1 for none, or NotShared.
        [BurstCompile]
        private struct PlanJob : IJob
        {
            [ReadOnly] public NativeArray<Segment> Segments;
            [ReadOnly] public NativeArray<Segment> SentSegments;
            [ReadOnly] public NativeArray<SentFrame> SentFrames;
            public C3NetworkPacketKind Kind;
            public int PerBatch;
            public NativeList<int> Ends;
            public NativeReference<int> Found;

            public void Execute()
            {
                var sizes = new NativeArray<int>(Segments.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                bool allShared = true;
                for (int index = 0; index < sizes.Length; index++)
                {
                    sizes[index] = Segments[index].Length;
                    allShared &= Segments[index].Shared;
                }

                Ends.Clear();
                for (int first = 0; first < sizes.Length; first = Ends[Ends.Length - 1])
                    Ends.Add(C3ReplicationProtocol.BatchEnd(sizes.AsReadOnlySpan(), first, PerBatch));
                Found.Value = allShared ? FindSent() : NotShared;
            }

            private int FindSent()
            {
                for (int candidate = 0; candidate < SentFrames.Length; candidate++)
                {
                    SentFrame frame = SentFrames[candidate];
                    if (frame.Kind != Kind || frame.SegmentCount != Segments.Length) continue;
                    bool same = true;
                    for (int index = 0; same && index < Segments.Length; index++)
                    {
                        Segment sent = SentSegments[frame.FirstSegment + index];
                        same = sent.Start == Segments[index].Start && sent.Length == Segments[index].Length;
                    }

                    if (same) return candidate;
                }

                return -1;
            }
        }

        public void Dispose()
        {
            shared.Dispose();
            local.Dispose();
            payloads.Dispose();
            segments.Dispose();
            sentSegments.Dispose();
            batches.Dispose();
            batchPackets.Dispose();
            batchKeys.Dispose();
            sentFrames.Dispose();
            ends.Dispose();
            found.Dispose();
            items.Dispose();
            datagram.Dispose();
        }

        [BurstCompile]
        private struct AddSharedJob : IJob
        {
            public NativeList<Segment> Segments;
            [ReadOnly] public NativeArray<int2> Encodings;

            public void Execute()
            {
                foreach (int2 encoding in Encodings)
                    Segments.Add(new Segment { Start = encoding.x, Length = encoding.y, Shared = true });
            }
        }

        // The frame's batches, each its header, then the copied encodings;
        // with no ends, one empty batch.
        [BurstCompile]
        private struct AssembleBatchesJob : IJob
        {
            public C3WireWriter Payloads;
            public NativeList<int2> Batches;
            [ReadOnly] public NativeArray<byte> Shared;
            [ReadOnly] public NativeArray<byte> Local;
            [ReadOnly] public NativeArray<Segment> Segments;
            [ReadOnly] public NativeArray<int> Ends;
            public ulong Tick;
            public uint TicksPerSecond;
            public int BatchCount;

            public void Execute()
            {
                for (int batchIndex = 0; batchIndex < BatchCount; batchIndex++)
                {
                    int first = batchIndex == 0 ? 0 : Ends[batchIndex - 1];
                    int end = Ends.Length == 0 ? 0 : Ends[batchIndex];
                    int start = Payloads.Length;
                    new C3FrameHeader
                    {
                        Tick = Tick, TicksPerSecond = TicksPerSecond, BatchIndex = (uint)batchIndex,
                        BatchCount = (uint)BatchCount, Records = (uint)(end - first)
                    }.Marshal(ref Payloads);
                    for (int index = first; index < end; index++)
                    {
                        Segment segment = Segments[index];
                        Payloads.WriteBytes((segment.Shared ? Shared : Local).GetSubArray(segment.Start, segment.Length));
                    }
                    Batches.Add(new int2(start, Payloads.Length - start));
                }
            }
        }

        private struct Segment
        {
            public int Start;
            public int Length;
            public bool Shared;
        }

        private struct Item
        {
            public int Start;
            public int Length;
            public bool Shared;
            public byte Tag;
            public ulong EntityId;
        }

        private struct SentFrame
        {
            public C3NetworkPacketKind Kind;
            public int FirstSegment;
            public int SegmentCount;
            public int FirstBatch;
            public int BatchCount;
        }
    }
}
