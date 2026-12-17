// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using C3Navigation;
using UnityEngine;

namespace C3Terrain
{
    public sealed class C3TerrainMap
    {
        internal C3TerrainMap(
            C3Heightmap heightmap,
            C3NavigationGrid navigationGrid,
            int worldResolution,
            float spacePartitionStep,
            int trackNodeListCount,
            int trackNodeCount)
        {
            Heightmap = heightmap;
            NavigationGrid = navigationGrid;
            WorldResolution = worldResolution;
            SpacePartitionStep = spacePartitionStep;
            TrackNodeListCount = trackNodeListCount;
            TrackNodeCount = trackNodeCount;
        }

        public C3Heightmap Heightmap { get; }

        public C3NavigationGrid NavigationGrid { get; }

        public int WorldResolution { get; }

        public float SpacePartitionStep { get; }

        public int TrackNodeListCount { get; }

        public int TrackNodeCount { get; }

        public static C3TerrainMap Create(
            C3Heightmap heightmap,
            C3NavigationGrid navigationGrid,
            int worldResolution,
            float spacePartitionStep,
            int trackNodeListCount = 0,
            int trackNodeCount = 0)
        {
            int resolutionStep = (int)Math.Sqrt(worldResolution);
            if (worldResolution <= 0 ||
                resolutionStep * resolutionStep != worldResolution)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(worldResolution),
                    "World resolution must be a positive square.");
            }

            if (!float.IsFinite(spacePartitionStep) || spacePartitionStep <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(spacePartitionStep),
                    "Space partition step must be finite and positive.");
            }

            if (trackNodeListCount < 0 || trackNodeCount < 0)
            {
                throw new ArgumentOutOfRangeException(
                    trackNodeListCount < 0
                        ? nameof(trackNodeListCount)
                        : nameof(trackNodeCount),
                    "Track-node counts cannot be negative.");
            }

            return new C3TerrainMap(
                heightmap,
                navigationGrid,
                worldResolution,
                spacePartitionStep,
                trackNodeListCount,
                trackNodeCount);
        }
    }

    public sealed class C3Heightmap
    {
        private readonly C3TerrainCell[] cells;
        private readonly float[] heights;
        private readonly Func<int, int, float> heightSample;
        internal readonly Dictionary<int, (int Count, byte Material)> DepositHoles = new();

        internal C3Heightmap(int width, int height, float[] heights, C3TerrainCell[] cells)
        {
            Width = width;
            Height = height;
            this.heights = heights;
            heightSample = GetHeight;
            this.cells = cells;
            foreach (C3TerrainCell cell in cells)
                if (cell.Season != C3CellSeason.Map) ownSeasons++;

            MinHeight = float.PositiveInfinity;
            MaxHeight = float.NegativeInfinity;
            foreach (float value in heights)
            {
                MinHeight = Math.Min(MinHeight, value);
                MaxHeight = Math.Max(MaxHeight, value);
            }
        }

        public int Width { get; }

        public int Height { get; }

        public float MinHeight { get; private set; }

        public float MaxHeight { get; private set; }

        internal float[] HeightSamples => heights;

        internal C3Heightmap Snapshot()
        {
            var snapshot = new C3Heightmap(Width, Height,
                (float[])heights.Clone(), (C3TerrainCell[])cells.Clone()) { MapSeason = MapSeason };
            foreach (var hole in DepositHoles) snapshot.DepositHoles.Add(hole.Key, hole.Value);
            return snapshot;
        }

        // A terrain patch's heights: a rectangle of vertices, x-major. The
        // range only widens.
        internal void SetHeights(int x, int y, int width, int height, float[] values)
        {
            for (int column = 0; column < width; column++)
            {
                for (int row = 0; row < height; row++)
                {
                    float value = values[column * height + row];
                    heights[(x + column) * (Height + 1) + y + row] = value;
                    MinHeight = Math.Min(MinHeight, value);
                    MaxHeight = Math.Max(MaxHeight, value);
                }
            }
        }

        public static C3Heightmap Create(
            int width,
            int height,
            IReadOnlyList<float> heights,
            IReadOnlyList<C3TerrainCell> cells)
        {
            if (width <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            if (height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(height));
            }

            int expectedHeightCount = checked((width + 1) * (height + 1));
            if (heights.Count != expectedHeightCount)
            {
                throw new ArgumentException(
                    $"Expected {expectedHeightCount} height samples, got {heights.Count}.",
                    nameof(heights));
            }

            int expectedCellCount = checked(width * height);
            if (cells.Count != expectedCellCount)
            {
                throw new ArgumentException(
                    $"Expected {expectedCellCount} terrain cells, got {cells.Count}.",
                    nameof(cells));
            }

            float[] heightCopy = new float[expectedHeightCount];
            for (int index = 0; index < heightCopy.Length; index++)
            {
                if (!float.IsFinite(heights[index]))
                {
                    throw new ArgumentException(
                        $"Height sample {index} is not finite.",
                        nameof(heights));
                }

                heightCopy[index] = heights[index];
            }

            C3TerrainCell[] cellCopy = new C3TerrainCell[expectedCellCount];
            for (int index = 0; index < cellCopy.Length; index++)
            {
                cellCopy[index] = cells[index];
            }

            return new C3Heightmap(width, height, heightCopy, cellCopy);
        }

        public float SampleHeight(float x, float z) => SampleHeight(Width, Height, heightSample, x, z);

        internal static float SampleHeight(int width, int height, Func<int, int, float> sample, float x, float z)
        {
            float mapX = Mathf.Clamp(x + width * 0.5f, 0f, width);
            float mapZ = Mathf.Clamp(z + height * 0.5f, 0f, height);
            int left = Mathf.FloorToInt(mapX);
            int bottom = Mathf.FloorToInt(mapZ);
            int right = Mathf.Min(left + 1, width);
            int top = Mathf.Min(bottom + 1, height);
            float lower = Mathf.Lerp(sample(left, bottom), sample(right, bottom), mapX - left);
            float upper = Mathf.Lerp(sample(left, top), sample(right, top), mapX - left);
            return Mathf.Lerp(lower, upper, mapZ - bottom);
        }

        public float GetHeight(int x, int y)
        {
            return heights[checked(x * (Height + 1) + y)];
        }

        public C3TerrainCell GetCell(int x, int y)
        {
            C3TerrainCell cell = BaseCell(x, y);
            if (DepositHoles.Count == 0) return cell;
            int index = (x * Height + y) * 4;
            byte Corner(int corner, byte material) => DepositHoles.TryGetValue(index + corner, out var hole)
                ? hole.Material : material;
            return C3TerrainCell.Create(Corner(0, cell.Material0), Corner(1, cell.Material1),
                Corner(2, cell.Material2), Corner(3, cell.Material3), cell.Variant, cell.Season);
        }

        internal C3TerrainCell BaseCell(int x, int y) => cells[checked(x * Height + y)];

        // The map's season, which a cell without one of its own shows.
        public C3CellSeason MapSeason { get; set; } = C3CellSeason.Summer;

        // The season a cell shows: its own, or the map's for Map. Never Map.
        public C3CellSeason Shown(C3CellSeason season) => season == C3CellSeason.Map ? MapSeason : season;

        // How the cell under a point (Unity world metres, the map centred)
        // shows; off the map, the nearest edge cell's.
        public C3CellSeason ShownAt(float x, float z)
        {
            int column = Math.Clamp((int)Math.Floor(x + Width * 0.5f), 0, Width - 1);
            int row = Math.Clamp((int)Math.Floor(Height * 0.5f - z), 0, Height - 1);
            return Shown(BaseCell(column, row).Season);
        }

        // Whether any cell has a season of its own: a map with none presents
        // as one season, as before seasons varied.
        public bool HasCellSeasons() => ownSeasons != 0;

        // The seasons the cells show. Safe off the main thread while no cell changes.
        public HashSet<C3CellSeason> ShownSeasons()
        {
            var seasons = new HashSet<C3CellSeason>();
            foreach (C3TerrainCell cell in cells) seasons.Add(Shown(cell.Season));
            return seasons;
        }

        private int ownSeasons;

        // Moves on whenever a cell's season changes, for what follows them.
        public int SeasonVersion { get; private set; }

        internal void SetBaseCell(int x, int y, C3TerrainCell cell)
        {
            ref C3TerrainCell at = ref cells[checked(x * Height + y)];
            ownSeasons += (cell.Season != C3CellSeason.Map ? 1 : 0) - (at.Season != C3CellSeason.Map ? 1 : 0);
            if (cell.Season != at.Season) SeasonVersion++;
            at = cell;
        }
    }

    public readonly struct C3TerrainCell
    {
        internal C3TerrainCell(
            byte material0,
            byte material1,
            byte material2,
            byte material3,
            byte variant,
            C3CellSeason season = C3CellSeason.Map)
        {
            Material0 = material0;
            Material1 = material1;
            Material2 = material2;
            Material3 = material3;
            Variant = variant;
            Season = season;
        }

        public byte Material0 { get; }

        public byte Material1 { get; }

        public byte Material2 { get; }

        public byte Material3 { get; }

        public byte Variant { get; }

        public C3CellSeason Season { get; }

        public static C3TerrainCell Create(
            byte material0,
            byte material1,
            byte material2,
            byte material3,
            byte variant,
            C3CellSeason season = C3CellSeason.Map)
        {
            return new C3TerrainCell(
                material0,
                material1,
                material2,
                material3,
                variant,
                season);
        }
    }

    public static class C3TerrainCells
    {
        public static C3TerrainCell Terrain(this WorldTerrainCell cell) =>
            C3TerrainCell.Create(cell.Material0, cell.Material1, cell.Material2, cell.Material3, cell.Variant, cell.Season);
    }
}
