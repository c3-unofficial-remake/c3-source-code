// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Objects;
using C3Rendering;
using C3Runtime;
using C3Terrain;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Decals
{
    public static class C3DecalBuilder
    {
        private const float MinimumTerrainSurfaceOffset = 0.01f;
        private const float BuildingDecalScaleFix = 1.3f;

        internal static C3MapDecalRecord BuildingDecalRecord(
            C3ConstructionDefinition definition,
            Vector3 position,
            float objectScale,
            float sourceRollAngleDegrees)
        {
            if (!definition.Decal.IsDefined)
            {
                throw new ArgumentException(
                    $"Construction definition '{definition.Id}' has no decal.",
                    nameof(definition));
            }

            float angle = sourceRollAngleDegrees +
                definition.Decal.AngleDegrees;
            float radians = angle * Mathf.Deg2Rad;
            Vector2 offset = definition.Decal.Offset;
            Vector2 rotatedOffset = new(
                offset.x * Mathf.Cos(radians) - offset.y * Mathf.Sin(radians),
                offset.x * Mathf.Sin(radians) + offset.y * Mathf.Cos(radians));
            float size = definition.Decal.Scale * objectScale *
                BuildingDecalScaleFix;
            float textureInset = (BuildingDecalScaleFix - 1f) * -0.5f;
            Vector2 center = new(
                position.x + rotatedOffset.x,
                -(position.z + rotatedOffset.y));
            return new C3MapDecalRecord(
                definition.Decal.Name,
                size,
                size,
                center,
                new Vector2(textureInset, textureInset),
                Vector2.one,
                Vector2.one * BuildingDecalScaleFix,
                angle,
                MinimumTerrainSurfaceOffset,
                textureRotateEnabled: true,
                textureScaleEnabled: true,
                textureOffsetEnabled: true,
                textureOffsetByRotate: true,
                textureFlipVertical: true);
        }

        internal static async ValueTask<C3DecalInstance> BuildAsync(
            C3Process process,
            string gameRoot,
            string mapPath,
            IReadOnlyList<C3MapObjectRecord> objects,
            int season,
            C3Heightmap heightmap,
            Shader shader,
            C3FrameBudget? budget,
            CancellationToken cancellationToken,
            bool keepMeshesReadable = false, C3DecalCatalog? catalogSource = null,
            Func<C3MapObjectRecord, bool>? nonEnvironment = null,
            Func<Vector3, int>? seasonAt = null, C3Runtime.C3AddonSet? addons = null)
        {
            if (shader == null)
            {
                throw new InvalidOperationException("C3 decal shader is not configured");
            }

            C3DecalCatalog catalog = catalogSource ?? (budget == null
                ? new C3DecalCatalog(process, gameRoot, addons)
                : await Task.Run(() => new C3DecalCatalog(process, gameRoot, addons), cancellationToken));
            Dictionary<string, Material> materials = new(
                StringComparer.OrdinalIgnoreCase);
            List<Mesh> meshes = new();
            List<Material> meshMaterials = new();
            List<bool> meshNonEnvironment = new();
            List<(string Name, Vector2 Centre, int Season)> placed = new();
            List<Material> generatedMaterials = new();
            List<Texture2D> textures = new();
            List<C3DecalMaterialDefinition> materialDefinitions = new();
            List<string> texturePaths = new();
            int decalCount = 0;

            try
            {
                foreach (C3MapObjectRecord mapObject in objects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!mapObject.Decal.HasValue)
                    {
                        if (budget != null)
                        {
                            await budget.YieldIfExceededAsync(cancellationToken);
                        }

                        continue;
                    }

                    C3MapDecalRecord decal = mapObject.Decal.Value;
                    if (!catalog.Has(decal.Name)) continue;
                    // Where seasons vary, the season of the ground at the decal's centre.
                    int shown = seasonAt?.Invoke(new Vector3(decal.Position.x, 0f, -decal.Position.y)) ?? season;
                    C3DecalMaterialDefinition definition = catalog.Resolve(decal.Name, shown);
                    if (!materials.TryGetValue(definition.Name, out Material material))
                    {
                        string texturePath = catalog.ResolveTexturePath(definition);
                        Texture2D texture = budget == null
                            ? C3ObjectTextureReader.Read(process.Settings.Current, texturePath, TextureWrapMode.Clamp,
                                definition.FilterMode, ignoreDetailLevel: false)
                            : await C3ObjectTextureReader.ReadAsync(process.Settings.Current, texturePath, TextureWrapMode.Clamp,
                                definition.FilterMode, false, budget, cancellationToken);
                        texture.name = $"C3 Decal {definition.Name}";
                        material = CreateMaterial(shader, definition, texture);
                        materials.Add(definition.Name, material);
                        generatedMaterials.Add(material);
                        textures.Add(texture);
                        materialDefinitions.Add(definition);
                        texturePaths.Add(texturePath);
                    }

                    Mesh mesh = await BuildMeshAsync(
                        heightmap,
                        decal,
                        budget,
                        cancellationToken,
                        keepMeshesReadable);
                    meshes.Add(mesh);
                    meshMaterials.Add(material);
                    meshNonEnvironment.Add(nonEnvironment?.Invoke(mapObject) == true);
                    placed.Add((decal.Name, new Vector2(decal.Position.x, -decal.Position.y), shown));
                    decalCount++;
                    if (budget != null)
                    {
                        await budget.YieldIfExceededAsync(cancellationToken);
                    }
                }

                Debug.Log(
                    $"Loaded {decalCount} Cossacks 3 decals from {Path.GetFileName(mapPath)} " +
                    $"using {materials.Count} materials");
                return new C3DecalInstance(
                    process,
                    meshes,
                    meshMaterials,
                    meshNonEnvironment,
                    generatedMaterials,
                    textures,
                    materialDefinitions,
                    texturePaths,
                    gameRoot,
                    catalog,
                    decalCount,
                    placed,
                    shader);
            }
            catch
            {
                foreach (Mesh mesh in meshes)
                {
                    C3GeneratedObject.Destroy(mesh);
                }

                foreach (Material material in generatedMaterials)
                {
                    C3GeneratedObject.Destroy(material);
                }

                foreach (Texture2D texture in textures)
                {
                    C3GeneratedObject.Destroy(texture);
                }

                throw;
            }
        }

        internal static Material CreateMaterial(
            Shader shader,
            C3DecalMaterialDefinition definition,
            Texture2D texture)
        {
            Material material = new(shader)
            {
                name = $"C3 Decal {definition.Name}",
                renderQueue = (int)RenderQueue.Transparent - 10
            };
            ApplyMaterialDefinition(material, definition, texture);
            return material;
        }

        internal static void ApplyMaterialDefinition(
            Material material,
            C3DecalMaterialDefinition definition,
            Texture2D texture)
        {
            material.SetTexture("_BaseMap", texture);
            material.SetVector("_AmbientColor", definition.Ambient);
            material.SetVector("_DiffuseColor", definition.Diffuse);
            material.SetVector("_EmissionColor", definition.Emission);
            material.SetVector("_SpecularColor", definition.Specular);
            material.SetFloat("_Shininess", definition.Shininess);
            material.SetFloat("_NoLighting", definition.NoLighting ? 1f : 0f);
        }

        private static async ValueTask<Mesh> BuildMeshAsync(
            C3Heightmap heightmap,
            C3MapDecalRecord decal,
            C3FrameBudget? budget,
            CancellationToken cancellationToken,
            bool keepReadable)
        {
            float width = decal.ScaleFactor.x == 0f
                ? decal.Width
                : decal.Width * decal.ScaleFactor.x;
            float height = decal.ScaleFactor.y == 0f
                ? decal.Height
                : decal.Height * decal.ScaleFactor.y;
            if (width <= float.Epsilon || height <= float.Epsilon)
            {
                throw new InvalidDataException($"Cossacks decal {decal.Name} has a zero scale");
            }

            float centerX = decal.Position.x;
            float centerZ = -decal.Position.y;
            float[] xCoordinates = BuildAxis(
                centerX - width * 0.5f,
                centerX + width * 0.5f);
            float[] zCoordinates = BuildAxis(
                centerZ - height * 0.5f,
                centerZ + height * 0.5f);
            int vertexCount = checked(xCoordinates.Length * zCoordinates.Length);
            Vector3[] vertices = new Vector3[vertexCount];
            Vector3[] normals = new Vector3[vertexCount];
            Vector2[] uvs = new Vector2[vertexCount];

            int vertex = 0;
            foreach (float z in zCoordinates)
            {
                foreach (float x in xCoordinates)
                {
                    float terrainHeight = SampleHeight(heightmap, x, z);
                    vertices[vertex] = new Vector3(
                        x,
                        terrainHeight + Mathf.Max(
                            decal.Epsilon,
                            MinimumTerrainSurfaceOffset),
                        z);
                    normals[vertex] = SampleNormal(heightmap, x, z);
                    uvs[vertex] = CalculateUv(decal, x, -z, width, height);
                    vertex++;
                }

                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            int cellsX = xCoordinates.Length - 1;
            int cellsZ = zCoordinates.Length - 1;
            int[] triangles = new int[checked(cellsX * cellsZ * 6)];
            int triangle = 0;
            for (int z = 0; z < cellsZ; z++)
            {
                for (int x = 0; x < cellsX; x++)
                {
                    int bottomLeft = z * xCoordinates.Length + x;
                    int bottomRight = bottomLeft + 1;
                    int topLeft = bottomLeft + xCoordinates.Length;
                    int topRight = topLeft + 1;
                    triangles[triangle++] = topRight;
                    triangles[triangle++] = bottomRight;
                    triangles[triangle++] = topLeft;
                    triangles[triangle++] = topLeft;
                    triangles[triangle++] = bottomRight;
                    triangles[triangle++] = bottomLeft;
                }

                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            Mesh mesh = new()
            {
                name = $"C3 Decal {decal.Name}",
                indexFormat = vertexCount > ushort.MaxValue
                    ? IndexFormat.UInt32
                    : IndexFormat.UInt16
            };
            try
            {
                mesh.vertices = vertices;
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }

                mesh.normals = normals;
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }

                mesh.uv = uvs;
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }

                mesh.triangles = triangles;
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }

                mesh.UploadMeshData(markNoLongerReadable: !keepReadable);
                return mesh;
            }
            catch
            {
                C3GeneratedObject.Destroy(mesh);
                throw;
            }
        }

        private static float[] BuildAxis(float minimum, float maximum)
        {
            // Preserve the original decal quad's UV domain. Terrain vertices
            // are inserted only inside the authored rectangle, never beyond
            // it, so edge cells cannot clamp/extrapolate the decal texture.
            List<float> coordinates = new() { minimum };
            for (float coordinate = Mathf.Floor(minimum) + 1f;
                 coordinate < maximum;
                 coordinate += 1f)
            {
                coordinates.Add(coordinate);
            }

            coordinates.Add(maximum);
            return coordinates.ToArray();
        }

        internal static float SampleHeight(C3Heightmap heightmap, float worldX, float worldZ)
        {
            float dataX = Mathf.Clamp(
                worldX + heightmap.Width * 0.5f,
                0f,
                heightmap.Width);
            float dataY = Mathf.Clamp(
                worldZ + heightmap.Height * 0.5f,
                0f,
                heightmap.Height);
            int cellX = Mathf.Min(Mathf.FloorToInt(dataX), heightmap.Width - 1);
            int cellY = Mathf.Min(Mathf.FloorToInt(dataY), heightmap.Height - 1);
            float x = dataX - cellX;
            float y = dataY - cellY;
            float bottomLeft = heightmap.GetHeight(cellX, cellY);
            float bottomRight = heightmap.GetHeight(cellX + 1, cellY);
            float topLeft = heightmap.GetHeight(cellX, cellY + 1);
            float topRight = heightmap.GetHeight(cellX + 1, cellY + 1);
            return x + y <= 1f
                ? bottomLeft + x * (bottomRight - bottomLeft) +
                    y * (topLeft - bottomLeft)
                : topRight + (1f - x) * (topLeft - topRight) +
                    (1f - y) * (bottomRight - topRight);
        }

        internal static Vector3 SampleNormal(
            C3Heightmap heightmap,
            float worldX,
            float worldZ)
        {
            const float step = 1f;
            float left = SampleHeight(heightmap, worldX - step, worldZ);
            float right = SampleHeight(heightmap, worldX + step, worldZ);
            float bottom = SampleHeight(heightmap, worldX, worldZ - step);
            float top = SampleHeight(heightmap, worldX, worldZ + step);
            return new Vector3(left - right, step, bottom - top).normalized;
        }

        private static Vector2 CalculateUv(
            C3MapDecalRecord decal,
            float sourceX,
            float sourceY,
            float width,
            float height)
        {
            Vector2 uv = new(
                (sourceX - decal.Position.x) / width + 0.5f,
                (sourceY - decal.Position.y) / height + 0.5f);
            float rotation = decal.TextureRollAngle;
            if (decal.TextureFlipVertical)
            {
                // The original's decal space stores its planar axes in the opposite
                // order from the Unity X/Z plane. The serialized vertical-flip
                // flag performs that basis conversion before texture rotation.
                uv = new Vector2(uv.y, uv.x);
                rotation -= 90f;
            }

            if (decal.TextureScaleEnabled)
            {
                uv = Vector2.Scale(uv, decal.TextureScale);
            }

            if (decal.TextureOffsetEnabled && decal.TextureOffsetByRotate)
            {
                uv += decal.TextureOffset;
            }

            if (decal.TextureRotateEnabled)
            {
                Vector2 pivot = new(0.5f, 0.5f);
                uv = pivot + Rotate(
                    uv - pivot,
                    rotation * Mathf.Deg2Rad);
            }

            if (decal.TextureOffsetEnabled && !decal.TextureOffsetByRotate)
            {
                uv += decal.TextureOffset;
            }

            return uv;
        }

        private static Vector2 Rotate(Vector2 value, float radians)
        {
            float sine = Mathf.Sin(radians);
            float cosine = Mathf.Cos(radians);
            return new Vector2(
                value.x * cosine - value.y * sine,
                value.x * sine + value.y * cosine);
        }
    }

    public sealed class C3DecalInstance
    {
        private readonly C3Process process;
        private readonly string gameRoot;
        private C3DecalCatalog catalog;
        private C3TextureQuality textureQuality;
        private List<Mesh> meshes;
        private List<Material> meshMaterials;
        private List<bool> meshNonEnvironment;
        private List<Material> materials;
        private List<Texture2D> textures;
        private List<C3DecalMaterialDefinition> materialDefinitions;
        private List<string> texturePaths;

        internal C3DecalInstance(
            C3Process process,
            List<Mesh> meshes,
            List<Material> meshMaterials,
            List<bool> meshNonEnvironment,
            List<Material> materials,
            List<Texture2D> textures,
            List<C3DecalMaterialDefinition> materialDefinitions,
            List<string> texturePaths,
            string gameRoot,
            C3DecalCatalog catalog,
            int decalCount,
            List<(string Name, Vector2 Centre, int Season)> placed,
            Shader shader)
        {
            this.placed = placed;
            this.shader = shader;
            this.process = process;
            textureQuality = process.Settings.Current.TextureQuality;
            this.meshes = meshes;
            this.meshMaterials = meshMaterials;
            this.meshNonEnvironment = meshNonEnvironment;
            this.materials = materials;
            this.textures = textures;
            this.materialDefinitions = materialDefinitions;
            this.texturePaths = texturePaths;
            this.gameRoot = gameRoot;
            this.catalog = catalog;
            process.Settings.Changed += ApplyGraphicsSettings;
            process.Install.Overrides.Changed += ReloadAssets;
            DecalCount = decalCount;
            foreach (Mesh mesh in meshes)
            {
                C3GeneratedObject.Mark(mesh);
            }

            foreach (Material material in materials)
            {
                C3GeneratedObject.Mark(material);
            }

            foreach (Texture2D texture in textures)
            {
                C3GeneratedObject.Mark(texture);
            }
        }

        public int DecalCount { get; }

        internal IReadOnlyList<Mesh> Meshes => meshes;

        internal IReadOnlyList<Material> MeshMaterials => meshMaterials;

        // Per mesh: its decal, centre (Unity metres) and the season it shows.
        private readonly List<(string Name, Vector2 Centre, int Season)> placed;
        private readonly Shader shader;

        // The decals centred in a rectangle (Unity metres) take the season
        // there (C3DecalCatalog.Resolve); returns the meshes whose material changed.
        internal List<int> Reseason(Func<Vector3, int> seasonAt, Vector2 low, Vector2 high)
        {
            var changed = new List<int>();
            for (int index = 0; index < placed.Count; index++)
            {
                (string name, Vector2 centre, int season) = placed[index];
                if (centre.x < low.x || centre.y < low.y || centre.x > high.x || centre.y > high.y) continue;
                int shown = seasonAt(new Vector3(centre.x, 0f, centre.y));
                if (shown == season) continue;
                meshMaterials[index] = MaterialOf(catalog.Resolve(name, shown));
                placed[index] = (name, centre, shown);
                changed.Add(index);
            }
            return changed;
        }

        // A decal material's, made once.
        private Material MaterialOf(C3DecalMaterialDefinition definition)
        {
            int existing = materialDefinitions.FindIndex(each => each.Name == definition.Name);
            if (existing >= 0) return materials[existing];
            string texturePath = catalog.ResolveTexturePath(definition);
            Texture2D texture = C3GeneratedObject.Mark(C3ObjectTextureReader.Read(process.Settings.Current, texturePath,
                TextureWrapMode.Clamp, definition.FilterMode, ignoreDetailLevel: false));
            texture.name = $"C3 Decal {definition.Name}";
            Material material = C3GeneratedObject.Mark(C3DecalBuilder.CreateMaterial(shader, definition, texture));
            materials.Add(material);
            textures.Add(texture);
            materialDefinitions.Add(definition);
            texturePaths.Add(texturePath);
            return material;
        }

        // Per mesh: the decal of an object not of the env player, which the minimap leaves out.
        internal IReadOnlyList<bool> MeshNonEnvironment => meshNonEnvironment;

        public void Destroy()
        {
            process.Settings.Changed -= ApplyGraphicsSettings;
            process.Install.Overrides.Changed -= ReloadAssets;
            foreach (Mesh mesh in meshes)
            {
                C3GeneratedObject.Destroy(mesh);
            }

            foreach (Material material in materials)
            {
                C3GeneratedObject.Destroy(material);
            }

            foreach (Texture2D texture in textures)
            {
                C3GeneratedObject.Destroy(texture);
            }

            meshes = new List<Mesh>();
            meshMaterials = new List<Material>();
            meshNonEnvironment = new List<bool>();
            materials = new List<Material>();
            textures = new List<Texture2D>();
            materialDefinitions = new List<C3DecalMaterialDefinition>();
            texturePaths = new List<string>();
        }

        private void ApplyGraphicsSettings()
        {
            if (materials.Count == 0) return;
            if (textureQuality != process.Settings.Current.TextureQuality)
            {
                ReplaceTextures(materialDefinitions, texturePaths, applyDefinitions: false);
                textureQuality = process.Settings.Current.TextureQuality;
            }
            foreach (Texture2D texture in textures) process.Graphics.ApplyTextureFiltering(texture);
        }

        private void ReloadAssets()
        {
            if (materials.Count == 0 || !catalog.HasAssetChanges()) return;

            C3DecalCatalog nextCatalog = new(process, gameRoot);
            List<C3DecalMaterialDefinition> nextDefinitions = new(materialDefinitions.Count);
            List<string> nextTexturePaths = new(materialDefinitions.Count);
            foreach (C3DecalMaterialDefinition definition in materialDefinitions)
            {
                C3DecalMaterialDefinition nextDefinition = nextCatalog.ResolveMaterial(definition.Name);
                nextDefinitions.Add(nextDefinition);
                nextTexturePaths.Add(nextCatalog.ResolveTexturePath(nextDefinition));
            }

            ReplaceTextures(nextDefinitions, nextTexturePaths, applyDefinitions: true);
            catalog = nextCatalog;
            materialDefinitions = nextDefinitions;
            texturePaths = nextTexturePaths;
            textureQuality = process.Settings.Current.TextureQuality;
            Reloaded?.Invoke();
        }

        // After the materials took the reloaded textures: a copy of one
        // still holds the destroyed ones.
        internal event Action? Reloaded;

        private void ReplaceTextures(
            IReadOnlyList<C3DecalMaterialDefinition> definitions,
            IReadOnlyList<string> paths,
            bool applyDefinitions)
        {
            List<Texture2D> replacements = new();
            try
            {
                for (int index = 0; index < paths.Count; index++)
                {
                    Texture2D texture = C3ObjectTextureReader.Read(
                        process.Settings.Current,
                        paths[index],
                        TextureWrapMode.Clamp,
                        definitions[index].FilterMode,
                        ignoreDetailLevel: false);
                    texture.name = $"C3 Decal {definitions[index].Name}";
                    replacements.Add(C3GeneratedObject.Mark(texture));
                }
            }
            catch
            {
                foreach (Texture2D texture in replacements) C3GeneratedObject.Destroy(texture);
                throw;
            }

            for (int index = 0; index < materials.Count; index++)
            {
                if (applyDefinitions)
                {
                    C3DecalBuilder.ApplyMaterialDefinition(
                        materials[index],
                        definitions[index],
                        replacements[index]);
                }
                else
                {
                    materials[index].SetTexture("_BaseMap", replacements[index]);
                }
            }

            foreach (Texture2D texture in textures) C3GeneratedObject.Destroy(texture);
            textures = replacements;
        }
    }
}
