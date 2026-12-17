// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3Navigation
{
    public static class C3NavigationTargetResolution
    {
        private const int SearchRadius = 7;

        public static bool TryResolve(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 requested,
            C3NavigationTraversalProfile profile,
            out float2 resolved)
        {
            resolved = requested;
            if (!C3NavigationMapQueries.TryWorldToCell(
                    ref map,
                    new float3(requested.x, 0f, requested.y),
                    out C3NavigationCell requestedCell))
            {
                return false;
            }

            if (!C3NavigationMapQueries.IsBlocked(
                    ref map,
                    dynamicTags,
                    requestedCell,
                    profile))
            {
                return true;
            }

            return TryResolveUncollidedPosition(
                ref map,
                dynamicTags,
                requestedCell,
                profile,
                out resolved);
        }

        // The command target is the formation's geometric centre. Resolve that
        // centre before the planner expands individual slot destinations. The
        // bounded probe keeps normal clicks cheap; only an entirely blocked
        // neighbourhood searches farther, in Burst: bots send whole turns of
        // moves to one blocked point, and free ground can lie far from it.
        public static bool TryResolveFormationCenter(
            BlobAssetReference<C3NavigationMapBlob> map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 requested,
            C3NavigationTraversalProfile profile,
            out float2 resolved)
        {
            if (TryResolve(
                    ref map.Value,
                    dynamicTags,
                    requested,
                    profile,
                    out resolved))
                return true;

            // Before the obstacle system's first update the tags do not
            // exist yet, and a job refuses a container that does not.
            if (!dynamicTags.IsCreated)
                return TryResolveUnboundedInZone(ref map.Value, topology, dynamicTags, requested, profile,
                    requiredZoneIndex: -1, out resolved);

            using var result = new NativeReference<float3>(Allocator.TempJob);
            new UnboundedScanJob
            {
                Map = map,
                Topology = topology,
                DynamicTags = dynamicTags,
                Requested = requested,
                Profile = profile,
                Result = result
            }.Run();
            resolved = result.Value.xy;
            return result.Value.z != 0f;
        }

        [BurstCompile]
        private struct UnboundedScanJob : IJob
        {
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly] public C3NavigationTopologySnapshot Topology;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;
            public float2 Requested;
            public C3NavigationTraversalProfile Profile;
            // The resolved point, and z 1 when one was found.
            public NativeReference<float3> Result;

            public void Execute()
            {
                bool found = TryResolveUnboundedInZone(
                    ref Map.Value,
                    Topology,
                    DynamicTags,
                    Requested,
                    Profile,
                    requiredZoneIndex: -1,
                    out float2 resolved);
                Result.Value = new float3(resolved, found ? 1f : 0f);
            }
        }

        // The original's unbounded group-anchor query is intentionally
        // represented by a deterministic nearest-cell search, rather than the
        // original's RNG state: the nearest passable cell centre, the earlier
        // row, then column, on a tie. It searches square rings outward from
        // the requested point's cell, so its cost follows the distance to
        // free ground, not the map's size.
        public static bool TryResolveUnboundedInZone(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 requested,
            C3NavigationTraversalProfile profile,
            int requiredZoneIndex,
            out float2 resolved)
        {
            var best = new NearestCell { Distance = float.PositiveInfinity, Row = -1 };
            if (!math.all(math.isfinite(requested)))
            {
                // No ring bounds a point that is not a number: the row-major
                // scan, with its comparison, keeps its answer.
                for (int row = 0; row < map.Height; row++)
                    for (int column = 0; column < map.Width; column++)
                        best.Visit(ref map, topology, dynamicTags, requested, profile, requiredZoneIndex, column, row,
                            rowMajor: true);
                resolved = best.Position;
                return best.Row >= 0;
            }

            float cellSize = map.CellSize;
            float columnCoordinate = (requested.x + map.Width * cellSize * 0.5f) / cellSize;
            float halfHeight = map.Height * cellSize * 0.5f;
            float rowCoordinate = map.RowDirection == C3NavigationGridRowDirection.NegativeZ
                ? (halfHeight - requested.y) / cellSize
                : (requested.y + halfHeight) / cellSize;
            int originColumn = (int)math.clamp(math.floor(columnCoordinate), 0, map.Width - 1);
            int originRow = (int)math.clamp(math.floor(rowCoordinate), 0, map.Height - 1);
            float2 origin = C3NavigationMapQueries.CellToWorld(
                ref map,
                new C3NavigationCell(originColumn, originRow)).xz;
            float offset = math.cmax(math.abs(requested - origin));
            int lastRing = math.max(
                math.max(originColumn, map.Width - 1 - originColumn),
                math.max(originRow, map.Height - 1 - originRow));
            for (int ring = 0; ring <= lastRing; ring++)
            {
                // A centre on ring r lies r cells from the origin's centre
                // along one axis, so at least r cells less the offset from the
                // requested point; one ring of slack absorbs float rounding.
                float nearest = (ring - 1) * cellSize - offset;
                if (best.Row >= 0 && nearest > 0f && nearest * nearest > best.Distance) break;
                int top = originRow - ring;
                int bottom = originRow + ring;
                for (int column = originColumn - ring; column <= originColumn + ring; column++)
                {
                    best.Visit(ref map, topology, dynamicTags, requested, profile, requiredZoneIndex, column, top);
                    if (ring != 0)
                        best.Visit(ref map, topology, dynamicTags, requested, profile, requiredZoneIndex, column, bottom);
                }
                for (int row = top + 1; row < bottom; row++)
                {
                    best.Visit(ref map, topology, dynamicTags, requested, profile, requiredZoneIndex, originColumn - ring, row);
                    best.Visit(ref map, topology, dynamicTags, requested, profile, requiredZoneIndex, originColumn + ring, row);
                }
            }

            resolved = best.Position;
            return best.Row >= 0;
        }

        private struct NearestCell
        {
            public float Distance;
            public int Row;
            public int Column;
            public float2 Position;

            public void Visit(
                ref C3NavigationMapBlob map,
                in C3NavigationTopologySnapshot topology,
                in C3NavigationDynamicTags dynamicTags,
                float2 requested,
                C3NavigationTraversalProfile profile,
                int requiredZoneIndex,
                int column,
                int row,
                bool rowMajor = false)
            {
                if (!C3NavigationMapQueries.IsValidCell(ref map, column, row)) return;
                C3NavigationCell cell = new(column, row);
                if ((requiredZoneIndex >= 0 &&
                     ZoneIndex(ref map, topology, cell) != requiredZoneIndex) ||
                    C3NavigationMapQueries.IsBlocked(
                        ref map,
                        dynamicTags,
                        cell,
                        profile))
                    return;

                float2 candidate = C3NavigationMapQueries.CellToWorld(
                    ref map,
                    cell).xz;
                float distance = math.lengthsq(candidate - requested);
                // Rings visit cells out of row order, so a tie goes to the
                // earlier row, then column. An infinite distance never wins.
                bool closer = rowMajor
                    ? !(distance >= Distance)
                    : distance < Distance ||
                      (Row >= 0 && distance == Distance && (row < Row || (row == Row && column < Column)));
                if (!closer) return;
                Distance = distance;
                Row = row;
                Column = column;
                Position = candidate;
            }
        }

        public static bool TryResolveStart(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 requested,
            C3NavigationTraversalProfile profile,
            out float2 resolved,
            out bool usedZoneCenterFallback)
        {
            resolved = requested;
            usedZoneCenterFallback = false;
            if (!C3NavigationMapQueries.TryWorldToCell(
                    ref map,
                    new float3(requested.x, 0f, requested.y),
                    out C3NavigationCell requestedCell))
            {
                return false;
            }

            if (!C3NavigationMapQueries.IsBlocked(
                    ref map,
                    dynamicTags,
                    requestedCell,
                    profile))
            {
                return true;
            }

            if (TryResolveUncollidedPosition(
                    ref map,
                    dynamicTags,
                    requestedCell,
                    profile,
                    out resolved))
            {
                return true;
            }

            float bestDistance = float.PositiveInfinity;
            float2 bestCenter = default;
            bool foundZoneCenter = false;
            for (int zoneIndex = 0;
                 zoneIndex < topology.Zones.Length;
                 zoneIndex++)
            {
                float2 zoneCenter = topology.Zones[zoneIndex].Center;
                bool centerIsInsideMap =
                    C3NavigationMapQueries.TryWorldToCell(
                        ref map,
                        new float3(zoneCenter.x, 0f, zoneCenter.y),
                        out C3NavigationCell zoneCenterCell);
                UnityEngine.Debug.Assert(centerIsInsideMap);
                if (C3NavigationMapQueries.IsBlocked(
                        ref map,
                        dynamicTags,
                        zoneCenterCell,
                        profile))
                {
                    continue;
                }

                float distance = math.lengthsq(zoneCenter - requested);
                if (distance >= bestDistance)
                {
                    continue;
                }

                bestDistance = distance;
                bestCenter = zoneCenter;
                foundZoneCenter = true;
            }

            if (!foundZoneCenter)
            {
                return false;
            }

            C3NavigationCollisionSpanTrace trace =
                C3NavigationLineTrace.TraceFirstBlockedRun(
                    ref map,
                    dynamicTags,
                    requested,
                    bestCenter,
                    profile);
            resolved = trace.IsClear ? bestCenter : trace.CollisionEnd;
            usedZoneCenterFallback = true;
            return true;
        }

        private static bool TryResolveUncollidedPosition(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationCell requestedCell,
            C3NavigationTraversalProfile profile,
            out float2 resolved)
        {
            int bestMetric = int.MaxValue;
            resolved = default;
            bool found = false;
            // The original's free position search uses PosSearchRadius as an
            // exclusive bound and evaluates rings 1..6 for radius 7. The
            // edge order and strict metric comparison are significant: ties
            // keep the first candidate, which keeps formation results stable.
            for (int ring = 1; ring < SearchRadius; ring++)
            {
                for (int offset = 0; offset <= 2 * ring; offset++)
                {
                    int metric = math.abs(ring - offset);
                    if (TryPassableCell(
                            ref map,
                            dynamicTags,
                            new int2(
                                requestedCell.Column - ring,
                                requestedCell.Row - ring + offset),
                            profile,
                            out float2 candidate) &&
                        metric < bestMetric)
                    {
                        bestMetric = metric;
                        resolved = candidate;
                        found = true;
                    }

                    if (TryPassableCell(
                            ref map,
                            dynamicTags,
                            new int2(
                                requestedCell.Column + ring,
                                requestedCell.Row - ring + offset),
                            profile,
                            out candidate) &&
                        metric < bestMetric)
                    {
                        bestMetric = metric;
                        resolved = candidate;
                        found = true;
                    }

                    if (TryPassableCell(
                            ref map,
                            dynamicTags,
                            new int2(
                                requestedCell.Column - ring + offset,
                                requestedCell.Row - ring),
                            profile,
                            out candidate) &&
                        metric < bestMetric)
                    {
                        bestMetric = metric;
                        resolved = candidate;
                        found = true;
                    }

                    if (TryPassableCell(
                            ref map,
                            dynamicTags,
                            new int2(
                                requestedCell.Column - ring + offset,
                                requestedCell.Row + ring),
                            profile,
                            out candidate) &&
                        metric < bestMetric)
                    {
                        bestMetric = metric;
                        resolved = candidate;
                        found = true;
                    }
                }

                // The original finishes the current ring so its strict metric
                // tie-break can settle, then stops before testing a farther
                // ring.
                if (found)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryPassableCell(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            int2 cell,
            C3NavigationTraversalProfile profile,
            out float2 world)
        {
            if (!C3NavigationMapQueries.IsValidCell(
                    ref map,
                    cell.x,
                    cell.y) ||
                C3NavigationMapQueries.IsBlocked(
                    ref map,
                    dynamicTags,
                    new C3NavigationCell(cell.x, cell.y),
                    profile))
            {
                world = default;
                return false;
            }

            world = C3NavigationMapQueries.CellToWorld(
                    ref map,
                    new C3NavigationCell(cell.x, cell.y))
                .xz;
            return true;
        }

        private static int ZoneIndex(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            C3NavigationCell cell)
        {
            return topology.ZoneByCell[cell.Row * map.Width + cell.Column];
        }
    }
}
