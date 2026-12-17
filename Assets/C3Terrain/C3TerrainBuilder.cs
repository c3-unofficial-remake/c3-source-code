// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Assets;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Terrain
{
    public static class C3TerrainBuilder
    {
        internal const int ChunkCellCount = 64;
        private const int MaximumPreparedChunks = 4;

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly int[] EvenAlphaTiles =
        {
            0x00, 0x02, 0x01, 0x03,
            0x08, 0x0a, 0x09, 0x0b,
            0x04, 0x06, 0x05, 0x07,
            0x0c, 0x0e, 0x0d, 0x0f
        };

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly int[] OddAlphaTiles =
        {
            0x10, 0x12, 0x11, 0x13,
            0x18, 0x1a, 0x19, 0x1b,
            0x14, 0x16, 0x15, 0x17,
            0x1c, 0x1e, 0x1d, 0x1f
        };

        // The match's addons lay their terrain files over the game's.
        internal static async ValueTask<C3TerrainInstance> BuildAsync(
            C3Process process,
            string gameRoot,
            C3Runtime.C3AddonSet addons,
            string mapPath,
            C3TerrainMap terrainMap,
            C3TerrainSeason season,
            Shader shader,
            C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            if (shader == null)
            {
                throw new InvalidOperationException("C3 terrain layer shader is not configured");
            }

            C3Heightmap heightmap = terrainMap.Heightmap;
            // The first build in a process runs the asset stage for its set,
            // seconds of work that held the menu's frame for a map preview.
            C3Assets.C3AssetSet assets = budget == null
                ? C3Assets.C3AssetSet.ForActiveContent(process, gameRoot, addons)
                : await C3Assets.C3AssetSet.ForActiveContentAsync(process, gameRoot, addons, budget.Progress);
            C3TerrainMaterialRegistry registry = budget == null
                ? C3TerrainMaterialRegistry.Load(assets, season)
                : await Task.Run(() => C3TerrainMaterialRegistry.Load(assets, season), cancellationToken);
            (Vector3[] heightNormals, HashSet<int> usedMaterialIndices) = budget == null
                ? PrepareTerrain(heightmap, registry, cancellationToken)
                : await Task.Run(
                    () => PrepareTerrain(heightmap, registry, cancellationToken),
                    cancellationToken);
            C3TerrainTextureSet? textureSet = null;
            Material? material = null;
            List<Mesh> meshes = new();

            try
            {
                textureSet = await C3TerrainTextureSet.CreateAsync(
                    process.Settings.Current,
                    assets,
                    registry,
                    usedMaterialIndices,
                    budget,
                    cancellationToken);
                material = CreateMaterial(textureSet, shader);
                C3ShadowSamplingPattern.Load(assets, process.Settings.Current.ShadowSampling).Apply(material);
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }

                int chunksAcross = (heightmap.Width + ChunkCellCount - 1) / ChunkCellCount;
                int chunksDown = (heightmap.Height + ChunkCellCount - 1) / ChunkCellCount;
                int chunkCount = checked(chunksAcross * chunksDown);
                for (int first = 0; first < chunkCount; first += MaximumPreparedChunks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batchStart = first;
                    int batchCount = Math.Min(MaximumPreparedChunks, chunkCount - first);
                    ChunkMeshData[] data = budget == null
                        ? BuildChunkBatch(batchStart, batchCount)
                        : await Task.Run(
                            () => BuildChunkBatch(batchStart, batchCount),
                            cancellationToken);
                    foreach (ChunkMeshData chunk in data)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        meshes.Add(UploadChunkMesh(chunk));
                        if (budget != null)
                        {
                            await budget.YieldIfExceededAsync(cancellationToken);
                        }
                    }
                }

                ChunkMeshData[] BuildChunkBatch(int first, int count)
                {
                    ChunkMeshData[] data = new ChunkMeshData[count];
                    Parallel.For(0, count, new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = Math.Min(MaximumPreparedChunks, Environment.ProcessorCount)
                    }, index =>
                    {
                        int chunkX = (first + index) % chunksAcross * ChunkCellCount;
                        int chunkY = (first + index) / chunksAcross * ChunkCellCount;
                        data[index] = BuildChunkMeshData(
                            heightmap, heightNormals, registry,
                            textureSet.DiffuseIndices, textureSet.AlphaIndices,
                            chunkX, Math.Min(chunkX + ChunkCellCount, heightmap.Width),
                            chunkY, Math.Min(chunkY + ChunkCellCount, heightmap.Height),
                            cancellationToken);
                    });
                    return data;
                }

                Debug.Log(
                    $"Loaded Cossacks 3 terrain {mapPath}: {heightmap.Width}x{heightmap.Height} cells, " +
                    $"{usedMaterialIndices.Count} materials, height " +
                    $"{heightmap.MinHeight:F2}..{heightmap.MaxHeight:F2}, " +
                    $"collision {terrainMap.NavigationGrid.Width}x{terrainMap.NavigationGrid.Height} " +
                    $"at {terrainMap.NavigationGrid.CellSize:F3} world units");
                return new C3TerrainInstance(
                    process,
                    meshes,
                    material,
                    textureSet,
                    terrainMap, gameRoot, season, assets, registry, usedMaterialIndices, heightNormals);
            }
            catch
            {
                foreach (Mesh mesh in meshes)
                {
                    C3GeneratedObject.Destroy(mesh);
                }

                C3GeneratedObject.Destroy(material);
                textureSet?.Destroy();
                throw;
            }
        }

        internal static ChunkMeshData BuildChunkMeshData(
            C3Heightmap heightmap,
            Vector3[] heightNormals,
            C3TerrainMaterialRegistry registry,
            int[] diffuseTextureIndices,
            int[] alphaTextureIndices,
            int startX,
            int endX,
            int startY,
            int endY,
            CancellationToken cancellationToken)
        {
            int cellCount = checked((endX - startX) * (endY - startY));
            bool seasons = heightmap.HasCellSeasons();
            ChunkMeshData data = new($"C3 Terrain {startX},{startY}", cellCount);
            Vertex[] vertices = data.Vertices;
            ushort[] triangles = data.Triangles;
            Vector3 minimum = new(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 maximum = new(float.MinValue, float.MinValue, float.MinValue);
            Vector3[] positions = new Vector3[4];
            Vector3[] cornerNormals = new Vector3[4];
            int cellIndex = 0;
            float halfWidth = heightmap.Width * 0.5f;
            float halfHeight = heightmap.Height * 0.5f;
            int[] visible = new int[4];
            int[] sorted = new int[4];
            int[] unique = new int[4];
            int[] diffuseLayerIndices = new int[4];
            int[] alphaLayerIndices = new int[4];
            Vector2[,] diffuseUvs = new Vector2[4, 4];
            Vector2[,] alphaUvs = new Vector2[4, 4];

            for (int cellY = startY; cellY < endY; cellY++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int topDataY = heightmap.Height - cellY;
                int bottomDataY = topDataY - 1;
                float sourceWorldY = halfHeight - cellY;
                // Reflect C3's right-handed world into Unity's left-handed world.
                float topZ = sourceWorldY;
                float bottomZ = topZ - 1f;

                for (int cellX = startX; cellX < endX; cellX++)
                {
                    int leftDataX = cellX;
                    int rightDataX = cellX + 1;
                    float leftX = cellX - halfWidth;
                    float rightX = leftX + 1f;
                    int baseVertex = cellIndex * 4;
                    Vector3 normal0 = GetNormal(heightmap, heightNormals, rightDataX, topDataY);
                    Vector3 normal1 = GetNormal(heightmap, heightNormals, leftDataX, topDataY);
                    Vector3 normal2 = GetNormal(heightmap, heightNormals, rightDataX, bottomDataY);
                    Vector3 normal3 = GetNormal(heightmap, heightNormals, leftDataX, bottomDataY);
                    Vector3 cellNormal = (normal0 + normal1 + normal2 + normal3).normalized;

                    C3TerrainCell cell = heightmap.GetCell(cellX, cellY);
                    visible[0] = CornerMaterial(heightmap, registry, cellX, cellY, 0, seasons);
                    visible[1] = CornerMaterial(heightmap, registry, cellX, cellY, 3, seasons);
                    visible[2] = CornerMaterial(heightmap, registry, cellX, cellY, 2, seasons);
                    visible[3] = CornerMaterial(heightmap, registry, cellX, cellY, 1, seasons);
                    for (int index = 0; index < visible.Length; index++)
                    {
                        visible[index] = FilterMaterialIndex(visible[index], cellNormal, registry);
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
                    layerCount = WithoutHolesUnderGround(unique, layerCount, alphaTextureIndices);

                    for (int layer = 0; layer < layerCount; layer++)
                    {
                        int materialIndex = unique[layer];
                        C3TerrainMaterial terrainMaterial = registry.Palette[materialIndex];
                        int mask = LayerMask(visible, materialIndex);
                        FillDiffuseUvs(
                            diffuseUvs,
                            layer,
                            terrainMaterial,
                            leftX,
                            sourceWorldY,
                            heightmap.Height);
                        FillAlphaUvs(
                            alphaUvs,
                            layer,
                            terrainMaterial,
                            EffectiveAlphaMask(layer, mask),
                            cell.Variant);
                        diffuseLayerIndices[layer] = diffuseTextureIndices[materialIndex];
                        alphaLayerIndices[layer] = alphaTextureIndices[materialIndex];
                    }

                    // A missing layer gets no alpha texture: the shader skips it
                    // like an alphanull overlay.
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

                    positions[0] = new Vector3(rightX, heightmap.GetHeight(rightDataX, topDataY), topZ);
                    positions[1] = new Vector3(leftX, heightmap.GetHeight(leftDataX, topDataY), topZ);
                    positions[2] = new Vector3(rightX, heightmap.GetHeight(rightDataX, bottomDataY), bottomZ);
                    positions[3] = new Vector3(leftX, heightmap.GetHeight(leftDataX, bottomDataY), bottomZ);
                    cornerNormals[0] = normal0;
                    cornerNormals[1] = normal1;
                    cornerNormals[2] = normal2;
                    cornerNormals[3] = normal3;
                    uint diffuseIndexData = PackIndices(diffuseLayerIndices);
                    uint alphaIndexData = PackIndices(alphaLayerIndices);
                    for (int vertex = 0; vertex < 4; vertex++)
                    {
                        minimum = Vector3.Min(minimum, positions[vertex]);
                        maximum = Vector3.Max(maximum, positions[vertex]);
                        // Layer 0 is never blended, so it has no alpha UV.
                        vertices[baseVertex + vertex] = new Vertex
                        {
                            Position = positions[vertex],
                            Normal = PackNormal(cornerNormals[vertex]),
                            DiffuseUv01 = PackHalfs(diffuseUvs[0, vertex], diffuseUvs[1, vertex]),
                            DiffuseUv23 = PackHalfs(diffuseUvs[2, vertex], diffuseUvs[3, vertex]),
                            AlphaUv12 = PackHalfs(alphaUvs[1, vertex], alphaUvs[2, vertex]),
                            AlphaUv3 = PackHalfs(alphaUvs[3, vertex]),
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
            return data;
        }

        internal static (Vector3[] Normals, HashSet<int> Materials) PrepareTerrain(
            C3Heightmap heightmap,
            C3TerrainMaterialRegistry registry,
            CancellationToken cancellationToken)
        {
            Vector3[] normals = CalculateHeightNormals(heightmap, cancellationToken);
            HashSet<int> materials = CollectUsedMaterialIndices(heightmap, registry, cancellationToken);
            return (normals, materials);
        }

        private static HashSet<int> CollectUsedMaterialIndices(
            C3Heightmap heightmap,
            C3TerrainMaterialRegistry registry,
            CancellationToken cancellationToken)
        {
            // Palette entries are dense, so mark each entry once instead of
            // hashing four material indices for every terrain cell.
            bool[] usedFlags = new bool[registry.Palette.Count];
            HashSet<int> used = new() { registry.DefaultMaterialIndex };
            // A steep corner falls back to its palette's default (FilterMaterialIndex).
            if (heightmap.HasCellSeasons())
            {
                used.Add(registry.DefaultOf(0));
                used.Add(registry.DefaultOf(registry.Palette.Count - 1));
            }
            for (int x = 0; x < heightmap.Width; x++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int y = 0; y < heightmap.Height; y++)
                {
                    C3TerrainCell cell = heightmap.GetCell(x, y);
                    usedFlags[registry.Index(cell.Material0, heightmap.Shown(cell.Season))] = true;
                    usedFlags[registry.Index(cell.Material1, heightmap.Shown(cell.Season))] = true;
                    usedFlags[registry.Index(cell.Material2, heightmap.Shown(cell.Season))] = true;
                    usedFlags[registry.Index(cell.Material3, heightmap.Shown(cell.Season))] = true;
                }
            }

            for (int index = 0; index < usedFlags.Length; index++)
            {
                if (usedFlags[index])
                {
                    used.Add(index);
                }
            }

            return used;
        }

        // A hole tile (alphanull, no alpha slice) opens only the cells it
        // fills. Sorted under a ground tile it would be the cell's base, and
        // the cell would open wherever that tile's transition fades: past the
        // model standing in the hole, as black. Above a ground tile it
        // already shows nothing.
        private static int WithoutHolesUnderGround(int[] unique, int layerCount, int[] alphaTextureIndices)
        {
            int kept = 0;
            for (int layer = 0; layer < layerCount; layer++)
                if (alphaTextureIndices[unique[layer]] >= 0) unique[kept++] = unique[layer];
            return kept == 0 ? layerCount : kept;
        }

        // The tile a cell's corner shows, as a palette index; corners run
        // top-left, bottom-left, top-right, bottom-right, cells rows from the
        // north. Where cells showing other seasons meet at the corner's point
        // (C3Heightmap.Shown), the point shows the one most of them do (a tie
        // the higher BlendRank) with the tile a cell of it has there: a cell
        // by a border takes the other side's tile at its border corners, and
        // the tiles blend across the border as they do within one season.
        internal static int CornerMaterial(C3Heightmap heightmap, C3TerrainMaterialRegistry registry, int x, int y,
            int corner, bool seasons)
        {
            C3TerrainCell cell = heightmap.GetCell(x, y);
            C3CellSeason own = heightmap.Shown(cell.Season);
            if (!seasons) return registry.Index(Corner(cell, corner), own);
            int vx = x + corner / 2, vy = y + corner % 2;
            int x0 = Math.Max(vx - 1, 0), x1 = Math.Min(vx, heightmap.Width - 1);
            int y0 = Math.Max(vy - 1, 0), y1 = Math.Min(vy, heightmap.Height - 1);
            // The cells round the point and the seasons they show.
            Span<C3CellSeason> shownBy = stackalloc C3CellSeason[4];
            Span<int> cellX = stackalloc int[4], cellY = stackalloc int[4];
            int around = 0;
            bool alike = true;
            for (int cy = y0; cy <= y1; cy++)
                for (int cx = x0; cx <= x1; cx++)
                {
                    shownBy[around] = heightmap.Shown(heightmap.GetCell(cx, cy).Season);
                    alike &= shownBy[around] == own;
                    cellX[around] = cx;
                    cellY[around++] = cy;
                }
            if (alike) return registry.Index(Corner(cell, corner), own);
            C3CellSeason shown = own;
            int shownCount = 0;
            for (int index = 0; index < around; index++)
            {
                int count = 0;
                for (int other = 0; other < around; other++)
                    if (shownBy[other] == shownBy[index]) count++;
                if (count > shownCount || count == shownCount && BlendRank(shownBy[index]) > BlendRank(shown))
                {
                    shown = shownBy[index];
                    shownCount = count;
                }
            }
            if (shown == own) return registry.Index(Corner(cell, corner), own);
            for (int index = 0; index < around; index++)
                if (shownBy[index] == shown)
                    return registry.Index(Corner(heightmap.GetCell(cellX[index], cellY[index]),
                        (vx - cellX[index]) * 2 + vy - cellY[index]), shown);
            return registry.Index(Corner(cell, corner), own);
        }

        private static byte Corner(C3TerrainCell cell, int corner) => corner switch
        {
            0 => cell.Material0,
            1 => cell.Material1,
            2 => cell.Material2,
            _ => cell.Material3
        };

        // Which season a corner point shows where as many cells of two meet:
        // snow and sand over the green, so a border sits on the same side
        // whichever cell draws it.
        private static int BlendRank(C3CellSeason season) => season switch
        {
            C3CellSeason.Winter => 5,
            C3CellSeason.Desert => 4,
            C3CellSeason.Autumn => 3,
            C3CellSeason.Spring => 2,
            C3CellSeason.Summer => 1,
            _ => 0
        };

        internal static int NormalizeMaterialIndex(
            int materialIndex,
            C3TerrainMaterialRegistry registry)
        {
            return registry.Index(materialIndex, C3CellSeason.Map);
        }

        internal static int FilterMaterialIndex(
            int materialIndex,
            Vector3 normal,
            C3TerrainMaterialRegistry registry)
        {
            C3TerrainMaterial material = registry.Palette[materialIndex];
            if (!material.Steep)
            {
                return materialIndex;
            }

            if (material.AngleZ != 0f)
            {
                float minimum = Mathf.Sin(material.AngleZ * Mathf.Deg2Rad);
                return Mathf.Abs(normal.z) < minimum
                    ? registry.DefaultOf(materialIndex)
                    : materialIndex;
            }

            if (material.AngleX != 0f)
            {
                float minimum = Mathf.Sin(material.AngleX * Mathf.Deg2Rad);
                return Mathf.Abs(normal.x) < minimum
                    ? registry.DefaultOf(materialIndex)
                    : materialIndex;
            }

            return materialIndex;
        }

        internal static int LayerMask(int[] visible, int materialIndex)
        {
            int mask = 0;
            if (visible[0] == materialIndex)
            {
                mask |= 0x8;
            }

            if (visible[2] == materialIndex)
            {
                mask |= 0x4;
            }

            if (visible[3] == materialIndex)
            {
                mask |= 0x2;
            }

            if (visible[1] == materialIndex)
            {
                mask |= 0x1;
            }

            return mask;
        }

        internal static int EffectiveAlphaMask(int layerIndex, int mask)
        {
            int cornerMask = mask & 0x0f;
            return layerIndex == 0 || cornerMask == 0x0f ? 0 : cornerMask;
        }

        private static void FillDiffuseUvs(
            Vector2[,] result,
            int layer,
            C3TerrainMaterial material,
            float worldX,
            float worldY,
            int terrainHeight)
        {
            float tileU = Mathf.Repeat(worldX, material.Columns);
            float tileV = Mathf.Repeat(worldY + terrainHeight * 0.5f, material.Rows);
            float u0 = tileU / material.Columns;
            float u1 = (tileU + 1f) / material.Columns;
            float topV = 1f - (tileV + 1f) / material.Rows;
            float bottomV = 1f - tileV / material.Rows;
            result[layer, 0] = new Vector2(u1, topV);
            result[layer, 1] = new Vector2(u0, topV);
            result[layer, 2] = new Vector2(u1, bottomV);
            result[layer, 3] = new Vector2(u0, bottomV);
        }

        internal static void FillAlphaUvs(
            Vector2[,] result,
            int layer,
            C3TerrainMaterial material,
            int alphaMask,
            byte variant)
        {
            bool applyOffset = alphaMask == 0;
            float offsetX = applyOffset ? material.TileXOffset : 0f;
            float offsetY = applyOffset ? material.TileYOffset : 0f;
            int[] tiles = (variant & 1) == 0 ? EvenAlphaTiles : OddAlphaTiles;
            int tile = tiles[alphaMask & 0x0f];
            int x = tile / material.AlphaRows * material.AlphaTileSize;
            int y = (material.AlphaRows - 1 - tile % material.AlphaRows) *
                material.AlphaTileSize;
            float atlasWidth = material.AlphaTileSize * material.AlphaColumns;
            float atlasHeight = material.AlphaTileSize * material.AlphaRows;
            float ax = x / atlasWidth;
            float ay = y / atlasHeight;
            float aw = material.AlphaTileSize / atlasWidth;
            float ah = material.AlphaTileSize / atlasHeight;
            float top = ay + offsetY;
            float bottom = ay + ah - offsetY;
            result[layer, 0] = new Vector2(ax + offsetX, top);
            result[layer, 1] = new Vector2(ax + aw - offsetX, top);
            result[layer, 2] = new Vector2(ax + offsetX, bottom);
            result[layer, 3] = new Vector2(ax + aw - offsetX, bottom);
        }

        // Half floats hold the UVs exactly: diffuse UVs are fractions of
        // power-of-two tile counts, and blended layers sample whole tiles of
        // a power-of-two alpha atlas (only layer 0 takes the tile offset, and
        // its alpha is never sampled). Point-sampled alpha flips texels on
        // any rounding, as 16-bit unorms showed.
        internal static ulong PackHalfs(Vector2 first, Vector2 second)
        {
            return PackHalfs(first) | (ulong)PackHalfs(second) << 32;
        }

        internal static uint PackHalfs(Vector2 uv)
        {
            return Mathf.FloatToHalf(uv.x) | (uint)Mathf.FloatToHalf(uv.y) << 16;
        }

        internal static ulong PackNormal(Vector3 normal)
        {
            return Snorm16(normal.x) | (ulong)Snorm16(normal.y) << 16 | (ulong)Snorm16(normal.z) << 32;
        }

        private static ushort Snorm16(float value)
        {
            return unchecked((ushort)(short)Mathf.RoundToInt(Mathf.Clamp(value, -1f, 1f) * short.MaxValue));
        }

        // Texture slices are bytes (C3TerrainTextureSet caps them); a negative
        // alpha slice, alphanull or a missing layer, becomes NoAlphaSlice.
        internal static uint PackIndices(int[] indices)
        {
            uint packed = 0;
            for (int layer = 0; layer < 4; layer++)
                packed |= (uint)(indices[layer] < 0 ? C3TerrainTextureSet.NoAlphaSlice : indices[layer]) << (layer * 8);
            return packed;
        }

        private static Vector3[] CalculateHeightNormals(
            C3Heightmap heightmap,
            CancellationToken cancellationToken)
        {
            Vector3[] normals = new Vector3[(heightmap.Width + 1) * (heightmap.Height + 1)];
            Parallel.For(0, heightmap.Height + 1, new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(MaximumPreparedChunks, Environment.ProcessorCount)
            }, y =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                CalculateHeightNormals(heightmap, normals, y, 0, heightmap.Width);
            });

            return normals;
        }

        // One row's normals, from vertex left to right inclusive.
        internal static void CalculateHeightNormals(C3Heightmap heightmap, Vector3[] normals, int y, int from, int to)
        {
            for (int x = from; x <= to; x++)
            {
                int left = Math.Max(x - 1, 0);
                int right = Math.Min(x + 1, heightmap.Width);
                int bottom = Math.Max(y - 1, 0);
                int top = Math.Min(y + 1, heightmap.Height);
                float gradientX =
                    (heightmap.GetHeight(right, y) - heightmap.GetHeight(left, y)) /
                    Math.Max(right - left, 1);
                float gradientY =
                    (heightmap.GetHeight(x, top) - heightmap.GetHeight(x, bottom)) /
                    Math.Max(top - bottom, 1);
                normals[y * (heightmap.Width + 1) + x] =
                    new Vector3(-gradientX, 1f, -gradientY).normalized;
            }
        }

        private static Vector3 GetNormal(
            C3Heightmap heightmap,
            Vector3[] normals,
            int x,
            int y)
        {
            return normals[y * (heightmap.Width + 1) + x];
        }

        private static Material CreateMaterial(
            C3TerrainTextureSet textureSet,
            Shader shader)
        {
            Material material = new(shader)
            {
                name = "C3 Terrain Material"
            };
            material.SetTexture("_DiffuseTextures", textureSet.DiffuseTextures);
            material.SetTexture("_AlphaTextures", textureSet.AlphaTextures);
            return material;
        }

        internal static Mesh UploadChunkMesh(ChunkMeshData data, bool readable = false)
        {
            Mesh mesh = new() { name = data.Name };
            try
            {
                UploadChunkMesh(mesh, data, readable);
                return mesh;
            }
            catch
            {
                C3GeneratedObject.Destroy(mesh);
                throw;
            }
        }

        internal static void UploadChunkMesh(Mesh mesh, ChunkMeshData data, bool readable = false)
        {
            mesh.name = data.Name;
            mesh.SetVertexBufferParams(data.Vertices.Length, VertexLayout);
            mesh.SetVertexBufferData(data.Vertices, 0, 0, data.Vertices.Length);
            mesh.SetIndexBufferParams(data.Triangles.Length, IndexFormat.UInt16);
            mesh.SetIndexBufferData(data.Triangles, 0, 0, data.Triangles.Length);
            mesh.subMeshCount = 1;
            mesh.SetSubMesh(0, new SubMeshDescriptor(0, data.Triangles.Length)
            {
                bounds = data.Bounds,
                vertexCount = data.Vertices.Length
            }, MeshUpdateFlags.DontRecalculateBounds);
            mesh.bounds = data.Bounds;
            // Nothing reads terrain geometry back: heights come from the heightmap.
            // An edited chunk stays readable to take its patches.
            mesh.UploadMeshData(markNoLongerReadable: !readable);
        }

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly VertexAttributeDescriptor[] VertexLayout =
        {
            new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.Normal, VertexAttributeFormat.SNorm16, 4),
            new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float16, 4),
            new(VertexAttribute.TexCoord1, VertexAttributeFormat.Float16, 4),
            new(VertexAttribute.TexCoord2, VertexAttributeFormat.Float16, 4),
            new(VertexAttribute.TexCoord3, VertexAttributeFormat.Float16, 2),
            new(VertexAttribute.TexCoord4, VertexAttributeFormat.UInt8, 4),
            new(VertexAttribute.TexCoord5, VertexAttributeFormat.UInt8, 4)
        };

        // Matches VertexLayout and the terrain shader's Attributes.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct Vertex
        {
            public Vector3 Position;
            public ulong Normal;
            public ulong DiffuseUv01;
            public ulong DiffuseUv23;
            public ulong AlphaUv12;
            public uint AlphaUv3;
            public uint DiffuseIndices;
            public uint AlphaIndices;
        }

        internal sealed class ChunkMeshData
        {
            internal ChunkMeshData(string name, int cellCount)
            {
                Name = name;
                Vertices = new Vertex[checked(cellCount * 4)];
                Triangles = new ushort[checked(cellCount * 6)];
            }

            internal string Name { get; }
            internal Vertex[] Vertices { get; }
            internal ushort[] Triangles { get; }
            internal Bounds Bounds { get; set; }
        }

    }

    public sealed class C3TerrainInstance
    {
        private readonly C3Process process;
        private readonly Mesh[] meshes;
        // The vertex normals the chunks were built with, kept for patches.
        private Vector3[] normals;
        private readonly Material material;
        private C3TerrainTextureSet textureSet;
        private readonly C3TerrainMap terrainMap;
        private readonly string gameRoot;
        private C3TerrainMaterialRegistry registry;
        private IReadOnlyCollection<int> usedMaterialIndices;
        private readonly C3TerrainSeason season;
        private C3Assets.C3AssetSet assets;
        private C3SettingsValues appliedSettings;

        // The files the terrain was built from, the match's addons' included.
        internal C3Assets.C3AssetSet Assets => assets;

        internal C3TerrainInstance(
            C3Process process,
            IReadOnlyList<Mesh> meshes,
            Material material,
            C3TerrainTextureSet textureSet,
            C3TerrainMap terrainMap, string gameRoot, C3TerrainSeason season,
            C3Assets.C3AssetSet assets, C3TerrainMaterialRegistry registry,
            IReadOnlyCollection<int> usedMaterialIndices, Vector3[] normals)
        {
            this.process = process;
            this.meshes = meshes.ToArray();
            this.normals = normals;
            this.material = material;
            this.textureSet = textureSet;
            this.terrainMap = terrainMap;
            this.gameRoot = gameRoot;
            this.season = season;
            this.assets = assets;
            this.registry = registry;
            this.usedMaterialIndices = usedMaterialIndices;
            appliedSettings = process.Settings.Current;
            foreach (Mesh mesh in meshes)
            {
                C3GeneratedObject.Mark(mesh);
            }

            C3GeneratedObject.Mark(material);
            textureSet.MarkGenerated();
            process.Settings.Changed += ApplyGraphics;
            process.Install.Overrides.Changed += ReloadAssets;
        }

        public C3Heightmap Heightmap => terrainMap.Heightmap;
        public C3TerrainSeason Season => season;

        internal IReadOnlyList<Mesh> Meshes => meshes;

        internal Material Material => material;

        internal C3TerrainTextureSet TextureSet => textureSet;

        internal C3TerrainMaterialRegistry Registry => registry;

        private void ApplyGraphics()
        {
            C3SettingsValues next = process.Settings.Current;
            if (next.TextureQuality != appliedSettings.TextureQuality)
            {
                C3TerrainTextureSet replacement = C3TerrainTextureSet.CreateAsync(next, assets, registry,
                    usedMaterialIndices, null, CancellationToken.None).GetAwaiter().GetResult();
                replacement.MarkGenerated();
                material.SetTexture("_DiffuseTextures", replacement.DiffuseTextures);
                material.SetTexture("_AlphaTextures", replacement.AlphaTextures);
                C3TerrainTextureSet previous = textureSet;
                textureSet = replacement;
                previous.Destroy();
            }
            if (next.ShadowSampling != appliedSettings.ShadowSampling)
                C3ShadowSamplingPattern.Load(assets, next.ShadowSampling).Apply(material);
            process.Graphics.ApplyTextureFiltering(textureSet.DiffuseTextures);
            appliedSettings = next;
        }

        // The season's tiles the editor paints, by palette index.
        public IReadOnlyList<(int Index, string Name)> PaintableMaterials()
        {
            var tiles = new List<(int, string)>();
            for (int index = 0; index < registry.MapSize; index++)
            {
                C3TerrainMaterial tile = registry.Palette[registry.MapOffset + index];
                if (tile.Paintable) tiles.Add((index, tile.Name));
            }
            return tiles;
        }

        // A tile's picture for the editor's picker: a small mip of its diffuse texture.
        public Texture TilePreview(int index)
        {
            if (previews.TryGetValue(index, out Texture2D preview)) return preview;
            Texture2D source = C3TerrainTextureSet.LoadDds(assets.File(registry.Palette[registry.MapOffset + index].DiffuseTexturePath));
            int mip = 0;
            while (mip + 1 < source.mipmapCount && Math.Max(source.width, source.height) >> mip > PreviewSize) mip++;
            int width = Math.Max(1, source.width >> mip), height = Math.Max(1, source.height >> mip);
            preview = C3GeneratedObject.Mark(new Texture2D(width, height, source.format, false));
            Graphics.CopyTexture(source, 0, mip, preview, 0, 0);
            C3GeneratedObject.Destroy(source);
            previews[index] = preview;
            return preview;
        }

        private const int PreviewSize = 64;
        private readonly Dictionary<int, Texture2D> previews = new();

        // A paint brought these cells' tiles: the texture set takes the ones
        // it lacks, and every chunk the slices that renumbers.
        internal void UseMaterials(IEnumerable<C3TerrainCell> painted)
        {
            var next = new HashSet<int>(usedMaterialIndices)
            {
                // A steep corner falls back to its palette's default (FilterMaterialIndex).
                registry.DefaultOf(0), registry.DefaultOf(registry.Palette.Count - 1)
            };
            foreach (C3TerrainCell cell in painted)
            {
                next.Add(registry.Index(cell.Material0, terrainMap.Heightmap.Shown(cell.Season)));
                next.Add(registry.Index(cell.Material1, terrainMap.Heightmap.Shown(cell.Season)));
                next.Add(registry.Index(cell.Material2, terrainMap.Heightmap.Shown(cell.Season)));
                next.Add(registry.Index(cell.Material3, terrainMap.Heightmap.Shown(cell.Season)));
            }
            if (next.Count == usedMaterialIndices.Count) return;
            C3TerrainTextureSet replacement = C3TerrainTextureSet.CreateAsync(process.Settings.Current, assets, registry, next, null,
                CancellationToken.None).GetAwaiter().GetResult();
            replacement.MarkGenerated();
            RebuildChunks(registry, normals, replacement.DiffuseIndices, replacement.AlphaIndices);
            material.SetTexture("_DiffuseTextures", replacement.DiffuseTextures);
            material.SetTexture("_AlphaTextures", replacement.AlphaTextures);
            C3TerrainTextureSet previous = textureSet;
            textureSet = replacement;
            usedMaterialIndices = next;
            previous.Destroy();
        }

        private void ReloadAssets()
        {
            if (!assets.HasAssetChanges(process)) return;

            C3Assets.C3AssetSet nextAssets = C3Assets.C3AssetSet.ForActiveContent(process, gameRoot, assets.Addons);
            C3ShadowSamplingPattern shadowPattern = C3ShadowSamplingPattern.Load(nextAssets, process.Settings.Current.ShadowSampling);
            C3TerrainMaterialRegistry nextRegistry = C3TerrainMaterialRegistry.Load(nextAssets, season);
            (Vector3[] normals, HashSet<int> nextUsedMaterialIndices) = C3TerrainBuilder.PrepareTerrain(
                terrainMap.Heightmap,
                nextRegistry,
                CancellationToken.None);
            C3TerrainTextureSet replacement = C3TerrainTextureSet.CreateAsync(
                process.Settings.Current,
                nextAssets,
                nextRegistry,
                nextUsedMaterialIndices,
                null,
                CancellationToken.None).GetAwaiter().GetResult();
            try
            {
                replacement.MarkGenerated();
                RebuildChunks(nextRegistry, normals, replacement.DiffuseIndices, replacement.AlphaIndices);
                this.normals = normals;
                material.SetTexture("_DiffuseTextures", replacement.DiffuseTextures);
                material.SetTexture("_AlphaTextures", replacement.AlphaTextures);
                C3TerrainTextureSet previous = textureSet;
                textureSet = replacement;
                shadowPattern.Apply(material);
                registry = nextRegistry;
                usedMaterialIndices = nextUsedMaterialIndices;
                assets = nextAssets;
                appliedSettings = process.Settings.Current;
                previous.Destroy();
            }
            catch
            {
                replacement.Destroy();
                throw;
            }
        }

        // Rewrites the registered meshes in place, so their renderers keep
        // them. An uploaded chunk is no longer readable: its vertices go
        // straight to its GPU buffer, as the chunk keeps its cells, triangles
        // and bounds; heights do not change here.
        internal void RebuildChunks(
            C3TerrainMaterialRegistry nextRegistry,
            Vector3[] normals,
            int[] diffuseIndices,
            int[] alphaIndices)
        {
            int chunksAcross = (terrainMap.Heightmap.Width + C3TerrainBuilder.ChunkCellCount - 1) /
                C3TerrainBuilder.ChunkCellCount;
            for (int index = 0; index < meshes.Length; index++)
            {
                int chunkX = index % chunksAcross * C3TerrainBuilder.ChunkCellCount;
                int chunkY = index / chunksAcross * C3TerrainBuilder.ChunkCellCount;
                C3TerrainBuilder.ChunkMeshData data = C3TerrainBuilder.BuildChunkMeshData(
                    terrainMap.Heightmap,
                    normals,
                    nextRegistry,
                    diffuseIndices,
                    alphaIndices,
                    chunkX,
                    Math.Min(chunkX + C3TerrainBuilder.ChunkCellCount, terrainMap.Heightmap.Width),
                    chunkY,
                    Math.Min(chunkY + C3TerrainBuilder.ChunkCellCount, terrainMap.Heightmap.Height),
                    CancellationToken.None);
                Mesh mesh = meshes[index];
                if (mesh.isReadable)
                {
                    C3TerrainBuilder.UploadChunkMesh(mesh, data, readable: true);
                    continue;
                }
                using GraphicsBuffer vertices = mesh.GetVertexBuffer(0);
                vertices.SetData(data.Vertices);
            }
        }

        // After a terrain patch changed the heights of a rectangle of
        // vertices (inclusive): their neighbours' normals and the cells
        // those touch. A chunk's first patch gives it a new mesh that stays
        // readable (uploaded meshes no longer are); later ones rewrite only
        // the touched cells' vertices in it. Returns the touched chunks, with
        // the old mesh where one was replaced: the caller draws the new one
        // and destroys the old.
        internal List<(int Chunk, Mesh? Old)> RebuildArea(int fromX, int fromY, int toX, int toY)
        {
            C3Heightmap heightmap = terrainMap.Heightmap;
            for (int y = Math.Max(fromY - 1, 0); y <= Math.Min(toY + 1, heightmap.Height); y++)
                C3TerrainBuilder.CalculateHeightNormals(heightmap, normals, y, Math.Max(fromX - 1, 0),
                    Math.Min(toX + 1, heightmap.Width));
            int size = C3TerrainBuilder.ChunkCellCount;
            int chunksAcross = (heightmap.Width + size - 1) / size;
            // Cells count rows from the north (C3TerrainBuilder.BuildChunkMeshData).
            int cellX0 = Math.Max(fromX - 2, 0), cellX1 = Math.Min(toX + 1, heightmap.Width - 1);
            int cellY0 = Math.Max(heightmap.Height - 1 - (toY + 1), 0);
            int cellY1 = Math.Min(heightmap.Height - 1 - (fromY - 2), heightmap.Height - 1);
            var chunks = new List<(int Chunk, RectInt Chunked, RectInt Cells)>();
            for (int row = cellY0 / size; row <= cellY1 / size; row++)
            {
                for (int column = cellX0 / size; column <= cellX1 / size; column++)
                {
                    var chunked = new RectInt(column * size, row * size, Math.Min(size, heightmap.Width - column * size),
                        Math.Min(size, heightmap.Height - row * size));
                    int chunk = row * chunksAcross + column;
                    RectInt cells = meshes[chunk].isReadable
                        ? new RectInt(Math.Max(cellX0, chunked.xMin), Math.Max(cellY0, chunked.yMin),
                            Math.Min(cellX1 + 1, chunked.xMax) - Math.Max(cellX0, chunked.xMin),
                            Math.Min(cellY1 + 1, chunked.yMax) - Math.Max(cellY0, chunked.yMin))
                        : chunked;
                    chunks.Add((chunk, chunked, cells));
                }
            }
            var data = new C3TerrainBuilder.ChunkMeshData[chunks.Count];
            Parallel.For(0, data.Length, index =>
            {
                RectInt cells = chunks[index].Cells;
                data[index] = C3TerrainBuilder.BuildChunkMeshData(heightmap, normals, registry, textureSet.DiffuseIndices,
                    textureSet.AlphaIndices, cells.xMin, cells.xMax, cells.yMin, cells.yMax, CancellationToken.None);
            });
            var rebuilt = new List<(int, Mesh?)>(data.Length);
            for (int index = 0; index < data.Length; index++)
            {
                (int chunk, RectInt chunked, RectInt cells) = chunks[index];
                Mesh mesh = meshes[chunk];
                if (!mesh.isReadable)
                {
                    meshes[chunk] = C3GeneratedObject.Mark(C3TerrainBuilder.UploadChunkMesh(data[index], readable: true));
                    rebuilt.Add((chunk, mesh));
                    continue;
                }
                // Cells run row by row through the chunk, four vertices each.
                for (int row = 0; row < cells.height; row++)
                    mesh.SetVertexBufferData(data[index].Vertices, row * cells.width * 4,
                        ((cells.yMin + row - chunked.yMin) * chunked.width + cells.xMin - chunked.xMin) * 4, cells.width * 4,
                        0, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                Bounds bounds = mesh.bounds;
                bounds.Encapsulate(data[index].Bounds);
                mesh.bounds = bounds;
                rebuilt.Add((chunk, null));
            }
            return rebuilt;
        }

        public void Destroy()
        {
            process.Settings.Changed -= ApplyGraphics;
            process.Install.Overrides.Changed -= ReloadAssets;
            foreach (Mesh mesh in meshes)
            {
                C3GeneratedObject.Destroy(mesh);
            }

            C3GeneratedObject.Destroy(material);
            textureSet.Destroy();
            foreach (Texture2D preview in previews.Values) C3GeneratedObject.Destroy(preview);
        }
    }
}
