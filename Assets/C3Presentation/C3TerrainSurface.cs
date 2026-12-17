// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using C3Terrain;
using C3Water;
using UnityEngine;

namespace C3Presentation
{
    // A presentation's surface (its water's, C3PresentationAttachment.TerrainSurface),
    // published to the process's shader globals. Terrain, water and indicators
    // share this full precision height field; water rectangles are indexed in
    // coarse buckets, preserving their exact edges and individual levels.
    internal sealed class C3TerrainSurface : IDisposable
    {
        private const int BucketSize = 8;
        private static readonly int BucketsId = Shader.PropertyToID("_C3SurfaceWaterBuckets");
        private readonly Texture2D heights;
        private readonly bool ownsHeights;
        private readonly Texture2D buckets;
        private readonly ComputeBuffer waterFields;
        private readonly C3Rendering.C3GraphicsSettings graphics;

        // publish: false for a surface only a preview capture draws with
        // (Publish around its render); it never replaces the match's.
        public C3TerrainSurface(C3Rendering.C3GraphicsSettings graphics, C3Heightmap heightmap,
            IReadOnlyList<C3WaterField> fields, float offset, Texture2D? sharedHeights = null, bool publish = true)
        {
            this.graphics = graphics;
            ownsHeights = sharedHeights == null;
            heights = sharedHeights ?? C3GeneratedObject.Mark(new Texture2D(heightmap.Width + 1, heightmap.Height + 1,
                TextureFormat.RFloat, false, true) { name = "C3 Surface Heights", filterMode = FilterMode.Point });
            if (ownsHeights)
            {
                float[] values = new float[(heightmap.Width + 1) * (heightmap.Height + 1)];
                for (int z = 0; z <= heightmap.Height; z++)
                    for (int x = 0; x <= heightmap.Width; x++)
                        values[z * (heightmap.Width + 1) + x] = heightmap.GetHeight(x, z);
                heights.SetPixelData(values, 0);
                heights.Apply(false, true);
            }

            int width = (heightmap.Width + BucketSize - 1) / BucketSize;
            int height = (heightmap.Height + BucketSize - 1) / BucketSize;
            List<int>[] index = new List<int>[width * height];
            List<Vector4> rectangles = new();
            foreach (C3WaterField field in fields)
            {
                if (field.Width <= 0 || field.Height <= 0) continue;
                float x0 = field.OffsetX - field.Width * 0.5f;
                float x1 = field.OffsetX + field.Width * 0.5f;
                float z0 = -field.OffsetZ - field.Height * 0.5f;
                float z1 = -field.OffsetZ + field.Height * 0.5f;
                int id = rectangles.Count / 2;
                rectangles.Add(new Vector4(x0, z0, x1, z1));
                rectangles.Add(new Vector4(field.OffsetY + offset, 0, 0, 0));
                int minX = Mathf.Clamp(Mathf.FloorToInt((x0 + heightmap.Width * 0.5f) / BucketSize), 0, width - 1);
                int maxX = Mathf.Clamp(Mathf.FloorToInt((x1 + heightmap.Width * 0.5f) / BucketSize), 0, width - 1);
                int minZ = Mathf.Clamp(Mathf.FloorToInt((z0 + heightmap.Height * 0.5f) / BucketSize), 0, height - 1);
                int maxZ = Mathf.Clamp(Mathf.FloorToInt((z1 + heightmap.Height * 0.5f) / BucketSize), 0, height - 1);
                for (int z = minZ; z <= maxZ; z++)
                    for (int x = minX; x <= maxX; x++)
                        (index[z * width + x] ??= new List<int>()).Add(id);
            }
            List<Vector4> packed = new();
            Vector2[] ranges = new Vector2[index.Length];
            for (int i = 0; i < index.Length; i++)
            {
                ranges[i] = new Vector2(packed.Count, index[i]?.Count ?? 0);
                if (index[i] == null) continue;
                foreach (int id in index[i])
                {
                    packed.Add(rectangles[id * 2]);
                    packed.Add(rectangles[id * 2 + 1]);
                }
            }
            buckets = C3GeneratedObject.Mark(new Texture2D(width, height, TextureFormat.RGFloat, false, true)
                { name = "C3 Surface Water Buckets", filterMode = FilterMode.Point });
            buckets.SetPixelData(ranges, 0);
            buckets.Apply(false, true);
            waterFields = new ComputeBuffer(Math.Max(1, packed.Count), 16);
            waterFields.SetData(packed.Count == 0 ? new[] { Vector4.zero } : packed.ToArray());
            size = new Vector4(heightmap.Width, heightmap.Height, width, height);
            if (publish) Publish();
        }

        private readonly Vector4 size;

        // Whether shaders read this surface now: its buckets are published.
        internal bool Published => Shader.GetGlobalTexture(BucketsId) == buckets;

        // The surface every shader reads from now on.
        internal void Publish()
        {
            Shader.SetGlobalTexture("_C3SurfaceHeights", heights);
            Shader.SetGlobalTexture(BucketsId, buckets);
            Shader.SetGlobalBuffer("_C3SurfaceWaterFields", waterFields);
            Shader.SetGlobalVector("_C3SurfaceSize", size);
            Shader.SetGlobalFloat("_C3SurfaceReady", 1);
        }

        // After this surface's capture: back to the shown surface, or to none.
        internal void Restore(C3TerrainSurface? shown)
        {
            if (shown != null)
            {
                shown.Publish();
                return;
            }
            Unpublish();
        }

        private void Unpublish()
        {
            Shader.SetGlobalFloat("_C3SurfaceReady", 0);
            Shader.SetGlobalTexture("_C3SurfaceHeights", null);
            Shader.SetGlobalTexture("_C3SurfaceWaterBuckets", null);
            Shader.SetGlobalBuffer("_C3SurfaceWaterFields", graphics.EmptySurfaceWaterFields);
        }

        // A terrain patch's heights on the GPU: terrain, drapes and coast
        // read this one texture. It is no longer readable, so the rectangle
        // goes through a small staging copy.
        public void SetHeights(C3Heightmap heightmap, int x, int y, int width, int height)
        {
            var staging = new Texture2D(width, height, TextureFormat.RFloat, false, true);
            try
            {
                float[] values = new float[width * height];
                for (int row = 0; row < height; row++)
                    for (int column = 0; column < width; column++)
                        values[row * width + column] = heightmap.GetHeight(x + column, y + row);
                staging.SetPixelData(values, 0);
                staging.Apply(false);
                Graphics.CopyTexture(staging, 0, 0, 0, 0, width, height, heights, 0, 0, x, y);
            }
            finally
            {
                UnityEngine.Object.Destroy(staging);
            }
        }

        public void Dispose()
        {
            // A newer presentation may have published its own already.
            if (Published) Unpublish();
            waterFields.Dispose();
            if (ownsHeights) C3GeneratedObject.Destroy(heights);
            C3GeneratedObject.Destroy(buckets);
        }
    }
}
