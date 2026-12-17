// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Navigation;
using Unity.Collections;
using Unity.Entities;
using C3Net;
using C3World;

namespace C3Replication
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    public partial class C3ServerContentStreamingSystem : SystemBase
    {
        private const int MaximumBootstrapBytes = 256 * 1024 * 1024;

        private EntityQuery connectionsSendingBootstrap;
        private EntityQuery inboundPackets;
        private byte[]? outboundBootstrap;
        // What goes on the transfer lane: the bootstrap packed (C3Lz4).
        private byte[]? packedBootstrap;
        private Action<int>? disconnectPeer;
        private IC3TransferLane? lane;
        // By peer: the bootstrap on its way, on the transfer lane.
        private readonly Dictionary<int, C3TransferSender> senders = new();
        private readonly HashSet<int> sending = new();
        private uint lastTransfer;
        // Packet entities are pooled, so only their arrival sequence can
        // distinguish new readiness from readiness already applied.
        private ulong readyReceivedThrough;

        protected override void OnCreate()
        {
            connectionsSendingBootstrap = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NetworkConnection, C3NetworkBootstrapSendState>()
                .Build(this);
            inboundPackets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3InboundNetworkPacket, C3NetworkByte>()
                .Build(this);
        }

        protected override void OnDestroy()
        {
        }

        protected override void OnUpdate()
        {
            ApplyReadyPackets();
            SendBootstrapChunks();
        }

        // See C3ServerPausedLoadingSystem.
        internal void UpdateWhilePaused()
        {
            ApplyReadyPackets();
            SendBootstrapChunks();
        }

        // The serialized replica bootstrap every joiner receives.
        internal byte[] Bootstrap => outboundBootstrap ?? throw new InvalidOperationException(
            "The server replica bootstrap is not configured.");

        internal void ConfigureServer(
            WorldBootstrap bootstrap,
            Action<int> disconnectPeer,
            IC3TransferLane transferLane)
        {
            this.disconnectPeer = disconnectPeer;
            lane = transferLane;
            configured = bootstrap;
            Pack(bootstrap, bootstrap.Blueprint);
        }

        // The editor's brush changed the terrain: the next joiner's bootstrap
        // carries it as it is then (current), so it starts on the terrain
        // every peer has; later patches reach it as they come.
        internal void TerrainEdited(Func<WorldTerrainBlueprint> current) => editedTerrain = current;

        private WorldBootstrap? configured;
        private Func<WorldTerrainBlueprint>? editedTerrain;

        private void Pack(WorldBootstrap bootstrap, CanonicalWorldBlueprint blueprint)
        {
            byte[] serializedBootstrap;
            C3WireWriter writer = new(1024, Allocator.Persistent);
            try
            {
                new C3ReplicaBootstrap(
                    bootstrap.Catalog,
                    blueprint,
                    bootstrap.StartRules.ResourceTransfers,
                    C3ReplicaNavigationObstacleOwner.From(bootstrap.Baseline),
                    bootstrap.Catalogs.Presets.PeaceEndTick(bootstrap.StartRules, bootstrap.Blueprint.Timing.SimulationTicksPerSecond),
                    bootstrap.StartRules.Cheats, bootstrap.StartRules.PaidWalls, bootstrap.StartRules.Victory,
                    bootstrap.Catalogs.Presets.TimeLimitEndTick(bootstrap.StartRules, bootstrap.Blueprint.Timing.SimulationTicksPerSecond),
                    bootstrap.StartRules.Downloads, bootstrap.StartRules.Helpers, bootstrap.StartRules.UnreachableConstructionForbidden, bootstrap.StartRules.Patrol)
                    .Marshal(ref writer, bootstrap.Catalogs);
                serializedBootstrap = writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }

            if (serializedBootstrap.Length == 0 ||
                serializedBootstrap.Length > MaximumBootstrapBytes)
            {
                throw new InvalidOperationException(
                    "The replica bootstrap exceeds the network size limit.");
            }

            outboundBootstrap = serializedBootstrap;
            packedBootstrap = C3Lz4.Pack(serializedBootstrap);
        }

        private void SendBootstrapChunks()
        {
            sending.Clear();
            if (!connectionsSendingBootstrap.IsEmpty)
            {
                byte[] bootstrap = packedBootstrap ?? throw new InvalidOperationException(
                    "The server replica bootstrap is not configured.");
                using NativeArray<Entity> connections =
                    connectionsSendingBootstrap.ToEntityArray(Allocator.Temp);
                foreach (Entity connection in connections)
                {
                    int peerId = EntityManager.GetComponentData<C3NetworkConnection>(connection).PeerId;
                    if (!senders.TryGetValue(peerId, out C3TransferSender sender))
                    {
                        if (editedTerrain != null && configured != null)
                        {
                            CanonicalWorldBlueprint blueprint = configured.Blueprint;
                            Pack(configured, new CanonicalWorldBlueprint(blueprint.Timing, editedTerrain(),
                                blueprint.Environment, blueprint.Participants));
                            editedTerrain = null;
                            bootstrap = packedBootstrap!;
                        }
                        sender = new C3TransferSender(++lastTransfer, C3TransferKind.ReplicaBootstrap,
                            new MemoryStream(bootstrap, writable: false), bootstrap.Length,
                            (message, length) => lane!.SendTransfer(peerId, message, length, paced: true));
                        senders.Add(peerId, sender);
                    }

                    // Chunks go as the link drains them.
                    sender.Update();
                    if (!sender.Done)
                    {
                        sending.Add(peerId);
                        continue;
                    }

                    EntityManager.RemoveComponent<C3NetworkBootstrapSendState>(connection);
                    EntityManager.AddComponent<C3NetworkAwaitingBootstrap>(connection);
                }
            }

            // A peer that left, or got the whole bootstrap, needs no sender.
            if (senders.Count == sending.Count) return;
            foreach (int peerId in new List<int>(senders.Keys))
                if (!sending.Contains(peerId)) senders.Remove(peerId);
        }

        private void ApplyReadyPackets()
        {
            if (inboundPackets.IsEmpty)
            {
                return;
            }

            using NativeArray<C3OrderedNetworkPacket> packets =
                C3NetworkPacketOrdering.Inbound(inboundPackets, Allocator.Temp);
            foreach (C3OrderedNetworkPacket queuedPacket in packets)
            {
                Entity packet = queuedPacket.Entity;
                C3InboundNetworkPacket envelope = EntityManager
                    .GetComponentData<C3InboundNetworkPacket>(packet);
                if (envelope.Kind != C3NetworkPacketKind.ReplicaBootstrapReady ||
                    envelope.Sequence <= readyReceivedThrough)
                {
                    continue;
                }

                readyReceivedThrough = envelope.Sequence;

                try
                {
                    C3WireReader reader = new(
                        EntityManager.GetBuffer<C3NetworkByte>(packet));
                    reader.EnsureComplete();
                    if (!EntityManager.Exists(envelope.SourceConnection) ||
                        !EntityManager.HasComponent<C3NetworkAwaitingBootstrap>(
                            envelope.SourceConnection))
                    {
                        throw new C3WireFormatException(
                            "The replica bootstrap acknowledgement is invalid.");
                    }

                    EntityManager.RemoveComponent<C3NetworkAwaitingBootstrap>(
                        envelope.SourceConnection);
                    EntityManager.AddComponent<C3NetworkNeedsEntitySnapshot>(
                        envelope.SourceConnection);
                }
                catch (C3WireFormatException)
                {
                    Disconnect(envelope.SourceConnection);
                }
            }
        }

        private void Disconnect(Entity connection)
        {
            if (!EntityManager.Exists(connection) ||
                !EntityManager.HasComponent<C3NetworkConnection>(connection))
            {
                return;
            }

            int peerId = EntityManager.GetComponentData<C3NetworkConnection>(
                connection).PeerId;
            disconnectPeer?.Invoke(peerId);
        }
    }
}
