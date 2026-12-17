// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using C3Materials;
using C3Assets;
using UnityEngine;

namespace C3Objects
{
    internal enum C3ObjectBlendMode
    {
        Opaque,
        AlphaTest50,
        AlphaTest100,
        Transparency,
        Additive
    }

    internal sealed class C3ObjectMaterialDefinition
    {
        public C3ObjectMaterialDefinition(
            string libraryName,
            string name,
            C3AssetRef<C3TextureAsset> texture,
            C3ObjectBlendMode blendMode,
            bool cullBackFaces,
            bool usesTeamMask,
            bool noLighting,
            Vector2 uvScale,
            Vector2 uvOffset,
            Color ambient,
            Color diffuse,
            Color emission,
            Color specular,
            float shininess,
            FilterMode filterMode,
            TextureWrapMode wrapMode,
            int anisoLevel,
            bool ignoreDdsDetailLevel)
        {
            LibraryName = libraryName;
            Name = name;
            Texture = texture;
            BlendMode = blendMode;
            CullBackFaces = cullBackFaces;
            UsesTeamMask = usesTeamMask;
            NoLighting = noLighting;
            UvScale = uvScale;
            UvOffset = uvOffset;
            Ambient = ambient;
            Diffuse = diffuse;
            Emission = emission;
            Specular = specular;
            Shininess = shininess;
            FilterMode = filterMode;
            WrapMode = wrapMode;
            AnisoLevel = anisoLevel;
            IgnoreDdsDetailLevel = ignoreDdsDetailLevel;
        }

        public string LibraryName { get; }
        public string Name { get; }
        public C3AssetRef<C3TextureAsset> Texture { get; }
        public C3ObjectBlendMode BlendMode { get; }
        public bool CullBackFaces { get; }
        public bool UsesTeamMask { get; }
        public bool NoLighting { get; }
        public Vector2 UvScale { get; }
        public Vector2 UvOffset { get; }
        public Color Ambient { get; }
        public Color Diffuse { get; }
        public Color Emission { get; }
        public Color Specular { get; }
        public float Shininess { get; }
        public FilterMode FilterMode { get; }
        public TextureWrapMode WrapMode { get; }
        public int AnisoLevel { get; }
        public bool IgnoreDdsDetailLevel { get; }

        public static C3ObjectMaterialDefinition Default { get; } = new(
            "", "default", default, C3ObjectBlendMode.Opaque,
            cullBackFaces: true, usesTeamMask: false, noLighting: false,
            Vector2.one, Vector2.zero, new Color(.25f, .25f, .25f, 1), new Color(.78f, .78f, .78f, 1), Color.clear, Color.clear,
            16f, FilterMode.Bilinear, TextureWrapMode.Repeat, 1, ignoreDdsDetailLevel: false);
    }

    internal sealed class C3ObjectMaterialCatalog
    {
        private readonly IReadOnlyDictionary<string, C3ObjectMaterialDefinition> materials;

        public C3ObjectMaterialCatalog(IReadOnlyList<C3ObjectMaterialRow> rows)
        {
            Dictionary<string, C3ObjectMaterialDefinition> loaded = new(
                StringComparer.OrdinalIgnoreCase);
            foreach (C3ObjectMaterialRow material in rows)
                loaded[material.Library + "/" + material.Name] = Map(material.Library, material);

            materials = new ReadOnlyDictionary<string, C3ObjectMaterialDefinition>(loaded);
        }

        public C3ObjectMaterialDefinition Resolve(string libraryName, string name)
        {
            if (materials.TryGetValue(
                    libraryName + "/" + name,
                    out C3ObjectMaterialDefinition material))
            {
                return material;
            }

            // An unresolved material does not replace the actor or its mesh.
            return C3ObjectMaterialDefinition.Default;
        }

        private static C3ObjectMaterialDefinition Map(
            string libraryName,
            C3ObjectMaterialRow material)
        {
            C3ObjectBlendMode blendMode = material.BlendingMode switch
            {
                C3MaterialBlendMode.AlphaTest50 => C3ObjectBlendMode.AlphaTest50,
                C3MaterialBlendMode.AlphaTest100 => C3ObjectBlendMode.AlphaTest100,
                C3MaterialBlendMode.Transparency => C3ObjectBlendMode.Transparency,
                C3MaterialBlendMode.Additive => C3ObjectBlendMode.Additive,
                _ => C3ObjectBlendMode.Opaque
            };
            float scaleX = material.TextureScaleX == 0f ? 1f : material.TextureScaleX;
            float scaleY = material.TextureScaleY == 0f ? 1f : material.TextureScaleY;
            return new C3ObjectMaterialDefinition(
                libraryName,
                material.Name,
                material.Texture,
                blendMode,
                cullBackFaces: material.FaceCulling != C3MaterialFaceCulling.NoCull,
                usesTeamMask: material.TextureFormat == C3MaterialTextureFormat.Rgba,
                material.NoLighting,
                new Vector2(scaleX, scaleY),
                new Vector2(material.TextureOffsetX, material.TextureOffsetY),
                material.Ambient.Color,
                material.Diffuse.Color,
                material.Emission.Color,
                material.Specular.Color,
                material.Shininess,
                material.FilterMode,
                material.TextureWrap == C3TextureWrap.None
                    ? TextureWrapMode.Clamp
                    : TextureWrapMode.Repeat,
                material.FilteringQuality == C3TextureFilteringQuality.Anisotropic16x
                    ? 16
                    : 1,
                material.IgnoreDdsDetailLevel);
        }
    }
}
