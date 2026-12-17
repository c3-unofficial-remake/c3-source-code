// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using C3Net;
using C3World;

namespace C3Replication
{
    // The state lane's datagrams on a network client (C3StateDatagram).
    // Datagrams apply in sequence order: a late one is dropped and not
    // acked, so the server counts it lost. Their records may overtake the
    // reliable frames that spawn or remove an entity: a record for an entity
    // not received yet waits for its spawn, one older than the entity's last
    // spawn or combat removal is dropped, and one whose entity is gone by
    // the time it is due is skipped. A datagram with an item for an entity
    // whose spawn has not come is applied but not acked: the item may never
    // land, so the server counts the datagram lost and brings the entity up
    // to date once it holds it.
    public partial class C3ClientReplicationReceiveSystem
    {
        // A record waits this long for its entity's spawn.
        private const ulong WaitingTicks = 64;

        // Due datagram records by tick, from datagramHead on.
        private readonly List<C3TimedReplicaStateRecord> datagramStateRecords = new();
        private int datagramHead;
        private const int CompactedRecords = 1024;
        private readonly List<C3TimedReplicaStateRecord> waitingRecords = new();
        // Per entity, the tick of its last spawn or combat removal: an older
        // datagram record would undo it.
        private readonly Dictionary<ulong, ulong> recordFloors = new();
        private bool datagramReceived;
        private ushort newestDatagram;
        private C3DatagramAcks acks;
        private bool ackDue;
        private int unackedDatagrams;

        private void ForgetDatagrams()
        {
            datagramStateRecords.Clear();
            datagramHead = 0;
            waitingRecords.Clear();
            recordFloors.Clear();
            datagramReceived = false;
            acks = default;
            ackDue = false;
        }

        // A reliable record moves the floor its entity's datagram records
        // must reach.
        private void FloorRecords(in C3ReplicaStateRecord record, ulong tick)
        {
            switch (record.Kind)
            {
                case C3ReplicaStateRecordKind.Spawn:
                case C3ReplicaStateRecordKind.CombatStateRemoved:
                    recordFloors[record.EntityId] = tick;
                    break;
                case C3ReplicaStateRecordKind.Despawn:
                case C3ReplicaStateRecordKind.LeaveInterest:
                    recordFloors.Remove(record.EntityId);
                    break;
            }
        }

        private void ApplyStateDatagram(ref C3WireReader reader)
        {
            C3ClientReplicationState state = ReplicationState();
            ushort sequence = reader.ReadFixedUInt16();
            ulong tick = reader.ReadVarUInt64();
            uint ticksPerSecond = reader.ReadVarUInt32();
            uint count = reader.ReadVarUInt32();
            if (ticksPerSecond == 0 || ticksPerSecond > ushort.MaxValue || count == 0 ||
                count > C3ReplicationProtocol.MaximumRecordsPerBatch)
            {
                throw new C3WireFormatException("The state datagram header is invalid.");
            }

            // Before the snapshot, or late: not applied, so not acked.
            if (state.Phase is not (C3ClientReplicationPhase.Active or
                    C3ClientReplicationPhase.MaterializingEntitySnapshot) ||
                datagramReceived && !C3StateDatagram.Newer(sequence, newestDatagram))
            {
                return;
            }

            bool whole = true;
            for (uint index = 0; index < count; index++)
            {
                switch (reader.ReadByte())
                {
                    case C3StateDatagram.Record:
                    {
                        C3ReplicaStateRecord record = C3ReplicaStateRecord.Unmarshal(ref reader);
                        if (record.Kind is not (C3ReplicaStateRecordKind.UnitActivity or
                            C3ReplicaStateRecordKind.CombatState))
                        {
                            throw new C3WireFormatException($"A state datagram holds a {record.Kind} record.");
                        }

                        whole &= Holds(record.EntityId);
                        ReceiveDatagramRecord(new C3TimedReplicaStateRecord(tick, record));
                        break;
                    }
                    case C3StateDatagram.Key:
                    {
                        ulong entityId = reader.ReadVarUInt64();
                        if (entityId == 0) throw new C3WireFormatException("The movement key entity ID is invalid.");
                        movementPath.Clear();
                        C3MovementKey key = C3MovementKey.Unmarshal(ref reader, tick, movementPath);
                        whole &= Holds(entityId);
                        if (!TryAddMovementKey(entityId, key, movementPath, datagram: true))
                            pendingMovementKeys.Add(new PendingMovementKey(entityId, key, movementPath.ToArray(),
                                datagram: true));
                        break;
                    }
                    default:
                        throw new C3WireFormatException("A state datagram item has an unknown tag.");
                }
            }

            reader.EnsureComplete();
            newestDatagram = sequence;
            datagramReceived = true;
            if (whole)
            {
                acks.Applied(sequence);
                ackDue = true;
            }

            // The server sent it after completing the tick, as it does a
            // movement frame.
            if (state.Phase == C3ClientReplicationPhase.Active) ApplyClock(tick, checked((ushort)ticksPerSecond));
            // An ack reaches History datagrams back: a burst gets one every
            // half of that, so none goes unacked.
            if (whole && ++unackedDatagrams >= C3StateDatagram.History / 2) SendAck();
        }

        private bool Holds(ulong entityId) =>
            entitiesById.ContainsKey(entityId) || pendingSpawnTicks.ContainsKey(entityId) ||
            pendingSnapshotEntityIds.Contains(entityId);

        private void ReceiveDatagramRecord(in C3TimedReplicaStateRecord timed)
        {
            ulong id = timed.Record.EntityId;
            if (!Holds(id))
            {
                waitingRecords.Add(timed);
                return;
            }

            if (recordFloors.TryGetValue(id, out ulong floor) && timed.Tick < floor) return;
            C3ReplicaStateRecord record = timed.Record;
            if (record.Kind == C3ReplicaStateRecordKind.CombatState)
            {
                // A change over a record that never came, or one that does
                // not fit the record it lands on because one between was
                // lost, stays out: the server saw that loss and refreshes
                // the entity whole.
                C3ReplicatedCombatState combat = record.Combat;
                if (record.CombatFields != C3CombatFields.All)
                {
                    if (!receivedCombat.TryGetValue(id, out C3ReplicatedCombatState previous)) return;
                    combat = C3ReplicatedCombatState.Merge(previous, combat, record.CombatFields);
                }

                if (!combat.IsValid) return;
                receivedCombat[id] = combat;
                record = C3ReplicaStateRecord.CombatStateTrack(id, combat);
            }

            int at = datagramStateRecords.Count;
            while (at > datagramHead && datagramStateRecords[at - 1].Tick > timed.Tick) at--;
            datagramStateRecords.Insert(at, new C3TimedReplicaStateRecord(timed.Tick, record));
        }

        // Waiting records whose entity has come, in order; those that waited
        // too long go.
        private void ReleaseWaitingRecords()
        {
            if (waitingRecords.Count == 0) return;
            ulong latest = EntityManager.GetComponentData<C3ReplicaClock>(clockEntity).LatestServerTick;
            int kept = 0;
            for (int index = 0; index < waitingRecords.Count; index++)
            {
                C3TimedReplicaStateRecord timed = waitingRecords[index];
                if (Holds(timed.Record.EntityId)) ReceiveDatagramRecord(timed);
                else if (timed.Tick + WaitingTicks >= latest) waitingRecords[kept++] = timed;
            }

            waitingRecords.RemoveRange(kept, waitingRecords.Count - kept);
        }

        private void SendAck()
        {
            if (!ackDue) return;
            ackDue = false;
            unackedDatagrams = 0;
            C3WireWriter writer = new(C3StateDatagram.AckBytes, Allocator.Temp);
            try
            {
                writer.WriteFixedUInt16(acks.Newest);
                writer.WriteFixedUInt32((uint)acks.History);
                writer.WriteFixedUInt32((uint)(acks.History >> 32));
                C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.StateAck, C3NetworkTarget.Server, 0, ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }

        // The next datagram record due at the view tick, if it is due before
        // the next reliable one.
        private bool TryTakeDatagramRecord(double viewTick, out C3TimedReplicaStateRecord timed)
        {
            timed = default;
            if (datagramHead == datagramStateRecords.Count) return false;
            C3TimedReplicaStateRecord next = datagramStateRecords[datagramHead];
            if (next.Tick > viewTick || pendingStateRecords.Count != 0 && pendingStateRecords.Peek().Tick <= next.Tick)
                return false;

            timed = next;
            if (++datagramHead == datagramStateRecords.Count)
            {
                datagramStateRecords.Clear();
                datagramHead = 0;
            }
            // Records for later ticks keep arriving, so the list rarely
            // drains in a busy match: drop the taken half before the list
            // grows without end.
            else if (datagramHead >= CompactedRecords && datagramHead * 2 >= datagramStateRecords.Count)
            {
                datagramStateRecords.RemoveRange(0, datagramHead);
                datagramHead = 0;
            }

            return true;
        }
    }
}
