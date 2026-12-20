// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using C3Perception;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3Bot
{
    // Which edges of the perception grid the world's buildings and walls
    // close: a byte a cell, bit d towards C3PerceptionRoutes.Neighbour(d). A
    // cell's ground is the largest piece of it the obstacles leave open, and
    // an edge is closed when that piece and its neighbour's do not touch.
    // Only an edge beside an obstacle can close; the static map's own edges
    // are the route graph's. Truth: a team copies what it sees of it.
    [BurstCompile]
    internal struct C3CloseEdges : IJob
    {
        public C3PerceptionGrid Grid;
        public BlobAssetReference<C3NavigationMapBlob> Navigation;
        [ReadOnly] public C3NavigationDynamicTags Dynamic;
        // The cells to work out again.
        [ReadOnly] public NativeArray<int> Cells;
        public NativeArray<byte> Closed;

        public void Execute()
        {
            ref C3NavigationMapBlob map = ref Navigation.Value;
            int side = math.max(1, (int)math.ceil(Grid.CellSize / map.CellSize));
            int window = side * 3;
            NativeArray<int> labels = new(window * window, Allocator.Temp);
            NativeArray<int> sizes = new(window * window + 1, Allocator.Temp);
            NativeArray<int> main = new(9, Allocator.Temp);
            NativeArray<bool> touched = new(9, Allocator.Temp);
            NativeList<int> queue = new(window * window, Allocator.Temp);
            foreach (int cell in Cells)
            {
                int2 at = Grid.Coordinates(cell);
                float2 corner = Grid.Origin + (float2)(at - 1) * Grid.CellSize;
                // Label the open ground of the cell and its neighbours, each
                // piece within one perception cell.
                for (int index = 0; index < labels.Length; index++) labels[index] = -1;
                for (int index = 0; index < 9; index++)
                {
                    main[index] = 0;
                    touched[index] = false;
                }

                int next = 0;
                for (int wz = 0; wz < window; wz++)
                for (int wx = 0; wx < window; wx++)
                {
                    int local = wz * window + wx;
                    State(ref map, corner, wx, wz, side, out bool open, out bool blocked);
                    int part = wz / side * 3 + wx / side;
                    if (blocked) touched[part] = true;
                    labels[local] = open ? 0 : -1;
                }

                for (int start = 0; start < labels.Length; start++)
                {
                    if (labels[start] != 0) continue;
                    next++;
                    labels[start] = next;
                    sizes[next] = 0;
                    queue.Clear();
                    queue.Add(start);
                    int part = start / window / side * 3 + start % window / side;
                    for (int head = 0; head < queue.Length; head++)
                    {
                        int local = queue[head];
                        sizes[next]++;
                        int x = local % window, z = local / window;
                        for (int direction = 0; direction < 4; direction++)
                        {
                            int2 step = C3PerceptionRoutes.Neighbour(direction);
                            int nx = x + step.x, nz = z + step.y;
                            if (nx < 0 || nz < 0 || nx >= window || nz >= window) continue;
                            int neighbour = nz * window + nx;
                            if (labels[neighbour] != 0 || nz / side * 3 + nx / side != part) continue;
                            labels[neighbour] = next;
                            queue.Add(neighbour);
                        }
                    }

                    if (main[part] == 0 || sizes[next] > sizes[main[part]]) main[part] = next;
                }

                byte mask = 0;
                for (int direction = 0; direction < 8; direction++)
                {
                    int2 step = C3PerceptionRoutes.Neighbour(direction);
                    int2 there = at + step;
                    if (there.x < 0 || there.y < 0 || there.x >= Grid.Columns || there.y >= Grid.Rows) continue;
                    int other = (1 + step.y) * 3 + 1 + step.x;
                    if (!touched[4] && !touched[other]) continue;
                    if (!Touch(labels, window, side, main[4], main[other], other)) mask |= (byte)(1 << direction);
                }

                Closed[cell] = mask;
            }
        }

        // Whether a navigation cell of the window is open now, and whether an
        // obstacle closes ground the static map leaves open.
        private void State(ref C3NavigationMapBlob map, float2 corner, int wx, int wz, int side, out bool open, out bool blocked)
        {
            open = blocked = false;
            float2 point = corner + (new float2(wx, wz) + 0.5f) * (Grid.CellSize / side);
            if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(point.x, 0, point.y), out C3NavigationCell cell)) return;
            int index = cell.Row * map.Width + cell.Column;
            int tag = map.Tags[index];
            C3NavigationTraversalProfile land = C3NavigationTraversalProfiles.Land;
            if (!land.CanEnterTag(tag)) return;
            open = !Dynamic.IsCreated || land.CanEnterTag(Dynamic.Resolve(index, tag));
            blocked = !open;
        }

        // Whether the centre's main piece touches the other part's.
        private static bool Touch(NativeArray<int> labels, int window, int side, int centre, int other, int part)
        {
            if (centre == 0 || other == 0) return false;
            for (int local = 0; local < labels.Length; local++)
            {
                if (labels[local] != centre) continue;
                int x = local % window, z = local / window;
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= window || nz >= window) continue;
                    if (nz / side * 3 + nx / side == part && labels[nz * window + nx] == other) return true;
                }
            }

            return false;
        }
    }

    // The cells whose obstacles differ from the static map, and their
    // neighbours: what a first build of the closed edges works out.
    [BurstCompile]
    internal struct C3FindObstacles : IJob
    {
        public C3PerceptionGrid Grid;
        public BlobAssetReference<C3NavigationMapBlob> Navigation;
        [ReadOnly] public C3NavigationDynamicTags Dynamic;
        public NativeList<int> Cells;

        public void Execute()
        {
            ref C3NavigationMapBlob map = ref Navigation.Value;
            NativeArray<bool> marked = new(Grid.CellCount, Allocator.Temp);
            C3NavigationTraversalProfile land = C3NavigationTraversalProfiles.Land;
            for (int row = 0; row < map.Height; row++)
            for (int column = 0; column < map.Width; column++)
            {
                int index = row * map.Width + column;
                int tag = map.Tags[index];
                if (!land.CanEnterTag(tag) || land.CanEnterTag(Dynamic.Resolve(index, tag))) continue;
                float3 point = C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(column, row));
                int2 at = Grid.Coordinates(Grid.CellOf(point.xz));
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int2 there = at + new int2(dx, dz);
                    if (there.x < 0 || there.y < 0 || there.x >= Grid.Columns || there.y >= Grid.Rows) continue;
                    int cell = there.y * Grid.Columns + there.x;
                    if (marked[cell]) continue;
                    marked[cell] = true;
                    Cells.Add(cell);
                }
            }
        }
    }
}
