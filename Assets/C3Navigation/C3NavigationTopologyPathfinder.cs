// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Navigation
{
    public enum C3NavigationTopologyPathStatus : byte
    {
        Found,
        SameZone,
        SourceZoneUnavailable,
        TargetZoneUnavailable,
        Unreachable
    }

    public readonly struct C3NavigationTopologyPathResult
    {
        internal C3NavigationTopologyPathResult(
            C3NavigationTopologyPathStatus status,
            int visitedZoneCount,
            int hopCount)
        {
            Status = status;
            VisitedZoneCount = visitedZoneCount;
            HopCount = hopCount;
        }

        public C3NavigationTopologyPathStatus Status { get; }

        public int VisitedZoneCount { get; }

        public int HopCount { get; }

        public bool HasPath =>
            Status == C3NavigationTopologyPathStatus.Found ||
            Status == C3NavigationTopologyPathStatus.SameZone;
    }

    public struct C3NavigationTopologySearchWorkspace : IDisposable
    {
        private static readonly ProfilerMarker FindPathMarker =
            new("C3.Navigation.Path.TopologySearch.Wave");
        private static readonly ProfilerMarker ReverseWaveMarker =
            new("C3.Navigation.Path.TopologySearch.ReverseWave");

        private NativeArray<int> distance;
        private NativeArray<int> previousZone;
        private NativeArray<byte> visited;
        private NativeArray<byte> requestedSource;
        // The reverse wave's zones at the current and the next depth.
        private NativeList<int> frontier;
        private NativeList<int> nextFrontier;
        private int preparedTargetZone;
        private int preparedZoneCount;

        public C3NavigationTopologySearchWorkspace(
            int capacity,
            Allocator allocator)
        {
            if (capacity < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }

            distance = new NativeArray<int>(
                capacity,
                allocator,
                NativeArrayOptions.UninitializedMemory);
            previousZone = new NativeArray<int>(
                capacity,
                allocator,
                NativeArrayOptions.UninitializedMemory);
            visited = new NativeArray<byte>(
                capacity,
                allocator,
                NativeArrayOptions.UninitializedMemory);
            requestedSource = new NativeArray<byte>(
                capacity,
                allocator,
                NativeArrayOptions.UninitializedMemory);
            frontier = new NativeList<int>(capacity, allocator);
            nextFrontier = new NativeList<int>(capacity, allocator);
            preparedTargetZone = -1;
            preparedZoneCount = 0;
        }

        public bool IsCreated => distance.IsCreated;

        public int Capacity => IsCreated ? distance.Length : 0;

        internal NativeArray<int> PreparedDistance => distance;

        internal NativeArray<int> PreparedPreviousZone => previousZone;

        internal int PreparedTargetZone => preparedTargetZone;

        internal int PreparedZoneCount => preparedZoneCount;

        public C3NavigationTopologyPathResult BuildReverseWave(
            in C3NavigationTopologySnapshot topology,
            int targetZoneIndex,
            NativeList<int> sourceZoneIndices)
        {
            using var reverseWaveScope = ReverseWaveMarker.Auto();
            int zoneCount = topology.Zones.Length;
            if (!IsCreated || Capacity < zoneCount)
            {
                throw new InvalidOperationException(
                    "The topology search workspace is too small for the map");
            }

            preparedTargetZone = -1;
            preparedZoneCount = 0;
            if ((uint)targetZoneIndex >= (uint)zoneCount)
            {
                return Result(
                    C3NavigationTopologyPathStatus.TargetZoneUnavailable);
            }

            for (int index = 0; index < zoneCount; index++)
            {
                distance[index] = -1;
                previousZone[index] = -1;
                visited[index] = 0;
                requestedSource[index] = 0;
            }

            if (!sourceZoneIndices.IsCreated)
            {
                throw new ArgumentException(
                    "The source zones must be created before building a " +
                    "reverse wave",
                    nameof(sourceZoneIndices));
            }

            int remainingSources = 0;
            for (int index = 0; index < sourceZoneIndices.Length; index++)
            {
                int sourceZoneIndex = sourceZoneIndices[index];
                if ((uint)sourceZoneIndex >= (uint)zoneCount)
                {
                    continue;
                }

                if (requestedSource[sourceZoneIndex] != 0)
                {
                    continue;
                }

                requestedSource[sourceZoneIndex] = 1;
                if (sourceZoneIndex != targetZoneIndex)
                {
                    remainingSources++;
                }
            }

            // The original groups requests by destination and constructs one reverse
            // topology wave. Keep the scan and tie-breaking order used by
            // FindPath so a source reconstructed from this wave has the same
            // predecessor chain it would have received from an individual
            // search.
            // Each depth expands its zones in index order, as a scan of every
            // zone per depth would, at the cost of the zones it reaches.
            distance[targetZoneIndex] = 0;
            int depth = 0;
            int visitedZoneCount = 0;
            frontier.Clear();
            if (remainingSources > 0) frontier.Add(targetZoneIndex);
            while (!frontier.IsEmpty)
            {
                frontier.Sort();
                nextFrontier.Clear();
                bool continueWave = false;
                foreach (int currentIndex in frontier)
                {
                    C3NavigationTopologyZone current =
                        topology.Zones[currentIndex];
                    int nextDistance = depth + 1;
                    int endLink = current.FirstLink + current.LinkCount;
                    for (int linkIndex = current.FirstLink;
                         linkIndex < endLink;
                         linkIndex++)
                    {
                        int neighbourIndex =
                            topology.Links[linkIndex].TargetZoneIndex;
                        if (distance[neighbourIndex] < 0)
                        {
                            distance[neighbourIndex] = nextDistance;
                            previousZone[neighbourIndex] = currentIndex;
                            nextFrontier.Add(neighbourIndex);
                            if (requestedSource[neighbourIndex] != 0)
                            {
                                remainingSources--;
                            }
                            continue;
                        }

                        if (distance[neighbourIndex] != nextDistance)
                        {
                            continue;
                        }

                        int oldPreviousIndex = previousZone[neighbourIndex];
                        float2 neighbourCenter =
                            topology.Zones[neighbourIndex].Center;
                        float2 candidateDelta = current.Center -
                            neighbourCenter;
                        float2 oldDelta =
                            topology.Zones[oldPreviousIndex].Center -
                            neighbourCenter;
                        float candidateLength = candidateDelta.y *
                            candidateDelta.y + candidateDelta.x *
                            candidateDelta.x;
                        float oldLength = oldDelta.y * oldDelta.y +
                            oldDelta.x * oldDelta.x;
                        if (candidateLength < oldLength)
                        {
                            previousZone[neighbourIndex] = currentIndex;
                        }
                    }

                    visited[currentIndex] = 1;
                    visitedZoneCount++;
                    if (remainingSources > 0)
                    {
                        continueWave = true;
                    }
                }

                if (!continueWave) break;
                (frontier, nextFrontier) = (nextFrontier, frontier);
                depth++;
            }

            preparedTargetZone = targetZoneIndex;
            preparedZoneCount = zoneCount;
            return Result(
                C3NavigationTopologyPathStatus.Found,
                visitedZoneCount);
        }
        public C3NavigationTopologyPathResult FindPath(
            in C3NavigationTopologySnapshot topology,
            int sourceZoneIndex,
            int targetZoneIndex,
            NativeList<int> zonePath)
        {
            using var findPathScope = FindPathMarker.Auto();
            preparedTargetZone = -1;
            preparedZoneCount = 0;
            int zoneCount = topology.Zones.Length;
            if (!IsCreated || Capacity < zoneCount)
            {
                throw new InvalidOperationException(
                    "The topology search workspace is too small for the map");
            }

            if (!zonePath.IsCreated)
            {
                throw new ArgumentException(
                    "The output path must be created before searching",
                    nameof(zonePath));
            }

            zonePath.Clear();
            if ((uint)sourceZoneIndex >= (uint)zoneCount)
            {
                return Result(
                    C3NavigationTopologyPathStatus.SourceZoneUnavailable);
            }

            if ((uint)targetZoneIndex >= (uint)zoneCount)
            {
                return Result(
                    C3NavigationTopologyPathStatus.TargetZoneUnavailable);
            }

            if (sourceZoneIndex == targetZoneIndex)
            {
                zonePath.Add(sourceZoneIndex);
                return Result(
                    C3NavigationTopologyPathStatus.SameZone,
                    hopCount: 0);
            }

            for (int index = 0; index < zoneCount; index++)
            {
                distance[index] = -1;
                previousZone[index] = -1;
                visited[index] = 0;
            }

            // The original's graph wave starts at the destination and records
            // predecessors that point from the source back toward it.
            // Each depth expands its zones in index order, as the original's
            // scan of every zone per depth does, at the cost of the zones it
            // reaches (as BuildReverseWave).
            distance[targetZoneIndex] = 0;
            int remainingTargets = 1;
            int depth = 0;
            int visitedZoneCount = 0;
            frontier.Clear();
            frontier.Add(targetZoneIndex);
            bool continueWave = true;
            while (continueWave)
            {
                continueWave = false;
                frontier.Sort();
                nextFrontier.Clear();
                foreach (int currentIndex in frontier)
                {
                    C3NavigationTopologyZone current =
                        topology.Zones[currentIndex];
                    int nextDistance = depth + 1;
                    int endLink = current.FirstLink + current.LinkCount;
                    for (int linkIndex = current.FirstLink;
                         linkIndex < endLink;
                         linkIndex++)
                    {
                        int neighbourIndex =
                            topology.Links[linkIndex].TargetZoneIndex;
                        if (distance[neighbourIndex] < 0)
                        {
                            distance[neighbourIndex] = nextDistance;
                            previousZone[neighbourIndex] = currentIndex;
                            nextFrontier.Add(neighbourIndex);
                            if (neighbourIndex == sourceZoneIndex)
                            {
                                remainingTargets--;
                            }
                        }
                        else if (distance[neighbourIndex] == nextDistance)
                        {
                            int oldPreviousIndex =
                                previousZone[neighbourIndex];
                            float2 neighbourCenter =
                                topology.Zones[neighbourIndex].Center;
                            float2 candidateDelta =
                                current.Center - neighbourCenter;
                            float2 oldDelta =
                                topology.Zones[oldPreviousIndex].Center -
                                neighbourCenter;
                            float candidateLength =
                                candidateDelta.y * candidateDelta.y +
                                candidateDelta.x * candidateDelta.x;
                            float oldLength =
                                oldDelta.y * oldDelta.y +
                                oldDelta.x * oldDelta.x;
                            if (candidateLength < oldLength)
                            {
                                previousZone[neighbourIndex] = currentIndex;
                            }
                        }
                    }

                    visited[currentIndex] = 1;
                    visitedZoneCount++;
                    if (remainingTargets > 0)
                    {
                        continueWave = true;
                    }
                }

                (frontier, nextFrontier) = (nextFrontier, frontier);
                depth++;
            }

            if (distance[sourceZoneIndex] < 0)
            {
                return Result(
                    C3NavigationTopologyPathStatus.Unreachable,
                    visitedZoneCount);
            }

            int hopCount = distance[sourceZoneIndex];
            int zoneIndex = sourceZoneIndex;
            for (int index = 0; index <= hopCount; index++)
            {
                zonePath.Add(zoneIndex);
                zoneIndex = previousZone[zoneIndex];
            }

            return Result(
                C3NavigationTopologyPathStatus.Found,
                visitedZoneCount,
                hopCount);
        }

        public void Dispose()
        {
            if (distance.IsCreated)
            {
                distance.Dispose();
            }

            if (previousZone.IsCreated)
            {
                previousZone.Dispose();
            }

            if (visited.IsCreated)
            {
                visited.Dispose();
            }

            if (requestedSource.IsCreated)
            {
                requestedSource.Dispose();
            }

            if (frontier.IsCreated)
            {
                frontier.Dispose();
                nextFrontier.Dispose();
            }

            this = default;
        }

        private static C3NavigationTopologyPathResult Result(
            C3NavigationTopologyPathStatus status,
            int visitedZoneCount = 0,
            int hopCount = 0)
        {
            return new C3NavigationTopologyPathResult(
                status,
                visitedZoneCount,
                hopCount);
        }
    }
}
