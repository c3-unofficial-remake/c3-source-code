// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Threading.Tasks;
using C3Navigation;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;
using C3Net;
using C3World;

namespace C3Replication
{
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    public partial class C3ClientContentStreamingSystem : SystemBase
    {
        private const int MaximumBootstrapBytes = 256 * 1024 * 1024;

        // The bootstrap the server offers on the transfer lane, unasked.
        private IC3TransferLane? lane;
        private C3TransferReceiver? receiver;
        private C3TransferArrival? received;
        private bool failed;
        private C3NavigationMapInstance? clientNavigation;
        private Task<PreparedClientBootstrap>? pendingClientBootstrap;
        private Entity terrainEntity;

        public C3ReplicaBootstrap? Bootstrap { get; private set; }
        internal Task? BootstrapPreparation => pendingClientBootstrap;

        // Its server's transfer lane: the client's transport.
        internal void ConfigureClient(IC3TransferLane transferLane)
        {
            lane = transferLane;
            receiver = new C3TransferReceiver(C3TransferKind.ReplicaBootstrap, MaximumBootstrapBytes, asks: 1,
                (message, length) => transferLane.SendTransfer(0, message, length, paced: false));
            receiver.Want(null);
            lane.TransferReceived += OnTransfer;
        }

        protected override void OnDestroy()
        {
            if (lane != null) lane.TransferReceived -= OnTransfer;
            receiver?.Dispose();
            clientNavigation?.Destroy();
            clientNavigation = null;
            Bootstrap = null;
            pendingClientBootstrap = null;
            if (terrainEntity != Entity.Null &&
                EntityManager.Exists(terrainEntity))
            {
                C3CombatTerrain terrain = EntityManager.GetComponentData<
                    C3CombatTerrain>(terrainEntity);
                if (terrain.Blob.IsCreated)
                {
                    terrain.Blob.Dispose();
                }
            }
        }

        protected override void OnUpdate()
        {
            CompletePendingClientBootstrap();
            receiver?.Update();
            if (receiver?.Failure is { } failure && !failed)
            {
                failed = true;
                UnityEngine.Debug.LogError($"Disconnecting: {failure}");
                Disconnect(0);
            }

            if (received is { } arrived)
            {
                received = null;
                BeginPrepare(arrived.Bytes!);
            }
        }

        // The bootstrap comes packed (C3Lz4), within MaximumBootstrapBytes
        // unpacked too.
        private void BeginPrepare(byte[] packed)
        {
            if (C3Lz4.Unpack(packed, MaximumBootstrapBytes) is { } serialized)
            {
                Prepare(serialized);
                return;
            }

            UnityEngine.Debug.LogError("Disconnecting: the replica bootstrap does not unpack.");
            Disconnect(0);
        }

        // It may come from an in-process server's update: what arrived is
        // taken up on this world's.
        private void OnTransfer(int peerId, ReadOnlySpan<byte> message)
        {
            if (receiver!.Receive(message) is { } arrived) received = arrived;
        }

        private void Prepare(byte[] serialized)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            pendingClientBootstrap = Task.Run(() =>
            {
                C3WireReader reader = new(serialized);
                C3ReplicaBootstrap bootstrap =
                    C3ReplicaBootstrap.Unmarshal(ref reader, catalogs);
                reader.EnsureComplete();
                C3NavigationGrid navigation = NavigationGrid(
                    bootstrap.Blueprint.Terrain);
                navigation.Bridge = catalogs.Rules.BridgeWalkway;
                C3NavigationObstacleBootstrapOwner[] obstacleOwners =
                    new C3NavigationObstacleBootstrapOwner[
                        bootstrap.ObstacleOwners.Count];
                for (int index = 0; index < obstacleOwners.Length; index++)
                {
                    C3ReplicaNavigationObstacleOwner owner =
                        bootstrap.ObstacleOwners[index];
                    obstacleOwners[index] =
                        new C3NavigationObstacleBootstrapOwner(
                            owner.EntityId.Value,
                            owner.Position,
                            owner.Priority,
                            owner.ResolvedCellOffsets);
                }

                int[] collisionInterfacePriorities =
                    C3NavigationObstacleRasterizer.BuildPriorityMap(
                        navigation,
                        obstacleOwners);
                C3NavigationTopologyBuilder.BuildResult topology =
                    C3NavigationTopologyBuilder.Build(
                        navigation,
                        collisionInterfacePriorities);
                return new PreparedClientBootstrap(
                    bootstrap,
                    navigation,
                    topology);
            });
        }

        private void CompletePendingClientBootstrap()
        {
            if (pendingClientBootstrap == null ||
                !pendingClientBootstrap.IsCompleted)
            {
                return;
            }

            if (!pendingClientBootstrap.IsCompletedSuccessfully)
            {
                Exception? failure = pendingClientBootstrap.Exception?
                    .GetBaseException();
                pendingClientBootstrap = null;
                throw new InvalidOperationException(
                    "Could not prepare the client replica bootstrap.",
                    failure);
            }

            PreparedClientBootstrap prepared = pendingClientBootstrap.Result;
            clientNavigation = C3NavigationMapBuilder.BuildPrepared(
                World,
                prepared.Navigation,
                prepared.Topology);
            terrainEntity = MaterializeTerrain(
                prepared.Bootstrap.Blueprint.Terrain);
            Bootstrap = prepared.Bootstrap;

            Entity ready = EntityManager.CreateEntity(
                typeof(C3ReplicaBootstrapReady));
            EntityManager.SetName(ready, "C3 Replica Bootstrap Ready");

            C3WireWriter writer = new(1, Allocator.Temp);
            try
            {
                C3NetworkOutbox.Enqueue(
                    EntityManager,
                    C3NetworkPacketKind.ReplicaBootstrapReady,
                    C3NetworkTarget.Server,
                    0,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }

            pendingClientBootstrap = null;
        }

        private void Disconnect(int peerId)
        {
            if (C3ClientTransportBridge.TryGet(
                    World,
                    out C3ClientTransportControl? transport) &&
                transport != null)
            {
                transport.Disconnect(peerId);
            }
        }

        private Entity MaterializeTerrain(WorldTerrainBlueprint terrain)
        {
            using BlobBuilder builder = new(Allocator.Temp);
            ref C3CombatTerrainBlob root = ref builder.ConstructRoot<
                C3CombatTerrainBlob>();
            root.Width = terrain.Width;
            root.Height = terrain.Height;
            BlobBuilderArray<float> heights = builder.Allocate(
                ref root.Heights,
                checked((terrain.Width + 1) * (terrain.Height + 1)));
            for (int x = 0; x <= terrain.Width; x++)
            {
                int offset = x * (terrain.Height + 1);
                for (int z = 0; z <= terrain.Height; z++)
                {
                    heights[offset + z] = terrain.GetHeight(x, z);
                }
            }

            root.WaterSurfaceOffset = terrain.WaterSurfaceOffset;
            C3CombatTerrainWaterBuilder.Write(builder, ref root, terrain.WaterFields);

            Entity entity = EntityManager.CreateEntity(typeof(C3CombatTerrain));
            EntityManager.SetComponentData(entity, new C3CombatTerrain
            {
                Blob = builder.CreateBlobAssetReference<C3CombatTerrainBlob>(
                    Allocator.Persistent)
            });
            EntityManager.SetName(entity, "C3 Client Terrain Heights");
            return entity;
        }

        private static C3NavigationGrid NavigationGrid(
            WorldTerrainBlueprint terrain)
        {
            int[] tags = new int[checked(
                terrain.NavigationWidth * terrain.NavigationHeight)];
            for (int row = 0; row < terrain.NavigationHeight; row++)
            {
                int offset = row * terrain.NavigationWidth;
                for (int column = 0;
                     column < terrain.NavigationWidth;
                     column++)
                {
                    tags[offset + column] =
                        terrain.GetNavigationTag(column, row);
                }
            }

            C3NavigationGridRowDirection direction =
                terrain.NavigationRowDirection switch
                {
                    WorldNavigationRowDirection.NegativeZ =>
                        C3NavigationGridRowDirection.NegativeZ,
                    WorldNavigationRowDirection.PositiveZ =>
                        C3NavigationGridRowDirection.PositiveZ,
                    _ => throw new InvalidDataException(
                        "The canonical navigation row direction is unknown.")
                };
            return new C3NavigationGrid(
                terrain.NavigationWidth,
                terrain.NavigationHeight,
                terrain.NavigationCellSize,
                direction,
                tags);
        }

        private sealed class PreparedClientBootstrap
        {
            public PreparedClientBootstrap(
                C3ReplicaBootstrap bootstrap,
                C3NavigationGrid navigation,
                C3NavigationTopologyBuilder.BuildResult topology)
            {
                Bootstrap = bootstrap;
                Navigation = navigation;
                Topology = topology;
            }

            public C3ReplicaBootstrap Bootstrap { get; }
            public C3NavigationGrid Navigation { get; }
            public C3NavigationTopologyBuilder.BuildResult Topology { get; }
        }
    }
}
