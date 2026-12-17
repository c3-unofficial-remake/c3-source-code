// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Navigation
{
    public enum C3NavigationGridRowDirection
    {
        NegativeZ,
        PositiveZ
    }

    public sealed class C3NavigationGrid
    {
        private readonly int[] tags;

        public C3NavigationGrid(
            int width,
            int height,
            float cellSize,
            C3NavigationGridRowDirection rowDirection,
            int[] tags)
        {
            if (width <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(width),
                    "Navigation-grid width must be positive");
            }

            if (height <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(height),
                    "Navigation-grid height must be positive");
            }

            if (!float.IsFinite(cellSize) || cellSize <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cellSize),
                    "Navigation-grid cell size must be finite and positive");
            }

            if (!Enum.IsDefined(typeof(C3NavigationGridRowDirection), rowDirection))
            {
                throw new ArgumentOutOfRangeException(nameof(rowDirection));
            }

            if (tags.Length != checked(width * height))
            {
                throw new ArgumentException(
                    $"Expected {width * height} navigation tags, got {tags.Length}",
                    nameof(tags));
            }

            Width = width;
            Height = height;
            CellSize = cellSize;
            RowDirection = rowDirection;
            this.tags = tags;
        }

        // How a bridge's walkway rises over its cells: the gameplay data's
        // (C3BridgeRules.Walkway); none where the grid has no bridge cells
        // to stand on.
        public C3World.C3BridgeWalkway Bridge { get; set; }

        public int Width { get; }

        public int Height { get; }

        public float CellSize { get; }

        public C3NavigationGridRowDirection RowDirection { get; }

        public int GetTag(int column, int row)
        {
            if ((uint)column >= (uint)Width)
            {
                throw new ArgumentOutOfRangeException(nameof(column));
            }

            if ((uint)row >= (uint)Height)
            {
                throw new ArgumentOutOfRangeException(nameof(row));
            }

            return tags[row * Width + column];
        }
    }
}
