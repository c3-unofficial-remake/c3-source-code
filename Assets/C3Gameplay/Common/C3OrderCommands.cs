// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public static class C3OrderCommands
    {
        public static bool SetCombatPolicy(
            EntityManager entityManager,
            Entity recipient,
            C3CombatPolicyFlags flags)
        {
            const C3CombatPolicyFlags valid =
                C3CombatPolicyFlags.AutoAcquire |
                C3CombatPolicyFlags.HoldGround |
                C3CombatPolicyFlags.Peace;
            if (!entityManager.Exists(recipient) ||
                !entityManager.HasComponent<C3CombatPolicy>(recipient) ||
                (flags & ~valid) != 0)
            {
                return false;
            }

            entityManager.SetComponentData(recipient, new C3CombatPolicy
            {
                Flags = flags
            });

            using EntityQuery outboxes = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            if (!outboxes.IsEmpty)
            {
                C3CombatWorkQueues.MarkDecision(
                    entityManager,
                    outboxes.GetSingletonEntity(),
                    recipient);
            }

            return true;
        }

        public static C3UnitCommandResult Move(
            EntityManager entityManager,
            Entity recipient,
            float2 destination,
            float2 targetDirection,
            uint commandPlayerSlot = 0,
            ulong formationId = 0,
            C3OrderQueueMode queueMode = C3OrderQueueMode.Replace)
        {
            if (!CanMove(entityManager, recipient))
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            if (!math.all(math.isfinite(destination)))
            {
                return C3UnitCommandResult.InvalidDestination;
            }

            if (!math.all(math.isfinite(targetDirection)) ||
                math.lengthsq(targetDirection) <= 0.000001f)
            {
                return C3UnitCommandResult.InvalidDirection;
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.Move,
                    Destination = destination,
                    TargetDirection = math.normalize(targetDirection),
                    CommandPlayerSlot = commandPlayerSlot,
                    FormationId = formationId
                },
                queueMode,
                cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult Attack(
            EntityManager entityManager,
            Entity recipient,
            ulong targetEntityId,
            C3OrderQueueMode queueMode,
            uint commandPlayerSlot = 0,
            bool preferLongRange = false)
        {
            if (!CanAcceptAttack(entityManager, recipient) ||
                targetEntityId == 0)
            {
                return targetEntityId == 0
                    ? C3UnitCommandResult.InvalidTarget
                    : C3UnitCommandResult.InvalidRecipient;
            }

            entityManager.GetBuffer<C3OrderRequest>(recipient).Add(
                AttackRequest(targetEntityId, queueMode, commandPlayerSlot, preferLongRange));
            return C3UnitCommandResult.Applied;
        }

        internal static C3UnitCommandResult Attack(
            ref RecipientLookups lookups,
            Entity recipient,
            ulong targetEntityId,
            C3OrderQueueMode queueMode,
            uint commandPlayerSlot = 0,
            bool preferLongRange = false)
        {
            if (!lookups.CanAcceptAttack(recipient) ||
                targetEntityId == 0)
            {
                return targetEntityId == 0
                    ? C3UnitCommandResult.InvalidTarget
                    : C3UnitCommandResult.InvalidRecipient;
            }

            lookups.Requests[recipient].Add(
                AttackRequest(targetEntityId, queueMode, commandPlayerSlot, preferLongRange));
            return C3UnitCommandResult.Applied;
        }

        // Every player-issued attack keeps its chosen target. An
        // auto-acquired order is the only order allowed to retarget.
        private static C3OrderRequest AttackRequest(ulong targetEntityId, C3OrderQueueMode queueMode,
            uint commandPlayerSlot, bool preferLongRange) => new()
        {
            Kind = C3OrderRequestKind.Apply,
            Order = new C3UnitOrder
            {
                Kind = C3UnitOrderKind.Attack,
                Flags = C3UnitOrderFlags.LockedTarget |
                    (preferLongRange ? C3UnitOrderFlags.PreferLongRange : C3UnitOrderFlags.None),
                TargetEntityId = targetEntityId,
                CommandPlayerSlot = commandPlayerSlot
            },
            QueueMode = queueMode,
            CancelCombat = queueMode != C3OrderQueueMode.Append ? (byte)1 : (byte)0
        };

        internal static C3OrderRequest AutoAttackRequest(ulong targetEntityId, bool retaliation) => new()
        {
            Kind = C3OrderRequestKind.Apply,
            Order = new C3UnitOrder
            {
                Kind = C3UnitOrderKind.Attack,
                Flags = C3UnitOrderFlags.AutoAcquired |
                    (retaliation ? C3UnitOrderFlags.Retaliation : C3UnitOrderFlags.None),
                TargetEntityId = targetEntityId
            },
            QueueMode = C3OrderQueueMode.Prepend,
            CancelCombat = 1
        };

        // Any mobile unit may guard, unarmed drummers included.
        public static C3UnitCommandResult Guard(
            EntityManager entityManager,
            Entity recipient,
            ulong targetEntityId,
            C3OrderQueueMode queueMode = C3OrderQueueMode.Replace,
            uint commandPlayerSlot = 0)
        {
            if (!CanMove(entityManager, recipient))
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            if (targetEntityId == 0)
            {
                return C3UnitCommandResult.InvalidTarget;
            }

            if (entityManager.HasComponent<C3CombatPolicy>(recipient))
            {
                C3CombatPolicy policy = entityManager.GetComponentData<C3CombatPolicy>(
                    recipient);
                SetCombatPolicy(
                    entityManager,
                    recipient,
                    policy.Flags & ~C3CombatPolicyFlags.HoldGround);
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.Guard,
                    TargetEntityId = targetEntityId,
                    CommandPlayerSlot = commandPlayerSlot
                },
                queueMode,
                cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult AttackPoint(
            EntityManager entityManager,
            Entity recipient,
            float2 destination,
            float2 targetDirection,
            uint commandPlayerSlot = 0,
            ulong formationId = 0,
            C3OrderQueueMode queueMode = C3OrderQueueMode.Replace)
        {
            if (!CanAcceptAttack(entityManager, recipient))
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            if (!math.all(math.isfinite(destination)))
            {
                return C3UnitCommandResult.InvalidDestination;
            }

            if (!math.all(math.isfinite(targetDirection)) ||
                math.lengthsq(targetDirection) <= 0.000001f)
            {
                return C3UnitCommandResult.InvalidDirection;
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.AttackPoint,
                    Destination = destination,
                    TargetDirection = math.normalize(targetDirection),
                    CommandPlayerSlot = commandPlayerSlot,
                    FormationId = formationId
                },
                queueMode,
                cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult Patrol(EntityManager entityManager, Entity recipient,
            float2 origin, float2 destination, uint playerSlot, C3OrderQueueMode queueMode)
        {
            if (!CanMove(entityManager, recipient) ||
                entityManager.HasComponent<C3Transport>(recipient) ||
                entityManager.HasComponent<C3SquadRuntime>(recipient) &&
                entityManager.GetComponentData<C3SquadRuntime>(recipient).SquadId != 0 &&
                entityManager.GetComponentData<C3SquadRuntime>(recipient).FormationDefinitionId > 0)
                return C3UnitCommandResult.InvalidRecipient;
            if (!math.all(math.isfinite(destination))) return C3UnitCommandResult.InvalidDestination;
            ApplyOrder(entityManager, recipient, new C3UnitOrder
            {
                Kind = C3UnitOrderKind.Patrol, Destination = destination, PatrolOrigin = origin,
                TargetDirection = math.normalizesafe(destination - origin, new float2(0, 1)),
                CommandPlayerSlot = playerSlot
            }, queueMode, cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult AttackMove(
            EntityManager entityManager,
            Entity recipient,
            float2 destination,
            float2 targetDirection,
            uint commandPlayerSlot = 0,
            ulong formationId = 0,
            C3OrderQueueMode queueMode = C3OrderQueueMode.Replace,
            bool leave = false)
        {
            if (!CanMove(entityManager, recipient)) return C3UnitCommandResult.InvalidRecipient;
            if (!math.all(math.isfinite(destination))) return C3UnitCommandResult.InvalidDestination;
            if (!math.all(math.isfinite(targetDirection)) || math.lengthsq(targetDirection) <= 0.000001f) return C3UnitCommandResult.InvalidDirection;
            C3UnitOrderFlags flags = C3UnitOrderFlags.AttackMove | (leave ? C3UnitOrderFlags.Leave : C3UnitOrderFlags.None);
            ApplyOrder(entityManager, recipient, new C3UnitOrder { Kind = C3UnitOrderKind.Move, Flags = flags, Destination = destination, TargetDirection = math.normalize(targetDirection), CommandPlayerSlot = commandPlayerSlot, FormationId = formationId }, queueMode, cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult Build(
            EntityManager entityManager,
            Entity recipient,
            ulong siteEntityId,
            float2 builderPoint,
            uint commandPlayerSlot,
            bool repair = false,
            float2 targetDirection = default,
            C3OrderQueueMode queueMode = C3OrderQueueMode.Replace)
        {
            if (!CanMove(entityManager, recipient) || siteEntityId == 0 ||
                !math.all(math.isfinite(builderPoint)) ||
                !math.all(math.isfinite(targetDirection)))
            {
                return siteEntityId == 0
                    ? C3UnitCommandResult.InvalidTarget
                    : C3UnitCommandResult.InvalidRecipient;
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.Build,
                    Flags = repair ? C3UnitOrderFlags.Repair :
                        C3UnitOrderFlags.None,
                    TargetEntityId = siteEntityId,
                    BuilderPoint = builderPoint,
                    TargetDirection = math.lengthsq(targetDirection) >
                        0.000001f
                        ? math.normalize(targetDirection)
                        : new float2(0f, 1f),
                    CommandPlayerSlot = commandPlayerSlot
                },
                queueMode,
                cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult Gather(
            EntityManager entityManager,
            Entity recipient,
            ulong targetEntityId,
            float2 targetPosition,
            uint commandPlayerSlot)
        {
            if (!CanGather(entityManager, recipient) ||
                targetEntityId == 0 ||
                !math.all(math.isfinite(targetPosition)))
            {
                return targetEntityId == 0
                    ? C3UnitCommandResult.InvalidTarget
                    : C3UnitCommandResult.InvalidRecipient;
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.Gather,
                    TargetEntityId = targetEntityId,
                    Destination = targetPosition,
                    CommandPlayerSlot = commandPlayerSlot
                },
                C3OrderQueueMode.Replace,
                cancelCombat: true);
            return C3UnitCommandResult.Applied;
        }

        // A move that moors a ferry facing the clicked shore.
        public static C3UnitCommandResult Land(
            EntityManager entityManager,
            Entity recipient,
            float2 destination,
            float2 targetDirection,
            uint commandPlayerSlot,
            C3OrderQueueMode queueMode)
        {
            if (!CanMove(entityManager, recipient) ||
                !entityManager.HasComponent<C3Transport>(recipient) ||
                !math.all(math.isfinite(destination)) ||
                !math.all(math.isfinite(targetDirection)) ||
                math.lengthsq(targetDirection) <= 0.000001f)
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.Move,
                    Flags = C3UnitOrderFlags.Landing,
                    Destination = destination,
                    TargetDirection = math.normalize(targetDirection),
                    CommandPlayerSlot = commandPlayerSlot
                },
                queueMode,
                cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult Board(
            EntityManager entityManager,
            Entity recipient,
            ulong ferryEntityId,
            float2 landingPoint,
            uint commandPlayerSlot,
            C3OrderQueueMode queueMode)
        {
            if (!CanMove(entityManager, recipient) || ferryEntityId == 0 ||
                !math.all(math.isfinite(landingPoint)))
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.Board,
                    TargetEntityId = ferryEntityId,
                    Destination = landingPoint,
                    TargetDirection = new float2(0f, 1f),
                    CommandPlayerSlot = commandPlayerSlot
                },
                queueMode,
                cancelCombat: queueMode != C3OrderQueueMode.Append);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult Fish(
            EntityManager entityManager,
            Entity recipient)
        {
            if (!CanMove(entityManager, recipient) ||
                !entityManager.HasComponent<C3FishingBoat>(recipient))
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            ApplyOrder(
                entityManager,
                recipient,
                new C3UnitOrder
                {
                    Kind = C3UnitOrderKind.Fish,
                    TargetDirection = new float2(0f, 1f)
                },
                C3OrderQueueMode.Replace,
                cancelCombat: false);
            return C3UnitCommandResult.Applied;
        }

        public static C3UnitCommandResult GatherSurface(
            EntityManager entityManager,
            Entity recipient,
            C3ResourceKind resourceKind,
            float2 anchor,
            C3OrderQueueMode queueMode,
            uint commandPlayerSlot,
            ulong initialResourceEntityId = 0)
        {
            if (!CanGather(entityManager, recipient) ||
                !entityManager.HasComponent<C3SurfaceWorkerCargo>(recipient) ||
                resourceKind is not (C3ResourceKind.Food or C3ResourceKind.Wood or
                    C3ResourceKind.Stone) ||
                !System.Enum.IsDefined(typeof(C3OrderQueueMode), queueMode) ||
                !math.all(math.isfinite(anchor)))
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            C3UnitOrder order = new()
            {
                Kind = C3UnitOrderKind.Gather,
                Destination = anchor,
                TargetDirection = new float2(0f, 1f),
                CommandPlayerSlot = commandPlayerSlot,
                GatherResourceKind = resourceKind,
                TargetEntityId = initialResourceEntityId,
                IsSurfaceGather = 1
            };
            EnqueueOrderRequest(
                entityManager,
                recipient,
                order,
                queueMode,
                cancelCombat: queueMode != C3OrderQueueMode.Append,
                replaceInfiniteGather: true);
            return C3UnitCommandResult.Applied;
        }

        // Drop every order where the unit stands.
        public static C3UnitCommandResult Stop(
            EntityManager entityManager,
            Entity recipient)
        {
            if (!CanReceiveOrders(entityManager, recipient))
            {
                return C3UnitCommandResult.InvalidRecipient;
            }

            EnqueueTransitionRequest(
                entityManager,
                recipient,
                C3OrderRequestKind.Clear);
            return C3UnitCommandResult.Applied;
        }

        internal static bool CanAcceptAttack(
            EntityManager entityManager,
            Entity recipient) =>
            CanReceiveOrders(entityManager, recipient) &&
            entityManager.HasComponent<C3CombatRuntime>(recipient);

        internal static bool CanGather(
            EntityManager entityManager,
            Entity recipient) =>
            CanMove(entityManager, recipient) &&
            entityManager.HasComponent<C3SurfaceGatherer>(recipient);

        internal static bool RequestCompleteHead(
            EntityManager entityManager,
            Entity recipient)
        {
            if (!entityManager.Exists(recipient) ||
                !entityManager.HasBuffer<C3UnitOrder>(recipient) ||
                !entityManager.HasComponent<C3UnitOrderRevision>(recipient))
            {
                return false;
            }

            if (entityManager.GetBuffer<C3UnitOrder>(recipient).Length == 0)
            {
                return false;
            }

            EnqueueTransitionRequest(
                entityManager,
                recipient,
                C3OrderRequestKind.CompleteHead);
            return true;
        }

        internal static void RequestClear(
            EntityManager entityManager,
            Entity recipient)
        {
            if (!entityManager.Exists(recipient) ||
                !entityManager.HasBuffer<C3UnitOrder>(recipient))
            {
                return;
            }

            if (HasPendingTransition(entityManager, recipient))
            {
                return;
            }

            EnqueueTransitionRequest(
                entityManager,
                recipient,
                C3OrderRequestKind.Clear);
        }

        // A death clears after whatever else is pending: combat decisions
        // retarget or complete a head on the tick a unit dies, and a corpse
        // that kept its order would walk on to its target.
        internal static void RequestDeathClear(
            EntityManager entityManager,
            Entity recipient)
        {
            if (!entityManager.HasBuffer<C3UnitOrder>(recipient))
            {
                return;
            }

            EnqueueTransitionRequest(
                entityManager,
                recipient,
                C3OrderRequestKind.Clear);
        }
        internal static void RequestBuilderPoint(
            EntityManager entityManager, Entity recipient, in C3UnitOrder order, float2 point, float2 direction)
        {
            C3UnitOrder updated = order;
            updated.BuilderPoint = point;
            updated.TargetDirection = direction;
            entityManager.GetBuffer<C3OrderRequest>(recipient).Add(new C3OrderRequest
            {
                Kind = C3OrderRequestKind.UpdateBuilderPoint,
                Order = updated
            });
        }

        internal static void RequestGatherAnchor(
            EntityManager entityManager,
            Entity recipient,
            float2 anchor)
        {
            if (!entityManager.Exists(recipient) ||
                !entityManager.HasBuffer<C3OrderRequest>(recipient) ||
                !math.all(math.isfinite(anchor)))
            {
                return;
            }

            entityManager.GetBuffer<C3OrderRequest>(recipient).Add(
                new C3OrderRequest
                {
                    Kind = C3OrderRequestKind.UpdateGatherAnchor,
                    GatherAnchor = anchor
                });
        }

        internal static bool CanReceiveOrders(
            EntityManager entityManager,
            Entity recipient) =>
            entityManager.Exists(recipient) &&
            entityManager.HasComponent<C3UnitOrderRevision>(recipient) &&
            entityManager.HasBuffer<C3UnitOrder>(recipient) &&
            entityManager.HasBuffer<C3OrderRequest>(recipient) &&
            !entityManager.HasComponent<C3ExitCorridor>(recipient) &&
            !entityManager.HasComponent<C3Interior>(recipient) &&
            !entityManager.HasComponent<C3MineCorridor>(recipient) &&
            !entityManager.HasComponent<C3TransportCorridor>(recipient) &&
            (entityManager.HasComponent<C3StaticAttacker>(recipient) ||
             (entityManager.HasComponent<C3Unit>(recipient) &&
              entityManager.HasComponent<C3NavigationGoal>(recipient)));

        // CanReceiveOrders and CanAcceptAttack over lookups, for Burst jobs.
        // Requests is writable so a job can also enqueue the order.
        internal struct RecipientLookups
        {
            [ReadOnly] public EntityStorageInfoLookup Entities;
            [ReadOnly] public ComponentLookup<C3UnitOrderRevision> Revisions;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            public BufferLookup<C3OrderRequest> Requests;
            [ReadOnly] public ComponentLookup<C3ExitCorridor> ExitCorridors;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3MineCorridor> MineCorridors;
            [ReadOnly] public ComponentLookup<C3TransportCorridor> TransportCorridors;
            [ReadOnly] public ComponentLookup<C3StaticAttacker> StaticAttackers;
            [ReadOnly] public ComponentLookup<C3Unit> Units;
            [ReadOnly] public ComponentLookup<C3NavigationGoal> Goals;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtimes;

            public static RecipientLookups Create(ref SystemState state) => new()
            {
                Entities = state.GetEntityStorageInfoLookup(),
                Revisions = state.GetComponentLookup<C3UnitOrderRevision>(true),
                Orders = state.GetBufferLookup<C3UnitOrder>(true),
                Requests = state.GetBufferLookup<C3OrderRequest>(),
                ExitCorridors = state.GetComponentLookup<C3ExitCorridor>(true),
                Interiors = state.GetComponentLookup<C3Interior>(true),
                MineCorridors = state.GetComponentLookup<C3MineCorridor>(true),
                TransportCorridors = state.GetComponentLookup<C3TransportCorridor>(true),
                StaticAttackers = state.GetComponentLookup<C3StaticAttacker>(true),
                Units = state.GetComponentLookup<C3Unit>(true),
                Goals = state.GetComponentLookup<C3NavigationGoal>(true),
                Runtimes = state.GetComponentLookup<C3CombatRuntime>(true)
            };

            public bool CanReceiveOrders(Entity recipient) =>
                Entities.Exists(recipient) &&
                Revisions.HasComponent(recipient) &&
                Orders.HasBuffer(recipient) &&
                Requests.HasBuffer(recipient) &&
                !ExitCorridors.HasComponent(recipient) &&
                !Interiors.HasComponent(recipient) &&
                !MineCorridors.HasComponent(recipient) &&
                !TransportCorridors.HasComponent(recipient) &&
                (StaticAttackers.HasComponent(recipient) ||
                 (Units.HasComponent(recipient) && Goals.HasComponent(recipient)));

            public bool CanAcceptAttack(Entity recipient) =>
                CanReceiveOrders(recipient) && Runtimes.HasComponent(recipient);

            public bool CanMove(Entity recipient) =>
                CanReceiveOrders(recipient) && !StaticAttackers.HasComponent(recipient);
        }

        private static bool CanMove(
            EntityManager entityManager,
            Entity recipient) =>
            CanReceiveOrders(entityManager, recipient) &&
            !entityManager.HasComponent<C3StaticAttacker>(recipient);

        private static void ApplyOrder(
            EntityManager entityManager,
            Entity recipient,
            C3UnitOrder order,
            C3OrderQueueMode queueMode,
            bool cancelCombat)
        {
            EnqueueOrderRequest(
                entityManager,
                recipient,
                order,
                queueMode,
                cancelCombat,
                replaceInfiniteGather: false);
        }

        private static void EnqueueOrderRequest(
            EntityManager entityManager,
            Entity recipient,
            C3UnitOrder order,
            C3OrderQueueMode queueMode,
            bool cancelCombat,
            bool replaceInfiniteGather)
        {
            if (!entityManager.HasBuffer<C3OrderRequest>(recipient))
            {
                throw new System.InvalidOperationException(
                    "An order recipient is missing its order request buffer.");
            }

            entityManager.GetBuffer<C3OrderRequest>(recipient).Add(
                new C3OrderRequest
                {
                    Kind = C3OrderRequestKind.Apply,
                    Order = order,
                    QueueMode = queueMode,
                    CancelCombat = cancelCombat ? (byte)1 : (byte)0,
                    ReplaceInfiniteGather = replaceInfiniteGather ? (byte)1 :
                        (byte)0
                });
        }

        private static void EnqueueTransitionRequest(
            EntityManager entityManager,
            Entity recipient,
            C3OrderRequestKind kind)
        {
            if (!entityManager.HasBuffer<C3OrderRequest>(recipient))
            {
                return;
            }

            entityManager.GetBuffer<C3OrderRequest>(recipient).Add(
                new C3OrderRequest { Kind = kind });
        }

        private static bool HasPendingTransition(
            EntityManager entityManager,
            Entity recipient)
        {
            if (!entityManager.HasBuffer<C3OrderRequest>(recipient))
            {
                return false;
            }

            DynamicBuffer<C3OrderRequest> requests = entityManager.GetBuffer<
                C3OrderRequest>(recipient);
            for (int index = 0; index < requests.Length; index++)
            {
                if (requests[index].Kind != C3OrderRequestKind.Apply)
                {
                    return true;
                }
            }

            return false;
        }

    }
}
