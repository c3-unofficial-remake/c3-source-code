// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3MapGenerator;
using C3MapGenerator.IO;
using C3Objects;
using C3World;
using Unity.Mathematics;
using UnityEngine;

namespace C3Terrain
{
    internal sealed class C3DepositTerrain
    {
        private const int Around = 16;
        private readonly Dictionary<string, List<(C3Pattern Pattern, string Name, RigidTransform Pose, byte Hole)>> footprints = new();
        private readonly C3GeneratorFileReader files;
        private readonly bool[] transparent;

        // What the gameplay data says of scenery: the deposit looks and the
        // patterns that cut their ground.
        internal C3Scenery Scenery { get; }

        // assets: the world's own, or a presentation's active ones.
        public C3DepositTerrain(C3Assets.C3AssetSet assets, C3TerrainSeason season, C3Scenery scenery)
        {
            Scenery = scenery;
            string gameRoot = assets.GameRoot;
            C3TerrainMaterialRegistry registry = C3TerrainMaterialRegistry.Load(assets, season);
            // Tiles as the map's palette numbers them.
            transparent = registry.Palette.Skip(registry.MapOffset).Take(registry.MapSize).Select(tile => tile.AlphaTextureName.Equals(
                C3TerrainTextureSet.NullAlphaTextureName, StringComparison.OrdinalIgnoreCase)).ToArray();
            var patterns = new C3PatternLibrary(C3GeneratorStage.For(gameRoot));
            files = new C3GeneratorFileReader(gameRoot);
            // Each deposit look is cut by its patterns (the gameplay data's
            // deposits): desert maps stand the desert looks, whose variants
            // turn the model by other than quarter turns.
            foreach ((string model, string name) in scenery.DepositModels
                .SelectMany(deposit => deposit.Patterns.Select(pattern => (deposit.Model, pattern))))
            {
                C3Pattern pattern = patterns.Load(name);
                C3ResourceDepositKind kind = scenery.DepositKind(model);
                C3PatternObject deposit = pattern.Objects.Single(item => scenery.DepositKind(item.BaseName) == kind);
                float centerX = pattern.ObjectsOffset ? pattern.OffsetX :
                    Mathf.Floor(pattern.OffsetX - (pattern.Width - 1) / 2) + (pattern.Width - 1) * 0.5f;
                float centerZ = pattern.ObjectsOffset ? pattern.OffsetZ :
                    Mathf.Floor(pattern.OffsetZ - (pattern.Height - 1) / 2) + (pattern.Height - 1) * 0.5f;
                if (!footprints.TryGetValue(model, out var variants)) footprints.Add(model, variants = new());
                variants.Add((pattern, name, new RigidTransform(
                    quaternion.RotateY(-math.atan2(deposit.Up.X, deposit.Up.Z)),
                    new float3(centerX + deposit.Position.X * pattern.ObjectsScale, 0,
                        -(centerZ + deposit.Position.Z * pattern.ObjectsScale))),
                    pattern.Binary.TileRecords.SelectMany(record => record.Take(4)).First(tile => transparent[tile])));
            }
        }

        // A tile past the map palette's end, which a cell of another season
        // may name, shows that palette's default: never a hole.
        private bool Transparent(byte tile) => tile < transparent.Length && transparent[tile];

        // Desert patterns cut with their own transparent tile; a summer one
        // under desert ground opens holes past the model.
        internal byte Hole(string model) => footprints[model][0].Hole;

        // The generator keeps a pattern's grid axis-aligned, so the variant
        // that placed a deposit turns its model like the deposit, modulo
        // quarter turns. Others fall back to the first variant.
        private (C3Pattern Pattern, string Name, RigidTransform Pose, byte Hole) Variant(string model, quaternion rotation)
        {
            foreach (var variant in footprints[model])
            {
                float3 grid = math.rotate(math.mul(rotation, math.inverse(variant.Pose.rot)), math.forward());
                float turn = math.degrees(math.atan2(grid.x, grid.z));
                if (math.abs(turn - 90f * math.round(turn / 90f)) < 1f) return variant;
            }
            return footprints[model][0];
        }

        internal (float2 Position, float Yaw) Align(string model, float2 position, float yaw)
        {
            yaw = math.floor(yaw / 90f + 0.5f) * 90f;
            RigidTransform original = footprints[model][0].Pose;
            quaternion turn = math.mul(quaternion.RotateY(math.radians(yaw)), math.inverse(original.rot));
            float2 pivot = math.rotate(turn, original.pos).xz;
            return (math.floor(position - pivot + 0.5f) + pivot, yaw);
        }

        internal int[] Corners(string model, in RigidTransform pose, int width, int height)
        {
            (C3Pattern pattern, string name, RigidTransform original, _) = Variant(model, pose.rot);
            RigidTransform toWorld = math.mul(pose, math.inverse(original));
            RigidTransform toPattern = math.inverse(toWorld);
            int columns = pattern.Width - 1, rows = pattern.Height - 1;
            int left = -(columns / 2), top = -(rows / 2);
            // The generator's own stamp, edge copies included. Its diagonal
            // copy depends on the placement's x - z (the original's), only between -8
            // and -1, so a shifted placement on a small grid stamps the same.
            int shift = math.clamp((int)math.round(toWorld.pos.x + toWorld.pos.z), -9, 0);
            var tiles = new int[Around * 2, Around * 2, 4];
            if (files.TryLoadPattern(name, out GeneratorPattern? stamped) && stamped.TilesStand)
                C3GeneratorKernels.StampTiles(stamped, shift, 0, tiles, Around * 2, Around * 2);
            float2 low = new(float.PositiveInfinity), high = new(float.NegativeInfinity);
            for (int x = 0; x <= 1; x++)
                for (int y = 0; y <= 1; y++)
                {
                    float2 at = math.transform(toWorld, new float3(left + x * columns, 0, -top - y * rows)).xz;
                    low = math.min(low, at);
                    high = math.max(high, at);
                }
            int minX = math.max(0, (int)math.floor(low.x + width * 0.5f));
            int maxX = math.min(width - 1, (int)math.floor(high.x + width * 0.5f));
            int minY = math.max(0, (int)math.floor(height * 0.5f - high.y));
            int maxY = math.min(height - 1, (int)math.floor(height * 0.5f - low.y));
            var corners = new List<int>();
            for (int x = minX; x <= maxX; x++)
                for (int y = minY; y <= maxY; y++)
                {
                    float3 center = math.transform(toPattern, new float3(x + 0.5f - width * 0.5f, 0, height * 0.5f - y - 0.5f));
                    int px = (int)math.floor(center.x) - left, py = (int)math.floor(-center.z) - top;
                    if ((uint)px >= columns || (uint)py >= rows || pattern.Binary.Mask[py][px]) continue;
                    for (int corner = 0; corner < 4; corner++)
                    {
                        // The alpha atlas reflects X inside each cell. Rotate
                        // physical corners, then recover the atlas corner order.
                        float3 at = math.transform(toPattern, new float3(
                            x + 1 - corner / 2 - width * 0.5f, 0, height * 0.5f - y - corner % 2));
                        int sourceCorner = (at.x >= left + px + 0.5f ? 0 : 2) + (-at.z >= top + py + 0.5f ? 1 : 0);
                        if (transparent[tiles[Around + top + py, Around + shift + left + px, sourceCorner]]) corners.Add((x * height + y) * 4 + corner);
                    }
                }
            return corners.ToArray();
        }

        // Original maps have already replaced the ground with alphanull. That
        // lost texture comes from the nearest opaque terrain; new cutouts never
        // overwrite it. Heights and navigation are independent of the cutout.
        internal void RestoreGround(int width, int height, Func<int, int, C3TerrainCell> read,
            Action<int, int, C3TerrainCell> write, IReadOnlyList<C3MapObjectRecord> objects)
        {
            var replacements = new Dictionary<int, C3TerrainCell>();
            foreach (C3MapObjectRecord item in objects)
            {
                string model = item.BaseName.ToLowerInvariant();
                if (item.RaceName != "env" || Scenery.DepositKind(model) == 0) continue;
                var pose = new RigidTransform(quaternion.RotateY(-math.atan2(item.Orientation.x, item.Orientation.y)),
                    new float3(item.Position.x, item.Position.y, -item.Position.z));
                foreach (int corner in Corners(model, pose, width, height))
                {
                    int index = corner / 4, x = index / height, y = index % height;
                    C3TerrainCell cell = read(x, y);
                    byte Fill(byte material) => Transparent(material) ? Nearest(x, y) : material;
                    replacements[index] = C3TerrainCell.Create(Fill(cell.Material0), Fill(cell.Material1),
                        Fill(cell.Material2), Fill(cell.Material3), cell.Variant, cell.Season);
                }
            }
            foreach ((int index, C3TerrainCell cell) in replacements) write(index / height, index % height, cell);

            byte Nearest(int x, int y)
            {
                for (int distance = 0; distance < Math.Max(width, height); distance++)
                    for (int dx = -distance; dx <= distance; dx++)
                        for (int dy = -distance; dy <= distance; dy++)
                        {
                            if (Math.Abs(dx) != distance && Math.Abs(dy) != distance) continue;
                            int cx = x + dx, cy = y + dy;
                            if ((uint)cx >= width || (uint)cy >= height) continue;
                            C3TerrainCell cell = read(cx, cy);
                            foreach (byte candidate in new[] { cell.Material0, cell.Material1, cell.Material2, cell.Material3 })
                                if (!Transparent(candidate)) return candidate;
                        }
                throw new InvalidDataException("The map has no ground texture outside its deposit holes.");
            }
        }

        internal WorldTerrainBlueprint RestoreGround(WorldTerrainBlueprint terrain, IReadOnlyList<C3MapObjectRecord> objects)
        {
            var cells = new WorldTerrainCell[terrain.Width * terrain.Height];
            var heights = new float[(terrain.Width + 1) * (terrain.Height + 1)];
            var tags = new int[terrain.NavigationWidth * terrain.NavigationHeight];
            for (int x = 0; x <= terrain.Width; x++)
                for (int y = 0; y <= terrain.Height; y++) heights[x * (terrain.Height + 1) + y] = terrain.GetHeight(x, y);
            for (int x = 0; x < terrain.Width; x++)
                for (int y = 0; y < terrain.Height; y++) cells[x * terrain.Height + y] = terrain.GetCell(x, y);
            for (int y = 0; y < terrain.NavigationHeight; y++)
                for (int x = 0; x < terrain.NavigationWidth; x++) tags[y * terrain.NavigationWidth + x] = terrain.GetNavigationTag(x, y);
            RestoreGround(terrain.Width, terrain.Height, (x, y) =>
            {
                WorldTerrainCell cell = terrain.GetCell(x, y);
                return cell.Terrain();
            }, (x, y, cell) => cells[x * terrain.Height + y] = new WorldTerrainCell(
                cell.Material0, cell.Material1, cell.Material2, cell.Material3, cell.Variant, cell.Season), objects);
            return new WorldTerrainBlueprint(terrain.Width, terrain.Height, heights, cells, terrain.NavigationWidth,
                terrain.NavigationHeight, terrain.NavigationCellSize, terrain.NavigationRowDirection, tags, terrain.WaterFields,
                terrain.WaterSurfaceOffset);
        }

    }
}
