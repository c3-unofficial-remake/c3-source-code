// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Materials;
using C3Assets;
using UnityEngine;

namespace C3Decals
{
    internal sealed class C3DecalMaterialDefinition
    {
        public C3DecalMaterialDefinition(
            string name,
            C3AssetRef<C3TextureAsset> texture,
            Color ambient,
            Color diffuse,
            Color emission,
            Color specular,
            float shininess,
            FilterMode filterMode,
            bool noLighting)
        {
            Name = name;
            Texture = texture;
            Ambient = ambient;
            Diffuse = diffuse;
            Emission = emission;
            Specular = specular;
            Shininess = shininess;
            FilterMode = filterMode;
            NoLighting = noLighting;
        }

        public string Name { get; }
        public C3AssetRef<C3TextureAsset> Texture { get; }
        public Color Ambient { get; }
        public Color Diffuse { get; }
        public Color Emission { get; }
        public Color Specular { get; }
        public float Shininess { get; }
        public FilterMode FilterMode { get; }
        public bool NoLighting { get; }
    }

    internal sealed class C3DecalCatalog
    {
        private readonly C3Runtime.C3Process process;
        private readonly C3AssetSet assets;
        private readonly Dictionary<string, DecalDefinition> decals;
        private readonly Dictionary<string, C3DecalMaterialDefinition> materials;

        public C3DecalCatalog(C3Runtime.C3Process process, string gameRoot, C3Runtime.C3AddonSet? addons = null)
        {
            this.process = process;
            assets = C3AssetSet.ForActiveContent(process, gameRoot, addons ?? C3Runtime.C3AddonSet.Empty);
            decals = LoadDecals(assets.Of("scenery").Decals);
            materials = LoadMaterials(assets.Of("scenery").DecalMaterials);
        }

        public Vector2 Size(string decalName) => new(decals[decalName].Width, decals[decalName].Height);

        public bool HasAssetChanges() => assets.HasAssetChanges(process);

        // A building's decal is its name and "d" in the decal library; the
        // original draws none for a building the library lacks, as a mod's
        // copied custom points can make it.
        public bool Has(string decalName) => decals.ContainsKey(decalName);

        public C3DecalMaterialDefinition Resolve(string decalName, int season)
        {
            if (!decals.TryGetValue(decalName, out DecalDefinition decal))
            {
                throw new InvalidDataException($"Unknown Cossacks decal {decalName}");
            }

            string seasonalName = season switch
            {
                0 => decal.WinterMaterialName,
                1 => decal.SpringMaterialName,
                2 => decal.SummerMaterialName,
                3 => decal.AutumnMaterialName,
                _ => throw new ArgumentOutOfRangeException(nameof(season), season, null)
            };
            string materialName = string.IsNullOrWhiteSpace(seasonalName)
                ? decal.MaterialName
                : seasonalName;
            if (!materials.TryGetValue(materialName, out C3DecalMaterialDefinition material))
            {
                throw new InvalidDataException(
                    $"Unknown Cossacks decal material {materialName} for {decalName}");
            }

            return material;
        }

        public string ResolveTexturePath(C3DecalMaterialDefinition material)
        {
            if (!material.Texture.IsValid)
            {
                throw new InvalidDataException(
                    $"Cossacks decal material {material.Name} has no texture");
            }

            return assets.File(material.Texture.Path);
        }

        public C3DecalMaterialDefinition ResolveMaterial(string materialName)
        {
            return materials.TryGetValue(materialName, out C3DecalMaterialDefinition material)
                ? material
                : throw new InvalidDataException($"Unknown Cossacks decal material {materialName}");
        }

        private static Dictionary<string, DecalDefinition> LoadDecals(
            IReadOnlyList<C3DecalRow> rows)
        {
            Dictionary<string, DecalDefinition> result = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3DecalRow decal in rows)
            {
                if (string.IsNullOrWhiteSpace(decal.Name) ||
                    string.IsNullOrWhiteSpace(decal.MaterialName))
                {
                    continue;
                }

                result[decal.Name] = new DecalDefinition(
                    decal.MaterialName,
                    decal.SummerMaterialName,
                    decal.AutumnMaterialName,
                    decal.WinterMaterialName,
                    decal.SpringMaterialName, decal.Width, decal.Height);
            }

            return result;
        }

        private static Dictionary<string, C3DecalMaterialDefinition> LoadMaterials(
            IReadOnlyList<C3Objects.C3ObjectMaterialRow> rows)
        {
            Dictionary<string, C3DecalMaterialDefinition> result = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3Objects.C3ObjectMaterialRow material in rows)
            {
                if (string.IsNullOrWhiteSpace(material.Name))
                {
                    continue;
                }

                result[material.Name] = new C3DecalMaterialDefinition(
                    material.Name,
                    material.Texture,
                    material.Ambient.Color,
                    material.Diffuse.Color,
                    material.Emission.Color,
                    material.Specular.Color,
                    material.Shininess,
                    material.FilterMode,
                    material.NoLighting);
            }

            return result;
        }

        private readonly struct DecalDefinition
        {
            public DecalDefinition(
                string materialName,
                string summerMaterialName,
                string autumnMaterialName,
                string winterMaterialName,
                string springMaterialName, float width, float height)
            {
                MaterialName = materialName;
                SummerMaterialName = summerMaterialName;
                AutumnMaterialName = autumnMaterialName;
                WinterMaterialName = winterMaterialName;
                SpringMaterialName = springMaterialName;
                Width = width;
                Height = height;
            }

            public float Width { get; }
            public float Height { get; }
            public string MaterialName { get; }
            public string SummerMaterialName { get; }
            public string AutumnMaterialName { get; }
            public string WinterMaterialName { get; }
            public string SpringMaterialName { get; }
        }
    }
}
