// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Terrain;
using C3Water;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3EdgeWorld
{
    // Builds the edge world on workers from the map's terrain and water. The
    // skirt is terrain like the map's own: the same cells, materials, alpha
    // blending and slope rule, drawn with the map's terrain material. It lies
    // in square rings around the map whose cells double in size outward;
    // each ring's outer band morphs onto the next ring's coarser lattice, so
    // rings meet without cracks or steps, and every vertex takes its normal
    // from the full-resolution ground, so coarse rings shade like fine ones.
    internal static class C3EdgeWorldBuilder
    {
        // Rings are this many of their own cells deep.
        private const int RingCells = 24;
        private const int RingCount = 6;
        // A ring's last third morphs onto the next ring's lattice.
        private const int MorphCells = 8;
        private const float TileLength = 128f;
        private const float HeightTexelSize = 2f;
        // How far the edge water's depth comes from the skirt; past it the
        // water only shows through the mist.
        private const float HeightTextureReach = 768f;

        // How far the skirt reaches past the edge; the mist closes before.
        internal static float Reach => Rings()[RingCount - 1].Outer;

        internal static (float Size, float Inner, float Outer)[] Rings()
        {
            var rings = new (float Size, float Inner, float Outer)[RingCount];
            float inner = 0f;
            for (int index = 0; index < RingCount; index++)
            {
                float size = 1 << index;
                // Each ring ends on a line of the next, coarser lattice.
                float outer = Mathf.Ceil((inner + RingCells * size) / (2f * size)) * 2f * size;
                rings[index] = (size, inner, outer);
                inner = outer;
            }

            return rings;
        }

        internal static async ValueTask<C3EdgeWorldInstance> BuildAsync(
            C3Settings settings,
            Transform parent,
            C3TerrainInstance terrain,
            C3WaterInstance water,
            bool[]? stampedVertices,
            C3FrameBudget? budget,
            CancellationToken cancellationToken, bool activate = true, Action<C3EdgeWorldInstance>? prepared = null)
        {
            C3Heightmap heightmap = terrain.Heightmap.Snapshot();
            List<C3EdgeWater> fields = new();
            if (water.HasWater)
            {
                float offset = water.ReflectionHeight - water.Fields![0].OffsetY;
                foreach (C3WaterField field in water.Fields)
                {
                    fields.Add(new C3EdgeWater(
                        field.OffsetX - field.Width * 0.5f, field.OffsetX + field.Width * 0.5f,
                        -field.OffsetZ - field.Height * 0.5f, -field.OffsetZ + field.Height * 0.5f,
                        field.OffsetY + offset));
                }
            }

            C3TerrainMaterialRegistry registry = terrain.Registry;
            int[] diffuseIndices = terrain.TextureSet.DiffuseIndices;
            int[] alphaIndices = terrain.TextureSet.AlphaIndices;
            C3EdgeWorldShape shape = new(heightmap, fields, stampedVertices);
            int ground = GroundMaterial(heightmap, registry, alphaIndices);
            List<Tile> tiles = Tiles(shape);
            Tile[] built = await Task.Run(() =>
            {
                Parallel.For(0, tiles.Count, new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
                }, index => tiles[index].Build(shape, registry, diffuseIndices, alphaIndices, ground));
                return tiles.ToArray();
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            int columns = 0;
            int rows = 0;
            float[]? heights = shape.WaterLevel.HasValue && water.Material != null
                ? await Task.Run(() => BuildHeights(shape, out columns, out rows), cancellationToken)
                : null;

            cancellationToken.ThrowIfCancellationRequested();

            GameObject root = new("C3 Edge World");
            root.SetActive(false);
            root.transform.SetParent(parent, false);
            List<Mesh> meshes = new();
            List<Mesh> waterMeshes = new();
            Material? waterMaterial = null;
            Texture2D? heightTexture = null;
            try
            {
                foreach (Tile tile in built)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (tile.Data == null) continue;
                    Mesh mesh = new();
                    C3TerrainBuilder.UploadChunkMesh(mesh, tile.Data);
                    meshes.Add(mesh);
                    AddRenderer(root.transform, mesh, terrain.Material, shadows: false);
                    if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
                }

                if (heights != null && shape.WaterLevel is float level)
                {
                    heightTexture = new Texture2D(columns, rows, TextureFormat.RFloat, false, true)
                    {
                        name = "C3 Edge World Heights",
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    heightTexture.SetPixelData(heights, 0);
                    heightTexture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                    waterMaterial = new Material(water.Material!) { name = "C3 Edge World Water" };
                    float extentX = columns * HeightTexelSize;
                    float extentZ = rows * HeightTexelSize;
                    waterMaterial.SetTexture("_HeightMap", heightTexture);
                    // The map water's height UVs, onto this texture's wider extent.
                    waterMaterial.SetVector("_HeightUvTransform", new Vector4(
                        heightmap.Width / extentX, heightmap.Height / extentZ,
                        (extentX - heightmap.Width) * 0.5f / extentX, (extentZ - heightmap.Height) * 0.5f / extentZ));
                    foreach (Tile tile in built)
                    {
                        if (tile.Data == null || tile.Lowest >= level) continue;
                        Mesh mesh = WaterMesh(shape, tile.Area, level);
                        waterMeshes.Add(mesh);
                        AddRenderer(root.transform, mesh, waterMaterial, shadows: false, water.RenderingLayerMask);
                    }
                }

                int vertices = 0;
                foreach (Mesh mesh in meshes) vertices += mesh.vertexCount;
                Debug.Log($"Built the edge world: {meshes.Count} skirt meshes, {vertices} vertices, " +
                    $"{waterMeshes.Count} water areas at {(shape.WaterLevel is float edgeLevel ? edgeLevel.ToString("F2") : "none")}");
                var instance = new C3EdgeWorldInstance(settings, root, shape, terrain, water, meshes, waterMeshes,
                    waterMaterial, heightTexture, activate);
                prepared?.Invoke(instance);
                return instance;
            }
            catch
            {
                foreach (Mesh mesh in meshes) C3GeneratedObject.Destroy(mesh);
                foreach (Mesh mesh in waterMeshes) C3GeneratedObject.Destroy(mesh);
                if (waterMaterial != null) C3GeneratedObject.Destroy(waterMaterial);
                if (heightTexture != null) C3GeneratedObject.Destroy(heightTexture);
                C3GeneratedObject.Destroy(root);
                throw;
            }
        }

        // The map's most common ground that shows on its own. Where the map
        // leaves a hole in its ground for an object standing in it (an
        // alphanull tile), the mirrored object does not stand there, so the
        // skirt fills the hole with this; so it does the stamps of the
        // objects it leaves out (C3EdgeWorldShape.Stamped).
        private static int GroundMaterial(C3Heightmap heightmap, C3TerrainMaterialRegistry registry, int[] alphaIndices)
        {
            int[] counts = new int[registry.Palette.Count];
            for (int x = 0; x < heightmap.Width; x += 2)
            {
                for (int y = 0; y < heightmap.Height; y += 2)
                {
                    C3TerrainCell cell = heightmap.GetCell(x, y);
                    int material = registry.Index(cell.Material0, heightmap.Shown(cell.Season));
                    if (alphaIndices[material] >= 0) counts[material]++;
                }
            }

            int best = registry.DefaultMaterialIndex;
            for (int material = 0; material < counts.Length; material++)
            {
                if (counts[material] > counts[best]) best = material;
            }

            return best;
        }

        private static void AddRenderer(Transform parent, Mesh mesh, Material material, bool shadows,
            uint renderingLayerMask = uint.MaxValue)
        {
            GameObject child = new(mesh.name);
            child.transform.SetParent(parent, false);
            child.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer renderer = child.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            renderer.receiveShadows = true;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            renderer.renderingLayerMask = renderingLayerMask;
        }

        // Each ring as four bands around the map, cut into tiles that cull
        // on their own.
        internal static List<Tile> Tiles(C3EdgeWorldShape shape)
        {
            float halfWidth = shape.HalfWidth;
            float halfHeight = shape.HalfHeight;
            (float Size, float Inner, float Outer)[] rings = Rings();
            List<Tile> tiles = new();
            for (int index = 0; index < rings.Length; index++)
            {
                (float size, float inner, float outer) = rings[index];
                float coarser = index + 1 < rings.Length ? rings[index + 1].Size : 0f;
                Rect[] bands =
                {
                    Rect.MinMaxRect(-halfWidth - outer, halfHeight + inner, halfWidth + outer, halfHeight + outer),
                    Rect.MinMaxRect(-halfWidth - outer, -halfHeight - outer, halfWidth + outer, -halfHeight - inner),
                    Rect.MinMaxRect(halfWidth + inner, -halfHeight - inner, halfWidth + outer, halfHeight + inner),
                    Rect.MinMaxRect(-halfWidth - outer, -halfHeight - inner, -halfWidth - inner, halfHeight + inner)
                };
                float length = Mathf.Max(TileLength, 16f * size);
                foreach (Rect band in bands)
                {
                    bool wide = band.width >= band.height;
                    float start = wide ? band.xMin : band.yMin;
                    float end = wide ? band.xMax : band.yMax;
                    for (float from = start; from < end - 0.001f; from += length)
                    {
                        float to = Mathf.Min(from + length, end);
                        Rect area = wide
                            ? Rect.MinMaxRect(from, band.yMin, to, band.yMax)
                            : Rect.MinMaxRect(band.xMin, from, band.xMax, to);
                        tiles.Add(new Tile(area, size, inner, outer, coarser, tiles.Count));
                    }
                }
            }

            return tiles;
        }

        // Ground heights over the map and the near skirt, for the edge
        // water's depth: texel centres on a grid around the map's centre.
        private static float[] BuildHeights(C3EdgeWorldShape shape, out int columns, out int rows)
        {
            columns = Mathf.CeilToInt((shape.HalfWidth + HeightTextureReach) * 2f / HeightTexelSize);
            rows = Mathf.CeilToInt((shape.HalfHeight + HeightTextureReach) * 2f / HeightTexelSize);
            float[] heights = new float[columns * rows];
            int columnCount = columns;
            int rowCount = rows;
            Parallel.For(0, rows, row =>
            {
                float z = (row + 0.5f - rowCount * 0.5f) * HeightTexelSize;
                for (int column = 0; column < columnCount; column++)
                {
                    float x = (column + 0.5f - columnCount * 0.5f) * HeightTexelSize;
                    heights[row * columnCount + column] = shape.WaterHeight(x, z);
                }
            });
            return heights;
        }

        // A rectangle at the water's level, laid out as the map's water fields
        // are (C3WaterBuilder), so the reflection mask reads it alike.
        private static Mesh WaterMesh(C3EdgeWorldShape shape, Rect area, float level)
        {
            float halfWidth = shape.HalfWidth;
            float halfHeight = shape.HalfHeight;
            Vector3[] vertices =
            {
                new(area.xMin, level, area.yMax), new(area.xMax, level, area.yMax),
                new(area.xMin, level, area.yMin), new(area.xMax, level, area.yMin)
            };
            Vector2[] uvs = Array.ConvertAll(vertices, vertex => new Vector2(
                (vertex.x + halfWidth) / (halfWidth * 2f), (vertex.z + halfHeight) / (halfHeight * 2f)));
            Mesh mesh = new() { name = $"C3 Edge World Water {area.xMin},{area.yMin}" };
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(new[] { 0, 1, 2, 1, 3, 2 }, 0, calculateBounds: true);
            mesh.UploadMeshData(markNoLongerReadable: false);
            return mesh;
        }

        // A rectangle of one ring, built as the map's terrain chunks are
        // (C3TerrainBuilder.BuildChunkMeshData): four vertices per cell, the
        // cell's four corner materials blended through the alpha atlas.
        internal sealed class Tile
        {
            private readonly float size;
            private readonly float inner;
            private readonly float outer;
            private readonly float coarser;
            private readonly int index;

            internal Tile(Rect area, float size, float inner, float outer, float coarser, int index)
            {
                Area = area;
                this.size = size;
                this.inner = inner;
                this.outer = outer;
                this.coarser = coarser;
                this.index = index;
            }

            internal Rect Area { get; }

            internal float CellSize => size;

            internal C3TerrainBuilder.ChunkMeshData? Data { get; private set; }

            internal float Lowest { get; private set; } = float.MaxValue;

            // Lattice lines across a tile: every cell of the ring, counted out
            // from each side of the map, so every ring's edges lie on the
            // lines of the next, coarser one; across the map they run from
            // its west or south side.
            private static List<float> Lattice(float from, float to, float half, float step)
            {
                List<float> lines = new() { from };
                for (float line = NextLine(from, half, step); line < to - 0.001f; line = NextLine(line, half, step))
                {
                    lines.Add(line);
                }

                lines.Add(to);
                return lines;
            }

            internal static float NextLine(float value, float half, float step)
            {
                if (value >= half - 0.001f)
                {
                    return half + (Mathf.Floor((value - half) / step + 0.001f) + 1f) * step;
                }

                if (value < -half - 0.001f)
                {
                    return -half - (Mathf.Ceil((-half - value) / step - 0.001f) - 1f) * step;
                }

                return Mathf.Min(-half + (Mathf.Floor((value + half) / step + 0.001f) + 1f) * step, half);
            }

            private static (float Low, float High) Bracket(float value, float half, float step)
            {
                float low;
                if (value >= half)
                {
                    low = half + Mathf.Floor((value - half) / step + 0.0001f) * step;
                }
                else if (value <= -half)
                {
                    low = -half - Mathf.Ceil((-half - value) / step - 0.0001f) * step;
                }
                else
                {
                    low = -half + Mathf.Floor((value + half) / step + 0.0001f) * step;
                }

                return (low, NextLine(low, half, step));
            }

            // The ground at a vertex: in the ring's outer band it eases onto
            // the next ring's coarser lattice, which it meets exactly there.
            internal float VertexHeight(C3EdgeWorldShape shape, float x, float z)
            {
                float height = shape.Height(x, z);
                if (coarser <= 0f)
                {
                    return height;
                }

                float morph = Mathf.SmoothStep(0f, 1f,
                    (shape.SquareDistance(x, z) - (outer - MorphCells * size)) / (MorphCells * size));
                return morph <= 0f ? height : Mathf.Lerp(height, Coarse(shape, x, z, coarser), morph);
            }

            private static float Coarse(C3EdgeWorldShape shape, float x, float z, float step)
            {
                (float left, float right) = Bracket(x, shape.HalfWidth, step);
                (float bottom, float top) = Bracket(z, shape.HalfHeight, step);
                float tx = Mathf.Clamp01((x - left) / (right - left));
                float tz = Mathf.Clamp01((z - bottom) / (top - bottom));
                float lower = Mathf.Lerp(shape.Height(left, bottom), shape.Height(right, bottom), tx);
                float upper = Mathf.Lerp(shape.Height(left, top), shape.Height(right, top), tx);
                return Mathf.Lerp(lower, upper, tz);
            }

            internal void Build(
                C3EdgeWorldShape shape,
                C3TerrainMaterialRegistry registry,
                int[] diffuseIndices,
                int[] alphaIndices,
                int ground)
            {
                List<float> xs = Lattice(Area.xMin, Area.xMax, shape.HalfWidth, size);
                List<float> zs = Lattice(Area.yMin, Area.yMax, shape.HalfHeight, size);
                bool[,] inRing = new bool[xs.Count - 1, zs.Count - 1];
                int cellCount = 0;
                for (int i = 0; i + 1 < xs.Count; i++)
                {
                    for (int j = 0; j + 1 < zs.Count; j++)
                    {
                        float distance = shape.SquareDistance((xs[i] + xs[i + 1]) * 0.5f, (zs[j] + zs[j + 1]) * 0.5f);
                        inRing[i, j] = distance > inner && distance < outer;
                        if (inRing[i, j]) cellCount++;
                    }
                }

                if (cellCount == 0)
                {
                    return;
                }

                float[,] heights = new float[xs.Count, zs.Count];
                Vector3[,] normals = new Vector3[xs.Count, zs.Count];
                int[,] materials = new int[xs.Count, zs.Count];
                for (int i = 0; i < xs.Count; i++)
                {
                    for (int j = 0; j < zs.Count; j++)
                    {
                        heights[i, j] = VertexHeight(shape, xs[i], zs[j]);
                        normals[i, j] = shape.Normal(xs[i], zs[j]);
                        (int tile, C3CellSeason shown) = shape.Material(xs[i], zs[j]);
                        int material = registry.Index(tile, shown);
                        materials[i, j] = alphaIndices[material] < 0 || shape.Stamped(xs[i], zs[j])
                            ? ground
                            : material;
                        Lowest = Mathf.Min(Lowest, heights[i, j]);
                    }
                }

                C3TerrainBuilder.ChunkMeshData data = new($"C3 Edge World {index} ({size})", cellCount);
                C3TerrainBuilder.Vertex[] vertices = data.Vertices;
                ushort[] triangles = data.Triangles;
                Vector3 minimum = new(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 maximum = new(float.MinValue, float.MinValue, float.MinValue);
                Vector3[] positions = new Vector3[4];
                Vector3[] cornerNormals = new Vector3[4];
                int[] visible = new int[4];
                int[] sorted = new int[4];
                int[] unique = new int[4];
                int[] diffuseLayerIndices = new int[4];
                int[] alphaLayerIndices = new int[4];
                Vector2[,] diffuseUvs = new Vector2[4, 4];
                Vector2[,] alphaUvs = new Vector2[4, 4];
                int cellIndex = 0;
                for (int j = zs.Count - 2; j >= 0; j--)
                {
                    int top = j + 1;
                    int bottom = j;
                    for (int i = 0; i + 1 < xs.Count; i++)
                    {
                        if (!inRing[i, j]) continue;
                        int left = i;
                        int right = i + 1;
                        // Corners in the vertex order of the map's chunks.
                        positions[0] = new Vector3(xs[right], heights[right, top], zs[top]);
                        positions[1] = new Vector3(xs[left], heights[left, top], zs[top]);
                        positions[2] = new Vector3(xs[right], heights[right, bottom], zs[bottom]);
                        positions[3] = new Vector3(xs[left], heights[left, bottom], zs[bottom]);
                        cornerNormals[0] = normals[right, top];
                        cornerNormals[1] = normals[left, top];
                        cornerNormals[2] = normals[right, bottom];
                        cornerNormals[3] = normals[left, bottom];
                        Vector3 cellNormal = (cornerNormals[0] + cornerNormals[1] + cornerNormals[2] + cornerNormals[3]).normalized;

                        // Materials top-left, bottom-left, top-right,
                        // bottom-right, placed as the map's cells place them.
                        visible[0] = materials[left, top];
                        visible[1] = materials[right, bottom];
                        visible[2] = materials[right, top];
                        visible[3] = materials[left, bottom];
                        for (int corner = 0; corner < visible.Length; corner++)
                        {
                            visible[corner] = C3TerrainBuilder.FilterMaterialIndex(visible[corner], cellNormal, registry);
                        }

                        Array.Copy(visible, sorted, visible.Length);
                        Array.Sort(sorted);
                        int layerCount = 0;
                        foreach (int materialIndex in sorted)
                        {
                            if (layerCount == 0 || unique[layerCount - 1] != materialIndex)
                            {
                                unique[layerCount] = materialIndex;
                                layerCount++;
                            }
                        }

                        byte variant = shape.Variant((xs[left] + xs[right]) * 0.5f, (zs[top] + zs[bottom]) * 0.5f);
                        for (int layer = 0; layer < layerCount; layer++)
                        {
                            int materialIndex = unique[layer];
                            C3TerrainMaterial terrainMaterial = registry.Palette[materialIndex];
                            int mask = C3TerrainBuilder.LayerMask(visible, materialIndex);
                            FillDiffuseUvs(diffuseUvs, layer, terrainMaterial, xs[left], xs[right], zs[top], zs[bottom],
                                shape.HalfHeight);
                            C3TerrainBuilder.FillAlphaUvs(alphaUvs, layer, terrainMaterial,
                                C3TerrainBuilder.EffectiveAlphaMask(layer, mask), variant);
                            diffuseLayerIndices[layer] = diffuseIndices[materialIndex];
                            alphaLayerIndices[layer] = alphaIndices[materialIndex];
                        }

                        for (int layer = layerCount; layer < 4; layer++)
                        {
                            for (int vertex = 0; vertex < 4; vertex++)
                            {
                                diffuseUvs[layer, vertex] = Vector2.zero;
                                alphaUvs[layer, vertex] = Vector2.zero;
                            }

                            diffuseLayerIndices[layer] = 0;
                            alphaLayerIndices[layer] = -1;
                        }

                        uint diffuseIndexData = C3TerrainBuilder.PackIndices(diffuseLayerIndices);
                        uint alphaIndexData = C3TerrainBuilder.PackIndices(alphaLayerIndices);
                        int baseVertex = cellIndex * 4;
                        for (int vertex = 0; vertex < 4; vertex++)
                        {
                            minimum = Vector3.Min(minimum, positions[vertex]);
                            maximum = Vector3.Max(maximum, positions[vertex]);
                            vertices[baseVertex + vertex] = new C3TerrainBuilder.Vertex
                            {
                                Position = positions[vertex],
                                Normal = C3TerrainBuilder.PackNormal(cornerNormals[vertex]),
                                DiffuseUv01 = C3TerrainBuilder.PackHalfs(diffuseUvs[0, vertex], diffuseUvs[1, vertex]),
                                DiffuseUv23 = C3TerrainBuilder.PackHalfs(diffuseUvs[2, vertex], diffuseUvs[3, vertex]),
                                AlphaUv12 = C3TerrainBuilder.PackHalfs(alphaUvs[1, vertex], alphaUvs[2, vertex]),
                                AlphaUv3 = C3TerrainBuilder.PackHalfs(alphaUvs[3, vertex]),
                                DiffuseIndices = diffuseIndexData,
                                AlphaIndices = alphaIndexData
                            };
                        }

                        int firstIndex = cellIndex * 6;
                        triangles[firstIndex] = (ushort)baseVertex;
                        triangles[firstIndex + 1] = (ushort)(baseVertex + 2);
                        triangles[firstIndex + 2] = (ushort)(baseVertex + 1);
                        triangles[firstIndex + 3] = (ushort)(baseVertex + 1);
                        triangles[firstIndex + 4] = (ushort)(baseVertex + 2);
                        triangles[firstIndex + 5] = (ushort)(baseVertex + 3);
                        cellIndex++;
                    }
                }

                data.Bounds = new Bounds((minimum + maximum) * 0.5f, maximum - minimum);
                Data = data;
            }

            // The map's diffuse tiling (C3TerrainBuilder.FillDiffuseUvs) for a
            // cell of any size: whole tiles per map cell, continued across
            // the edge.
            private static void FillDiffuseUvs(Vector2[,] result, int layer, C3TerrainMaterial material,
                float left, float right, float top, float bottom, float halfHeight)
            {
                float tileU = Mathf.Repeat(left, material.Columns);
                float tileV = Mathf.Repeat(top + halfHeight, material.Rows);
                float u0 = tileU / material.Columns;
                float u1 = (tileU + right - left) / material.Columns;
                float topV = 1f - (tileV + 1f) / material.Rows;
                float bottomV = topV + (top - bottom) / material.Rows;
                result[layer, 0] = new Vector2(u1, topV);
                result[layer, 1] = new Vector2(u0, topV);
                result[layer, 2] = new Vector2(u1, bottomV);
                result[layer, 3] = new Vector2(u0, bottomV);
            }
        }
    }
}
