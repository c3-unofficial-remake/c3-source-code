// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Materials;
using C3Rendering;
using C3Assets;
using UnityEngine;

namespace C3Clouds
{
    internal sealed class C3CloudMaterialDefinition
    {
        public string Name { get; set; } = string.Empty;
        public string TexturePath { get; set; } = string.Empty;
        public FilterMode FilterMode { get; set; }
        public TextureWrapMode WrapMode { get; set; }
    }

    [Serializable]
    internal sealed class C3CloudPreset
    {
        [field: SerializeField]
        public string MaterialName { get; set; } = string.Empty;
        [field: SerializeField]
        public float MinimumHeight { get; set; }
        [field: SerializeField]
        public float MaximumHeight { get; set; }
        [field: SerializeField]
        public float MinimumWidth { get; set; }
        [field: SerializeField]
        public float MaximumWidth { get; set; }
        [field: SerializeField]
        public int MinimumWeather { get; set; }
        [field: SerializeField]
        public int MaximumWeather { get; set; }
        [field: SerializeField]
        public float MinimumUpHeight { get; set; }
        [field: SerializeField]
        public float MaximumUpHeight { get; set; }
        [field: SerializeField]
        public int Season { get; set; }
        [field: SerializeField]
        public int Priority { get; set; }
        [field: SerializeField]
        public float BillboardFactor { get; set; }
        [field: SerializeField]
        public float SpeedFactor { get; set; }
    }

    internal sealed class C3CloudCatalog
    {

        private C3CloudCatalog(
            IReadOnlyDictionary<string, C3CloudMaterialDefinition> materials,
            IReadOnlyList<C3CloudPreset> presets,
            IReadOnlyList<int> cloudCounts,
            IReadOnlyList<float> deltaCreateTimes)
        {
            Materials = materials;
            Presets = presets;
            CloudCounts = cloudCounts;
            DeltaCreateTimes = deltaCreateTimes;
        }

        public IReadOnlyDictionary<string, C3CloudMaterialDefinition> Materials { get; }

        public IReadOnlyList<C3CloudPreset> Presets { get; }

        public IReadOnlyList<int> CloudCounts { get; }

        public IReadOnlyList<float> DeltaCreateTimes { get; }

        public static C3CloudCatalog Load(string gameRoot)
        {
            C3CloudConfigurationRow configuration = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("scenery").Clouds;
            Dictionary<string, C3CloudMaterialDefinition> materials = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3TextureMaterialRow material in configuration.Materials)
            {
                string name = material.Name;
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (!material.Texture.IsValid)
                {
                    throw new InvalidDataException(
                        $"Cossacks cloud material {name} has no texture");
                }

                materials[name] = new C3CloudMaterialDefinition
                {
                    Name = name,
                    TexturePath = material.Texture.Path.Value ??
                        throw new InvalidDataException($"Cloud material {name} texture path is missing"),
                    FilterMode = material.FilterMode,
                    WrapMode = TextureWrapMode.Repeat
                };
            }

            List<C3CloudPreset> presets = new();
            foreach (C3CloudPresetRow document in configuration.Presets)
            {
                C3CloudPreset preset = MapPreset(document);
                if (!materials.ContainsKey(preset.MaterialName))
                {
                    throw new InvalidDataException(
                        $"Unknown Cossacks cloud preset material {preset.MaterialName}");
                }

                if (preset.MinimumHeight > preset.MaximumHeight ||
                    preset.MinimumWidth > preset.MaximumWidth ||
                    preset.MinimumWeather > preset.MaximumWeather ||
                    preset.MinimumUpHeight > preset.MaximumUpHeight)
                {
                    throw new InvalidDataException(
                        $"Invalid Cossacks cloud preset {preset.MaterialName}");
                }

                presets.Add(preset);
            }

            presets.Sort((left, right) => right.Priority.CompareTo(left.Priority));
            if (configuration.CloudCounts.Count != 10 ||
                configuration.DeltaCreateTimes.Count != 10)
            {
                throw new InvalidDataException(
                    "Cossacks cloud weather tables must have 10 entries");
            }

            return new C3CloudCatalog(
                materials,
                presets,
                configuration.CloudCounts,
                configuration.DeltaCreateTimes);
        }

        private static C3CloudPreset MapPreset(C3CloudPresetRow document)
        {
            return new C3CloudPreset
            {
                MaterialName = document.MaterialName ?? throw new InvalidDataException("Cloud preset material name is missing"),
                MinimumHeight = document.MinimumHeight,
                MaximumHeight = document.MaximumHeight,
                MinimumWidth = document.MinimumWidth,
                MaximumWidth = document.MaximumWidth,
                MinimumWeather = document.MinimumWeather,
                MaximumWeather = document.MaximumWeather,
                MinimumUpHeight = document.MinimumUpHeight,
                MaximumUpHeight = document.MaximumUpHeight,
                Season = document.Season,
                Priority = document.Priority,
                BillboardFactor = document.BillboardFactor,
                SpeedFactor = document.SpeedFactor
            };
        }
    }
}
