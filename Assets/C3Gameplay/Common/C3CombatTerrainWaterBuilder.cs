// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public static class C3CombatTerrainWaterBuilder
    {
        // The world's terrain with these water fields instead: a new blob in
        // its singleton, the old one disposed. Its heights stay.
        public static void Replace(EntityManager entities, IReadOnlyList<WorldWaterField> fields)
        {
            entities.CompleteAllTrackedJobs();
            using EntityQuery query = entities.CreateEntityQuery(typeof(C3CombatTerrain));
            Entity entity = query.GetSingletonEntity();
            BlobAssetReference<C3CombatTerrainBlob> old = entities.GetComponentData<C3CombatTerrain>(entity).Blob;
            using var builder = new BlobBuilder(Unity.Collections.Allocator.Temp);
            ref C3CombatTerrainBlob root = ref builder.ConstructRoot<C3CombatTerrainBlob>();
            root.Width = old.Value.Width;
            root.Height = old.Value.Height;
            root.WaterSurfaceOffset = old.Value.WaterSurfaceOffset;
            BlobBuilderArray<float> heights = builder.Allocate(ref root.Heights, old.Value.Heights.Length);
            for (int index = 0; index < heights.Length; index++) heights[index] = old.Value.Heights[index];
            Write(builder, ref root, fields);
            entities.SetComponentData(entity, new C3CombatTerrain
                { Blob = builder.CreateBlobAssetReference<C3CombatTerrainBlob>(Unity.Collections.Allocator.Persistent) });
            old.Dispose();
        }

        public static void Write(BlobBuilder builder, ref C3CombatTerrainBlob terrain,
            IReadOnlyList<WorldWaterField> fields)
        {
            var bounds = builder.Allocate(ref terrain.WaterBounds, fields.Count);
            var heights = builder.Allocate(ref terrain.WaterHeights, fields.Count);
            int2 dimensions = (new int2(terrain.Width, terrain.Height) + C3CombatTerrainBlob.WaterBucketSize - 1) /
                C3CombatTerrainBlob.WaterBucketSize;
            terrain.WaterBucketDimensions = dimensions;
            var buckets = new List<int>[dimensions.x * dimensions.y];
            for (int id = 0; id < fields.Count; id++)
            {
                bounds[id] = fields[id].Bounds;
                heights[id] = fields[id].Height;
                float2 offset = new float2(terrain.Width, terrain.Height) * 0.5f;
                int2 first = math.clamp((int2)math.floor((fields[id].Bounds.xy + offset) /
                    C3CombatTerrainBlob.WaterBucketSize), int2.zero, dimensions - 1);
                int2 last = math.clamp((int2)math.floor((fields[id].Bounds.zw + offset) /
                    C3CombatTerrainBlob.WaterBucketSize), int2.zero, dimensions - 1);
                for (int z = first.y; z <= last.y; z++)
                    for (int x = first.x; x <= last.x; x++)
                        (buckets[z * dimensions.x + x] ??= new List<int>()).Add(id);
            }
            int count = 0;
            foreach (var bucket in buckets) count += bucket?.Count ?? 0;
            var ranges = builder.Allocate(ref terrain.WaterBuckets, buckets.Length);
            var indices = builder.Allocate(ref terrain.WaterBucketFields, count);
            int cursor = 0;
            for (int bucket = 0; bucket < buckets.Length; bucket++)
            {
                ranges[bucket] = new int2(cursor, buckets[bucket]?.Count ?? 0);
                if (buckets[bucket] == null) continue;
                foreach (int id in buckets[bucket]) indices[cursor++] = id;
            }
        }
    }
}
