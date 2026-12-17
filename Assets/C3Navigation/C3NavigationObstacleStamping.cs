// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3Navigation
{
    public static class C3NavigationObstacleStamping
    {
        public static int2[] CreateCellOffsets(string[] rows)
        {
            if (rows.Length == 0)
            {
                return Array.Empty<int2>();
            }

            int width = rows[0].Length;
            int centerColumn = width / 2;
            int centerRow = rows.Length / 2;
            List<int2> offsets = new();
            for (int row = 0; row < rows.Length; row++)
            {
                if (rows[row].Length != width)
                {
                    throw new InvalidOperationException(
                        "Collision-mask rows have different widths");
                }

                for (int column = 0; column < width; column++)
                {
                    if (rows[row][column] == '1')
                    {
                        offsets.Add(new int2(
                            column - centerColumn,
                            row - centerRow));
                    }
                }
            }

            return offsets.ToArray();
        }
    }
}
