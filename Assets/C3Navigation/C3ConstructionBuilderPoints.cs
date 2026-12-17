// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace C3Navigation
{
    // Where the builders of a construction stand: each builder in turn takes
    // the nearest open builder point it can walk to.
    // A builder with no point it can reach stays idle and does not hold back
    // the others: neighbours or a shore may cover some points, and more
    // builders may be selected than points remain. The server orders the
    // assigned builders to their points; the client asks the same question of
    // its replicas before it sends the command.
    public sealed class C3ConstructionBuilderPoints : IDisposable
    {
        private readonly List<(int Index, float DistanceSquared)> ranked = new();
        private readonly Dictionary<(int Source, int Target), int[]?> zonePaths = new();
        private NativeArray<int> cachedZones;
        private ulong cachedTopologyRevision;
        private C3NavigationStaticPathWorkspace pathfinder;
        private NativeList<float2> waypoints;

        // The point each assigned builder walks to.
        public List<(int Builder, float2 Point)> Assignments { get; } = new();

        public bool TryAssign(
            IReadOnlyList<float2> points,
            float2 position,
            IReadOnlyList<float2> builders,
            HashSet<int> takenPoints,
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            bool any = false,
            bool reuseTopologyPaths = false)
        {
            Assignments.Clear();
            Prepare(ref map, topology);
            if (reuseTopologyPaths && (cachedTopologyRevision != topology.Revision || !cachedZones.Equals(topology.ZoneByCell)))
            {
                zonePaths.Clear();
                cachedTopologyRevision = topology.Revision;
                cachedZones = topology.ZoneByCell;
            }
            // any: whether one builder reaches a point, without assigning the rest.
            for (int index = 0; index < builders.Count && !(any && Assignments.Count > 0); index++)
            {
                float2 builder = builders[index];
                // Permit nearby fence/tree escape, but not locomotion's unbounded
                // zone-centre fallback: it can cross a building or water barrier
                // and invent a reachable start for a trapped worker.
                if (!C3NavigationTargetResolution.TryResolve(ref map, dynamicTags,
                        builder, C3NavigationTraversalProfiles.Land, out builder))
                {
                    continue;
                }
                ranked.Clear();
                for (int point = 0; point < points.Count; point++)
                {
                    if (!takenPoints.Contains(point))
                        ranked.Add((point, math.distancesq(builder, position + points[point])));
                }

                ranked.Sort(static (left, right) =>
                {
                    int distance = left.DistanceSquared.CompareTo(right.DistanceSquared);
                    return distance != 0 ? distance : left.Index.CompareTo(right.Index);
                });
                foreach ((int point, _) in ranked)
                {
                    float2 candidate = position + points[point];
                    if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(candidate.x, 0f, candidate.y),
                            out C3NavigationCell cell) ||
                        C3NavigationMapQueries.IsBlocked(ref map, dynamicTags, cell,
                            C3NavigationTraversalProfiles.Land) ||
                        !pathfinder.FindPath(ref map, topology, dynamicTags, builder, candidate, waypoints,
                            C3NavigationTraversalProfiles.Land, reuseTopologyPaths ? zonePaths : null).HasPath)
                    {
                        continue;
                    }

                    // The locomotion planner may retain a blocked segment when
                    // it cannot find a bypass. Placement needs a complete walkable
                    // route, including water barriers, rather than that best effort.
                    bool clear = true;
                    float2 previous = builder;
                    foreach (float2 waypoint in waypoints)
                    {
                        if (!C3NavigationLineTrace.HasClearLine(ref map, dynamicTags, previous, waypoint,
                                C3NavigationTraversalProfiles.Land))
                        {
                            clear = false;
                            break;
                        }
                        previous = waypoint;
                    }
                    if (!clear || !C3NavigationLineTrace.HasClearLine(ref map, dynamicTags, previous, candidate,
                            C3NavigationTraversalProfiles.Land)) continue;

                    takenPoints.Add(point);
                    Assignments.Add((index, candidate));
                    break;
                }
            }

            return Assignments.Count > 0;
        }

        private void Prepare(ref C3NavigationMapBlob map, in C3NavigationTopologySnapshot topology)
        {
            int zoneCount = math.max(1, topology.Zones.Length);
            int cellCount = checked(map.Width * map.Height);
            if (!pathfinder.IsCreated || pathfinder.Capacity < zoneCount || pathfinder.CellCapacity < cellCount)
            {
                if (pathfinder.IsCreated) pathfinder.Dispose();
                pathfinder = new C3NavigationStaticPathWorkspace(zoneCount, cellCount, Allocator.Persistent);
            }

            if (!waypoints.IsCreated) waypoints = new NativeList<float2>(Allocator.Persistent);
        }

        public void Dispose()
        {
            if (pathfinder.IsCreated) pathfinder.Dispose();
            if (waypoints.IsCreated) waypoints.Dispose();
        }
    }
}
