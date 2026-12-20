// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

using TopologyUpdateBounds = C3Navigation.C3NavigationTopologyBuilder.CellBounds;

namespace C3Navigation
{
    internal readonly struct C3NavigationObstacleBootstrapOwner
    {
        internal C3NavigationObstacleBootstrapOwner(
            ulong stableOrder,
            float3 position,
            int priority,
            IReadOnlyList<int2> cellOffsets)
        {
            if (stableOrder == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stableOrder));
            }

            if (!math.all(math.isfinite(position)))
            {
                throw new ArgumentException(
                    "The obstacle position is invalid.",
                    nameof(position));
            }

            if (priority <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(priority));
            }

            StableOrder = stableOrder;
            Position = position;
            Priority = priority;
            CellOffsets = cellOffsets;
        }

        internal ulong StableOrder { get; }

        internal float3 Position { get; }

        internal int Priority { get; }

        internal IReadOnlyList<int2> CellOffsets { get; }
    }

    public struct C3NavigationObstacle : IComponentData
    {
        public int Priority;
        public ulong StableOrder;
    }

    public struct C3NavigationObstacleOwnerIdentity : IComponentData
    {
        public ulong StableId;
        public byte CanOwnObstacle;
    }

    public struct C3NavigationObstacleDirty : IComponentData,
        IEnableableComponent
    {
    }

    // Explicit server-to-client replication status for the obstacle footprint.
    // Enablement means that the current obstacle state must be emitted by the
    // next replication pass; it is not inferred from a previous snapshot.
    public struct C3NavigationObstacleReplication : IComponentData,
        IEnableableComponent
    {
    }

    public struct C3NavigationObstacleRasterAnchor : IComponentData
    {
        public int2 Cell;
        public byte IsValid;
    }

    [InternalBufferCapacity(32)]
    public struct C3NavigationObstacleCell : IBufferElementData
    {
        public int2 Offset;
    }

    internal enum C3NavigationObstacleCommandResult : byte
    {
        Queued,
        InvalidEntity,
        InvalidPriority,
        InvalidStableOrder,
        EmptyFootprint,
        AlreadyPresent,
        NotPresent,
    }

    internal static class C3NavigationObstacleCommands
    {
        public static C3NavigationObstacleCommandResult Stamp(
            EntityManager entityManager,
            Entity entity,
            int priority,
            IReadOnlyList<int2> cellOffsets,
            ulong stableOrder)
        {
            if (!entityManager.Exists(entity) ||
                !entityManager.HasComponent<LocalTransform>(entity))
            {
                return C3NavigationObstacleCommandResult.InvalidEntity;
            }

            if (priority <= 0)
            {
                return C3NavigationObstacleCommandResult.InvalidPriority;
            }

            if (stableOrder == 0)
            {
                return C3NavigationObstacleCommandResult.InvalidStableOrder;
            }

            if (cellOffsets == null || cellOffsets.Count == 0)
            {
                return C3NavigationObstacleCommandResult.EmptyFootprint;
            }

            if (entityManager.HasComponent<C3NavigationObstacle>(entity) ||
                entityManager.HasComponent<C3NavigationObstacleApplied>(entity))
            {
                return C3NavigationObstacleCommandResult.AlreadyPresent;
            }

            entityManager.AddComponentData(entity, new C3NavigationObstacle
            {
                Priority = priority,
                StableOrder = stableOrder
            });
            entityManager.AddComponent<C3NavigationObstacleReplication>(entity);
            entityManager.SetComponentEnabled<C3NavigationObstacleReplication>(
                entity,
                true);
            entityManager.AddComponent<C3NavigationObstacleDirty>(entity);
            entityManager.SetComponentEnabled<C3NavigationObstacleDirty>(
                entity,
                false);
            entityManager.AddComponent<C3NavigationObstacleRasterAnchor>(
                entity);
            DynamicBuffer<C3NavigationObstacleCell> footprint =
                entityManager.AddBuffer<C3NavigationObstacleCell>(entity);
            for (int index = 0; index < cellOffsets.Count; index++)
            {
                footprint.Add(new C3NavigationObstacleCell
                {
                    Offset = cellOffsets[index]
                });
            }

            return C3NavigationObstacleCommandResult.Queued;
        }

        public static C3NavigationObstacleCommandResult Update(
            EntityManager entityManager,
            Entity entity,
            int priority,
            IReadOnlyList<int2> cellOffsets)
        {
            if (!entityManager.Exists(entity) ||
                !entityManager.HasComponent<LocalTransform>(entity))
            {
                return C3NavigationObstacleCommandResult.InvalidEntity;
            }

            if (priority <= 0)
            {
                return C3NavigationObstacleCommandResult.InvalidPriority;
            }

            if (cellOffsets == null || cellOffsets.Count == 0)
            {
                return C3NavigationObstacleCommandResult.EmptyFootprint;
            }

            if (!entityManager.HasComponent<C3NavigationObstacle>(entity) ||
                !entityManager.HasBuffer<C3NavigationObstacleCell>(entity))
            {
                return C3NavigationObstacleCommandResult.NotPresent;
            }

            C3NavigationObstacle obstacle = entityManager.GetComponentData<
                C3NavigationObstacle>(entity);
            obstacle.Priority = priority;
            entityManager.SetComponentData(entity, obstacle);
            DynamicBuffer<C3NavigationObstacleCell> footprint =
                entityManager.GetBuffer<C3NavigationObstacleCell>(entity);
            footprint.Clear();
            for (int index = 0; index < cellOffsets.Count; index++)
            {
                footprint.Add(new C3NavigationObstacleCell
                {
                    Offset = cellOffsets[index]
                });
            }

            MarkDirty(entityManager, entity);
            MarkReplication(entityManager, entity);
            return C3NavigationObstacleCommandResult.Queued;
        }

        internal static void MarkDirty(
            EntityManager entityManager,
            Entity entity)
        {
            entityManager.SetComponentEnabled<C3NavigationObstacleDirty>(
                entity,
                true);
        }

        internal static void MarkReplication(
            EntityManager entityManager,
            Entity entity,
            ulong tick = 0)
        {
            if (!entityManager.HasComponent<C3NavigationObstacleReplication>(
                    entity))
            {
                return;
            }

            entityManager.SetComponentEnabled<C3NavigationObstacleReplication>(
                entity,
                true);
        }

        public static C3NavigationObstacleCommandResult Remove(
            EntityManager entityManager,
            Entity entity)
        {
            if (!entityManager.Exists(entity))
            {
                return C3NavigationObstacleCommandResult.InvalidEntity;
            }

            if (!entityManager.HasComponent<C3NavigationObstacle>(entity))
            {
                return C3NavigationObstacleCommandResult.NotPresent;
            }

            entityManager.RemoveComponent<C3NavigationObstacle>(entity);
            entityManager.RemoveComponent<C3NavigationObstacleCell>(entity);
            entityManager.RemoveComponent<C3NavigationObstacleReplication>(
                entity);
            entityManager.RemoveComponent<C3NavigationObstacleDirty>(entity);
            entityManager.RemoveComponent<C3NavigationObstacleRasterAnchor>(
                entity);
            return C3NavigationObstacleCommandResult.Queued;
        }
    }

    internal readonly struct C3NavigationObstacleRasterizer
    {
        private readonly int width;
        private readonly int height;
        private readonly int2 anchor;

        private C3NavigationObstacleRasterizer(
            int width,
            int height,
            int2 anchor)
        {
            this.width = width;
            this.height = height;
            this.anchor = anchor;
        }

        internal static bool TryCreate(
            C3NavigationGrid grid,
            float3 worldPosition,
            out C3NavigationObstacleRasterizer rasterizer)
        {
            return TryCreate(
                grid.Width,
                grid.Height,
                grid.CellSize,
                grid.RowDirection,
                worldPosition,
                out rasterizer);
        }

        internal static bool TryCreate(
            ref C3NavigationMapBlob map,
            float3 worldPosition,
            out C3NavigationObstacleRasterizer rasterizer)
        {
            return TryCreate(
                map.Width,
                map.Height,
                map.CellSize,
                map.RowDirection,
                worldPosition,
                out rasterizer);
        }

        internal bool TryGetCell(int2 offset, out int cellIndex)
        {
            int2 cell = anchor + offset;
            if ((uint)cell.x >= (uint)width ||
                (uint)cell.y >= (uint)height)
            {
                cellIndex = -1;
                return false;
            }

            cellIndex = cell.y * width + cell.x;
            return true;
        }

        internal static int[] BuildPriorityMap(
            C3NavigationGrid grid,
            IReadOnlyList<C3NavigationObstacleBootstrapOwner>? owners)
        {
            int[] priorities = new int[checked(grid.Width * grid.Height)];
            if (owners == null)
            {
                return priorities;
            }

            for (int ownerIndex = 0;
                 ownerIndex < owners.Count;
                 ownerIndex++)
            {
                C3NavigationObstacleBootstrapOwner owner = owners[ownerIndex];
                if (!TryCreate(
                        grid,
                        owner.Position,
                        out C3NavigationObstacleRasterizer rasterizer))
                {
                    continue;
                }

                for (int offsetIndex = 0;
                     offsetIndex < owner.CellOffsets.Count;
                     offsetIndex++)
                {
                    if (rasterizer.TryGetCell(
                            owner.CellOffsets[offsetIndex],
                            out int cell))
                    {
                        priorities[cell] = math.max(
                            priorities[cell],
                            owner.Priority);
                    }
                }
            }

            return priorities;
        }

        private static bool TryCreate(
            int width,
            int height,
            float cellSize,
            C3NavigationGridRowDirection rowDirection,
            float3 worldPosition,
            out C3NavigationObstacleRasterizer rasterizer)
        {
            rasterizer = default;
            if (!C3NavigationMapQueries.TryWorldToCell(
                    width,
                    height,
                    cellSize,
                    rowDirection,
                    worldPosition,
                    out int2 anchor))
            {
                return false;
            }

            rasterizer = new C3NavigationObstacleRasterizer(
                width,
                height,
                anchor);
            return true;
        }
    }

    internal struct C3NavigationObstacleApplied : ICleanupComponentData
    {
    }

    public readonly struct C3NavigationDynamicTags
    {
        [ReadOnly] private readonly NativeArray<int> tags;
        [ReadOnly] private readonly NativeArray<int> waterMismatchCounts;

        internal C3NavigationDynamicTags(
            NativeArray<int> tags,
            NativeArray<int> waterMismatchCounts,
            C3NavigationCollisionPyramid pyramid,
            ulong revision,
            NativeArray<int> changedCells,
            int changedCellCount)
        {
            this.tags = tags;
            this.waterMismatchCounts = waterMismatchCounts;
            Pyramid = pyramid;
            Revision = revision;
            ChangedCells = changedCells;
            ChangedCellCount = changedCellCount;
        }

        public bool IsCreated => tags.IsCreated;

        // Each cell's dynamic tag, for a copy that leaves some out.
        public NativeArray<int>.ReadOnly Tags => tags.AsReadOnly();

        // The same water state over other tags, cell for cell: a copy that
        // leaves cells out. It has no coarse pyramid, which would still hold
        // them, so line traces test it cell by cell.
        public C3NavigationDynamicTags WithTags(NativeArray<int> other) =>
            new(other, waterMismatchCounts, default, Revision, default, 0);

        internal C3NavigationCollisionPyramid Pyramid { get; }

        internal ulong Revision { get; }

        internal NativeArray<int> ChangedCells { get; }

        internal int ChangedCellCount { get; }

        public int Resolve(int cellIndex, int staticTag)
        {
            return tags.IsCreated
                ? math.max(staticTag, tags[cellIndex])
                : staticTag;
        }

        public bool CanEnter(
            int cellIndex,
            int staticTag,
            C3NavigationTraversalProfile profile)
        {
            if (profile.Rule == C3NavigationPriorityRule.Equal)
            {
                return profile.CanEnterTag(staticTag) &&
                    (!waterMismatchCounts.IsCreated ||
                     waterMismatchCounts[cellIndex] == 0);
            }

            if (profile.Priority == C3NavigationTraversalProfiles.TopologyBuild.Priority)
            {
                return C3NavigationTraversalProfiles.CanEnterTopology(
                    staticTag, Resolve(cellIndex, 0));
            }

            return profile.CanEnterTag(Resolve(cellIndex, staticTag));
        }
    }

    public readonly struct C3NavigationObstacleSnapshot
    {
        internal C3NavigationObstacleSnapshot(
            C3NavigationDynamicTags dynamicTags,
            ulong revision,
            IReadOnlyCollection<int> changedCells)
        {
            DynamicTags = dynamicTags;
            Revision = revision;
            ChangedCells = changedCells;
        }

        public C3NavigationDynamicTags DynamicTags { get; }

        public ulong Revision { get; }

        // The collection belongs to the obstacle system and remains valid
        // until that system's next update. Consumers run immediately after it.
        public IReadOnlyCollection<int> ChangedCells { get; }

    }

    [WorldSystemFilter(
        WorldSystemFilterFlags.ServerSimulation |
        WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial class C3NavigationObstacleSystem : SystemBase
    {
        private static readonly ProfilerMarker TopologyUpdateMarker = new("C3.Navigation.Topology.Update");
        private const int TopologyUpdateHalfExtentCells = 12;

        private readonly Dictionary<Entity, AppliedObstacle> applied = new();
        private readonly Dictionary<int, Dictionary<Entity, int>> cellOwners =
            new();
        private EntityQuery additions;
        private EntityQuery removals;
        // Obstacles on disabled entities (the editor's deleted objects), which
        // every other query leaves out: they unstamp as removed ones do.
        private EntityQuery disabledObstacles;
        private EntityQuery appliedObstacles;
        private EntityQuery dirtyObstacles;
        private EntityQuery navigationMaps;
        private NativeArray<int> dynamicTags;
        private NativeArray<int> waterMismatchCounts;
        private C3NavigationCollisionPyramid collisionPyramid;
        private NativeArray<int> changedCellsNative;
        private int changedCellsNativeCount;
        private readonly HashSet<int> changedCells = new();
        private readonly List<int> rasterCells = new(64);
        private NativeList<TopologyUpdateBounds> topologyUpdates;
        private NativeList<float4> changedFootprints;
        public NativeArray<float4> ChangedFootprints => changedFootprints.AsArray();

        internal int PendingTopologyUpdates => topologyUpdates.Length;
        // Cells whose static tag a terrain patch changed (C3TerrainPatching).
        private readonly List<int> staticChanges = new();
        private Entity activeMapEntity;
        private ulong revision;

        public C3NavigationDynamicTags DynamicTags => new(
            dynamicTags,
            waterMismatchCounts,
            collisionPyramid.Snapshot,
            revision,
            changedCellsNative,
            changedCellsNativeCount);

        // Every write to the tags, the collision pyramid or topology stops
        // the path batch first (C3NavigationTopologyRuntime.StopPathBatch).
        public void StopPathBatch()
        {
            if (navigationMaps.TryGetSingletonEntity<C3NavigationMap>(out Entity mapEntity) &&
                EntityManager.HasComponent<C3NavigationTopologyRuntime>(mapEntity))
                EntityManager.GetComponentData<C3NavigationTopologyRuntime>(mapEntity).StopPathBatch();
        }

        // The cells an obstacle stamped, if it stamped any.
        public IReadOnlyList<int>? CellsOf(Entity entity) =>
            applied.TryGetValue(entity, out AppliedObstacle obstacle) ? obstacle.Cells : null;

        public C3NavigationObstacleSnapshot Snapshot => new(
            DynamicTags,
            revision,
            changedCells);

        protected override void OnCreate()
        {
            changedFootprints = new NativeList<float4>(32, Allocator.Persistent);
            topologyUpdates = new NativeList<TopologyUpdateBounds>(32, Allocator.Persistent);
            additions = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<
                    C3NavigationObstacle,
                    C3NavigationObstacleCell,
                    LocalTransform>()
                .WithNone<C3NavigationObstacleApplied>()
                .Build(this);
            removals = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NavigationObstacleApplied>()
                .WithNone<C3NavigationObstacle>()
                .Build(this);
            disabledObstacles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NavigationObstacleApplied, Disabled>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities)
                .Build(this);
            appliedObstacles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NavigationObstacleApplied>()
                .Build(this);
            dirtyObstacles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<
                    C3NavigationObstacle,
                    C3NavigationObstacleCell,
                    C3NavigationObstacleApplied,
                    C3NavigationObstacleDirty,
                    LocalTransform>()
                .Build(this);
            navigationMaps = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NavigationMap>()
                .Build(this);
            RequireForUpdate<C3NavigationMap>();
        }

        protected override void OnDestroy()
        {
            if (dynamicTags.IsCreated)
            {
                dynamicTags.Dispose();
            }

            if (waterMismatchCounts.IsCreated)
            {
                waterMismatchCounts.Dispose();
            }

            changedFootprints.Dispose();
            topologyUpdates.Dispose();

            collisionPyramid.Dispose();
            if (changedCellsNative.IsCreated)
            {
                changedCellsNative.Dispose();
            }

            applied.Clear();
            cellOwners.Clear();
            changedCells.Clear();
            rasterCells.Clear();
        }

        protected override void OnUpdate()
        {
            Entity mapEntity = navigationMaps.GetSingletonEntity();
            changedCells.Clear();
            changedFootprints.Clear();
            if (topologyUpdates.Length == 0 && activeMapEntity == mapEntity && staticChanges.Count == 0 &&
                additions.IsEmptyIgnoreFilter &&
                removals.IsEmptyIgnoreFilter && disabledObstacles.IsEmptyIgnoreFilter &&
                dirtyObstacles.CalculateEntityCount() == 0)
            {
                changedCellsNativeCount = 0;
                return;
            }

            CompleteDependency();
            StopPathBatch();
            C3NavigationMap navigationMap =
                EntityManager.GetComponentData<C3NavigationMap>(mapEntity);
            ref C3NavigationMapBlob map = ref navigationMap.Blob.Value;
            // The bootstrap topology holds the obstacles the map was built
            // with, not those placed since: on this first update only the
            // latter go out.
            NativeArray<int> bootstrapZones = EnsureMap(mapEntity, ref map)
                ? EntityManager.GetComponentData<C3NavigationTopologyRuntime>(mapEntity).Snapshot.ZoneByCell
                : default;
            if (staticChanges.Count != 0) RefreshStatic(ref map);
            staticChanges.Clear();

            using NativeArray<Entity> removedOnly = removals.ToEntityArray(Allocator.Temp);
            using NativeArray<Entity> disabled = disabledObstacles.ToEntityArray(Allocator.Temp);
            using var removed = new NativeArray<Entity>(removedOnly.Length + disabled.Length, Allocator.Temp);
            if (removedOnly.Length != 0) NativeArray<Entity>.Copy(removedOnly, removed, removedOnly.Length);
            if (disabled.Length != 0) NativeArray<Entity>.Copy(disabled, 0, removed, removedOnly.Length, disabled.Length);
            removed.Sort(new C3NavigationEntityComparer());
            foreach (Entity entity in removed)
            {
                RemoveObstacle(entity, ref map);
                EntityManager.RemoveComponent<C3NavigationObstacleApplied>(
                    entity);
            }

            using NativeArray<Entity> added =
                additions.ToEntityArray(Allocator.Temp);
            added.Sort(new ObstacleOrderComparer(EntityManager));
            foreach (Entity entity in added)
            {
                ApplyObstacle(entity, ref map, bootstrapZones);
                EntityManager.AddComponent<C3NavigationObstacleApplied>(entity);
                EntityManager.SetComponentEnabled<C3NavigationObstacleDirty>(
                    entity,
                    false);
            }

            using NativeArray<Entity> dirty =
                dirtyObstacles.ToEntityArray(Allocator.Temp);
            dirty.Sort(new ObstacleOrderComparer(EntityManager));
            foreach (Entity entity in dirty)
            {
                RestampIfChanged(entity, ref map);
                EntityManager.SetComponentEnabled<C3NavigationObstacleDirty>(
                    entity,
                    false);
            }

            if (changedCells.Count > 0)
            {
                int changedIndex = 0;
                foreach (int cell in changedCells)
                {
                    changedCellsNative[changedIndex++] = cell;
                }
                changedCellsNativeCount = changedIndex;
                revision++;
            }
            else
            {
                changedCellsNativeCount = 0;
            }

            if (topologyUpdates.Length > 0)
            {
                PublishTopologyUpdate(
                    mapEntity,
                    ref map);
            }


        }


        // A terrain patch changed the map's static tags of these cells: the
        // collision pyramid takes them at once, even while the simulation is
        // paused; topology and the paths crossing them, which only a running
        // simulation reads, follow on the next update, the first one too.
        public void StaticTagsChanged(ref C3NavigationMapBlob map, IReadOnlyList<int> cells)
        {
            StopPathBatch();
            foreach (int cell in cells)
            {
                staticChanges.Add(cell);
                if (dynamicTags.IsCreated && cell < dynamicTags.Length)
                    collisionPyramid.UpdateCell(cell, map.Tags[cell], dynamicTags[cell], waterMismatchCounts[cell] == 0);
            }
        }

        private void RefreshStatic(ref C3NavigationMapBlob map)
        {
            if (!dynamicTags.IsCreated) return;
            TopologyUpdateBounds bounds = default;
            foreach (int cell in staticChanges)
            {
                changedCells.Add(cell);
                bounds.Include(cell % map.Width, cell / map.Width);
            }
            int2 first = new(bounds.MinimumColumn, bounds.MinimumRow), last = new(bounds.MaximumColumn, bounds.MaximumRow);
            bounds.Include(first.x - TopologyUpdateHalfExtentCells, first.y - TopologyUpdateHalfExtentCells);
            bounds.Include(last.x + TopologyUpdateHalfExtentCells, last.y + TopologyUpdateHalfExtentCells);
            topologyUpdates.Add(bounds);
            float2 a = C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(first.x, first.y)).xz;
            float2 b = C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(last.x, last.y)).xz;
            changedFootprints.Add(new float4(math.min(a, b) - map.CellSize, math.max(a, b) + map.CellSize));
        }

        private bool EnsureMap(
            Entity mapEntity,
            ref C3NavigationMapBlob map)
        {
            if (activeMapEntity == mapEntity &&
                dynamicTags.IsCreated &&
                dynamicTags.Length == map.Tags.Length)
            {
                return false;
            }

            if (dynamicTags.IsCreated)
            {
                dynamicTags.Dispose();
            }

            if (waterMismatchCounts.IsCreated)
            {
                waterMismatchCounts.Dispose();
            }

            collisionPyramid.Dispose();
            if (changedCellsNative.IsCreated)
            {
                changedCellsNative.Dispose();
            }

            dynamicTags = new NativeArray<int>(
                map.Tags.Length,
                Allocator.Persistent,
                NativeArrayOptions.ClearMemory);
            waterMismatchCounts = new NativeArray<int>(
                map.Tags.Length,
                Allocator.Persistent,
                NativeArrayOptions.ClearMemory);
            collisionPyramid = new C3NavigationCollisionPyramid(
                ref map,
                Allocator.Persistent);
            changedCellsNative = new NativeArray<int>(
                map.Tags.Length,
                Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
            activeMapEntity = mapEntity;
            revision++;
            applied.Clear();
            cellOwners.Clear();
            changedCells.Clear();
            changedCellsNativeCount = 0;
            topologyUpdates.Clear();
            if (!appliedObstacles.IsEmptyIgnoreFilter)
            {
                EntityManager.RemoveComponent<C3NavigationObstacleApplied>(
                    appliedObstacles);
            }
            return true;
        }

        private void ApplyObstacle(
            Entity entity,
            ref C3NavigationMapBlob map,
            NativeArray<int> bootstrapZones)
        {
            C3NavigationObstacle obstacle =
                EntityManager.GetComponentData<C3NavigationObstacle>(entity);
            DynamicBuffer<C3NavigationObstacleCell> footprint =
                EntityManager.GetBuffer<C3NavigationObstacleCell>(
                    entity,
                    isReadOnly: true);
            LocalTransform transform =
                EntityManager.GetComponentData<LocalTransform>(entity);

            RasterizeCells(
                ref map,
                transform.Position,
                footprint,
                rasterCells);
            UpdateRasterAnchor(entity, ref map, transform.Position);
            int[] cells = rasterCells.ToArray();
            foreach (int cell in cells)
            {
                AddCellOwner(
                    cell,
                    entity,
                    obstacle.Priority,
                    map.Tags[cell]);
            }

            RecordChangedFootprint(ref map, cells);
            applied.Add(
                entity,
                new AppliedObstacle(
                    cells,
                    obstacle.Priority,
                    transform.Position));
            if (obstacle.Priority >=
                C3NavigationTraversalProfiles.TopologyObstaclePriority &&
                !HeldByTopology(bootstrapZones, cells))
            {
                RequestTopologyUpdate(ref map, rasterCells, transform.Position);
            }
        }

        // A topology obstacle leaves its cells without a zone.
        private static bool HeldByTopology(NativeArray<int> zoneByCell, int[] cells)
        {
            if (!zoneByCell.IsCreated) return false;
            foreach (int cell in cells)
            {
                if (zoneByCell[cell] >= 0) return false;
            }
            return true;
        }

        private void RestampIfChanged(
            Entity entity,
            ref C3NavigationMapBlob map)
        {
            AppliedObstacle previous = applied[entity];

            C3NavigationObstacle obstacle = EntityManager
                .GetComponentData<C3NavigationObstacle>(entity);
            DynamicBuffer<C3NavigationObstacleCell> footprint = EntityManager
                .GetBuffer<C3NavigationObstacleCell>(entity, isReadOnly: true);
            LocalTransform transform = EntityManager
                .GetComponentData<LocalTransform>(entity);
            RasterizeCells(
                ref map,
                transform.Position,
                footprint,
                rasterCells);
            UpdateRasterAnchor(entity, ref map, transform.Position);
            if (previous.Priority == obstacle.Priority &&
                CellsEqual(previous.Cells, rasterCells))
            {
                applied[entity] = new AppliedObstacle(
                    previous.Cells,
                    obstacle.Priority,
                    transform.Position);
                return;
            }

            int oldIndex = 0;
            int newIndex = 0;
            while (oldIndex < previous.Cells.Length ||
                   newIndex < rasterCells.Count)
            {
                int oldCell = oldIndex < previous.Cells.Length
                    ? previous.Cells[oldIndex]
                    : int.MaxValue;
                int newCell = newIndex < rasterCells.Count
                    ? rasterCells[newIndex]
                    : int.MaxValue;
                if (oldCell < newCell)
                {
                    RemoveCellOwner(entity, oldCell, ref map);
                    oldIndex++;
                    continue;
                }

                if (newCell < oldCell)
                {
                    AddCellOwner(
                        newCell,
                        entity,
                        obstacle.Priority,
                        map.Tags[newCell]);
                    newIndex++;
                    continue;
                }

                if (previous.Priority != obstacle.Priority)
                {
                    Dictionary<Entity, int> owners = cellOwners[oldCell];
                    owners[entity] = obstacle.Priority;
                    RefreshCell(oldCell, map.Tags[oldCell], owners);
                }

                oldIndex++;
                newIndex++;
            }

            RecordChangedFootprint(ref map, previous.Cells);
            RecordChangedFootprint(ref map, rasterCells);
            if (previous.Priority >=
                C3NavigationTraversalProfiles.TopologyObstaclePriority)
            {
                RequestTopologyUpdate(ref map, previous.Cells, previous.Position);
            }
            if (obstacle.Priority >=
                C3NavigationTraversalProfiles.TopologyObstaclePriority)
            {
                RequestTopologyUpdate(ref map, rasterCells, transform.Position);
            }

            int[] cells = previous.Cells.Length == rasterCells.Count
                ? previous.Cells
                : new int[rasterCells.Count];
            rasterCells.CopyTo(cells);
            applied[entity] = new AppliedObstacle(
                cells,
                obstacle.Priority,
                transform.Position);
        }

        private void UpdateRasterAnchor(
            Entity entity,
            ref C3NavigationMapBlob map,
            float3 position)
        {
            bool valid = C3NavigationMapQueries.TryWorldToCell(
                ref map,
                position,
                out C3NavigationCell cell);
            int2 rasterCell;
            if (valid)
            {
                rasterCell = new int2(cell.Column, cell.Row);
            }
            else
            {
                rasterCell = default;
            }
            byte isValid;
            if (valid)
            {
                isValid = 1;
            }
            else
            {
                isValid = 0;
            }
            EntityManager.SetComponentData(
                entity,
                new C3NavigationObstacleRasterAnchor
                {
                    Cell = rasterCell,
                    IsValid = isValid
                });
        }

        private static void RasterizeCells(
            ref C3NavigationMapBlob map,
            float3 position,
            DynamicBuffer<C3NavigationObstacleCell> footprint,
            List<int> cells)
        {
            cells.Clear();
            if (footprint.Length == 0 ||
                !C3NavigationObstacleRasterizer.TryCreate(
                    ref map,
                    position,
                    out C3NavigationObstacleRasterizer rasterizer))
            {
                return;
            }

            for (int index = 0; index < footprint.Length; index++)
            {
                if (rasterizer.TryGetCell(
                        footprint[index].Offset,
                        out int cell))
                {
                    cells.Add(cell);
                }
            }

            cells.Sort();
            int uniqueCount = 0;
            for (int index = 0; index < cells.Count; index++)
            {
                if (uniqueCount == 0 ||
                    cells[index] != cells[uniqueCount - 1])
                {
                    cells[uniqueCount++] = cells[index];
                }
            }
            if (uniqueCount < cells.Count)
            {
                cells.RemoveRange(uniqueCount, cells.Count - uniqueCount);
            }
        }

        private static bool CellsEqual(int[] left, List<int> right)
        {
            if (left.Length != right.Count)
            {
                return false;
            }

            for (int index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                {
                    return false;
                }
            }

            return true;
        }

        private void AddCellOwner(
            int cell,
            Entity owner,
            int priority,
            int staticTag)
        {
            if (!cellOwners.TryGetValue(
                    cell,
                    out Dictionary<Entity, int> owners))
            {
                owners = new Dictionary<Entity, int>();
                cellOwners.Add(cell, owners);
            }

            owners.Add(owner, priority);
            RefreshCell(cell, staticTag, owners);
        }

        private void RemoveObstacle(
            Entity entity,
            ref C3NavigationMapBlob map)
        {
            AppliedObstacle obstacle = applied[entity];
            applied.Remove(entity);
            RecordChangedFootprint(ref map, obstacle.Cells);

            foreach (int cell in obstacle.Cells)
            {
                RemoveCellOwner(entity, cell, ref map);
            }

            if (obstacle.Priority >=
                C3NavigationTraversalProfiles.TopologyObstaclePriority)
            {
                RequestTopologyUpdate(ref map, obstacle.Cells, obstacle.Position);
            }
        }

        private void RemoveCellOwner(
            Entity entity,
            int cell,
            ref C3NavigationMapBlob map)
        {
            Dictionary<Entity, int> owners = cellOwners[cell];
            owners.Remove(entity);
            if (owners.Count == 0)
            {
                cellOwners.Remove(cell);
                dynamicTags[cell] = 0;
                waterMismatchCounts[cell] = 0;
                collisionPyramid.UpdateCell(
                    cell,
                    map.Tags[cell],
                    dynamicTags[cell],
                    equalOwnersMatch: true);
                changedCells.Add(cell);
                return;
            }

            RefreshCell(cell, map.Tags[cell], owners);
        }

        private void PublishTopologyUpdate(
            Entity mapEntity,
            ref C3NavigationMapBlob map)
        {
            using var scope = TopologyUpdateMarker.Auto();
            ref C3NavigationTopologyRuntime runtimeTopology = ref EntityManager
                .GetComponentDataRW<C3NavigationTopologyRuntime>(mapEntity).ValueRW;
            runtimeTopology.UpdateBatch(ref map, DynamicTags, topologyUpdates.AsArray());
            topologyUpdates.Clear();
        }

        private void RecordChangedFootprint(ref C3NavigationMapBlob map, IReadOnlyList<int> cells)
        {
            if (cells.Count == 0) return;
            float2 minimum = new(float.MaxValue);
            float2 maximum = new(float.MinValue);
            foreach (int cell in cells)
            {
                float2 center = C3NavigationMapQueries.CellToWorld(ref map,
                    new C3NavigationCell(cell % map.Width, cell / map.Width)).xz;
                minimum = math.min(minimum, center);
                maximum = math.max(maximum, center);
            }
            changedFootprints.Add(new float4(minimum - map.CellSize, maximum + map.CellSize));
        }

        private void RequestTopologyUpdate(
            ref C3NavigationMapBlob map,
            IReadOnlyList<int> cells,
            float3 position)
        {
            if (cells.Count == 0) return;
            TopologyUpdateBounds bounds = default;
            foreach (int cell in cells)
                bounds.Include(cell % map.Width, cell / map.Width);
            // The original updates topology at position +/- six metres.
            // Include the actual cells for footprints extending past that area.
            C3NavigationMapQueries.TryWorldToCell(ref map, position, out C3NavigationCell center);
            bounds.Include(center.Column - TopologyUpdateHalfExtentCells,
                center.Row - TopologyUpdateHalfExtentCells);
            bounds.Include(center.Column + TopologyUpdateHalfExtentCells,
                center.Row + TopologyUpdateHalfExtentCells);
            topologyUpdates.Add(bounds);
        }

        private void RefreshCell(
            int cell,
            int staticTag,
            Dictionary<Entity, int> owners)
        {
            int priority = 0;
            int waterMismatchCount = 0;
            foreach (int ownerPriority in owners.Values)
            {
                priority = math.max(priority, ownerPriority);
                if (ownerPriority !=
                    C3NavigationTraversalProfiles.Water.Priority)
                {
                    waterMismatchCount++;
                }
            }

            dynamicTags[cell] = priority;
            waterMismatchCounts[cell] = waterMismatchCount;
            collisionPyramid.UpdateCell(
                cell,
                staticTag,
                priority,
                waterMismatchCount == 0);
            changedCells.Add(cell);
        }

        private readonly struct AppliedObstacle
        {
            public AppliedObstacle(
                int[] cells,
                int priority,
                float3 position)
            {
                Cells = cells;
                Priority = priority;
                Position = position;
            }

            public int[] Cells { get; }

            public int Priority { get; }

            public float3 Position { get; }
        }

        private readonly struct ObstacleOrderComparer : IComparer<Entity>
        {
            private readonly EntityManager entityManager;

            public ObstacleOrderComparer(EntityManager entityManager)
            {
                this.entityManager = entityManager;
            }

            public int Compare(Entity left, Entity right)
            {
                C3NavigationObstacle leftObstacle = entityManager
                    .GetComponentData<C3NavigationObstacle>(left);
                C3NavigationObstacle rightObstacle = entityManager
                    .GetComponentData<C3NavigationObstacle>(right);
                int stableOrderComparison = leftObstacle.StableOrder.CompareTo(
                    rightObstacle.StableOrder);
                if (stableOrderComparison != 0)
                {
                    return stableOrderComparison;
                }

                return new C3NavigationEntityComparer().Compare(left, right);
            }
        }

        private readonly struct C3NavigationEntityComparer : IComparer<Entity>
        {
            public int Compare(Entity left, Entity right)
            {
                int index = left.Index.CompareTo(right.Index);
                return index != 0
                    ? index
                    : left.Version.CompareTo(right.Version);
            }
        }
    }
}
