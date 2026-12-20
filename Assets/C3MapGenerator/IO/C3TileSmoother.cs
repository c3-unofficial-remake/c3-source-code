// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace C3MapGenerator.IO
{
    public readonly struct C3SmoothTile
    {
        public C3SmoothTile(string name, int index, float probability)
        {
            Name = name;
            Index = index;
            Probability = probability;
        }

        public string Name { get; }
        public int Index { get; }
        public float Probability { get; }
    }

    public sealed class C3SmoothTileGroup
    {
        internal C3SmoothTileGroup(C3SmoothTile[] choices, float probabilitySum)
        {
            Choices = choices;
            ProbabilitySum = probabilitySum;
        }

        public C3SmoothTile[] Choices { get; }
        public float ProbabilitySum { get; }
    }

    /// <summary>Equivalent of the original's scripted SmoothTiles lookup.</summary>
    public sealed class C3TileSmoother
    {
        private readonly string[] tileNames;
        private readonly Dictionary<string, int> tileIndices =
            new(StringComparer.Ordinal);
        private readonly C3SmoothTileGroup[][] items;

        public C3TileSmoother(string gameRoot) : this(C3GeneratorStage.For(gameRoot).Library)
        {
        }

        internal C3TileSmoother(C3GeneratorLibraryRow library)
        {
            // A map numbers its tiles by the summer palette, which lists the
            // library's tiles in another order; the library's others follow it.
            tileNames = (library.PaletteTileNames ?? Array.Empty<string>())
                .Concat(library.TileNames.Except(library.PaletteTileNames ?? Array.Empty<string>(), StringComparer.Ordinal))
                .ToArray();
            for (int index = 0; index < tileNames.Length; index++) tileIndices.TryAdd(tileNames[index], index);
            List<C3SmoothTileGroup[]> parsedItems = new();
            foreach (C3GeneratorSmoothListRow list in library.SmoothLists)
            {
                List<C3SmoothTileGroup> groups = new();
                foreach (C3GeneratorSmoothGroupRow group in list.Groups)
                {
                    List<C3SmoothTile> choices = new();
                    float probabilitySum = 0f;
                    foreach (C3GeneratorSmoothTileRow choice in group.Choices)
                    {
                        float probability = C3Numeric.F32(choice.Probability);
                        probabilitySum = C3Numeric.F32(probabilitySum + probability);
                        choices.Add(new C3SmoothTile(
                            choice.TileName,
                            tileIndices.TryGetValue(choice.TileName, out int tileIndex) ? tileIndex : -1,
                            probability));
                    }

                    groups.Add(new C3SmoothTileGroup(choices.ToArray(), probabilitySum));
                }

                parsedItems.Add(groups.ToArray());
            }

            items = parsedItems.ToArray();
        }

        public string[] TileNames => tileNames;

        public bool IsValidIndex(int index)
        {
            return index >= 0 && index < tileNames.Length;
        }

        public int Index(string name)
        {
            return tileIndices.TryGetValue(name, out int index) ? index : -1;
        }

        // points: a corner grid, (width + 1) by (height + 1), a tile a byte.
        public void Smooth(Span<byte> points, int width, int height, Func<float> random)
        {
            int stride = width + 1;
            for (int pass = 0; pass < 3; pass++)
            {
                for (int x = 0; x < width; x++)
                    for (int y = 0; y < height + 1; y++) Pair(points, y * stride + x, y * stride + x + 1, random);
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width + 1; x++) Pair(points, y * stride + x, (y + 1) * stride + x, random);
            }
        }

        private void Pair(Span<byte> points, int first, int second, Func<float> random)
        {
            if (points[first] == points[second]) return;
            (int firstChange, int secondChange) = NeighborTiles(points[first], points[second], random);
            if (firstChange >= 0) points[first] = (byte)firstChange;
            if (secondChange >= 0) points[second] = (byte)secondChange;
        }

        private (int Item, int FirstGroup, int SecondGroup, bool FirstZero, bool SecondZero) FindPair(int firstIndex, int secondIndex)
        {
            string firstName = IsValidIndex(firstIndex) ? tileNames[firstIndex] : string.Empty;
            string secondName = IsValidIndex(secondIndex) ? tileNames[secondIndex] : string.Empty;
            int selectedItem = -1;
            int minimumDistance = int.MaxValue;
            int selectedFirstGroup = -1;
            int selectedSecondGroup = -1;
            bool selectedFirstZero = false;
            bool selectedSecondZero = false;

            for (int itemIndex = 0; itemIndex < items.Length; itemIndex++)
            {
                C3SmoothTileGroup[] groups = items[itemIndex];
                int firstGroup = -1;
                int secondGroup = -1;
                bool firstZero = false;
                bool secondZero = false;
                for (int groupIndex = 0; groupIndex < groups.Length; groupIndex++)
                {
                    foreach (C3SmoothTile choice in groups[groupIndex].Choices)
                    {
                        if (choice.Name == firstName)
                        {
                            firstGroup = groupIndex;
                            firstZero = choice.Probability == 0f;
                        }

                        if (choice.Name == secondName)
                        {
                            secondGroup = groupIndex;
                            secondZero = choice.Probability == 0f;
                        }
                    }
                }

                int distance = Math.Abs(firstGroup - secondGroup);
                if (firstGroup != secondGroup && firstGroup >= 0 && secondGroup >= 0 &&
                    distance < minimumDistance)
                {
                    minimumDistance = distance;
                    selectedItem = itemIndex;
                    selectedFirstGroup = firstGroup;
                    selectedSecondGroup = secondGroup;
                    selectedFirstZero = firstZero;
                    selectedSecondZero = secondZero;
                }
            }

            return (selectedItem, selectedFirstGroup, selectedSecondGroup, selectedFirstZero, selectedSecondZero);
        }

        // Which smoothing list joins two tiles, and where each stands in it;
        // found once a pair, since the search reads every list.
        private readonly Dictionary<int, (int Item, int FirstGroup, int SecondGroup, bool FirstZero, bool SecondZero)> pairs = new();

        private (int First, int Second) NeighborTiles(
            int firstIndex,
            int secondIndex,
            Func<float> random)
        {
            if (!pairs.TryGetValue(firstIndex << 16 | secondIndex, out var pair))
                pairs.Add(firstIndex << 16 | secondIndex, pair = FindPair(firstIndex, secondIndex));
            (int selectedItem, int selectedFirstGroup, int selectedSecondGroup, bool selectedFirstZero, bool selectedSecondZero) = pair;
            if (selectedItem < 0)
            {
                return (-1, -1);
            }

            if (Math.Abs(selectedFirstGroup - selectedSecondGroup) == 1 &&
                (!selectedFirstZero || !selectedSecondZero))
            {
                return (-1, -1);
            }

            if (selectedFirstGroup - selectedSecondGroup == 2)
            {
                return (
                    RandomIndex(selectedItem, (selectedFirstGroup + selectedSecondGroup) / 2, random),
                    -1);
            }

            if (selectedSecondGroup - selectedFirstGroup == 2)
            {
                return (
                    -1,
                    RandomIndex(selectedItem, (selectedFirstGroup + selectedSecondGroup) / 2, random));
            }

            if (selectedFirstGroup < selectedSecondGroup)
            {
                return (-1, RandomIndex(selectedItem, selectedFirstGroup + 1, random));
            }

            return (RandomIndex(selectedItem, selectedSecondGroup + 1, random), -1);
        }

        private int RandomIndex(int itemIndex, int groupIndex, Func<float> random)
        {
            C3SmoothTileGroup group = items[itemIndex][groupIndex];
            float randomValue = C3Numeric.F32(random() * group.ProbabilitySum);
            float accumulated = 0f;
            foreach (C3SmoothTile choice in group.Choices)
            {
                accumulated = C3Numeric.F32(accumulated + choice.Probability);
                if (choice.Probability > 0f && randomValue < accumulated)
                {
                    return choice.Index;
                }
            }

            return -1;
        }
    }
}
