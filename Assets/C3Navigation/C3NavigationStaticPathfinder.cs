// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Navigation
{
    public enum C3NavigationStaticPathStatus : byte
    {
        Found,
        Direct,
        AlreadyAtTarget,
        StartOutsideMap,
        TargetOutsideMap,
        StartZoneUnavailable,
        TargetZoneUnavailable,
        TopologyUnreachable,
        EmptyTopologyRoute,
        InvalidTopologyZone,
        DisconnectedTopologyZones,
        InvalidTopologyDistanceField
    }

    public readonly struct C3NavigationStaticPathResult
    {
        internal C3NavigationStaticPathResult(
            C3NavigationStaticPathStatus status)
        {
            Status = status;
        }

        public C3NavigationStaticPathStatus Status { get; }

        public bool HasPath =>
            Status == C3NavigationStaticPathStatus.Found ||
            Status == C3NavigationStaticPathStatus.Direct ||
            Status == C3NavigationStaticPathStatus.AlreadyAtTarget;
    }

    public struct C3NavigationStaticPathWorkspace : IDisposable
    {
        private static readonly ProfilerMarker FindLandPathMarker =
            new("C3.Navigation.Path.FindLandPath");
        private static readonly ProfilerMarker TopologySearchMarker =
            new("C3.Navigation.Path.TopologySearch");
        private static readonly ProfilerMarker GeometryMarker =
            new("C3.Navigation.Path.BuildRouteGeometry");
        private static readonly ProfilerMarker SmoothingMarker =
            new("C3.Navigation.Path.SmoothRoute");
        private static readonly ProfilerMarker CollisionMarker =
            new("C3.Navigation.Path.IrregularCollision");
        private static readonly ProfilerMarker FinalRouteMarker =
            new("C3.Navigation.Path.FinalRoute");

        private C3NavigationTopologySearchWorkspace topologySearch;
        internal C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace;
        private C3NavigationTopologyRouteSmoothingWorkspace smoothingWorkspace;
        private C3NavigationStaticFinalRouteWorkspace finalRouteWorkspace;
        private NativeList<C3NavigationTopologyTrackPoint> trackPoints;
        private NativeList<int> preparedZonePath;

        public C3NavigationStaticPathWorkspace(
            int topologyZoneCapacity,
            int mapCellCapacity,
            Allocator allocator)
        {
            topologySearch = new C3NavigationTopologySearchWorkspace(
                topologyZoneCapacity,
                allocator);
            collisionWorkspace =
                new C3NavigationStaticIrregularCollisionWorkspace(
                    mapCellCapacity,
                    allocator);
            smoothingWorkspace =
                new C3NavigationTopologyRouteSmoothingWorkspace(allocator);
            finalRouteWorkspace =
                new C3NavigationStaticFinalRouteWorkspace(allocator);
            trackPoints = new NativeList<C3NavigationTopologyTrackPoint>(
                allocator);
            preparedZonePath = new NativeList<int>(
                topologyZoneCapacity,
                allocator);
        }

        public bool IsCreated =>
            topologySearch.IsCreated && collisionWorkspace.IsCreated;

        public int Capacity => topologySearch.Capacity;

        public int CellCapacity => collisionWorkspace.Capacity;

        internal NativeArray<int> PreparedDistance =>
            topologySearch.PreparedDistance;

        internal NativeArray<int> PreparedPreviousZone =>
            topologySearch.PreparedPreviousZone;

        internal int PreparedTargetZone =>
            topologySearch.PreparedTargetZone;

        internal int PreparedZoneCount =>
            topologySearch.PreparedZoneCount;

        internal ulong BypassRevision => collisionWorkspace.Revision;

        internal int MaxBypassIndex => collisionWorkspace.MaxBypassIndex;

        public C3NavigationStaticPathResult FindLandPath(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeList<float2> waypoints)
        {
            return FindPath(
                ref map,
                topology,
                dynamicTags,
                start,
                target,
                waypoints,
                C3NavigationTraversalProfiles.Land);
        }

        public C3NavigationStaticPathResult FindPath(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeList<float2> waypoints,
            C3NavigationTraversalProfile profile) =>
            FindPath(ref map, topology, dynamicTags, start, target, waypoints, profile, null);

        internal C3NavigationStaticPathResult FindPath(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeList<float2> waypoints,
            C3NavigationTraversalProfile profile,
            Dictionary<(int Source, int Target), int[]?>? zonePaths)
        {
            using var findLandPathScope = FindLandPathMarker.Auto();
            if (!waypoints.IsCreated)
            {
                throw new ArgumentException(
                    "The waypoint output must be created before searching",
                    nameof(waypoints));
            }

            int mapCellCount = checked(map.Width * map.Height);
            if (!IsCreated ||
                Capacity < topology.Zones.Length ||
                CellCapacity < mapCellCount)
            {
                throw new InvalidOperationException(
                    "The static path workspace is too small for the map");
            }

            waypoints.Clear();
            if (!TryWorldToCell(ref map, start, out C3NavigationCell startCell))
            {
                return Result(C3NavigationStaticPathStatus.StartOutsideMap);
            }

            if (!TryWorldToCell(
                    ref map,
                    target,
                    out C3NavigationCell targetCell))
            {
                return Result(C3NavigationStaticPathStatus.TargetOutsideMap);
            }

            int sourceZoneIndex = ZoneIndex(ref map, topology, startCell);
            if (sourceZoneIndex < 0)
            {
                return Result(
                    C3NavigationStaticPathStatus.StartZoneUnavailable);
            }

            int targetZoneIndex = ZoneIndex(ref map, topology, targetCell);
            if (targetZoneIndex < 0)
            {
                return Result(
                    C3NavigationStaticPathStatus.TargetZoneUnavailable);
            }

            if (zonePaths != null && topology.RegionByZone.IsCreated)
            {
                int sourceRegion = topology.RegionByZone[sourceZoneIndex];
                int targetRegion = topology.RegionByZone[targetZoneIndex];
                if (sourceRegion >= 0 && targetRegion >= 0 && sourceRegion != targetRegion)
                    return Result(C3NavigationStaticPathStatus.TopologyUnreachable);
            }

            using NativeList<int> zonePath = new(Allocator.Temp);
            using (TopologySearchMarker.Auto())
            {
                var key = (sourceZoneIndex, targetZoneIndex);
                if (zonePaths != null && zonePaths.TryGetValue(key, out int[]? cached))
                {
                    if (cached == null) return Result(C3NavigationStaticPathStatus.TopologyUnreachable);
                    zonePath.AddRange(cached);
                }
                else
                {
                    bool found = topologySearch.FindPath(topology, sourceZoneIndex, targetZoneIndex, zonePath).HasPath;
                    if (zonePaths != null)
                    {
                        if (zonePaths.Count >= 4096) zonePaths.Clear();
                        zonePaths[key] = found ? zonePath.AsArray().ToArray() : null;
                    }
                    if (!found) return Result(C3NavigationStaticPathStatus.TopologyUnreachable);
                }
            }

            return BuildFinalRoute(
                ref map,
                topology,
                dynamicTags,
                start,
                target,
                zonePath,
                waypoints,
                profile);
        }

        public void PrepareTopologyWave(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            int targetZoneIndex,
            NativeList<int> sourceZoneIndices)
        {
            int mapCellCount = checked(map.Width * map.Height);
            if (!IsCreated ||
                Capacity < topology.Zones.Length ||
                CellCapacity < mapCellCount)
            {
                throw new InvalidOperationException(
                    "The static path workspace is too small for the map");
            }

            C3NavigationTopologyPathResult result;
            using (TopologySearchMarker.Auto())
            {
                result = topologySearch.BuildReverseWave(
                    topology,
                    targetZoneIndex,
                    sourceZoneIndices);
            }
            if (result.Status != C3NavigationTopologyPathStatus.Found)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(targetZoneIndex),
                    "The prepared target zone must be available");
            }
        }

        internal C3NavigationStaticPathResult BuildPreparedTopologySpine(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            int sourceZoneIndex,
            int targetZoneIndex,
            NativeArray<int> preparedDistance,
            NativeArray<int> preparedPreviousZone,
            int preparedTargetZone,
            int preparedZoneCount,
            ref NativeList<C3NavigationTopologyTrackPoint> topologySpine,
            C3NavigationTraversalProfile profile,
            out int repairedSegmentCount)
        {
            repairedSegmentCount = 0;
            int zoneCount = topology.Zones.Length;
            UnityEngine.Debug.Assert(preparedZoneCount == zoneCount);
            UnityEngine.Debug.Assert(preparedTargetZone == targetZoneIndex);
            UnityEngine.Debug.Assert(preparedDistance.Length >= zoneCount);
            UnityEngine.Debug.Assert(
                preparedPreviousZone.Length >= zoneCount);

            topologySpine.Clear();
            if ((uint)sourceZoneIndex >= (uint)zoneCount ||
                preparedDistance[sourceZoneIndex] < 0)
            {
                return Result(
                    C3NavigationStaticPathStatus.TopologyUnreachable);
            }

            preparedZonePath.Clear();
            int hopCount = preparedDistance[sourceZoneIndex];
            int zoneIndex = sourceZoneIndex;
            for (int index = 0; index <= hopCount; index++)
            {
                preparedZonePath.Add(zoneIndex);
                zoneIndex = preparedPreviousZone[zoneIndex];
            }

            return BuildTopologySpine(
                ref map,
                topology,
                dynamicTags,
                preparedZonePath,
                ref smoothingWorkspace,
                ref collisionWorkspace,
                ref topologySpine,
                profile,
                out repairedSegmentCount);
        }

        internal C3NavigationStaticPathResult FinalizePreparedTopologySpineResolved(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            C3NavigationCell startCell,
            C3NavigationCell targetCell,
            int sourceZoneIndex,
            int targetZoneIndex,
            NativeArray<C3NavigationTopologyTrackPoint> topologySpinePoints,
            int topologySpineStart,
            int topologySpineLength,
            NativeList<float2> waypoints,
            C3NavigationTraversalProfile profile)
        {
            using var findLandPathScope = FindLandPathMarker.Auto();
            waypoints.Clear();
            UnityEngine.Debug.Assert(topologySpinePoints.IsCreated);
            UnityEngine.Debug.Assert(topologySpineStart >= 0);
            UnityEngine.Debug.Assert(topologySpineLength > 0);
            UnityEngine.Debug.Assert(
                topologySpineStart <= topologySpinePoints.Length -
                    topologySpineLength);

            C3NavigationStaticFinalRouteResult finalRoute;
            using (FinalRouteMarker.Auto())
            {
                finalRoute = C3NavigationStaticFinalRoute.BuildResolved(
                    ref map,
                    topology,
                    dynamicTags,
                    start,
                    target,
                    startCell,
                    targetCell,
                    sourceZoneIndex,
                    targetZoneIndex,
                    topologySpinePoints,
                    topologySpineStart,
                    topologySpineLength,
                    profile,
                    waypoints,
                    ref collisionWorkspace,
                    ref finalRouteWorkspace);
            }
            return Result(MapComplete(finalRoute));
        }

        private C3NavigationStaticPathResult BuildFinalRoute(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeList<int> zonePath,
            NativeList<float2> waypoints,
            C3NavigationTraversalProfile profile)
        {
            return FinalizeLandRoute(
                ref map,
                topology,
                dynamicTags,
                start,
                target,
                zonePath,
                waypoints,
                profile,
                ref smoothingWorkspace,
                ref collisionWorkspace,
                ref finalRouteWorkspace,
                ref trackPoints);
        }

        internal static C3NavigationStaticPathResult FinalizeLandRoute(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeList<int> zonePath,
            NativeList<float2> waypoints,
            C3NavigationTraversalProfile profile,
            ref C3NavigationTopologyRouteSmoothingWorkspace smoothingWorkspace,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace,
            ref C3NavigationStaticFinalRouteWorkspace finalRouteWorkspace,
            ref NativeList<C3NavigationTopologyTrackPoint> trackPoints)
        {
            BuildTopologySpine(
                ref map,
                topology,
                dynamicTags,
                zonePath,
                ref smoothingWorkspace,
                ref collisionWorkspace,
                ref trackPoints,
                profile,
                out _);
            return FinalizeTopologySpine(
                ref map,
                topology,
                dynamicTags,
                start,
                target,
                trackPoints,
                waypoints,
                profile,
                ref collisionWorkspace,
                ref finalRouteWorkspace);
        }

        private static C3NavigationStaticPathResult BuildTopologySpine(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            NativeList<int> zonePath,
            ref C3NavigationTopologyRouteSmoothingWorkspace smoothingWorkspace,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace,
            ref NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            C3NavigationTraversalProfile profile,
            out int repairedSegmentCount)
        {
            repairedSegmentCount = 0;
            trackPoints.Clear();
            using (GeometryMarker.Auto())
            {
                C3NavigationTopologyRouteGeometry.BuildRawRoute(
                    ref map,
                    topology,
                    zonePath,
                    trackPoints);
            }

            // The original's path search uses this exact middle-stage order
            // before attaching the exact source and destination points.
            using (SmoothingMarker.Auto())
            {
                C3NavigationTopologyRouteGeometry.MinimizeTrackPoints(
                    trackPoints,
                    ref smoothingWorkspace);
                C3NavigationTopologyRouteGeometry.SmoothTrackPointAnchors(
                    ref map,
                    dynamicTags,
                    trackPoints,
                    C3NavigationTraversalProfiles.TopologyBuild);
            }
            C3NavigationStaticIrregularCollisionResult topologyCollision;
            using (CollisionMarker.Auto())
            {
                topologyCollision =
                    C3NavigationStaticIrregularCollision.Avoid(
                        ref map,
                        dynamicTags,
                        trackPoints,
                        profile,
                        ref collisionWorkspace);
            }
            repairedSegmentCount = topologyCollision.RepairedSegmentCount;
            // The original's path search deliberately ignores the aggregate
            // AvoidIrregularCollision result here. The pass preserves the
            // original segment when no bypass can be built and continues
            // repairing the remaining anchors.
            return Result(C3NavigationStaticPathStatus.Found);
        }

        private static C3NavigationStaticPathResult FinalizeTopologySpine(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            NativeList<float2> waypoints,
            C3NavigationTraversalProfile profile,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace,
            ref C3NavigationStaticFinalRouteWorkspace finalRouteWorkspace)
        {
            C3NavigationStaticFinalRouteResult finalRoute;
            using (FinalRouteMarker.Auto())
            {
                finalRoute = C3NavigationStaticFinalRoute.Build(
                    ref map,
                    topology,
                    dynamicTags,
                    start,
                    target,
                    trackPoints,
                    profile,
                    waypoints,
                    ref collisionWorkspace,
                    ref finalRouteWorkspace);
            }
            return Result(MapComplete(finalRoute));
        }

        public void Dispose()
        {
            topologySearch.Dispose();
            collisionWorkspace.Dispose();
            smoothingWorkspace.Dispose();
            finalRouteWorkspace.Dispose();
            if (trackPoints.IsCreated)
            {
                trackPoints.Dispose();
            }

            if (preparedZonePath.IsCreated)
            {
                preparedZonePath.Dispose();
            }

            this = default;
        }

        private static bool TryWorldToCell(
            ref C3NavigationMapBlob map,
            float2 position,
            out C3NavigationCell cell)
        {
            return C3NavigationMapQueries.TryWorldToCell(
                ref map,
                new float3(position.x, 0f, position.y),
                out cell);
        }

        private static int ZoneIndex(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            C3NavigationCell cell)
        {
            return topology.ZoneByCell[cell.Row * map.Width + cell.Column];
        }

        // A failed route fails its own request; an assert here aborted the
        // whole path batch.
        private static C3NavigationStaticPathStatus MapComplete(
            C3NavigationStaticFinalRouteResult result) => result.Status switch
        {
            C3NavigationStaticFinalRouteStatus.AlreadyAtTarget => C3NavigationStaticPathStatus.AlreadyAtTarget,
            C3NavigationStaticFinalRouteStatus.Direct => C3NavigationStaticPathStatus.Direct,
            C3NavigationStaticFinalRouteStatus.EmptyTopologyRoute => C3NavigationStaticPathStatus.EmptyTopologyRoute,
            C3NavigationStaticFinalRouteStatus.StartOutsideMap => C3NavigationStaticPathStatus.StartOutsideMap,
            C3NavigationStaticFinalRouteStatus.TargetOutsideMap => C3NavigationStaticPathStatus.TargetOutsideMap,
            C3NavigationStaticFinalRouteStatus.StartZoneUnavailable => C3NavigationStaticPathStatus.StartZoneUnavailable,
            C3NavigationStaticFinalRouteStatus.TargetZoneUnavailable => C3NavigationStaticPathStatus.TargetZoneUnavailable,
            C3NavigationStaticFinalRouteStatus.InvalidTopologyDistanceField =>
                C3NavigationStaticPathStatus.InvalidTopologyDistanceField,
            _ => C3NavigationStaticPathStatus.Found
        };

        private static C3NavigationStaticPathResult Result(
            C3NavigationStaticPathStatus status)
        {
            return new C3NavigationStaticPathResult(status);
        }
    }
}
