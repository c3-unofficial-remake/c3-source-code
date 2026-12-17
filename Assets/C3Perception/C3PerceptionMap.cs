// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using System;
using System.Collections.Generic;
using C3Bot;
using Unity.Mathematics;

namespace C3Perception
{
    // The public section of every index: the static map in perception
    // cells, built once from the navigation map alone, so no building or
    // wall is in it. Immutable once made; any thread reads it.
    internal sealed class C3PerceptionMap
    {
        public const byte Land = 0, Water = 1, Blocked = 2;

        private C3PerceptionMap(C3PerceptionGrid grid, byte[] cells, int[] regions, ShoreRow[] shores, int2[][] landings,
            (uint Slot, float2 Position)[] starts, C3PerceptionAreas areas)
        {
            Grid = grid;
            Cells = cells;
            Regions = regions;
            Shores = shores;
            Landings = landings;
            Starts = starts;
            Areas = areas;
        }

        public C3PerceptionGrid Grid { get; }
        // A cell's kind: Land, Water or Blocked.
        public byte[] Cells { get; }
        // A cell's landmass or water body; 0 for a blocked cell.
        public int[] Regions { get; }
        public ShoreRow[] Shores { get; }
        // By shore, from 0: its land and water cells, a pair each, where a
        // ferry sent to the shore may land.
        public int2[][] Landings { get; }
        public (uint Slot, float2 Position)[] Starts { get; }
        public C3PerceptionAreas Areas { get; }

        // cells and regions as C3BotTerrain classifies the map's cells. A
        // shore is a run of land cells of one landmass beside one water
        // body: its land point the run's middle, its water point the middle
        // of the water beside it. walk: where land units walk, for the areas.
        public static C3PerceptionMap Create(C3PerceptionGrid grid, byte[] cells, int[] regions,
            (uint Slot, float2 Position)[] starts, in C3WalkGrid walk)
        {
            if (cells.Length != grid.CellCount || regions.Length != grid.CellCount)
                throw new ArgumentException("The map's layers are not of its grid.");
            List<ShoreRow> shores = new();
            List<int2[]> landings = new();
            Dictionary<long, List<int>> coasts = new();
            for (int cell = 0; cell < cells.Length; cell++)
            {
                if (cells[cell] != Land) continue;
                int2 at = grid.Coordinates(cell);
                for (int direction = 0; direction < 4; direction++)
                {
                    int2 next = at + (direction switch { 0 => new int2(1, 0), 1 => new int2(-1, 0), 2 => new int2(0, 1), _ => new int2(0, -1) });
                    if (next.x < 0 || next.y < 0 || next.x >= grid.Columns || next.y >= grid.Rows) continue;
                    int neighbour = next.y * grid.Columns + next.x;
                    if (cells[neighbour] != Water) continue;
                    long key = (long)regions[cell] << 32 | (uint)regions[neighbour];
                    if (!coasts.TryGetValue(key, out List<int>? coast)) coasts.Add(key, coast = new List<int>());
                    coast.Add(cell);
                    coast.Add(neighbour);
                    break;
                }
            }

            // A coast in pieces no longer than this many cells, so a shore
            // names a place a ferry goes to.
            const int run = 4;
            foreach ((long key, List<int> coast) in coasts)
            {
                List<(int Land, int Water)> pairs = new();
                for (int index = 0; index < coast.Count; index += 2) pairs.Add((coast[index], coast[index + 1]));
                bool[] taken = new bool[pairs.Count];
                for (int first = 0; first < pairs.Count; first++)
                {
                    if (taken[first]) continue;
                    List<(int Land, int Water)> piece = new() { pairs[first] };
                    taken[first] = true;
                    for (int grow = 0; grow < piece.Count && piece.Count < run; grow++)
                    {
                        int2 at = grid.Coordinates(piece[grow].Land);
                        for (int other = first + 1; other < pairs.Count && piece.Count < run; other++)
                        {
                            if (taken[other]) continue;
                            int2 there = grid.Coordinates(pairs[other].Land);
                            if (math.cmax(math.abs(there - at)) > 1) continue;
                            taken[other] = true;
                            piece.Add(pairs[other]);
                        }
                    }

                    int2[] landing = new int2[piece.Count];
                    for (int index = 0; index < piece.Count; index++) landing[index] = new int2(piece[index].Land, piece[index].Water);
                    landings.Add(landing);
                    (int landCell, int waterCell) = piece[piece.Count / 2];
                    float2 land = grid.Centre(landCell), water = grid.Centre(waterCell);
                    shores.Add(new ShoreRow
                    {
                        Id = shores.Count + 1, X = land.x, Z = land.y, MooringX = water.x, MooringZ = water.y,
                        Landmass = (int)(key >> 32), Water = (int)(key & 0xffffffff)
                    });
                }
            }

            C3PerceptionMap map = new(grid, cells, regions, shores.ToArray(), landings.ToArray(), starts, C3PerceptionAreas.None());
            return map.WithAreas(C3PerceptionAreas.Analyse(map, walk));
        }

        internal C3PerceptionMap WithAreas(C3PerceptionAreas areas) => new(Grid, Cells, Regions, Shores, Landings, Starts, areas);

        public byte KindAt(int cell) => cell >= 0 && cell < Cells.Length ? Cells[cell] : Blocked;

        public int RegionAt(int cell) => cell >= 0 && cell < Regions.Length ? Regions[cell] : 0;

        // Whether a unit of the medium may stand in the cell: land units
        // also where an area reaches, so a passage narrower than a cell
        // still joins its two sides.
        public bool Passable(int cell, C3ObjectMedium medium) =>
            medium == C3ObjectMedium.Water ? KindAt(cell) == Water : KindAt(cell) == Land || Areas.AreaAt(cell) != 0;
    }
}
