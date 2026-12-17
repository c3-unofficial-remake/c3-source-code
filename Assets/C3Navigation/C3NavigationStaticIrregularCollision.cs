// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Navigation
{
    // A persistent entry of the original's bypass map: one chain id and its distance step.
    internal struct C3NavigationBypassInfo
    {
        public int BypassIndex;
        public int StepIndex;
    }

    internal struct C3NavigationBypassState
    {
        public ulong Revision;
        public int MaxBypassIndex;
        public byte RevisionInitialized;
    }

    public enum C3NavigationStaticIrregularCollisionStatus : byte
    {
        Complete,
        UnsupportedCellSize,
        MissingFinalAnchor,
        DetourUnavailable,
        RepairLimitReached
    }

    public readonly struct C3NavigationStaticIrregularCollisionResult
    {
        internal C3NavigationStaticIrregularCollisionResult(
            C3NavigationStaticIrregularCollisionStatus status,
            int repairedSegmentCount,
            int insertedPointCount,
            int removedPointCount)
        {
            Status = status;
            RepairedSegmentCount = repairedSegmentCount;
            InsertedPointCount = insertedPointCount;
            RemovedPointCount = removedPointCount;
        }

        public C3NavigationStaticIrregularCollisionStatus Status { get; }

        public int RepairedSegmentCount { get; }

        public int InsertedPointCount { get; }

        public int RemovedPointCount { get; }

        public bool IsComplete =>
            Status == C3NavigationStaticIrregularCollisionStatus.Complete;
    }

    internal struct C3NavigationStaticIrregularCollisionWorkspace : IDisposable
    {
        // Each map spans every cell, so it is built on its profile's first
        // search. Lists, not arrays: a job runs on a copy of the workspace,
        // and a list's growth is seen by every copy.
        internal NativeList<C3NavigationBypassInfo> landBypass;
        internal NativeList<C3NavigationBypassInfo> topologyBypass;
        internal NativeList<C3NavigationBypassInfo> waterBypass;
        internal NativeArray<C3NavigationBypassState> bypassState;
        // Ids are unique across the three maps within this workspace.
        internal NativeParallelMultiHashMap<int, int> bypassCells;
        internal NativeList<C3NavigationTopologyTrackPoint> detour;
        internal NativeList<C3NavigationTopologyTrackPoint> rebuilt;
        private int cellCapacity;

        internal C3NavigationStaticIrregularCollisionWorkspace(
            int mapCellCapacity,
            Allocator allocator)
        {
            cellCapacity = mapCellCapacity;
            landBypass = new NativeList<C3NavigationBypassInfo>(allocator);
            topologyBypass = new NativeList<C3NavigationBypassInfo>(allocator);
            waterBypass = new NativeList<C3NavigationBypassInfo>(allocator);
            bypassState = new NativeArray<C3NavigationBypassState>(
                1,
                allocator,
                NativeArrayOptions.ClearMemory);
            bypassCells = new NativeParallelMultiHashMap<int, int>(16, allocator);
            bypassState[0] = new C3NavigationBypassState
            {
                Revision = 0,
                MaxBypassIndex = -1,
                RevisionInitialized = 0
            };
            detour = new NativeList<C3NavigationTopologyTrackPoint>(allocator);
            rebuilt = new NativeList<C3NavigationTopologyTrackPoint>(allocator);
        }

        internal NativeArray<C3NavigationBypassInfo> Bypass(
            C3NavigationTraversalProfile profile)
        {
            NativeList<C3NavigationBypassInfo> bypass =
                profile.Rule == C3NavigationPriorityRule.Equal
                    ? waterBypass
                    : profile.Priority ==
                        C3NavigationTraversalProfiles.TopologyBuild.Priority
                        ? topologyBypass
                        : landBypass;
            if (bypass.Length == 0)
            {
                bypass.Resize(cellCapacity, NativeArrayOptions.UninitializedMemory);
                // Resize rounds the capacity up to a power of two.
                bypass.TrimExcess();
                C3NavigationBypassInfo empty = new()
                {
                    BypassIndex = -1,
                    StepIndex = -1
                };
                for (int index = 0; index < cellCapacity; index++)
                {
                    bypass[index] = empty;
                }
            }

            return bypass.AsArray();
        }

        internal bool IsCreated
        {
            get
            {
                bool isCreated = landBypass.IsCreated;
                UnityEngine.Debug.Assert(
                    topologyBypass.IsCreated == isCreated);
                UnityEngine.Debug.Assert(waterBypass.IsCreated == isCreated);
                UnityEngine.Debug.Assert(bypassState.IsCreated == isCreated);
                UnityEngine.Debug.Assert(bypassCells.IsCreated == isCreated);
                UnityEngine.Debug.Assert(detour.IsCreated == isCreated);
                UnityEngine.Debug.Assert(rebuilt.IsCreated == isCreated);
                return isCreated;
            }
        }

        internal int Capacity => cellCapacity;

        internal ulong Revision => bypassState.IsCreated
            ? bypassState[0].Revision
            : 0UL;

        internal int MaxBypassIndex => bypassState.IsCreated
            ? bypassState[0].MaxBypassIndex
            : -1;

        public void Dispose()
        {
            if (landBypass.IsCreated)
            {
                landBypass.Dispose();
            }

            if (topologyBypass.IsCreated)
            {
                topologyBypass.Dispose();
            }

            if (waterBypass.IsCreated)
            {
                waterBypass.Dispose();
            }

            if (bypassState.IsCreated)
            {
                bypassState.Dispose();
            }

            if (bypassCells.IsCreated)
            {
                bypassCells.Dispose();
            }

            if (detour.IsCreated)
            {
                detour.Dispose();
            }

            if (rebuilt.IsCreated)
            {
                rebuilt.Dispose();
            }

            this = default;
        }
    }

    public static class C3NavigationStaticIrregularCollision
    {
        private static readonly ProfilerMarker AvoidMarker =
            new("C3.Navigation.Path.IrregularCollision.Avoid");
        private static readonly ProfilerMarker BypassBuildMarker =
            new("C3.Navigation.Path.IrregularCollision.BypassBuild");
        private static readonly ProfilerMarker FillMarker =
            new("C3.Navigation.Path.IrregularCollision.Fill");

        private const float NavigationCellSize = 0.5f;
        private const float CellSizeEpsilon = 0.000001f;
        private const double IntersectionEpsilon = 0.0000000001;
        private const double BoundarySnapEpsilon = 0.0001;
        private const float LowerEdgeInset =
            0.000099999997473787516f;
        private const float UpperEdgeInset =
            0.49990001320838928f;
        private const float CollisionProbeLength = 1f;
        private const float CollisionProbeDistance =
            0.7071067811865476f;
        public static C3NavigationStaticIrregularCollisionResult Avoid(
            ref C3NavigationMapBlob map,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            C3NavigationTraversalProfile profile)
        {
            return Avoid(
                ref map,
                default,
                trackPoints,
                profile);
        }

        public static C3NavigationStaticIrregularCollisionResult Avoid(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            C3NavigationTraversalProfile profile)
        {
            int mapCellCount = checked(map.Width * map.Height);
            C3NavigationStaticIrregularCollisionWorkspace workspace =
                new(mapCellCount, Allocator.Temp);
            try
            {
                return Avoid(
                    ref map,
                    dynamicTags,
                    trackPoints,
                    profile,
                    ref workspace);
            }
            finally
            {
                workspace.Dispose();
            }
        }

        internal static C3NavigationStaticIrregularCollisionResult Avoid(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            C3NavigationTraversalProfile profile,
            ref C3NavigationStaticIrregularCollisionWorkspace workspace)
        {
            using var avoidScope = AvoidMarker.Auto();
            if (!trackPoints.IsCreated)
            {
                throw new ArgumentException(
                    "The track points must be created before collision repair",
                    nameof(trackPoints));
            }

            if (math.abs(map.CellSize - NavigationCellSize) > CellSizeEpsilon)
            {
                return Result(
                    C3NavigationStaticIrregularCollisionStatus
                        .UnsupportedCellSize);
            }

            SynchronizeBypassMaps(
                ref map,
                dynamicTags,
                ref workspace);

            int current = NextAnchor(trackPoints, -1);
            if (current < 0)
            {
                return Result(
                    C3NavigationStaticIrregularCollisionStatus.Complete);
            }

            bool detourUnavailable = false;
            int repairedSegmentCount = 0;
            int insertedPointCount = 0;
            int removedPointCount = 0;
            while (current < trackPoints.Length - 1)
            {
                int next = NextAnchor(trackPoints, current);
                if (next < 0)
                {
                    return Result(
                        C3NavigationStaticIrregularCollisionStatus
                            .MissingFinalAnchor,
                        repairedSegmentCount,
                        insertedPointCount,
                        removedPointCount);
                }

                float2 start = trackPoints[current].Position;
                float2 target = trackPoints[next].Position;
                if (math.all(start == target))
                {
                    current = next;
                    continue;
                }

                C3NavigationCollisionSpanTrace trace =
                    C3NavigationLineTrace.TraceFirstBlockedRun(
                        ref map,
                        dynamicTags,
                        start,
                        target,
                        profile);
                bool segmentTraceClear = trace.IsClear;
                float2 collisionStart = trace.CollisionStart;
                float2 collisionEnd = trace.CollisionEnd;
                if (!segmentTraceClear)
                {
                    if (IsCollisionExtended(
                            ref map,
                            dynamicTags,
                            collisionStart,
                            profile))
                    {
                        if (IsCollision(
                                ref map,
                                dynamicTags,
                                collisionEnd,
                                profile))
                        {
                            segmentTraceClear = true;
                        }
                        else
                        {
                            trace = C3NavigationLineTrace
                                .TraceFirstBlockedRun(
                                    ref map,
                                    dynamicTags,
                                    collisionStart,
                                    target,
                                    profile);
                            segmentTraceClear = trace.IsClear;
                            collisionStart = trace.CollisionStart;
                            collisionEnd = trace.CollisionEnd;
                        }
                    }

                    if (!segmentTraceClear)
                    {
                        GetPathUncollidedPoint(
                            ref map,
                            dynamicTags,
                            trackPoints,
                            ref current,
                            ref collisionEnd,
                            profile,
                            ref workspace.rebuilt);
                        next = NextAnchor(trackPoints, current);
                        if (next < 0)
                        {
                            return Result(
                                C3NavigationStaticIrregularCollisionStatus
                                    .MissingFinalAnchor,
                                repairedSegmentCount,
                                insertedPointCount,
                                removedPointCount);
                        }
                        segmentTraceClear = IsCollision(
                            ref map,
                            dynamicTags,
                            collisionEnd,
                            profile);
                    }
                }

                if (segmentTraceClear)
                {
                    current = next;
                    continue;
                }

                bool collisionRunSkipped = false;
                while (true)
                {
                    // Skipping a dead end that the route leaves the way it
                    // came in joins the route where it entered: no blocked
                    // cell is left between entry and exit, so the joined
                    // segment is traced instead.
                    if (math.all(
                            WorldToCell(ref map, collisionStart) ==
                            WorldToCell(ref map, collisionEnd)))
                    {
                        collisionRunSkipped = true;
                        break;
                    }

                    float2 collisionDirection = collisionEnd -
                        collisionStart;
                    float collisionLength = math.length(collisionDirection);
                    bool probeTraceClear = true;
                    float probeCollisionDistance = 0f;
                    float2 probePoint = collisionEnd;
                    float2 probeCollisionEnd = collisionEnd;
                    UnityEngine.Debug.Assert(collisionLength > 0f);
                    collisionDirection /= collisionLength;
                    float probeLength = math.min(
                        CollisionProbeLength,
                        math.distance(
                            collisionEnd,
                            trackPoints[next].Position));
                    probePoint = collisionEnd +
                        collisionDirection * probeLength;
                    C3NavigationCollisionSpanTrace probe =
                        C3NavigationLineTrace.TraceFirstBlockedRun(
                            ref map,
                            dynamicTags,
                            collisionEnd,
                            probePoint,
                            profile);
                    probeTraceClear = probe.IsClear;
                    probeCollisionDistance = math.distance(
                        collisionEnd,
                        probe.CollisionStart);
                    probeCollisionEnd = probe.CollisionEnd;

                    if (math.distance(
                            probePoint,
                            probeCollisionEnd) == 0f &&
                        IsCollision(
                            ref map,
                            dynamicTags,
                            probePoint,
                            profile))
                    {
                        probe = C3NavigationLineTrace.TraceFirstBlockedRun(
                            ref map,
                            dynamicTags,
                            collisionEnd,
                            trackPoints[next].Position,
                            profile);
                        probeCollisionEnd = probe.CollisionEnd;
                        if (IsCollision(
                                ref map,
                                dynamicTags,
                                probeCollisionEnd,
                                profile))
                        {
                            GetPathUncollidedPoint(
                                ref map,
                                dynamicTags,
                                trackPoints,
                                ref current,
                                ref probeCollisionEnd,
                                profile,
                                ref workspace.rebuilt);
                            next = NextAnchor(trackPoints, current);
                            if (next < 0)
                            {
                                return Result(
                                    C3NavigationStaticIrregularCollisionStatus
                                        .MissingFinalAnchor,
                                    repairedSegmentCount,
                                    insertedPointCount,
                                    removedPointCount);
                            }
                            if (!IsCollision(
                                    ref map,
                                    dynamicTags,
                                    probeCollisionEnd,
                                    profile))
                            {
                                collisionEnd = probeCollisionEnd;
                            }
                        }
                        else
                        {
                            collisionEnd = probeCollisionEnd;
                        }
                    }

                    if (!probeTraceClear &&
                        probeCollisionDistance <= CollisionProbeDistance)
                    {
                        collisionEnd = probeCollisionEnd;
                    }

                    if (probeTraceClear ||
                        probeCollisionDistance > CollisionProbeDistance ||
                        math.distance(probePoint, probeCollisionEnd) == 0f)
                    {
                        break;
                    }
                }

                if (collisionRunSkipped)
                {
                    continue;
                }

                ref NativeList<C3NavigationTopologyTrackPoint> detour =
                    ref workspace.detour;
                if (!TryBuildBypassDetour(
                        ref map,
                        dynamicTags,
                        collisionStart,
                        collisionEnd,
                        profile,
                        ref workspace))
                {
                    detourUnavailable = true;
                }

                if (detour.Length >= 3)
                {
                    C3NavigationTopologyTrackPoint first = detour[0];
                    CorrectEndpoint(
                        ref map,
                        ref first,
                        collisionStart,
                        trackPoints[current]);
                    detour[0] = first;

                    int lastIndex = detour.Length - 1;
                    C3NavigationTopologyTrackPoint last =
                        detour[lastIndex];
                    CorrectEndpoint(
                        ref map,
                        ref last,
                        collisionEnd,
                        trackPoints[next]);
                    detour[lastIndex] = last;

                    int removed = next - current - 1;
                    int detourLength = detour.Length;
                    Splice(
                        trackPoints,
                        current,
                        next,
                        detour,
                        ref workspace.rebuilt);
                    repairedSegmentCount++;
                    insertedPointCount += detourLength;
                    removedPointCount += removed;
                    current += detourLength;
                }
                else
                {
                    current = next;
                }
            }

            return Result(
                detourUnavailable
                    ? C3NavigationStaticIrregularCollisionStatus
                        .DetourUnavailable
                    : C3NavigationStaticIrregularCollisionStatus.Complete,
                repairedSegmentCount,
                insertedPointCount,
                removedPointCount);
        }


        private static void GetPathUncollidedPoint(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            ref int current,
            ref float2 collisionPoint,
            C3NavigationTraversalProfile profile,
            ref NativeList<C3NavigationTopologyTrackPoint> rebuilt)
        {
            int original = current;
            bool collision = IsCollision(
                ref map,
                dynamicTags,
                collisionPoint,
                profile);
            while (collision && current < trackPoints.Length - 2)
            {
                current = NextAnchor(trackPoints, current);
                UnityEngine.Debug.Assert(current >= 0);

                int next = NextAnchor(trackPoints, current);
                if (next < 0)
                {
                    break;
                }

                C3NavigationCollisionSpanTrace trace =
                    C3NavigationLineTrace.TraceFirstBlockedRun(
                        ref map,
                        dynamicTags,
                        trackPoints[current].Position,
                        trackPoints[next].Position,
                        profile);
                collisionPoint = trace.CollisionEnd;
                collision = IsCollision(
                    ref map,
                    dynamicTags,
                    collisionPoint,
                    profile);
            }

            if (!collision && original < current)
            {
                rebuilt.Clear();
                for (int index = 0; index <= original; index++)
                {
                    rebuilt.Add(trackPoints[index]);
                }

                for (int index = current + 1;
                     index < trackPoints.Length;
                     index++)
                {
                    rebuilt.Add(trackPoints[index]);
                }

                trackPoints.Clear();
                trackPoints.AddRange(rebuilt.AsArray());
                current = original;
            }
        }

        private static bool IsCollision(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 position,
            C3NavigationTraversalProfile profile)
        {
            return !IsPassable(
                ref map,
                dynamicTags,
                WorldToCell(ref map, position),
                profile);
        }

        private static bool IsCollisionExtended(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 position,
            C3NavigationTraversalProfile profile)
        {
            float mapZ = map.RowDirection ==
                C3NavigationGridRowDirection.NegativeZ
                ? -position.y
                : position.y;
            float gridX = position.x * 2f + map.Width * 0.5f;
            float gridZ = mapZ * 2f + map.Height * 0.5f;
            int cellX = (int)math.floor(gridX);
            int cellZ = (int)math.floor(gridZ);
            bool onXBoundary = math.abs(gridX - cellX) <
                CellSizeEpsilon;
            bool onZBoundary = math.abs(gridZ - cellZ) <
                CellSizeEpsilon;

            int minimumX = onXBoundary ? cellX - 1 : cellX;
            int minimumZ = onZBoundary ? cellZ - 1 : cellZ;
            for (int x = minimumX; x <= cellX; x++)
            {
                for (int z = minimumZ; z <= cellZ; z++)
                {
                    if (!IsPassable(
                            ref map,
                            dynamicTags,
                            new int2(x, z),
                            profile))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal static bool TryBuildBypassDetour(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 collisionStart,
            float2 collisionEnd,
            C3NavigationTraversalProfile profile,
            ref C3NavigationStaticIrregularCollisionWorkspace workspace)
        {
            using var buildScope = BypassBuildMarker.Auto();
            ref NativeList<C3NavigationTopologyTrackPoint> output =
                ref workspace.detour;
            output.Clear();

            float2 gridStart = ToGridPosition(ref map, collisionStart);
            float2 gridTarget = ToGridPosition(ref map, collisionEnd);
            float halfWidth = map.Width * 0.25f;
            float halfHeight = map.Height * 0.25f;
            if (gridStart.x < -halfWidth || gridStart.x > halfWidth ||
                gridStart.y < -halfHeight || gridStart.y > halfHeight ||
                gridTarget.x < -halfWidth || gridTarget.x > halfWidth ||
                gridTarget.y < -halfHeight || gridTarget.y > halfHeight)
            {
                return false;
            }

            int2 startCell = WorldToCell(ref map, collisionStart);
            int2 targetCell = WorldToCell(ref map, collisionEnd);
            bool hasBlockedWitness = false;
            for (int offsetX = -1; offsetX <= 1; offsetX++)
            {
                for (int offsetZ = -1; offsetZ <= 1; offsetZ++)
                {
                    if ((offsetX != 0 || offsetZ != 0) &&
                        C3NavigationMapQueries.IsValidCell(
                            ref map,
                            startCell.x + offsetX,
                            startCell.y + offsetZ) &&
                        !IsPassable(
                            ref map,
                            dynamicTags,
                            startCell + new int2(offsetX, offsetZ),
                            profile))
                    {
                        hasBlockedWitness = true;
                    }
                }
            }

            if (!hasBlockedWitness)
            {
                return false;
            }

            NativeArray<C3NavigationBypassInfo> bypass =
                workspace.Bypass(profile);
            int bypassId = -1;
            int startDistance = GetMapValue(
                ref map,
                bypass,
                ref startCell,
                ref bypassId);
            int targetDistance = GetMapValue(
                ref map,
                bypass,
                ref targetCell,
                ref bypassId);
            if (startDistance < 0 || targetDistance < 0)
            {
                C3NavigationBypassState state = workspace.bypassState[0];
                state.MaxBypassIndex++;
                bypassId = state.MaxBypassIndex;
                workspace.bypassState[0] = state;
                bool built = BuildBypassMap(
                    ref map,
                    dynamicTags,
                    bypass,
                    workspace.bypassCells,
                    startCell,
                    bypassId,
                    profile,
                    out int2 firstFinal);
                if (!built)
                {
                    // A retry is a separate build, never another chain under
                    // the failed attempt's id.
                    state.MaxBypassIndex++;
                    bypassId = state.MaxBypassIndex;
                    workspace.bypassState[0] = state;
                    BuildBypassMap(
                        ref map,
                        dynamicTags,
                        bypass,
                        workspace.bypassCells,
                        firstFinal,
                        bypassId,
                        profile,
                        out _);
                }

                bypassId = -1;
                startDistance = GetMapValue(
                    ref map,
                    bypass,
                    ref startCell,
                    ref bypassId);
                targetDistance = GetMapValue(
                    ref map,
                    bypass,
                    ref targetCell,
                    ref bypassId);
            }

            if (startDistance < 0 || targetDistance < 0)
            {
                AddPoint(ref output, collisionStart);
                AddPoint(ref output, collisionEnd);
                return false;
            }

            if (math.abs(startCell.x - targetCell.x) < 2 &&
                math.abs(startCell.y - targetCell.y) < 2)
            {
                AddPoint(ref output, collisionStart);
                float2 startPosition = CellPosition(ref map, startCell);
                if (math.distance(collisionStart, startPosition) > 0f)
                {
                    AddPoint(ref output, startPosition);
                }
                float2 targetPosition = CellPosition(ref map, targetCell);
                if (math.distance(collisionEnd, targetPosition) > 0.000001f)
                {
                    AddPoint(ref output, targetPosition);
                }
                AddPoint(ref output, collisionEnd);
                return true;
            }

            int stepSign = startDistance < targetDistance ? -1 : 1;
            int routeSteps = FillTrackPoints(
                ref map,
                bypass,
                startCell,
                targetCell,
                collisionStart,
                collisionEnd,
                stepSign,
                bypassId,
                ref output);
            if (routeSteps == 0 ||
                math.abs(targetDistance - startDistance) < routeSteps)
            {
                routeSteps = FillTrackPoints(
                    ref map,
                    bypass,
                    startCell,
                    targetCell,
                    collisionStart,
                    collisionEnd,
                    -stepSign,
                    bypassId,
                    ref output);
            }
            return routeSteps > 0;
        }

        internal static bool BuildBypassMap(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            NativeArray<C3NavigationBypassInfo> bypass,
            NativeParallelMultiHashMap<int, int> bypassCells,
            int2 seed,
            int bypassId,
            C3NavigationTraversalProfile profile,
            out int2 final)
        {
            final = new int2(-1, -1);
            UnityEngine.Debug.Assert(C3NavigationMapQueries.IsValidCell(
                ref map,
                seed.x,
                seed.y));

            int2 previous = new(-1, -1);
            int2 current = seed;
            int currentDistance = 0;
            while (bypass[CellIndex(ref map, current)].StepIndex < 0)
            {
                int currentIndex = CellIndex(ref map, current);
                bypass[currentIndex] = new C3NavigationBypassInfo
                {
                    BypassIndex = bypassId,
                    StepIndex = currentDistance
                };
                bypassCells.Add(bypassId, currentIndex);
                currentDistance++;

                bool hasNext = false;
                int2 next = new(-1, -1);
                int bestNeighbourScore = 0;
                int minX = math.max(current.x - 1, 0);
                int maxX = math.min(current.x + 1, map.Width - 1);
                int minZ = math.max(current.y - 1, 0);
                int maxZ = math.min(current.y + 1, map.Height - 1);
                for (int candidateX = minX;
                     candidateX <= maxX;
                     candidateX++)
                {
                    for (int candidateZ = minZ;
                         candidateZ <= maxZ;
                         candidateZ++)
                    {
                        int2 candidate = new(candidateX, candidateZ);
                        if (math.all(candidate == current) ||
                            Manhattan(candidate, previous) <= 1 ||
                            !IsPassable(
                                ref map,
                                dynamicTags,
                                candidate,
                                profile))
                        {
                            continue;
                        }

                        int score = Manhattan(candidate, current);
                        if (score > bestNeighbourScore &&
                            CheckNeighbourCollision(
                                ref map,
                                dynamicTags,
                                current,
                                candidate,
                                profile))
                        {
                            bestNeighbourScore = score;
                            hasNext = true;
                            next = candidate;
                        }
                    }
                }

                bool cannotContinue = !hasNext;
                if (hasNext)
                {
                    C3NavigationBypassInfo nextInfo =
                        bypass[CellIndex(ref map, next)];
                    cannotContinue = nextInfo.StepIndex > 0 ||
                        (nextInfo.BypassIndex >= 0 &&
                         nextInfo.BypassIndex != bypassId);
                }

                if (cannotContinue)
                {
                    if (!IsInterior(ref map, seed) &&
                        !IsInterior(ref map, next))
                    {
                        return true;
                    }

                    final = current;
                    currentDistance = bypass[currentIndex].StepIndex;
                    bypass[currentIndex] = EmptyBypassInfo();
                    if (currentDistance - 1 < 0)
                    {
                        bypassCells.Remove(bypassId);
                        return false;
                    }

                    do
                    {
                        currentDistance--;
                        minX = math.max(current.x - 1, 0);
                        maxX = math.min(current.x + 1, map.Width - 1);
                        minZ = math.max(current.y - 1, 0);
                        maxZ = math.min(current.y + 1, map.Height - 1);
                        for (int candidateX = minX;
                             candidateX <= maxX;
                             candidateX++)
                        {
                            for (int candidateZ = minZ;
                                 candidateZ <= maxZ;
                                 candidateZ++)
                            {
                                int candidateIndex = candidateZ * map.Width +
                                    candidateX;
                                C3NavigationBypassInfo candidate =
                                    bypass[candidateIndex];
                                // The original checks only the step and can
                                // erase an adjacent cached chain.
                                if (candidate.BypassIndex == bypassId &&
                                    candidate.StepIndex ==
                                    currentDistance)
                                {
                                    bypass[candidateIndex] = EmptyBypassInfo();
                                    current = new int2(
                                        candidateX,
                                        candidateZ);
                                }
                            }
                        }
                    } while (currentDistance > 0);
                    bypassCells.Remove(bypassId);
                    return false;
                }

                previous = current;
                current = next;
            }
            return true;
        }

        private static void SynchronizeBypassMaps(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            ref C3NavigationStaticIrregularCollisionWorkspace workspace)
        {
            C3NavigationBypassState state = workspace.bypassState[0];
            if (state.RevisionInitialized == 0)
            {
                state.Revision = dynamicTags.Revision;
                state.RevisionInitialized = 1;
                workspace.bypassState[0] = state;
                return;
            }

            if (state.Revision == dynamicTags.Revision)
            {
                return;
            }

            bool hasCompleteDelta = dynamicTags.Revision ==
                state.Revision + 1 &&
                dynamicTags.ChangedCells.IsCreated &&
                dynamicTags.ChangedCellCount > 0;
            if (!hasCompleteDelta)
            {
                ResetBypassMap(workspace.landBypass.AsArray());
                ResetBypassMap(workspace.topologyBypass.AsArray());
                ResetBypassMap(workspace.waterBypass.AsArray());
                workspace.bypassCells.Clear();
                state.MaxBypassIndex = -1;
            }
            else
            {
                int changedCount = math.min(
                    dynamicTags.ChangedCellCount,
                    dynamicTags.ChangedCells.Length);
                for (int changedIndex = 0;
                     changedIndex < changedCount;
                     changedIndex++)
                {
                    int cellIndex = dynamicTags.ChangedCells[changedIndex];
                    UnityEngine.Debug.Assert(
                        (uint)cellIndex < (uint)(map.Width * map.Height));

                    int2 changed = IndexToCell(ref map, cellIndex);
                    InvalidateBypassesAroundCell(
                        ref map,
                        workspace.landBypass.AsArray(),
                        workspace.bypassCells,
                        changed);
                    InvalidateBypassesAroundCell(
                        ref map,
                        workspace.topologyBypass.AsArray(),
                        workspace.bypassCells,
                        changed);
                    InvalidateBypassesAroundCell(
                        ref map,
                        workspace.waterBypass.AsArray(),
                        workspace.bypassCells,
                        changed);
                }
            }

            state.Revision = dynamicTags.Revision;
            workspace.bypassState[0] = state;
        }

        private static void InvalidateBypassesAroundCell(
            ref C3NavigationMapBlob map,
            NativeArray<C3NavigationBypassInfo> bypass,
            NativeParallelMultiHashMap<int, int> bypassCells,
            int2 changed)
        {
            if (bypass.Length == 0)
            {
                return;
            }

            int minX = math.max(changed.x - 1, 0);
            int maxX = math.min(changed.x + 1, map.Width - 1);
            int minZ = math.max(changed.y - 1, 0);
            int maxZ = math.min(changed.y + 1, map.Height - 1);
            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    C3NavigationBypassInfo info = bypass[z * map.Width + x];
                    if (info.BypassIndex >= 0)
                    {
                        InvalidateBypassChain(bypass, bypassCells, info.BypassIndex);
                    }
                }
            }
        }

        private static void InvalidateBypassChain(
            NativeArray<C3NavigationBypassInfo> bypass,
            NativeParallelMultiHashMap<int, int> bypassCells,
            int bypassId)
        {
            // The id's cell list survives a gap; no contour walk or map scan.
            if (bypassCells.TryGetFirstValue(bypassId, out int index, out var iterator))
            {
                do
                {
                    if (bypass[index].BypassIndex == bypassId)
                    {
                        bypass[index] = EmptyBypassInfo();
                    }
                } while (bypassCells.TryGetNextValue(out index, ref iterator));
            }
            bypassCells.Remove(bypassId);
        }

        private static void ResetBypassMap(
            NativeArray<C3NavigationBypassInfo> bypass)
        {
            C3NavigationBypassInfo empty = EmptyBypassInfo();
            for (int index = 0; index < bypass.Length; index++)
            {
                bypass[index] = empty;
            }
        }

        private static int GetMapValue(
            ref C3NavigationMapBlob map,
            NativeArray<C3NavigationBypassInfo> bypass,
            ref int2 cell,
            ref int bypassId)
        {
            C3NavigationBypassInfo current =
                bypass[CellIndex(ref map, cell)];
            int value;
            if (bypassId < 0)
            {
                value = current.StepIndex;
                bypassId = current.BypassIndex;
            }
            else if (current.BypassIndex == bypassId)
            {
                value = current.StepIndex;
            }
            else
            {
                value = -1;
            }

            if (value >= 0)
            {
                return value;
            }

            int minX = math.max(cell.x - 1, 0);
            int maxX = math.min(cell.x + 1, map.Width - 1);
            int minZ = math.max(cell.y - 1, 0);
            int maxZ = math.min(cell.y + 1, map.Height - 1);
            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    int2 candidate = new(x, z);
                    if (math.all(candidate == cell))
                    {
                        continue;
                    }

                    C3NavigationBypassInfo info =
                        bypass[CellIndex(ref map, candidate)];
                    if (info.StepIndex >= 0 &&
                        (bypassId < 0 || info.BypassIndex == bypassId))
                    {
                        cell = candidate;
                        bypassId = info.BypassIndex;
                        return info.StepIndex;
                    }
                }
            }

            return -1;
        }

        private static void FindLastStepNeighbour(
            ref C3NavigationMapBlob map,
            NativeArray<C3NavigationBypassInfo> bypass,
            int2 current,
            int bypassId,
            int stepIndex,
            ref int2 neighbour)
        {
            int minX = math.max(current.x - 1, 0);
            int maxX = math.min(current.x + 1, map.Width - 1);
            int minZ = math.max(current.y - 1, 0);
            int maxZ = math.min(current.y + 1, map.Height - 1);
            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    int2 candidate = new(x, z);
                    C3NavigationBypassInfo info =
                        bypass[CellIndex(ref map, candidate)];
                    if (info.BypassIndex == bypassId &&
                        info.StepIndex == stepIndex)
                    {
                        neighbour = candidate;
                    }
                }
            }
        }

        private static int Manhattan(int2 left, int2 right)
        {
            return math.abs(left.x - right.x) +
                math.abs(left.y - right.y);
        }

        private static bool IsInterior(
            ref C3NavigationMapBlob map,
            int2 cell)
        {
            return cell.x >= 1 && cell.x < map.Width - 1 &&
                cell.y >= 1 && cell.y < map.Height - 1;
        }

        private static C3NavigationBypassInfo EmptyBypassInfo()
        {
            return new C3NavigationBypassInfo
            {
                BypassIndex = -1,
                StepIndex = -1
            };
        }

        internal static int FillTrackPoints(
            ref C3NavigationMapBlob map,
            NativeArray<C3NavigationBypassInfo> bypass,
            int2 startCell,
            int2 targetCell,
            float2 start,
            float2 target,
            int stepSign,
            int bypassId,
            ref NativeList<C3NavigationTopologyTrackPoint> detour,
            int stepLimit = -1)
        {
            using var fillScope = FillMarker.Auto();
            detour.Clear();
            AddPoint(ref detour, start);

            int2 current = startCell;
            int2 direction = default;
            int routeSteps = 0;
            while (math.any(current != targetCell))
            {
                // Tests can bound this real loop without bounding production calls.
                if (stepLimit >= 0 && routeSteps >= stepLimit)
                {
                    detour.Clear();
                    return -1;
                }
                int2 next = FindNextBypassStep(
                    ref map, bypass, current, startCell, direction,
                    stepSign, bypassId);

                if (next.x < 0 || next.y < 0)
                {
                    detour.Clear();
                    AddPoint(ref detour, start);
                    routeSteps = 0;
                    break;
                }

                int2 nextDirection = next - current;
                if (math.any(nextDirection != direction))
                {
                    AddPoint(ref detour, CellPosition(ref map, current));
                    direction = nextDirection;
                }
                current = next;
                if (math.all(current == startCell))
                {
                    detour.Clear();
                    AddPoint(ref detour, start);
                    routeSteps = 0;
                    break;
                }
                routeSteps++;
            }

            if (routeSteps > 0)
            {
                UnityEngine.Debug.Assert(math.all(current == targetCell));
                AddPoint(ref detour, CellPosition(ref map, targetCell));
            }
            AddPoint(ref detour, target);
            return routeSteps;
        }

        private static int2 FindNextBypassStep(
            ref C3NavigationMapBlob map,
            NativeArray<C3NavigationBypassInfo> bypass,
            int2 current,
            int2 startCell,
            int2 direction,
            int stepSign,
            int bypassId)
        {
            int2 next = new(-1, -1);
            int desiredStep = bypass[
                CellIndex(ref map, current)].StepIndex + stepSign;
            if (desiredStep >= 0)
            {
                int2 straight = current + direction;
                if (C3NavigationMapQueries.IsValidCell(
                        ref map, straight.x, straight.y))
                {
                    C3NavigationBypassInfo straightInfo = bypass[
                        CellIndex(ref map, straight)];
                    if (straightInfo.BypassIndex == bypassId &&
                        straightInfo.StepIndex == desiredStep)
                    {
                        next = straight;
                    }
                }

                if (next.x < 0)
                {
                    FindLastStepNeighbour(
                        ref map,
                        bypass,
                        current,
                        bypassId,
                        desiredStep,
                        ref next);
                }
            }

            if (next.x < 0)
            {
                int minX = math.max(current.x - 1, 0);
                int maxX = math.min(current.x + 1, map.Width - 1);
                int minZ = math.max(current.y - 1, 0);
                int maxZ = math.min(current.y + 1, map.Height - 1);
                int originalStartDistance = bypass[
                    CellIndex(ref map, startCell)].StepIndex;
                for (int candidateX = minX;
                     candidateX <= maxX;
                     candidateX++)
                {
                    for (int candidateZ = minZ;
                         candidateZ <= maxZ;
                         candidateZ++)
                    {
                        int2 candidate = new(candidateX, candidateZ);
                        if (math.all(candidate == current))
                        {
                            continue;
                        }

                        C3NavigationBypassInfo candidateInfo = bypass[
                            CellIndex(ref map, candidate)];
                        if (candidateInfo.BypassIndex != bypassId)
                        {
                            continue;
                        }

                        if ((desiredStep < 1 &&
                             originalStartDistance <=
                                candidateInfo.StepIndex) ||
                            (stepSign > 0 && desiredStep > 0 &&
                             candidateInfo.StepIndex == 0))
                        {
                            next = candidate;
                        }
                    }
                }
            }

            return next;
        }

        private static bool CheckNeighbourCollision(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            int2 current,
            int2 candidate,
            C3NavigationTraversalProfile profile)
        {
            int minOffsetX = candidate.x < 1 ? 0 : -1;
            int maxOffsetX = candidate.x < map.Width - 1 ? 1 : 0;
            int minOffsetZ = candidate.y < 1 ? 0 : -1;
            int maxOffsetZ = candidate.y < map.Height - 1 ? 1 : 0;
            for (int offsetX = minOffsetX;
                 offsetX <= maxOffsetX;
                 offsetX++)
            {
                for (int offsetZ = minOffsetZ;
                     offsetZ <= maxOffsetZ;
                     offsetZ++)
                {
                    int2 neighbour = candidate +
                        new int2(offsetX, offsetZ);
                    if ((offsetX != 0 || offsetZ != 0) &&
                        math.abs(neighbour.x - current.x) < 2 &&
                        math.abs(neighbour.y - current.y) < 2 &&
                        !IsPassable(
                            ref map,
                            dynamicTags,
                            neighbour,
                            profile))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static void CorrectEndpoint(
            ref C3NavigationMapBlob map,
            ref C3NavigationTopologyTrackPoint endpoint,
            float2 collision,
            C3NavigationTopologyTrackPoint anchor)
        {
            if (math.all(
                    WorldToCell(ref map, collision) ==
                    WorldToCell(ref map, anchor.Position)))
            {
                endpoint.Position = anchor.Position;
                return;
            }

            float2 gridCollision = ToGridPosition(ref map, collision);
            float2 gridAnchor = ToGridPosition(ref map, anchor.Position);
            float offsetX = gridAnchor.x <= gridCollision.x
                ? LowerEdgeInset
                : UpperEdgeInset;
            float offsetZ = gridAnchor.y <= gridCollision.y
                ? LowerEdgeInset
                : UpperEdgeInset;
            // At an exact grid boundary, choose the cell towards the anchor.
            // Keep the grid conversion in double precision to avoid rounding
            // nearby collision positions onto a boundary.
            // A trace that leaves exactly through a cell corner reports it a
            // few ulps off, on either side: snap it onto the boundary.
            double gridX = SnapToBoundary(
                (double)gridCollision.x * 2 + map.Width * 0.5);
            double gridZ = SnapToBoundary(
                (double)gridCollision.y * 2 + map.Height * 0.5);
            float collisionCellX = (float)(gridAnchor.x < gridCollision.x
                ? math.ceil(gridX) - 1
                : math.floor(gridX));
            float collisionCellZ = (float)(gridAnchor.y < gridCollision.y
                ? math.ceil(gridZ) - 1
                : math.floor(gridZ));
            float baseX = 0.5f *
                (collisionCellX - map.Width * 0.5f);
            float baseZ = 0.5f *
                (collisionCellZ - map.Height * 0.5f);

            bool intersectsHorizontal = TryLineIntersection(
                gridCollision,
                gridAnchor,
                new float2(baseX, baseZ + offsetZ),
                new float2(baseX + NavigationCellSize, baseZ + offsetZ),
                out float2 horizontalIntersection);
            bool intersectsVertical = TryLineIntersection(
                gridCollision,
                gridAnchor,
                new float2(baseX + offsetX, baseZ),
                new float2(baseX + offsetX, baseZ + NavigationCellSize),
                out float2 verticalIntersection);
            float2 intersection = math.select(
                verticalIntersection,
                horizontalIntersection,
                intersectsHorizontal);
            // A short segment can start past both inset edges. In that case
            // keep the endpoint supplied by the collision trace.
            endpoint.Position = math.select(
                endpoint.Position,
                FromGridPosition(ref map, intersection),
                intersectsHorizontal | intersectsVertical);
        }

        private static double SnapToBoundary(double grid)
        {
            double boundary = math.round(grid);
            return math.abs(grid - boundary) <= BoundarySnapEpsilon
                ? boundary
                : grid;
        }

        private static bool TryLineIntersection(
            float2 firstStart,
            float2 firstEnd,
            float2 secondStart,
            float2 secondEnd,
            out float2 intersection)
        {
            float2 firstDirection = firstEnd - firstStart;
            float2 secondDirection = secondEnd - secondStart;
            double denominator = Cross(firstDirection, secondDirection);
            if (math.abs(denominator) <= IntersectionEpsilon)
            {
                intersection = default;
                return false;
            }

            float2 offset = secondStart - firstStart;
            double firstFactor = Cross(offset, secondDirection) /
                denominator;
            double secondFactor = Cross(offset, firstDirection) /
                denominator;
            if (firstFactor < 0.0 || firstFactor > 1.0 ||
                secondFactor < 0.0 || secondFactor > 1.0)
            {
                intersection = default;
                return false;
            }

            intersection = firstStart +
                firstDirection * (float)firstFactor;
            return true;
        }

        private static double Cross(float2 left, float2 right)
        {
            return (double)left.x * right.y -
                (double)left.y * right.x;
        }

        private static void Splice(
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            int current,
            int next,
            NativeList<C3NavigationTopologyTrackPoint> detour,
            ref NativeList<C3NavigationTopologyTrackPoint> rebuilt)
        {
            rebuilt.Clear();
            for (int index = 0; index <= current; index++)
            {
                rebuilt.Add(trackPoints[index]);
            }

            for (int index = 0; index < detour.Length; index++)
            {
                rebuilt.Add(detour[index]);
            }

            for (int index = next; index < trackPoints.Length; index++)
            {
                rebuilt.Add(trackPoints[index]);
            }

            trackPoints.Clear();
            trackPoints.AddRange(rebuilt.AsArray());
        }

        private static void AddPoint(
            ref NativeList<C3NavigationTopologyTrackPoint> points,
            float2 position)
        {
            points.Add(new C3NavigationTopologyTrackPoint
            {
                Position = position,
                ZoneIndex = -1,
                TraceAnchor = 1
            });
        }

        private static int NextAnchor(
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            int previousIndex)
        {
            for (int index = previousIndex + 1;
                 index < trackPoints.Length;
                 index++)
            {
                if (trackPoints[index].IsTraceAnchor)
                {
                    return index;
                }
            }

            return -1;
        }

        private static int2 WorldToCell(
            ref C3NavigationMapBlob map,
            float2 world)
        {
            float mapZ;
            if (map.RowDirection ==
                C3NavigationGridRowDirection.NegativeZ)
            {
                mapZ = -world.y;
            }
            else
            {
                mapZ = world.y;
            }
            return new int2(
                (int)math.floor(world.x * 2f + map.Width * 0.5f),
                (int)math.floor(mapZ * 2f + map.Height * 0.5f));
        }

        private static float2 CellPosition(
            ref C3NavigationMapBlob map,
            int2 cell)
        {
            float worldX = (cell.x + 0.5f) * NavigationCellSize -
                map.Width * 0.25f;
            float mapZ = (cell.y + 0.5f) * NavigationCellSize -
                map.Height * 0.25f;
            float worldZ;
            if (map.RowDirection ==
                C3NavigationGridRowDirection.NegativeZ)
            {
                worldZ = -mapZ;
            }
            else
            {
                worldZ = mapZ;
            }
            return new float2(worldX, worldZ);
        }

        private static float2 ToGridPosition(
            ref C3NavigationMapBlob map,
            float2 world)
        {
            return map.RowDirection ==
                C3NavigationGridRowDirection.NegativeZ
                ? new float2(world.x, -world.y)
                : world;
        }

        private static float2 FromGridPosition(
            ref C3NavigationMapBlob map,
            float2 native)
        {
            return map.RowDirection ==
                C3NavigationGridRowDirection.NegativeZ
                ? new float2(native.x, -native.y)
                : native;
        }

        private static bool IsPassable(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            int2 cell,
            C3NavigationTraversalProfile profile)
        {
            if ((uint)cell.x >= (uint)map.Width ||
                (uint)cell.y >= (uint)map.Height)
            {
                return false;
            }

            int cellIndex = cell.y * map.Width + cell.x;
            return dynamicTags.CanEnter(
                cellIndex,
                map.Tags[cellIndex],
                profile);
        }

        private static int CellIndex(
            ref C3NavigationMapBlob map,
            int2 cell)
        {
            return cell.y * map.Width + cell.x;
        }

        private static int2 IndexToCell(
            ref C3NavigationMapBlob map,
            int index)
        {
            return new int2(index % map.Width, index / map.Width);
        }

        private static C3NavigationStaticIrregularCollisionResult Result(
            C3NavigationStaticIrregularCollisionStatus status,
            int repairedSegmentCount = 0,
            int insertedPointCount = 0,
            int removedPointCount = 0)
        {
            return new C3NavigationStaticIrregularCollisionResult(
                status,
                repairedSegmentCount,
                insertedPointCount,
                removedPointCount);
        }
    }
}
