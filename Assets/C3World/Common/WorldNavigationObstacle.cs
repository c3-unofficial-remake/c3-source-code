// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3World
{
    public sealed class WorldNavigationObstacle
    {
        private readonly IReadOnlyList<int2> cellOffsets;

        public WorldNavigationObstacle(
            int priority,
            float cellSize,
            IReadOnlyList<int2> cellOffsets)
        {
            if (priority <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(priority));
            }

            if (!float.IsFinite(cellSize) || cellSize <= 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(cellSize));
            }

            if (cellOffsets.Count == 0)
            {
                throw new ArgumentException(
                    "A navigation obstacle must occupy at least one cell.",
                    nameof(cellOffsets));
            }

            int2[] copy = new int2[cellOffsets.Count];
            for (int index = 0; index < cellOffsets.Count; index++)
            {
                copy[index] = cellOffsets[index];
            }

            Array.Sort(copy, CellOffsetComparer.Instance);
            int uniqueCount = 1;
            for (int index = 1; index < copy.Length; index++)
            {
                if (!copy[index].Equals(copy[uniqueCount - 1]))
                {
                    copy[uniqueCount++] = copy[index];
                }
            }
            if (uniqueCount != copy.Length)
            {
                Array.Resize(ref copy, uniqueCount);
            }

            Priority = priority;
            CellSize = cellSize;
            this.cellOffsets = Array.AsReadOnly(copy);
        }

        public int Priority { get; }
        public float CellSize { get; }
        public IReadOnlyList<int2> CellOffsets => cellOffsets;

        private sealed class CellOffsetComparer : IComparer<int2>
        {
            public static readonly CellOffsetComparer Instance = new();

            public int Compare(int2 left, int2 right)
            {
                int row = left.y.CompareTo(right.y);
                return row != 0 ? row : left.x.CompareTo(right.x);
            }
        }
    }
}
