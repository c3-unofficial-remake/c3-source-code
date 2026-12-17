// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace C3Navigation
{
    // Flat, profile-specific mip pyramids. A value is the number of blocked
    // leaves in a node, so non-zero nodes are conservatively blocked.
    internal struct C3NavigationCollisionPyramid : System.IDisposable
    {
        private NativeArray<int> land;
        private NativeArray<int> topology;
        private NativeArray<int> water;
        private NativeArray<int> offsets;
        private NativeArray<int> widths;
        private NativeArray<int> heights;
        private int width;
        private int height;

        internal C3NavigationCollisionPyramid(
            ref C3NavigationMapBlob map,
            Allocator allocator)
        {
            width = map.Width;
            height = map.Height;
            int levelCount = 1;
            int nodeCount = 0;
            int levelWidth = width;
            int levelHeight = height;
            while (true)
            {
                nodeCount = checked(nodeCount + levelWidth * levelHeight);
                if (levelWidth == 1 && levelHeight == 1)
                {
                    break;
                }
                levelCount++;
                levelWidth = math.max(1, (levelWidth + 1) / 2);
                levelHeight = math.max(1, (levelHeight + 1) / 2);
            }

            land = new NativeArray<int>(nodeCount, allocator);
            topology = new NativeArray<int>(nodeCount, allocator);
            water = new NativeArray<int>(nodeCount, allocator);
            offsets = new NativeArray<int>(levelCount, allocator);
            widths = new NativeArray<int>(levelCount, allocator);
            heights = new NativeArray<int>(levelCount, allocator);
            levelWidth = width;
            levelHeight = height;
            int offset = 0;
            for (int level = 0; level < levelCount; level++)
            {
                offsets[level] = offset;
                widths[level] = levelWidth;
                heights[level] = levelHeight;
                offset += levelWidth * levelHeight;
                levelWidth = math.max(1, (levelWidth + 1) / 2);
                levelHeight = math.max(1, (levelHeight + 1) / 2);
            }

            for (int row = 0; row < height; row++)
            {
                for (int column = 0; column < width; column++)
                {
                    int cell = row * width + column;
                    SetLeaf(
                        cell,
                        map.Tags[cell],
                        0,
                        true);
                }
            }
            for (int level = 1; level < levelCount; level++)
            {
                BuildLevel(land, level);
                BuildLevel(topology, level);
                BuildLevel(water, level);
            }
        }

        internal bool IsCreated => land.IsCreated;

        internal C3NavigationCollisionPyramid Snapshot => this;

        internal unsafe bool IsTopologyRectangleClear(int2 minimum, int2 maximum)
        {
            if (!topology.IsCreated || math.any(minimum < 0) ||
                maximum.x >= width || maximum.y >= height) return false;
            int* cells = (int*)topology.GetUnsafeReadOnlyPtr();
            for (int row = minimum.y; row <= maximum.y; row++)
            for (int column = minimum.x; column <= maximum.x; column++)
                if (cells[row * width + column] != 0) return false;
            return true;
        }

        internal bool IsBlocked(
            C3NavigationTraversalProfile profile,
            int level,
            int column,
            int row)
        {
            return !IsCreated || (uint)level >= (uint)offsets.Length ||
                (uint)column >= (uint)widths[level] ||
                (uint)row >= (uint)heights[level] ||
                Values(profile)[offsets[level] +
                    row * widths[level] + column] > 0;
        }

        internal bool IsFullyBlocked(
            C3NavigationTraversalProfile profile,
            int level,
            int column,
            int row)
        {
            if (!IsCreated || (uint)level >= (uint)offsets.Length ||
                (uint)column >= (uint)widths[level] ||
                (uint)row >= (uint)heights[level])
            {
                return true;
            }

            return Values(profile)[offsets[level] +
                row * widths[level] + column] == 1 << (level * 2);
        }

        internal int LevelCount => offsets.IsCreated ? offsets.Length : 0;
        internal void UpdateCell(
            int cell,
            int staticTag,
            int dynamicTag,
            bool equalOwnersMatch)
        {
            if (!IsCreated || (uint)cell >= (uint)(width * height))
            {
                return;
            }

            SetLeaf(cell, staticTag, dynamicTag, equalOwnersMatch);
            int column = cell % width;
            int row = cell / width;
            for (int level = 1; level < offsets.Length; level++)
            {
                int parentColumn = column / 2;
                int parentRow = row / 2;
                RebuildNode(land, level, parentColumn, parentRow);
                RebuildNode(topology, level, parentColumn, parentRow);
                RebuildNode(water, level, parentColumn, parentRow);
                column = parentColumn;
                row = parentRow;
            }
        }

        private void SetLeaf(
            int cell,
            int staticTag,
            int dynamicTag,
            bool equalOwnersMatch)
        {
            int blockedLand = 1;
            if (C3NavigationTraversalProfiles.Land
                .CanEnterTag(math.max(staticTag, dynamicTag)))
            {
                blockedLand = 0;
            }
            int blockedTopology = 1;
            if (C3NavigationTraversalProfiles.CanEnterTopology(
                    staticTag,
                    dynamicTag))
            {
                blockedTopology = 0;
            }
            C3NavigationTraversalProfile waterProfile =
                C3NavigationTraversalProfiles.Water;
            int blockedWater = 1;
            if (equalOwnersMatch && waterProfile.CanEnterTag(staticTag))
            {
                blockedWater = 0;
            }
            land[cell] = blockedLand;
            topology[cell] = blockedTopology;
            water[cell] = blockedWater;
        }

        private void BuildLevel(NativeArray<int> values, int level)
        {
            int levelWidth = widths[level];
            int levelHeight = heights[level];
            for (int row = 0; row < levelHeight; row++)
            {
                for (int column = 0; column < levelWidth; column++)
                {
                    RebuildNode(values, level, column, row);
                }
            }
        }

        private void RebuildNode(
            NativeArray<int> values,
            int level,
            int column,
            int row)
        {
            int childWidth = widths[level - 1];
            int childHeight = heights[level - 1];
            int count = 0;
            for (int childRow = row * 2;
                 childRow < math.min(childHeight, row * 2 + 2);
                 childRow++)
            {
                for (int childColumn = column * 2;
                     childColumn < math.min(childWidth, column * 2 + 2);
                     childColumn++)
                {
                    count += values[offsets[level - 1] +
                        childRow * childWidth + childColumn];
                }
            }
            values[offsets[level] + row * widths[level] + column] = count;
        }

        private NativeArray<int> Values(C3NavigationTraversalProfile profile)
        {
            if (profile.Rule == C3NavigationPriorityRule.Equal)
            {
                return water;
            }
            return profile.Priority ==
                C3NavigationTraversalProfiles.TopologyBuild.Priority
                ? topology
                : land;
        }

        public void Dispose()
        {
            if (land.IsCreated) land.Dispose();
            if (topology.IsCreated) topology.Dispose();
            if (water.IsCreated) water.Dispose();
            if (offsets.IsCreated) offsets.Dispose();
            if (widths.IsCreated) widths.Dispose();
            if (heights.IsCreated) heights.Dispose();
            this = default;
        }
    }
}
