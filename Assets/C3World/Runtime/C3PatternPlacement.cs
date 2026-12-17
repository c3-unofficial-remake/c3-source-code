// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3MapGenerator;
using C3Navigation;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // The editor's placement of the original's generator patterns
    // (pattern.lib): the generator's own stamps of heights, tiles and
    // collision on the server's terrain, and the pattern's objects as
    // scenery. A placement is the generator's: a whole vertex in the
    // original's coordinates (Unity's x, -z).
    internal static class C3PatternPlacement
    {
        [C3Runtime.C3ProcessShared("the generator's files by game root, which they are read from")]
        private static readonly Dictionary<string, C3GeneratorFileReader> files = new();

        [C3Runtime.C3ProcessShared("the deposits' cutouts by game root and palette, which they are read from")]
        private static readonly Dictionary<(string Root, bool Snow), C3Terrain.C3DepositTerrain> cutouts = new();

        internal static C3GeneratorFileReader Files(string gameRoot)
        {
            lock (files)
            {
                if (!files.TryGetValue(gameRoot, out C3GeneratorFileReader? reader))
                    files.Add(gameRoot, reader = new C3GeneratorFileReader(gameRoot));
                return reader;
            }
        }

        // The deposits' cutouts on ground showing snow or not.
        private static C3Terrain.C3DepositTerrain Cutouts(string gameRoot, bool snow, C3Gameplay.C3Scenery scenery)
        {
            lock (cutouts)
            {
                if (!cutouts.TryGetValue((gameRoot, snow), out C3Terrain.C3DepositTerrain? shapes))
                    cutouts.Add((gameRoot, snow), shapes = new C3Terrain.C3DepositTerrain(
                        C3Assets.C3AssetSet.ForGameRoot(gameRoot),
                        snow ? C3Terrain.C3TerrainSeason.Winter : C3Terrain.C3TerrainSeason.Summer, scenery));
                return shapes;
            }
        }

        // The editor fills beds from the lake groups so a placement can
        // meet the water already on the map.
        internal static bool Lake(string gameRoot, GeneratorPattern pattern) =>
            Groups(gameRoot).Any(group => group.Group.Contains("lake") &&
                group.Patterns.Contains(pattern.Name, StringComparer.OrdinalIgnoreCase));

        // How far over a lake's level its shore's tiles reach (Terrain).
        private const float ShoreRim = 0.5f;

        // A lake's bed (C3TerrainEditAuthority.LakeCells): its footprint as
        // terrain cells (rows from the south) on a map this large.
        internal static HashSet<int2> Bed(GeneratorPattern pattern, int2 placement, int2 extent) =>
            new(Footprint(pattern, placement).Select(cell => new int2(cell.x + extent.x / 2, extent.y / 2 - cell.y - 1))
                .Where(cell => math.all(cell >= 0 & cell < extent)));

        // The generator's groups in its configuration's order, each with its
        // patterns. The configuration names some patterns otherwise than the
        // library does (n_desert_frt_big1 for desert_frt_big1, k_pump_1 for
        // k_pump_01, desert_plt1 for desert_plt_1, k_plain_mid_12a for
        // k_plain_mid_12): the original's generator finds none of them, the
        // editor finds the library's; one with no pattern at all is left out.
        internal static IReadOnlyList<(string Group, string[] Patterns)> Groups(string gameRoot)
        {
            C3GeneratorFileReader reader = Files(gameRoot);
            var groups = new List<(string, string[])>();
            foreach ((string name, string[] choices) in reader.Groups())
            {
                string[] patterns = choices.Select(choice => Spelled(reader, choice)).OfType<string>().Distinct().ToArray();
                if (patterns.Length != 0) groups.Add((name, patterns));
            }
            return groups;
        }

        private static string? Spelled(C3GeneratorFileReader reader, string name)
        {
            string unprefixed = name.StartsWith("n_", StringComparison.Ordinal) ? name[2..] : name;
            var digits = System.Text.RegularExpressions.Regex.Match(unprefixed, @"^(.*?)_?(\d+)([a-z]?)$");
            var spellings = new List<string> { name, unprefixed };
            if (digits.Success)
            {
                string stem = digits.Groups[1].Value, number = digits.Groups[2].Value;
                spellings.Add(stem + "_" + number);
                spellings.Add(stem + "_" + number.PadLeft(2, '0'));
                spellings.Add(stem + number);
            }
            return spellings.FirstOrDefault(reader.HasPattern);
        }

        // The pattern's objects where the generator stands them for a
        // placement there (C3GeneratorKernels.StampObjects),
        // as scenery in Unity's coordinates; scale and height are the
        // object's own. Snowy ground has none of what winter drops
        // (C3Scenery), as the generator takes them (the base game's generate.luau). shown: the season the
        // map shows (C3Terrain.C3Heightmap.Shown).
        internal static List<C3EditedObject> Objects(GeneratorPattern pattern, float2 placement, C3CellSeason shown,
            C3Gameplay.C3Scenery scenery)
        {
            var placed = new List<C3EditedObject>();
            if (!pattern.GameObjectsStand) return placed;
            float centerX = placement.x + pattern.OffsetX, centerZ = placement.y + pattern.OffsetZ;
            int left = (int)Math.Floor(centerX - (pattern.Width - 1) / 2);
            int top = (int)Math.Floor(centerZ - (pattern.Height - 1) / 2);
            float objectX = pattern.ObjectsOffset ? centerX : (left + left + pattern.Width - 1) * .5f;
            float objectZ = pattern.ObjectsOffset ? centerZ : (top + top + pattern.Height - 1) * .5f;
            foreach (GeneratorPatternObject source in pattern.Objects)
            {
                string race = source.Race.Trim();
                if (source.Basename.Trim().Length == 0 || race.Length != 0 && !race.Equals("env", StringComparison.OrdinalIgnoreCase) ||
                    shown == C3CellSeason.Winter && scenery.WinterDrops(source.Basename))
                    continue;
                float x = objectX + source.Position.X * pattern.ObjectsScale;
                float z = objectZ + source.Position.Z * pattern.ObjectsScale;
                placed.Add(new C3EditedObject(default, string.Empty, source.Basename.Trim().ToLowerInvariant(), new float2(x, -z),
                    math.degrees(-math.atan2(source.Up.X, source.Up.Z))));
            }
            return placed;
        }

        // The cells a placement there covers, by the pattern's mask (not its
        // bounding box), in the original's coordinates (Unity's x, -z).
        internal static HashSet<int2> Footprint(GeneratorPattern pattern, int2 placement)
        {
            var cells = new HashSet<int2>();
            int2 corner = placement - new int2((pattern.Width - 1) / 2, (pattern.Height - 1) / 2);
            for (int z = 0; z < pattern.Height - 1; z++)
                for (int x = 0; x < pattern.Width - 1; x++)
                    if (!pattern.Mask[z, x]) cells.Add(corner + new int2(x, z));
            return cells;
        }

        // The regions a placement there sets, as the generator stamps the
        // pattern on its map: heights with their edge smoothing and tiles
        // with their edge blending in one, the collision's navigation tags
        // in another (C3TerrainEditAuthority.Set takes tags only without
        // heights). Only what changes; none when nothing does. A desert
        // map's tiles are the desert's (C3GeneratorFileReader.InSeason).
        internal static List<C3TerrainPatch> Terrain(EntityManager entities, WorldTerrainBlueprint blueprint,
            GeneratorPattern pattern, int2 placement, ulong tick, string gameRoot, C3CellSeason shown)
        {
            C3GeneratorFileReader files = Files(gameRoot);
            entities.CompleteAllTrackedJobs();
            using EntityQuery terrainQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            using EntityQuery mapQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            C3CombatTerrain terrain = terrainQuery.GetSingleton<C3CombatTerrain>();
            C3NavigationMap navigation = mapQuery.GetSingleton<C3NavigationMap>();
            ref C3CombatTerrainBlob ground = ref terrain.Blob.Value;
            ref C3NavigationMapBlob map = ref navigation.Blob.Value;
            int mapWidth = ground.Width, mapHeight = ground.Height;
            var regions = new List<C3TerrainPatch>();
            // The generator reads the ground at the placement: it stands on the map.
            if (math.any(math.abs(placement) >= new int2(mapWidth, mapHeight) / 2)) return regions;

            // The generator stamps on a window of the map: the pattern and the
            // reach of its edge smoothing and edge blending around it, its
            // grids indexed as the generator indexes the whole map's (rows
            // from the north, C3GeneratorKernels). Where the
            // window meets the map's edge it is the map's edge.
            int reach = 2 + (pattern.HeightFieldSmooth
                ? math.abs(pattern.HeightFieldSmoothRadius - pattern.HeightFieldSmoothOffset) + pattern.HeightFieldSmoothRadius : 0);
            int2 corner = placement - new int2((pattern.Width - 1) / 2, (pattern.Height - 1) / 2) + new int2(mapWidth, mapHeight) / 2;
            int2 first = math.max(corner - reach, 0);
            int2 last = math.min(corner + new int2(pattern.Width, pattern.Height) - 1 + reach, new int2(mapWidth, mapHeight));
            int width = last.x - first.x, height = last.y - first.y;
            // The placement as it stands in the window.
            var at = new GeneratorPlacement(pattern.Name, placement.x + mapWidth / 2 - first.x - width / 2,
                placement.y + mapHeight / 2 - first.y - height / 2);
            var heights = new float[height + 1, width + 1];
            for (int x = 0; x <= width; x++)
                for (int y = 0; y <= height; y++)
                    heights[y, x] = ground.Heights[(first.x + x) * (mapHeight + 1) + mapHeight - first.y - y];
            var before = (float[,])heights.Clone();
            C3GeneratorKernels.StampHeights(pattern, at.X, at.Z, C3GeneratorKernels.Flat(heights), width, height);
            if (pattern.HeightFieldSmooth)
                C3GeneratorKernels.SmoothEdges(pattern, at.X, at.Z, C3GeneratorKernels.Flat(heights), width, height,
                    new Dictionary<(int, int), float>());
            // The server's materials once painted, else the blueprint's.
            WorldTerrainCell[]? edited = C3TerrainEdits.Existing(entities)?.Materials;
            WorldTerrainCell Material(int x, int y) => edited?[x * mapHeight + y] ?? blueprint.GetCell(x, y);
            var materials = new WorldTerrainCell[width * height];
            var tiles = new int[height, width, 4];
            for (int x = 0; x < width; x++)
                for (int y = 0; y < height; y++)
                {
                    WorldTerrainCell cell = materials[x * height + y] = Material(first.x + x, first.y + y);
                    (tiles[y, x, 0], tiles[y, x, 1], tiles[y, x, 2], tiles[y, x, 3]) =
                        (cell.Material0, cell.Material1, cell.Material2, cell.Material3);
                }
            if (pattern.TilesStand)
                C3GeneratorKernels.StampTiles(files.InSeason(pattern, at.X, at.Z, C3GeneratorKernels.Flat(heights), width, height, shown == C3CellSeason.Desert),
                    at.X, at.Z, tiles, width, height);
            // A lake's tiles stand only on its shore: the cells whose new
            // ground lies under its level (C3TerrainEditAuthority.LakeCells)
            // plus ShoreRim at some corner. The original's generator stamps no
            // lake's tiles (only its ground patterns'); past the shore the
            // ground stays as it was, so the template's stepped outline never shows.
            if (pattern.TilesStand && Lake(gameRoot, pattern))
            {
                float Height(int2 vertex)
                {
                    int x = vertex.x - first.x, y = mapHeight - first.y - vertex.y;
                    return x >= 0 && x <= width && y >= 0 && y <= height ? heights[y, x]
                        : terrain.Blob.Value.Heights[math.clamp(vertex.x, 0, mapWidth) * (mapHeight + 1) + math.clamp(vertex.y, 0, mapHeight)];
                }
                float level = C3TerrainEditAuthority.LakeCells(Bed(pattern, placement, new int2(mapWidth, mapHeight)),
                    C3CombatMath.TerrainHeight(ref ground, new float2(placement.x, -placement.y)), Height).Level;
                for (int x = 0; x < width; x++)
                    for (int y = 0; y < height; y++)
                    {
                        if (math.min(math.min(heights[y, x], heights[y, x + 1]), math.min(heights[y + 1, x], heights[y + 1, x + 1])) <
                            level + ShoreRim) continue;
                        WorldTerrainCell cell = materials[x * height + y];
                        (tiles[y, x, 0], tiles[y, x, 1], tiles[y, x, 2], tiles[y, x, 3]) =
                            (cell.Material0, cell.Material1, cell.Material2, cell.Material3);
                    }
            }
            // A deposit cuts its own ground wherever it stands (C3DepositTerrainSystem):
            // the cut the pattern paints under it goes back to ground, so the
            // cutout moves, goes and comes back with the deposit.
            var deposits = new List<C3Objects.C3MapObjectRecord>();
            C3Gameplay.C3Scenery scenery = C3WorldCatalogAccess.Get(entities).Construction.Scenery;
            foreach (C3EditedObject item in Objects(pattern, placement, shown, scenery))
            {
                if (scenery.DepositKind(item.Sid) == 0) continue;
                float yaw = math.radians(item.Yaw);
                deposits.Add(C3Objects.C3MapObjectRecord.Create(deposits.Count,
                    new UnityEngine.Vector3(item.Position.x, 0f, -item.Position.y), UnityEngine.Vector3.one,
                    new UnityEngine.Vector2(-math.sin(yaw), math.cos(yaw)), true, string.Empty, item.Sid, "env", string.Empty, false));
            }
            bool Inside(int x, int y) => x >= first.x && x < last.x && y >= first.y && y < last.y;
            if (deposits.Count != 0)
                Cutouts(gameRoot, shown == C3CellSeason.Winter, scenery).RestoreGround(mapWidth, mapHeight, (x, y) =>
                    {
                        if (!Inside(x, y))
                        {
                            WorldTerrainCell outside = Material(x, y);
                            return C3Terrain.C3TerrainCell.Create(outside.Material0, outside.Material1, outside.Material2, outside.Material3, 0);
                        }
                        x -= first.x;
                        y -= first.y;
                        return C3Terrain.C3TerrainCell.Create((byte)tiles[y, x, 0], (byte)tiles[y, x, 1], (byte)tiles[y, x, 2],
                            (byte)tiles[y, x, 3], 0);
                    },
                    (x, y, cell) =>
                    {
                        if (Inside(x, y))
                            (tiles[y - first.y, x - first.x, 0], tiles[y - first.y, x - first.x, 1], tiles[y - first.y, x - first.x, 2],
                                tiles[y - first.y, x - first.x, 3]) = (cell.Material0, cell.Material1, cell.Material2, cell.Material3);
                    }, deposits);

            (int2 Low, int2 High)? raised = Changed(height + 1, width + 1, (row, column) => heights[row, column] != before[row, column]);
            (int2 Low, int2 High)? painted = Changed(height, width, (row, column) =>
            {
                WorldTerrainCell cell = materials[column * height + row];
                return tiles[row, column, 0] != cell.Material0 || tiles[row, column, 1] != cell.Material1 ||
                    tiles[row, column, 2] != cell.Material2 || tiles[row, column, 3] != cell.Material3;
            });

            if (raised != null || painted != null)
            {
                int2 vertex = default, vertices = default, cell = default, cells = default;
                float[] next = Array.Empty<float>();
                WorldTerrainCell[] paint = Array.Empty<WorldTerrainCell>();
                if (raised is { } heightRows)
                {
                    // Vertex z counts from the south.
                    vertex = new int2(first.x + heightRows.Low.x, mapHeight - first.y - heightRows.High.y);
                    vertices = heightRows.High - heightRows.Low + 1;
                    next = new float[vertices.x * vertices.y];
                    for (int x = 0; x < vertices.x; x++)
                        for (int z = 0; z < vertices.y; z++)
                            next[x * vertices.y + z] = heights[heightRows.High.y - z, heightRows.Low.x + x];
                }
                if (painted is { } tileRows)
                {
                    cell = first + tileRows.Low;
                    cells = tileRows.High - tileRows.Low + 1;
                    paint = new WorldTerrainCell[cells.x * cells.y];
                    for (int x = 0; x < cells.x; x++)
                        for (int y = 0; y < cells.y; y++)
                        {
                            int column = tileRows.Low.x + x, row = tileRows.Low.y + y;
                            WorldTerrainCell under = materials[column * height + row];
                            paint[x * cells.y + y] = new WorldTerrainCell((byte)tiles[row, column, 0], (byte)tiles[row, column, 1],
                                (byte)tiles[row, column, 2], (byte)tiles[row, column, 3], under.Variant, under.Season);
                        }
                }
                regions.Add(new C3TerrainPatch(tick, vertex, vertices, next, Array.Empty<int>(), Array.Empty<int>(), cell, cells, paint));
            }

            if (pattern.CollisionStand)
            {
                // Navigation rows run from the north too, two to a cell.
                var collision = new byte[height * 2, width * 2];
                C3GeneratorKernels.StampNavigation(pattern, at.X, at.Z, C3GeneratorKernels.Flat(collision), width, height);
                var indices = new List<int>();
                var tags = new List<int>();
                for (int row = 0; row < height * 2; row++)
                    for (int column = 0; column < width * 2; column++)
                    {
                        int index = (first.y * 2 + row) * map.Width + first.x * 2 + column;
                        if (collision[row, column] == 0 || map.Tags[index] == collision[row, column]) continue;
                        indices.Add(index);
                        tags.Add(collision[row, column]);
                    }
                if (indices.Count != 0)
                    regions.Add(new C3TerrainPatch(tick, int2.zero, int2.zero, Array.Empty<float>(), indices.ToArray(), tags.ToArray()));
            }
            return regions;
        }

        // The rows and columns of what changed, as (column, row) corners.
        private static (int2 Low, int2 High)? Changed(int rows, int columns, Func<int, int, bool> changed)
        {
            int2 low = int.MaxValue, high = int.MinValue;
            for (int row = 0; row < rows; row++)
                for (int column = 0; column < columns; column++)
                    if (changed(row, column))
                    {
                        low = math.min(low, new int2(column, row));
                        high = math.max(high, new int2(column, row));
                    }
            return math.all(high >= low) ? (low, high) : null;
        }
    }
}
