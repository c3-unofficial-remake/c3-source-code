// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Burst;
using Unity.Jobs;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Navigation
{
    public readonly struct C3NavigationTopologySnapshot
    {
        internal C3NavigationTopologySnapshot(
            int zoneSize,
            int maxZoneSize,
            int linkCount,
            ulong revision,
            NativeArray<int> zoneByCell,
            NativeArray<int> distanceByCell,
            NativeArray<C3NavigationTopologyZone> zones,
            NativeArray<C3NavigationTopologyLink> links,
            NativeArray<int> expandedLinkCells,
            NativeArray<int> regionByZone)
        {
            ZoneSize = zoneSize;
            MaxZoneSize = maxZoneSize;
            LinkCount = linkCount;
            Revision = revision;
            ZoneByCell = zoneByCell;
            DistanceByCell = distanceByCell;
            Zones = zones;
            Links = links;
            ExpandedLinkCells = expandedLinkCells;
            RegionByZone = regionByZone;
        }

        public readonly int ZoneSize;

        public readonly int MaxZoneSize;

        public readonly int LinkCount;

        public readonly ulong Revision;

        [ReadOnly]
        public readonly NativeArray<int> ZoneByCell;

        [ReadOnly]
        public readonly NativeArray<int> DistanceByCell;

        [ReadOnly]
        public readonly NativeArray<C3NavigationTopologyZone> Zones;

        [ReadOnly]
        public readonly NativeArray<C3NavigationTopologyLink> Links;

        [ReadOnly]
        public readonly NativeArray<int> ExpandedLinkCells;

        [ReadOnly]
        public readonly NativeArray<int> RegionByZone;

        public bool IsCreated => ZoneByCell.IsCreated;

        // The original treats an unavailable region as shared.
        public bool SameRegion(
            ref C3NavigationMapBlob map,
            float3 firstPosition,
            float3 secondPosition)
        {
            int first = RegionAt(ref map, firstPosition);
            int second = RegionAt(ref map, secondPosition);
            return first < 0 || second < 0 || first == second;
        }

        public int RegionAt(
            ref C3NavigationMapBlob map,
            float3 position)
        {
            if (!RegionByZone.IsCreated ||
                !C3NavigationMapQueries.TryWorldToCell(
                    ref map,
                    position,
                    out C3NavigationCell cell))
            {
                return -1;
            }

            int zone = ZoneByCell[cell.Row * map.Width + cell.Column];
            return (uint)zone < (uint)RegionByZone.Length
                ? RegionByZone[zone]
                : -1;
        }
    }

    public struct C3NavigationTopologyFootprintMetrics
    {
        public int RequestedCells, RebuiltCells, CandidateCells, PublishedCells;
        public int ZonesTouched, ZonesChanged, LinksRebuilt, RegionVisits, BurstCompiled, PropagationFallbacks, PropagatedCells;
        public long PrepareTicks, SeedTicks, RecountTicks, LinksTicks, RegionsTicks, PublishTicks, LinkTraceTicks, BatchCollisionRefreshTicks;
        public int LinkTraces;
        // Zones whose centre moved onto one of their own cells; zoned cells
        // cut off from their zone's centre, and those of them a neighbouring
        // zone took over; zoned cells left without a distance, which route
        // repair cannot walk from.
        public int MovedCentres, CutOffCells, AdoptedCells, CellsWithoutDistance;
    }

    // Lives on the navigation map entity; C3NavigationMapInstance.Destroy disposes it.
    public struct C3NavigationTopologyRuntime : IComponentData, IDisposable
    {
        private C3NavigationTopologyState state;
        private NativeList<C3NavigationTopologyFootprintMetrics> footprintMetrics;

        internal unsafe C3NavigationTopologyRuntime(C3NavigationTopologyBuilder.BuildResult topology, C3NavigationGrid grid)
        {
            pathBatch = default;
            pathBatchStop = null;
            state = new C3NavigationTopologyState(topology, grid);
            footprintMetrics = new NativeList<C3NavigationTopologyFootprintMetrics>(32, Allocator.Persistent);
            ZoneSize = topology.ZoneSize;
            MaxZoneSize = topology.ZoneSize;
            Revision = 1;
        }

        public int ZoneSize { get; private set; }
        public int MaxZoneSize { get; private set; }
        public ulong Revision { get; private set; }

        // The path batch reads this topology, the map's tags and the
        // obstacle state in place across ticks (C3NavigationPathSystem):
        // every writer of them stops it first. It lives here, on the map,
        // because the map can go while systems are being destroyed.
        private JobHandle pathBatch;
        private unsafe int* pathBatchStop;

        internal unsafe void TrackPathBatch(JobHandle batch, int* stop)
        {
            pathBatch = batch;
            pathBatchStop = stop;
        }

        // Waits for the batch's slices to finish the unit each is on; what
        // is left waits for the next batch.
        public unsafe void StopPathBatch()
        {
            if (pathBatchStop == null) return;
            System.Threading.Interlocked.Exchange(ref *pathBatchStop, 1);
            pathBatch.Complete();
        }

        public C3NavigationTopologySnapshot Snapshot => new(
            ZoneSize, MaxZoneSize, state.linkCount, Revision,
            state.ZoneByCell, state.DistanceByCell,
            state.zones.AsArray().GetSubArray(0, state.zoneCount), state.links.AsArray(),
            state.expandedLinkCells.AsArray(), state.regionByZone.AsArray().GetSubArray(0, state.zoneCount));

        internal unsafe void UpdateBatch(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags,
            NativeArray<C3NavigationTopologyBuilder.CellBounds> requests)
        {
            footprintMetrics.Clear();
            // The blob address is valid for this synchronous Run. No job escapes this call.
            new UpdateTopologyJob
            {
                Map = (C3NavigationMapBlob*)UnsafeUtility.AddressOf(ref map),
                State = state,
                DynamicTags = dynamicTags,
                Requests = requests,
                Metrics = footprintMetrics
            }.Run();
            Revision += (ulong)footprintMetrics.Length;
        }

        internal void ResetRevision() => Revision = 0;

        // One entry for each rebuild the last batch with changes ran.
        internal NativeArray<C3NavigationTopologyFootprintMetrics>.ReadOnly FootprintMetrics =>
            footprintMetrics.AsReadOnly();

        public void Dispose()
        {
            state.Dispose();
            state = default;
            if (footprintMetrics.IsCreated) footprintMetrics.Dispose();
        }

        [BurstCompile(CompileSynchronously = true, OptimizeFor = OptimizeFor.Performance)]
        private unsafe struct UpdateTopologyJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public C3NavigationMapBlob* Map;
            public C3NavigationTopologyState State;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;
            [ReadOnly] public NativeArray<C3NavigationTopologyBuilder.CellBounds> Requests;
            public NativeList<C3NavigationTopologyFootprintMetrics> Metrics;

            [BurstDiscard]
            private static void DetectManagedExecution(ref bool compiled) => compiled = false;

            public void Execute()
            {
                long refreshStart = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
                // Collision already contains the complete batch. Refresh every changed
                // cell before the first footprint can read a neighbouring footprint.
                bool* passable = (bool*)State.Passable.GetUnsafePtr();
                for (int index = 0; index < DynamicTags.ChangedCellCount; index++)
                {
                    int cell = DynamicTags.ChangedCells[index];
                    passable[cell] = C3NavigationTraversalProfiles.CanEnterTopology(
                        Map->Tags[cell], DynamicTags.Resolve(cell, 0));
                }
                long refreshTicks = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - refreshStart;
                bool compiled = true;
                DetectManagedExecution(ref compiled);
                foreach (var request in Requests)
                {
                    if (!State.Update(ref *Map, DynamicTags, request)) continue;
                    State.Metrics.BatchCollisionRefreshTicks = refreshTicks;
                    refreshTicks = 0;
                    State.Metrics.BurstCompiled = compiled ? 1 : 0;
                    Metrics.Add(State.Metrics);
                }
            }
        }
    }

    public static class C3NavigationTopologyQueries
    {
        public static bool TryGetSnapshot(
            EntityManager entityManager,
            out C3NavigationTopologySnapshot topology)
        {
            using EntityQuery query = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>(),
                ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
            if (!query.TryGetSingletonEntity<C3NavigationMap>(
                    out Entity mapEntity))
            {
                topology = default;
                return false;
            }

            C3NavigationTopologyRuntime runtime = entityManager
                .GetComponentData<C3NavigationTopologyRuntime>(mapEntity);
            topology = runtime.Snapshot;
            return topology.IsCreated;
        }
    }
}
