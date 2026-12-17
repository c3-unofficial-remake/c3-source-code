// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3Navigation
{
    public struct C3NavigationTopologyZone
    {
        public int Index;
        public int CellCount;
        public float2 OriginalCenter;
        public float2 Center;
        public int FirstLink;
        public int LinkCount;
        public byte Main;

        public bool IsMain => Main != 0;
    }

    public struct C3NavigationTopologyLink
    {
        public int TargetZoneIndex;
        public int SourceCellIndex;
        public int TargetCellIndex;
        public byte DirectTrace;
        public int ExpandedCellOffset;
        public int ExpandedCellCount;
        public byte ExpandedCellsValid;
    }

    internal static class C3NavigationTopologyBuilder
    {
        private const double NavigationCellSize = 0.5;
        private const double CenterGridEpsilon = 0.000001;
        private const int TopologyZoneSize = 15;

        [C3ProcessShared("constant table")]
        private static readonly int2[] MainNeighbourOrder =
        {
            new(-1, 0),
            new(1, 0),
            new(0, -1),
            new(0, 1),
            new(-1, -1),
            new(-1, 1),
            new(1, -1),
            new(1, 1)
        };

        [C3ProcessShared("constant table")]
        private static readonly int2[] AdditionalNeighbourOrder =
        {
            new(0, 1),
            new(0, -1),
            new(1, 0),
            new(-1, 0),
            new(1, 1),
            new(-1, 1),
            new(1, -1),
            new(-1, -1)
        };

        [C3ProcessShared("constant table")]
        private static readonly int2[] LinkNeighbourOrder =
        {
            new(-1, 0),
            new(1, 0),
            new(0, -1),
            new(0, 1),
            new(-1, -1),
            new(-1, 1),
            new(1, -1),
            new(1, 1)
        };

        internal static BuildResult Build(
            C3NavigationGrid grid,
            int[] collisionInterfacePriorities)
        {
            if (Math.Abs(grid.CellSize - NavigationCellSize) > 0.000001)
            {
                throw new InvalidOperationException(
                    "Native Cossacks topology requires 0.5-unit cells");
            }

            int zoneSize = TopologyZoneSize;

            return BuildCore(
                grid,
                zoneSize,
                zoneSize,
                collisionInterfacePriorities);
        }

        private static BuildResult BuildCore(
            C3NavigationGrid grid,
            int zoneSize,
            int maxZoneSize,
            int[] collisionInterfacePriorities)
        {
            int cellCount = checked(grid.Width * grid.Height);
            bool[] passable = new bool[cellCount];
            int[] zoneByCell = new int[cellCount];
            int[] buildDistance = new int[cellCount];
            Array.Fill(zoneByCell, -1);
            Array.Fill(buildDistance, -1);
            for (int row = 0; row < grid.Height; row++)
            {
                int rowOffset = row * grid.Width;
                for (int column = 0; column < grid.Width; column++)
                {
                    int cellIndex = rowOffset + column;
                    passable[rowOffset + column] =
                        C3NavigationTraversalProfiles.CanEnterTopology(
                            grid.GetTag(column, row),
                            collisionInterfacePriorities[cellIndex]);
                }
            }

            List<BuildZone> zones = new();
            BuildMainZones(
                grid,
                zoneSize,
                maxZoneSize,
                passable,
                zoneByCell,
                buildDistance,
                zones);
            BuildAdditionalZones(
                grid,
                maxZoneSize,
                passable,
                zoneByCell,
                buildDistance,
                zones);
            CalculateCenters(
                grid,
                passable,
                zoneByCell,
                zones);

            int[] topologyDistance = BuildTopologyDistances(
                grid,
                zoneByCell,
                zones);
            BuildLinks(
                grid,
                zoneByCell,
                topologyDistance,
                zones,
                collisionInterfacePriorities);
            return Flatten(
                grid,
                zoneSize,
                zoneByCell,
                topologyDistance,
                zones);
        }

        private static void BuildMainZones(
            C3NavigationGrid grid,
            int zoneSize,
            int maxZoneSize,
            bool[] passable,
            int[] zoneByCell,
            int[] buildDistance,
            List<BuildZone> zones)
        {
            for (int blockRow = 0;
                 blockRow <= grid.Height / zoneSize;
                 blockRow++)
            {
                for (int blockColumn = 0;
                     blockColumn <= grid.Width / zoneSize;
                     blockColumn++)
                {
                    int seedColumn =
                        blockColumn * zoneSize + zoneSize / 2;
                    int seedRow = blockRow * zoneSize + zoneSize / 2;
                    if (!IsValid(grid, seedColumn, seedRow))
                    {
                        continue;
                    }

                    int seedIndex = CellIndex(grid, seedColumn, seedRow);
                    if (!passable[seedIndex] || zoneByCell[seedIndex] >= 0)
                    {
                        continue;
                    }

                    int zoneIndex = zones.Count;
                    zones.Add(new BuildZone
                    {
                        Index = zoneIndex,
                        Main = true,
                        OriginalCenter = GridCoordinateToWorld(
                            grid,
                            blockColumn * zoneSize + zoneSize * 0.5,
                            blockRow * zoneSize + zoneSize * 0.5)
                    });
                    zoneByCell[seedIndex] = zoneIndex;
                    buildDistance[seedIndex] = 0;
                }
            }

            for (int distance = 0; distance <= maxZoneSize; distance++)
            {
                bool changed = false;
                for (int column = 0; column < grid.Width; column++)
                {
                    for (int row = 0; row < grid.Height; row++)
                    {
                        int index = CellIndex(grid, column, row);
                        if (zoneByCell[index] >= 0 || !passable[index])
                        {
                            continue;
                        }

                        foreach (int2 offset in MainNeighbourOrder)
                        {
                            int neighbourColumn = column + offset.x;
                            int neighbourRow = row + offset.y;
                            if (!IsValid(
                                    grid,
                                    neighbourColumn,
                                    neighbourRow))
                            {
                                continue;
                            }

                            int neighbourIndex = CellIndex(
                                grid,
                                neighbourColumn,
                                neighbourRow);
                            if (buildDistance[neighbourIndex] != distance)
                            {
                                continue;
                            }

                            zoneByCell[index] = zoneByCell[neighbourIndex];
                            buildDistance[index] = distance + 1;
                            changed = true;
                            break;
                        }
                    }
                }

                if (!changed)
                {
                    break;
                }
            }
        }

        private static void BuildAdditionalZones(
            C3NavigationGrid grid,
            int maxZoneSize,
            bool[] passable,
            int[] zoneByCell,
            int[] buildDistance,
            List<BuildZone> zones)
        {
            for (int seedColumn = 0;
                 seedColumn < grid.Width;
                 seedColumn++)
            {
                for (int seedRow = 0;
                     seedRow < grid.Height;
                     seedRow++)
                {
                    int seedIndex = CellIndex(
                        grid,
                        seedColumn,
                        seedRow);
                    if (zoneByCell[seedIndex] >= 0 || !passable[seedIndex])
                    {
                        continue;
                    }

                    int zoneIndex = zones.Count;
                    zones.Add(new BuildZone
                    {
                        Index = zoneIndex,
                        Main = false,
                        OriginalCenter = GridCoordinateToWorld(
                            grid,
                            seedColumn + 0.5,
                            seedRow + 0.5)
                    });
                    zoneByCell[seedIndex] = zoneIndex;
                    buildDistance[seedIndex] = 0;

                    for (int distance = 0;
                         distance < maxZoneSize;
                         distance++)
                    {
                        bool changed = false;
                        for (int deltaColumn = -distance;
                             deltaColumn <= distance;
                             deltaColumn++)
                        {
                            for (int deltaRow = -distance;
                                 deltaRow <= distance;
                                 deltaRow++)
                            {
                                int column = seedColumn + deltaColumn;
                                int row = seedRow + deltaRow;
                                if (!IsValid(grid, column, row))
                                {
                                    continue;
                                }

                                int index = CellIndex(grid, column, row);
                                if (zoneByCell[index] != zoneIndex ||
                                    buildDistance[index] != distance)
                                {
                                    continue;
                                }

                                foreach (int2 offset in
                                         AdditionalNeighbourOrder)
                                {
                                    int neighbourColumn = column + offset.x;
                                    int neighbourRow = row + offset.y;
                                    if (!IsValid(
                                            grid,
                                            neighbourColumn,
                                            neighbourRow))
                                    {
                                        continue;
                                    }

                                    int neighbourIndex = CellIndex(
                                        grid,
                                        neighbourColumn,
                                        neighbourRow);
                                    if (!passable[neighbourIndex])
                                    {
                                        continue;
                                    }

                                    int oldZone = zoneByCell[neighbourIndex];
                                    int nextDistance = distance + 1;
                                    if (oldZone < 0 ||
                                        oldZone != zoneIndex &&
                                        buildDistance[neighbourIndex] >
                                        nextDistance)
                                    {
                                        zoneByCell[neighbourIndex] = zoneIndex;
                                        buildDistance[neighbourIndex] =
                                            nextDistance;
                                        changed = true;
                                    }
                                }
                            }
                        }

                        if (!changed)
                        {
                            break;
                        }
                    }
                }
            }
        }

        private static unsafe void CalculateCenters(
            C3NavigationGrid grid,
            bool[] passable,
            int[] zoneByCell,
            List<BuildZone> zones)
        {
            long[] columnSums = new long[zones.Count];
            long[] rowSums = new long[zones.Count];
            int[] cellCounts = new int[zones.Count];
            CellBounds[] bounds = new CellBounds[zones.Count];
            for (int column = 0; column < grid.Width; column++)
            {
                for (int row = 0; row < grid.Height; row++)
                {
                    int zoneIndex = zoneByCell[CellIndex(grid, column, row)];
                    if (zoneIndex < 0)
                    {
                        continue;
                    }

                    columnSums[zoneIndex] += column;
                    rowSums[zoneIndex] += row;
                    cellCounts[zoneIndex]++;
                    bounds[zoneIndex].Include(column, row);
                }
            }

            for (int zoneIndex = 0;
                 zoneIndex < zones.Count;
                 zoneIndex++)
            {
                BuildZone zone = zones[zoneIndex];
                zone.CellCount = cellCounts[zoneIndex];
                double meanColumn =
                    (double)columnSums[zoneIndex] / zone.CellCount;
                double meanRow =
                    (double)rowSums[zoneIndex] / zone.CellCount;
                double gridX =
                    (meanColumn - grid.Width * 0.5) * NavigationCellSize;
                double gridZ =
                    (meanRow - grid.Height * 0.5) * NavigationCellSize;
                gridX = ShiftCenterFromGridLine(gridX);
                gridZ = ShiftCenterFromGridLine(gridZ);
                float2 candidate = GridToWorld(
                    grid,
                    gridX,
                    gridZ);
                if (zone.CellCount == 0)
                {
                    int centerIndex = WorldToCell(grid, candidate);
                    zone.Center = passable[centerIndex] ? candidate : zone.OriginalCenter;
                    continue;
                }

                // The centre is one of the zone's own cells: its distances
                // count from there (NearestZoneCell).
                if (OwnCell(grid, zoneByCell, zone, candidate))
                {
                    zone.Center = candidate;
                    continue;
                }

                zone.Center = zone.OriginalCenter;
                if (OwnCell(grid, zoneByCell, zone, zone.Center))
                {
                    continue;
                }

                int nearest;
                fixed (int* cells = zoneByCell)
                {
                    nearest = NearestZoneCell(cells, grid.Width, bounds[zoneIndex], zone.Index, meanColumn + 0.5,
                        meanRow + 0.5);
                }
                zone.Center = GridCoordinateToWorld(grid, nearest % grid.Width + 0.5, nearest / grid.Width + 0.5);
            }
        }

        private static bool OwnCell(C3NavigationGrid grid, int[] zoneByCell, BuildZone zone, float2 world)
        {
            int cell = WorldToCell(grid, world);
            return (uint)cell < (uint)zoneByCell.Length && zoneByCell[cell] == zone.Index;
        }

        private static unsafe int[] BuildTopologyDistances(
            C3NavigationGrid grid,
            int[] zoneByCell,
            List<BuildZone> zones)
        {
            int[] distances = new int[zoneByCell.Length];
            int[] queue = new int[zoneByCell.Length];
            Array.Fill(distances, -1);
            foreach (BuildZone zone in zones)
            {
                int centerIndex = WorldToCell(grid, zone.Center);
                // A centre on another zone's cell would seed that zone's field.
                if (zoneByCell[centerIndex] != zone.Index)
                {
                    continue;
                }

                int head = 0;
                int tail = 0;
                distances[centerIndex] = 0;
                queue[tail++] = centerIndex;
                while (head < tail)
                {
                    int index = queue[head++];
                    int column = index % grid.Width;
                    int row = index / grid.Width;
                    int nextDistance = distances[index] + 1;
                    foreach (int2 offset in LinkNeighbourOrder)
                    {
                        int neighbourColumn = column + offset.x;
                        int neighbourRow = row + offset.y;
                        if (!IsValid(
                                grid,
                                neighbourColumn,
                                neighbourRow))
                        {
                            continue;
                        }

                        int neighbourIndex = CellIndex(
                            grid,
                            neighbourColumn,
                            neighbourRow);
                        if (zoneByCell[neighbourIndex] != zone.Index ||
                            distances[neighbourIndex] >= 0)
                        {
                            continue;
                        }

                        distances[neighbourIndex] = nextDistance;
                        queue[tail++] = neighbourIndex;
                    }
                }
            }

            var all = new CellBounds
            {
                MaximumColumn = grid.Width - 1,
                MaximumRow = grid.Height - 1,
                IsValid = true
            };
            int2[] adoption = new int2[zoneByCell.Length];
            fixed (int* zonePointer = zoneByCell)
            fixed (int* distancePointer = distances)
            fixed (int2* adoptionPointer = adoption)
            {
                AdoptCutOffCells(zonePointer, distancePointer, grid.Width, grid.Height, all, adoptionPointer, out _);
            }

            // Route repair finds no way down from a zoned cell left without
            // a distance: one shut in where no neighbouring zone reaches.
            int withoutDistance = 0;
            for (int cell = 0; cell < zoneByCell.Length; cell++)
            {
                if (zoneByCell[cell] >= 0 && distances[cell] < 0) withoutDistance++;
            }
            if (withoutDistance > 0)
            {
                UnityEngine.Debug.LogError($"Navigation topology: {withoutDistance} zoned cells have no distance to a zone centre.");
            }

            return distances;
        }

        private static void BuildLinks(
            C3NavigationGrid grid,
            int[] zoneByCell,
            int[] distances,
            List<BuildZone> zones,
            int[] collisionInterfacePriorities)
        {
            for (int column = 0; column < grid.Width; column++)
            {
                for (int row = 0; row < grid.Height; row++)
                {
                    int sourceCell = CellIndex(grid, column, row);
                    int sourceZone = zoneByCell[sourceCell];
                    if (sourceZone < 0)
                    {
                        continue;
                    }

                    foreach (int2 offset in LinkNeighbourOrder)
                    {
                        int targetColumn = column + offset.x;
                        int targetRow = row + offset.y;
                        if (!IsValid(grid, targetColumn, targetRow))
                        {
                            continue;
                        }

                        int targetCell = CellIndex(
                            grid,
                            targetColumn,
                            targetRow);
                        int targetZone = zoneByCell[targetCell];
                        if (targetZone < 0 || targetZone == sourceZone)
                        {
                            continue;
                        }

                        AddDirectedLink(
                            grid,
                            zones,
                            zones[sourceZone],
                            targetZone,
                            sourceCell,
                            targetCell,
                            distances,
                            collisionInterfacePriorities);
                        AddDirectedLink(
                            grid,
                            zones,
                            zones[targetZone],
                            sourceZone,
                            targetCell,
                            sourceCell,
                            distances,
                            collisionInterfacePriorities);
                    }
                }
            }
        }

        private static void AddDirectedLink(
            C3NavigationGrid grid,
            List<BuildZone> zones,
            BuildZone source,
            int targetZoneIndex,
            int sourceCellIndex,
            int targetCellIndex,
            int[] distances,
            int[] collisionInterfacePriorities)
        {
            int existingIndex = -1;
            for (int index = 0; index < source.Links.Count; index++)
            {
                if (source.Links[index].TargetZoneIndex == targetZoneIndex)
                {
                    existingIndex = index;
                    break;
                }
            }

            BuildLink candidate = new()
            {
                TargetZoneIndex = targetZoneIndex,
                SourceCellIndex = sourceCellIndex,
                TargetCellIndex = targetCellIndex
            };
            if (existingIndex < 0)
            {
                candidate.DirectTrace = C3NavigationLineTrace.HasClearLine(
                    grid,
                    source.Center,
                    zones[targetZoneIndex].Center,
                    C3NavigationTraversalProfiles.TopologyBuild,
                    collisionInterfacePriorities)
                    ? (byte)1
                    : (byte)0;
                source.Links.Add(candidate);
                return;
            }

            BuildLink existing = source.Links[existingIndex];
            int candidateScore =
                distances[sourceCellIndex] + distances[targetCellIndex];
            int existingScore =
                distances[existing.SourceCellIndex] +
                distances[existing.TargetCellIndex];
            if (candidateScore < existingScore)
            {
                candidate.DirectTrace = existing.DirectTrace;
                source.Links[existingIndex] = candidate;
            }
        }

        private static BuildResult Flatten(
            C3NavigationGrid grid,
            int zoneSize,
            int[] zoneByCell,
            int[] distances,
            List<BuildZone> buildZones)
        {
            C3NavigationTopologyZone[] zones =
                new C3NavigationTopologyZone[buildZones.Count];
            List<C3NavigationTopologyLink> links = new();
            List<int> expandedLinkCells = new();
            for (int zoneIndex = 0;
                 zoneIndex < buildZones.Count;
                 zoneIndex++)
            {
                BuildZone source = buildZones[zoneIndex];
                int firstLink = links.Count;
                foreach (BuildLink link in source.Links)
                {
                    int expandedCellOffset = expandedLinkCells.Count;
                    int expandedCellCount = 0;
                    byte expandedCellsValid = 1;
                    if (link.DirectTrace == 0)
                    {
                        expandedCellsValid = AppendExpandedLinkCells(
                            grid,
                            link,
                            source.Index,
                            link.TargetZoneIndex,
                            zoneByCell,
                            distances,
                            expandedLinkCells);
                        expandedCellCount =
                            expandedLinkCells.Count - expandedCellOffset;
                    }

                    links.Add(new C3NavigationTopologyLink
                    {
                        TargetZoneIndex = link.TargetZoneIndex,
                        SourceCellIndex = link.SourceCellIndex,
                        TargetCellIndex = link.TargetCellIndex,
                        DirectTrace = link.DirectTrace,
                        ExpandedCellOffset = expandedCellOffset,
                        ExpandedCellCount = expandedCellCount,
                        ExpandedCellsValid = expandedCellsValid
                    });
                }

                zones[zoneIndex] = new C3NavigationTopologyZone
                {
                    Index = source.Index,
                    CellCount = source.CellCount,
                    OriginalCenter = source.OriginalCenter,
                    Center = source.Center,
                    FirstLink = firstLink,
                    LinkCount = links.Count - firstLink,
                    Main = source.Main ? (byte)1 : (byte)0
                };
            }

            return new BuildResult(
                grid.Width,
                grid.Height,
                zoneSize,
                zoneByCell,
                distances,
                zones,
                links.ToArray(),
                expandedLinkCells.ToArray());
        }

        internal static byte AppendExpandedLinkCells(
            C3NavigationGrid grid,
            BuildLink link,
            int sourceZoneIndex,
            int targetZoneIndex,
            int[] zoneByCell,
            int[] distances,
            List<int> output)
        {
            int sourceDistance = distances[link.SourceCellIndex];
            int targetDistance = distances[link.TargetCellIndex];
            int expandedStart = output.Count;
            int cellIndex = link.SourceCellIndex;
            for (int distance = sourceDistance; distance > 0; distance--)
            {
                output.Add(cellIndex);
                cellIndex = Descend(
                    grid,
                    sourceZoneIndex,
                    cellIndex,
                    distance - 1,
                    zoneByCell,
                    distances);
            }

            int sourceStart = expandedStart;
            int sourceEnd = output.Count - 1;
            while (sourceStart < sourceEnd)
            {
                int cell = output[sourceStart];
                output[sourceStart] = output[sourceEnd];
                output[sourceEnd] = cell;
                sourceStart++;
                sourceEnd--;
            }

            cellIndex = link.TargetCellIndex;
            for (int distance = targetDistance; distance > 0; distance--)
            {
                output.Add(cellIndex);
                cellIndex = Descend(
                    grid,
                    targetZoneIndex,
                    cellIndex,
                    distance - 1,
                    zoneByCell,
                    distances);
            }

            return 1;
        }

        private static int Descend(
            C3NavigationGrid grid,
            int zoneIndex,
            int cellIndex,
            int targetDistance,
            int[] zoneByCell,
            int[] distances)
        {
            int column = cellIndex % grid.Width;
            int row = cellIndex / grid.Width;
            int selected = cellIndex;
            for (int offsetIndex = LinkNeighbourOrder.Length - 1;
                 offsetIndex >= 0;
                 offsetIndex--)
            {
                int2 offset = LinkNeighbourOrder[offsetIndex];
                int nextColumn = column + offset.x;
                int nextRow = row + offset.y;
                if (!IsValid(grid, nextColumn, nextRow))
                {
                    continue;
                }

                int candidateIndex = nextRow * grid.Width + nextColumn;
                if (zoneByCell[candidateIndex] == zoneIndex &&
                    distances[candidateIndex] == targetDistance)
                {
                    selected = candidateIndex;
                }
            }

            return selected;
        }

        private static float2 GridCoordinateToWorld(
            C3NavigationGrid grid,
            double column,
            double row)
        {
            double gridX =
                (column - grid.Width * 0.5) * NavigationCellSize;
            double gridZ =
                (row - grid.Height * 0.5) * NavigationCellSize;
            return GridToWorld(grid, gridX, gridZ);
        }

        private static float2 GridToWorld(
            C3NavigationGrid grid,
            double gridX,
            double gridZ)
        {
            float unityZ;
            if (grid.RowDirection ==
                C3NavigationGridRowDirection.NegativeZ)
            {
                unityZ = (float)-gridZ;
            }
            else
            {
                unityZ = (float)gridZ;
            }
            return new float2((float)gridX, unityZ);
        }

        private static double ShiftCenterFromGridLine(double coordinate)
        {
            double scaled = coordinate * 2.0;
            return Math.Abs(scaled - Math.Floor(scaled)) < CenterGridEpsilon
                ? coordinate + 0.25
                : coordinate;
        }

        private static int WorldToCell(
            C3NavigationGrid grid,
            float2 world)
        {
            int column = (int)Math.Floor(
                world.x / NavigationCellSize + grid.Width * 0.5);
            double gridZ;
            if (grid.RowDirection ==
                C3NavigationGridRowDirection.NegativeZ)
            {
                gridZ = -world.y;
            }
            else
            {
                gridZ = world.y;
            }
            int row = (int)Math.Floor(
                gridZ / NavigationCellSize + grid.Height * 0.5);
            return CellIndex(grid, column, row);
        }

        private static bool IsValid(
            C3NavigationGrid grid,
            int column,
            int row)
        {
            return (uint)column < (uint)grid.Width &&
                (uint)row < (uint)grid.Height;
        }

        private static int CellIndex(
            C3NavigationGrid grid,
            int column,
            int row)
        {
            return row * grid.Width + column;
        }

        internal struct CellBounds
        {
            public int MinimumColumn;
            public int MinimumRow;
            public int MaximumColumn;
            public int MaximumRow;
            public bool IsValid;

            public void Include(int column, int row)
            {
                if (!IsValid)
                {
                    MinimumColumn = column;
                    MinimumRow = row;
                    MaximumColumn = column;
                    MaximumRow = row;
                    IsValid = true;
                    return;
                }

                MinimumColumn = math.min(MinimumColumn, column);
                MinimumRow = math.min(MinimumRow, row);
                MaximumColumn = math.max(MaximumColumn, column);
                MaximumRow = math.max(MaximumRow, row);
            }

            public void Include(CellBounds bounds)
            {
                if (!bounds.IsValid)
                {
                    return;
                }

                Include(bounds.MinimumColumn, bounds.MinimumRow);
                Include(bounds.MaximumColumn, bounds.MaximumRow);
            }

            public CellBounds Expanded(int amount, int width, int height)
            {
                if (!IsValid)
                {
                    return default;
                }

                return new CellBounds
                {
                    MinimumColumn = math.max(0, MinimumColumn - amount),
                    MinimumRow = math.max(0, MinimumRow - amount),
                    MaximumColumn = math.min(width - 1, MaximumColumn + amount),
                    MaximumRow = math.min(height - 1, MaximumRow + amount),
                    IsValid = true
                };
            }

            public bool Contains(int column, int row)
            {
                return column >= MinimumColumn && column <= MaximumColumn &&
                    row >= MinimumRow && row <= MaximumRow;
            }
        }

        // An additional zone growing over other zones can cut one in two, and
        // the cells its centre no longer reaches keep no distance. Each joins
        // a neighbouring zone that has one, a step farther from its centre,
        // so every zoned cell still descends to a centre. queue holds the
        // map's cells; the adopted ones end it, from adoptedStart.
        internal static unsafe int AdoptCutOffCells(int* zoneByCell, int* distances, int width, int height,
            CellBounds bounds, int2* queue, out int adoptedStart)
        {
            int tail = 0;
            for (int row = bounds.MinimumRow; row <= bounds.MaximumRow; row++)
            {
                for (int column = bounds.MinimumColumn; column <= bounds.MaximumColumn; column++)
                {
                    int cell = row * width + column;
                    if (zoneByCell[cell] < 0 || distances[cell] < 0) continue;
                    bool bordersCutOff = false;
                    for (int y = math.max(0, row - 1); y <= math.min(height - 1, row + 1) && !bordersCutOff; y++)
                    {
                        for (int x = math.max(0, column - 1); x <= math.min(width - 1, column + 1) && !bordersCutOff; x++)
                        {
                            int neighbour = y * width + x;
                            bordersCutOff = zoneByCell[neighbour] >= 0 && distances[neighbour] < 0;
                        }
                    }

                    if (bordersCutOff) queue[tail++] = new int2(column, row);
                }
            }

            adoptedStart = tail;
            for (int head = 0; head < tail; head++)
            {
                int2 point = queue[head];
                int cell = point.y * width + point.x;
                for (int y = math.max(0, point.y - 1); y <= math.min(height - 1, point.y + 1); y++)
                {
                    for (int x = math.max(0, point.x - 1); x <= math.min(width - 1, point.x + 1); x++)
                    {
                        int neighbour = y * width + x;
                        if (zoneByCell[neighbour] < 0 || distances[neighbour] >= 0) continue;
                        zoneByCell[neighbour] = zoneByCell[cell];
                        distances[neighbour] = distances[cell] + 1;
                        queue[tail++] = new int2(x, y);
                    }
                }
            }

            return tail;
        }

        // A zone's distances count from its centre, so the centre is one of
        // its own cells: when neither its cells' mean nor its seed is, this
        // is the zone's cell nearest the mean (grid coordinates), the earlier
        // row, then column, on a tie; -1 when the bounds hold none.
        internal static unsafe int NearestZoneCell(int* zoneByCell, int width, CellBounds bounds, int zone,
            double column, double row)
        {
            int nearest = -1;
            double nearestDistance = double.MaxValue;
            for (int y = bounds.MinimumRow; y <= bounds.MaximumRow; y++)
            {
                for (int x = bounds.MinimumColumn; x <= bounds.MaximumColumn; x++)
                {
                    int cell = y * width + x;
                    if (zoneByCell[cell] != zone) continue;
                    double deltaColumn = x + 0.5 - column;
                    double deltaRow = y + 0.5 - row;
                    double distance = deltaColumn * deltaColumn + deltaRow * deltaRow;
                    if (distance >= nearestDistance) continue;
                    nearestDistance = distance;
                    nearest = cell;
                }
            }

            return nearest;
        }

        internal sealed class BuildZone
        {
            public int Index;
            public int CellCount;
            public float2 OriginalCenter;
            public float2 Center;
            public bool Main;
            public readonly List<BuildLink> Links = new();
        }

        internal struct BuildLink
        {
            public long BoundaryOrder;
            public int TargetZoneIndex;
            public int SourceCellIndex;
            public int TargetCellIndex;
            public byte DirectTrace;
        }

        internal readonly struct BuildResult
        {
            public BuildResult(
                int width,
                int height,
                int zoneSize,
                int[] zoneByCell,
                int[] distanceByCell,
                C3NavigationTopologyZone[] zones,
                C3NavigationTopologyLink[] links,
                int[] expandedLinkCells)
            {
                Width = width;
                Height = height;
                ZoneSize = zoneSize;
                ZoneByCell = zoneByCell;
                DistanceByCell = distanceByCell;
                Zones = zones;
                Links = links;
                ExpandedLinkCells = expandedLinkCells;
            }

            public int[] ZoneByCell { get; }

            public int Width { get; }

            public int Height { get; }

            public int ZoneSize { get; }

            public int[] DistanceByCell { get; }

            public C3NavigationTopologyZone[] Zones { get; }

            public C3NavigationTopologyLink[] Links { get; }

            public int[] ExpandedLinkCells { get; }

        }
        // C3Runtime.C3ProcessSharedAttribute, which this assembly cannot see;
        // C3StaticStateTests matches it by name.
        [System.AttributeUsage(System.AttributeTargets.Field)]
        private sealed class C3ProcessSharedAttribute : System.Attribute
        {
            public C3ProcessSharedAttribute(string reason) => Reason = reason;

            public string Reason { get; }
        }
    }
}
