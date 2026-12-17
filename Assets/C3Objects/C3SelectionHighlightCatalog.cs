// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Materials;
using C3Assets;
using UnityEngine;

namespace C3Objects
{
    internal sealed class C3SelectionHighlightMaterialDefinition
    {
        public C3SelectionHighlightMaterialDefinition(
            string name,
            C3AssetRef<C3TextureAsset> texture,
            Color color,
            FilterMode filterMode)
        {
            Name = name;
            Texture = texture;
            Color = color;
            FilterMode = filterMode;
        }

        public string Name { get; }
        public C3AssetRef<C3TextureAsset> Texture { get; }
        public Color Color { get; }
        public FilterMode FilterMode { get; }
    }

    internal sealed class C3SelectionHighlightCatalog
    {
        private readonly C3Runtime.C3Process process;
        private readonly C3AssetSet sections;
        private readonly Dictionary<
            string,
            C3SelectionHighlightMaterialDefinition> materials;

        public C3SelectionHighlightCatalog(C3Runtime.C3Process process, string gameRoot)
        {
            this.process = process;
            sections = C3AssetSet.ForActiveGameRoot(process, gameRoot);
            materials = LoadMaterials(sections.Of("materials").BrushMaterials);
        }

        public bool HasAssetChanges() => sections.HasAssetChanges(process);

        public C3SelectionHighlightMaterialDefinition Resolve(string name)
        {
            return materials.TryGetValue(
                name,
                out C3SelectionHighlightMaterialDefinition material)
                ? material
                : throw new InvalidDataException(
                    $"Unknown Cossacks selection material {name}");
        }

        public string ResolveTexturePath(
            C3SelectionHighlightMaterialDefinition material)
        {
            return sections.File(material.Texture.Path);
        }

        private static Dictionary<
            string,
            C3SelectionHighlightMaterialDefinition> LoadMaterials(
                IReadOnlyList<C3ObjectMaterialRow> rows)
        {
            Dictionary<string, C3SelectionHighlightMaterialDefinition> result =
                new(StringComparer.OrdinalIgnoreCase);
            foreach (C3ObjectMaterialRow material in rows)
            {
                if (string.IsNullOrWhiteSpace(material.Name) ||
                    !material.Texture.IsValid)
                {
                    continue;
                }

                result[material.Name] = new C3SelectionHighlightMaterialDefinition(
                    material.Name,
                    material.Texture,
                    material.Diffuse.Color,
                    material.FilterMode);
            }

            return result;
        }

    }
}
