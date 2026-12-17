// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Bot
{
    // A navigation map's static tags, a navigation cell each.
    internal readonly struct C3NavigationTags
    {
        public readonly int Width;
        public readonly int Height;
        public readonly float CellSize;
        public readonly C3NavigationGridRowDirection RowDirection;
        public readonly int[] Tags;

        public C3NavigationTags(int width, int height, float cellSize, C3NavigationGridRowDirection rowDirection, int[] tags)
        {
            Width = width;
            Height = height;
            CellSize = cellSize;
            RowDirection = rowDirection;
            Tags = tags;
        }
    }

    // The public map for bots, from the blueprint's immutable navigation
    // map: no hidden entity and no dynamic blocker enters it. The perception
    // index builds its static layer from it.
    internal sealed class C3BotTerrain : IDisposable
    {
        // World units a public map cell spans.
        private const float MapCellSize = 8f;

        private readonly EntityQuery maps;
        private MapResponse? publicMap;

        public C3BotTerrain(World world) =>
            maps = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());

        public bool Known => Map().IsCreated;

        // The navigation map in coarse cells, each the most common of land,
        // water and blocked under it, with the landmass or water body of the
        // first such navigation cell found; without a navigation map, all land
        // over the half size given. The caller adds the starts to its copy.
        public MapResponse Map(float2 halfSize)
        {
            if (publicMap != null) return publicMap;
            BlobAssetReference<C3NavigationMapBlob> blob = Map();
            if (blob.IsCreated)
            {
                ref C3NavigationMapBlob navigation = ref blob.Value;
                halfSize = new float2(navigation.Width, navigation.Height) * navigation.CellSize * 0.5f;
            }

            if (!blob.IsCreated) return Coarse(halfSize, null, null);
            // A world still loading its navigation map gets asked again.
            C3NavigationTags known = Tags(ref blob.Value);
            return publicMap = Coarse(halfSize, known, Label(known, C3NavigationTraversalProfiles.Land));
        }

        // The navigation map's tags, copied for the one build that reads
        // them: nothing of them stays.
        private static C3NavigationTags Tags(ref C3NavigationMapBlob map)
        {
            int[] values = new int[map.Width * map.Height];
            for (int index = 0; index < values.Length; index++) values[index] = map.Tags[index];
            return new C3NavigationTags(map.Width, map.Height, map.CellSize, map.RowDirection, values);
        }

        // The coarse map of a navigation map's tags, as Map gives it.
        public static MapResponse Coarse(in C3NavigationTags map) =>
            Coarse(new float2(map.Width, map.Height) * map.CellSize * 0.5f, map, Label(map, C3NavigationTraversalProfiles.Land));

        private static MapResponse Coarse(float2 halfSize, C3NavigationTags? map, int[]? landmasses)
        {
            int columns = math.max(1, (int)math.ceil(halfSize.x * 2f / MapCellSize));
            int rows = math.max(1, (int)math.ceil(halfSize.y * 2f / MapCellSize));
            char[] cells = new char[columns * rows];
            uint[] regions = new uint[columns * rows];
            if (map is { } known) Classify(known, landmasses!, columns, cells, regions);
            return new MapResponse
            {
                HalfSize = halfSize,
                CellSize = MapCellSize,
                Columns = columns,
                Rows = rows,
                Cells = new string(cells),
                Regions = regions,
                Known = map != null
            };
        }

        // Where land units walk, a byte a navigation cell: what the areas and
        // chokes are found on.
        public C3Perception.C3WalkGrid Walk()
        {
            BlobAssetReference<C3NavigationMapBlob> blob = Map();
            if (!blob.IsCreated) return default;
            ref C3NavigationMapBlob map = ref blob.Value;
            C3NavigationTraversalProfile land = C3NavigationTraversalProfiles.Land;
            byte[] walkable = new byte[map.Width * map.Height];
            for (int index = 0; index < walkable.Length; index++) walkable[index] = land.CanEnterTag(map.Tags[index]) ? (byte)1 : (byte)0;
            return new C3Perception.C3WalkGrid(map.Width, map.Height, map.CellSize,
                map.RowDirection == C3NavigationGridRowDirection.NegativeZ, walkable);
        }

        public static C3Perception.C3WalkGrid Walk(in C3NavigationTags map)
        {
            C3NavigationTraversalProfile land = C3NavigationTraversalProfiles.Land;
            byte[] walkable = new byte[map.Tags.Length];
            for (int index = 0; index < walkable.Length; index++) walkable[index] = land.CanEnterTag(map.Tags[index]) ? (byte)1 : (byte)0;
            return new C3Perception.C3WalkGrid(map.Width, map.Height, map.CellSize,
                map.RowDirection == C3NavigationGridRowDirection.NegativeZ, walkable);
        }

        private static void Classify(in C3NavigationTags map, int[] landmasses, int columns, char[] cells, uint[] regions)
        {
            int[] waters = Label(map, C3NavigationTraversalProfiles.Water);
            int[] land = new int[cells.Length], water = new int[cells.Length], blocked = new int[cells.Length];
            uint[] landRegions = new uint[cells.Length], waterRegions = new uint[cells.Length];
            float halfWidth = map.Width * map.CellSize * 0.5f, halfHeight = map.Height * map.CellSize * 0.5f;
            for (int row = 0; row < map.Height; row++)
            {
                float rowOffset = (row + 0.5f) * map.CellSize;
                float z = map.RowDirection == C3NavigationGridRowDirection.NegativeZ
                    ? halfHeight - rowOffset
                    : rowOffset - halfHeight;
                int coarseRow = (int)((z + halfHeight) / MapCellSize);
                for (int column = 0; column < map.Width; column++)
                {
                    int index = row * map.Width + column;
                    int coarse = coarseRow * columns + (int)(((column + 0.5f) * map.CellSize) / MapCellSize);
                    if (landmasses[index] != 0)
                    {
                        land[coarse]++;
                        if (landRegions[coarse] == 0) landRegions[coarse] = (uint)landmasses[index];
                    }
                    else if (waters[index] != 0)
                    {
                        water[coarse]++;
                        if (waterRegions[coarse] == 0) waterRegions[coarse] = (uint)waters[index];
                    }
                    else blocked[coarse]++;
                }
            }

            // Landmasses and water bodies share one numbering.
            uint waterBase = (uint)Max(landmasses);
            for (int coarse = 0; coarse < cells.Length; coarse++)
            {
                if (land[coarse] >= water[coarse] && land[coarse] >= blocked[coarse] && land[coarse] > 0)
                {
                    cells[coarse] = (char)MapCell.Land;
                    regions[coarse] = landRegions[coarse];
                }
                else if (water[coarse] >= blocked[coarse] && water[coarse] > 0)
                {
                    cells[coarse] = (char)MapCell.Water;
                    regions[coarse] = waterBase + waterRegions[coarse];
                }
                else cells[coarse] = (char)MapCell.Blocked;
            }

            static int Max(int[] labels)
            {
                int max = 0;
                foreach (int label in labels) max = math.max(max, label);
                return max;
            }
        }

        private static int[] Label(C3NavigationTags map, C3NavigationTraversalProfile profile)
        {
            int[] labels = new int[map.Width * map.Height];
            Queue<int> queue = new();
            int next = 0;
            for (int start = 0; start < labels.Length; start++)
            {
                if (labels[start] != 0 || !profile.CanEnterTag(map.Tags[start])) continue;
                labels[start] = ++next;
                queue.Enqueue(start);
                while (queue.Count != 0)
                {
                    int index = queue.Dequeue();
                    int column = index % map.Width, row = index / map.Width;
                    Visit(map, column + 1, row);
                    Visit(map, column - 1, row);
                    Visit(map, column, row + 1);
                    Visit(map, column, row - 1);
                }
            }

            return labels;

            void Visit(C3NavigationTags grid, int column, int row)
            {
                if ((uint)column >= (uint)grid.Width || (uint)row >= (uint)grid.Height) return;
                int index = row * grid.Width + column;
                if (labels[index] != 0 || !profile.CanEnterTag(grid.Tags[index])) return;
                labels[index] = next;
                queue.Enqueue(index);
            }
        }

        private BlobAssetReference<C3NavigationMapBlob> Map() =>
            maps.IsEmpty ? default : maps.GetSingleton<C3NavigationMap>().Blob;

        public void Dispose() => maps.Dispose();
    }
}
