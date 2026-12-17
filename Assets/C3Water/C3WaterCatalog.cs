// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Materials;
using C3Assets;
using UnityEngine;

namespace C3Water
{
    internal sealed class C3WaterDefinition
    {
        public string Name { get; set; } = string.Empty;
        public float MaxDepth { get; set; }
        public float MinDepth { get; set; }
        public float MaxAlpha { get; set; }
        public float HdrMultiplier { get; set; }
        public float TexScaleS { get; set; }
        public float TexScaleT { get; set; }
        public float Speed { get; set; }
        public float Offset { get; set; }
        public bool HeightMapEnabled { get; set; }
    }

    internal sealed class C3WaterTextureDefinition
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public FilterMode FilterMode { get; set; }
        public TextureWrapMode WrapMode { get; set; }
        public int AnisoLevel { get; set; }
    }

    internal sealed class C3WaterConfiguration
    {
        public C3WaterConfiguration(
            C3WaterDefinition water,
            C3WaterTextureDefinition diffuseTexture,
            C3WaterTextureDefinition waveTexture)
        {
            Water = water;
            DiffuseTexture = diffuseTexture;
            WaveTexture = waveTexture;
        }

        public C3WaterDefinition Water { get; }
        public C3WaterTextureDefinition DiffuseTexture { get; }
        public C3WaterTextureDefinition WaveTexture { get; }
    }

    internal static class C3WaterCatalog
    {
        public static float SurfaceOffset(C3AssetSet catalog, int currentWaterIndex) =>
            Select(catalog.Of("scenery").Water, currentWaterIndex).Offset;

        public static C3WaterConfiguration Load(
            C3Assets.C3AssetSet catalog,
            int currentWaterIndex)
        {
            C3WaterLibraryRow library = catalog.Of("scenery").Water;
            C3WaterRow selected = Select(library, currentWaterIndex);
            string? diffuseMaterialName = selected.DiffuseMapLibMaterialName;
            string? waveMaterialName = selected.NormalMapLibMaterialName;
            if (string.IsNullOrEmpty(diffuseMaterialName) ||
                string.IsNullOrEmpty(waveMaterialName))
            {
                throw new InvalidDataException(
                    $"Cossacks water {selected.Name} has no diffuse or wave material");
            }

            if (library.Materials == null)
            {
                throw new InvalidDataException(
                    "Cossacks water library has no material library path");
            }

            Dictionary<string, C3WaterTextureDefinition> textures = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3TextureMaterialRow material in library.Materials)
            {
                string name = material.Name;
                if (!string.IsNullOrEmpty(name))
                {
                    textures[name] = MapTexture(name, material);
                }
            }

            if (!textures.TryGetValue(diffuseMaterialName, out C3WaterTextureDefinition? diffuse))
            {
                throw new InvalidDataException(
                    $"Unknown Cossacks water material {diffuseMaterialName}");
            }

            if (!textures.TryGetValue(waveMaterialName, out C3WaterTextureDefinition? wave))
            {
                throw new InvalidDataException(
                    $"Unknown Cossacks water material {waveMaterialName}");
            }

            return new C3WaterConfiguration(MapWater(selected), diffuse, wave);
        }

        private static C3WaterRow Select(C3WaterLibraryRow library, int currentWaterIndex)
        {
            if (library.Waters == null || library.Waters.Count == 0)
                throw new InvalidDataException("Cossacks water library has no definitions");
            int selectedIndex = IsValidIndex(currentWaterIndex, library.Waters.Count)
                ? currentWaterIndex
                : IsValidIndex(library.DefaultWaterIndex, library.Waters.Count) ? library.DefaultWaterIndex : 0;
            return library.Waters[selectedIndex];
        }

        private static C3WaterDefinition MapWater(C3WaterRow document)
        {
            return new C3WaterDefinition
            {
                Name = document.Name,
                MaxDepth = document.MaxDepth,
                MinDepth = document.MinDepth,
                MaxAlpha = document.MaxAlpha,
                HdrMultiplier = document.HdrMultiplier,
                TexScaleS = document.TexScaleS,
                TexScaleT = document.TexScaleT,
                Speed = document.Speed,
                Offset = document.Offset,
                HeightMapEnabled = document.HeightMapEnable
            };
        }

        private static C3WaterTextureDefinition MapTexture(
            string name,
            C3TextureMaterialRow material)
        {
            if (!material.Texture.IsValid)
            {
                throw new InvalidDataException(
                    $"Cossacks water material {name} has no texture image");
            }

            return new C3WaterTextureDefinition
            {
                Name = name,
                Path = material.Texture.Path.Value ??
                    throw new InvalidDataException($"Cossacks water material {name} texture path is missing"),
                FilterMode = material.FilterMode,
                WrapMode = material.TextureWrap == C3TextureWrap.None
                    ? TextureWrapMode.Clamp
                    : TextureWrapMode.Repeat,
                AnisoLevel = material.FilteringQuality ==
                    C3TextureFilteringQuality.Anisotropic16x
                    ? 16
                    : 1
            };
        }

        private static bool IsValidIndex(int index, int count)
        {
            return index >= 0 && index < count;
        }
    }
}
