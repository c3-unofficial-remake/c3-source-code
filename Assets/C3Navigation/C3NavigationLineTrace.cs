// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;
using Unity.Profiling;

namespace C3Navigation
{
    internal readonly struct C3NavigationCollisionSpanTrace
    {
        public C3NavigationCollisionSpanTrace(
            bool isClear,
            float2 collisionStart,
            float2 collisionEnd)
        {
            IsClear = isClear;
            CollisionStart = collisionStart;
            CollisionEnd = collisionEnd;
        }

        public bool IsClear { get; }

        public float2 CollisionStart { get; }

        public float2 CollisionEnd { get; }
    }

    internal static class C3NavigationLineTrace
    {
        private static readonly ProfilerMarker TraceMarker =
            new("C3.Navigation.Path.Trace");
        private const double BoundaryEpsilon = 0.00001;
        private const double MovementEpsilon = 0.000001;
        private const float CellBoundaryHalfSize = 0.25f;
        private const float BoundaryShiftThreshold = 0.5f;
        private const float CollisionBoundaryShift = 0.001f;
        // Grid cells: far above float error at the largest map's coordinates.
        private const float CrossingMargin = 1f / 32f;

        public static bool HasClearLine(
            C3NavigationGrid grid,
            float2 startWorld,
            float2 targetWorld,
            C3NavigationTraversalProfile profile,
            int[]? collisionInterfacePriorities = null)
        {
            using var traceScope = TraceMarker.Auto();
            TraceLineQuadTreeState trace = new(
                grid.Width,
                grid.Height,
                grid.RowDirection,
                startWorld,
                targetWorld);
            if (trace.EndpointsShareCell)
            {
                return IsPassable(
                    grid,
                    profile,
                    collisionInterfacePriorities,
                    trace.StartColumn,
                    trace.StartRow);
            }
            if (!IsPassable(
                    grid,
                    profile,
                    collisionInterfacePriorities,
                    trace.StartColumn,
                    trace.StartRow) ||
                !IsPassable(
                    grid,
                    profile,
                    collisionInterfacePriorities,
                    trace.TargetColumn,
                    trace.TargetRow))
            {
                return false;
            }

            while (true)
            {
                if (!IsPassable(
                        grid,
                        profile,
                        collisionInterfacePriorities,
                        trace.CurrentColumn,
                        trace.CurrentRow))
                {
                    return false;
                }

                if (trace.TargetIsInCurrentCell)
                {
                    return true;
                }

                trace.AdvanceCell();
            }
        }

        public static bool HasClearLine(
            ref C3NavigationMapBlob map,
            float2 startWorld,
            float2 targetWorld,
            C3NavigationTraversalProfile profile)
        {
            return HasClearLine(
                ref map,
                default,
                startWorld,
                targetWorld,
                profile);
        }

        public static bool HasClearLine(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 startWorld,
            float2 targetWorld,
            C3NavigationTraversalProfile profile)
        {
            return HasClearLine(ref map, dynamicTags, startWorld, targetWorld, profile, out _);
        }

        // blocked: the cell the walk stopped at, -1 when it was clear or
        // stopped at an endpoint.
        public static bool HasClearLine(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 startWorld,
            float2 targetWorld,
            C3NavigationTraversalProfile profile,
            out int blocked)
        {
            using var traceScope = TraceMarker.Auto();
            TraceLineQuadTreeState trace = new(
                map.Width,
                map.Height,
                map.RowDirection,
                startWorld,
                targetWorld);
            bool useTopologyObstacleRule = IsTopologyBuild(profile);
            return HasClearLine(
                ref map,
                dynamicTags,
                profile,
                useTopologyObstacleRule,
                ref trace,
                out blocked);
        }

        // Whether HasClearLine fails on this cell without tracing: the line
        // crosses well inside it, the profile cannot enter it, and every
        // pyramid block holding it counts as blocked, so the walk reaches it
        // cell by cell, as the walk visits every cell the line crosses.
        public static bool CrossesBlockedCell(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 startWorld,
            float2 targetWorld,
            C3NavigationTraversalProfile profile,
            int cell)
        {
            int column = cell % map.Width;
            int row = cell / map.Width;
            if (IsPassable(ref map, dynamicTags, profile, IsTopologyBuild(profile), column, row) ||
                dynamicTags.Pyramid.IsCreated && (dynamicTags.Pyramid.LevelCount < 2 ||
                    !dynamicTags.Pyramid.IsBlocked(profile, 1, column >> 1, row >> 1)))
            {
                return false;
            }

            float2 start = new(
                startWorld.x * 2f + map.Width * 0.5f,
                ToGridZ(map.RowDirection, startWorld.y) * 2f + map.Height * 0.5f);
            float2 delta = new float2(
                targetWorld.x * 2f + map.Width * 0.5f,
                ToGridZ(map.RowDirection, targetWorld.y) * 2f + map.Height * 0.5f) - start;
            float2 minimum = new float2(column, row) + CrossingMargin;
            float2 maximum = new float2(column + 1, row + 1) - CrossingMargin;
            float enter = 0f;
            float exit = 1f;
            return Clip(-delta.x, start.x - minimum.x, ref enter, ref exit) &&
                Clip(delta.x, maximum.x - start.x, ref enter, ref exit) &&
                Clip(-delta.y, start.y - minimum.y, ref enter, ref exit) &&
                Clip(delta.y, maximum.y - start.y, ref enter, ref exit) &&
                enter < exit;
        }

        private static bool Clip(float direction, float distance, ref float enter, ref float exit)
        {
            if (direction == 0f) return distance > 0f;
            float at = distance / direction;
            if (direction < 0f)
            {
                if (at > exit) return false;
                enter = math.max(enter, at);
            }
            else
            {
                if (at < enter) return false;
                exit = math.min(exit, at);
            }
            return true;
        }

        private static bool HasClearLine(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationTraversalProfile profile,
            bool useTopologyObstacleRule,
            ref TraceLineQuadTreeState trace,
            out int blocked)
        {
            blocked = -1;
            if (trace.EndpointsShareCell)
            {
                return IsPassable(
                    ref map,
                    dynamicTags,
                    profile,
                    useTopologyObstacleRule,
                    trace.StartColumn,
                    trace.StartRow);
            }
            if (!IsPassable(
                    ref map,
                    dynamicTags,
                    profile,
                    useTopologyObstacleRule,
                    trace.StartColumn,
                    trace.StartRow) ||
                !IsPassable(
                    ref map,
                    dynamicTags,
                    profile,
                    useTopologyObstacleRule,
                    trace.TargetColumn,
                    trace.TargetRow))
            {
                return false;
            }

            while (true)
            {
                if (!IsPassable(
                        ref map,
                        dynamicTags,
                        profile,
                        useTopologyObstacleRule,
                        trace.CurrentColumn,
                        trace.CurrentRow))
                {
                    if ((uint)trace.CurrentColumn < (uint)map.Width && (uint)trace.CurrentRow < (uint)map.Height)
                        blocked = trace.CurrentRow * map.Width + trace.CurrentColumn;
                    return false;
                }

                int level = SelectClearLevel(
                        dynamicTags,
                        profile,
                        trace.CurrentColumn,
                        trace.CurrentRow);
                if (level < 0)
                {
                    return true;
                }

                if (trace.TargetIsInCurrentBlock(level))
                {
                    return true;
                }

                trace.AdvanceBlock(level);
            }
        }

        public static C3NavigationCollisionSpanTrace TraceFirstBlockedRun(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 startWorld,
            float2 targetWorld,
            C3NavigationTraversalProfile profile)
        {
            using var traceScope = TraceMarker.Auto();
            TraceLineQuadTreeState trace = new(
                map.Width,
                map.Height,
                map.RowDirection,
                startWorld,
                targetWorld);
            bool useTopologyObstacleRule = IsTopologyBuild(profile);
            return TraceFirstBlockedRun(
                ref map,
                dynamicTags,
                profile,
                useTopologyObstacleRule,
                startWorld,
                targetWorld,
                ref trace);
        }

        private static C3NavigationCollisionSpanTrace TraceFirstBlockedRun(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationTraversalProfile profile,
            bool useTopologyObstacleRule,
            float2 startWorld,
            float2 targetWorld,
            ref TraceLineQuadTreeState trace)
        {
            if (trace.EndpointsShareCell)
            {
                return new C3NavigationCollisionSpanTrace(
                    IsPassable(
                        ref map,
                        dynamicTags,
                        profile,
                        useTopologyObstacleRule,
                        trace.StartColumn,
                        trace.StartRow),
                    startWorld,
                    targetWorld);
            }

            bool collisionSeen = false;
            bool lineClear = true;
            float2 collisionStart = startWorld;
            float2 collisionEnd = targetWorld;
            while (true)
            {
                bool blocked = !IsPassable(
                    ref map,
                    dynamicTags,
                    profile,
                    useTopologyObstacleRule,
                    trace.CurrentColumn,
                    trace.CurrentRow);
                if (!collisionSeen && blocked)
                {
                    lineClear = false;
                    collisionStart = trace.GetShiftedWorldPosition(
                        -CollisionBoundaryShift);
                    collisionSeen = true;
                }
                else if (collisionSeen && !blocked)
                {
                    collisionEnd = trace.GetShiftedWorldPosition(
                        CollisionBoundaryShift);
                    return new C3NavigationCollisionSpanTrace(
                        false,
                        collisionStart,
                        collisionEnd);
                }

                int level = collisionSeen
                    ? SelectFullyBlockedLevel(
                        dynamicTags,
                        profile,
                        trace.CurrentColumn,
                        trace.CurrentRow)
                    : SelectClearLevel(
                        dynamicTags,
                        profile,
                        trace.CurrentColumn,
                        trace.CurrentRow);
                if (level < 0)
                {
                    return new C3NavigationCollisionSpanTrace(
                        true,
                        startWorld,
                        targetWorld);
                }

                if (trace.TargetIsInCurrentBlock(level))
                {
                    return new C3NavigationCollisionSpanTrace(
                        lineClear,
                        collisionStart,
                        collisionEnd);
                }

                trace.AdvanceBlock(level);
            }
        }

        private static bool IsNearInteger(float value)
        {
            return math.abs((double)value - RoundToInt(value)) <
                BoundaryEpsilon;
        }

        private static int FloorToInt(float value)
        {
            return (int)math.floor(value);
        }

        private static int RoundToInt(float value)
        {
            return (int)math.round(value);
        }

        private static float ToGridZ(
            C3NavigationGridRowDirection rowDirection,
            float unityZ)
        {
            return rowDirection == C3NavigationGridRowDirection.NegativeZ
                ? -unityZ
                : unityZ;
        }

        private static bool IsPassable(
            C3NavigationGrid grid,
            C3NavigationTraversalProfile profile,
            int[]? collisionInterfacePriorities,
            int column,
            int row)
        {
            if ((uint)column >= (uint)grid.Width ||
                (uint)row >= (uint)grid.Height)
            {
                return false;
            }

            int cellIndex = row * grid.Width + column;
            int staticTag = grid.GetTag(column, row);
            int obstaclePriority = collisionInterfacePriorities == null
                ? 0
                : collisionInterfacePriorities[cellIndex];
            if (profile.Priority ==
                    C3NavigationTraversalProfiles.TopologyBuild.Priority &&
                profile.Rule ==
                    C3NavigationTraversalProfiles.TopologyBuild.Rule)
            {
                return C3NavigationTraversalProfiles.CanEnterTopology(
                    staticTag,
                    obstaclePriority);
            }

            return profile.CanEnterTag(math.max(staticTag, obstaclePriority));
        }

        private static int SelectClearLevel(
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationTraversalProfile profile,
            int column,
            int row)
        {
            if (!dynamicTags.Pyramid.IsCreated)
            {
                return 0;
            }

            for (int level = 1;
                 level < dynamicTags.Pyramid.LevelCount;
                 level++)
            {
                if (dynamicTags.Pyramid.IsBlocked(
                        profile,
                        level,
                        column >> level,
                        row >> level))
                {
                    return level - 1;
                }
            }
            return -2;
        }

        private static int SelectFullyBlockedLevel(
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationTraversalProfile profile,
            int column,
            int row)
        {
            if (!dynamicTags.Pyramid.IsCreated)
            {
                return 0;
            }

            for (int level = 1;
                 level < dynamicTags.Pyramid.LevelCount;
                 level++)
            {
                if (!dynamicTags.Pyramid.IsFullyBlocked(
                        profile,
                        level,
                        column >> level,
                        row >> level))
                {
                    return level - 1;
                }
            }
            return math.max(0, dynamicTags.Pyramid.LevelCount - 2);
        }

        private static bool IsPassable(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationTraversalProfile profile,
            bool useTopologyObstacleRule,
            int column,
            int row)
        {
            if ((uint)column >= (uint)map.Width ||
                (uint)row >= (uint)map.Height)
            {
                return false;
            }

            int cell = row * map.Width + column;
            if (useTopologyObstacleRule)
            {
                return C3NavigationTraversalProfiles.CanEnterTopology(
                    map.Tags[cell],
                    dynamicTags.Resolve(cell, 0));
            }

            return dynamicTags.CanEnter(cell, map.Tags[cell], profile);
        }

        private static bool IsTopologyBuild(
            C3NavigationTraversalProfile profile)
        {
            C3NavigationTraversalProfile topology =
                C3NavigationTraversalProfiles.TopologyBuild;
            return profile.Priority == topology.Priority &&
                profile.Rule == topology.Rule;
        }

        // Mechanical state frame for the original's TraceLineQuadTree.
        internal struct TraceLineQuadTreeState
        {
            private readonly int width;
            private readonly int height;
            private readonly C3NavigationGridRowDirection rowDirection;
            private readonly float startX;
            private readonly float startY;
            private readonly float targetX;
            private readonly float targetY;
            private readonly int targetFloorX;
            private readonly int targetFloorY;
            private readonly bool hasX;
            private readonly bool hasY;
            private readonly float yPerX;
            private readonly float xPerY;
            private int currentColumn;
            private int currentRow;
            private float currentX;
            private float currentY;

            public TraceLineQuadTreeState(
                int width,
                int height,
                C3NavigationGridRowDirection rowDirection,
                float2 startWorld,
                float2 targetWorld)
            {
                this.width = width;
                this.height = height;
                this.rowDirection = rowDirection;
                float startGridZ = ToGridZ(
                    rowDirection,
                    startWorld.y);
                float targetGridZ = ToGridZ(
                    rowDirection,
                    targetWorld.y);
                startX = startWorld.x * 2f + width * 0.5f;
                startY = startGridZ * 2f + height * 0.5f;
                targetX = targetWorld.x * 2f + width * 0.5f;
                targetY = targetGridZ * 2f + height * 0.5f;

                StartColumn = FloorToInt(startX);
                StartRow = FloorToInt(startY);
                TargetColumn = FloorToInt(targetX);
                TargetRow = FloorToInt(targetY);
                if (IsNearInteger(startX) && targetX < startX)
                {
                    StartColumn--;
                }

                if (IsNearInteger(startY) && targetY < startY)
                {
                    StartRow--;
                }

                if (IsNearInteger(targetX) && startX < targetX)
                {
                    TargetColumn--;
                }

                if (IsNearInteger(targetY) && startY < targetY)
                {
                    TargetRow--;
                }

                EndpointsShareCell =
                    StartColumn == TargetColumn && StartRow == TargetRow;
                targetFloorX = FloorToInt(targetX);
                targetFloorY = FloorToInt(targetY);
                hasX = MovementEpsilon <
                    math.abs((double)targetX - startX);
                hasY = MovementEpsilon <
                    math.abs((double)targetY - startY);
                yPerX = hasX
                    ? (targetY - startY) / math.abs(targetX - startX)
                    : 0f;
                xPerY = hasY
                    ? (targetX - startX) / math.abs(targetY - startY)
                    : 0f;

                currentColumn = FloorToInt(startX);
                currentRow = FloorToInt(startY);
                if (startX - currentColumn == 0f && targetX < startX)
                {
                    currentColumn--;
                }

                if (startY - currentRow == 0f && targetY < startY)
                {
                    currentRow--;
                }

                currentX = startX;
                currentY = startY;
            }

            public int StartColumn { get; }

            public int StartRow { get; }

            public int TargetColumn { get; }

            public int TargetRow { get; }

            public bool EndpointsShareCell { get; }

            public int CurrentColumn => currentColumn;

            public int CurrentRow => currentRow;

            public bool TargetIsInCurrentCell =>
                (targetFloorX == currentColumn ||
                 targetX == currentColumn + 1f) &&
                (targetFloorY == currentRow ||
                 targetY == currentRow + 1f);

            public bool TargetIsInCurrentBlock(int level)
            {
                int blockColumn = currentColumn >> level;
                int blockRow = currentRow >> level;
                int blockSize = 1 << level;
                return (targetFloorX >> level == blockColumn ||
                        targetX == (blockColumn + 1) * blockSize) &&
                    (targetFloorY >> level == blockRow ||
                     targetY == (blockRow + 1) * blockSize);
            }

            public float2 GetShiftedWorldPosition(float shift)
            {
                float2 start = GridToWorld(startX, startY);
                float2 target = GridToWorld(targetX, targetY);
                float2 boundary = GridToWorld(currentX, currentY);
                float2 direction = boundary - start;
                float distance = math.length(direction);
                if (distance <= MovementEpsilon)
                {
                    return start;
                }

                float cellFractionX = currentX - FloorToInt(currentX);
                float cellFractionY = currentY - FloorToInt(currentY);
                float boundaryFraction = 1f;
                if (cellFractionX > 0f)
                {
                    boundaryFraction = cellFractionX;
                    float gridDirectionX = 0.5f * (currentX - startX);
                    if (gridDirectionX * shift >= 0f)
                    {
                        boundaryFraction = 1f - cellFractionX;
                    }
                }

                if (cellFractionY > 0f)
                {
                    boundaryFraction = cellFractionY;
                    float gridDirectionY = 0.5f * (currentY - startY);
                    if (gridDirectionY * shift >= 0f)
                    {
                        boundaryFraction = 1f - cellFractionY;
                    }
                }

                float boundaryShift = boundaryFraction *
                    CellBoundaryHalfSize * math.sign(shift);
                if (boundaryFraction * BoundaryShiftThreshold <
                    math.abs(shift))
                {
                    shift = boundaryShift;
                }

                float segmentLength = math.distance(start, target);
                float shiftedDistance = math.clamp(
                    distance + shift,
                    0f,
                    segmentLength);
                float2 normalizedDirection = direction / distance;
                float2 shifted = start +
                    normalizedDirection * shiftedDistance;
                if (shift == boundaryShift)
                {
                    return shifted;
                }

                float shiftedGridRow = ToGridZ(rowDirection, shifted.y);
                float shiftedGridX = shifted.x * 2f;
                float shiftedGridY = shiftedGridRow * 2f;
                if ((cellFractionX == 0f &&
                     shiftedGridX - FloorToInt(shiftedGridX) == 0f) ||
                    (cellFractionY == 0f &&
                     shiftedGridY - FloorToInt(shiftedGridY) == 0f))
                {
                    shiftedDistance = math.clamp(
                        distance + boundaryShift,
                        0f,
                        segmentLength);
                    shifted = start +
                        normalizedDirection * shiftedDistance;
                }
                return shifted;
            }

            private float2 GridToWorld(float gridX, float gridY)
            {
                float worldX = 0.5f * (gridX - width * 0.5f);
                float gridZ = 0.5f * (gridY - height * 0.5f);
                float worldZ;
                if (rowDirection ==
                    C3NavigationGridRowDirection.NegativeZ)
                {
                    worldZ = -gridZ;
                }
                else
                {
                    worldZ = gridZ;
                }
                return new float2(worldX, worldZ);
            }

            public void AdvanceCell()
            {
                AdvanceBlock(0);
            }

            public void AdvanceBlock(int level)
            {
                int blockSize = 1 << level;
                int minimumColumn = (currentColumn >> level) << level;
                int minimumRow = (currentRow >> level) << level;
                int maximumColumn = minimumColumn + blockSize;
                int maximumRow = minimumRow + blockSize;

                if (hasX)
                {
                    float nextX;
                    float distance;
                    if (targetX <= startX)
                    {
                        nextX = minimumColumn;
                        distance = startX - nextX;
                    }
                    else
                    {
                        nextX = maximumColumn;
                        distance = nextX - startX;
                    }

                    float intersectionOffsetY = distance * yPerX;
                    float crossY = intersectionOffsetY + startY;
                    bool inside = minimumRow <= crossY &&
                        crossY <= maximumRow;
                    if (!inside && !hasY)
                    {
                        crossY = RoundToInt(crossY);
                        inside = minimumRow <= crossY &&
                            crossY <= maximumRow;
                    }

                    if (inside)
                    {
                        currentX = nextX;
                        currentY = crossY;
                        currentRow = RoundToInt(crossY);
                        if (crossY < currentRow)
                        {
                            currentRow--;
                        }

                        if ((double)currentRow + BoundaryEpsilon <= crossY)
                        {
                            if ((double)(currentRow + 1) - BoundaryEpsilon <
                                crossY)
                            {
                                currentY = currentRow + 1f;
                                if (startY < targetY &&
                                    currentRow + 1f < targetY)
                                {
                                    currentRow++;
                                }
                            }
                        }
                        else
                        {
                            currentY = currentRow;
                            if (targetY < startY && targetY < currentRow)
                            {
                                currentRow--;
                            }
                        }

                        currentColumn = targetX <= startX
                            ? minimumColumn - 1
                            : maximumColumn;
                        return;
                    }
                }

                float nextY;
                float distanceY;
                if (targetY <= startY)
                {
                    nextY = minimumRow;
                    distanceY = startY - nextY;
                }
                else
                {
                    nextY = maximumRow;
                    distanceY = nextY - startY;
                }

                float intersectionOffsetX = distanceY * xPerY;
                float crossX = intersectionOffsetX + startX;
                bool horizontalInside = minimumColumn <= crossX &&
                    crossX <= maximumColumn;
                if (!horizontalInside)
                {
                    crossX = RoundToInt(crossX);
                }

                // A finite line that misses the closed block's X side must
                // cross its Y side. The original retries unchanged state if the
                // rounded intersection is still outside.
                currentX = crossX;
                currentY = nextY;
                currentColumn = RoundToInt(crossX);
                if (crossX < currentColumn)
                {
                    currentColumn--;
                }

                if ((double)currentColumn + BoundaryEpsilon <= crossX)
                {
                    if ((double)(currentColumn + 1) - BoundaryEpsilon <
                        crossX)
                    {
                        currentX = currentColumn + 1f;
                        if (startX < targetX &&
                            currentColumn + 1f < targetX)
                        {
                            currentColumn++;
                        }
                    }
                }
                else
                {
                    currentX = currentColumn;
                    if (targetX < startX && targetX < currentColumn)
                    {
                        currentColumn--;
                    }
                }

                currentRow = targetY <= startY
                    ? minimumRow - 1
                    : maximumRow;
            }
        }
    }
}
