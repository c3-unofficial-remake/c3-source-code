// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Jobs;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3AuthorityCommandExecutionSystem))]
    [UpdateBefore(typeof(C3NavigationPathSystem))]
    public partial class C3UnitNavigationSystem : SystemBase
    {
        private static readonly ProfilerMarker OrdersMarker = new("C3.Unit.Orders");
        private static readonly ProfilerMarker NavigationMarker = new("C3.Unit.Navigation");
        private EntityQuery orderRecipients;
        private EntityQuery combatOutboxes;
        private EntityQuery navigationRequesters;
        private EntityQuery navigationGoals;
        private EntityQuery moveOrders;

        protected override void OnCreate()
        {
            orderRecipients = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3OrderRequest>()
                .Build(this);
            combatOutboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            navigationRequesters = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NavigationRequest>()
                .Build(this);
            navigationGoals = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Unit, C3NavigationGoal, C3NavigationGoalPathState>()
                .Build(this);
            moveOrders = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Unit, C3UnitOrder, C3UnitOrderRevision>()
                .Build(this);
            RequireForUpdate<C3NavigationMap>();
            RequireForUpdate<C3World.C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            Dependency.Complete();
            if (World.GetExistingSystemManaged<C3NavigationPathSystem>() is { } paths)
                paths.Sequential = C3SimulationDeterminism.ForceSequential(EntityManager);
            Entity outbox = combatOutboxes.CalculateEntityCount() == 1
                ? combatOutboxes.GetSingletonEntity()
                : Entity.Null;
            using (OrdersMarker.Auto())
                C3OrderState.Process(ref CheckedStateRef, orderRecipients, outbox);
            // Replacing a pursuit path must resolve before this tick's step;
            // clearing it after pathfinding makes a moving target cost a tick.
            using (NavigationMarker.Auto())
            {
                Dependency = C3NavigationState.Schedule(
                    this, navigationRequesters, navigationGoals, moveOrders, Dependency);
                Dependency.Complete();
            }
        }
    }

    internal static class C3NavigationState
    {
        // Every pass reads and writes only the visited unit's own navigation
        // state, so each runs in parallel; the passes stay chained in order.
        internal static JobHandle Schedule(C3UnitNavigationSystem owner, EntityQuery requesters, EntityQuery goals, EntityQuery moveOrders,
            JobHandle dependency)
        {
            dependency = new ProcessMoveOrders
            {
                NavigationGoals = owner.GetComponentTypeHandle<C3NavigationGoal>(true),
                NavigationRequests = owner.GetBufferTypeHandle<C3NavigationRequest>(false),
                UnitOrders = owner.GetBufferTypeHandle<C3UnitOrder>(true),
                CombatStateRequests = owner.GetBufferTypeHandle<C3CombatStateRequest>(true),
                CombatRuntimes = owner.GetComponentTypeHandle<C3CombatRuntime>(true),
                ActivityRequests = owner.GetBufferTypeHandle<C3ActivityRequest>(false),
            }.ScheduleParallel(moveOrders, dependency);
            return ScheduleRequests(owner, requesters, goals, dependency);
        }

        internal static JobHandle ScheduleRequests(SystemBase owner, EntityQuery requesters, EntityQuery goals,
            JobHandle dependency)
        {
            dependency = new ProcessRequests
            {
                NavigationGoals = owner.GetComponentTypeHandle<C3NavigationGoal>(false),
                NavigationGoalPathStates = owner.GetComponentTypeHandle<C3NavigationGoalPathState>(false),
                NavigationCompletions = owner.GetComponentTypeHandle<C3NavigationCompletion>(false),
                NavigationPathRequests = owner.GetComponentTypeHandle<C3NavigationPathRequest>(false),
                NavigationPathQueryResults = owner.GetComponentTypeHandle<C3NavigationPathQueryResult>(false),
                UnitExternalWaypoints = owner.GetComponentTypeHandle<C3UnitExternalWaypoint>(false),
                NavigationWaypointCursors = owner.GetComponentTypeHandle<C3NavigationWaypointCursor>(false),
                NavigationRequests = owner.GetBufferTypeHandle<C3NavigationRequest>(false),
                NavigationWaypoints = owner.GetBufferTypeHandle<C3NavigationWaypoint>(false),
            }.ScheduleParallel(requesters, dependency);
            return new ProcessChangedGoals
            {
                NavigationGoals = owner.GetComponentTypeHandle<C3NavigationGoal>(true),
                NavigationGoalPathStates = owner.GetComponentTypeHandle<C3NavigationGoalPathState>(false),
                NavigationPathRequests = owner.GetComponentTypeHandle<C3NavigationPathRequest>(false),
                NavigationPathQueryResults = owner.GetComponentTypeHandle<C3NavigationPathQueryResult>(false),
                UnitExternalWaypoints = owner.GetComponentTypeHandle<C3UnitExternalWaypoint>(false),
                NavigationWaypointCursors = owner.GetComponentTypeHandle<C3NavigationWaypointCursor>(false),
                NavigationWaypoints = owner.GetBufferTypeHandle<C3NavigationWaypoint>(false),
                ActivityRequests = owner.GetBufferTypeHandle<C3ActivityRequest>(false),
            }.ScheduleParallel(goals, dependency);
        }

        [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
        private struct ProcessMoveOrders : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<C3NavigationGoal> NavigationGoals;
            public BufferTypeHandle<C3NavigationRequest> NavigationRequests;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> UnitOrders;
            [ReadOnly] public BufferTypeHandle<C3CombatStateRequest> CombatStateRequests;
            [ReadOnly] public ComponentTypeHandle<C3CombatRuntime> CombatRuntimes;
            public BufferTypeHandle<C3ActivityRequest> ActivityRequests;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var unitOrders = chunk.GetBufferAccessorRO(ref UnitOrders);
                bool hasGoals = chunk.Has(ref NavigationGoals);
                NativeArray<C3NavigationGoal> goals = hasGoals ? chunk.GetNativeArray(ref NavigationGoals) : default;
                EnabledMask goalMask = hasGoals ? chunk.GetEnabledMask(ref NavigationGoals) : default;
                bool hasCombatRuntimes = chunk.Has(ref CombatRuntimes);
                NativeArray<C3CombatRuntime> combatRuntimes = hasCombatRuntimes
                    ? chunk.GetNativeArray(ref CombatRuntimes) : default;
                bool hasCombatRequests = chunk.Has(ref CombatStateRequests);
                var combatRequests = hasCombatRequests ? chunk.GetBufferAccessorRO(ref CombatStateRequests) : default;
                bool hasNavRequests = chunk.Has(ref NavigationRequests);
                var navRequests = hasNavRequests ? chunk.GetBufferAccessorRW(ref NavigationRequests) : default;
                bool hasActivityRequests = chunk.Has(ref ActivityRequests);
                var activityRequests = hasActivityRequests ? chunk.GetBufferAccessorRW(ref ActivityRequests) : default;

                var iterator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (iterator.NextEntityIndex(out int index))
                {
                    if (!C3UnitOrderAccess.TryGet(unitOrders[index], out C3UnitOrder order) ||
                        order.Kind is not (C3UnitOrderKind.Move or C3UnitOrderKind.Patrol))
                        continue;

                    C3NavigationGoal previous = goals[index];
                    bool goalEnabled = goalMask.GetBit(index);
                    float2 direction = C3UnitCollisionResolution.NormalizeSafe(
                        order.TargetDirection,
                        new float2(0f, 1f));
                    if (goalEnabled &&
                        previous.Kind == C3NavigationGoalKind.Move &&
                        C3UnitCollisionResolution.Dot(previous.Destination - order.Destination, previous.Destination - order.Destination) <
                            0.000001f &&
                        C3UnitCollisionResolution.Dot(previous.TargetDirection - direction, previous.TargetDirection - direction) <
                            0.000001f)
                    {
                        continue;
                    }

                    bool walkingOn = goalEnabled &&
                        previous.Kind == C3NavigationGoalKind.Move &&
                        hasCombatRuntimes &&
                        combatRuntimes[index].Phase == C3CombatPhase.Idle && combatRuntimes[index].ReadySlot == 0;
                    if (!walkingOn && hasCombatRequests)
                    {
                        bool blocked = false;
                        DynamicBuffer<C3CombatStateRequest> pending = combatRequests[index];
                        for (int r = 0; r < pending.Length; r++)
                        {
                            if (pending[r].Kind == C3CombatStateRequestKind.ResetForOrder)
                            {
                                blocked = true;
                                break;
                            }
                        }
                        if (blocked) continue;
                    }

                    uint revision = previous.Revision == uint.MaxValue
                        ? throw new System.InvalidOperationException(
                            "The navigation goal revision space is exhausted.")
                        : previous.Revision + 1;
                    if (hasNavRequests)
                        navRequests[index].Add(new C3NavigationRequest
                        {
                            Kind = C3NavigationRequestKind.SetGoal,
                            Goal = new C3NavigationGoal
                            {
                                Kind = C3NavigationGoalKind.Move,
                                Destination = order.Destination,
                                TargetDirection = direction,
                                Revision = revision
                            }
                        });
                    if (hasActivityRequests)
                    {
                        activityRequests[index].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Navigating });
                    }
                }
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
        private struct ProcessRequests : IJobChunk
        {
            public ComponentTypeHandle<C3NavigationGoal> NavigationGoals;
            public ComponentTypeHandle<C3NavigationGoalPathState> NavigationGoalPathStates;
            public ComponentTypeHandle<C3NavigationCompletion> NavigationCompletions;
            public ComponentTypeHandle<C3NavigationPathRequest> NavigationPathRequests;
            public ComponentTypeHandle<C3NavigationPathQueryResult> NavigationPathQueryResults;
            public ComponentTypeHandle<C3UnitExternalWaypoint> UnitExternalWaypoints;
            public ComponentTypeHandle<C3NavigationWaypointCursor> NavigationWaypointCursors;
            public BufferTypeHandle<C3NavigationRequest> NavigationRequests;
            public BufferTypeHandle<C3NavigationWaypoint> NavigationWaypoints;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var allRequests = chunk.GetBufferAccessorRW(ref NavigationRequests);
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

                NativeArray<C3NavigationGoal> goals = chunk.GetNativeArray(ref NavigationGoals);
                NativeArray<C3NavigationGoalPathState> pathStates = chunk.GetNativeArray(ref NavigationGoalPathStates);
                NativeArray<C3NavigationCompletion> completions = chunk.GetNativeArray(ref NavigationCompletions);
                bool hasWaypoints = chunk.Has(ref NavigationWaypoints);
                var waypoints = hasWaypoints ? chunk.GetBufferAccessorRW(ref NavigationWaypoints) : default;
                bool hasCursors = chunk.Has(ref NavigationWaypointCursors);
                NativeArray<C3NavigationWaypointCursor> cursors = hasCursors
                    ? chunk.GetNativeArray(ref NavigationWaypointCursors) : default;
                NativeArray<C3NavigationPathQueryResult> queryResults = chunk.GetNativeArray(ref NavigationPathQueryResults);
                EnabledMask goalMask = chunk.GetEnabledMask(ref NavigationGoals);

                var iterator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (iterator.NextEntityIndex(out int entityIndex))
                {
                    DynamicBuffer<C3NavigationRequest> requests = allRequests[entityIndex];
                    if (requests.Length == 0) continue;
                    int lastSetGoal = -1;
                    for (int index = 0; index < requests.Length; index++)
                    {
                        if (requests[index].Kind == C3NavigationRequestKind.SetGoal) lastSetGoal = index;
                    }
                    for (int index = 0; index < requests.Length; index++)
                    {
                        C3NavigationRequest request = requests[index];
                        // A goal replaced in the same tick keeps the route
                        // being walked, so the walker keeps it until the new
                        // goal's route applies.
                        if (request.Kind == C3NavigationRequestKind.ClearGoal && index < lastSetGoal)
                        {
                            continue;
                        }
                        if (request.Kind == C3NavigationRequestKind.Repath)
                        {
                            // A waiting request is solved from where the unit
                            // is when its batch launches; asking again would
                            // drop the route its batch is solving.
                            C3NavigationGoal current = goals[entityIndex];
                            if (goalMask.GetBit(entityIndex) &&
                                current.Revision == request.Goal.Revision &&
                                !chunk.IsComponentEnabled(ref NavigationPathRequests, entityIndex))
                            {
                                pathStates[entityIndex] = default(C3NavigationGoalPathState);
                            }
                            continue;
                        }
                        if (request.Kind != C3NavigationRequestKind.SetGoal)
                        {
                            C3NavigationGoal current = goals[entityIndex];
                            bool completing = request.Kind == C3NavigationRequestKind.CompleteGoal;
                            if (completing && current.Revision != request.Goal.Revision)
                            {
                                continue;
                            }

                            if (goalMask.GetBit(entityIndex))
                            {
                                completions[entityIndex] = new C3NavigationCompletion
                                {
                                    Revision = current.Revision,
                                    Outcome = completing ? request.Outcome : C3NavigationOutcome.Cancelled
                                };
                            }
                            chunk.SetComponentEnabled(ref NavigationGoals, entityIndex, false);
                            chunk.SetComponentEnabled(ref NavigationPathRequests, entityIndex, false);
                            chunk.SetComponentEnabled(ref NavigationPathQueryResults, entityIndex, false);
                            chunk.SetComponentEnabled(ref UnitExternalWaypoints, entityIndex, false);
                            if (hasWaypoints) waypoints[entityIndex].Clear();
                            if (hasCursors)
                            {
                                C3NavigationWaypointCursor cursor = cursors[entityIndex];
                                cursor.PathRevision++;
                                cursor.DestinationTurnSpeedRadians = 0f;
                                cursors[entityIndex] = cursor;
                            }
                            continue;
                        }

                        goals[entityIndex] = request.Goal;
                        completions[entityIndex] = default(C3NavigationCompletion);
                        if (request.HasDirectWaypoint != 0)
                        {
                            pathStates[entityIndex] = new C3NavigationGoalPathState
                            {
                                Revision = request.Goal.Revision
                            };
                            DynamicBuffer<C3NavigationWaypoint> wp = waypoints[entityIndex];
                            wp.Clear();
                            wp.Add(new C3NavigationWaypoint { Position = request.DirectWaypoint });
                            cursors[entityIndex] = new C3NavigationWaypointCursor
                            {
                                PathRevision = cursors[entityIndex].PathRevision + 1
                            };
                            queryResults[entityIndex] = new C3NavigationPathQueryResult
                            {
                                Status = C3NavigationStaticPathStatus.Direct,
                                Minimum = request.DirectWaypoint,
                                Maximum = request.DirectWaypoint,
                                WaypointPolicy = request.Goal.WaypointPolicy
                            };
                            chunk.SetComponentEnabled(ref NavigationPathRequests, entityIndex, false);
                            chunk.SetComponentEnabled(ref NavigationPathQueryResults, entityIndex, true);
                            chunk.SetComponentEnabled(ref UnitExternalWaypoints, entityIndex, false);
                        }

                        chunk.SetComponentEnabled(ref NavigationGoals, entityIndex, true);
                    }

                    requests.Clear();
                }
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.High)]
        private struct ProcessChangedGoals : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<C3NavigationGoal> NavigationGoals;
            public ComponentTypeHandle<C3NavigationGoalPathState> NavigationGoalPathStates;
            public ComponentTypeHandle<C3NavigationPathRequest> NavigationPathRequests;
            public ComponentTypeHandle<C3NavigationPathQueryResult> NavigationPathQueryResults;
            public ComponentTypeHandle<C3UnitExternalWaypoint> UnitExternalWaypoints;
            public ComponentTypeHandle<C3NavigationWaypointCursor> NavigationWaypointCursors;
            public BufferTypeHandle<C3NavigationWaypoint> NavigationWaypoints;
            public BufferTypeHandle<C3ActivityRequest> ActivityRequests;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<C3NavigationGoal> goals = chunk.GetNativeArray(ref NavigationGoals);
                NativeArray<C3NavigationGoalPathState> states = chunk.GetNativeArray(ref NavigationGoalPathStates);
                bool hasChanged = false;
                var scan = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (scan.NextEntityIndex(out int index))
                {
                    if (states[index].Revision != goals[index].Revision)
                    {
                        hasChanged = true;
                        break;
                    }
                }
                if (!hasChanged) return;

                NativeArray<C3NavigationPathRequest> pathRequests = chunk.GetNativeArray(ref NavigationPathRequests);
                NativeArray<C3NavigationPathQueryResult> results = chunk.GetNativeArray(ref NavigationPathQueryResults);
                NativeArray<C3NavigationWaypointCursor> cursors = chunk.GetNativeArray(ref NavigationWaypointCursors);
                var waypoints = chunk.GetBufferAccessorRW(ref NavigationWaypoints);
                bool hasActivity = chunk.Has(ref ActivityRequests);
                var activityRequests = hasActivity ? chunk.GetBufferAccessorRW(ref ActivityRequests) : default;

                var iterator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (iterator.NextEntityIndex(out int index))
                {
                    C3NavigationGoal goal = goals[index];
                    if (states[index].Revision == goal.Revision) continue;

                    // A unit walking a solved route keeps it until the new
                    // one applies: dropping it would stop the walker for the
                    // batch's latency, and a pursuer asked again sooner than
                    // that would never move. An authored one, a corridor
                    // into a mine, a ferry or out of a building, ends here.
                    bool walking = chunk.IsComponentEnabled(ref NavigationPathQueryResults, index) &&
                        results[index].Solved &&
                        cursors[index].Index < waypoints[index].Length;
                    if (!walking)
                    {
                        waypoints[index].Clear();
                        cursors[index] = new C3NavigationWaypointCursor
                        {
                            PathRevision = cursors[index].PathRevision + 1
                        };
                        chunk.SetComponentEnabled(ref NavigationPathQueryResults, index, false);
                        chunk.SetComponentEnabled(ref UnitExternalWaypoints, index, false);
                    }
                    pathRequests[index] = new C3NavigationPathRequest
                    {
                        Destination = goal.Destination,
                        Sequence = pathRequests[index].Sequence + 1
                    };
                    chunk.SetComponentEnabled(ref NavigationPathRequests, index, true);
                    states[index] = new C3NavigationGoalPathState { Revision = goal.Revision };
                    if (hasActivity)
                    {
                        activityRequests[index].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Navigating });
                    }
                }
            }
        }
    }
}
