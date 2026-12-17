// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Rendering;
using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Clouds
{
    public static class C3CloudBuilder
    {
        private const int PoolCapacity = 1000;

        public static C3CloudInstance Build(
            string gameRoot,
            string mapPath,
            C3MapEnvironment environment,
            Shader cloudShader)
        {
            C3MapClouds block = environment.Clouds;
            if (!block.Visible || !block.Active)
            {
                Debug.Log(
                    $"Cossacks 3 map {Path.GetFileName(mapPath)} has no active clouds");
                return C3CloudInstance.Empty;
            }

            if (block.Clouds.Count > PoolCapacity)
            {
                throw new InvalidDataException(
                    $"Cossacks cloud pool contains {block.Clouds.Count} clouds, " +
                    $"but the native capacity is {PoolCapacity}");
            }

            float intervalFactor = environment.DateTime.IntervalFactor;
            if (intervalFactor <= 0f || block.SpeedFactor <= 0f)
            {
                throw new InvalidDataException(
                    "Cossacks cloud time factors must be greater than zero");
            }

            Shader shader = cloudShader != null
                ? cloudShader
                : Shader.Find("C3/Cloud");
            if (shader == null)
            {
                throw new InvalidOperationException(
                    "The C3 cloud shader is not available");
            }

            C3CloudCatalog catalog = C3CloudCatalog.Load(gameRoot);
            List<C3CloudPreset> presets = SelectPresets(catalog, environment);
            List<string> materialNames = CollectMaterialNames(
                catalog,
                block,
                presets);
            Dictionary<string, int> materialIndices = new(
                StringComparer.OrdinalIgnoreCase);
            List<Material> materials = new(materialNames.Count);
            List<Texture2D> textures = new(materialNames.Count);
            try
            {
                for (int index = 0; index < materialNames.Count; index++)
                {
                    string materialName = materialNames[index];
                    C3CloudMaterialDefinition definition =
                        catalog.Materials[materialName];
                    string texturePath = C3Runtime.C3FileResolver.Existing(
                        gameRoot,
                        definition.TexturePath);
                    Texture2D texture = C3CloudTextureReader.Read(
                        texturePath,
                        definition);
                    Material material = CreateMaterial(
                        shader,
                        texture,
                        block);
                    materialIndices.Add(materialName, index);
                    textures.Add(texture);
                    materials.Add(material);
                    C3GeneratedObject.Mark(texture);
                    C3GeneratedObject.Mark(material);
                }

                C3CloudState[] states = new C3CloudState[PoolCapacity];
                int activeCount = 0;
                for (int index = 0; index < block.Clouds.Count; index++)
                {
                    C3MapCloud cloud = block.Clouds[index];
                    C3CloudState state = C3CloudState.FromMap(
                        cloud,
                        materialIndices[cloud.MaterialName]);
                    states[index] = state;
                    if (state.Active != 0)
                    {
                        activeCount++;
                    }
                }

                C3CloudSpawnDefinition[] spawnDefinitions =
                    new C3CloudSpawnDefinition[presets.Count];
                for (int index = 0; index < presets.Count; index++)
                {
                    C3CloudPreset preset = presets[index];
                    spawnDefinitions[index] = new C3CloudSpawnDefinition(
                        materialIndices[preset.MaterialName],
                        preset.MinimumUpHeight,
                        preset.MaximumUpHeight,
                        preset.MinimumHeight,
                        preset.MaximumHeight,
                        preset.MinimumWidth,
                        preset.MaximumWidth,
                        preset.BillboardFactor,
                        preset.SpeedFactor);
                }

                if (catalog.CloudCounts.Any(count => count < 0) ||
                    catalog.DeltaCreateTimes.Any(time => time < 0f))
                {
                    throw new InvalidDataException(
                        "Cossacks cloud spawn settings cannot be negative");
                }

                Debug.Log(
                    $"Loaded {activeCount} camera-relative Cossacks 3 clouds " +
                    $"from {Path.GetFileName(mapPath)} in {materials.Count} batches; " +
                    $"native runtime pool {PoolCapacity}");
                return new C3CloudInstance(
                    states,
                    spawnDefinitions,
                    materials,
                    textures,
                    block.Horizon,
                    block.SpeedFactor,
                    catalog.CloudCounts,
                    catalog.DeltaCreateTimes,
                    intervalFactor * block.SpeedFactor,
                    environment.Air.Weather);
            }
            catch
            {
                Destroy(materials, textures);
                throw;
            }
        }

        private static List<C3CloudPreset> SelectPresets(
            C3CloudCatalog catalog,
            C3MapEnvironment environment)
        {
            List<C3CloudPreset> result = new();
            foreach (C3CloudPreset preset in catalog.Presets)
            {
                if (environment.Air.Weather >= preset.MinimumWeather &&
                    environment.Air.Weather <= preset.MaximumWeather &&
                    environment.DateTime.Season == preset.Season)
                {
                    result.Add(preset);
                }
            }

            return result;
        }

        private static List<string> CollectMaterialNames(
            C3CloudCatalog catalog,
            C3MapClouds block,
            IReadOnlyList<C3CloudPreset> presets)
        {
            List<string> result = new();
            HashSet<string> unique = new(StringComparer.OrdinalIgnoreCase);
            foreach (C3MapCloud cloud in block.Clouds)
            {
                if (!catalog.Materials.ContainsKey(cloud.MaterialName))
                {
                    throw new InvalidDataException(
                        $"Unknown Cossacks cloud material {cloud.MaterialName}");
                }

                if (unique.Add(cloud.MaterialName))
                {
                    result.Add(cloud.MaterialName);
                }
            }

            foreach (C3CloudPreset preset in presets)
            {
                if (unique.Add(preset.MaterialName))
                {
                    result.Add(preset.MaterialName);
                }
            }

            return result;
        }

        private static Material CreateMaterial(
            Shader shader,
            Texture2D texture,
            C3MapClouds block)
        {
            Material material = new(shader)
            {
                name = $"C3 Cloud {texture.name}",
                renderQueue = (int)RenderQueue.Geometry - 100
            };
            try
            {
                material.SetTexture("_MainTex", texture);
                material.SetVector(
                    "_C3CloudBlock",
                    new Vector4(
                        block.Height,
                        block.Horizon,
                        block.SpeedFactor,
                        0f));
                return material;
            }
            catch
            {
                C3GeneratedObject.Destroy(material);
                throw;
            }
        }

        internal static void Destroy(
            IReadOnlyList<Material> materials,
            IReadOnlyList<Texture2D> textures)
        {
            foreach (Material material in materials)
            {
                C3GeneratedObject.Destroy(material);
            }

            foreach (Texture2D texture in textures)
            {
                C3GeneratedObject.Destroy(texture);
            }
        }
    }

    public sealed class C3CloudInstance
    {
        internal static C3CloudInstance Empty => new(
            Array.Empty<C3CloudState>(),
            Array.Empty<C3CloudSpawnDefinition>(),
            Array.Empty<Material>(),
            Array.Empty<Texture2D>(),
            0f,
            0f,
            new int[10],
            new float[10],
            1f,
            0);

        private IReadOnlyList<C3CloudState> initialStates;
        private IReadOnlyList<C3CloudSpawnDefinition> spawnDefinitions;
        private IReadOnlyList<Material> materials;
        private IReadOnlyList<Texture2D> textures;
        private readonly IReadOnlyList<int> cloudCounts;
        private readonly IReadOnlyList<float> createTimes;
        private readonly float spawnScale;

        internal C3CloudInstance(
            IReadOnlyList<C3CloudState> initialStates,
            IReadOnlyList<C3CloudSpawnDefinition> spawnDefinitions,
            IReadOnlyList<Material> materials,
            IReadOnlyList<Texture2D> textures,
            float horizon,
            float blockSpeedFactor,
            IReadOnlyList<int> cloudCounts,
            IReadOnlyList<float> createTimes,
            float spawnScale,
            int weather)
        {
            this.initialStates = initialStates;
            this.spawnDefinitions = spawnDefinitions;
            this.materials = materials;
            this.textures = textures;
            Horizon = horizon;
            BlockSpeedFactor = blockSpeedFactor;
            this.cloudCounts = cloudCounts;
            this.createTimes = createTimes;
            this.spawnScale = spawnScale;
            SetWeather(weather);
        }

        internal bool HasClouds => materials.Count > 0;
        internal IReadOnlyList<C3CloudState> InitialStates => initialStates;
        internal IReadOnlyList<C3CloudSpawnDefinition> SpawnDefinitions =>
            spawnDefinitions;
        internal IReadOnlyList<Material> Materials => materials;
        internal float Horizon { get; }
        internal float BlockSpeedFactor { get; }
        internal int Weather { get; private set; }

        // The original's weather, 0 to 99: its tens pick the clouds.cfg row
        // of how many clouds spawn and how often.
        internal void SetWeather(int weather) => Weather = weather;

        internal int Bands => cloudCounts.Count;
        internal int Count(int band) => cloudCounts[band];
        internal double Interval(int band) => 10d * createTimes[band] / spawnScale;

        public void Destroy()
        {
            C3CloudBuilder.Destroy(materials, textures);
            initialStates = Array.Empty<C3CloudState>();
            spawnDefinitions = Array.Empty<C3CloudSpawnDefinition>();
            materials = Array.Empty<Material>();
            textures = Array.Empty<Texture2D>();
        }
    }
}
