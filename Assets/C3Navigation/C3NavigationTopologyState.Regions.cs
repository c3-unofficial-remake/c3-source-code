// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Profiling;
using CellBounds = C3Navigation.C3NavigationTopologyBuilder.CellBounds;
using BuildLink = C3Navigation.C3NavigationTopologyBuilder.BuildLink;

namespace C3Navigation
{
    internal unsafe partial struct C3NavigationTopologyState
    {
        private static readonly ProfilerMarker RebuildMarker = new("C3.Navigation.Topology.Rebuild");
        private static readonly ProfilerMarker RegionsMarker = new("C3.Navigation.Topology.Regions");
        private static readonly ProfilerMarker PublishMarker = new("C3.Navigation.Topology.Publish");
        private static readonly ProfilerMarker AllocationMarker = new("C3.Navigation.Topology.Allocate");
        public bool Update(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags, CellBounds request)
        {
            CellBounds bounds;
            using (RebuildMarker.Auto())
                bounds = Rebuild(ref map, dynamicTags, request.MinimumColumn, request.MinimumRow, request.MaximumColumn, request.MaximumRow);
            if (!bounds.IsValid) return false;
            long start = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
            using (RegionsMarker.Auto()) CaptureRegionChanges();
            Metrics.RegionsTicks = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - start;
            start = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
            using (PublishMarker.Auto())
            {
                if (RequiresStorageGrowth())
                {
                    AllocateAndPublishAll();
                    AllocateRegionStorage();
                }
                else
                {
                    zoneCount = Zones.Length;
                    foreach (int zone in LinkModifiedZones) PublishZone(zone);
                }
            }
            Metrics.PublishTicks = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - start;
            start = Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp;
            using (RegionsMarker.Auto()) UpdateRegions();
            Metrics.RegionsTicks += Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility.Timestamp - start;
            // Cell data is updated in place by Rebuild; publication copies no cell rectangle.
            Metrics.PublishedCells = 0;
            return true;
        }

        private bool RequiresStorageGrowth()
        {
            if (Zones.Length > zoneCapacity)
            {
                return true;
            }

            foreach (int zoneIndex in LinkModifiedZones)
            {
                if (ZoneRequiresStorageGrowth(zoneIndex))
                {
                    return true;
                }
            }

            return false;
        }

        private bool ZoneRequiresStorageGrowth(int zoneIndex)
        {
            Zone zone =
                Zones[zoneIndex];
            if (zone.Links.Length > linkStride)
            {
                return true;
            }

            for (int linkIndex = 0;
                 linkIndex < zone.Links.Length;
                 linkIndex++)
            {
                if (RequiredExpandedCellCount(zone.Links[linkIndex]) >
                    expandedCellStride)
                {
                    return true;
                }
            }

            return false;
        }

        private void AllocateAndPublishAll()
        {
            using var allocationScope = AllocationMarker.Auto();
            int requiredLinkStride = 1;
            int requiredExpandedCellStride = 1;
            for (int zoneIndex = 0;
                 zoneIndex < Zones.Length;
                 zoneIndex++)
            {
                Zone zone =
                    Zones[zoneIndex];
                requiredLinkStride = Math.Max(
                    requiredLinkStride,
                    zone.Links.Length);
                for (int linkIndex = 0;
                     linkIndex < zone.Links.Length;
                     linkIndex++)
                {
                    requiredExpandedCellStride = Math.Max(
                        requiredExpandedCellStride,
                        RequiredExpandedCellCount(zone.Links[linkIndex]));
                }
            }

            zoneCapacity = NextPowerOfTwo(Math.Max(16, Zones.Length));
            linkStride = NextPowerOfTwo(Math.Max(8, requiredLinkStride));
            expandedCellStride = NextPowerOfTwo(Math.Max(
                8,
                requiredExpandedCellStride));
            zones.Resize(zoneCapacity, NativeArrayOptions.ClearMemory);
            links.ResizeUninitialized(checked(zoneCapacity * linkStride));
            expandedLinkCells.ResizeUninitialized(checked(links.Length * expandedCellStride));
            for (int index = 0; index < zones.Length; index++) zones[index] = default;
            zoneCount = Zones.Length;
            linkCount = 0;
            for (int zoneIndex = 0; zoneIndex < zoneCount; zoneIndex++)
            {
                PublishZone(zoneIndex);
            }
        }

        private void PublishZone(int zoneIndex)
        {
            Zone source =
                Zones[zoneIndex];
            int firstLink = checked(zoneIndex * linkStride);
            linkCount -= zones[zoneIndex].LinkCount;
            linkCount += source.Links.Length;
            zones[zoneIndex] = new C3NavigationTopologyZone
            {
                Index = source.Index,
                CellCount = source.CellCount,
                OriginalCenter = source.OriginalCenter,
                Center = source.Center,
                FirstLink = firstLink,
                LinkCount = source.Links.Length,
                Main = source.Main ? (byte)1 : (byte)0
            };

            for (int linkIndex = 0;
                 linkIndex < source.Links.Length;
                 linkIndex++)
            {
                BuildLink sourceLink =
                    source.Links[linkIndex];
                int linkSlot = firstLink + linkIndex;
                int expandedCellOffset = checked(
                    linkSlot * expandedCellStride);
                expandedLinkScratch.Clear();
                byte expandedCellsValid = sourceLink.DirectTrace != 0
                    ? (byte)1
                    : AppendExpandedLinkCells(
                        Grid,
                        sourceLink,
                        source.Index,
                        sourceLink.TargetZoneIndex,
                        ZoneByCell,
                        DistanceByCell,
                        expandedLinkScratch);
                for (int cellOffset = 0;
                     cellOffset < expandedLinkScratch.Length;
                     cellOffset++)
                {
                    expandedLinkCells[expandedCellOffset + cellOffset] =
                        expandedLinkScratch[cellOffset];
                }

                links[linkSlot] = new C3NavigationTopologyLink
                {
                    TargetZoneIndex = sourceLink.TargetZoneIndex,
                    SourceCellIndex = sourceLink.SourceCellIndex,
                    TargetCellIndex = sourceLink.TargetCellIndex,
                    DirectTrace = sourceLink.DirectTrace,
                    ExpandedCellOffset = expandedCellOffset,
                    ExpandedCellCount = expandedLinkScratch.Length,
                    ExpandedCellsValid = expandedCellsValid
                };
            }
        }

        private void AllocateRegionStorage()
        {
            if (regionByZone.IsCreated &&
                regionByZone.Length >= zoneCapacity)
            {
                return;
            }

            int previousLength = regionByZone.Length;
            regionByZone.ResizeUninitialized(zoneCapacity);
            for (int index = previousLength; index < regionByZone.Length; index++) regionByZone[index] = -1;
        }

        private void CaptureRegionChanges()
        {
            changedGraphZones.Clear();
            regionZoneChanges.Clear();
            oldGraphEdges.Clear();
            newGraphEdges.Clear();
            removedGraphEdges.Clear();

            foreach (int zoneIndex in GraphAffectedZones)
            {
                CaptureChangedZone(zoneIndex);
            }

            foreach (int zoneIndex in LinkModifiedZones)
            {
                CaptureChangedZone(zoneIndex);
            }

            foreach (int zoneIndex in changedGraphZones)
            {
                if ((uint)zoneIndex >= (uint)zoneCount ||
                    regionByZone[zoneIndex] < 0)
                {
                    continue;
                }

                AddZoneEdges(oldGraphEdges, zoneIndex, true);
            }
        }

        private void CaptureChangedZone(int zoneIndex)
        {
            if (changedGraphZones.Contains(zoneIndex))
            {
                return;
            }

            changedGraphZones.Add(zoneIndex);
            regionZoneChanges.Add(new RegionZoneChange(
                zoneIndex,
                (uint)zoneIndex < (uint)zoneCount &&
                regionByZone[zoneIndex] >= 0));
        }

        private void UpdateRegions()
        {
            CollectCurrentEdges();
            UpdateZoneAvailability();
            SplitRemovedRegions();
            MergeNewRegions();
        }

        private void CollectCurrentEdges()
        {
            foreach (int zoneIndex in changedGraphZones)
            {
                if ((uint)zoneIndex >= (uint)zoneCount ||
                    !Zones[zoneIndex].Bounds.IsValid)
                {
                    continue;
                }

                AddZoneEdges(newGraphEdges, zoneIndex, false);
            }

            foreach (ulong edge in oldGraphEdges)
            {
                if (!newGraphEdges.Contains(edge))
                {
                    removedGraphEdges.Add(edge);
                }
            }
        }

        private void UpdateZoneAvailability()
        {
            foreach (RegionZoneChange change in regionZoneChanges)
            {
                if ((uint)change.ZoneIndex >= (uint)zoneCount)
                {
                    continue;
                }

                // The original's CellCount can retain zero after ID reuse. Bounds are
                // rebuilt from actual cell ownership, including those zones.
                bool available = Zones[change.ZoneIndex].Bounds.IsValid;
                if (change.WasAvailable && !available)
                {
                    SetRegion(change.ZoneIndex, -1);
                }
                else if (!change.WasAvailable && available)
                {
                    int region = FirstNeighbourRegion(change.ZoneIndex);
                    SetRegion(change.ZoneIndex, region < 0 ? NewRegion() : region);
                }
            }
        }

        private int FirstNeighbourRegion(int zoneIndex)
        {
            C3NavigationTopologyZone zone = zones[zoneIndex];
            for (int offset = 0; offset < zone.LinkCount; offset++)
            {
                int neighbour = links[zone.FirstLink + offset]
                    .TargetZoneIndex;
                if ((uint)neighbour < (uint)zoneCount &&
                    Zones[neighbour].Bounds.IsValid &&
                    regionByZone[neighbour] >= 0)
                {
                    return regionByZone[neighbour];
                }
            }

            return -1;
        }

        private void SplitRemovedRegions()
        {
            affectedRegions.Clear();
            foreach (ulong edge in removedGraphEdges)
            {
                AddAffectedRegion(EdgeFirst(edge));
                AddAffectedRegion(EdgeSecond(edge));
            }

            foreach (int region in affectedRegions)
            {
                if (HasDisconnectedEndpoints(region))
                {
                    RebuildSplitRegion(region);
                }
            }
        }

        private void AddAffectedRegion(int zoneIndex)
        {
            if ((uint)zoneIndex >= (uint)zoneCount)
            {
                return;
            }

            int region = regionByZone[zoneIndex];
            if (region >= 0 && !affectedRegions.Contains(region))
            {
                affectedRegions.Add(region);
            }
        }

        private bool HasDisconnectedEndpoints(int region)
        {
            regionEndpoints.Clear();
            foreach (ulong edge in removedGraphEdges)
            {
                AddEndpoint(region, EdgeFirst(edge));
                AddEndpoint(region, EdgeSecond(edge));
            }

            if (regionEndpoints.Length < 2)
            {
                return false;
            }

            regionVisited.Clear();
            regionFrontier.Clear();
            regionVisited.Add(regionEndpoints[0]);
            regionFrontier.Add(regionEndpoints[0]);
            int reached = 0;
            for (int head = 0; head < regionFrontier.Length; head++)

            {
                int zoneIndex = regionFrontier[head];
                if (regionEndpoints.Contains(zoneIndex) &&
                    ++reached == regionEndpoints.Length)
                {
                    return false;
                }

                AddRegionNeighbours(region, zoneIndex);
            }

            return true;
        }

        private void AddEndpoint(int region, int zoneIndex)
        {
            if ((uint)zoneIndex < (uint)zoneCount &&
                regionByZone[zoneIndex] == region &&
                !regionEndpoints.Contains(zoneIndex))
            {
                regionEndpoints.Add(zoneIndex);
            }
        }

        private void RebuildSplitRegion(int region)
        {
            regionVisited.Clear();
            regionComponent.Clear();
            componentStarts.Clear();
            int largestStart = 0, largestLength = 0;
            foreach (int endpoint in regionEndpoints)
            {
                if (!regionVisited.Add(endpoint)) continue;
                int start = regionComponent.Length;
                componentStarts.Add(start);
                regionFrontier.Clear();
                regionFrontier.Add(endpoint);
                for (int head = 0; head < regionFrontier.Length; head++)
                {
                    int current = regionFrontier[head];
                    regionComponent.Add(current);
                    AddRegionNeighbours(region, current);
                }
                int length = regionComponent.Length - start;
                if (length > largestLength) { largestStart = start; largestLength = length; }
            }
            componentStarts.Add(regionComponent.Length);
            for (int index = 0; index < componentStarts.Length - 1; index++)
            {
                int start = componentStarts[index];
                if (start == largestStart) continue;
                int replacement = NewRegion();
                for (int cell = start; cell < componentStarts[index + 1]; cell++)
                    SetRegion(regionComponent[cell], replacement);
            }
        }

        private void SetRegion(int zone, int region)
        {
            int previous = regionByZone[zone];
            if (previous >= 0)
            {
                int remaining = regionSizes[previous] - 1;
                if (remaining == 0) regionSizes.Remove(previous);
                else regionSizes[previous] = remaining;
            }

            regionByZone[zone] = region;
            if (region >= 0)
            {
                regionSizes.TryGetValue(region, out int size);
                regionSizes[region] = size + 1;
            }
        }

        private void AddRegionNeighbours(int region, int zoneIndex)
        {
            Metrics.RegionVisits++;
            C3NavigationTopologyZone zone = zones[zoneIndex];
            for (int offset = 0; offset < zone.LinkCount; offset++)
            {
                int neighbour = links[zone.FirstLink + offset]
                    .TargetZoneIndex;
                if ((uint)neighbour >= (uint)zoneCount ||
                    regionByZone[neighbour] != region ||
                    !regionVisited.Add(neighbour))
                {
                    continue;
                }

                regionFrontier.Add(neighbour);
            }
        }

        private void MergeNewRegions()
        {
            foreach (ulong edge in newGraphEdges)
            {
                if (oldGraphEdges.Contains(edge))
                {
                    continue;
                }

                int first = EdgeFirst(edge);
                int second = EdgeSecond(edge);
                int firstRegion = regionByZone[first];
                int secondRegion = regionByZone[second];
                if (firstRegion < 0 || secondRegion < 0 ||
                    firstRegion == secondRegion)
                {
                    continue;
                }

                if (regionSizes[firstRegion] < regionSizes[secondRegion])
                {
                    RelabelConnectedRegion(firstRegion, secondRegion, first);
                }
                else
                {
                    RelabelConnectedRegion(secondRegion, firstRegion, second);
                }
            }
        }

        private void RelabelConnectedRegion(
            int sourceRegion,
            int targetRegion,
            int seed)
        {
            regionVisited.Clear();
            regionVisited.Add(seed);
            regionFrontier.Clear();
            regionFrontier.Add(seed);
            for (int head = 0; head < regionFrontier.Length; head++)

            {
                int zoneIndex = regionFrontier[head];
                SetRegion(zoneIndex, targetRegion);
                C3NavigationTopologyZone zone = zones[zoneIndex];
                for (int offset = 0; offset < zone.LinkCount; offset++)
                {
                    int neighbour = links[zone.FirstLink + offset]
                        .TargetZoneIndex;
                    if ((uint)neighbour < (uint)zoneCount &&
                        regionByZone[neighbour] == sourceRegion &&
                        regionVisited.Add(neighbour))
                    {
                        regionFrontier.Add(neighbour);
                    }
                }
            }
        }

        private int NewRegion()
        {
            return checked(nextRegionId++);
        }

        private void AddZoneEdges(NativeHashSet<ulong> edges, int zoneIndex, bool previous)
        {
            C3NavigationTopologyZone zone = zones[zoneIndex];
            for (int offset = 0; offset < zone.LinkCount; offset++)
            {
                int neighbour = links[zone.FirstLink + offset]
                    .TargetZoneIndex;
                if (zoneIndex == neighbour ||
                    (uint)neighbour >= (uint)zoneCount ||
                    (previous ? regionByZone[neighbour] < 0 : !Zones[neighbour].Bounds.IsValid))
                {
                    continue;
                }

                edges.Add(zoneIndex < neighbour
                    ? ((ulong)(uint)zoneIndex << 32) | (uint)neighbour
                    : ((ulong)(uint)neighbour << 32) | (uint)zoneIndex);
            }
        }

        private static int EdgeFirst(ulong edge) => (int)(edge >> 32);

        private static int EdgeSecond(ulong edge) => (int)edge;

        internal readonly struct RegionZoneChange
        {
            public RegionZoneChange(int zoneIndex, bool wasAvailable)
            {
                ZoneIndex = zoneIndex;
                WasAvailable = wasAvailable;
            }

            public int ZoneIndex { get; }

            public bool WasAvailable { get; }
        }

        private void PublishAllRegions()
        {
            for (int index = 0; index < zoneCount; index++)
            {
                regionByZone[index] = -1;
            }

            for (int root = 0; root < zoneCount; root++)
            {
                if (!Zones[root].Bounds.IsValid ||
                    regionByZone[root] >= 0)
                {
                    continue;
                }

                regionFrontier.Clear();
                regionByZone[root] = root;
                regionFrontier.Add(root);
                for (int head = 0; head < regionFrontier.Length; head++)

                {
                    int zoneIndex = regionFrontier[head];
                    C3NavigationTopologyZone zone = zones[zoneIndex];
                    for (int offset = 0; offset < zone.LinkCount; offset++)
                    {
                        int neighbour = links[zone.FirstLink + offset]
                            .TargetZoneIndex;
                        if ((uint)neighbour >= (uint)zoneCount ||
                            !Zones[neighbour].Bounds.IsValid ||
                            regionByZone[neighbour] >= 0)
                        {
                            continue;
                        }

                        regionByZone[neighbour] = root;
                        regionFrontier.Add(neighbour);
                    }
                }
            }
        }

        private int RequiredExpandedCellCount(
            BuildLink link)
        {
            if (link.DirectTrace != 0)
            {
                return 0;
            }

            int sourceDistance = DistanceByCell[link.SourceCellIndex];
            int targetDistance = DistanceByCell[link.TargetCellIndex];
            return checked(
                Math.Max(sourceDistance, 0) +
                Math.Max(targetDistance, 0));
        }

        private static int NextPowerOfTwo(int value)
        {
            int result = 1;
            while (result < value)
            {
                result = checked(result * 2);
            }

            return result;
        }
    }
}
