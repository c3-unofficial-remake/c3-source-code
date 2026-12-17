// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;

using C3MapGenerator.IO;
using C3Runtime;

namespace C3MapGenerator
{
    // The original's generator data as the generator API's functions and
    // the editor's pattern placement read it: the configuration, the
    // patterns, the tiles and the environment objects' properties, from
    // the generator stage's rows (C3GeneratorStage).
    internal sealed class C3GeneratorFileReader
    {
        // A cell's season number of desert.
        private const int Desert = 4;
        private readonly Lazy<Dictionary<int, int>> ordinaryTiles;
        private readonly C3GeneratorLibraryRow library;
        private readonly Lazy<C3GeneratorConfigRow> configuration;
        private readonly C3PatternLibrary patternLibrary;
        private readonly C3ObjectPropertyLibrary objectProperties;
        private readonly C3TileSmoother tileSmoother;
        // Past the summer tiles of the palette come its desert presets, which
        // the tile library may keep elsewhere: a desert tile's number on a
        // desert map is its library number less the offset; -1 where the
        // palette has no desert.
        private readonly int firstDesertPreset, desertOffset;
        // The desert routine's tile for each of the other seasons' tiles, in its order.
        private readonly Dictionary<string, string> desertTiles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GeneratorPattern> convertedPatterns =
            new(StringComparer.OrdinalIgnoreCase);

        // unreadable: files a test's game cannot read (C3GameInstallation.UnreadableGeneratorFile).
        // addons: what a match loads, whose Workshop mods' files win over the game's.
        internal C3GeneratorFileReader(string gameRoot, string? generatorConfigText = null,
            Func<string, bool>? unreadable = null, C3AddonSet? addons = null)
        {
            C3GeneratorStage stage = C3GeneratorStage.For(gameRoot, addons);
            library = stage.Library;
            patternLibrary = new C3PatternLibrary(stage);
            objectProperties = new C3ObjectPropertyLibrary(library.Objects, library.ExactScaleNames);
            tileSmoother = new C3TileSmoother(library);
            C3GeneratorDesertRow desert = library.Desert;
            foreach (C3GeneratorTileSwapRow swap in desert.Tiles) desertTiles.TryAdd(swap.From, swap.To);
            firstDesertPreset = Array.IndexOf(library.PaletteTileNames, desert.FirstPreset);
            desertOffset = firstDesertPreset < 0 ? 0 : tileSmoother.Index(desert.FirstPreset) - firstDesertPreset;
            ordinaryTiles = new Lazy<Dictionary<int, int>>(OrdinaryTiles);
            configuration = new Lazy<C3GeneratorConfigRow>(() => stage.Config(generatorConfigText, unreadable));
        }

        // How many terrain types the install generates; the menus offer only
        // those. Reads just the cfg, not the generator's libraries.
        internal static int TerrainTypeCount(string gameRoot, string? generatorConfigText = null)
        {
            return C3GeneratorStage.For(gameRoot).Config(generatorConfigText).TerrainTypes.Length;
        }

        internal C3GeneratorConfigRow Config => configuration.Value;
        internal C3GeneratorLibraryRow Library => library;
        internal string[] TileNames => tileSmoother.TileNames;

        // The pattern groups by name, each with its patterns in the
        // configuration's order; the original keeps the first group of a name.
        internal Dictionary<string, string[]> Groups()
        {
            Dictionary<string, string[]> groups = new(StringComparer.Ordinal);
            foreach (C3GeneratorGroupRow group in configuration.Value.Groups)
                if (!groups.ContainsKey(group.Name)) groups.Add(group.Name, Array.ConvertAll(group.Choices, choice => choice.Pattern));
            return groups;
        }

        // A terrain type's mask image as RGBA bytes, rows from its top.
        internal (byte[] Rgba, int Width, int Height) LoadTerrainMask(string relativePath, string fileName)
        {
            C3GeneratorMaskRow[] masks = Masks(relativePath);
            int found = Array.FindIndex(masks, mask => mask.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (found < 0) throw new FileNotFoundException("The terrain type has no such mask.", fileName);
            C3TgaImage image = C3ImageReader.LoadTga(masks[found].File);
            return (System.Runtime.InteropServices.MemoryMarshal.AsBytes(image.Pixels.AsSpan(0, image.Width * image.Height)).ToArray(),
                image.Width, image.Height);
        }

        // The masks of a terrain type, by the path the configuration gives it.
        internal C3GeneratorMaskRow[] Masks(string terrainPath)
        {
            foreach (C3GeneratorTerrainRow terrain in configuration.Value.TerrainTypes)
                if (terrain.Path == terrainPath) return terrain.Masks;
            throw new DirectoryNotFoundException($"The generator configuration lists no terrain type {terrainPath}.");
        }

        internal bool HasPattern(string name) => convertedPatterns.ContainsKey(name) || patternLibrary.Has(name);

        internal bool TryLoadPattern(
            string name,
            [NotNullWhen(true)] out GeneratorPattern? pattern)
        {
            try
            {
                pattern = LoadPattern(name);
                return true;
            }
            catch (KeyNotFoundException)
            {
                pattern = null;
                return false;
            }
            // A pattern of a mod's library that does not read stands nowhere,
            // as a missing one does; the log says which and why, once.
            catch (System.IO.InvalidDataException exception)
            {
                if (unreadable.Add(name)) UnityEngine.Debug.LogWarning($"The generator pattern '{name}' does not read: {exception.Message}");
                pattern = null;
                return false;
            }
        }

        private readonly HashSet<string> unreadable = new(StringComparer.OrdinalIgnoreCase);

        // The original's tile smoothing over a corner grid, (width + 1) by (height + 1).
        internal void SmoothTiles(Span<byte> points, int width, int height, GeneratorRandom rng) =>
            tileSmoother.Smooth(points, width, height, rng.Random);

        // A map of the season shows the summer tiles as its own: a desert
        // map's are the desert presets, by the ground's height for bare rock.
        // With a grid of seasons a cell, only its cells of the season; their
        // neighbours blend into them where the terrain draws the border
        // (C3TerrainBuilder.CornerMaterial).
        internal void SeasonTiles(Span<byte> tiles, ReadOnlySpan<float> heights, int width, int height, int season,
            ReadOnlySpan<byte> seasons = default)
        {
            if (season != Desert || firstDesertPreset < 0) return;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if (seasons.IsEmpty || seasons[y * width + x] == season)
                        DesertCell(tiles.Slice((y * width + x) * 4, 4), heights, width, x, y);
        }

        // A cell's corners, top-left, bottom-left, top-right, bottom-right,
        // as a desert map shows them, by the heights of their points (a
        // stride of width + 1).
        internal void DesertCell(Span<byte> corners, ReadOnlySpan<float> heights, int width, int x, int y)
        {
            int stride = width + 1;
            for (int corner = 0; corner < 4; corner++)
                corners[corner] = (byte)DesertTile(corners[corner], heights[(y + corner % 2) * stride + x + corner / 2]);
        }

        // The pattern with its tiles as a map of the season shows them
        // there: a generated map is laid in its season whole, an editor placement
        // only the pattern's own tiles, over the heights it left.
        internal GeneratorPattern InSeason(GeneratorPattern pattern, float px, float pz, ReadOnlySpan<float> heights, int width,
            int height, bool desert)
        {
            if (!desert || firstDesertPreset < 0) return pattern;
            int left = (int)Math.Floor(px - ((pattern.Width - 1) / 2));
            int top = (int)Math.Floor(pz - ((pattern.Height - 1) / 2));
            int cellWidth = pattern.Width - 1, stride = width + 1;
            var tiles = new TileRecord[pattern.TileRecords.Length];
            for (int index = 0; index < tiles.Length; index++)
            {
                int x = Math.Clamp(left + index % cellWidth + width / 2, 0, width - 1);
                int y = Math.Clamp(top + index / cellWidth + height / 2, 0, height - 1);
                TileRecord tile = pattern.TileRecords[index];
                tiles[index] = new TileRecord(DesertTile(tile.TopLeft, heights[y * stride + x]),
                    DesertTile(tile.BottomLeft, heights[(y + 1) * stride + x]), DesertTile(tile.TopRight, heights[y * stride + x + 1]),
                    DesertTile(tile.BottomRight, heights[(y + 1) * stride + x + 1]));
            }
            return pattern.WithTiles(tiles);
        }

        // A desert tile back on the other seasons' ground: the tile a desert map turns
        // into it, the first where several do. Tiles both show stay.
        internal int OrdinaryTile(int index) =>
            ordinaryTiles.Value.TryGetValue(index, out int tile) ? tile : index;

        private Dictionary<int, int> OrdinaryTiles()
        {
            var tiles = new Dictionary<int, int>();
            foreach (string name in desertTiles.Keys)
            {
                int from = tileSmoother.Index(name);
                int to = from >= 0 ? DesertTile(from, 0f) : -1;
                if (to >= firstDesertPreset) tiles.TryAdd(to, from);
            }
            return tiles;
        }

        // A tile as a desert map shows it, by the height of its point for bare rock.
        internal int DesertTile(int index, float height)
        {
            if (!tileSmoother.IsValidIndex(index) || index >= firstDesertPreset) return index;
            string name = tileSmoother.TileNames[index];
            C3GeneratorDesertRow desert = library.Desert;
            if (name == desert.BareRock && height > desert.BareRockLow && height < desert.BareRockHigh &&
                (height > desert.BareRockGapHigh || height < desert.BareRockGapLow))
                return DesertPreset(desert.BareRockTile);
            if (!desertTiles.TryGetValue(name, out string? replacement)) return index;
            int replacementIndex = DesertPreset(replacement);
            return replacementIndex >= 0 ? replacementIndex : index;
        }

        // A tile's number as a desert map takes it: a desert preset's by its
        // place in the palette's desert block.
        private int DesertPreset(string name)
        {
            int index = tileSmoother.Index(name);
            return Array.IndexOf(library.PaletteTileNames, name) >= firstDesertPreset ? index - desertOffset : index;
        }

        internal bool IsCollisionEnabled(string basename)
        {
            return objectProperties.Load(basename).CollisionEnabled;
        }

        internal GeneratorVector3 ScaleMidpoint(string basename, float x, float y, float z)
        {
            C3Vector3 midpoint = objectProperties.ScaleBounds(basename, x, y, z).Midpoint;
            return new GeneratorVector3(midpoint.X, midpoint.Y, midpoint.Z);
        }

        private GeneratorPattern LoadPattern(string name)
        {
            if (convertedPatterns.TryGetValue(name, out GeneratorPattern? cached))
            {
                return cached;
            }

            C3Pattern pattern = patternLibrary.Load(name);
            GeneratorPattern converted = ConvertPattern(pattern);
            convertedPatterns.Add(name, converted);
            return converted;
        }

        private static GeneratorPattern ConvertPattern(C3Pattern source)
        {
            int cellWidth = source.Width - 1;
            int cellHeight = source.Height - 1;
            bool[,] mask = new bool[cellHeight, cellWidth];
            byte[,] collision = new byte[cellHeight * 2, cellWidth * 2];
            float[,] heights = new float[source.Height, source.Width];
            for (int z = 0; z < cellHeight; z++)
            {
                for (int x = 0; x < cellWidth; x++)
                {
                    mask[z, x] = source.Binary.Mask[z][x];
                    if (mask[z, x])
                    {
                        continue;
                    }

                    byte[] record = source.Binary.CollisionRecords[z * cellWidth + x];
                    for (int sub = 0; sub < 4; sub++)
                    {
                        int tagValue = BitConverter.ToInt32(record, sub * 4);
                        if (tagValue is < 0 or > 255)
                            throw new System.IO.InvalidDataException($"its cell {x}, {z} has the navigation tag {tagValue}, past a byte");
                        collision[z * 2 + sub / 2, x * 2 + sub % 2] = (byte)tagValue;
                    }
                }
            }

            for (int z = 0; z < source.Height; z++)
            {
                for (int x = 0; x < source.Width; x++)
                {
                    heights[z, x] = source.Binary.HeightField[z][x];
                }
            }

            TileRecord[] tileRecords = new TileRecord[source.Binary.TileRecords.Length];
            for (int index = 0; index < tileRecords.Length; index++)
            {
                byte[] record = source.Binary.TileRecords[index];
                tileRecords[index] = new TileRecord(record[0], record[1], record[2], record[3]);
            }

            GeneratorPatternObject[] objects = new GeneratorPatternObject[source.Objects.Length];
            for (int index = 0; index < objects.Length; index++)
            {
                C3PatternObject item = source.Objects[index];
                objects[index] = new GeneratorPatternObject
                {
                    Race = item.Race,
                    Basename = item.BaseName,
                    Position = new GeneratorVector3(item.Position.X, item.Position.Y, item.Position.Z),
                    Direction = new GeneratorVector3(item.Direction.X, item.Direction.Y, item.Direction.Z),
                    Up = new GeneratorVector3(item.Up.X, item.Up.Y, item.Up.Z),
                    Scaling = new GeneratorVector3(item.Scaling.X, item.Scaling.Y, item.Scaling.Z)
                };
            }

            return new GeneratorPattern
            {
                Name = source.Name,
                Width = source.Width,
                Height = source.Height,
                TilesStand = source.TilesStand,
                GameObjectsStand = source.GameObjectsStand,
                HeightFieldStand = source.HeightFieldStand,
                HeightFieldReplace = source.HeightFieldReplace,
                HeightFieldReplaceForWater = source.HeightFieldReplaceForWater,
                HeightFieldUseRandomScale = source.HeightFieldUseRandomScale,
                HeightFieldMinScale = source.HeightFieldMinScale,
                HeightFieldMaxScale = source.HeightFieldMaxScale,
                HeightFieldScale = source.HeightFieldScale,
                TerrainScale = source.TerrainScale,
                ObjectsScale = source.ObjectsScale,
                HeightFieldSmooth = source.HeightFieldSmooth,
                HeightFieldSmoothRadius = source.HeightFieldSmoothRadius,
                HeightFieldSmoothFactor = source.HeightFieldSmoothFactor,
                HeightFieldSmoothOffset = source.HeightFieldSmoothOffset,
                PatternMaskStand = source.MaskStand,
                PatternMaskReverseStand = source.InverseMaskStand,
                CollisionStand = source.CollisionStand,
                OffsetX = source.OffsetX,
                OffsetZ = source.OffsetZ,
                ObjectsOffset = source.ObjectsOffset,
                ObjectsHeightOffset = source.ObjectsHeightOffset,
                IgnoreMatrix = source.IgnoreMatrix,
                ObjectAutoOffset = source.ObjectAutoOffset,
                HeightFieldMin = source.HeightFieldMin,
                HeightFieldOffset = source.HeightFieldOffset,
                Mask = mask,
                Collision = collision,
                HeightField = heights,
                TileRecords = tileRecords,
                Objects = objects,
                WaterFields = source.WaterFields
            };
        }
    }
}
