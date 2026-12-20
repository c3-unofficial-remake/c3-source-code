// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3ConstructionSystem))]
    public partial class C3UnitSystem : SystemBase
    {
        private static readonly ProfilerMarker MovementMarker = new("C3.Unit.Movement");
        private static readonly ProfilerMarker UpdateMarker =
            new("C3.Unit");
        private static readonly ProfilerCounterValue<int> LocomotionMovers =
            new(
                ProfilerCategory.Scripts,
                "C3 Unit Movers",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private EntityQuery movers;
        private EntityQuery untrackedMovers;
        private EntityQueryMask ordinaryMotion;
        private EntityQuery facingRequests;
        private EntityQuery combatOutboxes;
        private EntityQuery activityRequesters;
        private EntityQuery navigationRequesters;
        private EntityQuery navigationGoals;
        private NativeQueue<C3MoveCompletion> completedMoveOrders;
        private NativeQueue<ActivityChange> activityChanges;
        private NativeList<Entity> pendingPositionCommits;
        // Writers wake publication; replication retires a settled walker
        // only after evaluating its final pose.
        internal NativeParallelHashSet<Entity> MovementActive;
        private int movementActiveBound;
        private bool movementActiveStale = true;

        private struct ActivityChange
        {
            public Entity Entity;
            public C3UnitActivityKind Kind;
        }

        // The units whose steps authority holds to the terrain: none walking
        // an authored corridor or inside a building.
        internal static EntityQueryMask OrdinaryMotion(SystemBase system) =>
            new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Unit>()
                .WithNone<C3Interior, C3MineCorridor, C3TransportCorridor, C3ExitCorridor>()
                .Build(system).GetEntityQueryMask();

        protected override void OnCreate()
        {
            ordinaryMotion = OrdinaryMotion(this);
            movers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<
                    C3Unit,
                    C3NavigationGoal,
                    C3NavigationPathQueryResult,
                    C3UnitActivity>()
                .WithAllRW<LocalTransform>()
                .WithAllRW<C3NavigationWaypointCursor>()
                .WithAllRW<C3NavigationWaypoint>()
                .WithAllRW<C3NavigationTerrainStall>()
                .WithAll<
                    C3UnitOrderRevision,
                    C3UnitLocomotion,
                    C3UnitNavigationTraversal,
                    C3NavigationRequest,
                    C3OrderRequest>()
                .WithPresentRW<C3UnitExternalWaypoint>()
                .WithPresentRW<C3UnitCollisionDirty>()
                .WithPresentRW<C3ActivityReplication>()
                .WithPresent<C3NavigationPathRequest>()
                .Build(this);
            untrackedMovers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Unit, C3NavigationWaypointCursor>()
                .WithNone<C3NavigationTerrainStall>()
                .Build(this);
            facingRequests = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3PoseFacingRequest,
                    LocalTransform>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            combatOutboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            activityRequesters = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ActivityRequest, C3UnitActivity>()
                .Build(this);
            navigationRequesters = GetEntityQuery(ComponentType.ReadWrite<C3NavigationRequest>());
            navigationGoals = GetEntityQuery(typeof(C3Unit), typeof(C3NavigationGoal), typeof(C3NavigationGoalPathState));
            completedMoveOrders = new NativeQueue<C3MoveCompletion>(Allocator.Persistent);
            activityChanges = new NativeQueue<ActivityChange>(Allocator.Persistent);
            pendingPositionCommits = new NativeList<Entity>(Allocator.Persistent);
            MovementActive = new NativeParallelHashSet<Entity>(1, Allocator.Persistent);
            RequireForUpdate<C3NavigationMap>();
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnDestroy()
        {
            if (MovementActive.IsCreated) MovementActive.Dispose();
            if (pendingPositionCommits.IsCreated) pendingPositionCommits.Dispose();
            if (completedMoveOrders.IsCreated)
            {
                completedMoveOrders.Dispose();
            }

            if (activityChanges.IsCreated)
            {
                activityChanges.Dispose();
            }
        }

        // Research calls this as it completes, outside this system's update
        // and while paused too, so no speed change waits for a tick.
        internal void ApplySpeedFactor(Entity unit, float intervalFactor)
        {
            C3NationUnit definition = C3WorldCatalogAccess.Get(EntityManager).NationUnits
                .DefinitionAt(EntityManager.GetComponentData<C3NationUnitIndex>(unit));
            if (definition.Definition.UnitMotion is not C3UnitMotionDefinition motion) return;
            Dependency.Complete();
            C3UnitLocomotion locomotion = EntityManager.GetComponentData<C3UnitLocomotion>(unit);
            // Recover the current whole-millisecond intervals before applying
            // the factor, rather than resolving from the unresearched definition.
            float moveInterval = math.round(1000f * motion.MoveDistancePerStep / locomotion.MoveSpeed);
            float turnInterval = math.round(1000f * motion.TurnRadiansPerStep / locomotion.TurnSpeedRadians);
            locomotion.MoveSpeed = 1000f * motion.MoveDistancePerStep /
                math.floor(moveInterval * intervalFactor);
            locomotion.TurnSpeedRadians = 1000f * motion.TurnRadiansPerStep /
                math.floor(turnInterval * intervalFactor);
            EntityManager.SetComponentData(unit, locomotion);
            MovementActive.Add(unit);
            movementActiveBound++;
        }

        internal void TerrainPatched(in C3TerrainPatch patch)
        {
            C3CombatTerrain terrain = SystemAPI.GetSingleton<C3CombatTerrain>();
            using NativeList<C3TerrainPatching.HeightShift> shifts = C3TerrainPatching.GroundShifts(
                EntityManager, ref terrain.Blob.Value, patch);
            foreach (C3TerrainPatching.HeightShift shift in shifts)
            {
                LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(shift.Entity);
                pose.Position.y += shift.Delta;
                EntityManager.SetComponentData(shift.Entity, pose);
            }
        }

        internal static void AlignShipHeights(EntityManager entities)
        {
            using EntityQuery terrain = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            if (!terrain.TryGetSingleton(out C3CombatTerrain combatTerrain)) return;
            ref C3CombatTerrainBlob ground = ref combatTerrain.Blob.Value;
            using EntityQuery ships = entities.CreateEntityQuery(typeof(C3Ship), typeof(LocalTransform));
            using NativeArray<Entity> all = ships.ToEntityArray(Allocator.Temp);
            foreach (Entity ship in all)
            {
                LocalTransform pose = entities.GetComponentData<LocalTransform>(ship);
                float height = ground.ShipHeight(pose.Position.xz);
                if (height == pose.Position.y) continue;
                pose.Position.y = height;
                entities.SetComponentData(ship, pose);
            }
        }

        protected override void OnUpdate()
        {
            using var updateScope = UpdateMarker.Auto();
            // New and restored units alike: the stall count is never saved.
            if (!untrackedMovers.IsEmptyIgnoreFilter)
            {
                EntityManager.AddComponent<C3NavigationTerrainStall>(untrackedMovers);
            }
            C3NavigationMap navigationMap =
                SystemAPI.GetSingleton<C3NavigationMap>();
            C3NavigationDynamicTags dynamicTags = World
                .GetExistingSystemManaged<C3NavigationObstacleSystem>()
                .DynamicTags;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            int facingCount = facingRequests.CalculateEntityCount();
            int moverCount = movers.CalculateEntityCount();
            movementActiveStale = true;
            EnsureMovementActiveCapacity(math.max(facingCount, moverCount));
            Entity outbox = combatOutboxes.CalculateEntityCount() == 1
                ? combatOutboxes.GetSingletonEntity()
                : Entity.Null;
            float maximumDeltaTime = clock.TicksPerSecond == 0
                ? 0f
                : 1f / clock.TicksPerSecond;
            LocomotionMovers.Value += moverCount;
            C3CombatDecisionSystem combatDecision = World
                .GetExistingSystemManaged<C3CombatDecisionSystem>();
            bool sequential = C3SimulationDeterminism.ForceSequential(EntityManager);
            // Chain navigation requests, activities, facing and locomotion in
            // one job graph so worker threads stay busy with one sync barrier.
            Dependency = C3NavigationState.ScheduleRequests(this, navigationRequesters, navigationGoals, Dependency);
            Dependency = C3ActivityState.Schedule(EntityManager, activityRequesters, clock.Tick, Dependency);
            var applyFacing = new ApplyFacingRequestsJob
            {
                Entities = GetEntityTypeHandle(),
                Transforms = GetComponentTypeHandle<LocalTransform>(false),
                Requests = GetBufferTypeHandle<C3PoseFacingRequest>(false),
                CollisionDirty = GetComponentTypeHandle<C3UnitCollisionDirty>(false),
                MovementActive = MovementActive.AsParallelWriter()
            };
            Dependency = sequential
                ? applyFacing.Schedule(facingRequests, Dependency)
                : applyFacing.ScheduleParallel(facingRequests, Dependency);
            using var movementScope = MovementMarker.Auto();
            Dependency = new UnitMovementJob
            {
                // The server simulation is tick-based. A stalled/editor frame
                // must not turn into a multi-second movement step and teleport
                // units to a distant waypoint; catch-up is handled by the
                // fixed-rate simulation group one tick at a time.
                DeltaTime = math.min(
                    math.max(0f, SystemAPI.Time.DeltaTime),
                    maximumDeltaTime),
                NavigationMap = navigationMap.Blob,
                Ground = SystemAPI.TryGetSingleton(out C3CombatTerrain terrain) ? terrain.Blob : default,
                DynamicTags = dynamicTags,
                Tick = clock.Tick,
                AnimationCycles = GetComponentLookup<C3AnimationRuntime>(true),
                Catalog = SystemAPI.TryGetSingleton(out C3NationUnitCatalogReference catalog) ? catalog.Blob : default,
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Squads = GetComponentLookup<C3SquadRuntime>(true),
                Orders = GetBufferLookup<C3UnitOrder>(true),
                Avoidance = GetComponentLookup<C3UnitAvoidanceState>(true),
                Bodies = GetComponentLookup<C3UnitCollisionBody>(true),
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                OrdinaryMotion = ordinaryMotion,
                CombatDecisionQueued = GetComponentLookup<
                    C3CombatDecisionQueued>(),
                DecisionWriter = combatDecision.DecisionWriter,
                CompletedMoveWriter = completedMoveOrders.AsParallelWriter(),
                ActivityWriter = activityChanges.AsParallelWriter(),
                MovementActive = MovementActive.AsParallelWriter()
            }.ScheduleParallel(movers, Dependency);

            // Keep the unit marker an honest end-to-end wall time while Burst
            // executes the per-unit work on worker threads.
            Dependency.Complete();
            pendingPositionCommits.Clear();
            C3OrderState.CompleteHeads(ref CheckedStateRef, completedMoveOrders, outbox);

            if (!activityChanges.IsEmpty())
            {
                new ApplyActivityChangesJob
                {
                    Changes = activityChanges,
                    Activities = GetComponentLookup<C3UnitActivity>(false),
                    Interiors = GetComponentLookup<C3Interior>(true),
                    Replication = GetComponentLookup<C3ActivityReplication>(false)
                }.Run();
            }
        }

        [BurstCompile]
        private struct ApplyActivityChangesJob : IJob
        {
            public NativeQueue<ActivityChange> Changes;
            public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            public ComponentLookup<C3ActivityReplication> Replication;

            public void Execute()
            {
                while (Changes.TryDequeue(out ActivityChange change))
                {
                    Entity entity = change.Entity;
                    if (!Activities.HasComponent(entity)) continue;
                    C3UnitActivityKind kind = Interiors.HasComponent(entity)
                        ? C3UnitActivityKind.Interior
                        : change.Kind;
                    if (Activities[entity].Kind == kind) continue;
                    Activities[entity] = new C3UnitActivity { Kind = kind };
                    if (Replication.HasComponent(entity))
                        Replication.SetComponentEnabled(entity, true);
                }
            }
        }

        // Each request buffer belongs to its unit; the last request wins, as
        // the original's pose commands overwrite each other within a tick.
        [BurstCompile]
        private struct ApplyFacingRequestsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            public ComponentTypeHandle<LocalTransform> Transforms;
            public BufferTypeHandle<C3PoseFacingRequest> Requests;
            public ComponentTypeHandle<C3UnitCollisionDirty> CollisionDirty;
            public NativeParallelHashSet<Entity>.ParallelWriter MovementActive;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var allRequests = chunk.GetBufferAccessorRW(ref Requests);
                bool hasAny = false;
                for (int i = 0; i < chunk.Count; i++)
                {
                    if (allRequests[i].Length != 0)
                    {
                        hasAny = true;
                        break;
                    }
                }
                if (!hasAny) return;

                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                bool hasDirty = chunk.Has(ref CollisionDirty);
                for (int index = 0; index < chunk.Count; index++)
                {
                    DynamicBuffer<C3PoseFacingRequest> requests = allRequests[index];
                    if (requests.Length == 0) continue;
                    LocalTransform transform = transforms[index];
                    Apply(ref transform, requests[requests.Length - 1]);
                    transforms[index] = transform;
                    requests.Clear();
                    MovementActive.Add(entities[index]);
                    if (hasDirty) chunk.SetComponentEnabled(ref CollisionDirty, index, true);
                }
            }
        }

        private static void Apply(ref LocalTransform transform, in C3PoseFacingRequest request)
        {
            if (request.SetPosition != 0)
            {
                transform.Position = request.Position;
            }

            if (math.lengthsq(request.Direction) <= 0.000001f) return;
            if (request.LimitTurn != 0)
            {
                float2 facing = C3UnitKinematics.Facing(transform.Rotation, new float2(0f, 1f));
                float angle = C3UnitKinematics.SignedTurnAngle(facing, request.Direction);
                float signed = math.clamp(angle, -request.MaximumRadians, request.MaximumRadians);
                transform.Rotation = math.mul(
                    quaternion.RotateY(signed),
                    transform.Rotation);
            }
            else
            {
                transform.Rotation = quaternion.LookRotationSafe(
                    new float3(request.Direction.x, 0f, request.Direction.y),
                    math.up());
            }
        }

        // Room for incoming more active entities. The set's Count walks its
        // free lists, which its removals grow to its size, and several
        // callers a tick each paid that on a big match. It is counted once a
        // tick, at this system's update, or when the bound would outgrow it;
        // between counts each caller adds what it may insert, so the bound
        // only overestimates.
        internal void EnsureMovementActiveCapacity(int incoming)
        {
            if (movementActiveStale || movementActiveBound + incoming > MovementActive.Capacity)
            {
                movementActiveBound = MovementActive.Count();
                movementActiveStale = false;
            }
            movementActiveBound += incoming;
            if (MovementActive.Capacity < movementActiveBound)
                MovementActive.Capacity = math.max(movementActiveBound, MovementActive.Capacity * 2);
        }

        internal void QueuePositionCommit(Entity entity)
        {
            pendingPositionCommits.Add(entity);
        }

        internal void FlushPendingPositionCommits()
        {
            if (pendingPositionCommits.Length == 0) return;
            Dependency.Complete();
            EnsureMovementActiveCapacity(pendingPositionCommits.Length);
            new CommitPendingPositionsJob
            {
                Entities = pendingPositionCommits,
                Transforms = GetComponentLookup<LocalTransform>(),
                Poses = GetBufferLookup<C3PoseFacingRequest>(),
                MovementActive = MovementActive.AsParallelWriter()
            }.Run();
        }

        internal JobHandle ScheduleCollisionCorrections(NativeList<Entity> pushedUnits, JobHandle collision)
        {
            EnsureMovementActiveCapacity(facingRequests.CalculateEntityCount());
            Dependency = new CommitPushedUnitsJob
            {
                Entities = pushedUnits.AsDeferredJobArray(),
                Transforms = GetComponentLookup<LocalTransform>(),
                Poses = GetBufferLookup<C3PoseFacingRequest>(),
                MovementActive = MovementActive.AsParallelWriter()
            }.Schedule(pushedUnits, 64,
                JobHandle.CombineDependencies(Dependency, collision));
            if (pendingPositionCommits.Length != 0)
            {
                Dependency = new CommitPendingPositionsJob
                {
                    Entities = pendingPositionCommits,
                    Transforms = GetComponentLookup<LocalTransform>(),
                    Poses = GetBufferLookup<C3PoseFacingRequest>(),
                    MovementActive = MovementActive.AsParallelWriter()
                }.Schedule(Dependency);
            }
            return Dependency;
        }

        // Interior exits reveal a unit after the ordinary pose pass. Commit
        // its requested pose before visible activity and movement replicate.
        internal void CommitPose(Entity entity)
        {
            Dependency.Complete();
            DynamicBuffer<C3PoseFacingRequest> requests = EntityManager.GetBuffer<C3PoseFacingRequest>(entity);
            LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
            Apply(ref transform, requests[requests.Length - 1]);
            requests.Clear();
            EntityManager.SetComponentData(entity, transform);
            MovementActive.Add(entity);
            movementActiveBound++;
            EntityManager.SetComponentEnabled<C3UnitCollisionDirty>(entity, true);
        }

        // Collision pushes carry a position and may also carry a facing.
        [BurstCompile]
        private struct CommitPushedUnitsJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Transforms;
            [NativeDisableParallelForRestriction] public BufferLookup<C3PoseFacingRequest> Poses;
            public NativeParallelHashSet<Entity>.ParallelWriter MovementActive;

            public void Execute(int index)
            {
                Entity entity = Entities[index];
                DynamicBuffer<C3PoseFacingRequest> requests = Poses[entity];
                if (requests.Length == 0) return;
                C3PoseFacingRequest request = requests[requests.Length - 1];
                if (request.SetPosition == 0) return;
                requests.Clear();
                LocalTransform transform = Transforms[entity];
                Apply(ref transform, request);
                Transforms[entity] = transform;
                MovementActive.Add(entity);
            }
        }

        [BurstCompile]
        private struct CommitPendingPositionsJob : IJob
        {
            public NativeList<Entity> Entities;
            public ComponentLookup<LocalTransform> Transforms;
            public BufferLookup<C3PoseFacingRequest> Poses;
            public NativeParallelHashSet<Entity>.ParallelWriter MovementActive;

            public void Execute()
            {
                for (int index = 0; index < Entities.Length; index++)
                {
                    Entity entity = Entities[index];
                    if (!Poses.HasBuffer(entity) || !Transforms.HasComponent(entity)) continue;
                    DynamicBuffer<C3PoseFacingRequest> requests = Poses[entity];
                    if (requests.Length == 0) continue;
                    C3PoseFacingRequest request = requests[requests.Length - 1];
                    if (request.SetPosition == 0) continue;
                    requests.Clear();
                    LocalTransform transform = Transforms[entity];
                    Apply(ref transform, request);
                    Transforms[entity] = transform;
                    MovementActive.Add(entity);
                }
                Entities.Clear();
            }
        }

        [BurstCompile]
        private partial struct UnitMovementJob : IJobEntity
        {
            // Two cells; three 45-degree turns each way stop short of
            // walking straight back.
            private const float SidestepDistance = 1f;
            private const int SidestepTurns = 3;

            public float DeltaTime;
            [ReadOnly] public BlobAssetReference<C3CombatTerrainBlob> Ground;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob>
                NavigationMap;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;
            public ulong Tick;
            public EntityQueryMask OrdinaryMotion;
            [ReadOnly] public ComponentLookup<C3AnimationRuntime> AnimationCycles;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3SquadRuntime> Squads;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [ReadOnly] public ComponentLookup<C3UnitAvoidanceState> Avoidance;
            [ReadOnly] public ComponentLookup<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [NativeDisableParallelForRestriction]
            public ComponentLookup<C3CombatDecisionQueued>
                CombatDecisionQueued;
            public NativeQueue<Entity>.ParallelWriter DecisionWriter;
            public NativeQueue<C3MoveCompletion>.ParallelWriter CompletedMoveWriter;
            public NativeQueue<ActivityChange>.ParallelWriter ActivityWriter;
            public NativeParallelHashSet<Entity>.ParallelWriter MovementActive;

            private void Execute(
                Entity entity,
                ref LocalTransform transform,
                ref C3NavigationWaypointCursor cursor,
                DynamicBuffer<C3NavigationWaypoint> waypoints,
                DynamicBuffer<C3NavigationRequest> navigationRequests,
                RefRO<C3NavigationGoal> goal,
                ref C3NavigationTerrainStall stall,
                RefRW<C3NavigationPathQueryResult> result,
                in C3UnitLocomotion locomotion,
                in C3UnitNavigationTraversal traversal,
                RefRW<C3UnitExternalWaypoint> externalWaypoint,
                EnabledRefRW<C3NavigationPathQueryResult> resultEnabled,
                EnabledRefRW<C3UnitExternalWaypoint> externalEnabled,
                EnabledRefRW<C3UnitCollisionDirty> collisionDirtyEnabled,
                EnabledRefRO<C3NavigationPathRequest> routeRequested)
            {
                MovementActive.Add(entity);
                bool hasExternalWaypoint = externalEnabled.ValueRO;
                C3UnitOrder order = default;
                if (goal.ValueRO.Kind == C3NavigationGoalKind.Move && Orders.TryGetBuffer(entity, out var orders))
                    C3UnitOrderAccess.TryGet(orders, out order);
                // The order can precede the squad's end-of-tick cell update.
                bool movingToSquadCell = order.FormationDefinitionId != 0 &&
                    Squads.TryGetComponent(entity, out C3SquadRuntime squad) &&
                    squad.SquadId != 0 &&
                    math.distancesq(order.Destination, goal.ValueRO.Destination) < 0.000001f;
                if (!HasPath(result.ValueRO.Status) && routeRequested.ValueRO)
                {
                    AwaitRoute(ref cursor, waypoints, resultEnabled, externalEnabled);
                    return;
                }
                if (!HasPath(result.ValueRO.Status))
                {
                    CompleteMove(
                        ref cursor,
                        waypoints,
                        navigationRequests,
                        goal.ValueRO,
                        false,
                        resultEnabled,
                        externalEnabled,
                        entity,
                        CombatDecisionQueued,
                        DecisionWriter,
                        CompletedMoveWriter,
                        ActivityWriter);
                    return;
                }

                // The weapon goes back to the shoulder before the first step.
                if (C3UnitDeparture.Held(AnimationCycles, entity))
                {
                    return;
                }

                // A move that collision stops short of its end point ends. A
                // ship at a point another hull holds would otherwise circle it.
                bool missedLanding = false;
                if (goal.ValueRO.Kind == C3NavigationGoalKind.Move &&
                    cursor.Index < waypoints.Length &&
                    Avoidance.TryGetComponent(entity, out C3UnitAvoidanceState avoidance) &&
                    avoidance.HeldDestinationTick == Tick &&
                    math.distancesq(avoidance.HeldDestination, waypoints[waypoints.Length - 1].Position) < 0.000001f)
                {
                    missedLanding = order.IsLanding &&
                        math.distancesq(transform.Position.xz, avoidance.HeldDestination) >
                            locomotion.ArrivalDistance * locomotion.ArrivalDistance;
                    cursor.Index = waypoints.Length;
                    hasExternalWaypoint = false;
                }

                var path = new NavigationPath
                {
                    Waypoints = waypoints,
                    Map = NavigationMap,
                    DynamicTags = DynamicTags,
                    Profile = C3NavigationTraversalProfileResolver.Resolve(traversal.Kind),
                    Shortcut = goal.ValueRO.WaypointPolicy == C3NavigationWaypointPolicy.ShortcutVisible,
                    HiddenBy = stall.HiddenBy,
                    CornerHalvings = stall.CornerRevision == cursor.PathRevision &&
                        stall.CornerCursor == cursor.Index
                            ? stall.CornerHalvings
                            : 0,
                    CornerCursor = cursor.Index,
                    // Spread over the interval by unit, so one tick never
                    // takes every unit's check. By the unit's world id: an
                    // entity's index depends on every world in the process,
                    // so a replayed match would check on other ticks.
                    CornerRecheck = (Tick + (Identities.TryGetComponent(entity, out WorldEntityIdentity identity)
                        ? identity.Id.Value : 0UL)) % CornerRecheckTicks == 0,
                    // Half the body: room for the push of a neighbour, while a
                    // whole body's room leaves no cut before the corner.
                    Clearance = Bodies.TryGetComponent(entity, out C3UnitCollisionBody clearanceBody)
                        ? clearanceBody.Radius * 0.5f
                        : 0f
                };
                // Authored corridors follow their existing rules. Collision
                // validates only its additional separation push.
                bool ordinaryMotion = OrdinaryMotion.MatchesIgnoreFilter(entity);
                float2 startXZ = transform.Position.xz;
                bool turningAtLanding = order.IsLanding && cursor.DestinationTurnSpeedRadians > 0f;
                C3UnitLocomotion stepLocomotion = locomotion;
                float2 targetDirection = goal.ValueRO.TargetDirection;
                if (order.IsLanding)
                {
                    if (turningAtLanding)
                    {
                        stepLocomotion.TurnSpeedRadians = cursor.DestinationTurnSpeedRadians;
                        targetDirection = C3MovementQuantization.SnapDirection(targetDirection);
                    }
                    else targetDirection = float2.zero;
                }
                C3UnitStep step = C3UnitTerrainStep.Step(
                    ref transform.Position,
                    ref transform.Rotation,
                    ref path,
                    ref cursor.Index,
                    ref hasExternalWaypoint,
                    externalWaypoint.ValueRO.Position,
                    targetDirection,
                    movingToSquadCell,
                    stepLocomotion,
                    DeltaTime,
                    ordinaryMotion,
                    NavigationMap,
                    DynamicTags,
                    path.Profile);
                stall.HiddenBy = path.HiddenBy;
                stall.CornerHalvings = path.CornerCursor == cursor.Index ? path.CornerHalvings : 0;
                stall.CornerRevision = cursor.PathRevision;
                stall.CornerCursor = cursor.Index;
                if (Ground.IsCreated && math.any(transform.Position.xz != startXZ))
                    C3UnitCollisionResolution.FollowSurface(ref transform.Position, startXZ, traversal.Kind, ref Ground.Value,
                        ref NavigationMap.Value);
                externalEnabled.ValueRW = hasExternalWaypoint;
                if (step.Outcome == C3UnitStepOutcome.Arrived && order.IsLanding && !turningAtLanding && !missedLanding)
                {
                    cursor.DestinationTurnSpeedRadians = LandingTurnSpeed(entity, transform.Rotation,
                        goal.ValueRO.TargetDirection, locomotion.DirectionSnapCosineThreshold);
                    if (cursor.DestinationTurnSpeedRadians > 0f) step.Outcome = C3UnitStepOutcome.Turning;
                }
                if (step.Walked || step.Turned || step.Outcome == C3UnitStepOutcome.Arrived)
                {
                    collisionDirtyEnabled.ValueRW = true;
                }

                if (step.Outcome == C3UnitStepOutcome.Arrived && routeRequested.ValueRO)
                {
                    AwaitRoute(ref cursor, waypoints, resultEnabled, externalEnabled);
                }
                else if (step.Outcome == C3UnitStepOutcome.Arrived)
                {
                    CompleteMove(
                        ref cursor,
                        waypoints,
                        navigationRequests,
                        goal.ValueRO,
                        !missedLanding,
                        resultEnabled,
                        externalEnabled,
                        entity,
                        CombatDecisionQueued,
                        DecisionWriter,
                        CompletedMoveWriter,
                        ActivityWriter);
                }
                else if (step.Outcome == C3UnitStepOutcome.Turning)
                {
                    ActivityWriter.Enqueue(new ActivityChange
                    {
                        Entity = entity,
                        Kind = C3UnitActivityKind.Turning
                    });
                }
                else if (ordinaryMotion && Bodies.TryGetComponent(entity, out C3UnitCollisionBody body))
                {
                    float2 target = hasExternalWaypoint ? externalWaypoint.ValueRO.Position :
                        cursor.Index < waypoints.Length ? waypoints[cursor.Index].Position : transform.Position.xz;
                    bool sidestepped = CountTerrainStall(ref stall, body, step, transform, target, path.Profile,
                        out float2 sidestep, out bool tripped);
                    // Pushed outside a bridge's closed side, whose leg now
                    // runs through it, the unit plans again where the
                    // original sidesteps.
                    if (tripped && !hasExternalWaypoint &&
                        C3Bridge.CrossesSide(ref NavigationMap.Value, transform.Position.xz, target))
                        navigationRequests.Add(new C3NavigationRequest { Kind = C3NavigationRequestKind.Repath, Goal = goal.ValueRO });
                    else
                    {
                        if (sidestepped)
                        {
                            externalWaypoint.ValueRW = new C3UnitExternalWaypoint { Position = sidestep };
                            externalEnabled.ValueRW = true;
                        }

                        // Shoved off the leg it took past a wall's corner, as a
                        // crowd at a gate does, the unit faces the wall: a
                        // sidestep along it only swings it back, so it also
                        // plans again from where it stands.
                        if (tripped && !hasExternalWaypoint &&
                            !C3NavigationLineTrace.HasClearLine(ref NavigationMap.Value, DynamicTags, transform.Position.xz,
                                target, path.Profile))
                            navigationRequests.Add(new C3NavigationRequest { Kind = C3NavigationRequestKind.Repath, Goal = goal.ValueRO });
                    }
                }
            }

            private float LandingTurnSpeed(Entity ferry, quaternion rotation, float2 direction, float toleranceCosine)
            {
                // The authored aim rate also sets the stationary turn at a landing.
                float angle = C3UnitKinematics.SignedTurnAngle(C3UnitKinematics.Facing(rotation, direction), direction);
                if (C3UnitKinematics.WithinStationaryTurnTolerance(angle, toleranceCosine)) return 0f;

                float authoredRadiansPerSecond = Catalog.IsCreated &&
                    Definitions.TryGetComponent(ferry, out C3NationUnitIndex index) && index.IsResolved &&
                    index.BlobArrayIndex < Catalog.Value.NationUnits.Length
                    ? Catalog.Value.DefinitionAt(index.BlobArrayIndex).AimTurnRadiansPerSecond : 0f;
                return C3UnitKinematics.StationaryTurnSpeedRadians(angle, authoredRadiansPerSecond > 0f
                    ? authoredRadiansPerSecond : C3UnitKinematics.StationaryTurnNominalSpeed(2f));
            }

            // Past the counter limit the original sidesteps to a temporary
            // waypoint rotated around the blockers and keeps its order; a
            // stall never ends the goal.
            private bool CountTerrainStall(
                ref C3NavigationTerrainStall stall,
                in C3UnitCollisionBody body,
                C3UnitStep step,
                LocalTransform transform,
                float2 target,
                C3NavigationTraversalProfile profile,
                out float2 sidestep,
                out bool tripped)
            {
                sidestep = default;
                tripped = false;
                float2 position = transform.Position.xz;
                float2 facing = C3UnitKinematics.Facing(transform.Rotation, new float2(0f, 1f));
                bool stuck = step.Blocked &&
                    math.distance(position, stall.PreviousPosition) < body.StuckMovementEpsilon &&
                    math.dot(facing, stall.PreviousDirection) > body.StuckDirectionCosineThreshold;
                stall.CollideCounter = stuck ? stall.CollideCounter + 1 : 0;
                stall.PreviousPosition = position;
                stall.PreviousDirection = facing;
                if (stall.CollideCounter <= body.MaximumCollideCounter)
                {
                    return false;
                }

                stall.CollideCounter = 0;
                tripped = true;
                stall.Sidesteps++;
                float2 toward = math.normalizesafe(target - position, facing);
                float side = (stall.Sidesteps & 1) == 0 ? 1f : -1f;
                for (int turn = 1; turn <= SidestepTurns; turn++)
                {
                    for (int flip = 0; flip < 2; flip++)
                    {
                        float angle = side * (flip == 0 ? 1f : -1f) * turn * math.PI / 4f;
                        math.sincos(angle, out float sin, out float cos);
                        float2 candidate = position + SidestepDistance *
                            new float2(toward.x * cos - toward.y * sin, toward.x * sin + toward.y * cos);
                        if (C3NavigationMapQueries.CanPush(ref NavigationMap.Value, DynamicTags, position,
                                candidate, profile))
                        {
                            sidestep = candidate;
                            return true;
                        }
                    }
                }

                return false;
            }
        }

        private struct NavigationPath : IC3UnitPath
        {
            public DynamicBuffer<C3NavigationWaypoint> Waypoints;
            public BlobAssetReference<C3NavigationMapBlob> Map;
            public C3NavigationDynamicTags DynamicTags;
            public C3NavigationTraversalProfile Profile;
            public bool Shortcut;
            public int4 HiddenBy;
            // How far the corner cut reaches along the next leg, as halvings
            // of it; CornerGivenUp once a halving falls below the least step.
            public int CornerHalvings;
            public int CornerCursor;
            // This tick a unit that gave up its corner may look again.
            public bool CornerRecheck;
            // How far a corner cut keeps clear of obstacles either side of
            // the walk to it.
            public float Clearance;
            private bool cornerTried;
            // The terrain step and the kinematic step's first leg ask from
            // the same spot; every waypoint past the cursor they left was
            // already traced from there and hidden.
            private bool skipped;
            private float2 skippedFrom;
            private int skippedCursor;

            public int Length => Waypoints.Length;

            public float2 Waypoint(int index) => Waypoints[index].Position;

            public void SkipVisible(float2 position, ref int cursor)
            {
                if (!Shortcut) return;
                if (skipped && cursor == skippedCursor && math.all(position == skippedFrom)) return;
                SkipVisibleWaypoints(ref Map.Value, DynamicTags, position, Waypoints, ref cursor, Profile, ref HiddenBy);
                if (cursor != CornerCursor)
                {
                    CornerCursor = cursor;
                    CornerHalvings = 0;
                }
                else if (!cornerTried && cursor + 1 < Waypoints.Length)
                {
                    cornerTried = true;
                    CutCorner(ref Map.Value, DynamicTags, position, Waypoints, cursor, Profile, CornerRecheck,
                        Clearance, ref CornerHalvings);
                }
                skipped = true;
                skippedFrom = position;
                skippedCursor = cursor;
            }
        }

        private static void MarkCombatDecision(
            Entity entity,
            ComponentLookup<C3CombatDecisionQueued> decisionQueued,
            NativeQueue<Entity>.ParallelWriter decisionWriter)
        {
            if (!decisionQueued.HasComponent(entity) ||
                decisionQueued.IsComponentEnabled(entity))
            {
                return;
            }

            decisionQueued.SetComponentEnabled(entity, true);
            decisionWriter.Enqueue(entity);
        }



        // The scan walks forward from the next waypoint and stops at the
        // first one hidden from the unit: what lies past a hidden waypoint
        // is taken once the unit has walked around what hides it. Stopping
        // there keeps a scan to one trace on most ticks, since the next
        // waypoint is usually around a corner.
        private static void SkipVisibleWaypoints(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 position,
            DynamicBuffer<C3NavigationWaypoint> waypoints,
            ref int cursor,
            C3NavigationTraversalProfile profile,
            ref int4 hiddenBy)
        {
            int visible = cursor;
            for (int candidate = cursor + 1; candidate < waypoints.Length; candidate++)
            {
                float2 target = waypoints[candidate].Position;
                if (StillHidden(ref map, dynamicTags, position, target, profile, hiddenBy))
                {
                    break;
                }

                if (!C3NavigationLineTrace.HasClearLine(
                        ref map,
                        dynamicTags,
                        position,
                        target,
                        profile,
                        out int blocked))
                {
                    if (blocked >= 0 && !math.any(hiddenBy == blocked + 1))
                    {
                        hiddenBy = new int4(blocked + 1, hiddenBy.xyz);
                    }
                    break;
                }

                visible = candidate;
            }
            cursor = visible;
        }

        private const int CornerGivenUp = -1;

        // The shortest cut along the next leg worth a trace.
        private const float CornerLeastStep = 1f;

        // Ticks between the looks of a unit that gave up its corner.
        private const int CornerRecheckTicks = 8;

        // With the next waypoint hidden, the unit aims at a point partway
        // along the leg after the one it walks: half of it first, halving
        // again each tick it is hidden, and from a point in sight it starts
        // over at half. Once a try falls below the least step, a look every
        // few ticks checks the waypoint the unit walks to instead, and with
        // that in sight the halving starts over: a unit that loses sight of
        // the next waypoint far from the corner still cuts it as it comes
        // close. Looking every tick, as the original does, made the walk
        // much dearer for a cut a few ticks sooner. The moved waypoint
        // keeps the path's revision: replicas get it as a detour
        // (C3ServerReplicationSystem), not a new path. A cut point is taken
        // only with room either side all the way to it: a point along the
        // next leg just seen past a building's corner grazes that corner,
        // and a unit its neighbours push aside would stand against it.
        private static void CutCorner(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 position,
            DynamicBuffer<C3NavigationWaypoint> waypoints,
            int cursor,
            C3NavigationTraversalProfile profile,
            bool recheck,
            float clearance,
            ref int halvings)
        {
            if (halvings == CornerGivenUp)
            {
                if (recheck && C3NavigationLineTrace.HasClearLine(ref map, dynamicTags, position,
                        waypoints[cursor].Position, profile))
                {
                    halvings = 0;
                }
                return;
            }

            halvings++;
            float2 current = waypoints[cursor].Position;
            float2 leg = waypoints[cursor + 1].Position - current;
            float fraction = 1f / (1 << halvings);
            if (math.length(leg) * fraction < CornerLeastStep)
            {
                halvings = CornerGivenUp;
                return;
            }

            float2 cut = current + leg * fraction;
            if (!HasClearCorridor(ref map, dynamicTags, position, cut, profile, clearance)) return;
            waypoints[cursor] = new C3NavigationWaypoint { Position = cut };
            halvings = 0;
        }

        // The line and lines beside it out to the clearance on either side,
        // no more than a cell apart, so no blocked cell fits between them.
        private static bool HasClearCorridor(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 from,
            float2 to,
            C3NavigationTraversalProfile profile,
            float clearance)
        {
            if (!C3NavigationLineTrace.HasClearLine(ref map, dynamicTags, from, to, profile)) return false;
            float length = math.length(to - from);
            if (clearance <= 0f || length <= 0f) return true;
            float2 side = new float2(from.y - to.y, to.x - from.x) / length;
            int lines = (int)math.ceil(clearance / map.CellSize);
            for (int line = 1; line <= lines; line++)
            {
                float2 offset = side * (clearance * line / lines);
                if (!C3NavigationLineTrace.HasClearLine(ref map, dynamicTags, from + offset, to + offset, profile) ||
                    !C3NavigationLineTrace.HasClearLine(ref map, dynamicTags, from - offset, to - offset, profile))
                    return false;
            }
            return true;
        }

        private static bool StillHidden(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float2 position,
            float2 target,
            C3NavigationTraversalProfile profile,
            int4 hiddenBy)
        {
            for (int index = 0; index < 4; index++)
            {
                if (hiddenBy[index] != 0 &&
                    C3NavigationLineTrace.CrossesBlockedCell(
                        ref map, dynamicTags, position, target, profile, hiddenBy[index] - 1))
                {
                    return true;
                }
            }
            return false;
        }




        // The end of the route a unit kept while its new one is solved
        // completes nothing: the goal is the new one. The unit stands until
        // its route applies.
        private static void AwaitRoute(
            ref C3NavigationWaypointCursor cursor,
            DynamicBuffer<C3NavigationWaypoint> waypoints,
            EnabledRefRW<C3NavigationPathQueryResult> resultEnabled,
            EnabledRefRW<C3UnitExternalWaypoint> externalEnabled)
        {
            waypoints.Clear();
            cursor = new C3NavigationWaypointCursor { PathRevision = cursor.PathRevision + 1 };
            resultEnabled.ValueRW = false;
            externalEnabled.ValueRW = false;
        }

        private static void CompleteMove(
            ref C3NavigationWaypointCursor cursor,
            DynamicBuffer<C3NavigationWaypoint> waypoints,
            DynamicBuffer<C3NavigationRequest> navigationRequests,
            in C3NavigationGoal goal,
            bool arrived,
            EnabledRefRW<C3NavigationPathQueryResult> resultEnabled,
            EnabledRefRW<C3UnitExternalWaypoint> externalEnabled,
            Entity entity,
            ComponentLookup<C3CombatDecisionQueued> decisionQueued,
            NativeQueue<Entity>.ParallelWriter decisionWriter,
            NativeQueue<C3MoveCompletion>.ParallelWriter completedMoveWriter,
            NativeQueue<ActivityChange>.ParallelWriter activityWriter)
        {
            waypoints.Clear();
            cursor = new C3NavigationWaypointCursor { PathRevision = cursor.PathRevision + 1 };
            resultEnabled.ValueRW = false;
            if (goal.Kind == C3NavigationGoalKind.Move)
            {
                completedMoveWriter.Enqueue(new C3MoveCompletion { Unit = entity, Arrived = arrived });
            }

            navigationRequests.Add(new C3NavigationRequest
            {
                Kind = C3NavigationRequestKind.CompleteGoal,
                Goal = goal,
                Outcome = arrived ? C3NavigationOutcome.Reached :
                    C3NavigationOutcome.Unreachable
            });
            externalEnabled.ValueRW = false;
            C3UnitActivityKind nextActivity = arrived
                ? goal.Kind switch
                {
                    C3NavigationGoalKind.InteriorExit =>
                        C3UnitActivityKind.LeavingInterior,
                    _ => C3UnitActivityKind.Idle
                }
                : C3UnitActivityKind.Idle;
            activityWriter.Enqueue(new ActivityChange
            {
                Entity = entity,
                Kind = nextActivity
            });
            MarkCombatDecision(entity, decisionQueued, decisionWriter);
        }

        private static bool HasPath(C3NavigationStaticPathStatus status)
        {
            return status == C3NavigationStaticPathStatus.Found ||
                status == C3NavigationStaticPathStatus.Direct ||
                status == C3NavigationStaticPathStatus.AlreadyAtTarget;
        }

    }
}
