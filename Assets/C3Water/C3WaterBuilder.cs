// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Presentation;
using C3Assets;
using C3Terrain;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Water
{
    public static class C3WaterBuilder
    {
        private const float BatchChunkSize = 64f;
        // The Windows install's water program; the Linux one fades over 0.5.
        private const float CoastFadeDepth = 0.57f;
        private const uint WaterRenderingLayerMask = 1u << 31;
        internal static readonly Vector4 WaveParams = new(0.2f, 3f, -1.5f, 0f);

        internal static async ValueTask<C3WaterInstance> BuildAsync(
            C3Process process,
            string gameRoot,
            string mapPath,
            C3WaterMap map,
            C3Heightmap heightmap,
            Shader waterShader,
            C3FrameBudget? budget,
            CancellationToken cancellationToken,
            bool publishSurface = true,
            float? surfaceOffset = null)
        {
            // A map without water still gets the water's material, so the
            // editor can paint some (C3WaterInstance.SetFields).
            if (map.Fields.Count == 0) Debug.Log($"Cossacks 3 map {Path.GetFileName(mapPath)} has no water fields");
            Shader shader = waterShader != null ? waterShader : Shader.Find("C3/Water");
            if (shader == null)
            {
                throw new InvalidOperationException("The C3 water shader is not available");
            }

            C3Assets.C3AssetSet waterCatalog = C3Assets.C3AssetSet.ForActiveGameRoot(process, gameRoot);
            C3WaterConfiguration configuration = C3WaterCatalog.Load(
                waterCatalog,
                map.CurrentWaterIndex);
            float waterOffset = surfaceOffset ?? configuration.Water.Offset;
            Texture2D? diffuseTexture = null;
            Texture2D? waveTexture = null;
            Texture2D? heightTexture = null;
            Material? material = null;
            List<Mesh> meshes = new();
            List<(Vector2Int, int)> chunks = new();
            var shoreCells = new HashSet<Vector2Int>();
            try
            {
                string diffusePath = waterCatalog.File(
                    configuration.DiffuseTexture.Path);
                diffuseTexture = ReadTexture(
                    process.Graphics,
                    diffusePath,
                    configuration.DiffuseTexture);
                string wavePath = waterCatalog.File(
                    configuration.WaveTexture.Path);
                waveTexture = ReadTexture(process.Graphics, wavePath, configuration.WaveTexture);
                heightTexture = await CreateHeightTextureAsync(
                    heightmap,
                    budget,
                    cancellationToken);
                material = CreateMaterial(
                    shader,
                    configuration.Water,
                    diffuseTexture,
                    waveTexture,
                    heightTexture,
                    heightmap);

                Dictionary<Vector2Int, WaterMeshBatch> batches = await BuildBatchesAsync(
                    map.Fields,
                    waterOffset,
                    heightmap,
                    budget,
                    cancellationToken,
                    configuration.Water.HeightMapEnabled, shoreCells);
                foreach ((Vector2Int coordinate, WaterMeshBatch batch) in batches)
                {
                    Mesh mesh = batch.CreateMesh(coordinate);
                    meshes.Add(mesh);
                    chunks.Add((coordinate, batch.Signature));
                    if (budget != null)
                    {
                        await budget.YieldIfExceededAsync(cancellationToken);
                    }
                }

                Debug.Log(
                    $"Loaded {map.Fields.Count} Cossacks 3 water fields from " +
                    $"{Path.GetFileName(mapPath)} into {meshes.Count} meshes using " +
                    $"water {configuration.Water.Name} at offset " +
                    $"{waterOffset:F3}, version {map.WaterFieldsVersion}");
                return new C3WaterInstance(
                    process,
                    meshes,
                    material,
                    diffuseTexture,
                    waveTexture,
                    heightTexture,
                    (map.Fields.Count == 0 ? 0f : map.Fields[0].OffsetY) + waterOffset,
                    WaterRenderingLayerMask,
                    shoreCells,
                    gameRoot,
                    map.CurrentWaterIndex,
                    waterCatalog,
                    map.Fields,
                    heightmap,
                    waterOffset,
                    chunks,
                    publishSurface,
                    surfaceOffset.HasValue);
            }
            catch
            {
                foreach (Mesh mesh in meshes)
                {
                    C3GeneratedObject.Destroy(mesh);
                }

                if (material != null) C3GeneratedObject.Destroy(material);
                if (heightTexture != null) C3GeneratedObject.Destroy(heightTexture);
                if (waveTexture != null) C3GeneratedObject.Destroy(waveTexture);
                if (diffuseTexture != null) C3GeneratedObject.Destroy(diffuseTexture);
                throw;
            }
        }

        internal static Texture2D ReadTexture(
            C3Rendering.C3GraphicsSettings graphics,
            string path,
            C3WaterTextureDefinition definition)
        {
            if (C3BitmapReader.IsBitmap(path))
            {
                Texture2D texture = C3BitmapReader.Read(path, definition);
                graphics.ApplyTextureFiltering(texture);
                return texture;
            }

            throw new InvalidDataException(
                $"Unsupported Cossacks water texture format: {Path.GetFileName(path)}");
        }

        private static async ValueTask<Texture2D> CreateHeightTextureAsync(
            C3Heightmap heightmap,
            C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            int width = heightmap.Width + 1;
            int height = heightmap.Height + 1;
            float[] pixels = new float[checked(width * height)];
            for (int y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    pixels[y * width + x] = heightmap.GetHeight(x, y);
                }

                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            Texture2D texture = new(
                width,
                height,
                TextureFormat.RFloat,
                mipChain: false,
                linear: true)
            {
                name = "C3 Terrain Heights",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            try
            {
                texture.SetPixelData(pixels, 0);
                texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                return texture;
            }
            catch
            {
                C3GeneratedObject.Destroy(texture);
                throw;
            }
        }

        private static Material CreateMaterial(
            Shader shader,
            C3WaterDefinition water,
            Texture2D diffuseTexture,
            Texture2D waveTexture,
            Texture2D heightTexture,
            C3Heightmap heightmap)
        {
            Material material = new(shader)
            {
                name = $"C3 Water {water.Name}",
                renderQueue = (int)RenderQueue.Transparent
            };
            try
            {
                material.SetTexture("_DiffuseMap", diffuseTexture);
                material.SetTexture("_WaveMap", waveTexture);
                material.SetTexture("_HeightMap", heightTexture);
                material.SetVector(
                    "_HeightRange",
                    new Vector4(0f, 1f, 0f, 0f));
                material.SetVector(
                    "_MapSize",
                    new Vector4(heightmap.Width, heightmap.Height, 0f, 0f));
                // The height samples sit at texel centres, including the map's outer vertices.
                float texelX = 1f / (heightmap.Width + 1), texelZ = 1f / (heightmap.Height + 1);
                material.SetVector("_HeightUvTransform", new Vector4(1f - texelX, 1f - texelZ, texelX * 0.5f, texelZ * 0.5f));
                material.SetVector("_WaveParams", WaveParams);
                ApplyWaterDefinition(material, water);
                return material;
            }
            catch
            {
                C3GeneratedObject.Destroy(material);
                throw;
            }
        }

        internal static void ApplyWaterDefinition(Material material, C3WaterDefinition water)
        {
            material.SetVector(
                "_DepthParams",
                new Vector4(
                    CoastFadeDepth,
                    Mathf.Max(
                        Mathf.Abs(water.MaxDepth - water.MinDepth),
                        float.Epsilon),
                    water.MaxAlpha,
                    water.HdrMultiplier));
            material.SetVector(
                "_WaterParams",
                new Vector4(
                    Mathf.Max(Mathf.Abs(water.TexScaleS), float.Epsilon),
                    water.TexScaleT,
                    water.Speed,
                    water.HeightMapEnabled ? 1f : 0f));
        }

        internal static async ValueTask<Dictionary<Vector2Int, WaterMeshBatch>>
            BuildBatchesAsync(
            IReadOnlyList<C3WaterField> fields,
            float waterOffset,
            C3Heightmap heightmap,
            C3FrameBudget? budget,
            CancellationToken cancellationToken,
            bool heightMapped,
            HashSet<Vector2Int>? shoreCells = null)
        {
            Dictionary<Vector2Int, WaterMeshBatch> batches = new();
            var shoreFields = new List<(Rect Bounds, float Level, WaterMeshBatch Batch)>();
            foreach (C3WaterField field in fields)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (field.Width <= 0f || field.Height <= 0f)
                {
                    continue;
                }

                float unityZ = -field.OffsetZ;
                Vector2Int coordinate = new(
                    Mathf.FloorToInt(field.OffsetX / BatchChunkSize),
                    Mathf.FloorToInt(unityZ / BatchChunkSize));
                if (!batches.TryGetValue(coordinate, out WaterMeshBatch batch))
                {
                    batch = new WaterMeshBatch();
                    batches.Add(coordinate, batch);
                }

                Rect bounds = FieldBounds(field);
                float level = field.OffsetY + waterOffset;
                batch.Add(bounds, level, heightmap);
                if (heightMapped) shoreFields.Add((bounds, level, batch));
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            if (shoreFields.Count != 0)
                await C3WaterShore.AddAsync(shoreFields, heightmap, budget, cancellationToken, shoreCells);
            return batches;
        }

        internal static Rect FieldBounds(C3WaterField field) =>
            new(field.OffsetX - field.Width * 0.5f, -field.OffsetZ - field.Height * 0.5f, field.Width, field.Height);

        internal sealed class WaterMeshBatch
        {
            private readonly List<Vector3> vertices = new();
            private readonly List<Vector3> uvs = new();
            private readonly List<int> triangles = new();

            // Its quads, to tell whether a field change touched the chunk.
            public int Signature { get; private set; }

            public void Add(Rect bounds, float y, C3Heightmap heightmap, bool waveLap = false)
            {
                float x0 = bounds.xMin, x1 = bounds.xMax, z0 = bounds.yMax, z1 = bounds.yMin;
                Signature = HashCode.Combine(Signature, x0, x1, z0, z1, y, waveLap);
                int first = vertices.Count;
                vertices.Add(new Vector3(x0, y, z0));
                vertices.Add(new Vector3(x1, y, z0));
                vertices.Add(new Vector3(x0, y, z1));
                vertices.Add(new Vector3(x1, y, z1));
                float lap = waveLap ? 1f : 0f;
                uvs.Add(HeightUv(x0, z0, heightmap, lap));
                uvs.Add(HeightUv(x1, z0, heightmap, lap));
                uvs.Add(HeightUv(x0, z1, heightmap, lap));
                uvs.Add(HeightUv(x1, z1, heightmap, lap));
                triangles.Add(first);
                triangles.Add(first + 1);
                triangles.Add(first + 2);
                triangles.Add(first + 1);
                triangles.Add(first + 3);
                triangles.Add(first + 2);
            }

            public void AddLap(ReadOnlySpan<Vector2> polygon, float y, C3Heightmap heightmap)
            {
                int first = vertices.Count;
                Signature = HashCode.Combine(Signature, polygon.Length, y);
                foreach (Vector2 point in polygon)
                {
                    Signature = HashCode.Combine(Signature, point);
                    vertices.Add(new Vector3(point.x, y, point.y));
                    uvs.Add(HeightUv(point.x, point.y, heightmap, 1f));
                }
                for (int index = 1; index < polygon.Length - 1; index++)
                {
                    triangles.Add(first);
                    triangles.Add(first + index);
                    triangles.Add(first + index + 1);
                }
            }

            public Mesh CreateMesh(Vector2Int coordinate)
            {
                Mesh mesh = new()
                {
                    name = $"C3 Water {coordinate.x},{coordinate.y}",
                    indexFormat = vertices.Count > ushort.MaxValue
                        ? IndexFormat.UInt32
                        : IndexFormat.UInt16
                };
                try
                {
                    UploadMesh(mesh);
                    return mesh;
                }
                catch
                {
                    C3GeneratedObject.Destroy(mesh);
                    throw;
                }
            }

            public void UploadMesh(Mesh mesh)
            {
                mesh.Clear(keepVertexLayout: false);
                mesh.indexFormat = vertices.Count > ushort.MaxValue
                    ? IndexFormat.UInt32
                    : IndexFormat.UInt16;
                mesh.SetVertices(vertices);
                mesh.SetUVs(0, uvs);
                mesh.SetTriangles(triangles, 0, calculateBounds: true);
                mesh.UploadMeshData(markNoLongerReadable: false);
            }

            private static Vector3 HeightUv(float x, float z, C3Heightmap heightmap, float lap)
            {
                return new Vector3(
                    (x + heightmap.Width * 0.5f) / heightmap.Width,
                    (z + heightmap.Height * 0.5f) / heightmap.Height,
                    lap);
            }
        }
    }

    public sealed class C3WaterInstance
    {
        private readonly C3Process process;
        private IReadOnlyList<Mesh>? meshes;
        private Material? material;
        private Texture2D? diffuseTexture;
        private Texture2D? waveTexture;
        private Texture2D? heightTexture;
        private float reflectionHeight;
        private C3TerrainSurface? surface;
        // A preview's water keeps its surface to itself (C3TerrainSurface.Publish).
        private readonly bool publishSurface;
        internal C3TerrainSurface? Surface => surface;
        private uint renderingLayerMask;
        private readonly string gameRoot;
        private readonly int currentWaterIndex;
        private C3Assets.C3AssetSet? catalog;
        private IReadOnlyList<C3WaterField>? fields;
        private readonly C3Heightmap? heightmap;
        private float waterOffset;
        private readonly bool fixedSurfaceOffset;
        private HashSet<Vector2Int> shoreCells;
        // Each 64 m chunk's mesh and the quads it holds (C3WaterBuilder.WaterMeshBatch).
        private readonly Dictionary<Vector2Int, (Mesh Mesh, int Signature)> chunks = new();

        internal C3WaterInstance(
            C3Process process,
            IReadOnlyList<Mesh>? meshes,
            Material? material,
            Texture2D? diffuseTexture,
            Texture2D? waveTexture,
            Texture2D? heightTexture,
            float reflectionHeight,
            uint renderingLayerMask,
            HashSet<Vector2Int> shoreCells,
            string gameRoot = "",
            int currentWaterIndex = 0,
            C3Assets.C3AssetSet? catalog = null,
            IReadOnlyList<C3WaterField>? fields = null,
            C3Heightmap? heightmap = null,
            float waterOffset = 0f,
            IReadOnlyList<(Vector2Int Chunk, int Signature)>? chunks = null,
            bool publishSurface = true,
            bool fixedSurfaceOffset = false)
        {
            this.process = process;
            this.shoreCells = shoreCells;
            this.publishSurface = publishSurface;
            this.waterOffset = waterOffset;
            this.fixedSurfaceOffset = fixedSurfaceOffset;
            for (int index = 0; chunks != null && meshes != null && index < chunks.Count; index++)
                this.chunks[chunks[index].Chunk] = (meshes[index], chunks[index].Signature);
            this.meshes = meshes;
            this.material = material;
            this.diffuseTexture = diffuseTexture;
            this.waveTexture = waveTexture;
            this.heightTexture = heightTexture;
            this.reflectionHeight = reflectionHeight;
            this.renderingLayerMask = renderingLayerMask;
            this.gameRoot = gameRoot;
            this.currentWaterIndex = currentWaterIndex;
            this.catalog = catalog;
            this.fields = fields;
            this.heightmap = heightmap;
            if (heightmap != null && fields != null)
                surface = new C3TerrainSurface(process.Graphics, heightmap, fields,
                    fields.Count == 0 ? 0f : reflectionHeight - fields[0].OffsetY, heightTexture, publishSurface);
            if (meshes != null)
            {
                foreach (Mesh mesh in meshes)
                {
                    C3GeneratedObject.Mark(mesh);
                }
            }

            if (material != null) C3GeneratedObject.Mark(material);
            if (diffuseTexture != null) C3GeneratedObject.Mark(diffuseTexture);
            if (waveTexture != null) C3GeneratedObject.Mark(waveTexture);
            if (heightTexture != null) C3GeneratedObject.Mark(heightTexture);
            if (material != null && !string.IsNullOrEmpty(gameRoot))
            {
                process.Settings.Changed += ApplyGraphicsSettings;
                process.Install.Overrides.Changed += ReloadAssets;
            }
        }

        public float ReflectionHeight => reflectionHeight;
        // How far above its field's level the water draws (water.lib Offset).
        public float SurfaceOffset => waterOffset;

        // How far a wave moves the point where the water samples its
        // reflection, in texture units (C3Water.shader, waveJitter): the
        // normal's xy stays under 1 and the depth under the highest wave over
        // the lowest terrain.
        public float ReflectionSampleMargin
        {
            get
            {
                if (material == null || meshes == null || heightmap == null) return 0f;
                float top = float.MinValue;
                foreach (Mesh mesh in meshes)
                {
                    top = Mathf.Max(top, mesh.bounds.max.y);
                }

                return Mathf.Abs(material.GetVector("_WaterParams").y) *
                    Mathf.Max(top + C3WaterBuilder.WaveParams.x - heightmap.MinHeight, 0f);
            }
        }

        public event Action? ReflectionChanged;

        public bool HasWater => meshes is { Count: > 0 } && fields is { Count: > 0 };

        internal IReadOnlyList<Mesh>? Meshes => meshes;

        internal Material? Material => material;

        internal uint RenderingLayerMask => renderingLayerMask;

        internal IReadOnlyList<C3WaterField>? Fields => fields;

        // The editor's new water (C3TerrainPatch.Water): the chunks whose
        // quads changed take them, new chunks get a mesh, chunks left dry an
        // empty one, and the surface's water follows. Returns the new meshes.
        // A map built without water has no material to draw any.
        internal IReadOnlyList<Mesh> SetFields(IReadOnlyList<C3WaterField> next)
        {
            if (material == null || heightmap == null || meshes == null) return Array.Empty<Mesh>();
            bool had = HasWater;
            IReadOnlyList<Mesh> added = RebuildMeshes(next, waterOffset, material.GetVector("_WaterParams").w > 0.5f);
            fields = next;
            surface?.Dispose();
            surface = new C3TerrainSurface(process.Graphics, heightmap, next, waterOffset, heightTexture, publishSurface);
            bool moved = next.Count != 0 && !Mathf.Approximately(reflectionHeight, next[0].OffsetY + waterOffset);
            if (moved) reflectionHeight = next[0].OffsetY + waterOffset;
            if (moved || had != HasWater) ReflectionChanged?.Invoke();
            return added;
        }

        internal bool RefreshShore(int x, int z, int width, int height)
        {
            if (shoreCells.Count == 0 || fields == null) return false;
            // A changed vertex can open a crossing at the last dry cell
            // tested by the search, even well past the authored field.
            for (int column = x - 1; column < x + width; column++)
                for (int row = z - 1; row < z + height; row++)
                    if (shoreCells.Contains(new Vector2Int(column, row)))
                    {
                        RebuildMeshes(fields, waterOffset, heightMapped: true);
                        return true;
                    }
            return false;
        }

        private IReadOnlyList<Mesh> RebuildMeshes(IReadOnlyList<C3WaterField> next, float offset, bool heightMapped)
        {
            var nextShore = new HashSet<Vector2Int>();
            Dictionary<Vector2Int, C3WaterBuilder.WaterMeshBatch> batches = C3WaterBuilder.BuildBatchesAsync(next, offset,
                heightmap!, null, CancellationToken.None, heightMapped, nextShore).GetAwaiter().GetResult();
            shoreCells = nextShore;
            var added = new List<Mesh>();
            foreach ((Vector2Int chunk, (Mesh mesh, int signature)) in chunks.ToArray())
                if (!batches.ContainsKey(chunk) && signature != 0)
                {
                    new C3WaterBuilder.WaterMeshBatch().UploadMesh(mesh);
                    chunks[chunk] = (mesh, 0);
                }
            foreach ((Vector2Int chunk, C3WaterBuilder.WaterMeshBatch batch) in batches)
            {
                if (chunks.TryGetValue(chunk, out (Mesh Mesh, int Signature) shown))
                {
                    if (shown.Signature == batch.Signature) continue;
                    batch.UploadMesh(shown.Mesh);
                    chunks[chunk] = (shown.Mesh, batch.Signature);
                    continue;
                }
                Mesh mesh = C3GeneratedObject.Mark(batch.CreateMesh(chunk));
                chunks[chunk] = (mesh, batch.Signature);
                added.Add(mesh);
            }
            if (added.Count != 0) meshes = meshes!.Concat(added).ToList();
            return added;
        }

        private void ApplyGraphicsSettings()
        {
            if (diffuseTexture != null)
            {
                process.Graphics.ApplyTextureFiltering(diffuseTexture);
            }

            if (waveTexture != null)
            {
                process.Graphics.ApplyTextureFiltering(waveTexture);
            }

        }

        private void ReloadAssets()
        {
            if (material == null || catalog == null || !catalog.HasAssetChanges(process)) return;

            C3Assets.C3AssetSet nextCatalog = C3Assets.C3AssetSet.ForActiveGameRoot(process, gameRoot);
            C3WaterConfiguration configuration = C3WaterCatalog.Load(
                nextCatalog,
                currentWaterIndex);
            float nextOffset = fixedSurfaceOffset ? waterOffset : configuration.Water.Offset;
            Texture2D nextDiffuse = C3WaterBuilder.ReadTexture(
                process.Graphics,
                nextCatalog.File(configuration.DiffuseTexture.Path),
                configuration.DiffuseTexture);
            Texture2D? nextWave = null;
            bool reflectionHeightChanged = false;
            float previousMargin = ReflectionSampleMargin;
            try
            {
                nextWave = C3WaterBuilder.ReadTexture(
                    process.Graphics,
                    nextCatalog.File(configuration.WaveTexture.Path),
                    configuration.WaveTexture);
                C3GeneratedObject.Mark(nextDiffuse);
                C3GeneratedObject.Mark(nextWave);
                if (fields != null && heightmap != null && meshes != null)
                {
                    RebuildMeshes(fields, nextOffset, configuration.Water.HeightMapEnabled);

                    // A map without water (a generated one) has no field to reflect.
                    float nextReflectionHeight = fields.Count == 0
                        ? reflectionHeight
                        : fields[0].OffsetY + nextOffset;
                    reflectionHeightChanged = !Mathf.Approximately(
                        reflectionHeight,
                        nextReflectionHeight);
                    reflectionHeight = nextReflectionHeight;
                    surface?.Dispose();
                    surface = new C3TerrainSurface(process.Graphics, heightmap, fields, nextOffset, heightTexture, publishSurface);
                    waterOffset = nextOffset;
                }

                material.SetTexture("_DiffuseMap", nextDiffuse);
                material.SetTexture("_WaveMap", nextWave);
                C3WaterBuilder.ApplyWaterDefinition(material, configuration.Water);
            }
            catch
            {
                C3GeneratedObject.Destroy(nextDiffuse);
                if (nextWave != null) C3GeneratedObject.Destroy(nextWave);
                throw;
            }

            if (waveTexture != null) C3GeneratedObject.Destroy(waveTexture);
            if (diffuseTexture != null) C3GeneratedObject.Destroy(diffuseTexture);
            diffuseTexture = nextDiffuse;
            waveTexture = nextWave;
            catalog = nextCatalog;
            if (reflectionHeightChanged || !Mathf.Approximately(previousMargin, ReflectionSampleMargin))
            {
                ReflectionChanged?.Invoke();
            }
        }

        public void Destroy()
        {
            surface?.Dispose();
            process.Settings.Changed -= ApplyGraphicsSettings;
            process.Install.Overrides.Changed -= ReloadAssets;
            if (meshes != null)
            {
                foreach (Mesh mesh in meshes)
                {
                    C3GeneratedObject.Destroy(mesh);
                }
            }

            if (material != null) C3GeneratedObject.Destroy(material);
            if (heightTexture != null) C3GeneratedObject.Destroy(heightTexture);
            if (waveTexture != null) C3GeneratedObject.Destroy(waveTexture);
            if (diffuseTexture != null) C3GeneratedObject.Destroy(diffuseTexture);
            meshes = null;
            material = null;
            diffuseTexture = null;
            waveTexture = null;
            heightTexture = null;
            reflectionHeight = 0f;
            renderingLayerMask = 0;
            catalog = null;
        }
    }
}
