// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    internal struct C3MineReplicaCollisionState : IComponentData
    {
        public float Radius;
        public byte HasCollision;
    }

    public struct C3ReplicaSquadMembershipChange : IBufferElementData
    {
        public Entity Member;
    }

    internal sealed class C3ClientGameplayReplicaStateApplier
    {
        private readonly EntityManager entityManager;
        private readonly Entity replicaEvents;

        public C3ClientGameplayReplicaStateApplier(
            EntityManager entityManager)
        {
            this.entityManager = entityManager;
            replicaEvents = entityManager.CreateEntity();
            entityManager.AddBuffer<C3ReplicaSquadMembershipChange>(replicaEvents);
            entityManager.AddBuffer<C3ReplicaExplosiveDeath>(replicaEvents);
        }

        // What a spawn's activity, cargo and combat add; the spawn creates
        // its replica with them (C3ClientReplicaStateApplier.Shape).
        [C3Runtime.C3ProcessShared("immutable component type set")]
        internal static readonly ComponentType[] ActivityTypes =
        {
            typeof(C3ReplicatedUnitActivityStep), typeof(C3UnitActivity), typeof(C3MineReplicaCollisionState)
        };

        [C3Runtime.C3ProcessShared("immutable component type set")]
        internal static readonly ComponentType[] CargoTypes =
        {
            typeof(C3ReplicatedUnitCargoStep), typeof(C3SurfaceWorkerCargo)
        };

        [C3Runtime.C3ProcessShared("immutable component type set")]
        internal static readonly ComponentType[] CombatTypes =
        {
            typeof(C3ReplicaCombat), typeof(C3LifeState)
        };

        [C3Runtime.C3ProcessShared("immutable component type set")]
        internal static readonly ComponentType[] FightingTypes =
        {
            typeof(C3UnitKillCount), typeof(C3CombatRuntime), typeof(C3SquadRuntime), typeof(C3CombatPolicy),
            typeof(C3UnitAttackCooldown)
        };

        // A spawn's activity and cargo, on a replica created with their
        // components and, for a unit at a host, the host's. Whether it had a
        // collision shape before its activity could take it away.
        public void ApplySpawn(Entity entity, C3ReplicaStateRecord record, bool hasCollision)
        {
            if (record.HasActivity)
            {
                DynamicBuffer<C3UnitActivityHistoryElement> activities =
                    entityManager.GetBuffer<C3UnitActivityHistoryElement>(entity);
                activities.Add(new C3UnitActivityHistoryElement
                {
                    Value = record.Activity
                });
                entityManager.SetComponentData(entity, record.Activity);
                entityManager.SetComponentData(entity, new C3UnitActivity
                {
                    Kind = record.Activity.Kind
                });
                entityManager.SetComponentData(entity, new C3MineReplicaCollisionState
                {
                    HasCollision = hasCollision ? (byte)1 : (byte)0,
                    Radius = hasCollision ? record.Baseline.CollisionRadius : 0f
                });
                // A unit that spawns inside a ferry or mine, as a mission's
                // saved passengers do, counts among its host's from the start;
                // its spawn already holds the components, so this only sets them.
                ApplyHost(entity, record.Activity);
            }

            if (record.HasCargoTrack)
            {
                entityManager.SetComponentData(entity, record.Cargo);
                entityManager.SetComponentData(entity, new C3SurfaceWorkerCargo
                {
                    Kind = record.Cargo.Kind,
                    Hits = record.Cargo.Hits
                });
                entityManager.SetComponentEnabled<C3SurfaceWorkerCargo>(entity, record.Cargo.Hits > 0);
            }
        }

        // A spawn's combat, on a replica that already carries CombatTypes,
        // and FightingTypes when it fights.
        public void SpawnCombat(Entity entity, C3ReplicatedCombatState value, bool fights)
        {
            if (fights)
            {
                entityManager.SetComponentData(entity, new C3UnitKillCount { Value = value.Kills });
                entityManager.SetComponentData(entity, CombatRuntime(value));
                entityManager.SetComponentData(entity, value.Squad);
                entityManager.SetComponentData(entity, new C3CombatPolicy { Flags = value.CombatPolicy });
                if (value.Squad.SquadId != 0)
                    entityManager.GetBuffer<C3ReplicaSquadMembershipChange>(replicaEvents)
                        .Add(new C3ReplicaSquadMembershipChange { Member = entity });
                entityManager.SetComponentData(entity, new C3UnitAttackCooldown
                {
                    ReadyTick = value.CooldownReadyTick,
                    LastReleaseTick = value.CooldownReleaseTick
                });
            }

            entityManager.SetComponentData(entity, new C3Health
            {
                CurrentHitPoints = value.CurrentHitPoints,
                MaximumHitPoints = value.MaximumHitPoints,
                CurrentShield = value.CurrentShield
            });
            var life = new C3LifeState
            {
                Kind = value.LifeKind,
                DeathTick = value.DeathTick,
                DespawnTick = value.DespawnTick,
                CorpseSeed = value.CorpseSeed,
                DeathWeapon = value.DeathWeapon
            };
            if (!SameLife(entityManager.GetComponentData<C3LifeState>(entity), life))
                entityManager.SetComponentData(entity, life);
            entityManager.SetComponentData(entity, C3ReplicaCombat.Of(value));
            // A replay seek keeps a replica's selectability for its new spawn.
            if (LosesSelectionAndCollision(value.LifeKind) &&
                entityManager.HasComponent<WorldEntitySelectable>(entity))
            {
                entityManager.RemoveComponent<WorldEntitySelectable>(entity);
            }
        }

        // A replay seek keeps a replica's entity for the target's spawn:
        // everything spawns and tracks added here goes, so the target's
        // records apply as to a new replica.
        private static readonly ComponentTypeSet SpawnedState = new(new[]
        {
            ComponentType.ReadWrite<C3ReplicatedUnitActivityStep>(),
            ComponentType.ReadWrite<C3UnitActivity>(),
            ComponentType.ReadWrite<C3MineReplicaCollisionState>(),
            ComponentType.ReadWrite<C3ReplicatedUnitCargoStep>(),
            ComponentType.ReadWrite<C3SurfaceWorkerCargo>(),
            ComponentType.ReadWrite<C3Interior>(),
            ComponentType.ReadWrite<C3TransportRampWalker>(),
            ComponentType.ReadWrite<C3TransportBoarding>(),
            ComponentType.ReadWrite<C3UnitKillCount>(),
            ComponentType.ReadWrite<C3LifeState>(),
            ComponentType.ReadWrite<C3CombatRuntime>(),
            ComponentType.ReadWrite<C3SquadRuntime>(),
            ComponentType.ReadWrite<C3CombatPolicy>(),
            ComponentType.ReadWrite<C3UnitAttackCooldown>(),
            ComponentType.ReadWrite<C3ReplicaCombat>()
        });

        public void Reset(Entity entity) => entityManager.RemoveComponent(entity, SpawnedState);

        public void ApplyActivity(
            Entity entity,
            C3ReplicatedUnitActivityStep value)
        {
            if (entityManager.HasComponent<C3ReplicatedUnitActivityStep>(entity))
            {
                C3ReplicatedUnitActivityStep current =
                    entityManager.GetComponentData<C3ReplicatedUnitActivityStep>(entity);
                if (current.Revision.Value >= value.Revision.Value)
                {
                    // A control refresh changes patrol visibility without
                    // changing the activity track's revision.
                    if (current.Revision.Value == value.Revision.Value &&
                        (current.Patrolling != value.Patrolling ||
                         math.any(current.PatrolOrigin != value.PatrolOrigin) ||
                         math.any(current.PatrolDestination != value.PatrolDestination)))
                    {
                        current.Patrolling = value.Patrolling;
                        current.PatrolOrigin = value.PatrolOrigin;
                        current.PatrolDestination = value.PatrolDestination;
                        entityManager.SetComponentData(entity, current);
                        DynamicBuffer<C3UnitActivityHistoryElement> existingHistory =
                            entityManager.GetBuffer<C3UnitActivityHistoryElement>(entity);
                        for (int index = 0; index < existingHistory.Length; index++)
                        {
                            if (existingHistory[index].Value.Revision.Value != value.Revision.Value) continue;
                            C3UnitActivityHistoryElement item = existingHistory[index];
                            item.Value.Patrolling = value.Patrolling;
                            item.Value.PatrolOrigin = value.PatrolOrigin;
                            item.Value.PatrolDestination = value.PatrolDestination;
                            existingHistory[index] = item;
                        }
                    }
                    return;
                }
            }

            DynamicBuffer<C3UnitActivityHistoryElement> history = entityManager
                .GetBuffer<C3UnitActivityHistoryElement>(entity);
            for (int index = history.Length - 1; index >= 0; index--)
            {
                if (history[index].Value.EffectiveTick >= value.EffectiveTick)
                {
                    history.RemoveAt(index);
                }
            }

            history.Add(new C3UnitActivityHistoryElement { Value = value });
            entityManager.SetComponentEnabled<C3ActivitySamplingActive>(
                entity,
                true);
            SetOrAddComponent(entity, value);
            if (!entityManager.HasComponent<C3UnitActivity>(entity))
            {
                entityManager.AddComponentData(entity, default(C3UnitActivity));
            }
        }

        public bool ApplyCargo(
            Entity entity,
            C3ReplicatedUnitCargoStep value)
        {
            if (entityManager.HasComponent<C3ReplicatedUnitCargoStep>(entity) &&
                entityManager.GetComponentData<C3ReplicatedUnitCargoStep>(
                    entity).Revision.Value >= value.Revision.Value)
            {
                return false;
            }

            SetOrAddComponent(entity, value);
            SetOrAddComponent(entity, new C3SurfaceWorkerCargo
            {
                Kind = value.Kind,
                Hits = value.Hits
            });
            entityManager.SetComponentEnabled<C3SurfaceWorkerCargo>(
                entity,
                value.Hits > 0);
            return true;
        }

        private static readonly ComponentTypeSet ReplicaCombatTypes = new(new ComponentType[]
        {
            typeof(C3UnitKillCount), typeof(C3CombatRuntime), typeof(C3SquadRuntime), typeof(C3CombatPolicy),
            typeof(C3UnitAttackCooldown), typeof(C3ReplicaCombat)
        });

        public bool ApplyCombatState(
            Entity entity,
            C3ReplicatedCombatState value)
        {
            bool first = !entityManager.HasComponent<C3ReplicaCombat>(entity);
            // Every object with health has a combat track, but only one that
            // can fight carries combat state; a building without a weapon
            // takes its health and life alone.
            bool fights = first ? CanFight(entity) : entityManager.HasComponent<C3CombatRuntime>(entity);
            if (!first)
            {
                var current = entityManager.GetComponentData<C3ReplicaCombat>(entity);
                if (current.Revision.Value >= value.Revision.Value)
                {
                    // A diplomacy refresh changes visibility without changing
                    // the combat track's revision. Only that private field varies.
                    if (current.Revision.Value == value.Revision.Value && current.Kills != value.Kills)
                    {
                        current.Kills = value.Kills;
                        entityManager.SetComponentData(entity, current);
                        if (fights) SetOrAddComponent(entity, new C3UnitKillCount { Value = value.Kills });
                    }
                    return false;
                }
            }

            // A replica's first record adds its combat state in one move.
            if (fights) entityManager.AddComponent(entity, ReplicaCombatTypes);
            else if (first) entityManager.AddComponent<C3ReplicaCombat>(entity);
            if (fights && (!entityManager.HasComponent<C3UnitKillCount>(entity) ||
                entityManager.GetComponentData<C3UnitKillCount>(entity).Value != value.Kills))
                SetOrAddComponent(entity, new C3UnitKillCount { Value = value.Kills });

            // Selection highlights and bars re-read every chunk whose health
            // changed; a combat record that did not change health leaves it.
            if (!entityManager.HasComponent<C3Health>(entity) ||
                entityManager.GetComponentData<C3Health>(entity) is var health &&
                (health.CurrentHitPoints != value.CurrentHitPoints ||
                 health.MaximumHitPoints != value.MaximumHitPoints ||
                 health.CurrentShield != value.CurrentShield))
            {
                SetOrAddComponent(entity, new C3Health
                {
                    CurrentHitPoints = value.CurrentHitPoints,
                    MaximumHitPoints = value.MaximumHitPoints,
                    CurrentShield = value.CurrentShield
                });
            }

            ApplyLife(entity, new C3LifeState
            {
                Kind = value.LifeKind,
                DeathTick = value.DeathTick,
                DespawnTick = value.DespawnTick,
                CorpseSeed = value.CorpseSeed,
                DeathWeapon = value.DeathWeapon
            });
            if (fights) ApplyCombatRuntime(entity, value);
            SetOrAddComponent(entity, C3ReplicaCombat.Of(value));
            if (LosesSelectionAndCollision(value.LifeKind) &&
                entityManager.HasComponent<WorldEntitySelectable>(entity))
            {
                entityManager.RemoveComponent<WorldEntitySelectable>(entity);
            }

            return true;
        }

        private void ApplyCombatRuntime(Entity entity, C3ReplicatedCombatState value)
        {
            SetOrAddComponent(entity, CombatRuntime(value));
            ulong previousSquad = entityManager.HasComponent<C3SquadRuntime>(entity)
                ? entityManager.GetComponentData<C3SquadRuntime>(entity).SquadId : 0;
            SetOrAddComponent(entity, value.Squad);
            // Combat records arrive every tick a unit fights; rewriting an
            // unchanged stance would mark its chunk changed for every reader.
            if (!entityManager.HasComponent<C3CombatPolicy>(entity) ||
                entityManager.GetComponentData<C3CombatPolicy>(entity).Flags != value.CombatPolicy)
                SetOrAddComponent(entity, new C3CombatPolicy { Flags = value.CombatPolicy });
            if (previousSquad != value.Squad.SquadId)
                entityManager.GetBuffer<C3ReplicaSquadMembershipChange>(replicaEvents)
                    .Add(new C3ReplicaSquadMembershipChange { Member = entity });
            SetOrAddComponent(entity, new C3UnitAttackCooldown
            {
                ReadyTick = value.CooldownReadyTick,
                LastReleaseTick = value.CooldownReleaseTick
            });
        }

        private static C3CombatRuntime CombatRuntime(C3ReplicatedCombatState value) => new()
        {
            Phase = value.Phase,
            ReleaseState = value.ReleaseState,
            WeaponSlot = value.WeaponSlot,
            TargetEntityId = value.TargetEntityId,
            TargetPoint = value.TargetPoint,
            OrderRevision = value.OrderRevision,
            StartTick = value.StartTick,
            ReleaseTick = value.ReleaseTick,
            EndTick = value.EndTick,
            PrepareAdvances = value.PrepareAdvances,
            PrepareFromSlot = value.PrepareFromSlot,
            ChargeStartTick = value.ChargeStartTick,
            ChargeReadyTick = value.ChargeReadyTick,
            ReadySlot = value.ReadySlot,
            UnprepareSlot = value.UnprepareSlot,
            UnprepareStartTick = value.UnprepareStartTick,
            UnprepareEndTick = value.UnprepareEndTick
        };

        // A unit inside a mine or ferry, or on its way out, has no
        // collision; it gets its own back once it stands outside.
        internal static bool InsideHost(C3UnitActivityKind activity) =>
            activity is C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior;

        // A corpse is neither selectable nor in the way.
        internal static bool LosesSelectionAndCollision(C3LifeKind life) => life == C3LifeKind.Corpse;

        public void ApplyLife(Entity entity, C3LifeState life)
        {
            bool had = entityManager.HasComponent<C3LifeState>(entity);
            C3LifeState previous = had ? entityManager.GetComponentData<C3LifeState>(entity) : default;
            bool died = had && previous.IsAlive && !life.IsAlive;
            // An unchanged life is not written: the death refresh visits only
            // chunks whose life changed.
            if (!had || !SameLife(previous, life)) SetOrAddComponent(entity, life);
            // An imported corpse is a baseline, not a newly observed death.
            if (died && entityManager.HasComponent<WorldEntityType>(entity) &&
                (entityManager.GetComponentData<WorldEntityType>(entity).Kind == WorldObjectKind.Building ||
                 IsShip(entity)))
                entityManager.GetBuffer<C3ReplicaExplosiveDeath>(replicaEvents)
                    .Add(new C3ReplicaExplosiveDeath { Value = entity });
        }

        internal static bool SameLife(in C3LifeState a, in C3LifeState b) =>
            a.Kind == b.Kind && a.DeathTick == b.DeathTick && a.DespawnTick == b.DespawnTick &&
            a.CorpseSeed == b.CorpseSeed && a.DeathWeapon == b.DeathWeapon;

        private bool IsShip(Entity entity) =>
            entityManager.HasComponent<C3NationUnitIndex>(entity) &&
            TryGetDefinition(entityManager.GetComponentData<C3NationUnitIndex>(entity),
                out BlobAssetReference<C3NationUnitCatalogBlob> catalog, out int index) &&
            catalog.Value.DefinitionAt(index).CorpseProfile == C3CorpseProfile.Ship;

        private bool CanFight(Entity entity) =>
            !entityManager.HasComponent<WorldEntityType>(entity) ||
            CanFight(entityManager.GetComponentData<WorldEntityType>(entity).Kind,
                entityManager.HasComponent<C3NationUnitIndex>(entity),
                entityManager.HasComponent<C3NationUnitIndex>(entity)
                    ? entityManager.GetComponentData<C3NationUnitIndex>(entity) : default);

        // Units keep their combat state even unarmed: squads and stances
        // ride on it. A building fights only with a weapon (towers, forts).
        internal bool CanFight(WorldObjectKind kind, bool hasDefinition, C3NationUnitIndex definition) =>
            kind != WorldObjectKind.Building || !hasDefinition ||
            !TryGetDefinition(definition, out BlobAssetReference<C3NationUnitCatalogBlob> catalog, out int index) ||
            catalog.Value.DefinitionAt(index).WeaponCount > 0;

        private bool TryGetDefinition(C3NationUnitIndex unit, out BlobAssetReference<C3NationUnitCatalogBlob> catalog,
            out int index)
        {
            catalog = default;
            index = 0;
            using EntityQuery catalogs = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            if (catalogs.CalculateEntityCount() != 1) return false;
            catalog = catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob;
            index = unit.BlobArrayIndex;
            return unit.IsResolved && index < catalog.Value.NationUnits.Length;
        }

        public void ClearCombatState(Entity entity)
        {
            if (entityManager.HasComponent<C3ReplicaCombat>(entity))
            {
                entityManager.RemoveComponent<C3ReplicaCombat>(entity);
            }

            if (entityManager.HasComponent<C3CombatRuntime>(entity))
            {
                entityManager.RemoveComponent<C3CombatRuntime>(entity);
            }

            if (entityManager.HasComponent<C3UnitAttackCooldown>(entity))
            {
                entityManager.RemoveComponent<C3UnitAttackCooldown>(entity);
            }

            if (entityManager.HasComponent<C3LifeState>(entity))
            {
                entityManager.RemoveComponent<C3LifeState>(entity);
            }
        }

        public void ApplyProjectileState(
            Entity entity,
            C3ReplicatedProjectileState value)
        {
            if (entityManager.HasComponent<C3ReplicatedProjectileState>(entity) &&
                entityManager.GetComponentData<C3ReplicatedProjectileState>(
                    entity).Revision.Value >= value.Revision.Value)
            {
                return;
            }

            SetOrAddComponent(entity, value.Value.State);
            SetOrAddComponent(entity, value);
        }

        public bool SampleActivity(
            Entity entity,
            DynamicBuffer<C3UnitActivityHistoryElement> history,
            double viewTick)
        {
            if (!TrySampleActivity(history, viewTick, out C3ReplicatedUnitActivityStep value))
            {
                return false;
            }

            C3UnitActivity activity = entityManager.GetComponentData<
                C3UnitActivity>(entity);
            activity.Kind = value.Kind;
            entityManager.SetComponentData(entity, activity);
            SetOrAddComponent(entity, value);
            PruneActivityHistory(history, viewTick);
            bool later = HasLaterActivity(history, viewTick);
            // Structural changes only after the history buffer is done with:
            // they invalidate it.
            ApplyHost(entity, value);
            ApplyMineCollisionState(entity, activity.Kind);
            entityManager.SetComponentEnabled<C3ActivitySamplingActive>(
                entity,
                later);
            return true;
        }

        // A unit inside a mine or ferry carries C3Interior on the client too,
        // so passenger counts scan only those, never every unit; one on a
        // ferry's ramp or boarding one carries its ferry.
        private void ApplyHost(Entity entity, C3ReplicatedUnitActivityStep value)
        {
            if (value.Kind == C3UnitActivityKind.Interior)
                SetOrAddComponent(entity, new C3Interior { HostEntityId = value.HostEntityId });
            else if (entityManager.HasComponent<C3Interior>(entity))
                entityManager.RemoveComponent<C3Interior>(entity);
            if (value.HostEntityId != 0 && value.Kind != C3UnitActivityKind.Interior)
                SetOrAddComponent(entity, new C3TransportRampWalker { HostEntityId = value.HostEntityId });
            else if (entityManager.HasComponent<C3TransportRampWalker>(entity))
                entityManager.RemoveComponent<C3TransportRampWalker>(entity);
            if (value.BoardingEntityId != 0)
                SetOrAddComponent(entity, new C3TransportBoarding { FerryEntityId = value.BoardingEntityId });
            else if (entityManager.HasComponent<C3TransportBoarding>(entity))
                entityManager.RemoveComponent<C3TransportBoarding>(entity);
        }

        // A step can arrive before the view reaches its tick, a paused
        // match's above all: sampling goes on until the view takes it.
        internal static bool HasLaterActivity(
            DynamicBuffer<C3UnitActivityHistoryElement> history,
            double viewTick) =>
            history.Length > 0 && history[history.Length - 1].Value.EffectiveTick > viewTick;

        private void ApplyMineCollisionState(
            Entity entity,
            C3UnitActivityKind activity)
        {
            if (!entityManager.HasComponent<C3MineReplicaCollisionState>(entity))
            {
                bool hasCollision = entityManager.HasComponent<
                    C3ReplicatedCollisionShape>(entity);
                entityManager.AddComponentData(entity, new C3MineReplicaCollisionState
                {
                    HasCollision = hasCollision ? (byte)1 : (byte)0,
                    Radius = hasCollision
                        ? entityManager.GetComponentData<C3ReplicatedCollisionShape>(
                            entity).Radius
                        : 0f
                });
            }

            bool unavailable = InsideHost(activity);
            if (unavailable)
            {
                if (entityManager.HasComponent<C3ReplicatedCollisionShape>(entity))
                {
                    entityManager.RemoveComponent<C3ReplicatedCollisionShape>(
                        entity);
                }

                return;
            }

            C3MineReplicaCollisionState original = entityManager.GetComponentData<
                C3MineReplicaCollisionState>(entity);
            if (original.HasCollision != 0 &&
                !entityManager.HasComponent<C3ReplicatedCollisionShape>(entity) &&
                (!entityManager.HasComponent<C3LifeState>(entity) ||
                 entityManager.GetComponentData<C3LifeState>(entity).IsAlive))
            {
                entityManager.AddComponentData(entity, new C3ReplicatedCollisionShape
                {
                    Radius = original.Radius
                });
            }
        }

        public void ApplyPresentationCue(
            Entity entity,
            C3ReplicatedEvent value)
        {
            C3CombatPresentationCue cue = new()
            {
                Sequence = value.Sequence,
                Tick = value.Tick,
                Kind = value.Kind,
                SourceEntityId = value.SourceEntityId,
                TargetEntityId = value.TargetEntityId,
                Position = value.Position,
                WeaponSlot = value.WeaponSlot,
                Data = value.Data
            };
            SetOrAddComponent(entity, cue);
        }

        private void SetOrAddComponent<T>(Entity entity, T value)
            where T : unmanaged, IComponentData
        {
            if (entityManager.HasComponent<T>(entity))
            {
                entityManager.SetComponentData(entity, value);
            }
            else
            {
                entityManager.AddComponentData(entity, value);
            }
        }

        internal static bool TrySampleActivity(
            DynamicBuffer<C3UnitActivityHistoryElement> history,
            double tick,
            out C3ReplicatedUnitActivityStep value)
        {
            value = default;
            bool found = false;
            for (int index = 0; index < history.Length; index++)
            {
                C3ReplicatedUnitActivityStep candidate = history[index].Value;
                if (candidate.EffectiveTick <= tick &&
                    (!found || candidate.EffectiveTick >= value.EffectiveTick))
                {
                    value = candidate;
                    found = true;
                }
            }

            return found;
        }

        internal static void PruneActivityHistory(
            DynamicBuffer<C3UnitActivityHistoryElement> history,
            double viewTick)
        {
            while (history.Length > 1 &&
                history[1].Value.EffectiveTick <= viewTick)
            {
                history.RemoveAt(0);
            }
        }
    }
}
