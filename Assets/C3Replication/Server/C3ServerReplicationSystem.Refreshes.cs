// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Profiling;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    // Stale entities: while a connection's link is
    // congested, or a datagram that carried them is lost, an entity's live
    // records wait, and it comes up to date once the link is not congested,
    // a budget of entities per tick.
    public partial class C3ServerReplicationSystem
    {
        // Entities brought up to date per connection and tick: about 5 KiB.
        private const int RefreshesPerTick = 64;

        private EntityQuery inboundPackets;
        private NativeList<ulong> refreshes;
        private static readonly ProfilerMarker RefreshesMarker = new("C3.Replication.Refreshes");

        private void CreateRefreshes()
        {
            inboundPackets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3InboundNetworkPacket, C3NetworkByte>()
                .Build(this);
            refreshes = new NativeList<ulong>(RefreshesPerTick, Allocator.Persistent);
        }

        private void DestroyRefreshes()
        {
            if (refreshes.IsCreated) refreshes.Dispose();
        }

        private void ReceiveAcks()
        {
            if (inboundPackets.IsEmpty)
            {
                return;
            }

            using NativeArray<Entity> packets = inboundPackets.ToEntityArray(Allocator.Temp);
            foreach (Entity packet in packets)
            {
                C3InboundNetworkPacket envelope = EntityManager.GetComponentData<C3InboundNetworkPacket>(packet);
                if (envelope.Kind is not (C3NetworkPacketKind.StateAck or C3NetworkPacketKind.ReplicaResync) ||
                    !EntityManager.HasComponent<C3NetworkConnection>(envelope.SourceConnection))
                {
                    continue;
                }

                if (envelope.Kind == C3NetworkPacketKind.ReplicaResync)
                {
                    ReceiveResync(packet, EntityManager.GetComponentData<C3NetworkConnection>(
                        envelope.SourceConnection).PeerId);
                    continue;
                }

                try
                {
                    C3WireReader ack = new(EntityManager.GetBuffer<C3NetworkByte>(packet));
                    ushort newest = ack.ReadFixedUInt16();
                    ulong history = ack.ReadFixedUInt32() | (ulong)ack.ReadFixedUInt32() << 32;
                    ack.EnsureComplete();
                    ReceiveAck(EntityManager.GetComponentData<C3NetworkConnection>(envelope.SourceConnection).PeerId,
                        newest, history, SystemAPI.GetSingleton<C3SimulationClock>().Tick);
                }
                catch (C3WireFormatException)
                {
                    // A malformed ack acks nothing.
                }
            }
        }

        private readonly List<ulong> resyncIds = new();

        // The entities a relaxed client dropped records of go stale, walkers'
        // paths too, so the refresh brings their tracks and an exact key.
        // A request past the connection's limits is dropped
        // (C3ReplicationPeer.TakeResyncId, TakeFullResync).
        private void ReceiveResync(Entity packet, int peerId)
        {
            if (!peers.TryGetValue(peerId, out C3ReplicationPeer peer) || !peer.Live) return;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            try
            {
                C3WireReader reader = new(EntityManager.GetBuffer<C3NetworkByte>(packet));
                C3ReplicaResync.Read(ref reader, resyncIds);
            }
            catch (C3WireFormatException)
            {
                // A malformed request asks for nothing.
                return;
            }

            NativeHashSet<ulong> known = peer.Known;
            if (resyncIds.Count == 0)
            {
                if (!peer.TakeFullResync(clock.Tick, clock.TicksPerSecond)) return;
                foreach (ulong id in known) Resync(peer, id);
                return;
            }

            foreach (ulong id in resyncIds)
            {
                if (!peer.TakeResyncId(clock.Tick)) return;
                if (known.Contains(id)) Resync(peer, id);
            }
        }

        private void Resync(C3ReplicationPeer peer, ulong id)
        {
            peer.Stale.Add(id);
            if (currentEntities.TryGetValue(id, out Entity entity) && movementPublicationIndex.ContainsKey(entity))
                peer.PathStale.Add(id);
        }

        private ulong SeenBy(Entity field) =>
            Vision.VisibleTeams(EntityManager.GetComponentData<LocalTransform>(field).Position.xz);

        // Sight only changes when cells flip or the view does: the fields
        // the connection sees again get their crop as it is now.
        private void AppendSightedFields(C3ReplicationPeer peer, ulong view, NativeHashSet<ulong> knownEntities)
        {
            NativeHashSet<ulong> fogged = peer.Fogged;
            if (fogged.IsEmpty)
            {
                return;
            }

            refreshes.Clear();
            foreach (ulong id in fogged)
            {
                if (!knownEntities.Contains(id) || !currentEntities.TryGetValue(id, out Entity field))
                {
                    refreshes.Add(id);
                    continue;
                }

                if (view != ulong.MaxValue && (SeenBy(field) & view) == 0) continue;
                refreshes.Add(id);
                peerStateRecords.Add(C3ReplicaStateRecord.SurfaceResourceState(id,
                    StateEncoder.CreateSurfaceResourceState(field)));
                peerStateRecords.Add(C3ReplicaStateRecord.FieldGrowthState(id,
                    StateEncoder.CreateFieldGrowthState(field)));
            }

            foreach (ulong id in refreshes) fogged.Remove(id);
        }

        // Up to RefreshesPerTick stale entities get their current combat and
        // activity records and an exact movement key.
        private void AppendRefreshes(C3ReplicationPeer peer, NativeHashSet<ulong> knownEntities)
        {
            NativeHashSet<ulong> stale = peer.Stale;
            if (stale.IsEmpty)
            {
                return;
            }

            using ProfilerMarker.AutoScope refreshScope = RefreshesMarker.Auto();
            refreshes.Clear();
            foreach (ulong id in stale)
            {
                if (refreshes.Length == RefreshesPerTick) break;
                refreshes.Add(id);
            }

            foreach (ulong id in refreshes)
            {
                stale.Remove(id);
                if (!knownEntities.Contains(id) || !currentEntities.TryGetValue(id, out Entity entity))
                {
                    continue;
                }

                if (EntityManager.HasComponent<C3ReplicatedCombatState>(entity))
                {
                    peerStateRecords.Add(C3ReplicaStateRecord.CombatStateTrack(id,
                        EntityManager.GetComponentData<C3ReplicatedCombatState>(entity)));
                }

                if (EntityManager.HasComponent<C3ReplicatedUnitActivityStep>(entity))
                {
                    peerStateRecords.Add(C3ReplicaStateRecord.UnitActivityTrack(id,
                        EntityManager.GetComponentData<C3ReplicatedUnitActivityStep>(entity)));
                }

                if (!movementPublicationIndex.ContainsKey(entity)) continue;
                // A datagram connection's walker needs an exact key only when
                // one of its keys went missing, and gets it within its window.
                if (Pacing?.Paces(peer.PeerId) != true) movementCatchUp.Add(entity);
                else if (peer.PathStale.Contains(id)) peer.DatagramsToSend.LostWalkers.Add(id);
            }
        }
    }
}
