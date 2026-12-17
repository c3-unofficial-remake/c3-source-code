// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitCollisionSystem))]
    [UpdateAfter(typeof(C3UnitSpatialIndexSystem))]
    [UpdateAfter(typeof(C3CombatDecisionSystem))]
    [UpdateAfter(typeof(C3ServerSettleSystemGroup))]
    public partial class C3IdleDisperseSystem : SystemBase, IC3SnapshotSection
    {
        private static readonly ProfilerMarker UpdateMarker = new("C3.IdleDisperse");
        private static readonly ProfilerCounterValue<int> Checks = new(
            ProfilerCategory.Scripts, "C3 Idle Disperse Checks",
            ProfilerMarkerDataUnit.Count, ProfilerCounterOptions.FlushOnEndOfFrame |
            ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerCounterValue<int> Moves = new(
            ProfilerCategory.Scripts, "C3 Idle Disperse Moves",
            ProfilerMarkerDataUnit.Count, ProfilerCounterOptions.FlushOnEndOfFrame |
            ProfilerCounterOptions.ResetToZeroOnFlush);
        private readonly C3IdleDisperseGrid grid = new();
        private NativeQueue<Entity> dueChecks;
        private EntityQuery units;
        private EntityQuery destroyed;
        private ComponentLookup<C3IdleDisperseState> states;
        private ComponentLookup<C3IdleDisperseCell> cells;
        private ComponentLookup<LocalTransform> transforms;
        private ComponentLookup<C3UnitCollisionBody> bodies;
        private ComponentLookup<C3UnitActivity> activities;
        private ComponentLookup<C3SquadRuntime> squads;
        private BufferLookup<C3UnitOrder> orders;
        private BufferLookup<C3OrderRequest> orderRequests;
        private BufferLookup<C3NavigationRequest> navigationRequests;
        private BufferLookup<C3ActivityRequest> activityRequests;
        private C3UnitCollisionSystem collision;

        // Units the editor disabled stand nowhere: their cells free now, as a
        // destroyed unit's do, and they sample afresh once enabled.
        internal void Release(NativeArray<Entity> entities)
        {
            var wanted = new System.Collections.Generic.HashSet<Entity>();
            var chunks = new System.Collections.Generic.HashSet<ArchetypeChunk>();
            foreach (Entity entity in entities)
            {
                wanted.Add(entity);
                chunks.Add(EntityManager.GetChunk(entity));
            }
            EntityTypeHandle entityHandle = EntityManager.GetEntityTypeHandle();
            var cellHandle = EntityManager.GetComponentTypeHandle<C3IdleDisperseCell>(false);
            foreach (ArchetypeChunk chunk in chunks)
            {
                if (!chunk.Has(ref cellHandle)) continue;
                NativeArray<Entity> chunkEntities = chunk.GetNativeArray(entityHandle);
                NativeArray<C3IdleDisperseCell> chunkCells = chunk.GetNativeArray(ref cellHandle);
                for (int slot = 0; slot < chunk.Count; slot++)
                {
                    if (!wanted.Contains(chunkEntities[slot]) || !chunkCells[slot].IsRegistered) continue;
                    grid.Remove(chunkCells[slot].Coordinates);
                    chunkCells[slot] = new C3IdleDisperseCell { Coordinates = new int2(-1) };
                }
            }
        }

        protected override void OnCreate()
        {
            units = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3IdleDisperseState>()
                .WithAll<C3UnitActivity, C3LifeState, C3UnitCollisionBody,
                    C3UnitNavigationTraversal, LocalTransform>()
                .WithAll<WorldEntityIdentity>()
                .Build(this);
            destroyed = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3IdleDisperseCell>()
                .WithNone<C3IdleDisperseState>()
                .Build(this);
            dueChecks = new NativeQueue<Entity>(Allocator.Persistent);
            RequireForUpdate<C3SimulationClock>();
            RequireForUpdate<C3NavigationMap>();
            collision = World.GetExistingSystemManaged<C3UnitCollisionSystem>();
        }

        protected override void OnDestroy()
        {
            dueChecks.Dispose();
        }

        // Checks wait in the queue across ticks under the per-tick budget.
        public string SnapshotSection => "idle-disperse";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            using NativeArray<Entity> due = dueChecks.ToArray(Allocator.Temp);
            List<SavedCheck> checks = new(due.Length);
            foreach (Entity entity in due)
            {
                if (writer.Holds(entity)) checks.Add(new SavedCheck { Unit = entity });
            }

            writer.Rows("due", checks.ToArray());
            // Destroyed occupants can await cleanup throughout an editor
            // pause; their standing counts must not outlive them in a save.
            Dictionary<int2, int> omitted = new();
            using (NativeArray<Entity> pending = destroyed.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in pending)
                {
                    C3IdleDisperseCell cell = EntityManager.GetComponentData<C3IdleDisperseCell>(entity);
                    if (writer.Holds(entity) || !cell.IsRegistered) continue;
                    omitted.TryGetValue(cell.Coordinates, out int count);
                    omitted[cell.Coordinates] = count + 1;
                }
            }
            List<SavedCell> cells = new(grid.Occupancy.Count);
            foreach (KeyValuePair<int2, int> cell in grid.Occupancy)
            {
                omitted.TryGetValue(cell.Key, out int count);
                int standing = cell.Value - count;
                if (standing > 0) cells.Add(new SavedCell { Cell = cell.Key, Standing = standing });
            }
            writer.SortedRows("occupancy", cells.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            dueChecks.Clear();
            foreach (SavedCheck check in reader.Rows<SavedCheck>("due")) dueChecks.Enqueue(check.Unit);
            grid.Occupancy.Clear();
            foreach (SavedCell cell in reader.Rows<SavedCell>("occupancy"))
            {
                if (!grid.Occupancy.TryAdd(cell.Cell, cell.Standing))
                    throw new System.IO.InvalidDataException("A disperse cell is saved twice.");
            }
        }

        [C3SnapshotRow("idle-disperse-check")]
        private struct SavedCheck
        {
            public Entity Unit;
        }

        [C3SnapshotRow("idle-disperse-cell-occupancy")]
        internal struct SavedCell
        {
            public int2 Cell;
            public int Standing;
        }

        protected override void OnUpdate()
        {
            using var scope = UpdateMarker.Auto();
            if (!destroyed.IsEmpty)
            {
                using NativeArray<Entity> entities = destroyed.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in entities)
                {
                    C3IdleDisperseCell cell = EntityManager.GetComponentData<
                        C3IdleDisperseCell>(entity);
                    if (cell.IsRegistered)
                    {
                        grid.Remove(cell.Coordinates);
                    }
                    EntityManager.RemoveComponent<C3IdleDisperseCell>(entity);
                }
            }

            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            Dependency = new TrackStandingJob
            {
                Tick = clock.Tick,
                TicksPerSecond = clock.TicksPerSecond,
                Entities = GetEntityTypeHandle(),
                States = GetComponentTypeHandle<C3IdleDisperseState>(false),
                Activities = GetComponentTypeHandle<C3UnitActivity>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Bodies = GetComponentTypeHandle<C3UnitCollisionBody>(true),
                Traversals = GetComponentTypeHandle<C3UnitNavigationTraversal>(true),
                Identities = GetComponentTypeHandle<WorldEntityIdentity>(true),
                Goals = GetComponentTypeHandle<C3NavigationGoal>(true),
                BirthCorridors = GetComponentTypeHandle<C3ExitCorridor>(true),
                Interiors = GetComponentTypeHandle<C3Interior>(true),
                MineCorridors = GetComponentTypeHandle<C3MineCorridor>(true),
                DueChecks = dueChecks.AsParallelWriter()
            }.ScheduleParallel(units, Dependency);
            Dependency.Complete();

            states = GetComponentLookup<C3IdleDisperseState>();
            cells = GetComponentLookup<C3IdleDisperseCell>();
            transforms = GetComponentLookup<LocalTransform>(true);
            bodies = GetComponentLookup<C3UnitCollisionBody>(true);
            activities = GetComponentLookup<C3UnitActivity>(true);
            squads = GetComponentLookup<C3SquadRuntime>(true);
            orders = GetBufferLookup<C3UnitOrder>(true);
            orderRequests = GetBufferLookup<C3OrderRequest>();
            navigationRequests = GetBufferLookup<C3NavigationRequest>(true);
            activityRequests = GetBufferLookup<C3ActivityRequest>(true);

            C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
            C3NavigationDynamicTags tags = World.GetExistingSystemManaged<
                C3NavigationObstacleSystem>().DynamicTags;
            // Spread expensive decisions across ticks, including a synchronized
            // wave after loading. The budget scales with the live unit count.
            int budget = math.max(256, (int)math.ceil(
                units.CalculateEntityCount() / (3f * clock.TicksPerSecond)));
            for (int index = 0; index < budget && dueChecks.TryDequeue(out Entity entity);
                 index++)
            {
                if (!states.HasComponent(entity))
                {
                    continue;
                }

                C3IdleDisperseState state = states[entity];
                state.CheckQueued = false;
                state.NextCheckTick = clock.Tick + state.IntervalTicks;
                Checks.Value++;
                UpdateOccupancy(entity, state, clock, ref map.Blob.Value);
                if (CanDisperse(entity, state, clock) &&
                    HasStandingCrowd(entity, clock, ref map.Blob.Value) &&
                    grid.TryFindDestination(ref map.Blob.Value, tags,
                        transforms[entity].Position.xz,
                        ref state.Random, out float2 destination))
                {
                    // This is an ordinary autonomous order, consumed next tick.
                    // Later player requests retain their usual queue semantics.
                    orderRequests[entity].Add(new C3OrderRequest
                    {
                        Kind = C3OrderRequestKind.Apply,
                        QueueMode = C3OrderQueueMode.Append,
                        Order = new C3UnitOrder
                        {
                            Kind = C3UnitOrderKind.Move,
                            Destination = destination,
                            TargetDirection = state.Random.NextFloat2Direction()
                        }
                    });
                    Moves.Value++;
                }
                states[entity] = state;
            }
        }

        private void UpdateOccupancy(Entity entity, C3IdleDisperseState state,
            C3SimulationClock clock, ref C3NavigationMapBlob map)
        {
            C3IdleDisperseCell cell = cells[entity];
            int2 next = new(-1);
            float2 position = transforms[entity].Position.xz;
            if (state.Standing && clock.Tick - state.StandingSinceTick >
                3ul * clock.TicksPerSecond &&
                C3NavigationMapQueries.TryWorldToCell(ref map,
                    new float3(position.x, 0f, position.y), out _))
            {
                next = C3IdleDisperseGrid.Cell(position,
                    new float2(map.Width, map.Height) * map.CellSize * 0.5f);
            }
            if (math.all(next == cell.Coordinates))
            {
                return;
            }
            if (cell.IsRegistered)
            {
                grid.Remove(cell.Coordinates);
            }
            cell.Coordinates = next;
            if (cell.IsRegistered)
            {
                grid.Add(next);
            }
            cells[entity] = cell;
        }

        private bool CanDisperse(Entity entity, C3IdleDisperseState state,
            C3SimulationClock clock) =>
            state.Standing && clock.Tick - state.StandingSinceTick > clock.TicksPerSecond &&
            activities[entity].Kind == C3UnitActivityKind.Idle &&
            (!squads.HasComponent(entity) || squads[entity].SquadId == 0) &&
            orders[entity].Length == 0 &&
            orderRequests[entity].Length == 0 &&
            navigationRequests[entity].Length == 0 &&
            activityRequests[entity].Length == 0;

        private bool HasStandingCrowd(Entity entity,
            C3SimulationClock clock, ref C3NavigationMapBlob map)
        {
            float2 position = transforms[entity].Position.xz;
            C3UnitCollisionBody body = bodies[entity];
            // Approximate the original's crowd admission with the collision diameter.
            // The 0.8-unit occupancy cell size is not a neighbor distance: using
            // it here counts correctly spaced infantry formations as crowds.
            float radius = body.BroadphaseRadius * 2f;
            int2 cell = C3IdleDisperseGrid.Cell(position,
                new float2(map.Width, map.Height) * map.CellSize * 0.5f);
            // Sampled occupancy cheaply rejects sparse areas. New crowds may
            // wait one extra sampling interval before their first dispersal.
            if (!grid.HasCrowd(cell, radius, cells[entity].IsRegistered ? 5 : 4))
            {
                return false;
            }
            int standing = 0;
            var candidates = collision.CollisionNeighbours(entity, position, radius);
            foreach (Entity neighbor in candidates)
            {
                if (neighbor == entity ||
                    !states.HasComponent(neighbor))
                {
                    continue;
                }
                C3IdleDisperseState state = states[neighbor];
                if (!state.Standing || clock.Tick - state.StandingSinceTick <
                    3ul * clock.TicksPerSecond)
                {
                    continue;
                }
                float2 other = transforms[neighbor].Position.xz;
                C3UnitCollisionBody otherBody = bodies[neighbor];
                float2 delta = math.abs(position - other);
                float extent = body.BroadphaseRadius + otherBody.BroadphaseRadius;
                if (delta.x >= extent || delta.y >= extent)
                {
                    continue;
                }
                standing++;
                if (standing >= 4)
                {
                    return true;
                }
            }
            return false;
        }

        [BurstCompile]
        private struct TrackStandingJob : IJobChunk
        {
            public ulong Tick;
            public uint TicksPerSecond;
            [ReadOnly] public EntityTypeHandle Entities;
            public ComponentTypeHandle<C3IdleDisperseState> States;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentTypeHandle<C3UnitNavigationTraversal> Traversals;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<C3NavigationGoal> Goals;
            [ReadOnly] public ComponentTypeHandle<C3ExitCorridor> BirthCorridors;
            [ReadOnly] public ComponentTypeHandle<C3Interior> Interiors;
            [ReadOnly] public ComponentTypeHandle<C3MineCorridor> MineCorridors;
            public NativeQueue<Entity>.ParallelWriter DueChecks;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3IdleDisperseState> states = chunk.GetNativeArray(ref States);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Lives);
                NativeArray<C3UnitCollisionBody> bodies = chunk.GetNativeArray(ref Bodies);
                NativeArray<C3UnitNavigationTraversal> traversals = chunk.GetNativeArray(ref Traversals);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                bool hasGoals = chunk.Has(ref Goals);
                EnabledMask goalMask = hasGoals ? chunk.GetEnabledMask(ref Goals) : default;
                bool corridorBlocked = chunk.Has(ref BirthCorridors) ||
                    chunk.Has(ref Interiors) ||
                    chunk.Has(ref MineCorridors);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    C3IdleDisperseState state = states[index];
                    if (state.IntervalTicks == 0)
                    {
                        // By identity, not the Entity: entity indices differ between
                        // runs of the same match.
                        ulong id = identities[index].Id.Value;
                        uint seed = math.hash(new uint2((uint)id, (uint)(id >> 32)));
                        state.Random = new Random(math.max(1u, seed));
                        state.IntervalTicks = (uint)math.ceil(
                            (3.075f + state.Random.NextFloat()) * TicksPerSecond);
                        state.NextCheckTick = Tick +
                            (uint)(state.Random.NextFloat() * 3.075f * TicksPerSecond);
                    }
                    bool standing = !corridorBlocked &&
                        lives[index].IsAlive && bodies[index].CanMove &&
                        traversals[index].Kind == C3NavigationTraversalKind.Land &&
                        activities[index].Kind == C3UnitActivityKind.Idle &&
                        (!hasGoals || !goalMask.GetBit(index));
                    if (standing != state.Standing)
                    {
                        state.Standing = standing;
                        state.StandingSinceTick = Tick;
                    }
                    if (Tick >= state.NextCheckTick && !state.CheckQueued)
                    {
                        state.CheckQueued = true;
                        DueChecks.Enqueue(entities[index]);
                    }
                    states[index] = state;
                }
            }
        }
    }
}
