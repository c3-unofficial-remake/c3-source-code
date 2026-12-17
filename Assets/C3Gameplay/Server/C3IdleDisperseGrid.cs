// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Navigation;
using Unity.Mathematics;

namespace C3Gameplay
{
    internal sealed class C3IdleDisperseGrid
    {
        internal const float CellSize = 0.8f;
        private const int SearchRadius = 6;
        private readonly Dictionary<int2, int> occupancy = new();

        // Standing units per cell, for a world snapshot.
        internal Dictionary<int2, int> Occupancy => occupancy;

        // Canonical Unity X/Z, centered map, rows increase toward +Z.
        // This grid is independent of navigation's row direction and resolution.
        internal static int2 Cell(float2 worldXZ, float2 halfSize) =>
            (int2)math.floor((worldXZ + halfSize) / CellSize);

        internal void Remove(int2 cell)
        {
            int count = occupancy[cell];
            if (count == 1)
            {
                occupancy.Remove(cell);
            }
            else
            {
                occupancy[cell] = count - 1;
            }
        }

        internal void Add(int2 cell)
        {
            occupancy.TryGetValue(cell, out int count);
            occupancy[cell] = count + 1;
        }

        internal bool HasCrowd(int2 center, float radius, int minimumOccupants)
        {
            int extent = (int)math.ceil(radius / CellSize);
            int count = 0;
            for (int row = -extent; row <= extent; row++)
            {
                for (int column = -extent; column <= extent; column++)
                {
                    occupancy.TryGetValue(center + new int2(column, row), out int occupants);
                    count += occupants;
                    if (count >= minimumOccupants)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal bool TryFindDestination(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags tags,
            float2 position,
            ref Random random,
            out float2 destination)
        {
            float2 halfSize = new float2(map.Width, map.Height) *
                map.CellSize * 0.5f;
            int2 origin = Cell(position, halfSize);
            int minimumIndex = random.NextInt(8, 24);
            int index = 0;
            for (int radius = 1; radius <= SearchRadius; radius++)
            {
                for (int edge = 0; edge < 4; edge++)
                {
                    for (int offset = -radius; offset <= radius; offset++)
                    {
                        index++;
                        if (index < minimumIndex || index >= 191)
                        {
                            continue;
                        }

                        int2 cell = origin + (edge switch
                        {
                            0 => new int2(-radius, offset),
                            1 => new int2(radius, offset),
                            2 => new int2(offset, -radius),
                            _ => new int2(offset, radius)
                        });
                        float2 corner = new float2(cell.x, cell.y) * CellSize - halfSize;
                        if (math.any(cell < 0) || occupancy.ContainsKey(cell) ||
                            !IsOpen(ref map, tags, corner))
                        {
                            continue;
                        }

                        destination = corner + random.NextFloat2() * CellSize;
                        // The original does not fall back when this second check fails.
                        return IsOpen(ref map, tags, destination);
                    }
                }
            }

            destination = position + random.NextFloat2Direction() * SearchRadius;
            return IsOpen(ref map, tags, destination);
        }

        internal static bool IsOpen(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags tags,
            float2 position) =>
            C3NavigationMapQueries.TryWorldToCell(
                ref map, new float3(position.x, 0f, position.y), out var cell) &&
            C3NavigationMapQueries.GetTag(ref map, tags, cell) == 0;
    }
}
