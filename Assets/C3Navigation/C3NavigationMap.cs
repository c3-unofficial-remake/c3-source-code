// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Navigation
{
    public enum C3NavigationPriorityRule : byte
    {
        Greater,
        Equal
    }

    public readonly struct C3NavigationTraversalProfile
    {
        public C3NavigationTraversalProfile(
            int priority,
            C3NavigationPriorityRule rule)
        {
            Priority = priority;
            Rule = rule;
        }

        public int Priority { get; }

        public C3NavigationPriorityRule Rule { get; }

        public bool CanEnterTag(int tag)
        {
            if (tag == 1)
            {
                return true;
            }

            return Rule == C3NavigationPriorityRule.Greater
                ? Priority > tag
                : Priority == tag;
        }
    }

    public static class C3NavigationTraversalProfiles
    {
        public const int TopologyObstaclePriority = 80;
        // The navigation map keeps a vanilla map's collision tags as its own
        // encoding; the gameplay data's vanilla map tags must agree
        // (C3GameplayCatalogBuilder.VanillaMapTags). Open water is the only
        // tag a ship enters.
        public const int WaterTag = 87;
        public const int LandBorderTag = 109;
        public const int WaterBorderTag = 110;

        internal static bool CanEnterTopology(
            int staticTag,
            int obstaclePriority)
        {
            return TopologyBuild.CanEnterTag(staticTag) &&
                obstaclePriority < TopologyObstaclePriority;
        }

        public static C3NavigationTraversalProfile Land => new(
            70,
            C3NavigationPriorityRule.Greater);

        public static C3NavigationTraversalProfile TopologyBuild => new(
            90,
            C3NavigationPriorityRule.Greater);

        public static C3NavigationTraversalProfile Water => new(
            WaterTag,
            C3NavigationPriorityRule.Equal);
    }

    public readonly struct C3NavigationCell : IEquatable<C3NavigationCell>
    {
        internal C3NavigationCell(int column, int row)
        {
            Column = column;
            Row = row;
        }

        public int Column { get; }

        public int Row { get; }

        public bool Equals(C3NavigationCell other)
        {
            return Column == other.Column && Row == other.Row;
        }

        public override bool Equals(object obj)
        {
            return obj is C3NavigationCell other && Equals(other);
        }

        public override int GetHashCode()
        {
            return (Column * 397) ^ Row;
        }

        public static bool operator ==(
            C3NavigationCell left,
            C3NavigationCell right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(
            C3NavigationCell left,
            C3NavigationCell right)
        {
            return !left.Equals(right);
        }

        public override string ToString()
        {
            return $"({Column}, {Row})";
        }
    }

    public struct C3NavigationMapBlob
    {
        public int Width;
        public int Height;
        public float CellSize;
        public C3NavigationGridRowDirection RowDirection;
        public BlobArray<int> Tags;
        // How a bridge's walkway rises over its cells (C3Bridge.Stand).
        public C3World.C3BridgeWalkway Bridge;
    }

    public struct C3NavigationMap : IComponentData
    {
        public BlobAssetReference<C3NavigationMapBlob> Blob;
    }

    public static class C3NavigationMapQueries
    {
        public static bool TryWorldToCell(
            ref C3NavigationMapBlob map,
            float3 worldPosition,
            out C3NavigationCell cell)
        {
            cell = default;
            if (!TryWorldToCell(
                    map.Width,
                    map.Height,
                    map.CellSize,
                    map.RowDirection,
                    worldPosition,
                    out int2 coordinates))
            {
                return false;
            }

            cell = new C3NavigationCell(coordinates.x, coordinates.y);
            return true;
        }

        internal static bool TryWorldToCell(
            int width,
            int height,
            float cellSize,
            C3NavigationGridRowDirection rowDirection,
            float3 worldPosition,
            out int2 cell)
        {
            cell = default;
            if (!math.all(math.isfinite(worldPosition)))
            {
                return false;
            }

            float halfWidth = width * cellSize * 0.5f;
            float halfHeight = height * cellSize * 0.5f;
            int column = (int)math.floor(
                (worldPosition.x + halfWidth) / cellSize);
            int row = rowDirection == C3NavigationGridRowDirection.NegativeZ
                ? (int)math.floor((halfHeight - worldPosition.z) / cellSize)
                : (int)math.floor((worldPosition.z + halfHeight) / cellSize);
            if ((uint)column >= (uint)width || (uint)row >= (uint)height)
            {
                return false;
            }

            cell = new int2(column, row);
            return true;
        }

        // A cell by its row-major index.
        public static float3 CellToWorld(ref C3NavigationMapBlob map, int cellIndex) =>
            CellToWorld(ref map, new C3NavigationCell(cellIndex % map.Width, cellIndex / map.Width));

        public static float3 CellToWorld(
            ref C3NavigationMapBlob map,
            C3NavigationCell cell,
            float worldY = 0f)
        {
            float halfWidth = map.Width * map.CellSize * 0.5f;
            float halfHeight = map.Height * map.CellSize * 0.5f;
            float worldX = (cell.Column + 0.5f) * map.CellSize - halfWidth;
            float rowOffset = (cell.Row + 0.5f) * map.CellSize;
            float worldZ;
            if (map.RowDirection == C3NavigationGridRowDirection.NegativeZ)
            {
                worldZ = halfHeight - rowOffset;
            }
            else
            {
                worldZ = rowOffset - halfHeight;
            }
            return new float3(worldX, worldY, worldZ);
        }

        public static int GetTag(
            ref C3NavigationMapBlob map,
            C3NavigationCell cell)
        {
            return map.Tags[cell.Row * map.Width + cell.Column];
        }

        public static int GetTag(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationCell cell)
        {
            int index = cell.Row * map.Width + cell.Column;
            return dynamicTags.Resolve(index, map.Tags[index]);
        }

        public static bool IsBlocked(
            ref C3NavigationMapBlob map,
            C3NavigationCell cell)
        {
            return IsBlocked(
                ref map,
                cell,
                C3NavigationTraversalProfiles.Land);
        }

        public static bool IsBlocked(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationCell cell)
        {
            return IsBlocked(
                ref map,
                dynamicTags,
                cell,
                C3NavigationTraversalProfiles.Land);
        }

        public static bool IsBlocked(
            ref C3NavigationMapBlob map,
            C3NavigationCell cell,
            C3NavigationTraversalProfile profile)
        {
            return !profile.CanEnterTag(
                map.Tags[cell.Row * map.Width + cell.Column]);
        }

        public static bool IsBlocked(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationCell cell,
            C3NavigationTraversalProfile profile)
        {
            int cellIndex = cell.Row * map.Width + cell.Column;
            return !dynamicTags.CanEnter(
                cellIndex,
                map.Tags[cellIndex],
                profile);
        }

        // The part of a displacement a body can take from start: all of it,
        // else the passable prefix or a slide along one grid axis, whichever
        // goes farther. Default dynamic tags hold it to the static map.
        public static float2 ClampPush(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags,
            float2 start, float2 displacement, C3NavigationTraversalProfile traversal)
        {
            if (math.lengthsq(displacement) <= 1e-10f) return default;
            if (CanPush(ref map, dynamicTags, start, start + displacement, traversal)) return displacement;
            // Keep the passable prefix and try sliding along each grid axis.
            // Every accepted step still traces its crossed cells.
            float low = 0, high = 1;
            for (int iteration = 0; iteration < 10; iteration++)
            {
                float middle = (low + high) * .5f;
                if (CanPush(ref map, dynamicTags, start, start + displacement * middle, traversal)) low = middle;
                else high = middle;
            }
            float2 best = displacement * low;
            float score = math.dot(best, displacement);
            for (int axis = 0; axis < 2; axis++)
            {
                float2 slide = axis == 0 ? new float2(displacement.x, 0) : new float2(0, displacement.y);
                if (math.dot(slide, displacement) > score &&
                    CanPush(ref map, dynamicTags, start, start + slide, traversal))
                {
                    best = slide;
                    score = math.dot(slide, displacement);
                }
            }
            if (score < math.lengthsq(displacement) * 0.5f &&
                TryPassCorner(ref map, dynamicTags, start, displacement, traversal, out float2 pass) &&
                math.dot(pass, displacement) > score)
            {
                return pass;
            }
            return best;
        }

        // The original moves first and pushes the body out of collisions
        // after, so it slips through a corner where two blocked cells touch
        // diagonally, as its path search allows. Held to the cells, the body
        // stops on that corner: walk it to the corner and just past it.
        private static bool TryPassCorner(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags,
            float2 start, float2 displacement, C3NavigationTraversalProfile traversal, out float2 pass)
        {
            pass = default;
            float2 sign = math.sign(displacement);
            if (sign.x == 0f || sign.y == 0f ||
                !TryWorldToCell(ref map, new float3(start.x, 0f, start.y), out var startCell))
                return false;
            float half = map.CellSize * 0.5f;
            float2 corner = CellToWorld(ref map, startCell).xz + sign * half;
            float2 toCorner = corner - start;
            float length = math.length(displacement);
            float cornerDistance = math.length(toCorner);
            if (cornerDistance > CornerClearance &&
                math.dot(toCorner / cornerDistance, displacement / length) < CornerConeCosine)
                return false;
            float quarter = half * 0.5f;
            if (!IsBlockedAt(ref map, dynamicTags, corner + new float2(sign.x, -sign.y) * quarter, traversal) ||
                !IsBlockedAt(ref map, dynamicTags, corner + new float2(-sign.x, sign.y) * quarter, traversal) ||
                IsBlockedAt(ref map, dynamicTags, corner + sign * quarter, traversal))
                return false;
            pass = cornerDistance > length
                ? toCorner * (length / cornerDistance)
                // Capped at half a cell, the overshoot stays inside the open
                // diagonal cell however long the step.
                : toCorner + math.normalize(sign) *
                    math.clamp(length - cornerDistance, CornerClearance, half);
            return true;
        }

        private const float CornerClearance = 0.01f;
        private const float CornerConeCosine = 0.7f;

        private static bool IsBlockedAt(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags,
            float2 position, C3NavigationTraversalProfile traversal) =>
            !TryWorldToCell(ref map, new float3(position.x, 0f, position.y), out var cell) ||
            IsBlocked(ref map, dynamicTags, cell, traversal);

        public static bool CanPush(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 start,
            float2 target,
            C3NavigationTraversalProfile traversal)
        {
            if (!TryWorldToCell(ref map, new float3(target.x, 0f, target.y), out var targetCell) ||
                IsBlocked(ref map, dynamicTags, targetCell, traversal) ||
                !TryWorldToCell(ref map, new float3(start.x, 0f, start.y), out var startCell))
                return false;
            return startCell.Equals(targetCell) || C3NavigationLineTrace.HasClearLine(
                ref map, dynamicTags, start, target, traversal);
        }

        public static bool IsValidCell(
            ref C3NavigationMapBlob map,
            int column,
            int row)
        {
            return (uint)column < (uint)map.Width &&
                (uint)row < (uint)map.Height;
        }
    }

    public static class C3NavigationMapBuilder
    {
        public static C3NavigationMapInstance Build(
            World world,
            C3NavigationGrid grid)
        {
            return Build(
                world,
                grid,
                initialObstacles: null);
        }

        internal static C3NavigationMapInstance Build(
            World world,
            C3NavigationGrid grid,
            IReadOnlyList<C3NavigationObstacleBootstrapOwner>
                ? initialObstacles)
        {
            if (world == null || !world.IsCreated)
            {
                throw new ArgumentException(
                    "The target DOTS world is not created.",
                    nameof(world));
            }

            int[] collisionInterfacePriorities =
                C3NavigationObstacleRasterizer.BuildPriorityMap(
                    grid,
                    initialObstacles);
            C3NavigationTopologyBuilder.BuildResult topology =
                C3NavigationTopologyBuilder.Build(
                    grid,
                    collisionInterfacePriorities);
            return BuildInWorld(
                grid,
                world,
                topology);
        }

        internal static async ValueTask<C3NavigationMapInstance> BuildAsync(
            World world,
            C3NavigationGrid grid,
            IReadOnlyList<C3NavigationObstacleBootstrapOwner>
                ? initialObstacles,
            CancellationToken cancellationToken)
        {
            if (world == null || !world.IsCreated)
            {
                throw new ArgumentException(
                    "The target DOTS world is not created.",
                    nameof(world));
            }

            C3NavigationTopologyBuilder.BuildResult topology =
                await Task.Run(
                    () =>
                    {
                        int[] priorities = C3NavigationObstacleRasterizer
                            .BuildPriorityMap(grid, initialObstacles);
                        return C3NavigationTopologyBuilder.Build(
                            grid,
                            priorities);
                    },
                    cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return BuildInWorld(
                grid,
                world,
                topology);
        }

        internal static C3NavigationMapInstance BuildPrepared(
            World world,
            C3NavigationGrid grid,
            C3NavigationTopologyBuilder.BuildResult topology)
        {
            return BuildInWorld(
                grid,
                world,
                topology);
        }

        private static C3NavigationMapInstance BuildInWorld(
            C3NavigationGrid grid,
            World world,
            C3NavigationTopologyBuilder.BuildResult topology)
        {
            EntityManager entityManager = world.EntityManager;
            using EntityQuery query = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>());
            if (!query.IsEmptyIgnoreFilter)
            {
                throw new InvalidOperationException(
                    "The DOTS world already contains an active navigation map");
            }

            using BlobBuilder builder = new(Allocator.Temp);
            ref C3NavigationMapBlob root =
                ref builder.ConstructRoot<C3NavigationMapBlob>();
            root.Width = grid.Width;
            root.Height = grid.Height;
            root.CellSize = grid.CellSize;
            root.RowDirection = grid.RowDirection;
            root.Bridge = grid.Bridge;
            BlobBuilderArray<int> tags = builder.Allocate(
                ref root.Tags,
                checked(grid.Width * grid.Height));
            for (int row = 0; row < grid.Height; row++)
            {
                int rowOffset = row * grid.Width;
                for (int column = 0; column < grid.Width; column++)
                {
                    int cellIndex = rowOffset + column;
                    tags[cellIndex] = grid.GetTag(column, row);
                }
            }

            BlobAssetReference<C3NavigationMapBlob> blob =
                builder.CreateBlobAssetReference<C3NavigationMapBlob>(
                    Allocator.Persistent);
            Entity entity = entityManager.CreateEntity(
                typeof(C3NavigationMap));
            C3NavigationTopologyRuntime runtimeTopology =
                new(topology, grid);
            runtimeTopology.ResetRevision();
            entityManager.AddComponentData(entity, runtimeTopology);
            entityManager.SetComponentData(entity, new C3NavigationMap
            {
                Blob = blob
            });
            entityManager.SetName(entity, "C3 Navigation Map");
            return new C3NavigationMapInstance(
                world,
                entity);
        }

    }

    public sealed class C3NavigationMapInstance
    {
        private World? world;
        private Entity entity;

        internal C3NavigationMapInstance(
            World world,
            Entity entity)
        {
            this.world = world;
            this.entity = entity;
        }

        public void Destroy()
        {
            if (world != null && world.IsCreated &&
                entity != Entity.Null && world.EntityManager.Exists(entity))
            {
                if (world.EntityManager.HasComponent<
                        C3NavigationTopologyRuntime>(entity))
                {
                    C3NavigationTopologyRuntime topology = world.EntityManager
                        .GetComponentData<C3NavigationTopologyRuntime>(entity);
                    topology.StopPathBatch();
                    topology.Dispose();
                }

                C3NavigationMap navigationMap = world.EntityManager
                    .GetComponentData<C3NavigationMap>(entity);
                if (navigationMap.Blob.IsCreated)
                {
                    navigationMap.Blob.Dispose();
                }
                world.EntityManager.DestroyEntity(entity);
            }

            world = null;
            entity = Entity.Null;
        }
    }
}
