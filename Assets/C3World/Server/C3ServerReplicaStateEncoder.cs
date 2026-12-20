// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using C3Navigation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    internal sealed class C3ServerReplicaStateEncoder
    {
        private readonly EntityManager entityManager;
        private readonly System.Collections.Generic.List<C3ReplicatedProductionEntry> productionEntries = new();
        private readonly System.Collections.Generic.List<C3MineOccupantType> mineTypes = new();

        // The last record of each site whose progress is a curve: a joiner
        // gets the curve every connection holds rather than this tick's
        // value, so all of them extrapolate alike.
        internal readonly System.Collections.Generic.Dictionary<Entity, C3ReplicatedConstructionState> Curves = new();

        public C3ServerReplicaStateEncoder(EntityManager entityManager)
        {
            this.entityManager = entityManager;
        }

        public bool HasCombatState(Entity entity) =>
            entityManager.HasComponent<C3Health>(entity) &&
            entityManager.HasComponent<C3LifeState>(entity);

        public C3ReplicatedCombatState CreateCombatState(
            Entity entity,
            C3TrackRevision revision)
        {
            C3Health health = entityManager.GetComponentData<
                C3Health>(entity);
            C3LifeState life = entityManager.GetComponentData<C3LifeState>(
                entity);
            C3CombatRuntime combat = entityManager.HasComponent<C3CombatRuntime>(entity)
                ? entityManager.GetComponentData<C3CombatRuntime>(entity)
                : default;
            DynamicBuffer<C3UnitOrder> orders = entityManager.HasBuffer<C3UnitOrder>(entity)
                ? entityManager.GetBuffer<C3UnitOrder>(entity, true) : default;
            C3UnitAttackCooldown cooldown = entityManager.HasComponent<C3UnitAttackCooldown>(entity)
                ? entityManager.GetComponentData<C3UnitAttackCooldown>(entity)
                : default;
            C3SquadRuntime squad = entityManager.HasComponent<C3SquadRuntime>(entity)
                ? entityManager.GetComponentData<C3SquadRuntime>(entity)
                : default;
            C3CombatPolicyFlags policy = entityManager.HasComponent<C3CombatPolicy>(entity)
                ? entityManager.GetComponentData<C3CombatPolicy>(entity).Flags : default;
            return CreateCombatState(revision, health, life, combat, orders, cooldown, squad, policy,
                entityManager.HasComponent<C3UnitKillCount>(entity)
                    ? entityManager.GetComponentData<C3UnitKillCount>(entity).Value : 0,
                entityManager.HasComponent<C3FishingBoat>(entity)
                    ? entityManager.GetComponentData<C3FishingBoat>(entity).Load : 0);
        }

        internal static C3ReplicatedCombatState CreateCombatState(
            C3TrackRevision revision,
            C3Health health,
            C3LifeState life,
            C3CombatRuntime combat,
            DynamicBuffer<C3UnitOrder> orders,
            C3UnitAttackCooldown cooldown,
            C3SquadRuntime squad,
            C3CombatPolicyFlags policy,
            int kills = 0,
            int fish = 0)
        {
            bool pointAttack = false;
            bool guarding = false;
            if (orders.IsCreated)
            {
                foreach (var order in orders) guarding |= order.Kind == C3UnitOrderKind.Guard;
                pointAttack = orders.Length > 0 && orders[0].Kind == C3UnitOrderKind.AttackPoint;
            }
            // Ownership has its own durable track. This field only detects
            // authority-side membership invalidation after an owner change.
            squad.OwnerSlot = 0;
            return new C3ReplicatedCombatState
            {
                Revision = revision,
                CurrentHitPoints = health.CurrentHitPoints,
                MaximumHitPoints = health.MaximumHitPoints,
                CurrentShield = health.CurrentShield,
                Kills = kills,
                Fish = fish,
                LifeKind = life.Kind,
                DeathTick = life.DeathTick,
                DespawnTick = life.DespawnTick,
                CorpseSeed = life.CorpseSeed,
                DeathWeapon = life.DeathWeapon,
                Phase = combat.Phase,
                ReleaseState = combat.ReleaseState,
                WeaponSlot = combat.WeaponSlot,
                TargetEntityId = combat.TargetEntityId,
                IsPointAttack = pointAttack,
                // An entity attack keeps its chase point there; only a point
                // attack's target point is public.
                TargetPoint = pointAttack ? combat.TargetPoint : default,
                OrderRevision = combat.OrderRevision,
                StartTick = combat.StartTick,
                ReleaseTick = combat.ReleaseTick,
                EndTick = combat.EndTick,
                PrepareAdvances = combat.PrepareAdvances,
                PrepareFromSlot = combat.PrepareFromSlot,
                ChargeStartTick = combat.ChargeStartTick,
                ChargeReadyTick = combat.ChargeReadyTick,
                ReadySlot = combat.ReadySlot,
                UnprepareSlot = combat.UnprepareSlot,
                UnprepareStartTick = combat.UnprepareStartTick,
                UnprepareEndTick = combat.UnprepareEndTick,
                CooldownReadyTick = cooldown.ReadyTick,
                CooldownReleaseTick = cooldown.LastReleaseTick,
                Guarding = guarding,
                CombatPolicy = policy,
                Squad = squad
            };
        }

        // A walker's spawn carries its movement key instead of a pose curve.
        public C3ReplicaStateRecord CreateSpawnRecord(Entity entity, C3ReplicatedUnitMovement? movement, ulong tick)
        {
            if (entityManager.HasComponent<C3ProjectileState>(entity))
            {
                return C3ReplicaStateRecord.ProjectileSpawn(
                    entityManager.GetComponentData<WorldEntityIdentity>(entity)
                        .Id.Value,
                    entityManager.GetComponentData<C3ReplicatedProjectileState>(
                        entity));
            }

            C3ReplicatedEntityBaseline baseline = CreateBaseline(entity);

            bool hasActivity = entityManager.HasComponent<
                C3ReplicatedUnitActivityStep>(entity);
            C3ReplicatedUnitActivityStep activity = hasActivity
                ? entityManager.GetComponentData<
                    C3ReplicatedUnitActivityStep>(entity)
                : default;
            bool hasCombat = entityManager.HasComponent<C3ReplicatedCombatState>(
                entity);
            C3ReplicatedCombatState combat = hasCombat
                ? entityManager.GetComponentData<C3ReplicatedCombatState>(entity)
                : default;
            bool hasConstruction = entityManager.HasComponent<
                C3ConstructionSite>(entity);
            C3ReplicatedConstructionState construction = hasConstruction
                ? JoinConstructionState(entity, tick)
                : default;
            bool hasCargo = entityManager.HasComponent<C3SurfaceWorkerCargo>(
                    entity) &&
                entityManager.IsComponentEnabled<C3SurfaceWorkerCargo>(entity);
            C3ReplicatedUnitCargoStep cargo = hasCargo
                ? CreateCargoState(entity, new C3TrackRevision(1))
                : default;
            return C3ReplicaStateRecord.Spawn(
                baseline,
                activity,
                hasActivity,
                combat,
                hasCombat,
                construction,
                hasConstruction,
                cargo,
                hasCargo,
                movement);
        }

        public C3ReplicatedUnitCargoStep CreateCargoState(
            Entity entity,
            C3TrackRevision revision,
            ulong effectiveTick = 0)
        {
            C3SurfaceWorkerCargo cargo = entityManager.GetComponentData<
                C3SurfaceWorkerCargo>(entity);
            return new C3ReplicatedUnitCargoStep
            {
                Revision = revision,
                EffectiveTick = effectiveTick,
                Kind = cargo.Kind,
                Hits = math.max(0, cargo.Hits)
            };
        }

        public C3ReplicatedOwnershipState CreateOwnershipState(
            Entity entity,
            C3TrackRevision revision) => new()
        {
            Revision = revision,
            OwnerSlot = entityManager.GetComponentData<WorldEntityOwner>(entity)
                .SlotId.Value
        };

        public C3ReplicatedUnitActivityStep CreateActivityState(
            Entity entity,
            C3TrackRevision revision,
            ulong effectiveTick)
        {
            C3UnitActivity activity = entityManager.GetComponentData<
                C3UnitActivity>(entity);
            C3ResourceKind gatheringResourceKind = default;
            bool isGathering = TryGetGatheringResourceKind(
                entity,
                activity.Kind,
                out gatheringResourceKind);
            bool patrolling = TryGetPatrol(
                entityManager.HasBuffer<C3UnitOrder>(entity)
                    ? entityManager.GetBuffer<C3UnitOrder>(entity, true) : default,
                out float2 patrolOrigin, out float2 patrolDestination);
            C3ReplicatedUnitActivityStep step = CreateActivityState(revision, effectiveTick, activity.Kind,
                entityManager.HasComponent<C3UnitOrderRevision>(entity)
                    ? entityManager.GetComponentData<C3UnitOrderRevision>(entity).Value : 0,
                entityManager.HasComponent<C3ProductionExitCompleted>(entity),
                isGathering, gatheringResourceKind,
                HostEntityId(entity), BoardingEntityId(entity),
                entityManager.HasComponent<C3Transport>(entity)
                    ? entityManager.GetComponentData<C3Transport>(entity) : default,
                patrolling, patrolOrigin, patrolDestination);
            step.Leaving = (byte)(entityManager.HasComponent<C3TransportLeaving>(entity) ? 1 : 0);
            return step;
        }

        // An active patrol order, including while temporarily engaging an
        // auto-acquired target along the route.
        internal static bool TryGetPatrol(DynamicBuffer<C3UnitOrder> orders, out float2 origin, out float2 destination)
        {
            if (orders.IsCreated && orders.Length > 0)
            {
                if (orders[0].Kind == C3UnitOrderKind.Patrol)
                {
                    origin = orders[0].PatrolOrigin;
                    destination = orders[0].Destination;
                    return true;
                }
                if (orders.Length > 1 && orders[0].Kind == C3UnitOrderKind.Attack &&
                    (orders[0].Flags & C3UnitOrderFlags.AutoAcquired) != 0 &&
                    orders[1].Kind == C3UnitOrderKind.Patrol)
                {
                    origin = orders[1].PatrolOrigin;
                    destination = orders[1].Destination;
                    return true;
                }
            }
            origin = default;
            destination = default;
            return false;
        }

        private ulong HostEntityId(Entity entity)
        {
            if (entityManager.HasComponent<C3Interior>(entity))
                return entityManager.GetComponentData<C3Interior>(entity).HostEntityId;
            if (entityManager.HasComponent<C3TransportCorridor>(entity))
                return entityManager.GetComponentData<C3TransportCorridor>(entity).HostEntityId;
            return 0;
        }

        // The ferry whose place the unit holds, as the ferry's seats keep it.
        private ulong BoardingEntityId(Entity entity) => BoardingEntityId(
            entityManager.HasComponent<C3TransportBoarder>(entity)
                ? entityManager.GetComponentData<C3TransportBoarder>(entity) : default,
            entityManager.HasComponent<C3TransportCorridor>(entity)
                ? entityManager.GetComponentData<C3TransportCorridor>(entity) : default);

        internal static ulong BoardingEntityId(in C3TransportBoarder boarder, in C3TransportCorridor corridor) =>
            corridor.Boarding != 0 ? corridor.HostEntityId : boarder.FerryEntityId;

        internal static C3ReplicatedUnitActivityStep CreateActivityState(
            C3TrackRevision revision, ulong effectiveTick, C3UnitActivityKind kind,
            uint orderRevision, bool productionExitCompleted, bool isGathering,
            C3ResourceKind gatheringResourceKind, ulong hostEntityId, ulong boardingEntityId, C3Transport transport,
            bool patrolling = false, float2 patrolOrigin = default, float2 patrolDestination = default)
        {
            return new C3ReplicatedUnitActivityStep
            {
                Revision = revision,
                EffectiveTick = effectiveTick,
                Kind = kind,
                OrderRevision = orderRevision,
                ProductionExitCompleted = productionExitCompleted ? (byte)1 : (byte)0,
                GatheringResourceKind = gatheringResourceKind,
                IsGathering = isGathering ? (byte)1 : (byte)0,
                HostEntityId = hostEntityId,
                BoardingEntityId = boardingEntityId,
                Moored = transport.Moored,
                LadderOpen = (byte)(transport.Moored != 0 || transport.OpenTick != 0 ? 1 : 0),
                LandingPoint = transport.Moored != 0 || transport.OpenTick != 0 ? transport.LandingPoint : default,
                Patrolling = patrolling ? (byte)1 : (byte)0,
                PatrolOrigin = patrolling ? patrolOrigin : default,
                PatrolDestination = patrolling ? patrolDestination : default
            };
        }

        // The original's unit panel counts every order of a product on its
        // cell, so orders merge by product, kept in the order the products
        // first appear.
        private C3ReplicatedProductionEntry[] ProductionQueue(
            DynamicBuffer<C3ProductionOrder> queue, C3WorldCatalogs catalogs)
        {
            productionEntries.Clear();
            foreach (C3ProductionOrder order in queue)
            {
                C3NationUnitIndex product = order.Product;
                int index = 0;
                while (index < productionEntries.Count && productionEntries[index].Product.Value != product.Value)
                    index++;
                C3ReplicatedProductionEntry entry = index < productionEntries.Count
                    ? productionEntries[index]
                    : new C3ReplicatedProductionEntry { Product = product };
                if (order.Amount == -1)
                {
                    entry.Repeat = 1;
                }
                else
                {
                    entry.Count = checked(entry.Count + order.Amount);
                    entry.LastOrder = order.Amount;
                }

                if (index < productionEntries.Count) productionEntries[index] = entry;
                else productionEntries.Add(entry);
            }

            return productionEntries.ToArray();
        }

        // includeQueue: the queue changed since the last publish, or the
        // receiver has none yet (a spawn).
        public C3ReplicatedConstructionState JoinConstructionState(Entity entity, ulong tick)
        {
            C3ReplicatedConstructionState state = CreateConstructionState(entity, includeQueue: true, tick);
            if (!Curves.TryGetValue(entity, out C3ReplicatedConstructionState curve)) return state;
            if (state.Status == curve.Status)
            {
                state.Progress = curve.Progress;
                state.ProgressRate = curve.ProgressRate;
                state.CurrentHitPoints = curve.CurrentHitPoints;
                state.HitPointRate = curve.HitPointRate;
            }

            if (state.ProductionMode != C3ReplicatedProductionMode.None &&
                curve.ProductionMode != C3ReplicatedProductionMode.None)
            {
                state.ProductionProgressRatio = curve.ProductionProgressRatio;
                state.ProductionRate = curve.ProductionRate;
            }

            state.SampleTick = curve.SampleTick;
            return state;
        }

        public C3ReplicatedConstructionState CreateConstructionState(
            Entity entity, bool includeQueue, ulong tick)
        {
            C3ConstructionSite site = entityManager.GetComponentData<
                C3ConstructionSite>(entity);
            C3Health health = entityManager.GetComponentData<
                C3Health>(entity);
            C3LifeState life = entityManager.GetComponentData<C3LifeState>(
                entity);
            byte mineOccupantCount = 0;
            byte mineReservedCount = 0;
            byte mineCapacity = 0;
            C3MineOccupantType[] mineOccupantTypes = Array.Empty<C3MineOccupantType>();
            if (entityManager.HasComponent<C3MineRuntime>(entity))
            {
                C3MineRuntime mine = entityManager.GetComponentData<
                    C3MineRuntime>(entity);
                mineCapacity = checked((byte)mine.Capacity);
                mineOccupantCount = checked((byte)entityManager.GetBuffer<
                    C3MineOccupant>(entity).Length);
                mineReservedCount = checked((byte)entityManager.GetBuffer<
                    C3MineReservedWorker>(entity).Length);
                mineTypes.Clear();
                foreach (C3MineOccupant occupant in entityManager.GetBuffer<C3MineOccupant>(entity))
                {
                    int index = -1;
                    for (int typeIndex = 0; typeIndex < mineTypes.Count; typeIndex++)
                        if (mineTypes[typeIndex].Definition.Value == occupant.Definition.Value)
                        {
                            index = typeIndex;
                            break;
                        }
                    if (index < 0) mineTypes.Add(new C3MineOccupantType { Definition = occupant.Definition, Count = 1 });
                    else
                    {
                        C3MineOccupantType entry = mineTypes[index];
                        entry.Count++;
                        mineTypes[index] = entry;
                    }
                }
                mineTypes.Sort((left, right) => left.Definition.Value.CompareTo(right.Definition.Value));
                mineOccupantTypes = mineTypes.ToArray();
            }

            C3NationUnitIndex shipProduct = default;
            byte shipStage = 0;
            // Empty queues also carry the authority's inspection grant. Redaction
            // removes it for enemies, including on diplomacy changes.
            C3ReplicatedProductionMode productionMode = includeQueue
                ? C3ReplicatedProductionMode.Queue : C3ReplicatedProductionMode.Progress;
            C3ReplicatedProductionEntry[]? productionQueue = includeQueue
                ? Array.Empty<C3ReplicatedProductionEntry>() : null;
            float productionProgressRatio = 0f;
            float productionRate = 0f;
            if (entityManager.HasBuffer<C3ProductionOrder>(entity))
            {
                DynamicBuffer<C3ProductionOrder> queue = entityManager
                    .GetBuffer<C3ProductionOrder>(entity);
                if (queue.Length > 0)
                {
                    C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(
                        entityManager);
                    if (includeQueue) productionQueue = ProductionQueue(queue, catalogs);
                    C3ProductionOrder head = queue[0];
                    C3NationUnitId headProduct = catalogs.NationUnits.DefinitionAt(head.Product).Id;
                    if (catalogs.Production.TryGetMenu(
                            C3WorldCatalogAccess.IdOf(entityManager, entity),
                            out System.Collections.Generic.IReadOnlyList<
                                C3ProductionOption>? options))
                    {
                        for (int optionIndex = 0;
                             optionIndex < options.Count;
                             optionIndex++)
                        {
                            C3ProductionOption option = options[optionIndex];
                            if (option.Product.Equals(headProduct))
                            {
                                productionProgressRatio = option.Kind == C3ProductionKind.Field
                                    ? 0f
                                    : math.saturate(head.ProgressSeconds / option.DurationSeconds);
                                productionRate = option.Kind == C3ProductionKind.Field
                                    ? 0f
                                    : head.ProgressSecondsPerTick / option.DurationSeconds;
                                // A port's ship under way: ProgressShipDummy's
                                // floor(progress*4) stages.
                                if (head.ProgressSeconds > 0f && entityManager.HasComponent<C3PortWaterPoint>(entity))
                                {
                                    shipProduct = head.Product;
                                    shipStage = (byte)math.min(3, (int)math.floor(productionProgressRatio * 4f));
                                }

                                break;
                            }
                        }
                    }
                }
            }

            C3ProductionStall productionStall = entityManager.HasComponent<C3ProductionReplication>(entity)
                ? entityManager.GetComponentData<C3ProductionReplication>(entity).Stall
                : C3ProductionStall.None;
            byte hasRallyPoint = entityManager.HasComponent<C3RallyPoint>(entity)
                ? (byte)1
                : (byte)0;
            float2 rallyPoint = hasRallyPoint != 0
                ? entityManager.GetComponentData<C3RallyPoint>(entity).Position
                : default;

            return new C3ReplicatedConstructionState
            {
                SampleTick = tick,
                Progress = site.Progress,
                DurationSeconds = site.DurationSeconds,
                CurrentHitPoints = health.CurrentHitPoints,
                MaximumHitPoints = health.MaximumHitPoints,
                BoundDepositEntityId = site.BoundDepositEntityId,
                VisualStage = site.VisualStage,
                ActiveBuilderCount = site.ActiveBuilderCount,
                MineOccupantCount = mineOccupantCount,
                MineReservedCount = mineReservedCount,
                MineCapacity = mineCapacity,
                Status = site.Status,
                LifeKind = life.Kind,
                DeathTick = life.DeathTick,
                DespawnTick = life.DespawnTick,
                Gate = entityManager.HasComponent<C3Gate>(entity)
                    ? entityManager.GetComponentData<C3Gate>(entity).Open ? (byte)2 : (byte)1
                    : (byte)0,
                Turn = (byte)C3BuildingTurn.Of(entityManager, entity),
                ProductionMode = productionMode,
                MineOccupantTypes = mineOccupantTypes,
                ProductionQueue = productionQueue,
                ProductionProgressRatio = productionProgressRatio,
                ProductionRate = productionRate,
                ProductionStall = productionStall,
                HasRallyPoint = hasRallyPoint,
                RallyPoint = rallyPoint,
                ShipProduct = shipProduct,
                ShipStage = shipStage
            };
        }

        public static C3ReplicatedNavigationObstacleState
            CreateNavigationObstacleState(
                C3NavigationObstacle obstacle,
                DynamicBuffer<C3NavigationObstacleCell> cells)
        {
            int2[] offsets = new int2[cells.Length];
            for (int index = 0; index < cells.Length; index++)
            {
                offsets[index] = cells[index].Offset;
            }

            return new C3ReplicatedNavigationObstacleState(
                true,
                obstacle.Priority,
                offsets);
        }

        public static C3ReplicatedEventKind ToReplicatedEventKind(
            C3CombatEventKind kind) => kind switch
        {
            C3CombatEventKind.AttackStarted =>
                C3ReplicatedEventKind.AttackStarted,
            C3CombatEventKind.Shot => C3ReplicatedEventKind.Shot,
            C3CombatEventKind.Impact => C3ReplicatedEventKind.Impact,
            C3CombatEventKind.Death => C3ReplicatedEventKind.Death,
            C3CombatEventKind.MeleeRelease => C3ReplicatedEventKind.MeleeRelease,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        private C3ReplicatedEntityBaseline CreateBaseline(Entity entity)
        {
            WorldEntityIdentity identity = entityManager.GetComponentData<
                WorldEntityIdentity>(entity);
            WorldContentReference content = entityManager.GetComponentData<
                WorldContentReference>(entity);
            WorldEntityType type = entityManager.GetComponentData<
                WorldEntityType>(entity);
            LocalTransform transform = entityManager.GetComponentData<
                LocalTransform>(entity);
            C3ReplicatedEntityBaseline baseline = new()
            {
                EntityId = identity.Id.Value,
                ContentId = content.Id.Value,
                Kind = type.Kind,
                Position = transform.Position,
                Rotation = transform.Rotation,
                Scale = transform.Scale
            };
            if (transform.Scale != 1f) baseline.Fields |= C3EntityBaselineFields.Scaled;
            // Only a unit goes quantized: a gate opened to an empty footprint
            // has no obstacle, and its anchor on the grid follows the pose
            // when it closes. A yaw is a rotation about the vertical alone.
            if (type.Kind != WorldObjectKind.Unit || math.mul(transform.Rotation, math.up()).y < 0.99999f)
                baseline.Fields |= C3EntityBaselineFields.ExactPose;
            if (entityManager.HasComponent<WorldEntityOwner>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.Owner;
                baseline.OwnerSlot = entityManager.GetComponentData<
                    WorldEntityOwner>(entity).SlotId.Value;
            }

            if (entityManager.HasComponent<C3NationUnitIndex>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.Definition;
                baseline.Definition = entityManager.GetComponentData<C3NationUnitIndex>(entity);
            }

            if (entityManager.HasComponent<WorldEntitySelectable>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.Selectable;
            }

            if (entityManager.HasComponent<C3ProductionExitCorridor>(entity))
            {
                baseline.IsProductionExitBirth = 1;
            }

            if (entityManager.HasComponent<C3EnvironmentResource>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.EnvironmentResource;
            }

            if (entityManager.HasComponent<C3SurfaceResource>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.SurfaceResource;
                baseline.SurfaceResource = CreateSurfaceResourceState(entity);
            }

            if (entityManager.HasComponent<C3FieldGrowth>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.FieldGrowth;
                baseline.FieldGrowth = CreateFieldGrowthState(entity);
            }

            if (entityManager.HasComponent<C3Balloon>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.Balloon;
                baseline.BalloonLaunchTick = entityManager.GetComponentData<C3Balloon>(entity).LaunchTick;
            }

            if (entityManager.HasComponent<C3UnitCollisionBody>(entity))
            {
                baseline.Fields |= C3EntityBaselineFields.CollisionShape;
                baseline.CollisionRadius = entityManager.GetComponentData<
                    C3UnitCollisionBody>(entity).Radius;
            }

            if (entityManager.HasComponent<C3NavigationObstacle>(entity) &&
                entityManager.HasBuffer<C3NavigationObstacleCell>(entity))
            {
                C3NavigationObstacle obstacle = entityManager.GetComponentData<
                    C3NavigationObstacle>(entity);
                DynamicBuffer<C3NavigationObstacleCell> footprint = entityManager
                    .GetBuffer<C3NavigationObstacleCell>(entity);
                baseline.Fields |= C3EntityBaselineFields.NavigationObstacle;
                baseline.NavigationObstacle = CreateNavigationObstacleState(obstacle, footprint);
            }

            return baseline;
        }

        public C3ReplicatedSurfaceResourceState CreateSurfaceResourceState(
            Entity entity)
        {
            C3SurfaceResource resource = entityManager.GetComponentData<
                C3SurfaceResource>(entity);
            return new C3ReplicatedSurfaceResourceState
            {
                Kind = resource.Kind,
                HitPoints = resource.HitPoints,
                Available = resource.Available,
                StumpVariant = resource.StumpVariant
            };
        }

        public C3ReplicatedFieldGrowthState CreateFieldGrowthState(
            Entity entity) => new()
        {
            VisualStage = entityManager.GetComponentData<C3FieldGrowth>(entity)
                .VisualStage,
            RegrowthsUsed = entityManager.GetComponentData<C3FieldGrowth>(entity).RegrowthsUsed
        };

        private bool TryGetGatheringResourceKind(
            Entity entity,
            C3UnitActivityKind activity,
            out C3ResourceKind resourceKind)
        {
            var facts = new ManagedGatheringFacts { Entities = entityManager, Worker = entity };
            return C3GatheringResource.TryGet(ref facts, activity, out resourceKind);
        }

        private struct ManagedGatheringFacts : IC3GatheringFacts
        {
            public EntityManager Entities;
            public Entity Worker;

            public bool TryMineExit(out C3MineExit exit) => TryGet(out exit);
            public bool TryInterior(out C3Interior interior) => TryGet(out interior);
            public bool TryMineCorridor(out C3MineCorridor corridor) => TryGet(out corridor);
            public bool TryMineReservation(out C3MineReservation reservation) => TryGet(out reservation);

            public bool TryOrder(out C3UnitOrder order) => C3UnitOrderAccess.TryGet(Entities, Worker, out order);

            public bool TryCargo(out C3SurfaceWorkerCargo cargo)
            {
                if (Entities.HasComponent<C3SurfaceWorkerCargo>(Worker) &&
                    Entities.IsComponentEnabled<C3SurfaceWorkerCargo>(Worker))
                {
                    cargo = Entities.GetComponentData<C3SurfaceWorkerCargo>(Worker);
                    return true;
                }

                cargo = default;
                return false;
            }

            public bool TryMine(ulong mineId, out C3MineRuntime mine)
            {
                using EntityQuery mines = Entities.CreateEntityQuery(
                    ComponentType.ReadOnly<WorldEntityIdentity>(),
                    ComponentType.ReadOnly<C3MineRuntime>());
                using NativeArray<Entity> entities = mines.ToEntityArray(
                    Allocator.Temp);
                foreach (Entity entity in entities)
                {
                    if (Entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value == mineId)
                    {
                        mine = Entities.GetComponentData<C3MineRuntime>(entity);
                        return true;
                    }
                }

                mine = default;
                return false;
            }

            private bool TryGet<T>(out T value) where T : unmanaged, IComponentData
            {
                if (Entities.HasComponent<T>(Worker))
                {
                    value = Entities.GetComponentData<T>(Worker);
                    return true;
                }

                value = default;
                return false;
            }
        }
    }

    // What a worker's activity record says it gathers, from the facts of
    // the worker and its mine: read from the entity manager, or from
    // lookups in a job.
    internal interface IC3GatheringFacts
    {
        bool TryMineExit(out C3MineExit exit);
        bool TryInterior(out C3Interior interior);
        bool TryMineCorridor(out C3MineCorridor corridor);
        bool TryMineReservation(out C3MineReservation reservation);
        bool TryOrder(out C3UnitOrder order);
        // The worker's cargo, when enabled.
        bool TryCargo(out C3SurfaceWorkerCargo cargo);
        bool TryMine(ulong mineId, out C3MineRuntime mine);
    }

    internal static class C3GatheringResource
    {
        public static bool TryGet<T>(ref T facts, C3UnitActivityKind activity, out C3ResourceKind resourceKind)
            where T : struct, IC3GatheringFacts
        {
            if (TryGetMine(ref facts, out resourceKind))
            {
                return true;
            }

            if (facts.TryOrder(out C3UnitOrder order) && order.Kind == C3UnitOrderKind.Gather)
            {
                if (order.IsSurfaceGather != 0)
                {
                    // A gather order delivers any existing load before
                    // switching resources. Cargo alone does not mean work.
                    if (facts.TryCargo(out C3SurfaceWorkerCargo cargo) && !cargo.IsEmpty)
                    {
                        resourceKind = cargo.Kind;
                        return true;
                    }

                    resourceKind = order.GatherResourceKind;
                    return resourceKind is C3ResourceKind.Food or
                        C3ResourceKind.Wood or C3ResourceKind.Stone;
                }

                if (TryGetMine(ref facts, order.TargetEntityId, out resourceKind))
                {
                    return activity != C3UnitActivityKind.Idle ||
                        facts.TryMineReservation(out _) ||
                        facts.TryMineCorridor(out _) ||
                        facts.TryInterior(out _);
                }
            }

            resourceKind = default;
            return false;
        }

        private static bool TryGetMine<T>(ref T facts, out C3ResourceKind resourceKind)
            where T : struct, IC3GatheringFacts
        {
            if (facts.TryMineExit(out C3MineExit exit))
            {
                resourceKind = Resource(exit.ResourceKind);
                return IsMined(resourceKind);
            }

            if (facts.TryInterior(out C3Interior interior) &&
                TryGetMine(ref facts, interior.HostEntityId, out resourceKind))
            {
                return true;
            }

            if (facts.TryMineCorridor(out C3MineCorridor corridor) &&
                TryGetMine(ref facts, corridor.MineEntityId, out resourceKind))
            {
                return true;
            }

            if (facts.TryMineReservation(out C3MineReservation reservation))
            {
                return TryGetMine(ref facts, reservation.MineEntityId, out resourceKind);
            }

            resourceKind = default;
            return false;
        }

        private static bool TryGetMine<T>(ref T facts, ulong mineId, out C3ResourceKind resourceKind)
            where T : struct, IC3GatheringFacts
        {
            if (facts.TryMine(mineId, out C3MineRuntime mine))
            {
                resourceKind = Resource(mine.ResourceKind);
                return IsMined(resourceKind);
            }

            resourceKind = default;
            return false;
        }

        private static C3ResourceKind Resource(C3ResourceDepositKind deposit) => deposit switch
        {
            C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
            C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
            C3ResourceDepositKind.Coal => C3ResourceKind.Coal,
            _ => default
        };

        private static bool IsMined(C3ResourceKind resource) =>
            resource is C3ResourceKind.Gold or C3ResourceKind.Iron or C3ResourceKind.Coal;
    }

    internal static class C3ServerReplicaTrackInstaller
    {
        // The tracks an entity has, as its state is now: a continued server's
        // peers and recording start over from its first snapshot.
        public static void Rebuild(
            EntityManager entityManager,
            Entity entity,
            C3ServerReplicaStateEncoder encoder,
            ulong tick)
        {
            C3TrackRevision first = new(1);
            if (entityManager.HasComponent<C3ReplicatedOwnershipState>(entity))
                entityManager.SetComponentData(entity, encoder.CreateOwnershipState(entity, first));
            if (entityManager.HasComponent<C3ReplicatedProjectileState>(entity))
            {
                entityManager.SetComponentData(entity, new C3ReplicatedProjectileState
                {
                    Revision = first,
                    Tick = tick,
                    Position = entityManager.GetComponentData<LocalTransform>(entity).Position,
                    Value = C3ReplicatedProjectileFlight.Of(entityManager.GetComponentData<C3ProjectileState>(entity))
                });
            }

            if (entityManager.HasComponent<C3ReplicatedUnitActivityStep>(entity))
                entityManager.SetComponentData(entity, encoder.CreateActivityState(entity, first, tick));
            if (entityManager.HasComponent<C3ReplicatedUnitCargoStep>(entity))
                entityManager.SetComponentData(entity, encoder.CreateCargoState(entity, first, tick));
            if (entityManager.HasComponent<C3ReplicatedCombatState>(entity))
                entityManager.SetComponentData(entity, encoder.CreateCombatState(entity, first));
        }

        public static void Install(
            EntityManager entityManager,
            Entity entity,
            C3ServerReplicaStateEncoder encoder,
            ulong tick)
        {
            if (entityManager.HasComponent<C3ProjectileState>(entity))
            {
                if (!entityManager.HasComponent<C3ProjectileReplication>(entity))
                {
                    entityManager.AddComponent<C3ProjectileReplication>(entity);
                    entityManager.SetComponentEnabled<
                        C3ProjectileReplication>(entity, false);
                }

                if (!entityManager.HasComponent<
                        C3ReplicatedProjectileState>(entity))
                {
                    entityManager.AddComponentData(
                        entity,
                        new C3ReplicatedProjectileState
                        {
                            Revision = new C3TrackRevision(1),
                            Tick = tick,
                            Position = entityManager.GetComponentData<LocalTransform>(entity).Position,
                            Value = C3ReplicatedProjectileFlight.Of(
                                entityManager.GetComponentData<C3ProjectileState>(entity))
                        });
                }
            }

            if (entityManager.HasComponent<C3UnitActivity>(entity))
            {
                if (!entityManager.HasComponent<
                        C3ReplicatedUnitActivityStep>(entity))
                {
                    C3UnitActivity activity = entityManager.GetComponentData<
                        C3UnitActivity>(entity);
                    entityManager.AddComponentData(
                        entity,
                        encoder.CreateActivityState(
                            entity,
                            new C3TrackRevision(1),
                            tick));
                }

                if (!entityManager.HasComponent<C3ActivityReplication>(entity))
                {
                    entityManager.AddComponent<C3ActivityReplication>(entity);
                    entityManager.SetComponentEnabled<
                        C3ActivityReplication>(entity, false);
                }
            }

            if (entityManager.HasComponent<C3SurfaceWorkerCargo>(entity))
            {
                if (!entityManager.HasComponent<
                        C3ReplicatedUnitCargoStep>(entity))
                {
                    entityManager.AddComponentData(
                        entity,
                        encoder.CreateCargoState(
                            entity,
                            new C3TrackRevision(1),
                            tick));
                }

                if (!entityManager.HasComponent<C3CargoReplication>(entity))
                {
                    entityManager.AddComponent<C3CargoReplication>(entity);
                    entityManager.SetComponentEnabled<C3CargoReplication>(
                        entity,
                        false);
                }
            }

            if (encoder.HasCombatState(entity))
            {
                if (!entityManager.HasComponent<
                        C3ReplicatedCombatState>(entity))
                {
                    entityManager.AddComponentData(
                        entity,
                        encoder.CreateCombatState(
                            entity,
                            new C3TrackRevision(1)));
                }

                if (!entityManager.HasComponent<C3CombatReplication>(entity))
                {
                    entityManager.AddComponent<C3CombatReplication>(entity);
                    entityManager.SetComponentEnabled<
                        C3CombatReplication>(entity, false);
                }
            }

            if (entityManager.HasComponent<C3ConstructionSite>(entity) &&
                !entityManager.HasComponent<C3ConstructionReplication>(entity))
            {
                entityManager.AddComponent<C3ConstructionReplication>(entity);
                entityManager.SetComponentEnabled<
                    C3ConstructionReplication>(entity, false);
            }

            if (entityManager.HasComponent<C3SurfaceResource>(entity) &&
                !entityManager.HasComponent<C3SurfaceResourceReplication>(
                    entity))
            {
                entityManager.AddComponent<C3SurfaceResourceReplication>(
                    entity);
                entityManager.SetComponentEnabled<
                    C3SurfaceResourceReplication>(entity, false);
            }

            if (entityManager.HasComponent<C3FieldGrowth>(entity) &&
                !entityManager.HasComponent<C3FieldGrowthReplication>(entity))
            {
                entityManager.AddComponent<C3FieldGrowthReplication>(entity);
                entityManager.SetComponentEnabled<
                    C3FieldGrowthReplication>(entity, false);
            }
        }
    }

}
