// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Navigation
{
    public enum C3NavigationStaticFinalRouteStatus : byte
    {
        Finalized,
        Direct,
        // The obstacles on the straight line are bypassed locally, without
        // topology anchors.
        Bypassed,
        AlreadyAtTarget,
        EmptyTopologyRoute,
        StartOutsideMap,
        TargetOutsideMap,
        StartZoneUnavailable,
        TargetZoneUnavailable,
        InvalidTopologyDistanceField
    }

    public readonly struct C3NavigationStaticFinalRouteResult
    {
        internal C3NavigationStaticFinalRouteResult(
            C3NavigationStaticFinalRouteStatus status,
            int sourceTrimmedPointCount,
            int targetTrimmedPointCount,
            int sourceLocalPointCount,
            int targetLocalPointCount)
        {
            Status = status;
            SourceTrimmedPointCount = sourceTrimmedPointCount;
            TargetTrimmedPointCount = targetTrimmedPointCount;
            SourceLocalPointCount = sourceLocalPointCount;
            TargetLocalPointCount = targetLocalPointCount;
        }

        public C3NavigationStaticFinalRouteStatus Status { get; }

        public int SourceTrimmedPointCount { get; }

        public int TargetTrimmedPointCount { get; }

        public int SourceLocalPointCount { get; }

        public int TargetLocalPointCount { get; }

        public bool IsComplete =>
            Status == C3NavigationStaticFinalRouteStatus.Finalized ||
            Status == C3NavigationStaticFinalRouteStatus.Direct ||
            Status == C3NavigationStaticFinalRouteStatus.Bypassed ||
            Status == C3NavigationStaticFinalRouteStatus.AlreadyAtTarget;
    }

    internal struct C3NavigationStaticFinalRouteWorkspace : IDisposable
    {
        private NativeList<C3NavigationTopologyTrackPoint> route;
        private NativeList<float2> localPath;
        private NativeList<C3NavigationTopologyTrackPoint> rebuilt;
        private NativeList<C3NavigationTopologyTrackPoint> connector;
        private NativeList<C3NavigationTopologyTrackPoint> bypass;

        internal C3NavigationStaticFinalRouteWorkspace(Allocator allocator)
        {
            route = new NativeList<C3NavigationTopologyTrackPoint>(allocator);
            localPath = new NativeList<float2>(allocator);
            rebuilt = new NativeList<C3NavigationTopologyTrackPoint>(allocator);
            connector = new NativeList<C3NavigationTopologyTrackPoint>(allocator);
            bypass = new NativeList<C3NavigationTopologyTrackPoint>(allocator);
        }

        internal NativeList<C3NavigationTopologyTrackPoint> Route => route;

        internal NativeList<float2> LocalPath => localPath;

        internal NativeList<C3NavigationTopologyTrackPoint> Rebuilt =>
            rebuilt;

        internal NativeList<C3NavigationTopologyTrackPoint> Connector =>
            connector;

        internal NativeList<C3NavigationTopologyTrackPoint> Bypass => bypass;

        public void Dispose()
        {
            if (route.IsCreated)
            {
                route.Dispose();
            }

            if (localPath.IsCreated)
            {
                localPath.Dispose();
            }

            if (rebuilt.IsCreated)
            {
                rebuilt.Dispose();
            }

            if (connector.IsCreated)
            {
                connector.Dispose();
            }

            if (bypass.IsCreated)
            {
                bypass.Dispose();
            }

            this = default;
        }
    }

    public static class C3NavigationStaticFinalRoute
    {
        private static readonly ProfilerMarker BuildMarker =
            new("C3.Navigation.Path.FinalRoute.Build");

        private const float DirectEndpointEpsilon = 0.000001f;

        private const int NeighbourDirectionCount = 8;

        // How far ahead the string pull looks for a visible waypoint; it bounds
        // the traces per point on long cross-map routes.
        private const int PullWindow = 16;

        internal static C3NavigationStaticFinalRouteResult Build(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeList<C3NavigationTopologyTrackPoint> topologyRoute,
            C3NavigationTraversalProfile pathProfile,
            NativeList<float2> waypoints,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace,
            ref C3NavigationStaticFinalRouteWorkspace routeWorkspace)
        {
            if (!topologyRoute.IsCreated)
            {
                throw new ArgumentException(
                    "The topology route must be created before finalizing",
                    nameof(topologyRoute));
            }

            return Build(
                ref map,
                topology,
                dynamicTags,
                start,
                target,
                topologyRoute.AsArray(),
                0,
                topologyRoute.Length,
                pathProfile,
                waypoints,
                ref collisionWorkspace,
                ref routeWorkspace);
        }

        internal static C3NavigationStaticFinalRouteResult Build(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            NativeArray<C3NavigationTopologyTrackPoint> topologyRoute,
            int topologyRouteStart,
            int topologyRouteLength,
            C3NavigationTraversalProfile pathProfile,
            NativeList<float2> waypoints,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace,
            ref C3NavigationStaticFinalRouteWorkspace routeWorkspace)
        {
            using var buildScope = BuildMarker.Auto();
            UnityEngine.Debug.Assert(topologyRoute.IsCreated);
            UnityEngine.Debug.Assert(topologyRouteStart >= 0);
            UnityEngine.Debug.Assert(topologyRouteLength >= 0);
            UnityEngine.Debug.Assert(
                topologyRouteStart <= topologyRoute.Length -
                    topologyRouteLength);

            if (!waypoints.IsCreated)
            {
                throw new ArgumentException(
                    "The waypoint output must be created before finalizing",
                    nameof(waypoints));
            }

            waypoints.Clear();
            if (topologyRouteLength == 0)
            {
                return Result(
                    C3NavigationStaticFinalRouteStatus.EmptyTopologyRoute);
            }

            if (!TryWorldToCell(ref map, start, out C3NavigationCell startCell))
            {
                return Result(
                    C3NavigationStaticFinalRouteStatus.StartOutsideMap);
            }

            if (!TryWorldToCell(
                    ref map,
                    target,
                    out C3NavigationCell targetCell))
            {
                return Result(
                    C3NavigationStaticFinalRouteStatus.TargetOutsideMap);
            }

            int sourceZoneIndex = ZoneIndex(ref map, topology, startCell);
            if (sourceZoneIndex < 0)
            {
                return Result(
                    C3NavigationStaticFinalRouteStatus.StartZoneUnavailable);
            }

            int targetZoneIndex = ZoneIndex(ref map, topology, targetCell);
            if (targetZoneIndex < 0)
            {
                return Result(
                    C3NavigationStaticFinalRouteStatus.TargetZoneUnavailable);
            }

            return BuildResolvedCore(
                ref map,
                topology,
                dynamicTags,
                start,
                target,
                startCell,
                targetCell,
                sourceZoneIndex,
                targetZoneIndex,
                topologyRoute,
                topologyRouteStart,
                topologyRouteLength,
                pathProfile,
                waypoints,
                ref collisionWorkspace,
                ref routeWorkspace);
        }

        internal static C3NavigationStaticFinalRouteResult BuildResolved(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            C3NavigationCell startCell,
            C3NavigationCell targetCell,
            int sourceZoneIndex,
            int targetZoneIndex,
            NativeArray<C3NavigationTopologyTrackPoint> topologyRoute,
            int topologyRouteStart,
            int topologyRouteLength,
            C3NavigationTraversalProfile pathProfile,
            NativeList<float2> waypoints,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace,
            ref C3NavigationStaticFinalRouteWorkspace routeWorkspace)
        {
            using var buildScope = BuildMarker.Auto();
            waypoints.Clear();
            return BuildResolvedCore(
                ref map,
                topology,
                dynamicTags,
                start,
                target,
                startCell,
                targetCell,
                sourceZoneIndex,
                targetZoneIndex,
                topologyRoute,
                topologyRouteStart,
                topologyRouteLength,
                pathProfile,
                waypoints,
                ref collisionWorkspace,
                ref routeWorkspace);
        }

        private static C3NavigationStaticFinalRouteResult BuildResolvedCore(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            C3NavigationCell startCell,
            C3NavigationCell targetCell,
            int sourceZoneIndex,
            int targetZoneIndex,
            NativeArray<C3NavigationTopologyTrackPoint> topologyRoute,
            int topologyRouteStart,
            int topologyRouteLength,
            C3NavigationTraversalProfile pathProfile,
            NativeList<float2> waypoints,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace,
            ref C3NavigationStaticFinalRouteWorkspace routeWorkspace)
        {

            if (C3NavigationLineTrace.HasClearLine(
                    ref map,
                    dynamicTags,
                    start,
                    target,
                    pathProfile))
            {
                waypoints.Add(start);
                if (math.distance(start, target) > DirectEndpointEpsilon)
                {
                    waypoints.Add(target);
                    return Result(
                        C3NavigationStaticFinalRouteStatus.Direct);
                }

                return Result(
                    C3NavigationStaticFinalRouteStatus.AlreadyAtTarget);
            }

            // Zone anchors are chosen per zone pair, never per position: a
            // small obstacle on the line would send the unit to a zone centre
            // behind it. Going around the obstacle itself wins when shorter.
            NativeList<C3NavigationTopologyTrackPoint> bypass =
                routeWorkspace.Bypass;
            bool bypassed = TryBuildLocalBypass(
                ref map,
                dynamicTags,
                start,
                target,
                pathProfile,
                bypass,
                ref collisionWorkspace);

            NativeList<C3NavigationTopologyTrackPoint> route =
                routeWorkspace.Route;
            NativeList<float2> localPath = routeWorkspace.LocalPath;
            route.Clear();
            localPath.Clear();
            route.Add(Endpoint(start));
            for (int index = 0;
                 index < topologyRouteLength;
                 index++)
            {
                C3NavigationTopologyTrackPoint point = topologyRoute[
                    topologyRouteStart + index];
                if (point.IsTraceAnchor)
                {
                    route.Add(point);
                }
            }

            route.Add(Endpoint(target));
            if (route.Length < 3)
            {
                if (bypassed)
                {
                    AddWaypoints(bypass, waypoints);
                    return Result(C3NavigationStaticFinalRouteStatus.Bypassed);
                }

                return Result(
                    C3NavigationStaticFinalRouteStatus.EmptyTopologyRoute);
            }

            int targetTrimmedPointCount = TrimTarget(
                ref map,
                dynamicTags,
                target,
                pathProfile,
                route,
                out bool targetConnectorClear);
            int targetLocalPointCount = 0;
            if (!targetConnectorClear &&
                !RepairTargetConnector(
                    ref map,
                    topology,
                    dynamicTags,
                    targetCell,
                    targetZoneIndex,
                    route,
                    localPath,
                    pathProfile,
                    ref collisionWorkspace,
                    routeWorkspace.Connector,
                    out targetLocalPointCount))
            {
                return Result(
                    C3NavigationStaticFinalRouteStatus.InvalidTopologyDistanceField);
            }

            int sourceTrimmedPointCount = TrimSource(
                ref map,
                dynamicTags,
                start,
                pathProfile,
                route,
                out bool sourceConnectorClear);
            int sourceLocalPointCount = 0;
            if (!sourceConnectorClear &&
                !RepairSourceConnector(
                    ref map,
                    topology,
                    dynamicTags,
                    startCell,
                    sourceZoneIndex,
                    route,
                    localPath,
                    pathProfile,
                    ref collisionWorkspace,
                    routeWorkspace.Rebuilt,
                    routeWorkspace.Connector,
                    out sourceLocalPointCount))
            {
                return Result(
                    C3NavigationStaticFinalRouteStatus.InvalidTopologyDistanceField);
            }

            PullVisible(ref map, dynamicTags, pathProfile, route);
            if (bypassed && Length(bypass) <= Length(route))
            {
                AddWaypoints(bypass, waypoints);
                return Result(C3NavigationStaticFinalRouteStatus.Bypassed);
            }

            AddWaypoints(route, waypoints);
            return Result(
                C3NavigationStaticFinalRouteStatus.Finalized,
                sourceTrimmedPointCount,
                targetTrimmedPointCount,
                sourceLocalPointCount,
                targetLocalPointCount);
        }

        private static bool TryBuildLocalBypass(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            C3NavigationTraversalProfile profile,
            NativeList<C3NavigationTopologyTrackPoint> bypass,
            ref C3NavigationStaticIrregularCollisionWorkspace collisionWorkspace)
        {
            bypass.Clear();
            bypass.Add(Endpoint(start));
            bypass.Add(Endpoint(target));
            C3NavigationStaticIrregularCollisionResult result =
                C3NavigationStaticIrregularCollision.Avoid(
                    ref map,
                    dynamicTags,
                    bypass,
                    profile,
                    ref collisionWorkspace);
            if (!result.IsComplete)
            {
                return false;
            }

            for (int index = 0; index + 1 < bypass.Length; index++)
            {
                if (!C3NavigationLineTrace.HasClearLine(
                        ref map,
                        dynamicTags,
                        bypass[index].Position,
                        bypass[index + 1].Position,
                        profile))
                {
                    return false;
                }
            }

            PullVisible(ref map, dynamicTags, profile, bypass);
            return true;
        }

        // Each point heads for the furthest later point it can see, not just
        // the end of an unbroken visible run.
        private static void PullVisible(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationTraversalProfile profile,
            NativeList<C3NavigationTopologyTrackPoint> route)
        {
            int kept = 1;
            int current = 0;
            while (current < route.Length - 1)
            {
                int next = current + 1;
                int last = math.min(route.Length - 1, current + PullWindow);
                for (int candidate = last; candidate > next; candidate--)
                {
                    if (C3NavigationLineTrace.HasClearLine(
                            ref map,
                            dynamicTags,
                            route[current].Position,
                            route[candidate].Position,
                            profile))
                    {
                        next = candidate;
                        break;
                    }
                }

                route[kept++] = route[next];
                current = next;
            }

            route.ResizeUninitialized(kept);
        }

        private static float Length(
            NativeList<C3NavigationTopologyTrackPoint> route)
        {
            float length = 0f;
            for (int index = 0; index + 1 < route.Length; index++)
            {
                length += math.distance(
                    route[index].Position,
                    route[index + 1].Position);
            }

            return length;
        }

        private static void AddWaypoints(
            NativeList<C3NavigationTopologyTrackPoint> route,
            NativeList<float2> waypoints)
        {
            for (int index = 0; index < route.Length; index++)
            {
                waypoints.Add(route[index].Position);
            }
        }

        private static int TrimTarget(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 target,
            C3NavigationTraversalProfile profile,
            NativeList<C3NavigationTopologyTrackPoint> route,
            out bool retainedConnectorClear)
        {
            int cut = route.Length - 1;
            retainedConnectorClear = false;
            for (int index = route.Length - 2; index >= 1; index--)
            {
                if (!C3NavigationLineTrace.HasClearLine(
                        ref map,
                        dynamicTags,
                        target,
                        route[index].Position,
                        profile))
                {
                    break;
                }

                cut = index;
                retainedConnectorClear = true;
            }

            int removeCount = math.max(0, route.Length - cut - 2);
            RemoveRangeStable(route, cut + 1, removeCount);
            return removeCount;
        }

        private static int TrimSource(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            C3NavigationTraversalProfile profile,
            NativeList<C3NavigationTopologyTrackPoint> route,
            out bool retainedConnectorClear)
        {
            int removeCount = 0;
            retainedConnectorClear = false;
            // The direct start-to-target trace already failed before trimming.
            for (int index = 1; index < route.Length - 1; index++)
            {
                if (!C3NavigationLineTrace.HasClearLine(
                        ref map,
                        dynamicTags,
                        start,
                        route[index].Position,
                        profile))
                {
                    break;
                }

                removeCount = index - 1;
                retainedConnectorClear = true;
            }

            RemoveRangeStable(route, 1, removeCount);
            return removeCount;
        }

        private static bool RepairSourceConnector(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationCell sourceCell,
            int sourceZoneIndex,
            NativeList<C3NavigationTopologyTrackPoint> route,
            NativeList<float2> localPath,
            C3NavigationTraversalProfile profile,
            ref C3NavigationStaticIrregularCollisionWorkspace
                collisionWorkspace,
            NativeList<C3NavigationTopologyTrackPoint> rebuilt,
            NativeList<C3NavigationTopologyTrackPoint> connector,
            out int insertedPointCount)
        {
            insertedPointCount = 0;
            int prefixEnd = 1;
            // A two-point route has no middle anchor to replace with a helper.
            if (route.Length > 2 && !C3NavigationLineTrace.HasClearLine(
                    ref map,
                    dynamicTags,
                    route[0].Position,
                    route[1].Position,
                    C3NavigationTraversalProfiles.TopologyBuild))
            {
                if (!BuildPathToZoneCenter(
                        ref map,
                        topology,
                        sourceCell,
                        sourceZoneIndex,
                        localPath))
                {
                    return false;
                }

                float2 fixedAnchor = route[2].Position;
                bool helperVisible = false;
                for (int index = 0; index < localPath.Length; index++)
                {
                    InsertAt(route, index + 1, Endpoint(localPath[index]));
                    insertedPointCount++;
                    if (!C3NavigationLineTrace.HasClearLine(
                            ref map,
                            dynamicTags,
                            fixedAnchor,
                            localPath[index],
                            profile))
                    {
                        continue;
                    }

                    RemoveAtStable(route, index + 2);
                    prefixEnd = index + 1;
                    helperVisible = true;
                    break;
                }

                if (!helperVisible)
                {
                    prefixEnd = insertedPointCount + 1;
                }
            }

            while (prefixEnd < route.Length - 1 &&
                   !IsPointCellPassable(
                       ref map,
                       dynamicTags,
                       route[prefixEnd].Position,
                       profile))
            {
                prefixEnd++;
            }

            connector.Clear();
            for (int index = 0; index <= prefixEnd; index++)
            {
                connector.Add(route[index]);
            }

            C3NavigationStaticIrregularCollision.Avoid(
                ref map,
                dynamicTags,
                connector,
                profile,
                ref collisionWorkspace);

            rebuilt.Clear();
            rebuilt.AddRange(connector.AsArray());
            for (int index = prefixEnd + 1; index < route.Length; index++)
            {
                rebuilt.Add(route[index]);
            }

            Replace(route, rebuilt);
            CleanupLeadingBlockedSegments(
                ref map,
                dynamicTags,
                route,
                profile);
            return true;
        }

        private static void CleanupLeadingBlockedSegments(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            NativeList<C3NavigationTopologyTrackPoint> route,
            C3NavigationTraversalProfile profile)
        {
            if (IsPointCellPassable(
                    ref map,
                    dynamicTags,
                    route[0].Position,
                    profile))
            {
                return;
            }

            int skippedPointCount = 0;
            float2 collisionExit = route[0].Position;
            bool segmentClear = false;
            while (!segmentClear && skippedPointCount + 1 < route.Length)
            {
                float2 segmentStart = route[skippedPointCount].Position;
                C3NavigationCollisionSpanTrace trace =
                    C3NavigationLineTrace.TraceFirstBlockedRun(
                        ref map,
                        dynamicTags,
                        segmentStart,
                        route[skippedPointCount + 1].Position,
                        profile);
                segmentClear = trace.IsClear;
                collisionExit = trace.CollisionEnd;
                if (math.distance(collisionExit, segmentStart) > 0f)
                {
                    break;
                }

                skippedPointCount++;
            }

            if (skippedPointCount == 0)
            {
                return;
            }

            RemoveRangeStable(route, 1, skippedPointCount);
            InsertAt(route, 1, Endpoint(collisionExit));
        }

        private static bool RepairTargetConnector(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationCell targetCell,
            int targetZoneIndex,
            NativeList<C3NavigationTopologyTrackPoint> route,
            NativeList<float2> localPath,
            C3NavigationTraversalProfile profile,
            ref C3NavigationStaticIrregularCollisionWorkspace
                collisionWorkspace,
            NativeList<C3NavigationTopologyTrackPoint> connector,
            out int insertedPointCount)
        {
            insertedPointCount = 0;
            int originalCount = route.Length;
            int suffixStart = originalCount - 2;
            if (!C3NavigationLineTrace.HasClearLine(
                    ref map,
                    dynamicTags,
                    route[originalCount - 1].Position,
                    route[originalCount - 2].Position,
                    C3NavigationTraversalProfiles.TopologyBuild))
            {
                if (!BuildPathToZoneCenter(
                        ref map,
                        topology,
                        targetCell,
                        targetZoneIndex,
                        localPath))
                {
                    return false;
                }

                float2 precedingAnchor = route[originalCount - 3].Position;
                for (int index = 0; index < localPath.Length; index++)
                {
                    InsertAt(
                        route,
                        originalCount - 1,
                        Endpoint(localPath[index]));
                    insertedPointCount++;
                    if (!C3NavigationLineTrace.HasClearLine(
                            ref map,
                            dynamicTags,
                            precedingAnchor,
                            localPath[index],
                            profile))
                    {
                        continue;
                    }

                    RemoveAtStable(route, originalCount - 2);
                    break;
                }
            }

            while (suffixStart > 0 &&
                   !IsPointCellPassable(
                       ref map,
                       dynamicTags,
                       route[suffixStart].Position,
                       profile))
            {
                suffixStart--;
            }

            connector.Clear();
            for (int index = suffixStart; index < route.Length; index++)
            {
                connector.Add(route[index]);
            }

            route.ResizeUninitialized(suffixStart);
            C3NavigationStaticIrregularCollision.Avoid(
                ref map,
                dynamicTags,
                connector,
                profile,
                ref collisionWorkspace);

            route.AddRange(connector.AsArray());
            return true;
        }

        // False when the distance field has no descent from the cell: the
        // request fails alone. An assert here aborted the whole path batch,
        // and every request queued behind it waited forever.
        private static bool BuildPathToZoneCenter(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            C3NavigationCell start,
            int zoneIndex,
            NativeList<float2> path)
        {
            path.Clear();
            int cellIndex = start.Row * map.Width + start.Column;
            int distance = topology.DistanceByCell[cellIndex];
            if (topology.ZoneByCell[cellIndex] != zoneIndex || distance < 0)
            {
                return false;
            }

            int column = start.Column;
            int row = start.Row;
            for (int remaining = distance; remaining >= 0; remaining--)
            {
                float3 center = C3NavigationMapQueries.CellToWorld(
                    ref map,
                    new C3NavigationCell(column, row));
                path.Add(center.xz);
                if (remaining == 0)
                {
                    break;
                }

                bool found = false;
                for (int direction = 0; direction < 8; direction++)
                {
                    int2 offset = Direction(direction);
                    int candidateColumn = column + offset.x;
                    int candidateRow = row + offset.y;
                    if (!C3NavigationMapQueries.IsValidCell(
                            ref map,
                            candidateColumn,
                            candidateRow))
                    {
                        continue;
                    }

                    int candidateIndex =
                        candidateRow * map.Width + candidateColumn;
                    if (topology.ZoneByCell[candidateIndex] == zoneIndex &&
                        topology.DistanceByCell[candidateIndex] ==
                        remaining - 1)
                    {
                        column = candidateColumn;
                        row = candidateRow;
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return false;
                }
            }

            path.Add(topology.Zones[zoneIndex].Center);
            return true;
        }

        private static int2 Direction(int direction)
        {
            UnityEngine.Debug.Assert(
                (uint)direction < NeighbourDirectionCount);
            bool diagonal = direction >= 4;
            int horizontalBit = math.select(
                direction & 1,
                (direction >> 1) & 1,
                diagonal);
            int horizontal = math.select(
                0,
                horizontalBit * 2 - 1,
                direction < 2 | diagonal);
            int vertical = math.select(
                0,
                (direction & 1) * 2 - 1,
                direction >= 2);
            return new int2(horizontal, vertical);
        }

        private static bool TryWorldToCell(
            ref C3NavigationMapBlob map,
            float2 world,
            out C3NavigationCell cell)
        {
            return C3NavigationMapQueries.TryWorldToCell(
                ref map,
                new float3(world.x, 0f, world.y),
                out cell);
        }

        private static int ZoneIndex(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            C3NavigationCell cell)
        {
            return topology.ZoneByCell[
                cell.Row * map.Width + cell.Column];
        }

        private static C3NavigationTopologyTrackPoint Endpoint(float2 position)
        {
            return new C3NavigationTopologyTrackPoint
            {
                Position = position,
                ZoneIndex = -1,
                TraceAnchor = 1
            };
        }

        private static bool IsPointCellPassable(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 position,
            C3NavigationTraversalProfile profile)
        {
            bool isInsideMap = TryWorldToCell(
                ref map,
                position,
                out C3NavigationCell cell);
            UnityEngine.Debug.Assert(isInsideMap);
            return !C3NavigationMapQueries.IsBlocked(
                ref map,
                dynamicTags,
                cell,
                profile);
        }

        private static void InsertAt(
            NativeList<C3NavigationTopologyTrackPoint> route,
            int index,
            C3NavigationTopologyTrackPoint point)
        {
            int originalLength = route.Length;
            route.ResizeUninitialized(originalLength + 1);
            for (int source = originalLength - 1; source >= index; source--)
            {
                route[source + 1] = route[source];
            }

            route[index] = point;
        }

        private static void RemoveAtStable(
            NativeList<C3NavigationTopologyTrackPoint> route,
            int index)
        {
            RemoveRangeStable(route, index, 1);
        }

        private static void RemoveRangeStable(
            NativeList<C3NavigationTopologyTrackPoint> route,
            int start,
            int count)
        {
            if (count <= 0)
            {
                return;
            }

            int target = start;
            for (int source = start + count;
                 source < route.Length;
                 source++)
            {
                route[target++] = route[source];
            }

            route.ResizeUninitialized(route.Length - count);
        }

        private static void Replace(
            NativeList<C3NavigationTopologyTrackPoint> route,
            NativeList<C3NavigationTopologyTrackPoint> replacement)
        {
            route.Clear();
            route.AddRange(replacement.AsArray());
        }

        private static C3NavigationStaticFinalRouteResult Result(
            C3NavigationStaticFinalRouteStatus status,
            int sourceTrimmedPointCount = 0,
            int targetTrimmedPointCount = 0,
            int sourceLocalPointCount = 0,
            int targetLocalPointCount = 0)
        {
            return new C3NavigationStaticFinalRouteResult(
                status,
                sourceTrimmedPointCount,
                targetTrimmedPointCount,
                sourceLocalPointCount,
                targetLocalPointCount);
        }
    }
}
