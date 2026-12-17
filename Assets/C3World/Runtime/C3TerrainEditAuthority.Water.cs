// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // The editor's water brush: water stays a list of rectangles with a
    // level, as maps keep it. The brush pulls the ground down to its floor
    // (or back up), redraws the fields it reaches at terrain cell size at the
    // main level, as the generator draws them, the navigation cells their
    // water decides, with the shore band around them stamped again
    // (C3ShoreBand), and the generator's coast tiles.
    internal static partial class C3TerrainEditAuthority
    {
        // Navigation cells around the changed ones: where the shore band can
        // change (a seed's reach and its land neighbours), and where it is
        // taken back to its seeds and stamped again, far enough out that every
        // seed reaching the first is fresh and sees its neighbours.
        private const int BandReach = 4, ReadReach = 8;
        // The original's and the generator's one water level
        // (the base game's generate.luau); its surface draws at the waterline.
        internal const float MainLevel = C3Ship.SeaLevel;
        // Dry land comes back this far over the level; a water stroke's bowl
        // rises to this far over the waterline at its rim.
        private const float Land = 0.75f, Rim = 0.5f;
        // The generator's coast tiles are laid this many vertices around the brush.
        private const int ShoreReach = 2;
        [C3Runtime.C3ProcessShared("content-keyed by game root")]
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> CoastTiles = new();

        // The generator's water and coast (C3GeneratorCoastRow): its rule is
        // the installation's.
        private static C3MapGenerator.IO.C3GeneratorCoastRow Coast(string gameRoot) =>
            C3MapGenerator.IO.C3GeneratorStage.For(gameRoot).Library.Coast;

        // The generator's water rule: ground under a field up to this far
        // above the main level is water.
        private static float ShallowDepth(C3Runtime.C3GameInstallation? install) => (float)(Coast((install ??
            throw new System.InvalidOperationException("The water rule is the server's installation's.")).ResolveGameRoot()).WaterHeight - MainLevel);

        // The coast tile of each sector, by its number in the installation's tiles.
        private static byte[] CoastTilesOf(string gameRoot) => CoastTiles.GetOrAdd(gameRoot, root =>
        {
            var tiles = new C3MapGenerator.IO.C3TileSmoother(root);
            return Coast(root).Tiles.Select(name => (byte)tiles.Index(name)).ToArray();
        });

        // The server's water once the editor changed it; until then the blueprint's.
        internal static IReadOnlyList<WorldWaterField> Water(EntityManager entities, WorldTerrainBlueprint blueprint) =>
            C3TerrainEdits.Existing(entities)?.Water ?? blueprint.WaterFields;

        private static void SetWater(EntityManager entities, WorldWaterField[] fields)
        {
            C3TerrainEdits.Of(entities).Water = fields;
            C3CombatTerrainWaterBuilder.Replace(entities, fields);
        }

        // The coast tiles again on the vertices within the brush and ShoreReach
        // around it: one under water, below the shore height, takes its
        // sector's coast tile by the way its ground falls, as the generator
        // lays them. Null where none changes. The coast is the installation's.
        private static C3TerrainPatch? Shores(EntityManager entities, WorldTerrainBlueprint blueprint, in C3TerrainBrush brush,
            C3Runtime.C3GameInstallation? install)
        {
            string gameRoot = (install ?? throw new System.InvalidOperationException(
                "The water brush lays coast tiles from the server's installation.")).ResolveGameRoot();
            float shoreHeight = (float)Coast(gameRoot).ShoreHeight;
            byte[]? coastTiles = null;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            ref C3CombatTerrainBlob terrain = ref query.GetSingleton<C3CombatTerrain>().Blob.Value;
            int width = terrain.Width, height = terrain.Height;
            float2 half = new float2(width, height) * 0.5f;
            int2 low = math.max((int2)math.floor(brush.Center + half - brush.Radius) - ShoreReach, 1);
            int2 high = math.min((int2)math.ceil(brush.Center + half + brush.Radius) + ShoreReach, new int2(width, height) - 1);
            if (math.any(high < low)) return null;
            WorldTerrainCell[] materials = Materials(entities, blueprint);
            int2 cell = math.max(new int2(low.x - 1, height - high.y - 1), 0);
            int2 size = math.min(new int2(high.x, height - low.y), new int2(width - 1, height - 1)) - cell + 1;
            var after = new WorldTerrainCell[size.x * size.y];
            for (int x = 0; x < size.x; x++)
                for (int y = 0; y < size.y; y++)
                    after[x * size.y + y] = materials[(cell.x + x) * height + cell.y + y];
            bool painted = false;
            for (int x = low.x; x <= high.x; x++)
                for (int z = low.y; z <= high.y; z++)
                {
                    float2 fall = new(Height(ref terrain, x - 1, z) - Height(ref terrain, x + 1, z),
                        Height(ref terrain, x, z + 1) - Height(ref terrain, x, z - 1));
                    if (Height(ref terrain, x, z) >= shoreHeight || math.length(fall) <= 0.01f) continue;
                    // The generator's water mask is the cell this vertex is the top-left corner of.
                    C3CombatMath.TryWaterHeight(ref terrain, new float2(x + 0.5f, z - 0.5f) - half, out float level);
                    if (float.IsNegativeInfinity(level)) continue;
                    float water = math.degrees(math.atan2(fall.y, fall.x)) + 180f;
                    coastTiles ??= CoastTilesOf(gameRoot);
                    int sector = 7;
                    for (int at = 0; at < 7; at++)
                        if (water >= at * 45f - 22.5f && water < (at + 1) * 45f - 22.5f) { sector = at; break; }
                    byte material = coastTiles[sector];
                    int row = height - z;
                    painted |= Corner(after, cell, size, x, row, 0, material);
                    painted |= Corner(after, cell, size, x, row - 1, 1, material);
                    painted |= Corner(after, cell, size, x - 1, row, 2, material);
                    painted |= Corner(after, cell, size, x - 1, row - 1, 3, material);
                }
            return painted ? new C3TerrainPatch(0, low, int2.zero, System.Array.Empty<float>(), System.Array.Empty<int>(),
                System.Array.Empty<int>(), cell, size, after) : null;
        }

        // Two steps as one: the first's heights or the second's, the second's
        // water and materials, else the first's, the later tags and the
        // earlier ones they replaced.
        private static (C3TerrainPatch, C3TerrainPatch)? Merge((C3TerrainPatch Patch, C3TerrainPatch Before)? first,
            (C3TerrainPatch Patch, C3TerrainPatch Before)? second)
        {
            if (first is not { } a || second is not { } b) return first ?? second;
            var heights = a.Patch.Heights.Length != 0 ? a : b;
            var painted = b.Patch.Materials.Length != 0 ? b : a;
            (int[] cells, int[] tags) = Tags((a.Patch.Cells, a.Patch.Tags), (b.Patch.Cells, b.Patch.Tags));
            (int[] oldCells, int[] oldTags) = Tags((b.Before.Cells, b.Before.Tags), (a.Before.Cells, a.Before.Tags));
            return (new C3TerrainPatch(heights.Patch.Tick, heights.Patch.Vertex, heights.Patch.Vertices, heights.Patch.Heights,
                    cells, tags, painted.Patch.Cell, painted.Patch.Painted, painted.Patch.Materials, b.Patch.Water ?? a.Patch.Water),
                new C3TerrainPatch(heights.Patch.Tick, heights.Patch.Vertex, heights.Patch.Vertices, heights.Before.Heights,
                    oldCells, oldTags, painted.Before.Cell, painted.Before.Painted, painted.Before.Materials,
                    b.Patch.Water != null ? b.Before.Water : a.Before.Water));
        }

        // Two lists of cells and tags in one, the second's tag where both have a cell.
        private static (int[] Cells, int[] Tags) Tags((int[] Cells, int[] Tags) first, (int[] Cells, int[] Tags) second)
        {
            var tags = new SortedDictionary<int, int>();
            for (int index = 0; index < first.Cells.Length; index++) tags[first.Cells[index]] = first.Tags[index];
            for (int index = 0; index < second.Cells.Length; index++) tags[second.Cells[index]] = second.Tags[index];
            return (tags.Keys.ToArray(), tags.Values.ToArray());
        }

        // A lake pattern's water (C3PatternPlacement.Lake): its cells flooded
        // at its level (LakeCells), and the cells. Null where nothing changes.
        internal static (C3TerrainPatch? Patch, List<int2> Cells) Lake(EntityManager entities, WorldTerrainBlueprint blueprint,
            HashSet<int2> bed, float ground, C3Runtime.C3GameInstallation? install)
        {
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            BlobAssetReference<C3CombatTerrainBlob> blob = query.GetSingleton<C3CombatTerrain>().Blob;
            (List<int2> cells, float level) = LakeCells(bed, ground, vertex => Height(ref blob.Value, vertex.x, vertex.y));
            if (cells.Count == 0) return (null, cells);
            int2 low = cells.Aggregate(math.min), high = cells.Aggregate(math.max);
            float2 center = (float2)(low + high + 1) * 0.5f - new float2(blob.Value.Width, blob.Value.Height) * 0.5f;
            float radius = 0.5f * math.length((float2)(high - low + 1)) + 1f;
            return (Flood(entities, blueprint, ref blob.Value, new C3TerrainBrush(C3TerrainBrushMode.Water, center, radius, 0f, level),
                install, new HashSet<int2>(cells), level), cells);
        }

        // The terrain cells (rows from the south) a lake pattern floods, and
        // the level its water holds; its ghost asks with the ground it would
        // set (C3PatternTerrainGhost). Its bed is the cells its mask covers.
        // The original's lakes are authored for ground at 0, where the
        // generator's sea at the main level fills them, and a pattern stamps
        // its heights over the ground under its placement
        // (C3GeneratorKernels.StampHeights): so a lake holds
        // the main level over that ground, never above its bed's lowest rim,
        // where it would spill. The bed's cells with a corner under that level
        // take it; the water's surface then meets the ground where it crosses.
        internal static (List<int2> Cells, float Level) LakeCells(HashSet<int2> bed, float ground, System.Func<int2, float> height)
        {
            float level = ground + MainLevel;
            foreach (int2 cell in bed)
                for (int corner = 0; corner < 4; corner++)
                {
                    int2 vertex = cell + new int2(corner & 1, corner >> 1);
                    bool rim = !bed.Contains(vertex) || !bed.Contains(vertex - new int2(1, 0)) || !bed.Contains(vertex - new int2(0, 1)) ||
                        !bed.Contains(vertex - 1);
                    if (rim) level = math.min(level, height(vertex));
                }
            var cells = bed.Where(cell => math.min(math.min(height(cell), height(cell + new int2(1, 0))),
                math.min(height(cell + new int2(0, 1)), height(cell + 1))) < level).ToList();
            return (cells, level);
        }

        // A water step: the terrain cells whose centres the brush covers
        // flooded to the surface (the main level, or a lake's), or dried where
        // no water shows over their ground; only these cells, when given. Null
        // where nothing changes.
        private static C3TerrainPatch? Flood(EntityManager entities, WorldTerrainBlueprint blueprint,
            ref C3CombatTerrainBlob heights, in C3TerrainBrush brush, C3Runtime.C3GameInstallation? install,
            HashSet<int2>? only = null, float surface = MainLevel)
        {
            int2 extent = new(heights.Width, heights.Height);
            float2 half = (float2)extent * 0.5f;
            int2 low = math.max((int2)math.floor(brush.Center + half - brush.Radius), 0);
            int2 high = math.min((int2)math.ceil(brush.Center + half + brush.Radius), extent - 1);
            if (math.any(high < low)) return null;
            bool flood = brush.Mode == C3TerrainBrushMode.Water;
            var kept = new List<WorldWaterField>();
            Dictionary<int2, float> cells = Wet(Water(entities, blueprint), low, high, extent, kept);
            // Every cell under the brush: its ground moved too, so its tag is decided again.
            var touched = new List<int2>();
            bool changed = false;
            for (int x = low.x; x <= high.x; x++)
                for (int y = low.y; y <= high.y; y++)
                {
                    var cell = new int2(x, y);
                    if (math.distance((float2)cell + 0.5f - half, brush.Center) > brush.Radius ||
                        only != null && !only.Contains(cell)) continue;
                    touched.Add(cell);
                    bool wet = cells.TryGetValue(cell, out float level);
                    if (flood ? wet && level == surface : !wet || Lowest(ref heights, cell) < C3Ship.Waterline) continue;
                    if (flood) cells[cell] = surface;
                    else cells.Remove(cell);
                    changed = true;
                }
            if (touched.Count == 0) return null;
            kept.AddRange(Rectangles(cells, half));
            (int[] navigation, int[] tags) = WaterTags(entities, ref heights, touched, cells, half, install);
            if (!changed && navigation.Length == 0) return null;
            return new C3TerrainPatch(0, int2.zero, int2.zero, System.Array.Empty<float>(), navigation, tags,
                water: kept.ToArray());
        }

        // The cells (data coordinates) of the fields reaching cells low..high,
        // with their levels; the others stay whole, in kept.
        private static Dictionary<int2, float> Wet(IReadOnlyList<WorldWaterField> fields, int2 low, int2 high, int2 extent,
            List<WorldWaterField> kept)
        {
            float2 half = (float2)extent * 0.5f;
            var cells = new Dictionary<int2, float>();
            float4 box = new(low - half, high + 1 - half);
            foreach (WorldWaterField field in fields)
            {
                float4 bounds = field.Bounds;
                if (bounds.x >= box.z || bounds.z <= box.x || bounds.y >= box.w || bounds.w <= box.y)
                {
                    kept.Add(field);
                    continue;
                }
                int2 from = math.max((int2)math.round(bounds.xy + half), 0);
                int2 to = math.min((int2)math.round(bounds.zw + half), extent);
                for (int x = from.x; x < to.x; x++)
                    for (int y = from.y; y < to.y; y++) cells[new int2(x, y)] = field.Height;
            }
            return cells;
        }

        // Bridge pieces' corridors (C3Bridge.Corridor) laid, their cells
        // tagged as it says, or taken up, their cells back at what the water and
        // ground there derive, with the shore band stamped again around them.
        // Null where no tag changes.
        internal static C3TerrainPatch? Bridge(EntityManager entities, WorldTerrainBlueprint blueprint, C3BridgeRules bridge,
            IEnumerable<C3EditedObject> pieces, bool laid, C3Runtime.C3GameInstallation? install)
        {
            using EntityQuery mapQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            using EntityQuery terrainQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            ref C3NavigationMapBlob map = ref mapQuery.GetSingleton<C3NavigationMap>().Blob.Value;
            ref C3CombatTerrainBlob heights = ref terrainQuery.GetSingleton<C3CombatTerrain>().Blob.Value;
            var corridor = new Dictionary<int, int>();
            foreach (C3EditedObject piece in pieces) C3Bridge.Corridor(ref map, bridge, piece.Sid, piece.Position, piece.Yaw, corridor);
            if (corridor.Count == 0) return null;
            int2 extent = new(heights.Width, heights.Height);
            float2 half = (float2)extent * 0.5f;
            var touched = new HashSet<int2>();
            foreach (int index in corridor.Keys)
                touched.Add((int2)math.floor(C3NavigationMapQueries.CellToWorld(ref map,
                    new C3NavigationCell(index % map.Width, index / map.Width)).xz + half));
            int2 low = touched.Aggregate((x, y) => math.min(x, y)), high = touched.Aggregate((x, y) => math.max(x, y));
            Dictionary<int2, float> cells = Wet(Water(entities, blueprint), low, high, extent, new List<WorldWaterField>());
            (int[] navigation, int[] tags) = WaterTags(entities, ref heights, touched.ToList(), cells, half, install, corridor, laid);
            return navigation.Length == 0 ? null : new C3TerrainPatch(0, int2.zero, int2.zero, System.Array.Empty<float>(),
                navigation, tags);
        }

        // Cells of one level merged into rectangles: rows of runs, each run
        // grown down while the rows below repeat it.
        private static IEnumerable<WorldWaterField> Rectangles(Dictionary<int2, float> cells, float2 half)
        {
            var taken = new HashSet<int2>();
            foreach (int2 start in cells.Keys.OrderBy(cell => cell.y).ThenBy(cell => cell.x))
            {
                if (taken.Contains(start)) continue;
                float level = cells[start];
                bool Free(int2 cell) => !taken.Contains(cell) && cells.TryGetValue(cell, out float other) && other == level;
                int width = 1;
                while (Free(start + new int2(width, 0))) width++;
                int height = 1;
                while (Enumerable.Range(0, width).All(x => Free(start + new int2(x, height)))) height++;
                for (int x = 0; x < width; x++)
                    for (int y = 0; y < height; y++) taken.Add(start + new int2(x, y));
                yield return new WorldWaterField(new float4((float2)start - half, (float2)(start + new int2(width, height)) - half),
                    level);
            }
        }

        // The navigation tags the touched cells' water decides, with the
        // shore band stamped again from the cells' base tags around them:
        // the cells whose tag changes, rising, and their tags. With a
        // corridor only its navigation cells are decided: laid, its walkway
        // takes its tags and its sides close plain land.
        private static (int[] Cells, int[] Tags) WaterTags(EntityManager entities, ref C3CombatTerrainBlob heights,
            List<int2> changed, Dictionary<int2, float> cells, float2 half, C3Runtime.C3GameInstallation? install,
            Dictionary<int, int>? corridor = null, bool laid = false)
        {
            float? shallow = null;
            using EntityQuery mapQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            ref C3NavigationMapBlob map = ref mapQuery.GetSingleton<C3NavigationMap>().Blob.Value;
            var touched = new HashSet<int2>(changed);
            float2 lowest = (float2)changed.Aggregate((x, y) => math.min(x, y)) - half, highest = (float2)changed.Aggregate((x, y) => math.max(x, y)) + 1 - half;
            lowest = math.clamp(lowest, -half + 0.01f, half - 0.01f);
            highest = math.clamp(highest, -half + 0.01f, half - 0.01f);
            C3NavigationMapQueries.TryWorldToCell(ref map, new float3(lowest.x, 0f, lowest.y), out C3NavigationCell corner);
            C3NavigationMapQueries.TryWorldToCell(ref map, new float3(highest.x, 0f, highest.y), out C3NavigationCell opposite);
            int2 a = new(corner.Column, corner.Row), b = new(opposite.Column, opposite.Row);
            int2 first = math.max(math.min(a, b) - ReadReach, 0);
            int2 last = math.min(math.max(a, b) + ReadReach, new int2(map.Width, map.Height) - 1);
            int2 size = last - first + 1;
            var tags = new int[size.x * size.y];
            for (int row = 0; row < size.y; row++)
                for (int column = 0; column < size.x; column++)
                {
                    int index = (first.y + row) * map.Width + first.x + column, tag = map.Tags[index];
                    // The band comes back from its seeds: borders turn back into what they bordered.
                    if (tag == C3NavigationTraversalProfiles.LandBorderTag) tag = 0;
                    else if (tag == C3NavigationTraversalProfiles.WaterBorderTag) tag = C3NavigationTraversalProfiles.WaterTag;
                    float3 center = C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(first.x + column, first.y + row));
                    var terrainCell = (int2)math.floor(center.xz + half);
                    if (laid && corridor!.TryGetValue(index, out int laidTag))
                    {
                        if (laidTag != C3Bridge.SideTag || tag == 0) tag = laidTag;
                    }
                    else if (corridor?.ContainsKey(index) ?? touched.Contains(terrainCell))
                    {
                        bool water = cells.TryGetValue(terrainCell, out float level) &&
                            Ground(ref heights, center.xz + half) < level + (shallow ??= ShallowDepth(install));
                        if (water) tag = C3NavigationTraversalProfiles.WaterTag;
                        else if (tag == C3NavigationTraversalProfiles.WaterTag || corridor != null &&
                                 tag is C3ShoreBand.BridgeTag or C3Bridge.RampTag or C3Bridge.SideTag)
                            tag = 0;
                    }
                    tags[row * size.x + column] = tag;
                }
            // Written back only near the change; farther out the band stays as it was.
            int[] stamped = (int[])tags.Clone();
            C3ShoreBand.Stamp(stamped, size.x, size.y);
            int2 band = math.max(math.min(a, b) - BandReach, 0) - first;
            int2 bandLast = math.min(math.max(a, b) + BandReach, new int2(map.Width, map.Height) - 1) - first;
            int2 bandSize = bandLast - band + 1;
            var derived = new int[bandSize.x * bandSize.y];
            for (int row = 0; row < bandSize.y; row++)
                for (int column = 0; column < bandSize.x; column++)
                    derived[row * bandSize.x + column] = stamped[(band.y + row) * size.x + band.x + column];
            return C3TerrainPatching.Changed(ref map, first + band, bandSize, derived);
        }

        private static float Lowest(ref C3CombatTerrainBlob terrain, int2 cell) =>
            math.min(math.min(Height(ref terrain, cell.x, cell.y), Height(ref terrain, cell.x + 1, cell.y)),
                math.min(Height(ref terrain, cell.x, cell.y + 1), Height(ref terrain, cell.x + 1, cell.y + 1)));

        // The ground's height at a point (data coordinates), between its cell's corners.
        private static float Ground(ref C3CombatTerrainBlob terrain, float2 at)
        {
            int2 corner = math.clamp((int2)math.floor(at), 0, new int2(terrain.Width - 1, terrain.Height - 1));
            float2 t = math.saturate(at - corner);
            int stride = terrain.Height + 1, at00 = corner.x * stride + corner.y;
            return math.lerp(math.lerp(terrain.Heights[at00], terrain.Heights[at00 + stride], t.x),
                math.lerp(terrain.Heights[at00 + 1], terrain.Heights[at00 + stride + 1], t.x), t.y);
        }
    }
}
