// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Linq;
using C3Gameplay;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Objects
{
    // The components a unit's capabilities give it, gathered into the
    // archetype it is created in; the Init methods set their values.
    internal static class C3UnitEntityComponents
    {
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] Navigation =
        {
            typeof(C3UnitOrderRevision), typeof(C3NavigationGoalPathState), typeof(C3NavigationGoal),
            typeof(C3NavigationCompletion), typeof(C3UnitActivity), typeof(C3PoseFacingRequest),
            typeof(C3HealthRequest), typeof(C3LifeRequest), typeof(C3ActivityRequest), typeof(C3ActivityReplication),
            typeof(C3NavigationPathRequest), typeof(C3NavigationPathQueryResult), typeof(C3NavigationWaypointCursor),
            typeof(C3UnitLocomotion), typeof(C3UnitAvoidanceState)
        };
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] Orders =
        {
            typeof(C3UnitExternalWaypoint), typeof(C3UnitCollisionDirty), typeof(C3NavigationWaypoint),
            typeof(C3NavigationRequest), typeof(C3UnitOrder), typeof(C3OrderRequest), typeof(C3SquadRuntime),
            typeof(C3SquadRequest)
        };
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] Collision =
        {
            typeof(C3UnitCollisionBody), typeof(C3IdleDisperseState), typeof(C3IdleDisperseCell)
        };
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] Combat =
        {
            typeof(C3CombatRuntime), typeof(C3CombatPolicy), typeof(C3UnitAttackCooldown),
            typeof(C3CombatDecisionSchedule), typeof(C3CombatRandom), typeof(C3CombatDecisionQueued),
            typeof(C3CombatStateRequest), typeof(C3CombatTurnQueued), typeof(C3CombatReleaseQueued)
        };
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] CombatReplication =
        {
            typeof(C3UnitKillCount), typeof(C3ReplicatedCombatState), typeof(C3CombatReplication)
        };
        // Unarmed squad leaders still receive squad stance changes.
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] Unarmed =
        {
            typeof(C3CombatPolicy), typeof(C3CombatStateRequest)
        };
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] Transport =
        {
            typeof(C3Transport), typeof(C3TransportPassenger), typeof(C3TransportReservedBoarder),
            typeof(C3TransportExit), typeof(C3TransportUnloadRequest)
        };
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] Gathering =
        {
            typeof(C3SurfaceGatherer), typeof(C3SurfaceWorkerCargo), typeof(C3CargoReplication),
            typeof(C3ReplicatedUnitCargoStep), typeof(C3SurfaceGatherRuntime)
        };
        [C3ProcessShared("immutable component type set")]
        private static readonly ComponentType[] StaticCombat =
        {
            typeof(C3StaticAttacker), typeof(C3UnitOrderRevision), typeof(C3UnitActivity), typeof(C3ActivityRequest),
            typeof(C3ActivityReplication), typeof(C3CombatRuntime), typeof(C3CombatPolicy),
            typeof(C3UnitAttackCooldown), typeof(C3CombatDecisionSchedule), typeof(C3CombatRandom),
            typeof(C3CombatDecisionQueued), typeof(C3CombatStateRequest), typeof(C3CombatTurnQueued),
            typeof(C3CombatReleaseQueued), typeof(C3UnitOrder), typeof(C3OrderRequest),
            typeof(C3UnitKillCount), typeof(C3ReplicatedCombatState), typeof(C3CombatReplication)
        };

        public static void Types(NativeList<ComponentType> types, C3UnitCollisionBody collisionBody)
        {
            C3ObjectSpawner.Include(types, Navigation);
            C3ObjectSpawner.Include(types, Orders);
            if (collisionBody.IsValid) C3ObjectSpawner.Include(types, Collision);
        }

        public static void Init(
            EntityManager entityManager,
            Entity entity,
            C3UnitLocomotion locomotion,
            C3UnitCollisionBody collisionBody)
        {
            entityManager.SetComponentData(entity, C3UnitActivity.Initial);
            entityManager.SetComponentData(entity, locomotion);
            entityManager.SetComponentData(entity,
                Avoidance(entityManager.GetComponentData<LocalTransform>(entity)));
            if (collisionBody.IsValid)
            {
                entityManager.SetComponentData(entity, collisionBody);
                entityManager.SetComponentData(entity, new C3IdleDisperseCell
                {
                    Coordinates = new int2(-1)
                });
            }
            entityManager.SetComponentEnabled<C3NavigationGoal>(entity, false);
            entityManager.SetComponentEnabled<C3NavigationPathRequest>(
                entity,
                false);
            entityManager.SetComponentEnabled<C3NavigationPathQueryResult>(
                entity,
                false);
            entityManager.SetComponentEnabled<C3UnitExternalWaypoint>(
                entity,
                false);
            entityManager.SetComponentEnabled<C3UnitCollisionDirty>(
                entity,
                true);
            entityManager.SetComponentEnabled<C3ActivityReplication>(
                entity,
                false);
        }

        // Copies of a unit take its idle cell, which Instantiate leaves out.
        public static void CopyIdleCell(EntityManager entityManager, Entity unit, NativeArray<Entity> copies)
        {
            if (!entityManager.HasComponent<C3IdleDisperseCell>(unit)) return;
            C3IdleDisperseCell cell = entityManager.GetComponentData<C3IdleDisperseCell>(unit);
            entityManager.AddComponent<C3IdleDisperseCell>(copies);
            foreach (Entity copy in copies) entityManager.SetComponentData(copy, cell);
        }

        public static C3UnitAvoidanceState Avoidance(LocalTransform transform) => new()
        {
            PreviousPosition = transform.Position.xz,
            PreviousDirection = math.normalizesafe(math.mul(transform.Rotation, new float3(0f, 0f, 1f)).xz,
                new float2(0f, 1f))
        };

        public static void CapabilityTypes(NativeList<ComponentType> types, C3NationUnit definition)
        {
            if (definition.Definition.AnimationCycles is { Cycles: { Count: > 0 } } && definition.Definition.MovementEnabled)
                C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3AnimationRuntime>());
            C3ObjectSpawner.Include(types, definition.Definition.Combat.HasRuntimeCombat ? Combat : Unarmed);
            C3ObjectSpawner.Include(types, CombatReplication);
            if (definition.Definition.Fishing.HasValue)
                C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3FishingBoat>());
            if (definition.Definition.Combat.Weapons.Any(weapon => weapon.Definition.Volley > 0))
                C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3WeaponVolley>());
            if (definition.Definition.Transport.HasValue)
                C3ObjectSpawner.Include(types, Transport);
            if (definition.Definition.Gathering.HasValue)
                C3ObjectSpawner.Include(types, Gathering);
        }

        public static void InitCapabilities(
            EntityManager entityManager,
            Entity entity,
            C3NationUnit definition,
            ulong tick)
        {
            ulong stableId = entityManager.GetComponentData<WorldEntityIdentity>(entity)
                .Id.Value;
            entityManager.SetComponentData(entity, new C3CombatPolicy
            {
                Flags = C3CombatPolicyFlags.AutoAcquire
            });
            if (definition.Definition.Combat.HasRuntimeCombat)
            {
                entityManager.SetComponentEnabled<C3CombatDecisionQueued>(
                    entity,
                    false);
                entityManager.SetComponentEnabled<C3CombatTurnQueued>(
                    entity,
                    false);
                entityManager.SetComponentEnabled<C3CombatReleaseQueued>(
                    entity,
                    false);
                entityManager.SetComponentData(entity, new C3CombatRandom
                {
                    Seed = C3CombatMath.Seed(stableId)
                });
            }
            InitCombatReplication(entityManager, entity);

            if (!definition.Definition.Gathering.HasValue)
            {
                return;
            }

            C3GatheringDefinition gathering = definition.Definition.Gathering.Value;
            entityManager.SetComponentData(entity, new C3SurfaceGatherer
            {
                DecisionIntervalMilliseconds = gathering.DecisionIntervalMilliseconds
            });

            entityManager.SetComponentEnabled<C3SurfaceWorkerCargo>(entity, false);
            entityManager.SetComponentEnabled<C3CargoReplication>(entity, false);
            entityManager.SetComponentData(entity, new C3ReplicatedUnitCargoStep
            {
                Revision = new C3TrackRevision(1),
                EffectiveTick = tick
            });
            uint seed = C3CombatMath.Seed(stableId);
            entityManager.SetComponentData(entity, new C3SurfaceGatherRuntime
            {
                RandomState = seed == 0 ? 1u : seed
            });
        }

        // A building that fights, in one structural change.
        public static void AddStaticCombat(
            EntityManager entityManager,
            Entity entity)
        {
            using NativeArray<ComponentType> current = entityManager.GetComponentTypes(entity, Allocator.Temp);
            using var types = new NativeList<ComponentType>(current.Length + StaticCombat.Length, Allocator.Temp);
            types.AddRange(current);
            C3ObjectSpawner.Include(types, StaticCombat);
            entityManager.SetArchetype(entity, entityManager.CreateArchetype(types.AsArray()));
            entityManager.SetComponentData(entity, new C3CombatPolicy
            {
                Flags = C3CombatPolicyFlags.AutoAcquire
            });
            entityManager.SetComponentData(entity, new C3CombatRandom
            {
                Seed = C3CombatMath.Seed(entityManager.GetComponentData<
                    WorldEntityIdentity>(entity).Id.Value)
            });
            entityManager.SetComponentData(entity, C3UnitActivity.Initial);
            entityManager.SetComponentEnabled<C3ActivityReplication>(
                entity,
                false);
            entityManager.SetComponentEnabled<C3CombatDecisionQueued>(
                entity,
                false);
            entityManager.SetComponentEnabled<C3CombatTurnQueued>(
                entity,
                false);
            entityManager.SetComponentEnabled<C3CombatReleaseQueued>(
                entity,
                false);
            InitCombatReplication(entityManager, entity);
        }

        private static void InitCombatReplication(
            EntityManager entityManager,
            Entity entity)
        {
            C3Health health = entityManager.GetComponentData<C3Health>(entity);
            C3LifeState life = entityManager.GetComponentData<C3LifeState>(entity);
            entityManager.SetComponentData(entity, new C3ReplicatedCombatState
            {
                Revision = new C3TrackRevision(1),
                CurrentHitPoints = health.CurrentHitPoints,
                MaximumHitPoints = health.MaximumHitPoints,
                CurrentShield = health.CurrentShield,
                LifeKind = life.Kind,
                DeathTick = life.DeathTick,
                DespawnTick = life.DespawnTick,
                CorpseSeed = life.CorpseSeed,
                DeathWeapon = life.DeathWeapon
            });
            entityManager.SetComponentEnabled<C3CombatReplication>(
                entity,
                false);
        }

        // C3Runtime.C3ProcessSharedAttribute, which this assembly cannot see;
        // C3StaticStateTests matches it by name.
        [System.AttributeUsage(System.AttributeTargets.Field)]
        private sealed class C3ProcessSharedAttribute : System.Attribute
        {
            public C3ProcessSharedAttribute(string reason) => Reason = reason;

            public string Reason { get; }
        }
    }
}
