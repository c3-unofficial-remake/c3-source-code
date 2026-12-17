// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Navigation
{
    // A terrain patch (C3TerrainPatch) on a world's static terrain: the
    // heights every height reader samples (C3CombatTerrain) and the
    // navigation tags, both changed in place. The server derives the tags,
    // every client takes them as sent.
    public static class C3TerrainPatching
    {
        public readonly struct HeightShift
        {
            public readonly Entity Entity;
            public readonly float Delta;

            public HeightShift(Entity entity, float delta) { Entity = entity; Delta = delta; }
        }

        public static bool GroundedActor(EntityManager entities, Entity entity, ref C3NationUnitCatalogBlob catalog)
        {
            WorldObjectKind kind = entities.GetComponentData<WorldEntityType>(entity).Kind;
            if (kind is not (WorldObjectKind.Unit or WorldObjectKind.Building) || entities.HasComponent<C3Interior>(entity))
                return false;
            C3NationUnitIndex index = entities.GetComponentData<C3NationUnitIndex>(entity);
            return index.IsResolved && catalog.DefinitionAt(index.BlobArrayIndex).Medium == C3ObjectMedium.Land;
        }

        // Calculate against the old heights before applying the patch, so
        // each pose owner can preserve an object's authored height offset.
        public static NativeList<HeightShift> GroundShifts(EntityManager entities, ref C3CombatTerrainBlob terrain,
            in C3TerrainPatch patch)
        {
            var shifts = new NativeList<HeightShift>(Allocator.Temp);
            using EntityQuery roots = entities.CreateEntityQuery(typeof(WorldEntityIdentity), typeof(WorldEntityType),
                typeof(C3NationUnitIndex), typeof(LocalTransform));
            if (roots.IsEmptyIgnoreFilter) return shifts;
            using EntityQuery catalogs = entities.CreateEntityQuery(typeof(C3NationUnitCatalogReference));
            C3NationUnitCatalogReference catalog = catalogs.GetSingleton<C3NationUnitCatalogReference>();
            using NativeArray<Entity> all = roots.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
            {
                if (!GroundedActor(entities, entity, ref catalog.Blob.Value)) continue;
                float2 at = entities.GetComponentData<LocalTransform>(entity).Position.xz +
                    new float2(terrain.Width, terrain.Height) * 0.5f;
                at = math.clamp(at, float2.zero, new float2(terrain.Width, terrain.Height));
                if (math.any(at < patch.Vertex - 1) || math.any(at > patch.Vertex + patch.Vertices)) continue;
                int2 low = (int2)math.floor(at);
                int2 high = math.min(low + 1, new int2(terrain.Width, terrain.Height));
                float2 fraction = at - low;
                float delta = math.lerp(
                    math.lerp(Delta(ref terrain, patch, low.x, low.y), Delta(ref terrain, patch, high.x, low.y), fraction.x),
                    math.lerp(Delta(ref terrain, patch, low.x, high.y), Delta(ref terrain, patch, high.x, high.y), fraction.x),
                    fraction.y);
                if (delta != 0) shifts.Add(new HeightShift(entity, delta));
            }
            return shifts;
        }

        private static float Delta(ref C3CombatTerrainBlob terrain, in C3TerrainPatch patch, int x, int z)
        {
            int2 local = new int2(x, z) - patch.Vertex;
            return math.all(local >= 0 & local < patch.Vertices)
                ? patch.Heights[local.x * patch.Vertices.y + local.y] - terrain.Heights[x * (terrain.Height + 1) + z]
                : 0;
        }

        // The generator's slope rule (C3GeneratorKernels.LockTerrain): a vertex with a
        // neighbour more than this above or below locks the four cells
        // around it, a cell whose diagonal climbs more than DiagonalStep
        // locks its four.
        private const float Step = 0.5f;
        private const float DiagonalStep = 0.55f;
        public const int LockTag = 101;

        // Metres a full-strength second raises or lowers the brush's centre.
        private const float RaiseRate = 6f;
        // How much of the way to the level or the neighbours' mean a
        // full-strength second goes, at the centre.
        private const float PullRate = 10f;
        private const float Lowest = -100f;
        private const float Highest = 100f;

        // A brush step over a rectangle of vertices (data coordinates): the
        // heights before it and after, x-major. Falls off smoothly to the
        // radius.
        public static void Brush(BlobAssetReference<C3CombatTerrainBlob> terrain, in C3TerrainBrush brush, int2 low,
            int2 size, float[] old, float[] next)
        {
            using var before = new NativeArray<float>(old.Length, Allocator.TempJob);
            using var after = new NativeArray<float>(next.Length, Allocator.TempJob);
            new BrushJob { Terrain = terrain, Brush = brush, Low = low, Size = size, Old = before, Next = after }.Run();
            before.CopyTo(old);
            after.CopyTo(next);
        }

        [BurstCompile]
        private struct BrushJob : IJob
        {
            public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            public C3TerrainBrush Brush;
            public int2 Low;
            public int2 Size;
            public NativeArray<float> Old;
            public NativeArray<float> Next;

            public void Execute()
            {
                ref C3CombatTerrainBlob terrain = ref Terrain.Value;
                float2 center = Brush.Center + new float2(terrain.Width, terrain.Height) * 0.5f;
                for (int x = 0; x < Size.x; x++)
                {
                    for (int z = 0; z < Size.y; z++)
                    {
                        int2 vertex = Low + new int2(x, z);
                        float here = Height(ref terrain, vertex);
                        float distance = math.distance(vertex, center) / Brush.Radius;
                        float weight = distance < 1f ? math.square(1f - distance * distance) : 0f;
                        float pull = math.min(1f, Brush.Amount * PullRate * weight);
                        float height = Brush.Mode switch
                        {
                            C3TerrainBrushMode.Raise => here + Brush.Amount * RaiseRate * weight,
                            C3TerrainBrushMode.Lower => here - Brush.Amount * RaiseRate * weight,
                            C3TerrainBrushMode.Flatten => here + (Brush.Level - here) * pull,
                            _ => here + (Mean(ref terrain, vertex) - here) * pull
                        };
                        Old[x * Size.y + z] = here;
                        Next[x * Size.y + z] = math.clamp(height, Lowest, Highest);
                    }
                }
            }

            private static float Height(ref C3CombatTerrainBlob terrain, int2 vertex)
            {
                vertex = math.clamp(vertex, 0, new int2(terrain.Width, terrain.Height));
                return terrain.Heights[vertex.x * (terrain.Height + 1) + vertex.y];
            }

            // The vertex and its eight neighbours, before the step.
            private static float Mean(ref C3CombatTerrainBlob terrain, int2 vertex)
            {
                float sum = 0f;
                for (int x = -1; x <= 1; x++)
                    for (int z = -1; z <= 1; z++)
                        sum += Height(ref terrain, vertex + new int2(x, z));
                return sum / 9f;
            }
        }

        public static void ApplyHeights(ref C3CombatTerrainBlob terrain, in C3TerrainPatch patch)
        {
            for (int x = 0; x < patch.Vertices.x; x++)
                for (int z = 0; z < patch.Vertices.y; z++)
                    terrain.Heights[(patch.Vertex.x + x) * (terrain.Height + 1) + patch.Vertex.y + z] =
                        patch.Heights[x * patch.Vertices.y + z];
        }

        // The tags of the cells whose slope rule reads a changed vertex, as
        // the server keeps them after the change: a cell that turns steep
        // locks if it was open, one that turns gentle opens if it was
        // locked. Every other tag stays (water, shore, a map's own locks on
        // ground the brush left as steep as it was). Old holds the heights
        // before the change over the patch's vertices.
        public static int[] DeriveTags(BlobAssetReference<C3CombatTerrainBlob> terrain,
            BlobAssetReference<C3NavigationMapBlob> map, in C3TerrainPatch patch, float[] old, out int2 cell, out int2 cells)
        {
            ref C3CombatTerrainBlob heights = ref terrain.Value;
            // Cells within a vertex of the changed ones, in navigation cells.
            int scale = (int)math.round(1f / map.Value.CellSize);
            int2 low = math.max(patch.Vertex - 2, 0) * scale;
            int2 high = math.min(patch.Vertex + patch.Vertices + 1, new int2(heights.Width, heights.Height)) * scale;
            int4 bounds = Rows(ref map.Value, low, high);
            cell = bounds.xy;
            cells = bounds.zw - bounds.xy + 1;
            using var oldHeights = new NativeArray<float>(old, Allocator.TempJob);
            using var tags = new NativeArray<int>(cells.x * cells.y, Allocator.TempJob);
            new DeriveTagsJob
            {
                Terrain = terrain, Map = map, Vertex = patch.Vertex, Vertices = patch.Vertices, Old = oldHeights,
                Cell = cell, Cells = cells, Tags = tags
            }.Run();
            return tags.ToArray();
        }

        [BurstCompile]
        private struct DeriveTagsJob : IJob
        {
            public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            public BlobAssetReference<C3NavigationMapBlob> Map;
            public int2 Vertex;
            public int2 Vertices;
            [ReadOnly] public NativeArray<float> Old;
            public int2 Cell;
            public int2 Cells;
            public NativeArray<int> Tags;

            public void Execute()
            {
                ref C3CombatTerrainBlob terrain = ref Terrain.Value;
                ref C3NavigationMapBlob map = ref Map.Value;
                for (int row = 0; row < Cells.y; row++)
                {
                    for (int column = 0; column < Cells.x; column++)
                    {
                        int tag = map.Tags[(Cell.y + row) * map.Width + Cell.x + column];
                        float3 center = C3NavigationMapQueries.CellToWorld(ref map,
                            new C3NavigationCell(Cell.x + column, Cell.y + row));
                        float2 data = center.xz + new float2(terrain.Width, terrain.Height) * 0.5f;
                        int2 vertex = (int2)math.round(data);
                        int2 corner = (int2)math.floor(data);
                        bool steep = Steep(ref terrain, false, vertex, corner);
                        bool was = Steep(ref terrain, true, vertex, corner);
                        if (steep && !was && tag == 0) tag = LockTag;
                        else if (!steep && was && tag == LockTag) tag = 0;
                        Tags[row * Cells.x + column] = tag;
                    }
                }
            }

            private bool Steep(ref C3CombatTerrainBlob terrain, bool old, int2 vertex, int2 corner)
            {
                float here = Height(ref terrain, old, vertex);
                if (math.abs(here - Height(ref terrain, old, vertex + new int2(-1, 0))) > Step ||
                    math.abs(here - Height(ref terrain, old, vertex + new int2(1, 0))) > Step ||
                    math.abs(here - Height(ref terrain, old, vertex + new int2(0, -1))) > Step ||
                    math.abs(here - Height(ref terrain, old, vertex + new int2(0, 1))) > Step)
                    return true;
                return math.abs(Height(ref terrain, old, corner) - Height(ref terrain, old, corner + 1)) > DiagonalStep ||
                    math.abs(Height(ref terrain, old, corner + new int2(1, 0)) -
                        Height(ref terrain, old, corner + new int2(0, 1))) > DiagonalStep;
            }

            // A vertex's height, clamped to the map; from Old where the
            // patch changed it, when old.
            private float Height(ref C3CombatTerrainBlob terrain, bool old, int2 vertex)
            {
                vertex = math.clamp(vertex, 0, new int2(terrain.Width, terrain.Height));
                int2 local = vertex - Vertex;
                if (old && math.all(local >= 0 & local < Vertices)) return Old[local.x * Vertices.y + local.y];
                return terrain.Heights[vertex.x * (terrain.Height + 1) + vertex.y];
            }
        }

        // The cells of a derived rectangle (start, size, row-major tags)
        // whose tag differs from the map's, rising, with their tags.
        public static (int[] Cells, int[] Tags) Changed(ref C3NavigationMapBlob map, int2 cell, int2 cells, int[] tags)
        {
            var changed = new List<int>();
            var changedTags = new List<int>();
            for (int row = 0; row < cells.y; row++)
            {
                for (int column = 0; column < cells.x; column++)
                {
                    int index = (cell.y + row) * map.Width + cell.x + column;
                    int tag = tags[row * cells.x + column];
                    if (map.Tags[index] == tag) continue;
                    changed.Add(index);
                    changedTags.Add(tag);
                }
            }
            return (changed.ToArray(), changedTags.ToArray());
        }

        // Applies the patch's tags to the map in place; the navigation's
        // derived state follows (C3NavigationObstacleSystem.StaticTagsChanged).
        public static void ApplyTags(ref C3NavigationMapBlob map, in C3TerrainPatch patch)
        {
            for (int index = 0; index < patch.Cells.Length; index++)
                if ((uint)patch.Cells[index] < (uint)map.Tags.Length) map.Tags[patch.Cells[index]] = patch.Tags[index];
        }

        // The navigation cells over a rectangle of half-open data cells
        // (south up), as column and row bounds, inclusive.
        private static int4 Rows(ref C3NavigationMapBlob map, int2 low, int2 high)
        {
            int2 last = high - 1;
            int lowRow = map.RowDirection == C3NavigationGridRowDirection.NegativeZ ? map.Height - 1 - last.y : low.y;
            int highRow = map.RowDirection == C3NavigationGridRowDirection.NegativeZ ? map.Height - 1 - low.y : last.y;
            return new int4(low.x, lowRow, last.x, highRow);
        }
    }
}
