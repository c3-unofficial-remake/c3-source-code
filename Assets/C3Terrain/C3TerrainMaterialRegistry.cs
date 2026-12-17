// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using System.IO;
using C3Materials;
using C3Assets;

namespace C3Terrain
{
    public enum C3TerrainSeason
    {
        Summer,
        Winter,
        Autumn,
        Spring
    }

    // Every season's palette, one after another: a cell's tile index is the
    // same in each, and its season picks the palette it shows. Autumn and
    // spring are summer's where the terrain has no palette of theirs; a
    // terrain package such as a Workshop mod may bring them.
    internal sealed class C3TerrainMaterialRegistry
    {
        // A cell names its tile in a byte; a mod may append tiles to the
        // base game's palette.
        private const int MaximumPaletteSize = 256;

        private C3TerrainMaterialRegistry(
            IReadOnlyList<C3TerrainMaterial> palette,
            int[] defaults,
            int[] sizes,
            int[] offsets,
            bool[] own,
            C3TerrainSeason mapSeason,
            IReadOnlyDictionary<string, string> alphaTexturePaths)
        {
            Palette = palette;
            this.defaults = defaults;
            this.sizes = sizes;
            this.offsets = offsets;
            this.own = own;
            MapSeason = mapSeason;
            AlphaTexturePaths = alphaTexturePaths;
        }

        // Each season's default tile, as a palette index, its palette's
        // size and first index, and whether the palette is its own.
        private readonly int[] defaults, sizes, offsets;
        private readonly bool[] own;

        public IReadOnlyList<C3TerrainMaterial> Palette { get; }

        public C3TerrainSeason MapSeason { get; }

        // The map season's default tile, as a palette index.
        public int DefaultMaterialIndex => defaults[(int)MapSeason];

        // The map season's first palette index and its palette's size.
        public int MapOffset => Offset(MapSeason);
        public int MapSize => sizes[(int)MapSeason];

        public int Offset(C3TerrainSeason season) => offsets[(int)season];

        // Whether the terrain has a palette of the season's own, not summer's.
        public bool HasOwnPalette(C3TerrainSeason season) => own[(int)season];

        // The palette a cell's season shows: desert's is summer's, with its own tiles.
        public static C3TerrainSeason PaletteOf(C3CellSeason season) => season switch
        {
            C3CellSeason.Winter => C3TerrainSeason.Winter,
            C3CellSeason.Autumn => C3TerrainSeason.Autumn,
            C3CellSeason.Spring => C3TerrainSeason.Spring,
            _ => C3TerrainSeason.Summer
        };

        // A cell's tile in the palette of the season it shows
        // (C3Heightmap.Shown; Map the map's); a tile the palette lacks is its default.
        public int Index(int tile, C3CellSeason shown)
        {
            C3TerrainSeason palette = shown == C3CellSeason.Map ? MapSeason : PaletteOf(shown);
            return tile >= 0 && tile < sizes[(int)palette] ? tile + Offset(palette) : defaults[(int)palette];
        }

        // The default tile of the palette a palette index is in.
        public int DefaultOf(int index)
        {
            for (int season = offsets.Length - 1; season >= 0; season--)
                if (own[season] && index >= offsets[season]) return defaults[season];
            return defaults[0];
        }

        public IReadOnlyDictionary<string, string> AlphaTexturePaths { get; }

        public static C3TerrainMaterialRegistry Load(
            C3Runtime.C3Process process,
            string gameRoot,
            C3TerrainSeason season)
        {
            return Load(C3Assets.C3AssetSet.ForActiveGameRoot(process, gameRoot), season);
        }

        public static C3TerrainMaterialRegistry Load(
            C3Assets.C3AssetSet catalog,
            C3TerrainSeason season)
        {
            C3TerrainRow mapped = catalog.Of("terrain").Terrain;
            Dictionary<string, C3TerrainTileBlockRow> blockDefinitions =
                LoadTileBlocks(mapped);
            Dictionary<string, C3TerrainMaterialRow> materials =
                LoadMaterials(mapped);
            Dictionary<string, string> alphaTextures = LoadAlphaTextures(mapped);

            List<C3TerrainMaterial> palette = new();
            int count = Enum.GetValues(typeof(C3TerrainSeason)).Length;
            int[] defaults = new int[count], sizes = new int[count], offsets = new int[count];
            bool[] own = new bool[count];
            for (int index = 0; index < count; index++)
            {
                var each = (C3TerrainSeason)index;
                // Summer and winter every terrain has; the others only some.
                if (each is C3TerrainSeason.Autumn or C3TerrainSeason.Spring && !HasPreset(mapped, each))
                {
                    (defaults[index], sizes[index], offsets[index]) = (defaults[0], sizes[0], offsets[0]);
                    continue;
                }
                (List<string> paletteNames, int defaultIndex) = LoadPreset(mapped, each);
                if (paletteNames.Count is 0 or > MaximumPaletteSize)
                {
                    throw InvalidData(
                        $"{each} terrain palette contains {paletteNames.Count} entries; " +
                        $"expected 1 to {MaximumPaletteSize}");
                }

                own[index] = true;
                offsets[index] = palette.Count;
                sizes[index] = paletteNames.Count;
                defaults[index] = palette.Count + Math.Min(Math.Max(defaultIndex, 0), paletteNames.Count - 1);
                foreach (string name in paletteNames)
                    palette.Add(Material(name, blockDefinitions, materials));
            }

            return new C3TerrainMaterialRegistry(palette, defaults, sizes, offsets, own, season, alphaTextures);
        }

        private static bool HasPreset(C3TerrainRow catalog, C3TerrainSeason season)
        {
            foreach (C3TerrainPresetRow candidate in catalog.Presets)
                if (candidate.SetName.Equals(season.ToString(), StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static C3TerrainMaterial Material(string name, Dictionary<string, C3TerrainTileBlockRow> blockDefinitions,
            Dictionary<string, C3TerrainMaterialRow> materials)
        {
            blockDefinitions.TryGetValue(
                name,
                out C3TerrainTileBlockRow block);
            if (string.IsNullOrEmpty(block.TileBlockName))
            {
                block = C3TerrainTileBlockRow.Default;
            }

            if (!materials.TryGetValue(
                    name,
                    out C3TerrainMaterialRow material))
            {
                throw InvalidData($"material {name} was not found among the tile materials");
            }

            string? diffuseTexturePath = material.Texture.Value;
            if (string.IsNullOrWhiteSpace(diffuseTexturePath))
            {
                throw InvalidData($"material {name} has no diffuse texture");
            }

            return new C3TerrainMaterial(
                name,
                block.Rows,
                block.Columns,
                block.AlphaTileSize,
                block.AlphaColumns,
                block.AlphaRows,
                block.TileXOffset,
                block.TileYOffset,
                block.AngleX,
                block.AngleZ,
                diffuseTexturePath,
                material.AlphaTextureName,
                material.Steep,
                material.Paintable);
        }

        private static (List<string>, int) LoadPreset(
            C3TerrainRow catalog,
            C3TerrainSeason season)
        {
            string setName = season.ToString();
            C3TerrainPresetRow? selected = null;
            foreach (C3TerrainPresetRow candidate in catalog.Presets)
            {
                if (candidate.SetName.Equals(
                        setName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    selected = candidate;
                    break;
                }
            }

            C3TerrainPresetRow preset = selected ?? throw InvalidData(
                $"{season} terrain preset was not found");
            List<string> names = new();
            foreach (string block in preset.Blocks)
            {
                if (!string.IsNullOrEmpty(block))
                {
                    names.Add(block);
                }
            }

            return (names, preset.DefaultIndex);
        }

        private static Dictionary<string, C3TerrainTileBlockRow> LoadTileBlocks(
            C3TerrainRow catalog)
        {
            Dictionary<string, C3TerrainTileBlockRow> blocks =
                new(StringComparer.OrdinalIgnoreCase);
            foreach (C3TerrainTileBlockRow block in catalog.Blocks)
            {
                if (string.IsNullOrEmpty(block.TileBlockName))
                {
                    continue;
                }

                blocks[block.TileBlockName] = block;
            }

            return blocks;
        }

        private static Dictionary<string, C3TerrainMaterialRow> LoadMaterials(
            C3TerrainRow catalog)
        {
            Dictionary<string, C3TerrainMaterialRow> materials =
                new(StringComparer.OrdinalIgnoreCase);
            foreach (C3TerrainMaterialRow material in catalog.Materials)
            {
                if (string.IsNullOrEmpty(material.Name))
                {
                    continue;
                }

                materials[material.Name] = material;
            }

            return materials;
        }

        private static Dictionary<string, string> LoadAlphaTextures(
            C3TerrainRow catalog)
        {
            Dictionary<string, string> textures = new(StringComparer.OrdinalIgnoreCase);
            foreach (C3TerrainAlphaRow alpha in catalog.Alphas)
                if (alpha.Texture.IsValid) textures[alpha.Name] = alpha.Texture.Value!;
            return textures;
        }

        private static InvalidDataException InvalidData(string message)
        {
            return new InvalidDataException($"Invalid Cossacks 3 terrain metadata: {message}");
        }

    }

    internal sealed class C3TerrainMaterial
    {
        public C3TerrainMaterial(
            string name,
            int rows,
            int columns,
            int alphaTileSize,
            int alphaColumns,
            int alphaRows,
            float tileXOffset,
            float tileYOffset,
            float angleX,
            float angleZ,
            string diffuseTexturePath,
            string alphaTextureName,
            bool steep = false,
            bool paintable = false)
        {
            Name = name;
            Steep = steep;
            Paintable = paintable;
            Rows = Math.Max(rows, 1);
            Columns = Math.Max(columns, 1);
            AlphaTileSize = Math.Max(alphaTileSize, 1);
            AlphaColumns = Math.Max(alphaColumns, 1);
            AlphaRows = Math.Max(alphaRows, 1);
            TileXOffset = tileXOffset;
            TileYOffset = tileYOffset;
            AngleX = angleX;
            AngleZ = angleZ;
            DiffuseTexturePath = diffuseTexturePath;
            AlphaTextureName = string.IsNullOrEmpty(alphaTextureName) ? "alpha" : alphaTextureName;
        }

        public string Name { get; }
        public int Rows { get; }
        public int Columns { get; }
        public int AlphaTileSize { get; }
        public int AlphaColumns { get; }
        public int AlphaRows { get; }
        public float TileXOffset { get; }
        public float TileYOffset { get; }
        public float AngleX { get; }
        public float AngleZ { get; }
        public string DiffuseTexturePath { get; }
        public string AlphaTextureName { get; }
        public bool Steep { get; }
        public bool Paintable { get; }
    }
}
