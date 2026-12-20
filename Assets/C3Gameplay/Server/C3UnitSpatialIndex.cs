// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Jobs;
using Unity.Profiling;
using C3Objects;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3CombatDecisionSystem))]
    public partial class C3UnitSpatialIndexSystem : SystemBase
    {
        private readonly C3UnitSpatialIndex index = new();
        private EntityQuery combatEntities;
        private EntityQuery movedCombatEntities;
        private EntityQuery ownedCombatEntities;
        private ulong indexedMembership;

        internal C3UnitSpatialIndex Index => index;

        protected override void OnCreate()
        {
            // A system shares one query per description, so a query built here
            // with the moved query's description would carry its change filter
            // and miss static members, such as a building corpse despawning.
            combatEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<
                    WorldEntityIdentity,
                    C3LifeState,
                    C3NationUnitIndex,
                    LocalTransform>()
                .WithNone<C3Interior>()
                .Build(EntityManager);
            movedCombatEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<
                    WorldEntityIdentity,
                    C3LifeState,
                    C3NationUnitIndex,
                    LocalTransform>()
                .WithNone<C3Interior>()
                .Build(this);
            movedCombatEntities.SetChangedVersionFilter(
                ComponentType.ReadOnly<LocalTransform>());
            ownedCombatEntities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<
                    WorldEntityIdentity,
                    C3LifeState,
                    C3NationUnitIndex,
                    LocalTransform,
                    WorldEntityOwner>()
                .WithNone<C3Interior>()
                .Build(this);
            ownedCombatEntities.SetChangedVersionFilter(
                ComponentType.ReadOnly<WorldEntityOwner>());
        }

        protected override void OnDestroy()
        {
            combatEntities.Dispose();
            index.Dispose();
        }

        protected override void OnUpdate()
        {
            Refresh();
        }

        internal void Refresh()
        {
            ulong membership = C3UnitWorkQuery.MembershipSignature(combatEntities);
            if (membership != indexedMembership)
            {
                index.Synchronize(EntityManager, combatEntities);
                indexedMembership = membership;
            }

            // Membership is a delta; poses are not. Every chunk whose transforms
            // changed since the last index update re-seats its members.
            index.RefreshMoved(EntityManager, movedCombatEntities);
            // Target cell owner masks follow captures and other transfers.
            index.RefreshOwners(EntityManager, ownedCombatEntities);
        }

    }

    internal sealed partial class C3UnitSpatialIndex : IDisposable
    {
        private const float CellSize = 1f;
        private static readonly ProfilerMarker SynchronizeMarker = new("C3.SpatialIndex.SynchronizeMembers");
        private static readonly ProfilerMarker RefreshMovedMarker = new("C3.SpatialIndex.RefreshMoved");
        private static readonly ProfilerMarker RefreshOwnersMarker = new("C3.SpatialIndex.RefreshOwners");
        private NativeList<C3UnitSpatialEntry> moved = new(Allocator.Persistent);

        internal C3UnitSpatialGrid Grid;
        private NativeParallelHashMap<Entity, ulong> members = new(1, Allocator.Persistent);
        private NativeList<AddedSpatialMember> addedEntries = new(Allocator.Persistent);
        private NativeList<Entity> removed = new(Allocator.Persistent);
        private NativeParallelHashMap<ulong, Entity> entitiesById = new(1, Allocator.Persistent);
        private int memberCount;

        // Acquisition uses coarse cells, but retains the exact fine-cell membership.
        // Collision retains its slot traversal order in the native grid.
        internal const int TargetCellSize = 8;
        internal C3UnitSpatialTargetCells TargetCells => Grid.targetCells;
        internal C3UnitSpatialTargetCells HullCells => Grid.hullCells;
        internal NativeParallelHashMap<int2, C3UnitSpatialTargetOwners> TargetCellOwners => Grid.targetOwners;
        internal NativeParallelHashMap<ulong, Entity> EntitiesById => entitiesById;

        public C3UnitSpatialIndex()
        {
            Grid = new C3UnitSpatialGrid(1024);
        }

        public void Dispose()
        {
            Grid.Dispose();
            moved.Dispose();
            members.Dispose();
            addedEntries.Dispose();
            removed.Dispose();
            entitiesById.Dispose();
        }

        public void RefreshMoved(EntityManager entityManager, EntityQuery movedQuery)
        {
            using var profile = RefreshMovedMarker.Auto();
            movedQuery.CompleteDependency();
            int movedCandidateCount = movedQuery.CalculateEntityCount();
            if (movedCandidateCount == 0) return;
            entityManager.CompleteDependencyBeforeRO<C3UnitCollisionBody>();
            moved.Clear();
            moved.Capacity = math.max(moved.Capacity, movedCandidateCount);
            var detect = new DetectMovedSpatialEntries
            {
                Entities = entityManager.GetEntityTypeHandle(),
                Transforms = entityManager.GetComponentTypeHandle<LocalTransform>(true),
                Bodies = entityManager.GetComponentTypeHandle<C3UnitCollisionBody>(true),
                Entries = Grid.entries,
                Moved = moved.AsParallelWriter()
            };
            if (C3SimulationDeterminism.ForceSequential(entityManager)) detect.Run(movedQuery);
            else detect.ScheduleParallel(movedQuery, default).Complete();
            if (moved.Length == 0) return;
            Grid.ScheduleMoves(moved, default).Complete();
        }

        public void RefreshOwners(EntityManager entityManager, EntityQuery ownedQuery)
        {
            using var profile = RefreshOwnersMarker.Auto();
            ownedQuery.CompleteDependency();
            int candidateCount = ownedQuery.CalculateEntityCount();
            if (candidateCount == 0) return;
            moved.Clear();
            moved.Capacity = math.max(moved.Capacity, candidateCount);
            var detect = new DetectOwnerChanges
            {
                Entities = entityManager.GetEntityTypeHandle(),
                Owners = entityManager.GetComponentTypeHandle<WorldEntityOwner>(true),
                Entries = Grid.entries,
                Changed = moved.AsParallelWriter()
            };
            if (C3SimulationDeterminism.ForceSequential(entityManager)) detect.Run(ownedQuery);
            else detect.ScheduleParallel(ownedQuery, default).Complete();
            if (moved.Length == 0) return;
            new ReownSpatialEntries { Grid = Grid, Changed = moved.AsArray() }.Run();
        }

        [BurstCompile]
        private struct DetectOwnerChanges : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialEntry> Entries;
            public NativeList<C3UnitSpatialEntry>.ParallelWriter Changed;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var owners = chunk.GetNativeArray(ref Owners);
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (!Entries.TryGetValue(entities[index], out C3UnitSpatialEntry current)) continue;
                    sbyte bit = C3UnitSpatialTargetOwners.Bit(owners[index].SlotId.Value);
                    if (bit != current.OwnerBit) Changed.AddNoResize(current.WithOwnerBit(bit));
                }
            }
        }

        [BurstCompile]
        private struct ReownSpatialEntries : IJob
        {
            public C3UnitSpatialGrid Grid;
            [ReadOnly] public NativeArray<C3UnitSpatialEntry> Changed;

            public void Execute()
            {
                foreach (C3UnitSpatialEntry next in Changed) Grid.Reown(next);
            }
        }

        [BurstCompile]
        private struct DetectMovedSpatialEntries : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3UnitCollisionBody> Bodies;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialEntry> Entries;
            public NativeList<C3UnitSpatialEntry>.ParallelWriter Moved;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var transforms = chunk.GetNativeArray(ref Transforms);
                bool hasBodies = chunk.Has(ref Bodies);
                var bodies = hasBodies ? chunk.GetNativeArray(ref Bodies) : default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    float radius = hasBodies
                        ? math.max(bodies[index].Radius, bodies[index].BroadphaseRadius)
                        : 0.5f;
                    if (C3UnitSpatialGrid.TryMove(Entries, entities[index], transforms[index].Position, radius,
                            out C3UnitSpatialEntry next))
                        Moved.AddNoResize(next);
                }
            }
        }

        public void Synchronize(EntityManager entityManager, EntityQuery query)
        {
            using var profile = SynchronizeMarker.Auto();
            query.CompleteDependency();
            entityManager.CompleteDependencyBeforeRO<C3UnitCollisionBody>();
            int count = query.CalculateEntityCount();
            addedEntries.Clear();
            addedEntries.Capacity = math.max(addedEntries.Capacity, count);
            var findNew = new FindNewSpatialMembers
            {
                Entities = entityManager.GetEntityTypeHandle(),
                Identities = entityManager.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Transforms = entityManager.GetComponentTypeHandle<LocalTransform>(true),
                Bodies = entityManager.GetComponentTypeHandle<C3UnitCollisionBody>(true),
                Owners = entityManager.GetComponentTypeHandle<WorldEntityOwner>(true),
                Buildings = entityManager.GetComponentTypeHandle<C3Building>(true),
                Ships = entityManager.GetComponentTypeHandle<C3Ship>(true),
                Members = members,
                Added = addedEntries.AsParallelWriter()
            };
            if (C3SimulationDeterminism.ForceSequential(entityManager)) findNew.Run(query);
            else findNew.ScheduleParallel(query, default).Complete();

            bool hasRemovals = memberCount + addedEntries.Length != count;
            removed.Clear();
            if (hasRemovals)
            {
                removed.Capacity = math.max(removed.Capacity, members.Count());
                new FindRemovedSpatialMembers
                {
                    Members = members,
                    Mask = query.GetEntityQueryMask(),
                    Removed = removed
                }.Run();
            }

            // Doubling: an exact fit rehashes the whole map at every spawn.
            if (members.Capacity < count) members.Capacity = math.max(count, members.Capacity * 2);
            if (entitiesById.Capacity < count) entitiesById.Capacity = math.max(count, entitiesById.Capacity * 2);
            if (Grid.entries.Capacity < count) Grid.entries.Capacity = math.max(count, Grid.entries.Capacity * 2);
            if (removed.Length != 0 || addedEntries.Length != 0)
            {
                new ApplySpatialMembership
                {
                    Removed = removed.AsArray(),
                    Added = addedEntries,
                    Members = members,
                    EntitiesById = entitiesById,
                    Grid = Grid
                }.Run();
            }
            memberCount = count;
        }

        private readonly struct AddedSpatialMember : IComparable<AddedSpatialMember>
        {
            public readonly int ChunkIndex;
            public readonly int EntityIndex;
            public readonly C3UnitSpatialEntry Entry;

            public AddedSpatialMember(int chunkIndex, int entityIndex, C3UnitSpatialEntry entry)
            {
                ChunkIndex = chunkIndex;
                EntityIndex = entityIndex;
                Entry = entry;
            }

            public int CompareTo(AddedSpatialMember other) => ChunkIndex != other.ChunkIndex
                ? ChunkIndex.CompareTo(other.ChunkIndex)
                : EntityIndex.CompareTo(other.EntityIndex);
        }

        [BurstCompile]
        private struct FindRemovedSpatialMembers : IJob
        {
            [ReadOnly] public NativeParallelHashMap<Entity, ulong> Members;
            public EntityQueryMask Mask;
            public NativeList<Entity> Removed;

            public void Execute()
            {
                foreach (var member in Members)
                    if (!Mask.MatchesIgnoreFilter(member.Key)) Removed.AddNoResize(member.Key);
            }
        }

        [BurstCompile]
        private struct FindNewSpatialMembers : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3Building> Buildings;
            [ReadOnly] public ComponentTypeHandle<C3Ship> Ships;
            [ReadOnly] public NativeParallelHashMap<Entity, ulong> Members;
            public NativeList<AddedSpatialMember>.ParallelWriter Added;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                bool hasBodies = chunk.Has(ref Bodies);
                NativeArray<C3UnitCollisionBody> bodies = hasBodies ? chunk.GetNativeArray(ref Bodies) : default;
                bool hasOwners = chunk.Has(ref Owners);
                NativeArray<WorldEntityOwner> owners = hasOwners ? chunk.GetNativeArray(ref Owners) : default;
                bool isHull = chunk.Has(ref Buildings) || chunk.Has(ref Ships);
                for (int index = 0; index < chunk.Count; index++)
                {
                    Entity entity = entities[index];
                    if (Members.ContainsKey(entity)) continue;
                    ulong id = identities[index].Id.Value;
                    float radius = hasBodies
                        ? math.max(bodies[index].Radius, bodies[index].BroadphaseRadius)
                        : 0.5f;
                    C3UnitSpatialEntry entry = new(entity, id, transforms[index].Position, radius,
                        hasOwners
                            ? C3UnitSpatialTargetOwners.Bit(owners[index].SlotId.Value)
                            : C3UnitSpatialTargetOwners.None, isHull);
                    Added.AddNoResize(new AddedSpatialMember(unfilteredChunkIndex, index, entry));
                }
            }
        }

        [BurstCompile]
        private struct ApplySpatialMembership : IJob
        {
            [ReadOnly] public NativeArray<Entity> Removed;
            public NativeList<AddedSpatialMember> Added;
            public NativeParallelHashMap<Entity, ulong> Members;
            public NativeParallelHashMap<ulong, Entity> EntitiesById;
            public C3UnitSpatialGrid Grid;

            public void Execute()
            {
                for (int index = 0; index < Removed.Length; index++)
                {
                    Entity entity = Removed[index];
                    if (Grid.entries.TryGetValue(entity, out C3UnitSpatialEntry entry))
                    {
                        Grid.entries.Remove(entity);
                        Grid.RemoveFromCells(entry);
                    }
                    EntitiesById.Remove(Members[entity]);
                    Members.Remove(entity);
                }
                if (Added.Length == 0) return;
                Added.Sort();
                for (int index = 0; index < Added.Length; index++)
                {
                    C3UnitSpatialEntry entry = Added[index].Entry;
                    Members.Add(entry.Entity, entry.Id);
                    EntitiesById.Add(entry.Id, entry.Entity);
                    Grid.AddToCells(ref entry);
                    Grid.entries.Add(entry.Entity, entry);
                }
            }
        }

        public void Update(Entity entity, LocalTransform transform, C3UnitCollisionBody body)
            => Grid.Update(entity, transform, body);

        public void Update(Entity entity, LocalTransform transform, float radius)
            => Grid.Update(entity, transform, radius);

        private void CollectBounds(
            float2 minimum,
            float2 maximum,
            HashSet<Entity> candidates)
        {
            C3UnitSpatialCellRange range = C3UnitSpatialCellRange.From(
                minimum,
                maximum);
            for (int row = range.Minimum.y; row <= range.Maximum.y; row++)
            {
                for (int column = range.Minimum.x;
                     column <= range.Maximum.x;
                     column++)
                {
                    if (Grid.cells.TryGetValue(
                            CellKey(new int2(column, row)),
                            out C3CollisionEntitySet cell))
                    {
                        foreach (Entity entity in cell)
                        {
                            candidates.Add(entity);
                        }
                    }
                }
            }
        }

        private static long CellKey(int2 cell) => ((long)cell.x << 32) ^ (uint)cell.y;

        internal readonly struct C3UnitSpatialEntry
        {
            public C3UnitSpatialEntry(
                Entity entity,
                ulong id,
                float3 position,
                float radius,
                sbyte ownerBit,
                bool isHull)
                : this(entity, id, C3UnitSpatialCellRange.From(position.xz - radius, position.xz + radius), ownerBit, -1, isHull)
            {
            }

            private C3UnitSpatialEntry(Entity entity, ulong id, C3UnitSpatialCellRange range, sbyte ownerBit, int targetSlot,
                bool isHull)
            {
                Entity = entity;
                Id = id;
                Range = range;
                TargetSlot = targetSlot;
                OwnerBit = ownerBit;
                IsHull = isHull;
            }

            public Entity Entity { get; }
            public ulong Id { get; }
            public C3UnitSpatialCellRange Range { get; }
            // The entity's bit in its target cells' owner masks.
            public sbyte OwnerBit { get; }
            public bool IsHull { get; }
            // Dense slot inside a single target cell, or -1 for multi-cell entries.
            public int TargetSlot { get; }

            public C3UnitSpatialEntry WithOwnerBit(sbyte bit) => new(Entity, Id, Range, bit, TargetSlot, IsHull);
            public C3UnitSpatialEntry WithTargetSlot(int slot) => new(Entity, Id, Range, OwnerBit, slot, IsHull);
        }

        // Owners present in a target cell: players 1-64 by slot, then the
        // neutral owner 0 and any other slot.
        internal struct C3UnitSpatialTargetOwners
        {
            public const sbyte None = -1;
            public ulong Players;
            public byte Other;

            public static sbyte Bit(uint owner) => (sbyte)(owner is >= 1 and <= 64 ? (int)owner - 1 : owner == 0 ? 64 : 65);

            public void Set(int bit, bool present)
            {
                if (bit < 64)
                    Players = present ? Players | 1UL << bit : Players & ~(1UL << bit);
                else
                    Other = (byte)(present ? Other | 1 << (bit - 64) : Other & ~(1 << (bit - 64)));
            }
        }

        internal readonly struct C3UnitSpatialTarget
        {
            public C3UnitSpatialTarget(Entity entity, int2 firstCell)
            {
                Entity = entity;
                FirstCell = firstCell;
            }

            public Entity Entity { get; }
            // The minimum target cell the entity's range overlaps.
            public int2 FirstCell { get; }

            public static int2 First(C3UnitSpatialCellRange range) =>
                (int2)math.floor((float2)range.Minimum / TargetCellSize);

            public static int2 Last(C3UnitSpatialCellRange range) =>
                (int2)math.floor((float2)range.Maximum / TargetCellSize);
        }

        internal readonly struct C3UnitSpatialCellRange
        {
            private C3UnitSpatialCellRange(int2 minimum, int2 maximum)
            {
                Minimum = minimum;
                Maximum = maximum;
            }

            public int2 Minimum { get; }
            public int2 Maximum { get; }

            public static C3UnitSpatialCellRange From(
                float2 minimum,
                float2 maximum) =>
                new(
                    (int2)math.floor(minimum / CellSize),
                    (int2)math.floor(maximum / CellSize));

            public bool Contains(int2 cell) =>
                math.all(cell >= Minimum) && math.all(cell <= Maximum);

            public bool Equals(C3UnitSpatialCellRange other) =>
                math.all(Minimum == other.Minimum) &&
                math.all(Maximum == other.Maximum);
        }
    }
}
