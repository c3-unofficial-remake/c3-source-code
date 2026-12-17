// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using CellBounds = C3Navigation.C3NavigationTopologyBuilder.CellBounds;
using BuildLink = C3Navigation.C3NavigationTopologyBuilder.BuildLink;

namespace C3Navigation
{
    // Owned by C3NavigationTopologyRuntime. A synchronous tick job is the only writer;
    // path jobs finish before returning, and main-thread consumers read after publication.
    internal unsafe partial struct C3NavigationTopologyState
    {
        public struct GridShape
        {
            public int Width, Height;
            public C3NavigationGridRowDirection RowDirection;
        }
        public struct Zone
        {
            public int Index, CellCount;
            public float2 OriginalCenter, Center;
            public bool Main;
            public CellBounds Bounds;
            public UnsafeList<BuildLink> Links;
        }
        public GridShape Grid;
        public C3NavigationTopologyFootprintMetrics Metrics;
        public NativeArray<int> ZoneByCell;
        public NativeArray<int> DistanceByCell;
        public NativeArray<int> PreviousZoneByCell;
        public NativeArray<int2> DistanceQueue;
        private NativeReference<PublicationLayout> publication;
        private struct PublicationLayout
        {
            public int ZoneCount;
            public int ZoneCapacity;
            public int LinkStride;
            public int ExpandedCellStride;
            public int LinkCount;
            public int NextRegionId;
        }
        private ref PublicationLayout Layout => ref *publication.GetUnsafePtr();
        public NativeArray<bool> Passable;
        public NativeList<Zone> Zones;
        public NativeList<bool> Dirty;
        public NativeList<bool> Modified;
        public NativeList<bool> Recount;
        public NativeList<bool> GraphAffected;
        public NativeList<bool> LinkModified;
        public NativeList<long> ColumnSums;
        public NativeList<long> RowSums;
        // Cells each changed zone holds; CellCount keeps the original's
        // count, which a reused zone can leave at zero.
        public NativeList<int> HeldCells;
        public NativeList<int> DirtyZones;
        public NativeList<int> ModifiedZones;
        public NativeList<int> RecountZones;
        public NativeList<int> GraphAffectedZones;
        public NativeList<int> LinkModifiedZones;
        public NativeList<int> FreeAdditionalZones;
        public NativeList<int> propagationCells;
        public NativeList<int> expandedLinkScratch;
        public NativeList<int> changedGraphZones;
        public NativeList<int> affectedRegions;
        public NativeList<int> regionEndpoints;
        public NativeList<int> regionComponent;
        public NativeList<int> regionFrontier;
        public NativeList<int> componentStarts;
        public NativeList<int> expandedLinkCells;
        public NativeList<int> regionByZone;
        public NativeList<RegionZoneChange> regionZoneChanges;
        public NativeList<ulong> removedGraphEdges;
        public NativeHashMap<int, int> MainZoneAtCell;
        public NativeHashMap<int, int> regionSizes;
        public NativeHashSet<int> regionVisited;
        public NativeHashSet<ulong> oldGraphEdges;
        public NativeHashSet<ulong> newGraphEdges;
        public NativeList<C3NavigationTopologyZone> zones;
        public NativeList<C3NavigationTopologyLink> links;
        public int zoneCount { get => Layout.ZoneCount; set => Layout.ZoneCount = value; }
        public int zoneCapacity { get => Layout.ZoneCapacity; set => Layout.ZoneCapacity = value; }
        public int linkStride { get => Layout.LinkStride; set => Layout.LinkStride = value; }
        public int expandedCellStride { get => Layout.ExpandedCellStride; set => Layout.ExpandedCellStride = value; }
        public int linkCount { get => Layout.LinkCount; set => Layout.LinkCount = value; }
        public int nextRegionId { get => Layout.NextRegionId; set => Layout.NextRegionId = value; }

        public C3NavigationTopologyState(C3NavigationTopologyBuilder.BuildResult topology, C3NavigationGrid grid)
        {
            this = default;
            Grid = new GridShape { Width = grid.Width, Height = grid.Height, RowDirection = grid.RowDirection };
            ZoneByCell = new NativeArray<int>(topology.ZoneByCell, Allocator.Persistent);
            DistanceByCell = new NativeArray<int>(topology.DistanceByCell, Allocator.Persistent);
            PreviousZoneByCell = new NativeArray<int>(ZoneByCell.Length, Allocator.Persistent);
            DistanceQueue = new NativeArray<int2>(ZoneByCell.Length, Allocator.Persistent);
            Passable = new NativeArray<bool>(ZoneByCell.Length, Allocator.Persistent);
            publication = new NativeReference<PublicationLayout>(Allocator.Persistent);
            Zones = new NativeList<Zone>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            Dirty = new NativeList<bool>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            Modified = new NativeList<bool>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            Recount = new NativeList<bool>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            GraphAffected = new NativeList<bool>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            LinkModified = new NativeList<bool>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            ColumnSums = new NativeList<long>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            RowSums = new NativeList<long>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            HeldCells = new NativeList<int>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            DirtyZones = new NativeList<int>(256, Allocator.Persistent);
            ModifiedZones = new NativeList<int>(256, Allocator.Persistent);
            RecountZones = new NativeList<int>(256, Allocator.Persistent);
            GraphAffectedZones = new NativeList<int>(256, Allocator.Persistent);
            LinkModifiedZones = new NativeList<int>(256, Allocator.Persistent);
            FreeAdditionalZones = new NativeList<int>(256, Allocator.Persistent);
            propagationCells = new NativeList<int>(12288, Allocator.Persistent);
            expandedLinkScratch = new NativeList<int>(256, Allocator.Persistent);
            changedGraphZones = new NativeList<int>(256, Allocator.Persistent);
            affectedRegions = new NativeList<int>(256, Allocator.Persistent);
            regionEndpoints = new NativeList<int>(256, Allocator.Persistent);
            regionComponent = new NativeList<int>(256, Allocator.Persistent);
            regionFrontier = new NativeList<int>(256, Allocator.Persistent);
            componentStarts = new NativeList<int>(256, Allocator.Persistent);
            expandedLinkCells = new NativeList<int>(256, Allocator.Persistent);
            regionByZone = new NativeList<int>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            regionZoneChanges = new NativeList<RegionZoneChange>(256, Allocator.Persistent);
            removedGraphEdges = new NativeList<ulong>(256, Allocator.Persistent);
            MainZoneAtCell = new NativeHashMap<int, int>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            regionSizes = new NativeHashMap<int, int>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            regionVisited = new NativeHashSet<int>(256, Allocator.Persistent);
            oldGraphEdges = new NativeHashSet<ulong>(256, Allocator.Persistent);
            newGraphEdges = new NativeHashSet<ulong>(256, Allocator.Persistent);
            zones = new NativeList<C3NavigationTopologyZone>(Math.Max(32, topology.Zones.Length), Allocator.Persistent);
            links = new NativeList<C3NavigationTopologyLink>(256, Allocator.Persistent);
            for (int index = 0; index < topology.Zones.Length; index++)
            {
                C3NavigationTopologyZone source = topology.Zones[index];
                Zone zone = new()
                {
                    Index = index,
                    CellCount = source.CellCount,
                    OriginalCenter = source.OriginalCenter,
                    Center = source.Center,
                    Main = source.IsMain,
                    Links = new UnsafeList<BuildLink>(math.max(16, source.LinkCount), Allocator.Persistent)
                };
                for (int offset = 0; offset < source.LinkCount; offset++)
                {
                    C3NavigationTopologyLink link = topology.Links[source.FirstLink + offset];
                    zone.Links.Add(new BuildLink
                    {
                        TargetZoneIndex = link.TargetZoneIndex,
                        SourceCellIndex = link.SourceCellIndex,
                        TargetCellIndex = link.TargetCellIndex,
                        DirectTrace = link.DirectTrace
                    });
                }
                Zones.Add(zone);
                if (zone.Main) MainZoneAtCell.Add(WorldToCell(Grid, zone.OriginalCenter), index);
                else if (zone.CellCount == 0) AddFreeZone(index);
            }
            for (int cell = 0; cell < ZoneByCell.Length; cell++)
            {
                int zone = ZoneByCell[cell];
                Passable[cell] = zone >= 0;
                if ((uint)zone < (uint)Zones.Length)
                    Zones.ElementAt(zone).Bounds.Include(cell % grid.Width, cell / grid.Width);
            }
            EnsureZoneScratch(Zones.Length);
            AllocateAndPublishAll();
            AllocateRegionStorage();
            PublishAllRegions();
            nextRegionId = zoneCount;
            for (int zone = 0; zone < zoneCount; zone++)
            {
                int region = regionByZone[zone];
                if (region < 0) continue;
                regionSizes.TryGetValue(region, out int size);
                regionSizes[region] = size + 1;
            }
        }

        private void AddFreeZone(int zone)
        {
            if (!FreeAdditionalZones.Contains(zone)) FreeAdditionalZones.Add(zone);
        }
        private void RemoveFreeZone(int zone)
        {
            int index = FreeAdditionalZones.IndexOf(zone);
            if (index >= 0) FreeAdditionalZones.RemoveAtSwapBack(index);
        }

        public void Dispose()
        {
            if (!ZoneByCell.IsCreated) return;
            for (int index = 0; index < Zones.Length; index++) Zones.ElementAt(index).Links.Dispose();
            ZoneByCell.Dispose();
            DistanceByCell.Dispose();
            PreviousZoneByCell.Dispose();
            DistanceQueue.Dispose();
            publication.Dispose();
            Passable.Dispose();
            Zones.Dispose();
            Dirty.Dispose();
            Modified.Dispose();
            Recount.Dispose();
            GraphAffected.Dispose();
            LinkModified.Dispose();
            ColumnSums.Dispose();
            RowSums.Dispose();
            HeldCells.Dispose();
            DirtyZones.Dispose();
            ModifiedZones.Dispose();
            RecountZones.Dispose();
            GraphAffectedZones.Dispose();
            LinkModifiedZones.Dispose();
            FreeAdditionalZones.Dispose();
            propagationCells.Dispose();
            expandedLinkScratch.Dispose();
            changedGraphZones.Dispose();
            affectedRegions.Dispose();
            regionEndpoints.Dispose();
            regionComponent.Dispose();
            regionFrontier.Dispose();
            componentStarts.Dispose();
            expandedLinkCells.Dispose();
            regionByZone.Dispose();
            regionZoneChanges.Dispose();
            removedGraphEdges.Dispose();
            MainZoneAtCell.Dispose();
            regionSizes.Dispose();
            regionVisited.Dispose();
            oldGraphEdges.Dispose();
            newGraphEdges.Dispose();
            zones.Dispose();
            links.Dispose();
        }
    }
}
