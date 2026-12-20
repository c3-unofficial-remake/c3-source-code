// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    // A moving unit's enemy contact this tick, for contact engagement.
    internal struct C3UnitContact
    {
        public Entity Unit;
        public Entity Enemy;
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    public partial class C3UnitCollisionSystem : SystemBase
    {
        private const int MaximumResponses = 12; // Original script CIMaxProcessObject.
        private static readonly ProfilerMarker UpdateMarker = new("C3.Collision.Update");
        private static readonly ProfilerMarker<int, int, int> SolverCountsMarker =
            new("C3.Collision.TickCounts", "active units", "candidate visits", "overlap responses");
        internal C3UnitCollisionGrid grid;
        // A crowded cell's unit sample cannot hide the walls that bound it.
        private C3UnitCollisionGrid wallGrid;
        private NativeParallelHashMap<Entity, float2> wallCenters;
        private NativeList<C3UnitCollisionGrid.Entry> removedWalls;
        private readonly Dictionary<ContentId, float> wallRadii = new();
        private NativeParallelHashSet<Entity> wakeSet;
        private NativeQueue<Entity> wakeQueue;
        private NativeList<Entity> woken;
        private NativeArray<ScanHistory> scans;
        private NativeArray<UnitProxy> proxies;
        private NativeList<C3UnitCollisionGrid.Entry> gridMoves;
        private NativeList<C3UnitSpatialIndex.C3UnitSpatialEntry> spatialMoves;
        private NativeList<Entity> pushedUnits;
        private NativeArray<CollisionCounts> threadCounts;
        private NativeArray<CollisionCorrection> corrections;
        private NativeArray<C3UnitCollisionGrid.Member> scratch;
        private NativeList<C3UnitContact> contacts;
        private EntityQuery collidable;
        private EntityQuery diplomacyMasks;
        private EntityQuery dirty;
        private EntityQuery changedWalls;
        private int wallMembershipVersion;
        private ulong membership;
        private int membershipVersion;
        private int memberCount;
        internal int CandidateVisits { get; private set; }
        internal int ActiveUnits { get; private set; }
        internal int Responses { get; private set; }
        internal int WallIndexMaintenancePasses { get; private set; }
        internal bool ProfilePerUnitCosts { get; set; }
        // Refilled by every update; the combat decisions read it later in the tick.
        internal NativeList<C3UnitContact> Contacts => contacts;
        private C3UnitSpatialIndex SpatialIndex => World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;

        protected override void OnCreate()
        {
            grid = new C3UnitCollisionGrid(1);
            wallGrid = new C3UnitCollisionGrid(1);
            wallCenters = new NativeParallelHashMap<Entity, float2>(1, Allocator.Persistent);
            removedWalls = new NativeList<C3UnitCollisionGrid.Entry>(Allocator.Persistent);
            wakeSet = new NativeParallelHashSet<Entity>(1, Allocator.Persistent);
            wakeQueue = new NativeQueue<Entity>(Allocator.Persistent);
            woken = new NativeList<Entity>(Allocator.Persistent);
            scans = new NativeArray<ScanHistory>(1, Allocator.Persistent);
            proxies = new NativeArray<UnitProxy>(1, Allocator.Persistent);
            gridMoves = new NativeList<C3UnitCollisionGrid.Entry>(Allocator.Persistent);
            spatialMoves = new NativeList<C3UnitSpatialIndex.C3UnitSpatialEntry>(Allocator.Persistent);
            pushedUnits = new NativeList<Entity>(Allocator.Persistent);
            corrections = new NativeArray<CollisionCorrection>(1, Allocator.Persistent);
            scratch = new NativeArray<C3UnitCollisionGrid.Member>(1, Allocator.Persistent);
            contacts = new NativeList<C3UnitContact>(Allocator.Persistent);
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            threadCounts = new NativeArray<CollisionCounts>(JobsUtility.MaxJobThreadCount, Allocator.Persistent);
            collidable = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Unit, C3UnitCollisionBody, C3UnitAvoidanceState, C3UnitActivity>()
                .WithAll<LocalTransform, C3UnitNavigationTraversal, WorldEntityIdentity>()
                .WithNone<C3Interior, C3MineCorridor, C3TransportCorridor, C3ExitCorridor>().Build(this);
            dirty = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Unit, C3UnitCollisionBody, C3UnitAvoidanceState, C3UnitActivity>()
                .WithAll<LocalTransform, C3UnitNavigationTraversal, WorldEntityIdentity, C3UnitCollisionDirty>()
                .WithNone<C3Interior, C3MineCorridor, C3TransportCorridor, C3ExitCorridor>().Build(this);
            using var walls = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3WallPiece, C3LifeState, LocalTransform, WorldEntityIdentity, WorldContentReference>()
                .WithNone<C3Gate>();
            changedWalls = walls.Build(this);
            changedWalls.SetChangedVersionFilter(new ComponentType[]
            {
                ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3LifeState>()
            });
            changedWalls.AddOrderVersionFilter();
            RequireForUpdate<C3NavigationMap>();
        }

        protected override void OnDestroy()
        {
            Dependency.Complete();
            grid.Dispose();
            wallGrid.Dispose();
            wallCenters.Dispose();
            removedWalls.Dispose();
            wakeSet.Dispose();
            wakeQueue.Dispose();
            woken.Dispose();
            scans.Dispose();
            proxies.Dispose();
            gridMoves.Dispose();
            spatialMoves.Dispose();
            pushedUnits.Dispose();
            corrections.Dispose();
            scratch.Dispose();
            contacts.Dispose();
            threadCounts.Dispose();
        }

        protected override void OnUpdate()
        {
            using var scope = UpdateMarker.Auto();
            CandidateVisits = ActiveUnits = Responses = 0;
            contacts.Clear();
            RefreshWallGrid();
            int version = collidable.GetCombinedComponentOrderVersion(true);
            if (version == membershipVersion && dirty.IsEmpty)
            {
                World.GetExistingSystemManaged<C3UnitSystem>()?.FlushPendingPositionCommits();
                return;
            }
            ulong signature = C3UnitWorkQuery.MembershipSignature(collidable);
            var contactShapes = new ContactGeometry
            {
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Catalog = SystemAPI.TryGetSingleton(out C3NationUnitCatalogReference catalog) ? catalog.Blob : default
            };
            if (signature != membership)
            {
                collidable.CompleteDependency();
                SynchronizeMembership(contactShapes);
                membership = signature;
            }
            membershipVersion = version;
            if (dirty.IsEmpty)
            {
                World.GetExistingSystemManaged<C3UnitSystem>()?.FlushPendingPositionCommits();
                return;
            }
            int count = collidable.CalculateEntityCountWithoutFiltering();
            int capacity = grid.StateCapacity;
            if (scans.Length < capacity)
            {
                scans.Dispose();
                proxies.Dispose();
                corrections.Dispose();
                scans = new NativeArray<ScanHistory>(capacity, Allocator.Persistent);
                proxies = new NativeArray<UnitProxy>(capacity, Allocator.Persistent);
                corrections = new NativeArray<CollisionCorrection>(capacity, Allocator.Persistent);
            }
            int scratchLength = JobsUtility.ThreadIndexCount * 2 * C3UnitCollisionGrid.MembersPerQuery;
            if (scratch.Length < scratchLength)
            {
                scratch.Dispose();
                scratch = new NativeArray<C3UnitCollisionGrid.Member>(scratchLength, Allocator.Persistent,
                    NativeArrayOptions.UninitializedMemory);
            }
            woken.Capacity = math.max(woken.Capacity, count);
            wakeSet.Capacity = math.max(wakeSet.Capacity, count);
            gridMoves.Clear();
            gridMoves.Capacity = math.max(gridMoves.Capacity, count);
            spatialMoves.Clear();
            // A mover can cross once in motion and again in its collision push.
            spatialMoves.Capacity = math.max(spatialMoves.Capacity, count * 2);
            pushedUnits.Clear();
            pushedUnits.Capacity = math.max(pushedUnits.Capacity, count);
            contacts.Capacity = math.max(contacts.Capacity, count);
            for (int thread = 0; thread < threadCounts.Length; thread++) threadCounts[thread] = default;

            var snapshot = new CollisionSnapshot
            {
                Grid = grid, Transforms = GetComponentLookup<LocalTransform>(true),
                Bodies = GetComponentLookup<C3UnitCollisionBody>(true),
                Activities = GetComponentLookup<C3UnitActivity>(true),
                Ids = GetComponentLookup<WorldEntityIdentity>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Walls = wallGrid,
                WallCenters = wallCenters,
                HasWalls = !wallCenters.IsEmpty,
                WallRemovals = GetBufferLookup<C3LifeRequest>(true),
                Tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick
            };
            var traversals = GetComponentLookup<C3UnitNavigationTraversal>(true);
            var map = SystemAPI.GetSingleton<C3NavigationMap>().Blob;
            var tags = World.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags;
            using var sources = dirty.ToEntityListAsync(Allocator.TempJob, Dependency, out var chain);
            // A single batch preserves the ForceSequential replay harness,
            // without imposing any ordering on ordinary parallel simulation.
            bool sequential = C3SimulationDeterminism.ForceSequential(EntityManager);
            int batch = sequential ? count : 32;
            chain = new ResetWakeJob { Woken = woken, WakeSet = wakeSet }.Schedule(chain);
            chain = new FindGridMovesJob
            {
                Entities = sources.AsDeferredJobArray(), Transforms = snapshot.Transforms,
                Bodies = snapshot.Bodies, Ids = snapshot.Ids, Owners = snapshot.Owners, Grid = grid,
                ContactShapes = contactShapes,
                Moves = gridMoves.AsParallelWriter(), SpatialEntries = SpatialIndex.Grid.entries,
                SpatialMoves = spatialMoves.AsParallelWriter()
            }.Schedule(sources, batch, chain);
            chain = new ReseatGridJob { Grid = grid, Moves = gridMoves }.Schedule(chain);
            var buildProxies = new BuildProxiesJob
            {
                Entities = GetEntityTypeHandle(),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Bodies = GetComponentTypeHandle<C3UnitCollisionBody>(true),
                Activities = GetComponentTypeHandle<C3UnitActivity>(true),
                Unplayable = GetComponentTypeHandle<C3MissionUnplayable>(true),
                Entries = grid.Entries,
                Proxies = proxies
            };
            chain = sequential
                ? buildProxies.Schedule(collidable, chain)
                : buildProxies.ScheduleParallel(collidable, chain);
            var solve = new SolveCollisionJob
            {
                Entities = sources.AsDeferredJobArray(), Snapshot = snapshot,
                Proxies = proxies,
                Dirty = GetComponentLookup<C3UnitCollisionDirty>(true),
                Corrections = corrections, Scans = scans, Counts = threadCounts, Scratch = scratch,
                Traversals = traversals, Map = map, DynamicTags = tags,
                Waypoints = GetBufferLookup<C3NavigationWaypoint>(true),
                Wake = true, WakeSet = wakeSet.AsParallelWriter(), WakeQueue = wakeQueue.AsParallelWriter(),
                Contacts = contacts.AsParallelWriter(),
                ContactShapes = contactShapes,
                ProfileDetails = ProfilePerUnitCosts, CombatRuntimes = GetComponentLookup<C3CombatRuntime>(true),
                Diplomacy = diplomacyMasks.IsEmpty ? default
                    : new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(diplomacyMasks.GetSingletonEntity(), true))
            };
            // Solve dirty units and wake their idle overlaps during the same
            // scan. Woken units solve once against these unchanged poses too.
            chain = solve.Schedule(sources, batch, chain);
            chain = new CollectWokenJob { Queue = wakeQueue, Woken = woken }.Schedule(chain);
            solve.Entities = woken.AsDeferredJobArray();
            solve.Wake = false;
            chain = solve.Schedule(woken, batch, chain);

            var commit = new CommitUnitsJob
            {
                Entities = sources.AsDeferredJobArray(), Corrections = corrections, Snapshot = snapshot,
                Ground = SystemAPI.TryGetSingleton(out C3CombatTerrain terrain) ? terrain.Blob : default,
                Dirty = GetComponentLookup<C3UnitCollisionDirty>(), Poses = GetBufferLookup<C3PoseFacingRequest>(),
                Avoidance = GetComponentLookup<C3UnitAvoidanceState>(),
                FastAvoid = new C3UnitFastAvoid
                {
                    External = GetComponentLookup<C3UnitExternalWaypoint>(), Map = map, DynamicTags = tags,
                    Traversals = traversals, Waypoints = GetBufferLookup<C3NavigationWaypoint>(true),
                    Cursors = GetComponentLookup<C3NavigationWaypointCursor>(true)
                },
                SpatialEntries = SpatialIndex.Grid.entries, SpatialMoves = spatialMoves.AsParallelWriter(),
                GridMoves = gridMoves.AsParallelWriter(), PushedUnits = pushedUnits.AsParallelWriter(),
                ProfileDetails = ProfilePerUnitCosts
            };
            chain = commit.Schedule(sources, batch, chain);
            commit.Entities = woken.AsDeferredJobArray();
            chain = commit.Schedule(woken, batch, chain);
            chain = new CommitGridMovesJob { Grid = grid, GridMoves = gridMoves }.Schedule(chain);
            chain = SpatialIndex.Grid.ScheduleMoves(spatialMoves, chain);
            chain = World.GetExistingSystemManaged<C3UnitSystem>().ScheduleCollisionCorrections(pushedUnits, chain);
            Dependency = chain;
            chain.Complete();
            ActiveUnits = sources.Length + woken.Length;
            foreach (var counters in threadCounts)
            {
                CandidateVisits += counters.Visits;
                Responses += counters.Responses;
            }
            SolverCountsMarker.Begin(ActiveUnits, CandidateVisits, Responses);
            SolverCountsMarker.End();
        }

        private void RefreshWallGrid()
        {
            int version = EntityManager.GetComponentOrderVersion<C3WallPiece>();
            // Editor moves mark the wall's chunk structurally when they reseat
            // its other static indexes. Death drops the contact when life settles.
            if (version == wallMembershipVersion) return;
            WallIndexMaintenancePasses++;
            wallMembershipVersion = version;

            if (!wallCenters.IsEmpty)
            {
                removedWalls.Clear();
                removedWalls.Capacity = math.max(removedWalls.Capacity, wallCenters.Count());
                new FindRemovedMembersJob
                {
                    Entries = wallGrid.Entries, Mask = changedWalls.GetEntityQueryMask(), Removed = removedWalls
                }.Run();
                foreach (var removed in removedWalls)
                    RemoveWall(removed);
            }
            if (changedWalls.IsEmpty) return;
            changedWalls.CompleteDependency();
            using var pieces = changedWalls.ToEntityArray(Allocator.Temp);
            int capacity = wallCenters.Count() + pieces.Length;
            wallGrid.EnsureCapacity(capacity);
            wallCenters.Capacity = math.max(wallCenters.Capacity, capacity);
            foreach (Entity entity in pieces)
            {
                float radius = EntityManager.GetComponentData<C3LifeState>(entity).IsAlive
                    ? WallRadius(EntityManager.GetComponentData<WorldContentReference>(entity).Id)
                    : 0f;
                if (radius <= 0f)
                {
                    ForgetWallContact(entity);
                    continue;
                }
                float2 center = EntityManager.GetComponentData<LocalTransform>(entity).Position.xz;
                var id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id;
                // The avoidance reach can exceed one cell, but the wall itself
                // still occupies one piece's cell. Dense walls need fine cells
                // so distant pieces in a coarse bucket cannot hide the contact.
                var next = C3UnitCollisionGrid.Entry.At(entity, id.Value, center,
                    radius * WallAvoidReachFactor, forceFineCell: true);
                bool moved = wallGrid.HasMoved(next);
                if (moved) wallGrid.Move(next);
                if (!moved && wallCenters.TryGetValue(entity, out float2 previous) && math.all(center == previous))
                    continue;
                wallCenters[entity] = center;
                WakeWallNeighbours(center, radius);
            }
        }

        internal void ForgetWallContact(Entity entity)
        {
            if (wallGrid.Entries.TryGetValue(entity, out var entry))
                RemoveWall(entry);
        }

        private void RemoveWall(C3UnitCollisionGrid.Entry entry)
        {
            wallGrid.Remove(entry);
            wallCenters.Remove(entry.Member.Entity);
        }

        private float WallRadius(ContentId id)
        {
            if (wallRadii.TryGetValue(id, out float radius)) return radius;
            string content = C3WorldCatalogAccess.NamedIds(EntityManager).Content(id).Value;
            var construction = C3WorldCatalogAccess.Get(EntityManager).Construction;
            radius = construction.TryGetWallPiece(content[(content.LastIndexOf('/') + 1)..], out var piece)
                ? piece.ContactRadius : 0f;
            wallRadii.Add(id, radius);
            return radius;
        }

        private void WakeWallNeighbours(float2 center, float radius)
        {
            var cells = SpatialIndex.Grid.cells;
            var range = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(center - radius, center + radius);
            var mask = collidable.GetEntityQueryMask();
            for (int row = range.Minimum.y; row <= range.Maximum.y; row++)
            for (int column = range.Minimum.x; column <= range.Maximum.x; column++)
            {
                if (!cells.TryGetValue(C3UnitSpatialGrid.CellKey(new int2(column, row)), out var cell)) continue;
                foreach (Entity unit in cell)
                {
                    if (!mask.MatchesIgnoreFilter(unit) || !EntityManager.HasComponent<C3UnitCollisionDirty>(unit) ||
                        EntityManager.IsComponentEnabled<C3UnitCollisionDirty>(unit) ||
                        EntityManager.GetComponentData<C3UnitNavigationTraversal>(unit).Kind != C3NavigationTraversalKind.Land)
                        continue;
                    var body = EntityManager.GetComponentData<C3UnitCollisionBody>(unit);
                    float reach = radius + body.Radius;
                    if (body.CanMove && math.distancesq(center, EntityManager.GetComponentData<LocalTransform>(unit).Position.xz) <
                        reach * reach)
                        MarkDirty(unit);
                }
            }
        }

        private void SynchronizeMembership(ContactGeometry contactShapes)
        {
            int count = collidable.CalculateEntityCount();
            gridMoves.Clear();
            gridMoves.Capacity = math.max(gridMoves.Capacity, count);
            var collect = new FindNewMembersJob
            {
                Entities = GetEntityTypeHandle(),
                Identities = GetComponentTypeHandle<WorldEntityIdentity>(true),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Bodies = GetComponentTypeHandle<C3UnitCollisionBody>(true),
                Owners = GetComponentTypeHandle<WorldEntityOwner>(true),
                ContactShapes = contactShapes,
                Entries = grid.Entries,
                Added = gridMoves.AsParallelWriter()
            };
            if (C3SimulationDeterminism.ForceSequential(EntityManager)) collect.Run(collidable);
            else collect.ScheduleParallel(collidable, Dependency).Complete();

            if (memberCount + gridMoves.Length != count)
            {
                using var removed = new NativeList<C3UnitCollisionGrid.Entry>(grid.Entries.Count(), Allocator.TempJob);
                new FindRemovedMembersJob
                {
                    Entries = grid.Entries, Mask = collidable.GetEntityQueryMask(), Removed = removed
                }.Run();
                if (removed.Length != 0)
                {
                    new RemoveMembersJob { Grid = grid, Removed = removed.AsArray() }.Run();
                }
            }

            grid.EnsureCapacity(count);
            if (gridMoves.Length != 0)
            {
                MoveGrid();
                foreach (var entry in gridMoves) MarkDirty(entry.Member.Entity);
            }
            memberCount = count;
        }

        [BurstCompile]
        private struct FindRemovedMembersJob : IJob
        {
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitCollisionGrid.Entry> Entries;
            public EntityQueryMask Mask;
            public NativeList<C3UnitCollisionGrid.Entry> Removed;
            public void Execute()
            {
                foreach (var entry in Entries)
                    if (!Mask.MatchesIgnoreFilter(entry.Key)) Removed.AddNoResize(entry.Value);
            }
        }

        [BurstCompile]
        private struct RemoveMembersJob : IJob
        {
            public C3UnitCollisionGrid Grid;
            [ReadOnly] public NativeArray<C3UnitCollisionGrid.Entry> Removed;
            public void Execute()
            {
                for (int index = 0; index < Removed.Length; index++)
                    Grid.Remove(Removed[index]);
            }
        }

        [BurstCompile]
        private struct FindNewMembersJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            public ContactGeometry ContactShapes;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitCollisionGrid.Entry> Entries;
            public NativeList<C3UnitCollisionGrid.Entry>.ParallelWriter Added;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3UnitCollisionBody> bodies = chunk.GetNativeArray(ref Bodies);
                bool hasOwners = chunk.Has(ref Owners);
                NativeArray<WorldEntityOwner> owners = hasOwners ? chunk.GetNativeArray(ref Owners) : default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    Entity entity = entities[index];
                    if (Entries.ContainsKey(entity)) continue;
                    uint owner = hasOwners ? owners[index].SlotId.Value : C3UnitCollisionGrid.NoOwner;
                    var body = bodies[index];
                    Added.AddNoResize(C3UnitCollisionGrid.Entry.At(
                        entity,
                        identities[index].Id.Value,
                        transforms[index].Position.xz,
                        ContactShapes.GridRadius(entity, owner, in body),
                        owner));
                }
            }
        }

        private void MoveGrid()
        {
            new MoveGridJob { Grid = grid, Moves = gridMoves.AsArray() }.Run();
        }

        internal FixedList4096Bytes<Entity> CollisionNeighbours(Entity entity, float2 position, float radius) =>
            grid.Neighbours(position, radius,
                EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                SystemAPI.GetSingleton<C3SimulationClock>().Tick);

        internal void MarkDirty(Entity entity)
        {
            if (EntityManager.HasComponent<C3UnitCollisionDirty>(entity))
                EntityManager.SetComponentEnabled<C3UnitCollisionDirty>(entity, true);
        }

        internal void ResolveProductionBirthContact(float3 position, C3UnitCollisionBody body)
        {
            Dependency.Complete();
            var candidates = grid.Neighbours(position.xz, body.Radius, 0, SystemAPI.GetSingleton<C3SimulationClock>().Tick);
            var map = SystemAPI.GetSingleton<C3NavigationMap>().Blob;
            var tags = World.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags;
            var mask = collidable.GetEntityQueryMask();
            int responses = 0;
            foreach (Entity target in candidates)
            {
                if (!mask.MatchesIgnoreFilter(target) ||
                    EntityManager.GetComponentData<C3UnitActivity>(target).Kind == C3UnitActivityKind.Building) continue;
                var targetBody = EntityManager.GetComponentData<C3UnitCollisionBody>(target);
                var transform = EntityManager.GetComponentData<LocalTransform>(target);
                var poses = EntityManager.GetBuffer<C3PoseFacingRequest>(target);
                for (int index = poses.Length - 1; index >= 0; index--)
                    if (poses[index].SetPosition != 0) { transform.Position = poses[index].Position; break; }
                var traversal = EntityManager.GetComponentData<C3UnitNavigationTraversal>(target);
                float2 from = transform.Position.xz;
                if (!C3UnitCollisionResolution.ApplyBirthContact(ref map.Value, tags, position, body,
                    ref transform, targetBody, C3NavigationTraversalProfileResolver.Resolve(traversal.Kind))) continue;
                if (SystemAPI.TryGetSingleton(out C3CombatTerrain ground))
                    C3UnitCollisionResolution.FollowSurface(ref transform.Position, from, traversal.Kind, ref ground.Blob.Value, ref map.Value);
                C3PoseCommands.Teleport(EntityManager, target, transform.Position);
                World.GetExistingSystemManaged<C3UnitSystem>()?.QueuePositionCommit(target);
                SpatialIndex.Update(target, transform, targetBody);
                MarkDirty(target);
                if (++responses == MaximumResponses) break;
            }
        }
    }
}
