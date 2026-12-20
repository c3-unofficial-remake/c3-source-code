// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using C3Replication;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3World
{
    // The editor's terrain brush on the server's terrain: the heights every
    // reader samples, the navigation tags their slope locks change in place
    // and the materials, only within the brush and the slope rule's margin,
    // and the patch every peer applies comes back. A step costs about a
    // building placement, never a rebuild of the map.
    internal static partial class C3TerrainEditAuthority
    {
        internal static readonly ProfilerMarker PatchMarker = new("C3.Editor.TerrainPatch");
        // A paint step's chance to paint a vertex at the brush's centre, per unit of amount.
        private const float PaintRate = 8f;

        // The patch, from tick on, and the terrain it replaced; null when the
        // brush misses the map or changes nothing. A water brush lays the
        // installation's coast tiles; a paint brush draws from chance.
        public static (C3TerrainPatch Patch, C3TerrainPatch Before)? Apply(EntityManager entities, WorldTerrainBlueprint blueprint,
            ulong tick, in C3TerrainBrush brush, C3Runtime.C3GameInstallation? install, System.Random chance)
        {
            using var scope = PatchMarker.Auto();
            entities.CompleteAllTrackedJobs();
            using EntityQuery terrainQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            if (!terrainQuery.TryGetSingleton(out C3CombatTerrain terrain)) return null;
            ref C3CombatTerrainBlob heights = ref terrain.Blob.Value;
            int2 extent = new(heights.Width, heights.Height);
            float2 center = brush.Center + (float2)extent * 0.5f;
            int2 low = math.max((int2)math.ceil(center - brush.Radius), 0);
            int2 high = math.min((int2)math.floor(center + brush.Radius), extent);
            if (math.any(high < low)) return null;
            int2 size = high - low + 1;
            if (brush.Mode is C3TerrainBrushMode.Water or C3TerrainBrushMode.Dry)
            {
                // Flatten's falloff pulls the ground to the floor, only down, and no further than a bowl
                // rising from the floor to the rim: a dragged stroke leaves a river bed with gentle
                // banks. Drying pulls it up to dry land.
                bool flood = brush.Mode == C3TerrainBrushMode.Water, dug = false;
                var before = new float[size.x * size.y];
                var ground = new float[before.Length];
                C3TerrainPatching.Brush(terrain.Blob, new C3TerrainBrush(C3TerrainBrushMode.Flatten, brush.Center, brush.Radius,
                    brush.Amount, flood ? brush.Level : MainLevel + Land), low, size, before, ground);
                for (int index = 0; index < ground.Length; index++)
                {
                    float bowl = math.distancesq(low + new int2(index / size.y, index % size.y), center) / (brush.Radius * brush.Radius);
                    ground[index] = flood
                        ? math.min(before[index], math.max(ground[index], math.lerp(brush.Level, C3Ship.Waterline + Rim, bowl)))
                        : math.max(before[index], ground[index]);
                    dug |= ground[index] != before[index];
                }
                (C3TerrainPatch, C3TerrainPatch)? step = dug
                    ? Set(entities, blueprint, tick, new C3TerrainPatch(tick, low, size, ground, Array.Empty<int>(), Array.Empty<int>()))
                    : null;
                step = Merge(step, Flood(entities, blueprint, ref heights, brush, install) is { } water ? Set(entities, blueprint, tick, water) : null);
                return brush.PaintsShore && Shores(entities, blueprint, brush, install) is { } shore
                    ? Merge(step, Set(entities, blueprint, tick, shore)) : step;
            }
            if (brush.Mode == C3TerrainBrushMode.Season)
                return Seasons(ref heights, Materials(entities, blueprint), brush, center, install) is { } painted
                    ? Set(entities, blueprint, tick, painted) : null;
            if (brush.Mode >= C3TerrainBrushMode.Block)
                return Passability(entities, brush) is { } passability ? Set(entities, blueprint, tick, passability) : null;
            if (brush.Mode == C3TerrainBrushMode.Paint)
                return Paint(ref heights, Materials(entities, blueprint), brush, center, low, high, chance) is { } painted
                    ? Set(entities, blueprint, tick, painted) : null;
            var old = new float[size.x * size.y];
            var next = new float[old.Length];
            C3TerrainPatching.Brush(terrain.Blob, brush, low, size, old, next);
            return Set(entities, blueprint, tick,
                new C3TerrainPatch(tick, low, size, next, Array.Empty<int>(), Array.Empty<int>()));
        }

        // Puts a region's heights, navigation tags and materials in place: the
        // patch every peer applies, with the tags the heights derive (a cell
        // the passability brush set keeps its tag), and the region as it was,
        // which undoes it. Tags come with the region only without heights.
        public static (C3TerrainPatch Patch, C3TerrainPatch Before) Set(EntityManager entities, WorldTerrainBlueprint blueprint,
            ulong tick, in C3TerrainPatch region)
        {
            entities.CompleteAllTrackedJobs();
            // The path batch reads the map's tags in place and no job handle
            // tracks it: it stops before the first write below.
            C3NavigationObstacleSystem? obstacles = entities.World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            obstacles?.StopPathBatch();
            using EntityQuery terrainQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            using EntityQuery mapQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            C3CombatTerrain terrain = terrainQuery.GetSingleton<C3CombatTerrain>();
            C3NavigationMap map = mapQuery.GetSingleton<C3NavigationMap>();
            ref C3CombatTerrainBlob heights = ref terrain.Blob.Value;
            var old = new float[region.Heights.Length];
            for (int x = 0; x < region.Vertices.x; x++)
                for (int z = 0; z < region.Vertices.y; z++)
                    old[x * region.Vertices.y + z] = heights.Heights[(region.Vertex.x + x) * (heights.Height + 1) + region.Vertex.y + z];
            int[] relocked = region.Cells, tags = region.Tags;
            // Water's tags come with its heights: they follow the slope locks.
            bool kept = region.Water != null && region.Heights.Length != 0;
            int[] oldTags = Array.ConvertAll(region.Cells, index => map.Blob.Value.Tags[index]);
            // Water derives its cells' tags; no hand-set ones among them.
            Dictionary<int, int2>? overrides = region.Water != null ? null : Overrides(entities, create: region.Cells.Length != 0);
            if (old.Length != 0)
            {
                var changed = new C3TerrainPatch(tick, region.Vertex, region.Vertices, region.Heights, Array.Empty<int>(),
                    Array.Empty<int>());
                entities.World.GetExistingSystemManaged<C3UnitSystem>()?.TerrainPatched(changed);
                C3TerrainPatching.ApplyHeights(ref heights, changed);
                // Hand-set cells derive from the tag under them, then keep their own.
                if (overrides != null)
                    foreach ((int index, int2 set) in overrides) map.Blob.Value.Tags[index] = set.y;
                int[] derived = C3TerrainPatching.DeriveTags(terrain.Blob, map.Blob, changed, old, out int2 cell, out int2 cells);
                if (overrides != null)
                    foreach ((int index, int2 set) in overrides.ToArray())
                    {
                        int2 local = new int2(index % map.Blob.Value.Width, index / map.Blob.Value.Width) - cell;
                        if (math.all(local >= 0 & local < cells))
                        {
                            overrides[index] = new int2(set.x, derived[local.y * cells.x + local.x]);
                            derived[local.y * cells.x + local.x] = set.x;
                        }
                        map.Blob.Value.Tags[index] = set.x;
                    }
                (relocked, tags) = C3TerrainPatching.Changed(ref map.Blob.Value, cell, cells, derived);
                if (kept) (relocked, tags) = Tags((relocked, tags), (region.Cells, region.Tags));
            }
            // A tag set by hand overrides the derived one under it until set back to it.
            for (int index = 0; overrides != null && index < region.Cells.Length; index++)
            {
                int at = region.Cells[index];
                int under = overrides.TryGetValue(at, out int2 set) ? set.y : oldTags[index];
                if (region.Tags[index] == under) overrides.Remove(at);
                else overrides[at] = new int2(region.Tags[index], under);
            }
            var before = new WorldTerrainCell[region.Materials.Length];
            if (before.Length != 0)
            {
                WorldTerrainCell[] materials = Materials(entities, blueprint);
                for (int x = 0; x < region.Painted.x; x++)
                    for (int y = 0; y < region.Painted.y; y++)
                    {
                        int at = (region.Cell.x + x) * blueprint.Height + region.Cell.y + y;
                        before[x * region.Painted.y + y] = materials[at];
                        materials[at] = region.Materials[x * region.Painted.y + y];
                    }
            }
            WorldWaterField[]? water = null;
            if (region.Water != null)
            {
                water = Water(entities, blueprint).ToArray();
                SetWater(entities, region.Water);
            }
            var patch = new C3TerrainPatch(tick, region.Vertex, region.Vertices, region.Heights, relocked, tags, region.Cell,
                region.Painted, region.Materials, region.Water);
            if (patch.Water != null || patch.Heights.Length != 0)
            {
                C3UnitSystem.AlignShipHeights(entities);
                entities.World.GetExistingSystemManaged<C3ServerReplicationSystem>()?.ShipSurfacePatched();
            }
            // Every cell retagged, as it was: a water step's undo puts them back (Merge).
            int[] previous = Array.ConvertAll(relocked, index => map.Blob.Value.Tags[index]);
            C3TerrainPatching.ApplyTags(ref map.Blob.Value, patch);
            obstacles?.StaticTagsChanged(ref map.Blob.Value, relocked);
            return (patch, new C3TerrainPatch(tick, region.Vertex, region.Vertices, old, relocked, previous,
                region.Cell, region.Painted, before, water));
        }

        // The cells the passability brush set by hand: their tags and the
        // derived ones under them.
        private static Dictionary<int, int2>? Overrides(EntityManager entities, bool create) => create
            ? C3TerrainEdits.Of(entities).NavigationOverrides
            : C3TerrainEdits.Existing(entities)?.NavigationOverrides;

        // A passability step: the navigation cells under the brush, but
        // water, blocked, opened or back at their derived tags.
        private static C3TerrainPatch? Passability(EntityManager entities, in C3TerrainBrush brush)
        {
            using EntityQuery mapQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            C3NavigationMap navigation = mapQuery.GetSingleton<C3NavigationMap>();
            ref C3NavigationMapBlob map = ref navigation.Blob.Value;
            Dictionary<int, int2>? overrides = Overrides(entities, create: false);
            var center = new float3(brush.Center.x, 0f, brush.Center.y);
            if (!C3NavigationMapQueries.TryWorldToCell(ref map, center, out C3NavigationCell middle)) return null;
            int reach = (int)math.ceil(brush.Radius / map.CellSize);
            var cells = new List<int>();
            var tags = new List<int>();
            for (int row = math.max(middle.Row - reach, 0); row <= math.min(middle.Row + reach, map.Height - 1); row++)
                for (int column = math.max(middle.Column - reach, 0); column <= math.min(middle.Column + reach, map.Width - 1); column++)
                {
                    float3 at = C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(column, row));
                    int index = row * map.Width + column, tag = map.Tags[index];
                    if (math.distance(at.xz, brush.Center) > brush.Radius || tag == C3NavigationTraversalProfiles.WaterTag) continue;
                    int next = brush.Mode switch
                    {
                        C3TerrainBrushMode.Block => C3TerrainPatching.LockTag,
                        C3TerrainBrushMode.Unblock => 0,
                        _ => overrides != null && overrides.TryGetValue(index, out int2 set) ? set.y : tag
                    };
                    if (next == tag) continue;
                    cells.Add(index);
                    tags.Add(next);
                }
            return cells.Count == 0 ? null : new C3TerrainPatch(0, int2.zero, int2.zero, Array.Empty<float>(), cells.ToArray(),
                tags.ToArray());
        }

        // The server's materials, from the blueprint's on the first paint;
        // without keep, a copy of the blueprint's until then.
        internal static WorldTerrainCell[] Materials(EntityManager entities, WorldTerrainBlueprint blueprint, bool keep = true)
        {
            if (C3TerrainEdits.Existing(entities)?.Materials is { } painted) return painted;
            var cells = new WorldTerrainCell[blueprint.Width * blueprint.Height];
            for (int x = 0; x < blueprint.Width; x++)
                for (int y = 0; y < blueprint.Height; y++)
                    cells[x * blueprint.Height + y] = blueprint.GetCell(x, y);
            if (!keep) return cells;
            C3TerrainEdits.Of(entities).Materials = cells;
            return cells;
        }

        // A paint step over vertices low..high (data coordinates): each one
        // under the brush, at the chance its falloff gives, within the height
        // and slope ranges, takes one of the brush's materials at random at
        // all four cell corners that meet on it. Cell rows count from the north.
        private static C3TerrainPatch? Paint(ref C3CombatTerrainBlob heights, WorldTerrainCell[] materials,
            in C3TerrainBrush brush, float2 center, int2 low, int2 high, System.Random chance)
        {
            int width = heights.Width, height = heights.Height;
            int2 cell = math.max(new int2(low.x - 1, height - high.y - 1), 0);
            int2 last = math.min(new int2(high.x, height - low.y), new int2(width - 1, height - 1));
            int2 size = last - cell + 1;
            var after = new WorldTerrainCell[size.x * size.y];
            for (int x = 0; x < size.x; x++)
                for (int y = 0; y < size.y; y++)
                    after[x * size.y + y] = materials[(cell.x + x) * height + cell.y + y];
            var picked = new System.Collections.Generic.List<byte>();
            for (int index = 0; index < C3TerrainBrush.Materials; index++)
                if ((brush.Painted[index / 32] >> index % 32 & 1) != 0) picked.Add((byte)index);
            if (picked.Count == 0) return null;
            bool painted = false;
            for (int x = low.x; x <= high.x; x++)
                for (int z = low.y; z <= high.y; z++)
                {
                    float distance = math.distance(new float2(x, z), center) / brush.Radius;
                    float weight = distance < 1f ? math.square(1f - distance * distance) : 0f;
                    if (chance.NextDouble() >= brush.Amount * PaintRate * weight) continue;
                    float here = Height(ref heights, x, z);
                    float2 gradient = new(Height(ref heights, x + 1, z) - Height(ref heights, x - 1, z),
                        Height(ref heights, x, z + 1) - Height(ref heights, x, z - 1));
                    float slope = math.degrees(math.atan(math.length(gradient) * 0.5f));
                    if (here < brush.Heights.x || here > brush.Heights.y || slope < brush.Slopes.x || slope > brush.Slopes.y)
                        continue;
                    // The vertex's cell-space row, and the four cells around it with the corner each meets it at.
                    int row = height - z;
                    byte material = picked[chance.Next(picked.Count)];
                    painted |= Corner(after, cell, size, x, row, 0, material);
                    painted |= Corner(after, cell, size, x, row - 1, 1, material);
                    painted |= Corner(after, cell, size, x - 1, row, 2, material);
                    painted |= Corner(after, cell, size, x - 1, row - 1, 3, material);
                }
            return painted ? new C3TerrainPatch(0, low, int2.zero, Array.Empty<float>(), Array.Empty<int>(), Array.Empty<int>(),
                cell, size, after) : null;
        }

        // A season step: every cell whose centre lies under the brush takes
        // the season, and its tiles as the generator lays that season's: sand
        // for desert, back to the ordinary tiles desert ones come from for
        // the others. The terrain blends the border (C3TerrainBuilder.CornerMaterial).
        // Cell rows count from the north.
        private static C3TerrainPatch? Seasons(ref C3CombatTerrainBlob heights, WorldTerrainCell[] materials,
            in C3TerrainBrush brush, float2 center, C3Runtime.C3GameInstallation? install)
        {
            int2 extent = new(heights.Width, heights.Height);
            C3MapGenerator.C3GeneratorFileReader files = C3PatternPlacement.Files((install ??
                throw new InvalidOperationException("The season brush lays tiles from the server's installation.")).ResolveGameRoot());
            int2 low = math.max((int2)math.floor(center - brush.Radius), 0);
            int2 high = math.min((int2)math.ceil(center + brush.Radius), extent);
            if (math.any(high <= low)) return null;
            int2 cell = new(low.x, extent.y - high.y), size = high - low;
            var after = new WorldTerrainCell[size.x * size.y];
            bool changed = false;
            for (int x = 0; x < size.x; x++)
                for (int y = 0; y < size.y; y++)
                {
                    WorldTerrainCell now = materials[(cell.x + x) * extent.y + cell.y + y];
                    // The cell's centre, z from the south.
                    float2 middle = new(cell.x + x + 0.5f, extent.y - cell.y - y - 0.5f);
                    if (math.distance(middle, center) > brush.Radius || now.Season == brush.Painting)
                    {
                        after[x * size.y + y] = now;
                        continue;
                    }
                    var tiles = new byte[] { now.Material0, now.Material1, now.Material2, now.Material3 };
                    for (int corner = 0; corner < 4; corner++)
                    {
                        // The corner's point, rows from the north, and its height (z from the south).
                        int vx = cell.x + x + corner / 2, vy = cell.y + y + corner % 2;
                        tiles[corner] = (byte)(brush.Painting == C3CellSeason.Desert
                            ? files.DesertTile(tiles[corner], Height(ref heights, vx, extent.y - vy))
                            : files.OrdinaryTile(tiles[corner]));
                    }
                    after[x * size.y + y] = now.WithTiles(tiles[0], tiles[1], tiles[2], tiles[3]).WithSeason(brush.Painting);
                    changed = true;
                }
            return changed ? new C3TerrainPatch(0, low, int2.zero, Array.Empty<float>(), Array.Empty<int>(), Array.Empty<int>(),
                cell, size, after) : null;
        }

        private static bool Corner(WorldTerrainCell[] cells, int2 origin, int2 size, int x, int y, int corner, byte material)
        {
            int2 local = new int2(x, y) - origin;
            if (math.any(local < 0) || math.any(local >= size)) return false;
            ref WorldTerrainCell cell = ref cells[local.x * size.y + local.y];
            byte[] corners = { cell.Material0, cell.Material1, cell.Material2, cell.Material3 };
            if (corners[corner] == material) return false;
            corners[corner] = material;
            cell = new WorldTerrainCell(corners[0], corners[1], corners[2], corners[3], cell.Variant, cell.Season);
            return true;
        }

        private static float Height(ref C3CombatTerrainBlob terrain, int x, int z)
        {
            int2 vertex = math.clamp(new int2(x, z), 0, new int2(terrain.Width, terrain.Height));
            return terrain.Heights[vertex.x * (terrain.Height + 1) + vertex.y];
        }
    }
}
