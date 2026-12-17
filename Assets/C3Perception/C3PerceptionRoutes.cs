// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using System;
using System.Collections.Generic;
using C3Bot;
using C3World;
using Unity.Mathematics;

namespace C3Perception
{
    // Coarse ways over the static map's perception cells, never a path:
    // locomotion finds that. Eight neighbours, a diagonal only where both
    // sides are open. One seat's scratch: not shared between threads.
    internal sealed class C3PerceptionRoutes
    {
        private double[] costs = Array.Empty<double>();
        private int[] from = Array.Empty<int>();
        private uint[] stamp = Array.Empty<uint>();
        private uint generation;
        private OpenCell[] heap = new OpenCell[64];
        private const float Diagonal = 1.41421356f;

        private readonly struct OpenCell
        {
            public readonly int Cell;
            public readonly double Cost;
            public readonly double Estimate;

            public OpenCell(int cell, double cost, double estimate)
            {
                Cell = cell;
                Cost = cost;
                Estimate = estimate;
            }

            public bool Before(OpenCell other) =>
                Estimate < other.Estimate || Estimate == other.Estimate && Cost > other.Cost;
        }
        private int count;

        // Fills costs with the route length from the point to every cell the
        // medium reaches; unreachable cells hold -1.
        public float[] Flood(C3PerceptionMap map, float2 start, C3ObjectMedium medium)
        {
            Search(map, start, medium, -1, ReadOnlySpan<float>.Empty, 0, ReadOnlySpan<byte>.Empty);
            float[] result = new float[costs.Length];
            for (int cell = 0; cell < costs.Length; cell++) result[cell] = stamp[cell] == generation ? (float)costs[cell] : -1;
            return result;
        }

        // How a route weighs its cells: Danger makes a cell cost 1 +
        // DangerWeight * its value more; Closed holds a byte a cell of the
        // edges known obstacles close (bit d towards Neighbour(d)).
        public struct Options
        {
            public float DangerWeight;
            public bool Waypoints;
        }

        // Whether the medium reaches the target from the start, the length
        // and the most a cell along it holds of the layer (an empty layer: 0).
        public (bool Reachable, float Length, float Worst) Route(C3PerceptionMap map, float2 start, float2 end,
            C3ObjectMedium medium, ReadOnlySpan<float> layer) =>
            Route(map, start, end, medium, layer, default, ReadOnlySpan<byte>.Empty, null);

        // As above; with options.Waypoints, waypoints gets the chokes and
        // turning cells along the route, then the end.
        public (bool Reachable, float Length, float Worst) Route(C3PerceptionMap map, float2 start, float2 end,
            C3ObjectMedium medium, ReadOnlySpan<float> layer, Options options, ReadOnlySpan<byte> closed, List<float2>? waypoints)
        {
            int target = map.Grid.CellOf(end);
            Search(map, start, medium, target, layer, options.DangerWeight, closed);
            waypoints?.Clear();
            if (stamp[target] != generation) return (false, -1, 0);
            float worst = 0, length = 0;
            path.Clear();
            for (int cell = target; cell >= 0; cell = from[cell])
            {
                path.Add(cell);
                if (layer.Length > cell) worst = math.max(worst, layer[cell]);
                if (from[cell] == cell) break;
            }

            for (int index = path.Count - 1; index > 0; index--)
                length += math.distance(map.Grid.Centre(path[index]), map.Grid.Centre(path[index - 1]));
            if (waypoints != null && options.Waypoints) Waypoints(map, waypoints, end);
            return (true, length, worst);
        }

        private readonly List<int> path = new();

        // The path runs from path[^1] to path[0]: a waypoint where it turns,
        // and the choke where it passes from one area into another.
        private void Waypoints(C3PerceptionMap map, List<float2> waypoints, float2 end)
        {
            C3PerceptionAreas areas = map.Areas;
            int2 heading = 0;
            for (int index = path.Count - 1; index > 0; index--)
            {
                int cell = path[index], next = path[index - 1];
                int2 step = map.Grid.Coordinates(next) - map.Grid.Coordinates(cell);
                int here = areas.AreaAt(cell), there = areas.AreaAt(next);
                if (here != 0 && there != 0 && here != there && Choke(areas, here, there, map.Grid.Centre(next)) is { } choke)
                    waypoints.Add(choke);
                else if (index < path.Count - 1 && !step.Equals(heading)) waypoints.Add(map.Grid.Centre(cell));
                heading = step;
            }

            waypoints.Add(end);
        }

        private static float2? Choke(C3PerceptionAreas areas, int first, int second, float2 near)
        {
            float2? best = null;
            float nearest = float.MaxValue;
            foreach (ChokeRow choke in areas.Chokes)
            {
                if (!(choke.First == first && choke.Second == second || choke.First == second && choke.Second == first)) continue;
                float distance = math.distancesq(near, new float2(choke.X, choke.Z));
                if (distance >= nearest) continue;
                nearest = distance;
                best = new float2(choke.X, choke.Z);
            }

            return best;
        }

        // The neighbour in direction d, 0 to 7: east, west, north, south,
        // then the diagonals north-east, north-west, south-east, south-west.
        public static int2 Neighbour(int direction) => direction switch
        {
            0 => new int2(1, 0),
            1 => new int2(-1, 0),
            2 => new int2(0, 1),
            3 => new int2(0, -1),
            4 => new int2(1, 1),
            5 => new int2(-1, 1),
            6 => new int2(1, -1),
            _ => new int2(-1, -1)
        };

        public static int Direction(int2 step) =>
            step.x == 1 && step.y == 0 ? 0 : step.x == -1 && step.y == 0 ? 1 : step.x == 0 && step.y == 1 ? 2
            : step.x == 0 && step.y == -1 ? 3 : step.x == 1 && step.y == 1 ? 4 : step.x == -1 && step.y == 1 ? 5
            : step.x == 1 && step.y == -1 ? 6 : 7;

        // A direction's opposite: east and west, north and south, and the
        // diagonals' pairs.
        public static int Opposite(int direction) => direction switch
        {
            0 => 1, 1 => 0, 2 => 3, 3 => 2, 4 => 7, 7 => 4, 5 => 6, _ => 5
        };

        // The cell to search from: the start's, or the nearest open one in
        // reach, as a unit at a cell's edge stands on open ground.
        private static int Open(C3PerceptionMap map, int cell, C3ObjectMedium medium)
        {
            if (map.Passable(cell, medium)) return cell;
            int2 at = map.Grid.Coordinates(cell);
            for (int z = -1; z <= 1; z++)
            for (int x = -1; x <= 1; x++)
            {
                int2 next = at + new int2(x, z);
                if (next.x < 0 || next.y < 0 || next.x >= map.Grid.Columns || next.y >= map.Grid.Rows) continue;
                int neighbour = next.y * map.Grid.Columns + next.x;
                if (map.Passable(neighbour, medium)) return neighbour;
            }

            return -1;
        }

        private void Search(C3PerceptionMap map, float2 start, C3ObjectMedium medium, int target, ReadOnlySpan<float> danger,
            float weight, ReadOnlySpan<byte> closed)
        {
            int cells = map.Grid.CellCount;
            if (costs.Length != cells)
            {
                costs = new double[cells];
                from = new int[cells];
                stamp = new uint[cells];
                generation = 0;
            }

            if (++generation == 0)
            {
                Array.Clear(stamp, 0, stamp.Length);
                generation = 1;
            }

            count = 0;
            int first = Open(map, map.Grid.CellOf(start), medium);
            if (first < 0) return;
            float size = map.Grid.CellSize;
            float diagonal = Diagonal * size;
            int columns = map.Grid.Columns, rows = map.Grid.Rows;
            int2 goal = target >= 0 ? map.Grid.Coordinates(target) : default;
            // Each step's danger surcharge is nonnegative. A flood has
            // no goal, so it orders its frontier by travel cost alone.
            double Remaining(int x, int z)
            {
                if (target < 0) return 0;
                int dx = math.abs(goal.x - x), dz = math.abs(goal.y - z);
                return (double)diagonal * math.min(dx, dz) + (double)size * math.abs(dx - dz);
            }

            stamp[first] = generation;
            costs[first] = 0;
            from[first] = first;
            int2 at = map.Grid.Coordinates(first);
            Push(new OpenCell(first, 0, Remaining(at.x, at.y)));
            while (count > 0)
            {
                OpenCell entry = Pop();
                int cell = entry.Cell;
                if (entry.Cost != costs[cell]) continue;
                if (cell == target) return;
                int x = cell % columns, z = cell / columns;
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int nx = x + dx, nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= columns || nz >= rows) continue;
                    int next = nz * columns + nx;
                    if (!map.Passable(next, medium)) continue;
                    if (dx != 0 && dz != 0 &&
                        (!map.Passable(z * columns + nx, medium) || !map.Passable(nz * columns + x, medium)))
                        continue;
                    if (closed.Length > next)
                    {
                        int direction = Direction(new int2(dx, dz));
                        if ((closed[cell] & 1 << direction) != 0 || (closed[next] & 1 << Opposite(direction)) != 0) continue;
                    }

                    float step = dx != 0 && dz != 0 ? diagonal : size;
                    if (weight > 0 && danger.Length > next && danger[next] > 0) step *= 1 + weight * danger[next];
                    double cost = entry.Cost + step;
                    if (target < 0) cost = (float)cost;
                    if (double.IsPositiveInfinity(cost) || stamp[next] == generation && cost >= costs[next]) continue;
                    stamp[next] = generation;
                    costs[next] = cost;
                    from[next] = cell;
                    Push(new OpenCell(next, cost, cost + Remaining(nx, nz)));
                }
            }
        }

        // A queued entry keeps its original priority when a better path
        // puts that cell on the frontier again.
        private void Push(OpenCell entry)
        {
            if (count == heap.Length) Array.Resize(ref heap, heap.Length * 2);
            int at = count++;
            while (at > 0)
            {
                int parent = (at - 1) / 2;
                if (!entry.Before(heap[parent])) break;
                heap[at] = heap[parent];
                at = parent;
            }

            heap[at] = entry;
        }

        private OpenCell Pop()
        {
            OpenCell top = heap[0];
            OpenCell tail = heap[--count];
            int at = 0;
            while (true)
            {
                int left = at * 2 + 1;
                if (left >= count) break;
                int right = left + 1;
                int best = right < count && heap[right].Before(heap[left]) ? right : left;
                if (!heap[best].Before(tail)) break;
                heap[at] = heap[best];
                at = best;
            }

            heap[at] = tail;
            return top;
        }
    }
}
