// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Navigation
{
    public struct C3NavigationTopologyTrackPoint
    {
        public float2 Position;
        public int ZoneIndex;
        public byte TraceAnchor;

        public bool IsTraceAnchor => TraceAnchor != 0;
    }

    public enum C3NavigationTopologyGeometryStatus : byte
    {
        Built,
        EmptyZonePath,
        InvalidZoneIndex,
        DisconnectedZones,
        InvalidDistanceField
    }

    public readonly struct C3NavigationTopologyGeometryResult
    {
        internal C3NavigationTopologyGeometryResult(
            C3NavigationTopologyGeometryStatus status,
            int directLinkCount,
            int expandedLinkCount)
        {
            Status = status;
            DirectLinkCount = directLinkCount;
            ExpandedLinkCount = expandedLinkCount;
        }

        public C3NavigationTopologyGeometryStatus Status { get; }

        public int DirectLinkCount { get; }

        public int ExpandedLinkCount { get; }
    }

    internal struct C3NavigationTopologyRouteSmoothingWorkspace : IDisposable
    {
        private NativeList<int> previous;
        private NativeList<int> next;
        private NativeList<C3NavigationTopologyTrackPoint> compacted;

        // Lists, not arrays: a job runs on a copy of the workspace, and a
        // list's growth is seen by every copy.
        internal C3NavigationTopologyRouteSmoothingWorkspace(
            Allocator allocator)
        {
            previous = new NativeList<int>(allocator);
            next = new NativeList<int>(allocator);
            compacted = new NativeList<C3NavigationTopologyTrackPoint>(
                allocator);
        }

        internal void EnsureCapacity(int capacity)
        {
            if (capacity > previous.Length)
            {
                previous.ResizeUninitialized(capacity);
                next.ResizeUninitialized(capacity);
            }
        }

        internal NativeArray<int> Previous => previous.AsArray();

        internal NativeArray<int> Next => next.AsArray();

        internal NativeList<C3NavigationTopologyTrackPoint> Compacted =>
            compacted;

        public void Dispose()
        {
            if (previous.IsCreated)
            {
                previous.Dispose();
            }

            if (next.IsCreated)
            {
                next.Dispose();
            }

            if (compacted.IsCreated)
            {
                compacted.Dispose();
            }

            previous = default;
            next = default;
            compacted = default;
        }
    }

    public static class C3NavigationTopologyRouteGeometry
    {
        private static readonly ProfilerMarker MinimizeMarker =
            new("C3.Navigation.Path.SmoothRoute.Minimize");
        private static readonly ProfilerMarker AnchorTraceMarker =
            new("C3.Navigation.Path.SmoothRoute.AnchorTraces");

        public static int MinimizeTrackPoints(
            NativeList<C3NavigationTopologyTrackPoint> trackPoints)
        {
            C3NavigationTopologyRouteSmoothingWorkspace workspace =
                new C3NavigationTopologyRouteSmoothingWorkspace(
                    Allocator.Temp);
            try
            {
                return MinimizeTrackPoints(trackPoints, ref workspace);
            }
            finally
            {
                workspace.Dispose();
            }
        }

        internal static int MinimizeTrackPoints(
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            ref C3NavigationTopologyRouteSmoothingWorkspace workspace)
        {
            using var minimizeScope = MinimizeMarker.Auto();
            if (!trackPoints.IsCreated)
            {
                throw new ArgumentException(
                    "The track points must be created before minimizing",
                    nameof(trackPoints));
            }

            int originalCount = trackPoints.Length;
            if (originalCount <= 2)
            {
                return 0;
            }

            workspace.EnsureCapacity(originalCount);
            NativeArray<int> previous = workspace.Previous;
            NativeArray<int> next = workspace.Next;
            for (int index = 0; index < originalCount; index++)
            {
                previous[index] = index - 1;
                next[index] = index + 1 < originalCount ? index + 1 : -1;
            }

            // The pass matching the original works right-to-left. A linked view
            // avoids shifting the tail after each removal while retaining the
            // exact neighbours examined by that pass.
            int current = originalCount - 2;
            while (current > 0)
            {
                int leftIndex = previous[current];
                int rightIndex = next[current];
                C3NavigationTopologyTrackPoint left =
                    trackPoints[leftIndex];
                C3NavigationTopologyTrackPoint middle =
                    trackPoints[current];
                C3NavigationTopologyTrackPoint right =
                    trackPoints[rightIndex];
                bool remove =
                    (double)left.Position.x - middle.Position.x ==
                    (double)middle.Position.x - right.Position.x &&
                    (double)left.Position.y - middle.Position.y ==
                    (double)middle.Position.y - right.Position.y;
                if (!remove)
                {
                    current = leftIndex;
                    continue;
                }

                next[leftIndex] = rightIndex;
                previous[rightIndex] = leftIndex;
                current = leftIndex;
            }

            NativeList<C3NavigationTopologyTrackPoint> compacted =
                workspace.Compacted;
            compacted.Clear();
            for (int index = 0; index >= 0; index = next[index])
            {
                compacted.Add(trackPoints[index]);
            }

            trackPoints.Clear();
            trackPoints.AddRange(compacted.AsArray());
            return originalCount - compacted.Length;
        }

        public static int SmoothTrackPointAnchors(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            C3NavigationTraversalProfile profile)
        {
            using var anchorTraceScope = AnchorTraceMarker.Auto();
            if (!trackPoints.IsCreated)
            {
                throw new ArgumentException(
                    "The track points must be created before smoothing",
                    nameof(trackPoints));
            }

            int high = trackPoints.Length - 1;
            if (high <= 1)
            {
                return 0;
            }

            int clearedAnchorCount = 0;
            int current = NextAnchor(trackPoints, previousIndex: -1);
            while (current >= 0 && current < high - 1)
            {
                high = trackPoints.Length - 1;
                int furthestVisible = current;
                int candidate = current;
                while (candidate < high)
                {
                    candidate++;
                    if (!trackPoints[candidate].IsTraceAnchor)
                    {
                        continue;
                    }

                    if (!C3NavigationLineTrace.HasClearLine(
                            ref map,
                            dynamicTags,
                            trackPoints[current].Position,
                            trackPoints[candidate].Position,
                            profile))
                    {
                        break;
                    }

                    furthestVisible = candidate;
                }

                for (int index = current + 1;
                     index < furthestVisible;
                     index++)
                {
                    C3NavigationTopologyTrackPoint point = trackPoints[index];
                    if (point.TraceAnchor != 0)
                    {
                        clearedAnchorCount++;
                    }

                    point.TraceAnchor = 0;
                    trackPoints[index] = point;
                }

                current = current < furthestVisible
                    ? furthestVisible
                    : NextAnchor(trackPoints, current);
            }

            return clearedAnchorCount;
        }

        private static int NextAnchor(
            NativeList<C3NavigationTopologyTrackPoint> trackPoints,
            int previousIndex)
        {
            int high = trackPoints.Length - 1;
            int index = previousIndex;
            while (index + 1 <= high)
            {
                index++;
                if (trackPoints[index].IsTraceAnchor)
                {
                    return index;
                }
            }

            return -1;
        }

        public static C3NavigationTopologyGeometryResult BuildRawRoute(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            NativeList<int> zonePath,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints)
        {
            if (!zonePath.IsCreated)
            {
                throw new ArgumentException(
                    "The zone path must be created before building geometry",
                    nameof(zonePath));
            }

            if (!trackPoints.IsCreated)
            {
                throw new ArgumentException(
                    "The output track points must be created before building geometry",
                    nameof(trackPoints));
            }

            trackPoints.Clear();
            if (zonePath.Length == 0)
            {
                return Result(
                    C3NavigationTopologyGeometryStatus.EmptyZonePath);
            }

            for (int index = 0; index < zonePath.Length; index++)
            {
                if ((uint)zonePath[index] >= (uint)topology.Zones.Length)
                {
                    return Result(
                        C3NavigationTopologyGeometryStatus.InvalidZoneIndex);
                }
            }

            AddZoneCenter(topology, zonePath[0], trackPoints);
            int directLinkCount = 0;
            int expandedLinkCount = 0;
            for (int index = 0; index + 1 < zonePath.Length; index++)
            {
                int sourceZoneIndex = zonePath[index];
                int targetZoneIndex = zonePath[index + 1];
                int linkIndex = FindLink(
                    topology,
                    sourceZoneIndex,
                    targetZoneIndex);
                if (linkIndex < 0)
                {
                    trackPoints.Clear();
                    return Result(
                        C3NavigationTopologyGeometryStatus.DisconnectedZones,
                        directLinkCount,
                        expandedLinkCount);
                }

                C3NavigationTopologyLink link = topology.Links[linkIndex];
                if (link.DirectTrace != 0)
                {
                    directLinkCount++;
                    AddZoneCenter(topology, targetZoneIndex, trackPoints);
                    continue;
                }

                if (!AppendExpandedLink(
                        ref map,
                        topology,
                        link,
                        trackPoints))
                {
                    trackPoints.Clear();
                    return Result(
                        C3NavigationTopologyGeometryStatus.InvalidDistanceField,
                        directLinkCount,
                        expandedLinkCount);
                }

                expandedLinkCount++;
            }

            return Result(
                C3NavigationTopologyGeometryStatus.Built,
                directLinkCount,
                expandedLinkCount);
        }

        private static bool AppendExpandedLink(
            ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology,
            C3NavigationTopologyLink link,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints)
        {
            if (link.ExpandedCellsValid == 0 ||
                link.ExpandedCellOffset < 0 ||
                link.ExpandedCellOffset + link.ExpandedCellCount >
                    topology.ExpandedLinkCells.Length)
            {
                return false;
            }

            int cellOffset = link.ExpandedCellOffset;
            int cellEnd = cellOffset + link.ExpandedCellCount;
            for (int index = cellOffset; index < cellEnd; index++)
            {
                trackPoints.Add(CellPoint(
                    ref map,
                    topology.ExpandedLinkCells[index]));
            }

            trackPoints.Add(ZoneCenter(
                topology,
                link.TargetZoneIndex));
            return true;
        }

        private static int FindLink(
            in C3NavigationTopologySnapshot topology,
            int sourceZoneIndex,
            int targetZoneIndex)
        {
            C3NavigationTopologyZone source = topology.Zones[sourceZoneIndex];
            int endLink = source.FirstLink + source.LinkCount;
            for (int linkIndex = source.FirstLink;
                 linkIndex < endLink;
                 linkIndex++)
            {
                if (topology.Links[linkIndex].TargetZoneIndex ==
                    targetZoneIndex)
                {
                    return linkIndex;
                }
            }

            return -1;
        }

        private static void AddZoneCenter(
            in C3NavigationTopologySnapshot topology,
            int zoneIndex,
            NativeList<C3NavigationTopologyTrackPoint> trackPoints)
        {
            trackPoints.Add(ZoneCenter(topology, zoneIndex));
        }

        private static C3NavigationTopologyTrackPoint ZoneCenter(
            in C3NavigationTopologySnapshot topology,
            int zoneIndex)
        {
            return new C3NavigationTopologyTrackPoint
            {
                Position = topology.Zones[zoneIndex].Center,
                ZoneIndex = zoneIndex,
                TraceAnchor = 1
            };
        }

        private static C3NavigationTopologyTrackPoint CellPoint(
            ref C3NavigationMapBlob map,
            int cellIndex)
        {
            C3NavigationCell cell = new(
                cellIndex % map.Width,
                cellIndex / map.Width);
            float3 position = C3NavigationMapQueries.CellToWorld(ref map, cell);
            return new C3NavigationTopologyTrackPoint
            {
                Position = position.xz,
                ZoneIndex = -1,
                TraceAnchor = 1
            };
        }

        private static C3NavigationTopologyGeometryResult Result(
            C3NavigationTopologyGeometryStatus status,
            int directLinkCount = 0,
            int expandedLinkCount = 0)
        {
            return new C3NavigationTopologyGeometryResult(
                status,
                directLinkCount,
                expandedLinkCount);
        }
    }
}
