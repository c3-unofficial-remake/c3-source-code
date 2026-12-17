// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;

namespace C3Navigation
{
    public enum C3NavigationTopologySpineStatus : byte
    {
        Found,
        Unreachable
    }

    public readonly struct C3NavigationTopologySpineKey :
        IEquatable<C3NavigationTopologySpineKey>
    {
        public C3NavigationTopologySpineKey(
            int sourceZoneIndex,
            int targetZoneIndex)
        {
            SourceZoneIndex = sourceZoneIndex;
            TargetZoneIndex = targetZoneIndex;
        }

        public int SourceZoneIndex { get; }

        public int TargetZoneIndex { get; }

        public bool Equals(C3NavigationTopologySpineKey other)
        {
            return SourceZoneIndex == other.SourceZoneIndex &
                TargetZoneIndex == other.TargetZoneIndex;
        }

        public override int GetHashCode()
        {
            return (SourceZoneIndex * 397) ^ TargetZoneIndex;
        }
    }

    public struct C3NavigationTopologySpineBuildSet : IDisposable
    {
        public const int MaximumPoints = 32768;

        private NativeList<C3NavigationTopologySpineBuildHeader> builds;
        private NativeList<C3NavigationTopologyTrackPoint> points;

        public C3NavigationTopologySpineBuildSet(
            int buildCapacity,
            int pointCapacity,
            Allocator allocator)
        {
            builds = new NativeList<C3NavigationTopologySpineBuildHeader>(
                buildCapacity,
                allocator);
            points = new NativeList<C3NavigationTopologyTrackPoint>(
                pointCapacity,
                allocator);
        }

        public int Count => builds.Length;

        public void AddFound(
            C3NavigationTopologySpineKey key,
            NativeArray<C3NavigationTopologyTrackPoint> source,
            int repairedSegmentCount)
        {
            int pointStart = points.Length;
            points.AddRange(source);
            builds.Add(new C3NavigationTopologySpineBuildHeader(
                key,
                C3NavigationTopologySpineStatus.Found,
                pointStart,
                source.Length,
                repairedSegmentCount));
        }

        public void Dispose()
        {
            builds.Dispose();
            points.Dispose();
        }

        private readonly struct C3NavigationTopologySpineBuildHeader
        {
            public C3NavigationTopologySpineBuildHeader(
                C3NavigationTopologySpineKey key,
                C3NavigationTopologySpineStatus status,
                int pointStart,
                int pointCount,
                int repairedSegmentCount)
            {
                Key = key;
                Status = status;
                PointStart = pointStart;
                PointCount = pointCount;
                RepairedSegmentCount = repairedSegmentCount;
            }

            public C3NavigationTopologySpineKey Key { get; }

            public C3NavigationTopologySpineStatus Status { get; }

            public int PointStart { get; }

            public int PointCount { get; }

            public int RepairedSegmentCount { get; }
        }
    }

}
