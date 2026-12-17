// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Bot;
using C3Gameplay;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Perception
{
    // Where land units walk on the static navigation map, on its own grid:
    // a byte a navigation cell, rows from the map's first row.
    internal readonly struct C3WalkGrid
    {
        public readonly int Width;
        public readonly int Height;
        public readonly float CellSize;
        // Rows run towards -z, as the original's maps store them.
        public readonly bool NegativeZ;
        public readonly byte[] Walkable;

        public C3WalkGrid(int width, int height, float cellSize, bool negativeZ, byte[] walkable)
        {
            Width = width;
            Height = height;
            CellSize = cellSize;
            NegativeZ = negativeZ;
            Walkable = walkable;
        }
    }

    // A place a base fits: static geometry, open ground with room for a town.
    internal struct C3BaseSpot
    {
        public float X;
        public float Z;
        // How far open ground reaches from it every way.
        public float Room;
        public int Id;
        public int Area;
        public int Landmass;
    }

    // The areas, chokes and base spots of the static map,
    // as BWEM finds them: each walkable cell's distance to blocked ground,
    // then areas grown from the widest ground down, and a choke wherever two
    // areas meet through ground narrower than both. Built once a match from
    // the navigation map alone; immutable once made.
    internal sealed class C3PerceptionAreas
    {
        private static readonly ProfilerMarker AnalyseMarker = new("C3.Perception.Areas");

        // Analysis cells a world unit at most this many: a gate or a bridge
        // is narrower than a perception cell, so the grid is finer.
        private const float FinestCell = 1f;
        // The most analysis cells a map takes; a larger map gets coarser cells.
        private const int MostCells = 1 << 21;

        public static C3PerceptionAreas None() => new(Array.Empty<int>(), Array.Empty<AreaRow>(), Array.Empty<int>(),
            Array.Empty<ChokeRow>(), Array.Empty<C3BaseSpot>(), Array.Empty<float>(), 0);

        private C3PerceptionAreas(int[] cells, AreaRow[] areas, int[] rims, ChokeRow[] chokes, C3BaseSpot[] spots,
            float[] startRoutes, double seconds)
        {
            Cells = cells;
            Areas = areas;
            Rims = rims;
            Chokes = chokes;
            Spots = spots;
            StartRoutes = startRoutes;
            Seconds = seconds;
        }

        // By perception cell: its area, 0 for none.
        public int[] Cells { get; }
        // Ids from 1, in order; an area's chokes are Rims[Rim .. Rim + Chokes).
        public AreaRow[] Areas { get; }
        public int[] Rims { get; }
        public ChokeRow[] Chokes { get; }
        public C3BaseSpot[] Spots { get; }
        // By spot then start: the land route from each start position, -1
        // where none reaches.
        public float[] StartRoutes { get; }
        public double Seconds { get; }

        public int AreaAt(int cell) => cell >= 0 && cell < Cells.Length ? Cells[cell] : 0;

        // map: the public map without areas yet, whose landmasses and route
        // graph the rows name.
        public static C3PerceptionAreas Analyse(C3PerceptionMap map, in C3WalkGrid walk)
        {
            using ProfilerMarker.AutoScope scope = AnalyseMarker.Auto();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            if (walk.Walkable == null || walk.Width <= 0 || walk.Height <= 0 ||
                walk.Walkable.Length != walk.Width * walk.Height)
                return None();
            C3PerceptionGrid grid = map.Grid;
            int factor = math.max(1, (int)math.round(FinestCell / walk.CellSize));
            while ((long)(walk.Width / factor + 1) * (walk.Height / factor + 1) > MostCells) factor++;
            int width = math.max(1, walk.Width / factor), height = math.max(1, walk.Height / factor);
            float cellSize = walk.CellSize * factor;
            float2 origin = -new float2(walk.Width, walk.Height) * walk.CellSize * 0.5f;

            byte[] open = new byte[width * height];
            // An analysis cell is walkable when every navigation cell in it is.
            for (int row = 0; row < height; row++)
            for (int column = 0; column < width; column++)
            {
                bool walkable = true;
                for (int dz = 0; dz < factor && walkable; dz++)
                {
                    int sourceRow = row * factor + dz;
                    // Analysis rows run towards +z.
                    int stored = walk.NegativeZ ? walk.Height - 1 - sourceRow : sourceRow;
                    for (int dx = 0; dx < factor && walkable; dx++)
                        walkable = walk.Walkable[stored * walk.Width + column * factor + dx] != 0;
                }

                open[row * width + column] = walkable ? (byte)1 : (byte)0;
            }

            using NativeArray<byte> analysed = new(open, Allocator.TempJob);

            using NativeArray<int> cellAreas = new(grid.CellCount, Allocator.TempJob);
            using NativeList<AreaRow> areas = new(64, Allocator.TempJob);
            using NativeList<ChokeRow> chokes = new(64, Allocator.TempJob);
            using NativeList<C3BaseSpot> spots = new(64, Allocator.TempJob);
            new C3AnalyseAreas
            {
                Width = width,
                Height = height,
                CellSize = cellSize,
                Origin = origin,
                Grid = grid,
                Walkable = analysed,
                CellAreas = cellAreas,
                Areas = areas,
                Chokes = chokes,
                Spots = spots
            }.Run();

            int[] cells = cellAreas.ToArray();
            AreaRow[] areaRows = areas.AsArray().ToArray();
            ChokeRow[] chokeRows = chokes.AsArray().ToArray();
            C3BaseSpot[] spotRows = spots.AsArray().ToArray();
            for (int index = 0; index < areaRows.Length; index++)
                areaRows[index].Landmass = map.RegionAt(grid.CellOf(new float2(areaRows[index].X, areaRows[index].Z)));
            for (int index = 0; index < spotRows.Length; index++)
                spotRows[index].Landmass = areaRows[spotRows[index].Area - 1].Landmass;

            // Rims, and the route through each choke: from one area's widest
            // ground to the choke and on to the other's.
            List<int>[] rims = new List<int>[areaRows.Length];
            for (int index = 0; index < rims.Length; index++) rims[index] = new List<int>();
            C3PerceptionMap routed = map.WithAreas(new C3PerceptionAreas(cells, areaRows, Array.Empty<int>(), chokeRows,
                spotRows, Array.Empty<float>(), 0));
            C3PerceptionRoutes routes = new();
            for (int index = 0; index < chokeRows.Length; index++)
            {
                ref ChokeRow choke = ref chokeRows[index];
                choke.Landmass = areaRows[choke.First - 1].Landmass;
                rims[choke.First - 1].Add(choke.Id);
                rims[choke.Second - 1].Add(choke.Id);
                float2 centre = new(choke.X, choke.Z);
                AreaRow first = areaRows[choke.First - 1], second = areaRows[choke.Second - 1];
                (bool reachesIn, float inward, _) = routes.Route(routed, new float2(first.X, first.Z), centre, C3ObjectMedium.Land,
                    ReadOnlySpan<float>.Empty);
                (bool reachesOut, float outward, _) = routes.Route(routed, centre, new float2(second.X, second.Z), C3ObjectMedium.Land,
                    ReadOnlySpan<float>.Empty);
                choke.Route = reachesIn && reachesOut ? inward + outward : -1;
            }

            List<int> rimList = new();
            for (int index = 0; index < areaRows.Length; index++)
            {
                areaRows[index].Rim = rimList.Count;
                areaRows[index].Chokes = rims[index].Count;
                rimList.AddRange(rims[index]);
            }

            float[] startRoutes = new float[spotRows.Length * map.Starts.Length];
            for (int start = 0; start < map.Starts.Length; start++)
            {
                float[] costs = routes.Flood(routed, map.Starts[start].Position, C3ObjectMedium.Land);
                for (int spot = 0; spot < spotRows.Length; spot++)
                    startRoutes[spot * map.Starts.Length + start] = costs[grid.CellOf(new float2(spotRows[spot].X, spotRows[spot].Z))];
            }

            double seconds = (System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency;
            return new C3PerceptionAreas(cells, areaRows, rimList.ToArray(), chokeRows, spotRows, startRoutes, seconds);
        }
    }

    [BurstCompile]
    internal struct C3AnalyseAreas : IJob
    {
        // Ground narrower than this every way never makes an area of its
        // own: it joins the first area it meets.
        private const float SmallestRoom = 6f;
        // An area under this many square units joins the first it meets.
        private const float SmallestArea = 1600f;
        // Two areas that meet through ground at least this share as wide as
        // the narrower of them are one.
        private const float OpenSaddle = 0.9f;
        // Walkable ground of fewer square units than this, cut off from any
        // other, is no area.
        private const float Speck = 16f;
        // A perception cell is in an area when this share of it is.
        private const float CellShare = 0.125f;
        // A base spot has room this wide every way, and spots stand this far
        // apart at least; there are at most so many.
        private const float BaseRoom = 10f;
        private const float BaseSpacing = 56f;
        private const int MostSpots = 256;

        public int Width;
        public int Height;
        public float CellSize;
        public float2 Origin;
        public C3PerceptionGrid Grid;
        [ReadOnly] public NativeArray<byte> Walkable;
        public NativeArray<int> CellAreas;
        public NativeList<AreaRow> Areas;
        public NativeList<ChokeRow> Chokes;
        public NativeList<C3BaseSpot> Spots;

        private struct Grown
        {
            public float Peak;
            public int PeakCell;
            public int Size;
        }

        private struct Frontier
        {
            public int Cell;
            public int A;
            public int B;
        }

        public void Execute()
        {
            int cells = Width * Height;
            NativeArray<float> altitude = new(cells, Allocator.Temp);
            Altitudes(altitude);
            NativeArray<int> order = Order(altitude, out int walkable);
            NativeArray<int> labels = new(cells, Allocator.Temp);
            for (int cell = 0; cell < cells; cell++) labels[cell] = -1;
            NativeList<Grown> grown = new(64, Allocator.Temp);
            NativeList<int> parent = new(64, Allocator.Temp);
            NativeList<Frontier> frontier = new(256, Allocator.Temp);
            float area = CellSize * CellSize;
            NativeArray<int> roots = new(8, Allocator.Temp);
            for (int at = 0; at < walkable; at++)
            {
                int cell = order[at];
                float height = altitude[cell];
                int x = cell % Width, z = cell / Width, found = 0;
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    int nx = x + dx, nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= Width || nz >= Height) continue;
                    int label = labels[nz * Width + nx];
                    if (label < 0) continue;
                    int root = Find(ref parent, label);
                    bool known = false;
                    for (int index = 0; index < found; index++) known |= roots[index] == root;
                    if (!known) roots[found++] = root;
                }

                if (found == 0)
                {
                    labels[cell] = grown.Length;
                    parent.Add(grown.Length);
                    grown.Add(new Grown { Peak = height, PeakCell = cell, Size = 1 });
                    continue;
                }

                int widest = roots[0];
                for (int index = 1; index < found; index++)
                    if (grown[roots[index]].Peak > grown[widest].Peak) widest = roots[index];
                for (int index = 0; index < found; index++)
                {
                    int other = roots[index];
                    if (other == widest) continue;
                    Grown narrow = grown[other];
                    if (narrow.Peak < SmallestRoom || narrow.Size * area < SmallestArea || height >= OpenSaddle * narrow.Peak)
                    {
                        parent[other] = widest;
                        Grown wide = grown[widest];
                        wide.Size += narrow.Size;
                        grown[widest] = wide;
                    }
                    else frontier.Add(new Frontier { Cell = cell, A = widest, B = other });
                }

                labels[cell] = widest;
                Grown into = grown[widest];
                into.Size++;
                grown[widest] = into;
            }

            // Areas by their widest cell, so ids follow the map, not the order.
            NativeArray<int> ids = new(grown.Length, Allocator.Temp);
            NativeArray<int> sizes = new(grown.Length, Allocator.Temp);
            for (int cell = 0; cell < cells; cell++)
                if (labels[cell] >= 0)
                {
                    int root = Find(ref parent, labels[cell]);
                    labels[cell] = root;
                    sizes[root]++;
                }

            NativeList<int2> kept = new(grown.Length, Allocator.Temp);
            for (int index = 0; index < grown.Length; index++)
                if (parent[index] == index && sizes[index] * area >= Speck)
                    kept.Add(new int2(grown[index].PeakCell, index));
            kept.Sort(new ByX());
            for (int index = 0; index < kept.Length; index++)
            {
                int root = kept[index].y;
                ids[root] = index + 1;
                float2 centre = Centre(grown[root].PeakCell);
                Areas.Add(new AreaRow
                {
                    Id = index + 1, X = centre.x, Z = centre.y, Size = sizes[root] * area, Room = grown[root].Peak
                });
            }

            for (int cell = 0; cell < cells; cell++)
                if (labels[cell] >= 0)
                    labels[cell] = ids[labels[cell]];
                else labels[cell] = 0;

            ChokesOf(ref frontier, ref parent, ids, labels, altitude);
            Perceived(labels);
            BaseSpots(order, walkable, labels, altitude);
        }

        private struct ByX : IComparer<int2>
        {
            public int Compare(int2 a, int2 b) => a.x.CompareTo(b.x);
        }

        private float2 Centre(int cell) => Origin + (new float2(cell % Width, cell / Width) + 0.5f) * CellSize;

        // Each walkable cell's distance to the nearest cell that is not, the
        // map's edge counting as one: two chamfer passes.
        private void Altitudes(NativeArray<float> altitude)
        {
            const float diagonal = 1.41421356f;
            for (int cell = 0; cell < altitude.Length; cell++) altitude[cell] = Walkable[cell] != 0 ? float.MaxValue : 0;
            for (int z = 0; z < Height; z++)
            for (int x = 0; x < Width; x++)
            {
                int cell = z * Width + x;
                if (Walkable[cell] == 0) continue;
                float best = altitude[cell];
                best = math.min(best, At(altitude, x - 1, z) + 1);
                best = math.min(best, At(altitude, x, z - 1) + 1);
                best = math.min(best, At(altitude, x - 1, z - 1) + diagonal);
                best = math.min(best, At(altitude, x + 1, z - 1) + diagonal);
                altitude[cell] = best;
            }

            for (int z = Height - 1; z >= 0; z--)
            for (int x = Width - 1; x >= 0; x--)
            {
                int cell = z * Width + x;
                if (Walkable[cell] == 0) continue;
                float best = altitude[cell];
                best = math.min(best, At(altitude, x + 1, z) + 1);
                best = math.min(best, At(altitude, x, z + 1) + 1);
                best = math.min(best, At(altitude, x + 1, z + 1) + diagonal);
                best = math.min(best, At(altitude, x - 1, z + 1) + diagonal);
                altitude[cell] = best;
            }

            for (int cell = 0; cell < altitude.Length; cell++) altitude[cell] *= CellSize;
        }

        private float At(NativeArray<float> altitude, int x, int z) =>
            x < 0 || z < 0 || x >= Width || z >= Height ? 0 : altitude[z * Width + x];

        // The walkable cells, widest ground first: a counting sort by half cells.
        private NativeArray<int> Order(NativeArray<float> altitude, out int walkable)
        {
            float highest = 0;
            walkable = 0;
            for (int cell = 0; cell < altitude.Length; cell++)
                if (Walkable[cell] != 0)
                {
                    highest = math.max(highest, altitude[cell]);
                    walkable++;
                }

            int buckets = (int)(highest / CellSize * 2) + 2;
            NativeArray<int> starts = new(buckets + 1, Allocator.Temp);
            for (int cell = 0; cell < altitude.Length; cell++)
                if (Walkable[cell] != 0)
                    starts[buckets - 1 - Bucket(altitude[cell], buckets) + 1]++;
            for (int bucket = 0; bucket < buckets; bucket++) starts[bucket + 1] += starts[bucket];
            NativeArray<int> order = new(walkable, Allocator.Temp);
            for (int cell = 0; cell < altitude.Length; cell++)
                if (Walkable[cell] != 0)
                    order[starts[buckets - 1 - Bucket(altitude[cell], buckets)]++] = cell;
            return order;
        }

        private int Bucket(float altitude, int buckets) => math.clamp((int)(altitude / CellSize * 2), 0, buckets - 1);

        private static int Find(ref NativeList<int> parent, int node)
        {
            while (parent[node] != node)
            {
                parent[node] = parent[parent[node]];
                node = parent[node];
            }

            return node;
        }

        // The frontier cells of each pair of areas, joined where they touch:
        // each joined run is a choke, as wide as twice its highest ground.
        private void ChokesOf(ref NativeList<Frontier> frontier, ref NativeList<int> parent, NativeArray<int> ids,
            NativeArray<int> labels, NativeArray<float> altitude)
        {
            NativeList<int3> lines = new(frontier.Length, Allocator.Temp);
            NativeHashMap<int, int> byCell = new(frontier.Length + 1, Allocator.Temp);
            for (int index = 0; index < frontier.Length; index++)
            {
                int a = ids[Find(ref parent, frontier[index].A)], b = ids[Find(ref parent, frontier[index].B)];
                if (a == b || a == 0 || b == 0 || byCell.ContainsKey(frontier[index].Cell)) continue;
                byCell.Add(frontier[index].Cell, lines.Length);
                lines.Add(new int3(frontier[index].Cell, math.min(a, b), math.max(a, b)));
            }

            NativeList<int> joined = new(lines.Length, Allocator.Temp);
            for (int index = 0; index < lines.Length; index++) joined.Add(index);
            for (int index = 0; index < lines.Length; index++)
            {
                int cell = lines[index].x, x = cell % Width, z = cell / Width;
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= Width || nz >= Height) continue;
                    if (!byCell.TryGetValue(nz * Width + nx, out int other) || !lines[other].yz.Equals(lines[index].yz)) continue;
                    int a = Find(ref joined, index), b = Find(ref joined, other);
                    if (a != b) joined[math.max(a, b)] = math.min(a, b);
                }
            }

            // Each run: its highest cell, then its two ends, the cell farthest
            // from that and the one farthest from the first end.
            NativeHashMap<int, int> runs = new(16, Allocator.Temp);
            NativeList<int4> found = new(16, Allocator.Temp);
            for (int index = 0; index < lines.Length; index++)
            {
                int root = Find(ref joined, index);
                if (!runs.TryGetValue(root, out int run))
                {
                    run = found.Length;
                    runs.Add(root, run);
                    found.Add(new int4(lines[index].x, -1, -1, root));
                }

                int4 seen = found[run];
                if (altitude[lines[index].x] > altitude[seen.x]) seen.x = lines[index].x;
                found[run] = seen;
            }

            for (int pass = 0; pass < 2; pass++)
                for (int index = 0; index < lines.Length; index++)
                {
                    int run = runs[Find(ref joined, index)];
                    int4 seen = found[run];
                    int from = pass == 0 ? seen.x : seen.y;
                    float distance = math.distancesq(Centre(lines[index].x), Centre(from));
                    int current = pass == 0 ? seen.y : seen.z;
                    if (current < 0 || distance > math.distancesq(Centre(current), Centre(from)))
                    {
                        if (pass == 0) seen.y = lines[index].x;
                        else seen.z = lines[index].x;
                    }

                    found[run] = seen;
                }

            for (int run = 0; run < found.Length; run++)
            {
                int4 seen = found[run];
                int3 line = lines[seen.w];
                float2 centre = Centre(seen.x), left = Centre(seen.y), right = Centre(seen.z);
                Chokes.Add(new ChokeRow
                {
                    Id = run + 1, First = line.y, Second = line.z, X = centre.x, Z = centre.y, LeftX = left.x, LeftZ = left.y,
                    RightX = right.x, RightZ = right.y, Width = math.max(CellSize, 2 * altitude[seen.x])
                });
            }
        }

        // Each perception cell's area: the one most of its walkable ground
        // is in, when enough of it is.
        private void Perceived(NativeArray<int> labels)
        {
            NativeArray<int2> counts = new(16, Allocator.Temp);
            for (int cell = 0; cell < Grid.CellCount; cell++)
            {
                float2 low = Grid.Origin + (float2)Grid.Coordinates(cell) * Grid.CellSize;
                int2 from = math.max(0, (int2)math.floor((low - Origin) / CellSize));
                int2 to = math.min(new int2(Width, Height), (int2)math.ceil((low + Grid.CellSize - Origin) / CellSize));
                int distinct = 0, total = 0;
                for (int z = from.y; z < to.y; z++)
                for (int x = from.x; x < to.x; x++)
                {
                    total++;
                    int label = labels[z * Width + x];
                    if (label == 0) continue;
                    int slot = 0;
                    while (slot < distinct && counts[slot].x != label) slot++;
                    if (slot == distinct)
                    {
                        if (distinct == counts.Length) continue;
                        counts[distinct++] = new int2(label, 0);
                    }

                    counts[slot] += new int2(0, 1);
                }

                int best = 0, most = 0;
                for (int slot = 0; slot < distinct; slot++)
                    if (counts[slot].y > most)
                    {
                        most = counts[slot].y;
                        best = counts[slot].x;
                    }

                CellAreas[cell] = total > 0 && most >= math.max(1, total * CellShare) ? best : 0;
            }
        }

        // The widest ground first, a spot wherever no spot stands near.
        private void BaseSpots(NativeArray<int> order, int walkable, NativeArray<int> labels, NativeArray<float> altitude)
        {
            int columns = (int)math.ceil(Width * CellSize / BaseSpacing) + 1;
            int rows = (int)math.ceil(Height * CellSize / BaseSpacing) + 1;
            const int perBucket = 4;
            NativeArray<int> buckets = new(columns * rows * perBucket, Allocator.Temp);
            for (int index = 0; index < buckets.Length; index++) buckets[index] = -1;
            for (int at = 0; at < walkable && Spots.Length < MostSpots; at++)
            {
                int cell = order[at];
                if (altitude[cell] < BaseRoom) break;
                if (labels[cell] == 0) continue;
                float2 centre = Centre(cell);
                int2 bucket = (int2)math.floor((centre - Origin) / BaseSpacing);
                bool near = false;
                for (int dz = -1; dz <= 1 && !near; dz++)
                for (int dx = -1; dx <= 1 && !near; dx++)
                {
                    int2 next = bucket + new int2(dx, dz);
                    if (next.x < 0 || next.y < 0 || next.x >= columns || next.y >= rows) continue;
                    for (int slot = 0; slot < perBucket && !near; slot++)
                    {
                        int spot = buckets[(next.y * columns + next.x) * perBucket + slot];
                        near = spot >= 0 && math.distancesq(centre, new float2(Spots[spot].X, Spots[spot].Z)) < BaseSpacing * BaseSpacing;
                    }
                }

                if (near) continue;
                int first = (bucket.y * columns + bucket.x) * perBucket;
                int free = 0;
                while (free < perBucket && buckets[first + free] >= 0) free++;
                if (free == perBucket) continue;
                buckets[first + free] = Spots.Length;
                Spots.Add(new C3BaseSpot
                {
                    Id = Spots.Length + 1, X = centre.x, Z = centre.y, Room = altitude[cell], Area = labels[cell]
                });
            }
        }
    }
}
