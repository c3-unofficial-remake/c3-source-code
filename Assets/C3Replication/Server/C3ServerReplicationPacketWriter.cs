// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using C3World;

namespace C3Replication
{
    internal static class C3ServerReplicationPacketWriter
    {
        public static void SendSnapshotBegin(
            EntityManager entityManager,
            int peerId,
            ulong snapshotId,
            C3SimulationClock clock,
            int entityCount,
            int batchCount)
        {
            C3WireWriter writer = new(32, Allocator.Temp);
            try
            {
                new C3SnapshotBeginHeader
                {
                    SnapshotId = snapshotId, Tick = clock.Tick, TicksPerSecond = clock.TicksPerSecond,
                    Entities = checked((uint)entityCount), Batches = checked((uint)batchCount)
                }.Marshal(ref writer);
                EnqueueForPeer(
                    entityManager,
                    peerId,
                    C3NetworkPacketKind.EntitySnapshotBegin,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        public static void SendSnapshotBatch(
            EntityManager entityManager,
            int peerId,
            ulong snapshotId,
            int batchIndex,
            IReadOnlyList<C3ReplicaStateRecord> records,
            int firstRecord,
            int recordCount)
        {
            C3WireWriter writer = new(32 + recordCount * 112, Allocator.Temp);
            try
            {
                new C3SnapshotBatchHeader
                {
                    SnapshotId = snapshotId, BatchIndex = checked((uint)batchIndex), Records = checked((uint)recordCount)
                }.Marshal(ref writer);
                for (int index = 0; index < recordCount; index++)
                {
                    records[firstRecord + index].Marshal(ref writer);
                }

                EnqueueForPeer(
                    entityManager,
                    peerId,
                    C3NetworkPacketKind.EntitySnapshotBatch,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        public static void SendSnapshotEnd(
            EntityManager entityManager,
            int peerId,
            ulong snapshotId)
        {
            C3WireWriter writer = new(10, Allocator.Temp);
            try
            {
                new C3SnapshotEndHeader { SnapshotId = snapshotId }.Marshal(ref writer);
                EnqueueForPeer(
                    entityManager,
                    peerId,
                    C3NetworkPacketKind.EntitySnapshotEnd,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        public static void SendEventBatch(
            EntityManager entityManager,
            int peerId,
            IReadOnlyList<C3ReplicatedEvent> events,
            int firstEvent,
            int eventCount)
        {
            C3WireWriter writer = new(8 + eventCount * 48, Allocator.Temp);
            try
            {
                writer.WriteVarUInt32(checked((uint)eventCount));
                C3ReplicatedEvent previous = default;
                for (int index = 0; index < eventCount; index++)
                {
                    C3ReplicatedEvent value = events[firstEvent + index];
                    value.Marshal(ref writer, previous);
                    previous = value;
                }

                EnqueueForPeer(
                    entityManager,
                    peerId,
                    C3NetworkPacketKind.EventBatch,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        public static void SendResourceState(
            EntityManager entityManager,
            int peerId,
            C3PlayerResourceLedger ledger,
            ulong serverTick)
        {
            C3WireWriter writer = new(48, Allocator.Temp);
            try
            {
                C3ResourceStateCodec.Marshal(ledger, serverTick, ref writer);
                EnqueueForPeer(
                    entityManager,
                    peerId,
                    C3NetworkPacketKind.ResourceState,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        // The connection's view became the whole map, or stopped being it.
        public static void SendFogRevealed(
            EntityManager entityManager,
            int peerId,
            bool revealed)
        {
            C3WireWriter writer = new(1, Allocator.Temp);
            try
            {
                writer.WriteBoolean(revealed);
                EnqueueForPeer(
                    entityManager,
                    peerId,
                    C3NetworkPacketKind.FogRevealed,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void EnqueueForPeer(
            EntityManager entityManager,
            int peerId,
            C3NetworkPacketKind kind,
            ref C3WireWriter writer)
        {
            C3NetworkOutbox.Enqueue(
                entityManager,
                kind,
                C3NetworkTarget.Peer,
                peerId,
                ref writer);
        }
    }
}
