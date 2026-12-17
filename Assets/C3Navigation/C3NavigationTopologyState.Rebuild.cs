// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Profiling;
using CellBounds = C3Navigation.C3NavigationTopologyBuilder.CellBounds;
using BuildLink = C3Navigation.C3NavigationTopologyBuilder.BuildLink;

namespace C3Navigation
{
    internal unsafe partial struct C3NavigationTopologyState : IDisposable
    {
        private const double CellSize = 0.5;
        private const double CenterGridEpsilon = 0.000001;
        private const int ZoneSize = 15;
        private static readonly ProfilerMarker SeedMarker = new("C3.Navigation.Topology.Seed");
        private static readonly ProfilerMarker RecountMarker = new("C3.Navigation.Topology.Recount");
        private static readonly ProfilerMarker LinksMarker = new("C3.Navigation.Topology.Links");

        private static int2 MainNeighbour(int direction) => direction switch
        {
            0 => new(-1, 0),
            1 => new(1, 0),
            2 => new(0, -1),
            3 => new(0, 1),
            4 => new(-1, -1),
            5 => new(-1, 1),
            6 => new(1, -1),
            _ => new(1, 1)
        };
        private static int2 AdditionalNeighbour(int direction) => direction switch
        {
            0 => new(0, 1),
            1 => new(0, -1),
            2 => new(1, 0),
            3 => new(-1, 0),
            4 => new(1, 1),
            5 => new(-1, 1),
            6 => new(1, -1),
            _ => new(-1, -1)
        };
        private static int2 ForwardNeighbour(int direction) => direction switch
        {
            0 => new(1, 0),
            1 => new(0, 1),
            2 => new(1, -1),
            _ => new(1, 1)
        };

        internal CellBounds Rebuild(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            int minimumColumn,
            int minimumRow,
            int maximumColumn,
            int maximumRow)
        {
            long phaseStart = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
            Metrics = default;
            minimumColumn = math.clamp(minimumColumn, 0, map.Width - 1);
            minimumRow = math.clamp(minimumRow, 0, map.Height - 1);
            maximumColumn = math.clamp(maximumColumn, 0, map.Width - 1);
            maximumRow = math.clamp(maximumRow, 0, map.Height - 1);

            Metrics.RequestedCells = (maximumColumn - minimumColumn + 1) * (maximumRow - minimumRow + 1);
            int* zoneByCell = (int*)ZoneByCell.GetUnsafePtr();
            int* previousZones = (int*)PreviousZoneByCell.GetUnsafePtr();
            bool* passable = (bool*)Passable.GetUnsafePtr();
            bool* dirty = (bool*)Dirty.GetUnsafePtr();
            int2* distanceQueue = (int2*)DistanceQueue.GetUnsafePtr();
            int* distances = (int*)DistanceByCell.GetUnsafePtr();
            NativeList<Zone> zones = Zones;
            EnsureZoneScratch(zones.Length);
            ClearTransientZoneMarks();
            int initialZoneCount = zones.Length;

            for (int row = minimumRow;
                 row <= maximumRow;
                 row++)
            {
                for (int column = minimumColumn; column <= maximumColumn; column++)
                {
                    int zoneIndex = zoneByCell[row * map.Width + column];
                    if ((uint)zoneIndex >= (uint)initialZoneCount)
                    {
                        continue;
                    }

                    if (!dirty[zoneIndex]) MarkDirty(zoneIndex);
                }
            }

            CellBounds rebuildBounds = default;
            foreach (int zoneIndex in DirtyZones)
            {
                rebuildBounds.Include(zones[zoneIndex].Bounds);
            }
            if (!rebuildBounds.IsValid)
            {
                // The original's UpdateTopology does not seed a newly passable island
                // when the requested rectangle contains only zone -1 cells.
                return default;
            }

            CellBounds candidateBounds = rebuildBounds;
            int candidateWidth = candidateBounds.MaximumColumn - candidateBounds.MinimumColumn + 1;
            for (int row = candidateBounds.MinimumRow; row <= candidateBounds.MaximumRow; row++)
            {
                int firstCell = row * map.Width + candidateBounds.MinimumColumn;
                UnsafeUtility.MemCpy(previousZones + firstCell, zoneByCell + firstCell, candidateWidth * sizeof(int));
            }
            for (int row = rebuildBounds.MinimumRow;
                 row <= rebuildBounds.MaximumRow;
                 row++)
            {
                for (int column = rebuildBounds.MinimumColumn;
                     column <= rebuildBounds.MaximumColumn;
                     column++)
                {
                    int cell = row * map.Width + column;
                    int zoneIndex = zoneByCell[cell];
                    if ((uint)zoneIndex < (uint)zones.Length &&
                        dirty[zoneIndex])
                    {
                        zoneByCell[cell] = -1;
                        distances[cell] = -1;
                    }
                }
            }

            Metrics.RebuiltCells = (rebuildBounds.MaximumColumn - rebuildBounds.MinimumColumn + 1) * (rebuildBounds.MaximumRow - rebuildBounds.MinimumRow + 1);
            Metrics.CandidateCells = candidateWidth * (candidateBounds.MaximumRow - candidateBounds.MinimumRow + 1);
            Metrics.PrepareTicks = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - phaseStart;
            phaseStart = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
            var seedScope = SeedMarker.Auto();
            GridShape grid = Grid;
            foreach (int zoneIndex in DirtyZones)
            {
                zones.ElementAt(zoneIndex).CellCount = 0;
            }
            SeedMissingMainZones(
                ref this,
                rebuildBounds);
            PropagateMainZones(ref this, rebuildBounds, ZoneSize);
            if (SeedAdditionalZones(ref this, rebuildBounds, ZoneSize))
                candidateBounds = rebuildBounds.Expanded(ZoneSize, map.Width, map.Height);
            Metrics.CandidateCells = (candidateBounds.MaximumColumn - candidateBounds.MinimumColumn + 1) *
                (candidateBounds.MaximumRow - candidateBounds.MinimumRow + 1);
            seedScope.Dispose();
            Metrics.SeedTicks = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - phaseStart;
            phaseStart = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
            EnsureZoneScratch(zones.Length);
            var recountScope = RecountMarker.Auto();
            Zone* zoneData = Zones.GetUnsafePtr();
            int currentZoneCount = Zones.Length;
            bool* modified = Modified.GetUnsafePtr();
            bool* recount = Recount.GetUnsafePtr();
            long* columnSums = ColumnSums.GetUnsafePtr();
            long* rowSums = RowSums.GetUnsafePtr();
            int* heldCells = HeldCells.GetUnsafePtr();

            foreach (int zoneIndex in DirtyZones)
            {
                MarkModified(zoneIndex);
            }
            for (int row = candidateBounds.MinimumRow;
                 row <= candidateBounds.MaximumRow;
                 row++)
            {
                for (int column = candidateBounds.MinimumColumn;
                     column <= candidateBounds.MaximumColumn;
                     column++)
                {
                    int cell = row * map.Width + column;
                    int oldZone = previousZones[cell];
                    int newZone = zoneByCell[cell];
                    if (oldZone == newZone)
                    {
                        continue;
                    }

                    if ((uint)oldZone < (uint)currentZoneCount)
                    {
                        if (!modified[oldZone]) MarkModified(oldZone);
                        MarkGraphAffected(oldZone);
                    }
                    if ((uint)newZone < (uint)currentZoneCount)
                    {
                        if (!modified[newZone]) MarkModified(newZone);
                        MarkGraphAffected(newZone);
                    }
                }
            }

            CellBounds changedBounds = candidateBounds;
            foreach (int zoneIndex in ModifiedZones)
            {
                changedBounds.Include(zones[zoneIndex].Bounds);
                zoneData[zoneIndex].Bounds = default;
                columnSums[zoneIndex] = 0;
                rowSums[zoneIndex] = 0;
                heldCells[zoneIndex] = 0;
                int originalCenterCell = WorldToCell(
                    grid,
                    zones[zoneIndex].OriginalCenter);
                if (rebuildBounds.Contains(
                        originalCenterCell % map.Width,
                        originalCenterCell / map.Width))
                {
                    MarkRecount(zoneIndex);
                    zones.ElementAt(zoneIndex).CellCount = 0;
                }
            }

            for (int row = changedBounds.MinimumRow;
                 row <= changedBounds.MaximumRow;
                 row++)
            {
                for (int column = changedBounds.MinimumColumn;
                     column <= changedBounds.MaximumColumn;
                     column++)
                {
                    int cell = row * map.Width + column;
                    int zoneIndex = zoneByCell[cell];
                    if ((uint)zoneIndex >= (uint)currentZoneCount ||
                        !modified[zoneIndex])
                    {
                        continue;
                    }

                    ref Zone zone = ref zoneData[zoneIndex];
                    zone.Bounds.Include(column, row);
                    distances[cell] = -1;
                    heldCells[zoneIndex]++;
                    columnSums[zoneIndex] += column;
                    rowSums[zoneIndex] += row;
                    if (recount[zoneIndex]) zone.CellCount++;
                }
            }
            foreach (int zoneIndex in RecountZones)
            {
                ref Zone zone = ref zoneData[zoneIndex];
                if (!zone.Main)
                {
                    if (zone.CellCount == 0) AddFreeZone(zoneIndex);
                    else RemoveFreeZone(zoneIndex);
                }
                if (zone.CellCount == 0)
                {
                    // The original clears the live center when a zone becomes
                    // empty, while retaining OriginalCenter for later ID
                    // reuse and history-dependent fallback.
                    zone.Center = GridToWorld(grid, 0.0, 0.0);
                    continue;
                }

                double meanColumn =
                    (double)columnSums[zoneIndex] / zone.CellCount;
                double meanRow =
                    (double)rowSums[zoneIndex] / zone.CellCount;
                double gridX =
                    (meanColumn - grid.Width * 0.5) * CellSize;
                double gridZ =
                    (meanRow - grid.Height * 0.5) * CellSize;
                float2 candidate = GridToWorld(
                    grid,
                    ShiftCenterFromGridLine(gridX),
                    ShiftCenterFromGridLine(gridZ));
                zone.Center = zoneByCell[WorldToCell(grid, candidate)] == zoneIndex
                    ? candidate
                    : zone.OriginalCenter;
            }

            // Every changed zone that holds cells gets its centre distances
            // again, not only the recounted ones: a neighbour that took some
            // of its cells breaks the descent from the cells it kept to its
            // centre. A zone whose count the original left at zero after
            // reuse still holds cells, and a unit on one finds no path out
            // unless they count from a centre of the zone's own.
            foreach (int zoneIndex in ModifiedZones)
            {
                ref Zone zone = ref zoneData[zoneIndex];
                if (heldCells[zoneIndex] == 0)
                {
                    continue;
                }

                int centerCell = WorldToCell(grid, zone.Center);
                if (!zone.Bounds.Contains(centerCell % map.Width, centerCell / map.Width) ||
                    zoneByCell[centerCell] != zoneIndex)
                {
                    centerCell = C3NavigationTopologyBuilder.NearestZoneCell(zoneByCell, map.Width, zone.Bounds,
                        zoneIndex, (double)columnSums[zoneIndex] / heldCells[zoneIndex] + 0.5,
                        (double)rowSums[zoneIndex] / heldCells[zoneIndex] + 0.5);
                    zone.Center = GridCoordinateToWorld(grid, centerCell % map.Width + 0.5,
                        centerCell / map.Width + 0.5);
                    Metrics.MovedCentres++;
                }

                int head = 0;
                int tail = 0;
                distances[centerCell] = 0;
                distanceQueue[tail++] = new int2(centerCell % map.Width, centerCell / map.Width);
                while (head < tail)
                {
                    int2 point = distanceQueue[head++];
                    int column = point.x;
                    int row = point.y;
                    int cell = row * map.Width + column;
                    int nextDistance = distances[cell] + 1;
                    bool left = column > 0, right = column + 1 < map.Width;
                    bool up = row > 0, down = row + 1 < map.Height;
                    if (left) EnqueueDistance(cell - 1, new int2(column - 1, row), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                    if (right) EnqueueDistance(cell + 1, new int2(column + 1, row), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                    if (up) EnqueueDistance(cell - map.Width, new int2(column, row - 1), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                    if (down) EnqueueDistance(cell + map.Width, new int2(column, row + 1), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                    if (left && up) EnqueueDistance(cell - map.Width - 1, new int2(column - 1, row - 1), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                    if (left && down) EnqueueDistance(cell + map.Width - 1, new int2(column - 1, row + 1), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                    if (right && up) EnqueueDistance(cell - map.Width + 1, new int2(column + 1, row - 1), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                    if (right && down) EnqueueDistance(cell + map.Width + 1, new int2(column + 1, row + 1), zoneIndex, nextDistance, zoneByCell, distances, distanceQueue, ref tail);
                }
            }

            // Only changed zones' cells lost their distances; a zone cut in
            // two gives cells away, so its links change.
            for (int row = changedBounds.MinimumRow; row <= changedBounds.MaximumRow; row++)
            {
                for (int column = changedBounds.MinimumColumn; column <= changedBounds.MaximumColumn; column++)
                {
                    int cell = row * map.Width + column;
                    if ((uint)zoneByCell[cell] >= (uint)currentZoneCount || distances[cell] >= 0) continue;
                    MarkGraphAffected(zoneByCell[cell]);
                    Metrics.CutOffCells++;
                }
            }

            if (Metrics.CutOffCells > 0)
            {
                int adoptedEnd = C3NavigationTopologyBuilder.AdoptCutOffCells(zoneByCell, distances, map.Width,
                    map.Height, changedBounds.Expanded(1, map.Width, map.Height), distanceQueue, out int adoptedStart);
                Metrics.AdoptedCells = adoptedEnd - adoptedStart;
                for (int index = adoptedStart; index < adoptedEnd; index++)
                {
                    int2 point = distanceQueue[index];
                    int zoneIndex = zoneByCell[point.y * map.Width + point.x];
                    zoneData[zoneIndex].Bounds.Include(point.x, point.y);
                    changedBounds.Include(point.x, point.y);
                    MarkModified(zoneIndex);
                    MarkGraphAffected(zoneIndex);
                }
            }

            for (int row = changedBounds.MinimumRow; row <= changedBounds.MaximumRow; row++)
            {
                for (int column = changedBounds.MinimumColumn; column <= changedBounds.MaximumColumn; column++)
                {
                    int cell = row * map.Width + column;
                    if ((uint)zoneByCell[cell] < (uint)currentZoneCount && distances[cell] < 0)
                    {
                        Metrics.CellsWithoutDistance++;
                    }
                }
            }
            // Route repair finds no way down from such a cell.
            UnityEngine.Debug.Assert(Metrics.CellsWithoutDistance == 0);
            recountScope.Dispose();
            Metrics.RecountTicks = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - phaseStart;
            phaseStart = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
            using var linksScope = LinksMarker.Auto();
            foreach (int zoneIndex in ModifiedZones)
            {
                ref Zone zone = ref zoneData[zoneIndex];
                if (zoneIndex >= zoneCount || zone.CellCount != this.zones[zoneIndex].CellCount ||
                    math.any(zone.Center != this.zones[zoneIndex].Center))
                    MarkGraphAffected(zoneIndex);
            }
            foreach (int affectedZoneIndex in GraphAffectedZones)
            {
                foreach (BuildLink link in zones[affectedZoneIndex].Links)
                {
                    int neighbourIndex = link.TargetZoneIndex;
                    if (GraphAffected[neighbourIndex])
                    {
                        continue;
                    }

                    ref UnsafeList<BuildLink> neighbourLinks = ref zones.ElementAt(neighbourIndex).Links;
                    for (int index = neighbourLinks.Length - 1; index >= 0; index--)
                    {
                        if (neighbourLinks[index].TargetZoneIndex == affectedZoneIndex)
                        {
                            neighbourLinks.RemoveAt(index);
                        }
                    }
                    MarkLinkModified(neighbourIndex);
                }
            }

            CellBounds graphBounds = default;
            foreach (int zoneIndex in GraphAffectedZones)
            {
                graphBounds.Include(zones[zoneIndex].Bounds);
                zones.ElementAt(zoneIndex).Links.Clear();
                MarkLinkModified(zoneIndex);
            }
            BuildAffectedLinks(
                ref map,
                dynamicTags,
                grid,
                zoneByCell,
                distances,
                zoneData,
                GraphAffected.GetUnsafePtr(),
                graphBounds.Expanded(1, map.Width, map.Height),
                ref this);
            Metrics.LinksTicks = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - phaseStart;
            Metrics.ZonesTouched = ModifiedZones.Length;
            Metrics.ZonesChanged = GraphAffectedZones.Length;
            foreach (int index in LinkModifiedZones) Metrics.LinksRebuilt += zones[index].Links.Length;
            return changedBounds;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void EnqueueDistance(int cell, int2 point, int zone, int distance,
            int* zones, int* distances, int2* queue, ref int tail)
        {
            if (zones[cell] != zone || distances[cell] >= 0) return;
            distances[cell] = distance;
            queue[tail++] = point;
        }

        private static void SeedMissingMainZones(
            ref C3NavigationTopologyState state,
            CellBounds bounds)
        {
            GridShape grid = state.Grid;
            int* zoneByCell = (int*)state.ZoneByCell.GetUnsafePtr();
            int* distances = (int*)state.DistanceByCell.GetUnsafePtr();
            for (int blockRow = math.max(0, (bounds.MinimumRow - ZoneSize / 2 + ZoneSize - 1) / ZoneSize);
                 blockRow <= (bounds.MaximumRow - ZoneSize / 2) / ZoneSize;
                 blockRow++)
            {
                for (int blockColumn = math.max(0, (bounds.MinimumColumn - ZoneSize / 2 + ZoneSize - 1) / ZoneSize);
                     blockColumn <= (bounds.MaximumColumn - ZoneSize / 2) / ZoneSize;
                     blockColumn++)
                {
                    int column = blockColumn * ZoneSize +
                        ZoneSize / 2;
                    int row = blockRow * ZoneSize +
                        ZoneSize / 2;
                    if (!bounds.Contains(column, row) ||
                        !IsValid(grid, column, row))
                    {
                        continue;
                    }

                    int cell = CellIndex(grid, column, row);
                    if (!state.Passable[cell] || zoneByCell[cell] >= 0)
                    {
                        continue;
                    }

                    if (state.MainZoneAtCell.TryGetValue(cell, out int existing))
                    {
                        zoneByCell[cell] = existing;
                        distances[cell] = 0;
                        continue;
                    }

                    int zoneIndex = state.Zones.Length;
                    state.MainZoneAtCell.Add(cell, zoneIndex);
                    state.Zones.Add(new Zone
                    {
                        Links = new UnsafeList<BuildLink>(16, Allocator.Persistent),
                        Index = zoneIndex,
                        Main = true,
                        OriginalCenter = GridCoordinateToWorld(
                            grid,
                            blockColumn * ZoneSize +
                            ZoneSize * 0.5,
                            blockRow * ZoneSize +
                            ZoneSize * 0.5)
                    });
                    state.Dirty.Add(true);
                    state.DirtyZones.Add(zoneIndex);
                    zoneByCell[cell] = zoneIndex;
                    distances[cell] = 0;
                }
            }
        }

        internal static void PropagateMainZones(ref C3NavigationTopologyState state, CellBounds bounds, int maximumDistance)
        {
            CellBounds worldBounds = bounds;
            int width = bounds.MaximumColumn - bounds.MinimumColumn + 3;
            int height = bounds.MaximumRow - bounds.MinimumRow + 3;
            int nodeCapacity = width * height;
            state.propagationCells.ResizeUninitialized(nodeCapacity * 4);
            int* zones = state.propagationCells.GetUnsafePtr();
            int* distances = zones + nodeCapacity;
            bool* passable = (bool*)(distances + nodeCapacity);
            int* worldZones = (int*)state.ZoneByCell.GetUnsafePtr();
            int* worldDistances = (int*)state.DistanceByCell.GetUnsafePtr();
            bool* worldPassable = (bool*)state.Passable.GetUnsafePtr();
            bool hasUnownedSource = false;
            for (int row = 0; row < height; row++)
                for (int column = 0; column < width; column++)
                {
                    int cell = row * width + column;
                    int x = worldBounds.MinimumColumn + column - 1;
                    int y = worldBounds.MinimumRow + row - 1;
                    bool valid = IsValid(state.Grid, x, y);
                    int source = y * state.Grid.Width + x;
                    zones[cell] = valid ? worldZones[source] : -1;
                    distances[cell] = valid ? worldDistances[source] : -1;
                    passable[cell] = valid && worldPassable[source];
                    hasUnownedSource |= zones[cell] < 0 && distances[cell] >= 0;
                }
            int* offsets = stackalloc int[8] { -1, 1, -width, width,
                -width - 1, width - 1, -width + 1, width + 1 };
            if (hasUnownedSource)
            {
                state.Metrics.PropagationFallbacks++;
                // A historical unowned source can advance without assigning a zone.
                // Preserve the original's column-major ordering for that fallback.
                for (int distance = 0; distance <= maximumDistance; distance++)
                {
                    bool changed = false;
                    for (int outer = 0; outer < width - 2; outer++)
                        for (int inner = 0; inner < height - 2; inner++)
                        {
                            int cell = width + 1 + outer + inner * width;
                            if (zones[cell] >= 0 || !passable[cell]) continue;
                            for (int direction = 0; direction < 8; direction++)
                            {
                                int neighbour = cell + offsets[direction];
                                if (distances[neighbour] != distance) continue;
                                zones[cell] = zones[neighbour];
                                distances[cell] = distance + 1;
                                state.Metrics.PropagatedCells++;
                                changed = true;
                                break;
                            }
                        }
                    if (!changed) break;
                }
            }
            else
            {
                // Assigned cells never participate again. Keep only the unassigned
                // cells while preserving distance layers and the original's neighbour ties.
                int* pending = zones + nodeCapacity * 3;
                int count = 0;
                for (int row = 1; row < height - 1; row++)
                    for (int column = 1; column < width - 1; column++)
                    {
                        int cell = row * width + column;
                        if (zones[cell] < 0 && passable[cell]) pending[count++] = cell;
                    }
                for (int distance = 0; distance <= maximumDistance && count != 0; distance++)
                {
                    int remaining = 0;
                    for (int index = 0; index < count; index++)
                    {
                        int cell = pending[index];
                        int selected = -1;
                        for (int direction = 0; direction < 8; direction++)
                        {
                            int neighbour = cell + offsets[direction];
                            if (distances[neighbour] != distance) continue;
                            selected = neighbour;
                            break;
                        }
                        if (selected < 0)
                        {
                            pending[remaining++] = cell;
                            continue;
                        }
                        zones[cell] = zones[selected];
                        distances[cell] = distance + 1;
                        state.Metrics.PropagatedCells++;
                    }
                    if (remaining == count) break;
                    count = remaining;
                }
            }
            for (int row = 1; row < height - 1; row++)
            {
                int source = row * width + 1;
                int target = (worldBounds.MinimumRow + row - 1) * state.Grid.Width + worldBounds.MinimumColumn;
                int bytes = (width - 2) * sizeof(int);
                UnsafeUtility.MemCpy(worldZones + target, zones + source, bytes);
                UnsafeUtility.MemCpy(worldDistances + target, distances + source, bytes);
            }
        }

        private static bool SeedAdditionalZones(
            ref C3NavigationTopologyState state,
            CellBounds bounds,
            int maximumDistance)
        {
            bool expanded = false;
            GridShape grid = state.Grid;
            int* zoneByCell = (int*)state.ZoneByCell.GetUnsafePtr();
            int* distances = (int*)state.DistanceByCell.GetUnsafePtr();
            for (int seedColumn = bounds.MinimumColumn;
                 seedColumn <= bounds.MaximumColumn;
                 seedColumn++)
            {
                for (int seedRow = bounds.MinimumRow;
                     seedRow <= bounds.MaximumRow;
                     seedRow++)
                {
                    int seedCell = CellIndex(grid, seedColumn, seedRow);
                    if (zoneByCell[seedCell] >= 0 ||
                        !state.Passable[seedCell])
                    {
                        continue;
                    }

                    if (!expanded)
                    {
                        // Main propagation writes only inside bounds. Before the first
                        // additional zone can reach outside, preserve just the outer ring.
                        CellBounds outer = bounds.Expanded(maximumDistance, grid.Width, grid.Height);
                        int* previous = (int*)state.PreviousZoneByCell.GetUnsafePtr();
                        for (int row = outer.MinimumRow; row <= outer.MaximumRow; row++)
                        {
                            int first = row * grid.Width + outer.MinimumColumn;
                            if (row < bounds.MinimumRow || row > bounds.MaximumRow)
                            {
                                int count = outer.MaximumColumn - outer.MinimumColumn + 1;
                                UnsafeUtility.MemCpy(previous + first, zoneByCell + first, count * sizeof(int));
                            }
                            else
                            {
                                int left = bounds.MinimumColumn - outer.MinimumColumn;
                                UnsafeUtility.MemCpy(previous + first, zoneByCell + first, left * sizeof(int));
                                int rightStart = row * grid.Width + bounds.MaximumColumn + 1;
                                int right = outer.MaximumColumn - bounds.MaximumColumn;
                                UnsafeUtility.MemCpy(previous + rightStart, zoneByCell + rightStart, right * sizeof(int));
                            }
                        }
                        expanded = true;
                    }
                    int zoneIndex = NextReusableAdditionalZone(
                        ref state);
                    if (zoneIndex < 0)
                    {
                        zoneIndex = state.Zones.Length;
                        state.Zones.Add(new Zone
                        {
                            Links = new UnsafeList<BuildLink>(16, Allocator.Persistent),
                            Index = zoneIndex,
                            Main = false,
                            OriginalCenter = GridCoordinateToWorld(
                                grid,
                                seedColumn + 0.5,
                                seedRow + 0.5)
                        });
                        state.Dirty.Add(true);
                        state.DirtyZones.Add(zoneIndex);
                    }
                    else
                    {
                        state.Dirty[zoneIndex] = true;
                        state.DirtyZones.Add(zoneIndex);
                        ref Zone reused = ref state.Zones.ElementAt(zoneIndex);
                        reused.CellCount = 0;
                        // The original reuses a free zone's object without
                        // rewriting OriginalCenter. ShiftZoneCenters keeps
                        // that historical fallback even for the new island.

                    }

                    zoneByCell[seedCell] = zoneIndex;
                    distances[seedCell] = 0;
                    PropagateAdditionalZone(
                        grid,
                        seedColumn,
                        seedRow,
                        zoneIndex,
                        (bool*)state.Passable.GetUnsafePtr(),
                        zoneByCell,
                        distances,
                        maximumDistance);
                }
            }
            return expanded;
        }

        private static int NextReusableAdditionalZone(ref C3NavigationTopologyState state)
        {
            if (state.FreeAdditionalZones.Length == 0) return -1;
            int slot = 0;
            for (int index = 1; index < state.FreeAdditionalZones.Length; index++)
                if (state.FreeAdditionalZones[index] < state.FreeAdditionalZones[slot]) slot = index;
            int zone = state.FreeAdditionalZones[slot];
            state.FreeAdditionalZones.RemoveAtSwapBack(slot);
            return zone;
        }

        private static void PropagateAdditionalZone(
            GridShape grid,
            int seedColumn,
            int seedRow,
            int zoneIndex,
            bool* passable,
            int* zoneByCell,
            int* distances,
            int maximumDistance)
        {
            for (int distance = 0;
                 distance < maximumDistance;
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

                        int cell = CellIndex(grid, column, row);
                        if (zoneByCell[cell] != zoneIndex ||
                            distances[cell] != distance)
                        {
                            continue;
                        }

                        for (int direction = 0; direction < 8; direction++)
                        {
                            int2 offset = AdditionalNeighbour(direction);
                            int neighbourColumn = column + offset.x;
                            int neighbourRow = row + offset.y;
                            if (!IsValid(
                                    grid,
                                    neighbourColumn,
                                    neighbourRow))
                            {
                                continue;
                            }

                            int neighbour = CellIndex(
                                grid,
                                neighbourColumn,
                                neighbourRow);
                            if (!passable[neighbour])
                            {
                                continue;
                            }

                            int oldZone = zoneByCell[neighbour];
                            int nextDistance = distance + 1;
                            if (oldZone < 0 || oldZone != zoneIndex &&
                                distances[neighbour] > nextDistance)
                            {
                                zoneByCell[neighbour] = zoneIndex;
                                distances[neighbour] = nextDistance;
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

        private static void BuildAffectedLinks(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            GridShape grid,
            int* zoneByCell,
            int* distances,
            Zone* zones,
            bool* affected,
            CellBounds bounds,
            ref C3NavigationTopologyState state)
        {
            if (!bounds.IsValid)
            {
                return;
            }

            for (int row = bounds.MinimumRow;
                 row <= bounds.MaximumRow;
                 row++)
            {
                for (int column = bounds.MinimumColumn;
                     column <= bounds.MaximumColumn;
                     column++)
                {
                    int sourceCell = CellIndex(grid, column, row);
                    int sourceZone = zoneByCell[sourceCell];
                    if (sourceZone < 0)
                    {
                        continue;
                    }

                    for (int direction = 0; direction < 4; direction++)
                    {
                        int2 offset = ForwardNeighbour(direction);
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
                        if (targetZone < 0 || targetZone == sourceZone ||
                            !affected[sourceZone] && !affected[targetZone])
                        {
                            continue;
                        }

                        long boundaryOrder = (((long)column * grid.Height + row) << 2) | (uint)direction;
                        AddDirectedRuntimeLink(
                            ref map,
                            dynamicTags,
                            zones,
                            ref zones[sourceZone],
                            targetZone,
                            sourceCell,
                            targetCell,
                            distances,
                            boundaryOrder,
                            ref state);
                        AddDirectedRuntimeLink(
                            ref map,
                            dynamicTags,
                            zones,
                            ref zones[targetZone],
                            sourceZone,
                            targetCell,
                            sourceCell,
                            distances,
                            boundaryOrder,
                            ref state);
                    }
                }
            }
        }

        private bool IsLinkRectangleClear(C3NavigationCollisionPyramid pyramid, float2 first, float2 second)
        {
            int firstCell = WorldToCell(Grid, first);
            int secondCell = WorldToCell(Grid, second);
            int2 minimum = new(math.min(firstCell % Grid.Width, secondCell % Grid.Width) - 1,
                math.min(firstCell / Grid.Width, secondCell / Grid.Width) - 1);
            int2 maximum = new(math.max(firstCell % Grid.Width, secondCell % Grid.Width) + 1,
                math.max(firstCell / Grid.Width, secondCell / Grid.Width) + 1);
            // Include the original's grid-boundary rounding. A blocked rectangle still needs
            // the exact directional trace; an empty one proves the whole line clear.
            return pyramid.IsTopologyRectangleClear(minimum, maximum);
        }

        private static void AddDirectedRuntimeLink(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            Zone* zones,
            ref Zone source,
            int targetZoneIndex,
            int sourceCellIndex,
            int targetCellIndex,
            int* distances,
            long boundaryOrder,
            ref C3NavigationTopologyState state)
        {
            int existingIndex = -1;
            for (int index = 0; index < source.Links.Length; index++)
            {
                if (source.Links[index].TargetZoneIndex == targetZoneIndex)
                {
                    existingIndex = index;
                    break;
                }
            }

            BuildLink candidate = new()
            {
                BoundaryOrder = boundaryOrder,
                TargetZoneIndex = targetZoneIndex,
                SourceCellIndex = sourceCellIndex,
                TargetCellIndex = targetCellIndex
            };
            if (existingIndex < 0)
            {
                long traceStart = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
                candidate.DirectTrace = state.IsLinkRectangleClear(dynamicTags.Pyramid, source.Center, zones[targetZoneIndex].Center) ||
                    C3NavigationLineTrace.HasClearLine(
                    ref map,
                    dynamicTags,
                    source.Center,
                    zones[targetZoneIndex].Center,
                    C3NavigationTraversalProfiles.TopologyBuild)
                    ? (byte)1
                    : (byte)0;
                state.Metrics.LinkTraceTicks += Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - traceStart;
                state.Metrics.LinkTraces++;
                source.Links.Add(candidate);
                state.MarkLinkModified(source.Index);
                return;
            }

            BuildLink existing = source.Links[existingIndex];
            int candidateScore =
                distances[sourceCellIndex] + distances[targetCellIndex];
            int existingScore =
                distances[existing.SourceCellIndex] +
                distances[existing.TargetCellIndex];
            if (candidateScore < existingScore || candidateScore == existingScore &&
                boundaryOrder < existing.BoundaryOrder)
            {
                candidate.DirectTrace = existing.DirectTrace;
                source.Links[existingIndex] = candidate;
                state.MarkLinkModified(source.Index);
            }
        }

        internal static byte AppendExpandedLinkCells(
            GridShape grid,
            BuildLink link,
            int sourceZoneIndex,
            int targetZoneIndex,
            NativeArray<int> zoneByCell,
            NativeArray<int> distances,
            NativeList<int> output)
        {
            int sourceDistance = distances[link.SourceCellIndex];
            int targetDistance = distances[link.TargetCellIndex];
            int expandedStart = output.Length;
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
            int sourceEnd = output.Length - 1;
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
            GridShape grid,
            int zoneIndex,
            int cellIndex,
            int targetDistance,
            NativeArray<int> zoneByCell,
            NativeArray<int> distances)
        {
            int column = cellIndex % grid.Width;
            int row = cellIndex / grid.Width;
            int selected = cellIndex;
            for (int offsetIndex = 7;
                 offsetIndex >= 0;
                 offsetIndex--)
            {
                int2 offset = MainNeighbour(offsetIndex);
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
            GridShape grid,
            double column,
            double row)
        {
            double gridX =
                (column - grid.Width * 0.5) * CellSize;
            double gridZ =
                (row - grid.Height * 0.5) * CellSize;
            return GridToWorld(grid, gridX, gridZ);
        }

        private static float2 GridToWorld(
            GridShape grid,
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
            GridShape grid,
            float2 world)
        {
            int column = (int)Math.Floor(
                world.x / CellSize + grid.Width * 0.5);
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
                gridZ / CellSize + grid.Height * 0.5);
            return CellIndex(grid, column, row);
        }

        private static bool IsValid(
            GridShape grid,
            int column,
            int row)
        {
            return (uint)column < (uint)grid.Width &&
                (uint)row < (uint)grid.Height;
        }

        private static int CellIndex(
            GridShape grid,
            int column,
            int row)
        {
            return row * grid.Width + column;
        }

        public void ClearTransientZoneMarks()
        {
            foreach (int zoneIndex in DirtyZones)
            {
                Dirty[zoneIndex] = false;
            }
            foreach (int zoneIndex in ModifiedZones)
            {
                Modified[zoneIndex] = false;
            }
            foreach (int zoneIndex in RecountZones)
            {
                Recount[zoneIndex] = false;
            }
            foreach (int zoneIndex in GraphAffectedZones)
            {
                GraphAffected[zoneIndex] = false;
            }
            foreach (int zoneIndex in LinkModifiedZones)
            {
                LinkModified[zoneIndex] = false;
            }

            DirtyZones.Clear();
            ModifiedZones.Clear();
            RecountZones.Clear();
            GraphAffectedZones.Clear();
            LinkModifiedZones.Clear();
        }

        public void MarkDirty(int zoneIndex)
        {
            if (!Dirty[zoneIndex])
            {
                Dirty[zoneIndex] = true;
                DirtyZones.Add(zoneIndex);
            }

            if (!Zones[zoneIndex].Main) AddFreeZone(zoneIndex);
        }

        public void MarkModified(int zoneIndex)
        {
            if (!Modified[zoneIndex])
            {
                Modified[zoneIndex] = true;
                ModifiedZones.Add(zoneIndex);
            }
        }

        public void MarkRecount(int zoneIndex)
        {
            Recount[zoneIndex] = true;
            RecountZones.Add(zoneIndex);
        }

        public void MarkGraphAffected(int zoneIndex)
        {
            if (!GraphAffected[zoneIndex])
            {
                GraphAffected[zoneIndex] = true;
                GraphAffectedZones.Add(zoneIndex);
            }
        }

        public void MarkLinkModified(int zoneIndex)
        {
            if (!LinkModified[zoneIndex])
            {
                LinkModified[zoneIndex] = true;
                LinkModifiedZones.Add(zoneIndex);
            }
        }

        public void EnsureZoneScratch(int count)
        {
            while (Dirty.Length < count)
            {
                Dirty.Add(false);
            }
            while (Modified.Length < count)
            {
                Modified.Add(false);
            }
            while (Recount.Length < count)
            {
                Recount.Add(false);
            }
            while (GraphAffected.Length < count)
            {
                GraphAffected.Add(false);
            }
            while (LinkModified.Length < count)
            {
                LinkModified.Add(false);
            }
            while (ColumnSums.Length < count)
            {
                ColumnSums.Add(0);
            }
            while (RowSums.Length < count)
            {
                RowSums.Add(0);
            }
            while (HeldCells.Length < count)
            {
                HeldCells.Add(0);
            }
        }
    }
}
