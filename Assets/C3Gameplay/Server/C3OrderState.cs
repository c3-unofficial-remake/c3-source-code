// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3Gameplay
{
    internal struct C3MoveCompletion
    {
        public Entity Unit;
        public bool Arrived;
    }

    // The order owner: applies order requests and completes order heads.
    // Lookups, so a whole tick's requests apply in one Burst job; a mass
    // order of every unit costs no managed call per unit.
    internal struct C3OrderState
    {
        // Orders are valid in worlds that do not load combat. The combat
        // queue is an optional adapter used only when an ordered unit has
        // combat state; Entity.Null skips it.
        public BufferLookup<C3UnitOrder> Orders;
        public BufferLookup<C3OrderRequest> Requests;
        public ComponentLookup<C3UnitOrderRevision> Revisions;
        [ReadOnly] public ComponentLookup<C3StaticAttacker> StaticAttackers;
        [ReadOnly] public ComponentLookup<C3NavigationGoal> Goals;
        public BufferLookup<C3NavigationRequest> NavigationRequests;
        [ReadOnly] public ComponentLookup<C3CombatRuntime> CombatRuntimes;
        [ReadOnly] public ComponentLookup<C3LifeState> Lives;
        public BufferLookup<C3CombatStateRequest> CombatStateRequests;
        public BufferLookup<C3SquadRequest> SquadRequests;
        public ComponentLookup<C3CombatReplication> CombatReplication;
        public ComponentLookup<C3ActivityReplication> ActivityReplication;
        public ComponentLookup<C3SurfaceWorkerCargo> Cargo;
        public ComponentLookup<C3CargoReplication> CargoReplication;
        [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
        public BufferLookup<C3ActivityRequest> ActivityRequests;
        public C3CombatWorkQueueLookups Queues;

        internal static C3OrderState Create(ref SystemState state, Entity outbox) => new()
        {
            Orders = state.GetBufferLookup<C3UnitOrder>(),
            Requests = state.GetBufferLookup<C3OrderRequest>(),
            Revisions = state.GetComponentLookup<C3UnitOrderRevision>(),
            StaticAttackers = state.GetComponentLookup<C3StaticAttacker>(true),
            Goals = state.GetComponentLookup<C3NavigationGoal>(true),
            NavigationRequests = state.GetBufferLookup<C3NavigationRequest>(),
            CombatRuntimes = state.GetComponentLookup<C3CombatRuntime>(true),
            Lives = state.GetComponentLookup<C3LifeState>(true),
            CombatStateRequests = state.GetBufferLookup<C3CombatStateRequest>(),
            SquadRequests = state.GetBufferLookup<C3SquadRequest>(),
            CombatReplication = state.GetComponentLookup<C3CombatReplication>(),
            ActivityReplication = state.GetComponentLookup<C3ActivityReplication>(),
            Cargo = state.GetComponentLookup<C3SurfaceWorkerCargo>(),
            CargoReplication = state.GetComponentLookup<C3CargoReplication>(),
            Activities = state.GetComponentLookup<C3UnitActivity>(true),
            ActivityRequests = state.GetBufferLookup<C3ActivityRequest>(),
            Queues = C3CombatWorkQueueLookups.Create(ref state, outbox)
        };

        internal static void Process(
            ref SystemState state,
            EntityQuery recipients,
            Entity outbox)
        {
            if (recipients.IsEmpty)
            {
                return;
            }

            using NativeList<Entity> entities = C3UnitWorkQuery.Requests<C3OrderRequest>(
                state.EntityManager, recipients);
            new ProcessJob
            {
                Recipients = entities.AsArray(),
                State = Create(ref state, outbox)
            }.Run();
        }

        internal static void CompleteHeads(ref SystemState state, NativeQueue<C3MoveCompletion> completed, Entity outbox)
        {
            if (completed.IsEmpty()) return;
            new CompleteHeadsJob
            {
                Completed = completed,
                State = Create(ref state, outbox),
                Transports = state.GetComponentLookup<C3Transport>()
            }.Run();
        }

        [BurstCompile]
        private struct ProcessJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Recipients;
            public C3OrderState State;

            public void Execute()
            {
                foreach (Entity entity in Recipients)
                {
                    DynamicBuffer<C3OrderRequest> requests = State.Requests[entity];
                    for (int requestIndex = 0; requestIndex < requests.Length; requestIndex++)
                    {
                        // Applying never adds an order request, so the
                        // buffer stays where it is.
                        State.ApplyRequest(entity, requests[requestIndex]);
                    }

                    requests.Clear();
                    // Frees the heap block: the buffer keeps no elements in the chunk.
                    requests.TrimExcess();
                }
            }
        }

        [BurstCompile]
        private struct CompleteHeadsJob : IJob
        {
            public NativeQueue<C3MoveCompletion> Completed;
            public C3OrderState State;
            public ComponentLookup<C3Transport> Transports;

            public void Execute()
            {
                while (Completed.TryDequeue(out C3MoveCompletion completed))
                {
                    Entity unit = completed.Unit;
                    if (Transports.HasComponent(unit))
                    {
                        // The completed order still identifies the landing
                        // even when arrival and order removal share a tick.
                        bool landed = completed.Arrived &&
                            C3UnitOrderAccess.TryGet(State.Orders[unit], out C3UnitOrder order) && order.IsLanding;
                        Transports.GetRefRW(unit).ValueRW.Landing = landed ? (byte)1 : (byte)0;
                    }
                    State.CompleteHead(unit);
                }
            }
        }

        private void ActivateHead(Entity recipient)
        {
            DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
            bool isStatic = StaticAttackers.HasComponent(recipient);
            if (isStatic && orders.Length > 0 &&
                orders[0].Kind == C3UnitOrderKind.Move)
            {
                throw new System.InvalidOperationException(
                    "A static attacker cannot activate a move order.");
            }

            if (isStatic)
            {
                return;
            }

            if (orders.Length == 0)
            {
                C3NavigationCommands.ClearGoal(NavigationRequests, recipient);
                // The combat decision settles an armed unit's activity; an
                // unarmed one (a drummer) would walk on the spot.
                if (!CombatRuntimes.HasComponent(recipient) && ActivityRequests.HasBuffer(recipient) &&
                    Activities.TryGetComponent(recipient, out C3UnitActivity activity) &&
                    activity.Kind == C3UnitActivityKind.Navigating)
                    ActivityRequests[recipient].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Idle });
                return;
            }

            C3UnitOrder head = orders[0];
            if (head.Kind is C3UnitOrderKind.Move or C3UnitOrderKind.Patrol)
            {
                C3NavigationCommands.ClearGoal(NavigationRequests, recipient);
                return;
            }

            if (head.Kind == C3UnitOrderKind.Build)
            {
                C3NavigationCommands.SetGoal(NavigationRequests, recipient, new C3NavigationGoal
                {
                    Kind = C3NavigationGoalKind.BuildApproach,
                    Destination = head.BuilderPoint,
                    // Construction faces the site from the actual arrival
                    // position, which navigation may move away from this slot.
                    TargetDirection = default,
                    Revision = NextNavigationGoalRevision(recipient)
                });
                return;
            }

            if (head.Kind == C3UnitOrderKind.Board)
            {
                C3NavigationCommands.SetGoal(NavigationRequests, recipient, new C3NavigationGoal
                {
                    Kind = C3NavigationGoalKind.Board,
                    Destination = head.Destination,
                    TargetDirection = default,
                    Revision = NextNavigationGoalRevision(recipient)
                });
                return;
            }

            if (head.Kind == C3UnitOrderKind.Gather)
            {
                C3NavigationCommands.SetGoal(NavigationRequests, recipient, new C3NavigationGoal
                {
                    Kind = C3NavigationGoalKind.GatherApproach,
                    Destination = head.Destination,
                    TargetDirection = default,
                    Revision = NextNavigationGoalRevision(recipient)
                });
                return;
            }

            C3NavigationCommands.ClearGoal(NavigationRequests, recipient);
        }

        private void CancelCombat(Entity recipient)
        {
            if (CombatRuntimes.HasComponent(recipient) &&
                CombatStateRequests.HasBuffer(recipient))
            {
                CombatStateRequests[recipient].Add(
                    new C3CombatStateRequest
                    {
                        Kind = C3CombatStateRequestKind.ResetForOrder
                    });
            }
        }

        internal void ApplyRequest(Entity recipient, C3OrderRequest request)
        {
            // A corpse takes only its clear: a move the player gave before
            // the death reaches authority after it, and would walk the corpse.
            if (Lives.TryGetComponent(recipient, out C3LifeState life) && !life.IsAlive &&
                request.Kind is not (C3OrderRequestKind.Clear or C3OrderRequestKind.DisbandSquad))
                return;

            if (request.Kind == C3OrderRequestKind.CompleteHead)
            {
                CompleteHead(recipient);
                return;
            }

            if (request.Kind is C3OrderRequestKind.Clear or C3OrderRequestKind.DisbandSquad)
            {
                ClearNow(recipient);
                if (request.Kind == C3OrderRequestKind.DisbandSquad)
                    SquadRequests[recipient].Add(new C3SquadRequest { Disband = 1 });
                return;
            }

            if (request.Kind == C3OrderRequestKind.UpdateAttackTarget)
            {
                DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
                if (orders.Length > 0 &&
                    orders[0].Kind == C3UnitOrderKind.Attack)
                {
                    C3UnitOrder head = orders[0];
                    head.TargetEntityId = request.AttackTargetEntityId;
                    head.Flags = request.AttackFlags;
                    orders[0] = head;
                }

                IncrementRevision(recipient);
                return;
            }

            if (request.Kind == C3OrderRequestKind.UpdateBuilderPoint)
            {
                DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
                if (orders.Length > 0 && orders[0].Kind == C3UnitOrderKind.Build &&
                    orders[0].TargetEntityId == request.Order.TargetEntityId)
                {
                    C3UnitOrder head = orders[0];
                    head.BuilderPoint = request.Order.BuilderPoint;
                    head.TargetDirection = request.Order.TargetDirection;
                    orders[0] = head;
                    IncrementRevision(recipient);
                    ActivateAndMark(recipient);
                }
                return;
            }

            if (request.Kind == C3OrderRequestKind.UpdateGatherAnchor)
            {
                if (Orders.HasBuffer(recipient) &&
                    TryGetActiveKind(recipient, C3UnitOrderKind.Gather, out int activeIndex))
                {
                    DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
                    C3UnitOrder head = orders[activeIndex];
                    if (head.IsSurfaceGather != 0)
                    {
                        head.Destination = request.GatherAnchor;
                        orders[activeIndex] = head;
                    }

                    IncrementRevision(recipient);
                }

                return;
            }

            bool wasGuarding = HasGuard(Orders[recipient]);
            bool headChanged;
            if (request.ReplaceInfiniteGather != 0 &&
                request.QueueMode == C3OrderQueueMode.Append &&
                TryReplaceInfiniteGather(recipient, request.Order, out headChanged))
            {
                IncrementRevision(recipient);
            }
            else
            {
                headChanged = WriteOrder(recipient, request.Order, request.QueueMode);
            }

            // A paused or queued gather order can be replaced before it ever runs.
            if (request.Order.Kind == C3UnitOrderKind.Gather && request.Order.IsSurfaceGather != 0 &&
                Cargo.TryGetComponent(recipient, out C3SurfaceWorkerCargo cargo) &&
                !cargo.IsEmpty && cargo.Kind != request.Order.GatherResourceKind)
            {
                Cargo[recipient] = default;
                Cargo.SetComponentEnabled(recipient, false);
                if (CargoReplication.HasComponent(recipient))
                    CargoReplication.SetComponentEnabled(recipient, true);
            }

            MarkGuardReplication(recipient, wasGuarding);
            if (!headChanged) return;

            if (request.CancelCombat != 0)
            {
                CancelCombat(recipient);
            }

            ActivateAndMark(recipient);
        }

        internal void CompleteHead(Entity recipient)
        {
            if (!Orders.HasBuffer(recipient)) return;
            DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
            if (orders.Length == 0) return;
            bool wasGuarding = HasGuard(orders);
            if (orders[0].Kind == C3UnitOrderKind.Patrol)
            {
                C3UnitOrder patrol = orders[0];
                (patrol.Destination, patrol.PatrolOrigin) = (patrol.PatrolOrigin, patrol.Destination);
                patrol.TargetDirection = math.normalizesafe(patrol.Destination - patrol.PatrolOrigin,
                    new float2(0, 1));
                orders[0] = patrol;
            }
            else orders.RemoveAt(0);
            IncrementRevision(recipient);
            MarkGuardReplication(recipient, wasGuarding);
            ActivateAndMark(recipient);
        }

        private void ClearNow(Entity recipient)
        {
            if (!Orders.HasBuffer(recipient)) return;
            bool wasGuarding = HasGuard(Orders[recipient]);
            Orders[recipient].Clear();
            IncrementRevision(recipient);
            MarkGuardReplication(recipient, wasGuarding);
            CancelCombat(recipient);
            ActivateAndMark(recipient);
        }

        private static bool HasGuard(DynamicBuffer<C3UnitOrder> orders)
        {
            for (int index = 0; index < orders.Length; index++)
                if (orders[index].Kind == C3UnitOrderKind.Guard) return true;
            return false;
        }

        private void MarkGuardReplication(Entity recipient, bool wasGuarding)
        {
            if (wasGuarding != HasGuard(Orders[recipient]) && CombatReplication.HasComponent(recipient))
                CombatReplication.SetComponentEnabled(recipient, true);
        }

        private void ActivateAndMark(Entity recipient)
        {
            ActivateHead(recipient);
            if (CombatRuntimes.HasComponent(recipient) && CombatStateRequests.HasBuffer(recipient))
                CombatStateRequests[recipient].Add(new C3CombatStateRequest
                    { Kind = C3CombatStateRequestKind.ForgetApproach });
            if (SquadRequests.HasBuffer(recipient) &&
                C3UnitOrderAccess.TryGet(Orders[recipient], out C3UnitOrder head))
            {
                SquadRequests[recipient].Add(new C3SquadRequest { Order = head });
            }
            // Gathering classification is part of the replicated activity
            // track. An order can change that classification while the
            // visible activity remains Navigating or Idle.
            if (ActivityReplication.HasComponent(recipient))
            {
                ActivityReplication.SetComponentEnabled(recipient, true);
            }
            Queues.MarkDecision(recipient);
        }

        private uint NextNavigationGoalRevision(Entity recipient)
        {
            C3NavigationGoal goal = Goals[recipient];
            if (goal.Revision == uint.MaxValue)
                throw new System.InvalidOperationException("The navigation goal revision space is exhausted.");
            return goal.Revision + 1;
        }

        private bool TryGetActiveKind(Entity recipient, C3UnitOrderKind kind, out int activeIndex)
        {
            activeIndex = 0;
            DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
            return orders.Length > 0 && orders[0].Kind == kind;
        }

        // The original's 12-order cap is deliberately not ported.
        private bool WriteOrder(Entity recipient, C3UnitOrder order, C3OrderQueueMode queueMode)
        {
            DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
            bool headChanged = true;
            switch (queueMode)
            {
                case C3OrderQueueMode.Replace:
                    orders.Clear();
                    orders.Add(order);
                    break;
                case C3OrderQueueMode.Append:
                    if (order.Kind == C3UnitOrderKind.Gather)
                    {
                        headChanged = orders.Length == 0;
                        orders.Add(order);
                    }
                    else
                    {
                        int gatherIndex = orders.Length;
                        for (int index = orders.Length - 1; index >= 0; index--)
                        {
                            if (orders[index].Kind == C3UnitOrderKind.Gather)
                                gatherIndex = index;
                        }
                        if (order.Kind == C3UnitOrderKind.Patrol && gatherIndex > 0 &&
                            orders[gatherIndex - 1].Kind == C3UnitOrderKind.Move)
                        {
                            order.PatrolOrigin = orders[gatherIndex - 1].Destination;
                            order.TargetDirection = math.normalizesafe(order.Destination - order.PatrolOrigin,
                                new float2(0, 1));
                        }
                        orders.Insert(gatherIndex, order);
                        headChanged = gatherIndex == 0;
                    }
                    break;
                case C3OrderQueueMode.Prepend:
                    orders.Insert(0, order);
                    break;
                default:
                    throw new System.ArgumentOutOfRangeException(nameof(queueMode),
                        "The unit order queue mode is invalid.");
            }
            IncrementRevision(recipient);
            return headChanged;
        }

        private bool TryReplaceInfiniteGather(Entity recipient, C3UnitOrder replacement, out bool headChanged)
        {
            headChanged = false;
            DynamicBuffer<C3UnitOrder> orders = Orders[recipient];
            for (int index = orders.Length - 1; index >= 0; index--)
            {
                if (orders[index].Kind == C3UnitOrderKind.Gather)
                {
                    orders[index] = replacement;
                    headChanged = index == 0;
                    return true;
                }
            }
            return false;
        }

        private void IncrementRevision(Entity recipient)
        {
            C3UnitOrderRevision revision = Revisions[recipient];
            if (revision.Value == uint.MaxValue)
                throw new System.InvalidOperationException("The unit order revision space is exhausted.");
            revision.Value++;
            Revisions[recipient] = revision;
        }
    }
}
