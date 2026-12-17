// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Jobs;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    // Contact engagement reads this tick's collision contacts.
    [UpdateAfter(typeof(C3UnitCollisionSystem))]
    [UpdateBefore(typeof(C3CombatTurnSystem))]
    public partial class C3CombatDecisionSystem : SystemBase, IC3SnapshotSection
    {
        private static readonly ProfilerCounterValue<int> ProcessedDecisionCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Combat Decision Work Processed",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private static readonly ProfilerMarker StateRequestsMarker = new("C3.Combat.StateRequests");
        private static readonly ProfilerMarker DrainMarker = new("C3.Combat.DrainDecisions");
        private static readonly ProfilerMarker PrepareMarker = new("C3.Combat.PrepareDecisions");
        private static readonly ProfilerMarker DecideMarker = new("C3.Combat.Decide");
        private static readonly ProfilerMarker ScheduleMarker = new("C3.Combat.ScheduleDecisions");
        private static readonly ProfilerMarker ArmIdleScansMarker = new("C3.Combat.ArmIdleScans");
        private static readonly ProfilerMarker EngageContactsMarker = new("C3.Combat.EngageContacts");
        private NativeList<Entity> dueDecisions;
        // Whether each due decision came from the due queue rather than from
        // an event; an idle unit's scheduled scan changes nothing it finds no
        // target for.
        private NativeList<bool> dueScheduled;
        private NativeList<Entity> processedDecisions;
        private NativeList<bool> processedScheduled;
        private NativeList<ScheduleAction> scheduleActions;
        private NativeList<ArmedScan> armedScans;
        private C3CombatDueQueue scheduledDecisions;
        private NativeQueue<Entity> inboundDecisions;
        private TargetSearch targetSearch;
        private NativeParallelHashMap<ulong, C3DefinitionResearch> noResearch;
        // The target id each unit engages, and how many units engage each
        // target id (the original's stolist). Both follow
        // C3CombatRuntime.TargetEntityId as each decision and combat reset
        // leaves it; a release cancelled elsewhere queues a decision.
        private NativeParallelHashMap<Entity, ulong> engagements;
        // Each unit's last target it gave up for no way there. A save leaves
        // it out: a continued server's unit tries the target once more.
        private NativeParallelHashMap<GivenUpPair, FailedApproach> failedApproaches;
        private NativeQueue<FailedApproach> failures;
        private NativeReference<FailedApproachState> failedApproachState;
        private NativeParallelHashMap<ulong, int> attackerCounts;
        private NativeList<C3SquadSystem.SquadAggression> aggressions;
        // Stand-ins for a world without squads (a bare combat test).
        private NativeHashMap<ulong, C3SquadSystem.SquadStatus> noSquads;
        // Computed builder points by building definition, relative to the
        // centre before any turn: a definition builders have been sent to
        // keeps them for the rest of the match, a continued one included.
        // Ranges index computedBuilderPointList.
        private NativeParallelHashMap<uint, int2> computedBuilderPointRanges;
        private NativeList<float2> computedBuilderPointList;
        private NativeParallelMultiHashMap<ulong, Entity> noSquadAttackers;
        private NativeList<C3SquadSystem.SquadAggression> noSquadRequests;
        private ComponentLookup<C3CombatDecisionQueued> queuedDecisions;
        private ComponentLookup<C3CombatDecisionSchedule> decisionSchedules;
        private ComponentLookup<C3CombatPolicy> policies;
        private ComponentLookup<C3CombatRandom> randoms;
        private ComponentLookup<C3CombatReplication> combatReplication;
        private BufferLookup<C3UnitOrder> ordersByEntity;
        private ComponentLookup<C3CombatRuntime> runtimes;
        private ComponentLookup<C3NationUnitIndex> definitionIndices;
        private ComponentLookup<C3Health> health;
        private ComponentLookup<C3LifeState> life;
        private ComponentLookup<C3NavigationGoal> navigation;
        private ComponentLookup<C3NavigationCompletion> navigationCompletions;
        private ComponentLookup<C3NavigationWaypointCursor> waypointCursors;
        private BufferLookup<C3NavigationWaypoint> waypoints;
        private ComponentLookup<C3StaticAttacker> staticAttackers;
        private ComponentLookup<C3ConstructionSite> constructionSites;
        private ComponentLookup<C3UnitActivity> activities;
        private ComponentLookup<C3UnitAttackCooldown> cooldowns;
        private ComponentLookup<C3UnitCollisionBody> collisionBodies;
        private ComponentLookup<C3UnitLocomotion> locomotionByEntity;
        private ComponentLookup<C3UnitNavigationTraversal> traversals;
        private ComponentLookup<C3UnitOrderRevision> orderRevisions;
        private ComponentLookup<LocalTransform> transforms;
        private ComponentLookup<WorldEntityIdentity> identities;
        private ComponentLookup<WorldEntityOwner> owners;
        private EntityQuery catalogs;
        private EntityQuery outboxes;
        private EntityQuery stateRequests;
        private EntityQuery decisionCandidates;
        private EntityQuery navigationMaps;
        private EntityQuery peacePeriods;
        private EntityQuery territories;
        private EntityQuery idleScanCandidates;
        private EntityQuery standingTrackers;
        private EntityQuery unarmedGuards;

        private EntityQuery diplomacyMasks;
        private C3DiplomacySnapshot diplomacy;

        // The due heap keeps its order, so units decide in the order they
        // would have; the per-update lists are rebuilt before they are read.
        public string SnapshotSection => "combat-decisions";

        // Entries of entities the snapshot does not hold become null: the
        // heap keeps them so it keeps its shape, the rest skip them.
        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            writer.Rows("due", scheduledDecisions.Entries);
            using (NativeArray<Entity> inbound = inboundDecisions.ToArray(Allocator.Temp))
            {
                SavedInbound[] rows = new SavedInbound[inbound.Length];
                for (int index = 0; index < rows.Length; index++) rows[index].Unit = inbound[index];
                writer.Rows("inbound", rows);
            }

            using (NativeKeyValueArrays<Entity, ulong> engaged = engagements.GetKeyValueArrays(Allocator.Temp))
            {
                SavedEngagement[] rows = new SavedEngagement[engaged.Length];
                for (int index = 0; index < rows.Length; index++)
                    rows[index] = new SavedEngagement { Unit = engaged.Keys[index], Target = engaged.Values[index] };
                writer.SortedRows("engagements", rows);
            }

            using (NativeKeyValueArrays<ulong, int> attacked = attackerCounts.GetKeyValueArrays(Allocator.Temp))
            {
                SavedAttackerCount[] rows = new SavedAttackerCount[attacked.Length];
                for (int index = 0; index < rows.Length; index++)
                    rows[index] = new SavedAttackerCount { Target = attacked.Keys[index], Count = attacked.Values[index] };
                writer.SortedRows("attacker-counts", rows);
            }

            using (NativeKeyValueArrays<uint, int2> ranges = computedBuilderPointRanges.GetKeyValueArrays(Allocator.Temp))
            {
                List<SavedBuilderPoint> rows = new(computedBuilderPointList.Length);
                foreach (int index in Enumerable.Range(0, ranges.Length).OrderBy(index => ranges.Keys[index]))
                    for (int point = 0; point < ranges.Values[index].y; point++)
                        rows.Add(new SavedBuilderPoint
                        {
                            Definition = ranges.Keys[index],
                            Point = computedBuilderPointList[ranges.Values[index].x + point]
                        });
                writer.Rows("computed-builder-points", rows.ToArray());
            }
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            reader.Rows("due", scheduledDecisions.Entries);
            inboundDecisions.Clear();
            foreach (SavedInbound inbound in reader.Rows<SavedInbound>("inbound"))
            {
                if (inbound.Unit != Entity.Null) inboundDecisions.Enqueue(inbound.Unit);
            }

            engagements.Clear();
            foreach (SavedEngagement engagement in reader.Rows<SavedEngagement>("engagements"))
            {
                if (engagement.Unit != Entity.Null && !engagements.TryAdd(engagement.Unit, engagement.Target))
                    throw new System.IO.InvalidDataException("A unit engages twice.");
            }

            attackerCounts.Clear();
            foreach (SavedAttackerCount count in reader.Rows<SavedAttackerCount>("attacker-counts"))
            {
                if (!attackerCounts.TryAdd(count.Target, count.Count))
                    throw new System.IO.InvalidDataException("A target is counted twice.");
            }

            computedBuilderPointRanges.Clear();
            computedBuilderPointList.Clear();
            foreach (SavedBuilderPoint point in reader.Rows<SavedBuilderPoint>("computed-builder-points"))
            {
                if (computedBuilderPointRanges.TryGetValue(point.Definition, out int2 range))
                {
                    if (range.x + range.y != computedBuilderPointList.Length)
                        throw new System.IO.InvalidDataException("A definition's builder points are saved apart.");
                    computedBuilderPointRanges[point.Definition] = new int2(range.x, range.y + 1);
                }
                else computedBuilderPointRanges.Add(point.Definition, new int2(computedBuilderPointList.Length, 1));
                computedBuilderPointList.Add(point.Point);
            }
        }

        [C3SnapshotRow("combat-inbound-decision")]
        private struct SavedInbound
        {
            public Entity Unit;
        }

        [C3SnapshotRow("combat-engagement")]
        private struct SavedEngagement
        {
            public Entity Unit;
            public ulong Target;
        }

        [C3SnapshotRow("combat-attacker-count")]
        private struct SavedAttackerCount
        {
            public ulong Target;
            public int Count;
        }

        // One computed builder point of a definition (C3NationUnitIndex),
        // in the definition's order.
        [C3SnapshotRow("combat-computed-builder-point")]
        private struct SavedBuilderPoint
        {
            public uint Definition;
            public float2 Point;
        }

        protected override void OnCreate()
        {
            noResearch = new NativeParallelHashMap<ulong, C3DefinitionResearch>(0, Allocator.Persistent);
            engagements = new NativeParallelHashMap<Entity, ulong>(1024, Allocator.Persistent);
            failedApproaches = new NativeParallelHashMap<GivenUpPair, FailedApproach>(256, Allocator.Persistent);
            failures = new NativeQueue<FailedApproach>(Allocator.Persistent);
            failedApproachState = new NativeReference<FailedApproachState>(Allocator.Persistent);
            attackerCounts = new NativeParallelHashMap<ulong, int>(1024, Allocator.Persistent);
            aggressions = new NativeList<C3SquadSystem.SquadAggression>(8192, Allocator.Persistent);
            noSquads = new NativeHashMap<ulong, C3SquadSystem.SquadStatus>(0, Allocator.Persistent);
            computedBuilderPointRanges = new NativeParallelHashMap<uint, int2>(16, Allocator.Persistent);
            computedBuilderPointList = new NativeList<float2>(64, Allocator.Persistent);
            noSquadAttackers = new NativeParallelMultiHashMap<ulong, Entity>(0, Allocator.Persistent);
            noSquadRequests = new NativeList<C3SquadSystem.SquadAggression>(0, Allocator.Persistent);
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            catalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            outboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            stateRequests = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3CombatStateRequest, C3CombatPolicy>()
                .Build(this);
            inboundDecisions = new NativeQueue<Entity>(Allocator.Persistent);
            scheduledDecisions = new C3CombatDueQueue(Allocator.Persistent);
            dueDecisions = new NativeList<Entity>(8192, Allocator.Persistent);
            dueScheduled = new NativeList<bool>(8192, Allocator.Persistent);
            processedDecisions = new NativeList<Entity>(8192, Allocator.Persistent);
            processedScheduled = new NativeList<bool>(8192, Allocator.Persistent);
            scheduleActions = new NativeList<ScheduleAction>(8192, Allocator.Persistent);
            armedScans = new NativeList<ArmedScan>(1024, Allocator.Persistent);
            // Every component a decision reads; one archetype test replaces a
            // lookup per component for each due unit.
            decisionCandidates = new EntityQueryBuilder(Allocator.Temp)
                .WithNone<C3TransportCorridor>()
                .WithPresent<C3CombatDecisionQueued>()
                .WithAll<C3UnitOrder, C3CombatRuntime, C3UnitAttackCooldown, C3CombatDecisionSchedule>()
                .WithAll<C3CombatRandom, C3LifeState, C3NationUnitIndex, C3UnitActivity>()
                .WithAll<WorldEntityIdentity, WorldEntityOwner, LocalTransform>()
                .Build(this);
            navigationMaps = GetEntityQuery(ComponentType.ReadOnly<C3NavigationMap>(),
                ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
            peacePeriods = GetEntityQuery(ComponentType.ReadOnly<C3PeacePeriod>());
            territories = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerritoryGrid>());
            idleScanCandidates = new EntityQueryBuilder(Allocator.Temp)
                .WithNone<C3TransportCorridor>()
                .WithPresent<C3CombatDecisionQueued>()
                .WithAll<C3UnitOrder, C3OrderRequest, C3CombatDecisionSchedule, C3CombatPolicy>()
                .WithAll<C3CombatRandom, C3NationUnitIndex, C3LifeState>()
                .Build(this);
            standingTrackers = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3CombatRandom>()
                .WithAll<LocalTransform, C3UnitActivity>()
                .Build(this);
            unarmedGuards = new EntityQueryBuilder(Allocator.Temp)
                .WithNone<C3CombatRuntime, C3TransportCorridor, C3Interior, C3ExitCorridor, C3MineCorridor>()
                .WithAll<C3Unit, C3UnitOrder, C3OrderRequest, C3LifeState>()
                .WithAll<C3NationUnitIndex, LocalTransform, C3UnitActivity, C3ActivityRequest>()
                .WithAll<C3NavigationRequest, C3UnitLocomotion, C3UnitCollisionBody>()
                .WithPresent<C3NavigationGoal>()
                .Build(this);
            RequireForUpdate(outboxes);
        }

        protected override void OnDestroy()
        {
            noResearch.Dispose();
            engagements.Dispose();
            failedApproaches.Dispose();
            failures.Dispose();
            failedApproachState.Dispose();
            attackerCounts.Dispose();
            aggressions.Dispose();
            noSquads.Dispose();
            computedBuilderPointRanges.Dispose();
            computedBuilderPointList.Dispose();
            noSquadAttackers.Dispose();
            noSquadRequests.Dispose();
            if (inboundDecisions.IsCreated)
            {
                inboundDecisions.Dispose();
            }

            dueDecisions.Dispose();
            dueScheduled.Dispose();
            processedDecisions.Dispose();
            processedScheduled.Dispose();
            scheduleActions.Dispose();
            armedScans.Dispose();
            scheduledDecisions.Dispose();
        }

        [BurstCompile]
        private struct TrackStandingJob : IJobChunk
        {
            public ComponentTypeHandle<C3CombatRandom> Randoms;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public BufferTypeHandle<C3NavigationRequest> NavigationRequests;
            [ReadOnly] public ComponentTypeHandle<C3NavigationGoal> Navigation;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<C3CombatRandom> randoms = chunk.GetNativeArray(ref Randoms);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                bool hasNavRequests = chunk.Has(ref NavigationRequests);
                BufferAccessor<C3NavigationRequest> navRequests = hasNavRequests
                    ? chunk.GetBufferAccessorRO(ref NavigationRequests) : default;
                bool hasNav = chunk.Has(ref Navigation);
                EnabledMask navMask = hasNav ? chunk.GetEnabledMask(ref Navigation) : default;
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    C3CombatRandom state = randoms[index];
                    float2 position = transforms[index].Position.xz;
                    bool completingMove = false;
                    if (hasNavRequests)
                    {
                        DynamicBuffer<C3NavigationRequest> requests = navRequests[index];
                        for (int r = 0; r < requests.Length; r++)
                            completingMove |= requests[r].Kind == C3NavigationRequestKind.CompleteGoal;
                    }
                    bool stationary = math.all(state.LastPosition == position);
                    state.StandingTicks = stationary
                        ? (byte)math.min(byte.MaxValue, state.StandingTicks + 1)
                        : (byte)0;
                    bool executingMove = hasNav && navMask.GetBit(index);
                    C3UnitActivityKind activityKind = activities[index].Kind;
                    if (executingMove || completingMove || !stationary ||
                        activityKind is not (C3UnitActivityKind.Idle or C3UnitActivityKind.Turning or C3UnitActivityKind.Attacking))
                        state.RetreatStandingTicks = 0;
                    else if (activityKind != C3UnitActivityKind.Attacking)
                        state.RetreatStandingTicks = (byte)math.min(byte.MaxValue, state.RetreatStandingTicks + 1);
                    state.LastPosition = position;
                    randoms[index] = state;
                }
            }
        }

        protected override void OnUpdate()
        {
            diplomacy = diplomacyMasks.IsEmpty
                ? default
                : new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(
                    diplomacyMasks.GetSingletonEntity(), true));
            if (catalogs.CalculateEntityCount() != 1)
            {
                return;
            }

            C3NationUnitCatalogReference catalog = catalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                return;
            }

            bool sequential = C3SimulationDeterminism.ForceSequential(EntityManager);
            var standing = new TrackStandingJob
            {
                Randoms = GetComponentTypeHandle<C3CombatRandom>(false),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Activities = GetComponentTypeHandle<C3UnitActivity>(true),
                NavigationRequests = GetBufferTypeHandle<C3NavigationRequest>(true),
                Navigation = GetComponentTypeHandle<C3NavigationGoal>(true)
            };
            // Each unit writes only its own state.
            if (sequential) standing.Run(standingTrackers);
            else standing.ScheduleParallel(standingTrackers, Dependency).Complete();
            ordersByEntity = GetBufferLookup<C3UnitOrder>(true);
            queuedDecisions = GetComponentLookup<C3CombatDecisionQueued>();
            decisionSchedules = GetComponentLookup<C3CombatDecisionSchedule>();
            policies = GetComponentLookup<C3CombatPolicy>();
            randoms = GetComponentLookup<C3CombatRandom>(true);
            combatReplication = GetComponentLookup<C3CombatReplication>();
            runtimes = GetComponentLookup<C3CombatRuntime>();
            definitionIndices = GetComponentLookup<C3NationUnitIndex>(true);
            health = GetComponentLookup<C3Health>(true);
            life = GetComponentLookup<C3LifeState>(true);
            navigation = GetComponentLookup<C3NavigationGoal>(true);
            navigationCompletions = GetComponentLookup<C3NavigationCompletion>(true);
            waypointCursors = GetComponentLookup<C3NavigationWaypointCursor>(true);
            waypoints = GetBufferLookup<C3NavigationWaypoint>(true);
            staticAttackers = GetComponentLookup<C3StaticAttacker>(true);
            constructionSites = GetComponentLookup<C3ConstructionSite>(true);
            activities = GetComponentLookup<C3UnitActivity>(true);
            cooldowns = GetComponentLookup<C3UnitAttackCooldown>(true);
            collisionBodies = GetComponentLookup<C3UnitCollisionBody>(true);
            locomotionByEntity = GetComponentLookup<C3UnitLocomotion>(true);
            traversals = GetComponentLookup<C3UnitNavigationTraversal>(true);
            orderRevisions = GetComponentLookup<C3UnitOrderRevision>(true);
            transforms = GetComponentLookup<LocalTransform>(true);
            identities = GetComponentLookup<WorldEntityIdentity>(true);
            owners = GetComponentLookup<WorldEntityOwner>(true);
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            ulong tick = clock.Tick;
            using (StateRequestsMarker.Auto()) ApplyStateRequests(clock, catalog.Blob);
            Entity outbox = outboxes.GetSingletonEntity();
            using (DrainMarker.Auto()) DrainDecisionWork(outbox, tick, catalog.Blob);
            if (dueDecisions.Length != 0)
            {
                Decide(catalog, outbox, tick);
            }
            UpdateUnarmedGuards(catalog);

            NativeList<C3UnitContact> contacts = World.GetExistingSystemManaged<C3UnitCollisionSystem>()?.Contacts ?? default;
            if (contacts.IsCreated && contacts.Length != 0)
            {
                using (EngageContactsMarker.Auto()) EngageContacts(contacts, catalog, tick);
            }

            using (ArmIdleScansMarker.Auto())
            {
                int idleCandidateCount = idleScanCandidates.CalculateEntityCount();
                if (idleCandidateCount != 0)
                {
                    armedScans.Clear();
                    armedScans.Capacity = math.max(armedScans.Capacity, idleCandidateCount);
                    var arm = new ArmIdleScansJob
                    {
                        Tick = tick,
                        Catalog = catalog.Blob,
                        Entities = GetEntityTypeHandle(),
                        Orders = GetBufferTypeHandle<C3UnitOrder>(true),
                        OrderRequests = GetBufferTypeHandle<C3OrderRequest>(true),
                        Policies = GetComponentTypeHandle<C3CombatPolicy>(true),
                        Randoms = GetComponentTypeHandle<C3CombatRandom>(true),
                        Definitions = GetComponentTypeHandle<C3NationUnitIndex>(true),
                        Lives = GetComponentTypeHandle<C3LifeState>(true),
                        ConstructionSites = GetComponentTypeHandle<C3ConstructionSite>(true),
                        Schedules = GetComponentTypeHandle<C3CombatDecisionSchedule>(),
                        Queued = GetComponentTypeHandle<C3CombatDecisionQueued>(true),
                        Armed = armedScans.AsParallelWriter()
                    };
                    if (sequential) arm.Run(idleScanCandidates);
                    else arm.ScheduleParallel(idleScanCandidates, Dependency).Complete();
                    if (armedScans.Length != 0)
                    {
                        new EnqueueArmedScansJob
                        {
                            Armed = armedScans,
                            Scheduled = scheduledDecisions
                        }.Run();
                    }
                }
            }
        }

        private void Decide(C3NationUnitCatalogReference catalog, Entity outbox, ulong tick)
        {
            C3UnitSpatialIndex spatialIndex = World
                .GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;
            C3SquadSystem squadSystem = World.GetExistingSystemManaged<C3SquadSystem>();
            noSquadRequests.Clear();
            targetSearch = PrepareTargetSearch(catalog, tick);

            processedDecisions.Clear();
            processedDecisions.Capacity = math.max(processedDecisions.Capacity, dueDecisions.Length);
            processedScheduled.Clear();
            processedScheduled.Capacity = math.max(processedScheduled.Capacity, dueDecisions.Length);
            var decisions = new DecideJob
            {
                Terrain = SystemAPI.TryGetSingleton(out C3CombatTerrain terrain) ? terrain.Blob : default,
                NavigationMap = SystemAPI.TryGetSingleton(out C3NavigationMap navigationMap) ? navigationMap.Blob : default,
                DynamicTags = World.GetExistingSystemManaged<C3NavigationObstacleSystem>()?.DynamicTags ?? default,
                Due = dueDecisions.AsArray(),
                DueScheduled = dueScheduled.AsArray(),
                Clock = SystemAPI.GetSingleton<C3SimulationClock>(),
                Processed = processedDecisions,
                ProcessedScheduled = processedScheduled,
                Tick = tick,
                Outbox = outbox,
                TargetCells = spatialIndex.TargetCells,
                HullCells = spatialIndex.HullCells,
                EntitiesById = spatialIndex.EntitiesById,
                Catalog = catalog.Blob,
                TargetCellOwners = spatialIndex.TargetCellOwners,
                TargetSearch = targetSearch,
                OrderRequests = GetBufferLookup<C3OrderRequest>(),
                ActivityRequests = GetBufferLookup<C3ActivityRequest>(),
                NavigationRequests = GetBufferLookup<C3NavigationRequest>(),
                QueuedDecisions = queuedDecisions,
                DecisionSchedules = decisionSchedules,
                Policies = policies,
                Randoms = randoms,
                CombatReplication = combatReplication,
                OrdersByEntity = ordersByEntity,
                Runtimes = runtimes,
                DefinitionIndices = definitionIndices,
                Health = health,
                Life = life,
                Navigation = navigation,
                NavigationCompletions = navigationCompletions,
                WaypointCursors = waypointCursors,
                Waypoints = waypoints,
                Multiplayer = SystemAPI.HasSingleton<C3MultiplayerMatch>(),
                StaticAttackers = staticAttackers,
                ConstructionSites = constructionSites,
                Activities = activities,
                Cooldowns = cooldowns,
                CollisionBodies = collisionBodies,
                LocomotionByEntity = locomotionByEntity,
                Traversals = traversals,
                OrderRevisions = orderRevisions,
                Transforms = transforms,
                Identities = identities,
                Owners = owners,
                Scheduled = scheduledDecisions,
                TurnQueued = GetComponentLookup<C3CombatTurnQueued>(),
                ReleaseQueued = GetComponentLookup<C3CombatReleaseQueued>(),
                TurnWork = GetBufferLookup<C3CombatTurnWork>(),
                ReleaseWork = GetBufferLookup<C3CombatReleaseWork>(),
                Actions = scheduleActions,
                Aggressions = aggressions,
                FailedApproaches = failedApproaches,
                AnyGivenUp = failedApproachState.Value.Count > 0,
                Failures = failures.AsParallelWriter(),
                SquadRuntimes = GetComponentLookup<C3SquadRuntime>(true),
                Squads = squadSystem != null ? squadSystem.Squads : noSquads,
                SquadAttackers = squadSystem != null ? squadSystem.AttackingMembers : noSquadAttackers,
            };
            using (PrepareMarker.Auto())
            {
                Dependency.Complete();
                new PrepareDecisionsJob
                {
                    Decisions = decisions,
                    Candidates = decisionCandidates.GetEntityQueryMask()
                }.Run();
            }
            using (DecideMarker.Auto())
            {
                if (C3SimulationDeterminism.ForceSequential(EntityManager))
                    new DecideParallelJob { Decisions = decisions }.Run(processedDecisions.Length);
                else
                    new DecideParallelJob { Decisions = decisions }.Schedule(processedDecisions.Length, 16, Dependency).Complete();
            }
            using (ScheduleMarker.Auto())
            {
                new ScheduleDecisionsJob { Decisions = decisions }.Run();
                new EngageJob
                {
                    Processed = processedDecisions.AsArray(),
                    Aggressions = aggressions.AsArray(),
                    Runtimes = GetComponentLookup<C3CombatRuntime>(true),
                    Engagements = engagements,
                    Attackers = attackerCounts,
                    SquadRequests = squadSystem != null ? squadSystem.AggressionRequests : noSquadRequests,
                    Tick = tick,
                    Life = life,
                    Failures = failures,
                    FailedApproaches = failedApproaches,
                    FailedApproachState = failedApproachState
                }.Run();
            }
            ProcessedDecisionCount.Value += processedDecisions.Length;
        }

        internal bool HasComputedBuilderPoints(C3NationUnitIndex definition) =>
            computedBuilderPointRanges.ContainsKey(definition.Value);

        // A definition's computed builder points, once builders are first
        // sent to a building of it (C3ConstructionPlacementSystem).
        internal void SetComputedBuilderPoints(C3NationUnitIndex definition, IReadOnlyList<float2> points)
        {
            if (!computedBuilderPointRanges.TryAdd(definition.Value, new int2(computedBuilderPointList.Length, points.Count)))
                return;
            foreach (float2 point in points) computedBuilderPointList.Add(point);
        }

        internal float2[] ComputedBuilderPoints(C3NationUnitIndex definition)
        {
            if (!computedBuilderPointRanges.TryGetValue(definition.Value, out int2 range)) return System.Array.Empty<float2>();
            float2[] points = new float2[range.y];
            for (int index = 0; index < range.y; index++) points[index] = computedBuilderPointList[range.x + index];
            return points;
        }

        private TargetSearch PrepareTargetSearch(C3NationUnitCatalogReference catalog, ulong tick)
        {
            var search = new TargetSearch
            {
                Catalog = catalog.Blob,
                Life = life,
                Health = health,
                Owners = owners,
                Identities = identities,
                DefinitionIndices = definitionIndices,
                Transforms = transforms,
                Turns = GetComponentLookup<C3BuildingTurn>(true),
                WallPieces = GetComponentLookup<C3WallPiece>(true),
                ComputedBuilderPointRanges = computedBuilderPointRanges,
                ComputedBuilderPoints = computedBuilderPointList.AsArray(),
                Randoms = randoms,
                HealthRequests = GetBufferLookup<C3HealthRequest>(true),
                // A world without research (a bare combat test) reads none.
                Research = SystemAPI.TryGetSingleton(out C3ResearchStatsTable research) ? research.Stats : noResearch,
                Attackers = attackerCounts,
                Tick = tick,
                Diplomacy = diplomacy
            };
            if (!navigationMaps.IsEmpty)
            {
                Entity map = navigationMaps.GetSingletonEntity();
                search.NavigationMap = EntityManager.GetComponentData<C3NavigationMap>(map);
                search.Topology = EntityManager.GetComponentData<C3NavigationTopologyRuntime>(map).Snapshot;
            }
            if (!territories.IsEmpty)
            {
                BlobAssetReference<C3CombatTerritoryBlob> territory = territories.GetSingleton<C3CombatTerritoryGrid>().Blob;
                search.ScanHalfMap = territory.Value.HalfMap;
                search.ScanGridSize = territory.Value.GridSize;
                if (!peacePeriods.IsEmpty && peacePeriods.GetSingleton<C3PeacePeriod>().IsActive(tick))
                    search.PeaceTerritory = territory;
            }
            return search;
        }

        private void ApplyStateRequests(C3SimulationClock clock, BlobAssetReference<C3NationUnitCatalogBlob> catalog)
        {
            using NativeList<Entity> entities = C3UnitWorkQuery.Requests<C3CombatStateRequest>(
                EntityManager, stateRequests);
            new ApplyStateRequestsJob
            {
                Entities = entities.AsArray(),
                Clock = clock,
                Catalog = catalog,
                Requests = GetBufferLookup<C3CombatStateRequest>(),
                Queues = C3CombatWorkQueueLookups.Create(ref CheckedStateRef, outboxes.GetSingletonEntity()),
                Policies = policies,
                CombatReplication = combatReplication,
                Runtimes = runtimes,
                Cooldowns = GetComponentLookup<C3UnitAttackCooldown>(),
                Orders = ordersByEntity,
                OrderRevisions = orderRevisions,
                DefinitionIndices = definitionIndices,
                Transforms = transforms,
                Engagements = engagements,
                Attackers = attackerCounts
            }.Run();
        }

        // Each unit's combat state requests, in query order.
        [BurstCompile]
        private struct ApplyStateRequestsJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            public C3SimulationClock Clock;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public BufferLookup<C3CombatStateRequest> Requests;
            public C3CombatWorkQueueLookups Queues;
            public ComponentLookup<C3CombatPolicy> Policies;
            public ComponentLookup<C3CombatReplication> CombatReplication;
            public ComponentLookup<C3CombatRuntime> Runtimes;
            public ComponentLookup<C3UnitAttackCooldown> Cooldowns;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [ReadOnly] public ComponentLookup<C3UnitOrderRevision> OrderRevisions;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            public NativeParallelHashMap<Entity, ulong> Engagements;
            public NativeParallelHashMap<ulong, int> Attackers;

            public void Execute()
            {
                ulong tick = Clock.Tick;
                foreach (Entity entity in Entities)
                {
                    DynamicBuffer<C3CombatStateRequest> requests = Requests[entity];
                    bool reset = false;
                    bool orderReset = false;
                    bool deathReset = false;
                    for (int index = 0; index < requests.Length; index++)
                    {
                        if (requests[index].Kind is C3CombatStateRequestKind.ReleaseHold or
                            C3CombatStateRequestKind.StartAttack)
                        {
                            C3CombatPolicy policy = Policies[entity];
                            policy.Flags &= ~C3CombatPolicyFlags.HoldGround;
                            if (requests[index].Kind == C3CombatStateRequestKind.StartAttack)
                                policy.Flags = (policy.Flags & ~C3CombatPolicyFlags.Peace) | C3CombatPolicyFlags.AutoAcquire;
                            Policies[entity] = policy;
                            MarkCombatReplication(entity);
                        }
                        if (requests[index].Kind is C3CombatStateRequestKind.HoldPosition or
                            C3CombatStateRequestKind.EnableAttack or C3CombatStateRequestKind.DisableAttack)
                        {
                            var policy = Policies[entity];
                            policy.Flags = requests[index].Kind switch
                            {
                                C3CombatStateRequestKind.HoldPosition => policy.Flags | C3CombatPolicyFlags.HoldGround,
                                C3CombatStateRequestKind.EnableAttack => (policy.Flags & ~C3CombatPolicyFlags.Peace) | C3CombatPolicyFlags.AutoAcquire,
                                C3CombatStateRequestKind.DisableAttack => (policy.Flags & ~C3CombatPolicyFlags.AutoAcquire) | C3CombatPolicyFlags.Peace,
                                _ => policy.Flags
                            };
                            Policies[entity] = policy;
                            Queues.MarkDecision(entity);
                            MarkCombatReplication(entity);
                        }
                        if (requests[index].Kind == C3CombatStateRequestKind.ForgetApproach && Runtimes.HasComponent(entity))
                        {
                            C3CombatRuntime forgotten = Runtimes[entity];
                            forgotten.ApproachTargetEntityId = 0;
                            forgotten.ApproachPoint = default;
                            Runtimes[entity] = forgotten;
                        }
                        // A capturer near holds the next shot back.
                        if (requests[index].Kind == C3CombatStateRequestKind.BlockShots &&
                            Cooldowns.TryGetComponent(entity, out C3UnitAttackCooldown cooldown))
                        {
                            cooldown.ReadyTick = math.max(cooldown.ReadyTick,
                                tick + (ulong)math.ceil(Catalog.Value.Combat.BlockedShotSeconds * Clock.TicksPerSecond));
                            Cooldowns[entity] = cooldown;
                            MarkCombatReplication(entity);
                        }
                        reset |= requests[index].Kind ==
                            C3CombatStateRequestKind.ResetForDeath ||
                            requests[index].Kind == C3CombatStateRequestKind.ResetForOrder;
                        orderReset |= requests[index].Kind == C3CombatStateRequestKind.ResetForOrder;
                        deathReset |= requests[index].Kind == C3CombatStateRequestKind.ResetForDeath;
                    }

                    requests.Clear();
                    if (!reset || !Runtimes.HasComponent(entity))
                    {
                        continue;
                    }

                    // A new order waits for the swing that is playing: the next
                    // attack, a move or an attack-move starts once its sequence
                    // ends. Stop clears the orders and ends it at once.
                    C3CombatRuntime previous = Runtimes[entity];
                    if (!deathReset && Orders.HasBuffer(entity) && Orders[entity].Length != 0 &&
                        (previous.Phase == C3CombatPhase.WindingUp ||
                         previous.Phase == C3CombatPhase.Recovering && previous.AnimationSequenceComplete == 0))
                    {
                        requests.Add(new C3CombatStateRequest { Kind = C3CombatStateRequestKind.ResetForOrder });
                        continue;
                    }

                    // A new order keeps the ready stance; walking away drops it.
                    C3CombatReadyStance.FinishCharge(ref previous, tick);
                    var next = new C3CombatRuntime
                    {
                        Phase = C3CombatPhase.Idle,
                        ReleaseState = C3CombatReleaseState.None,
                        OrderRevision = OrderRevisions[entity].Value,
                        AnimationSequenceComplete = 1,
                        ReadySlot = previous.ReadySlot,
                        LoweredSlot = previous.LoweredSlot
                    };
                    Engage(ref Engagements, ref Attackers, entity, 0);
                    // A lowering in progress belongs to plain moves only; any
                    // other order (an attack) ends it at once.
                    if (orderReset && PlainMove(entity))
                    {
                        next.ChargeStartTick = 0;
                        next.ChargeReadyTick = 0;
                        next.LoweredSlot = 0;
                        next.UnprepareSlot = previous.UnprepareSlot;
                        next.UnprepareStartTick = previous.UnprepareStartTick;
                        next.UnprepareEndTick = previous.UnprepareEndTick;
                        Unprepare(entity, ref next);
                    }
                    else if (orderReset && DrawsFirstWeapon(entity))
                    {
                        next.ReadySlot = 1;
                    }
                    Runtimes[entity] = next;
                    MarkCombatReplication(entity);
                }
            }

            // A plain move order puts the original's units in the no-weapon
            // stance, so a unit standing ready plays walk from idle{slot}:
            // unprepare{slot}, then its moving track point (infantry.acl).
            // Attack orders and attack-moves keep the weapon drawn.
            private bool PlainMove(Entity entity)
            {
                if (!Orders.HasBuffer(entity)) return false;
                DynamicBuffer<C3UnitOrder> orders = Orders[entity];
                return orders.Length != 0 && orders[0].Kind == C3UnitOrderKind.Move &&
                    (orders[0].Flags & C3UnitOrderFlags.AttackMove) == 0;
            }

            // An attack-move or a patrol puts the original's units in the
            // first weapon's stance when it starts, whatever weapons they
            // carry, so a model with walk0 and idle0 walks and stands in them
            // from the first step on. A leave order sets no stance.
            private bool DrawsFirstWeapon(Entity entity)
            {
                if (!Orders.HasBuffer(entity)) return false;
                DynamicBuffer<C3UnitOrder> orders = Orders[entity];
                return orders.Length != 0 && (orders[0].Kind == C3UnitOrderKind.Patrol ||
                    orders[0].Kind == C3UnitOrderKind.Move &&
                    (orders[0].Flags & (C3UnitOrderFlags.AttackMove | C3UnitOrderFlags.Leave)) == C3UnitOrderFlags.AttackMove);
            }

            private void Unprepare(Entity entity, ref C3CombatRuntime runtime)
            {
                if (runtime.ReadySlot == 0 ||
                    !DefinitionIndices.HasComponent(entity) || !Transforms.HasComponent(entity))
                {
                    return;
                }

                ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(DefinitionIndices[entity].BlobArrayIndex);
                C3CombatReadyStance.Lower(ref runtime, ref definition.AnimationCycles, definition.WalkAnimationRate, Clock);
            }

            private void MarkCombatReplication(Entity entity)
            {
                if (CombatReplication.HasComponent(entity))
                    CombatReplication.SetComponentEnabled(entity, true);
            }
        }

        // Settles each decided unit's engagement and passes its squad's
        // aggression change on, in processing order.
        [BurstCompile]
        private struct EngageJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Processed;
            [ReadOnly] public NativeArray<C3SquadSystem.SquadAggression> Aggressions;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtimes;
            public NativeParallelHashMap<Entity, ulong> Engagements;
            public NativeParallelHashMap<ulong, int> Attackers;
            public NativeList<C3SquadSystem.SquadAggression> SquadRequests;
            public ulong Tick;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            public NativeQueue<FailedApproach> Failures;
            public NativeParallelHashMap<GivenUpPair, FailedApproach> FailedApproaches;
            public NativeReference<FailedApproachState> FailedApproachState;

            public void Execute()
            {
                for (int index = 0; index < Processed.Length; index++)
                {
                    Entity entity = Processed[index];
                    Engage(ref Engagements, ref Attackers, entity, Runtimes[entity].TargetEntityId);
                    if (Aggressions[index].SquadId != 0) SquadRequests.Add(Aggressions[index]);
                }
                FailedApproachState state = FailedApproachState.Value;
                while (Failures.TryDequeue(out FailedApproach failure))
                {
                    if (FailedApproaches.TryAdd(failure.Pair, failure)) state.Count++;
                    else FailedApproaches[failure.Pair] = failure;
                }
                if (state.Count > 0 && Tick >= state.NextPruneTick)
                {
                    state.NextPruneTick = Tick + FailedApproachPruneTicks;
                    using NativeArray<GivenUpPair> remembered = FailedApproaches.GetKeyArray(Allocator.Temp);
                    foreach (GivenUpPair pair in remembered)
                        if (Tick >= FailedApproaches[pair].Tick + FailedApproachMemoryTicks ||
                            !Life.HasComponent(pair.Attacker) || !Life[pair.Attacker].IsAlive)
                        {
                            FailedApproaches.Remove(pair);
                            state.Count--;
                        }
                }
                FailedApproachState.Value = state;
            }
        }

        private static void Engage(
            ref NativeParallelHashMap<Entity, ulong> engagements,
            ref NativeParallelHashMap<ulong, int> attackers,
            Entity entity,
            ulong target)
        {
            engagements.TryGetValue(entity, out ulong previous);
            if (previous == target) return;
            if (previous != 0)
            {
                int remaining = attackers[previous] - 1;
                if (remaining == 0) attackers.Remove(previous);
                else attackers[previous] = remaining;
                engagements.Remove(entity);
            }
            if (target == 0) return;
            engagements.Add(entity, target);
            attackers.TryGetValue(target, out int count);
            attackers[target] = count + 1;
        }

        internal NativeQueue<Entity>.ParallelWriter DecisionWriter =>
            inboundDecisions.AsParallelWriter();

        private void DrainDecisionWork(Entity outbox, ulong tick, BlobAssetReference<C3NationUnitCatalogBlob> catalog)
        {
            dueDecisions.Clear();
            dueScheduled.Clear();
            new DrainDecisionWorkJob
            {
                Outbox = outbox,
                Tick = tick,
                Catalog = catalog,
                DefinitionIndices = definitionIndices,
                Queued = GetBufferLookup<C3CombatDecisionWork>(),
                Inbound = inboundDecisions,
                Scheduled = scheduledDecisions,
                Schedules = decisionSchedules,
                QueuedDecisions = queuedDecisions,
                Runtimes = runtimes,
                Randoms = randoms,
                Orders = ordersByEntity,
                Due = dueDecisions,
                DueScheduled = dueScheduled
            }.Run();
        }

        [BurstCompile]
        private struct DrainDecisionWorkJob : IJob
        {
            public Entity Outbox;
            public ulong Tick;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            public BufferLookup<C3CombatDecisionWork> Queued;
            public NativeQueue<Entity> Inbound;
            public C3CombatDueQueue Scheduled;
            public ComponentLookup<C3CombatDecisionSchedule> Schedules;
            public ComponentLookup<C3CombatDecisionQueued> QueuedDecisions;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtimes;
            [ReadOnly] public ComponentLookup<C3CombatRandom> Randoms;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            public NativeList<Entity> Due;
            public NativeList<bool> DueScheduled;

            public void Execute()
            {
                DynamicBuffer<C3CombatDecisionWork> queued = Queued[Outbox];
                foreach (C3CombatDecisionWork work in queued) AddQueued(work.Entity);
                queued.Clear();
                while (Inbound.TryDequeue(out Entity entity)) AddQueued(entity);
                while (Scheduled.TryDequeueDue(Tick, out Entity entity, out ulong due))
                {
                    // A destroyed entity fails HasComponent, as EntityManager.Exists did.
                    if (!Schedules.HasComponent(entity) ||
                        Schedules[entity].NextTick != due ||
                        QueuedDecisions.IsComponentEnabled(entity))
                    {
                        continue;
                    }

                    QueuedDecisions.SetComponentEnabled(entity, true);
                    Add(entity, true);
                }
            }

            // An idle unit takes up an attack order on its own state-machine
            // pass, whose phase differs per unit: the shots of a volley
            // ordered at once spread over that interval.
            private void AddQueued(Entity entity)
            {
                if (Tick > 0 && Runtimes.HasComponent(entity) && Runtimes[entity].Phase == C3CombatPhase.Idle &&
                    Randoms.HasComponent(entity) && Schedules.HasComponent(entity) &&
                    DefinitionIndices.HasComponent(entity) &&
                    Orders.HasBuffer(entity) && C3UnitOrderAccess.TryGet(Orders[entity], out C3UnitOrder head) &&
                    (head.Kind == C3UnitOrderKind.Attack || head.Kind == C3UnitOrderKind.AttackPoint))
                {
                    int interval = Catalog.Value.DefinitionAt(DefinitionIndices[entity].BlobArrayIndex).DecisionIntervalMilliseconds;
                    ulong pass = C3CombatMath.NextStateMachinePass(Tick - 1, Randoms[entity].Seed, interval);
                    if (pass > Tick)
                    {
                        C3CombatDecisionSchedule schedule = Schedules[entity];
                        schedule.NextTick = pass;
                        Schedules[entity] = schedule;
                        QueuedDecisions.SetComponentEnabled(entity, false);
                        Scheduled.Enqueue(entity, pass);
                        return;
                    }
                }
                Add(entity, false);
            }

            private void Add(Entity entity, bool scheduled)
            {
                Due.Add(entity);
                DueScheduled.Add(scheduled);
            }
        }


    }

    internal readonly struct C3CombatEntity
    {
        public C3CombatEntity(ulong id, Entity entity)
        {
            Id = id;
            Entity = entity;
        }

        public ulong Id { get; }
        public Entity Entity { get; }
    }

}
