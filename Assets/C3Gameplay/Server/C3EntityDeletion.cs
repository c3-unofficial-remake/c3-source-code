// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Objects;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal struct C3ScheduledDeleteEntitiesCommand : IComponentData
    {
        public uint PlayerSlot;
    }

    [InternalBufferCapacity(16)]
    internal struct C3DeleteCommandEntity : IBufferElementData
    {
        public ulong EntityId;
    }

    internal static class C3AuthorityDeletionIngress
    {
        public static bool TryEnqueue(
            EntityManager entityManager,
            uint playerSlot,
            IReadOnlyList<WorldEntityId> entityIds,
            ulong tick,
            ref C3AuthorityCommandSequence sequence)
        {
            if (entityIds == null ||
                entityIds.Count > C3DeleteEntitiesCommandCodec.MaximumEntityCount ||
                !C3ScheduledCommands.HasUniqueMembers(entityIds))
            {
                return false;
            }

            C3ScheduledCommands.Enqueue(
                entityManager,
                tick,
                ref sequence,
                C3AuthorityCommandKind.DeleteEntities,
                new C3ScheduledDeleteEntitiesCommand { PlayerSlot = playerSlot },
                entityIds,
                id => new C3DeleteCommandEntity { EntityId = id },
                "C3 Delete Entities");
            return true;
        }
    }

    internal static class C3EntityDeletion
    {
        public static void Apply(
            EntityManager entityManager,
            Entity entity,
            uint playerSlot,
            ulong tick)
        {
            if (!IsValidTarget(entityManager, entity, playerSlot))
            {
                return;
            }

            Destroy(entityManager, entity, tick);
        }

        // A finished slow-death building drops into its slow death and
        // stands (false); anything else dies.
        public static bool Destroy(EntityManager entityManager, Entity entity, ulong tick)
        {
            C3NationUnit definition = Definition(entityManager, entity);
            C3Health health = entityManager.GetComponentData<C3Health>(entity);
            bool completedSlowDeathBuilding =
                entityManager.HasComponent<C3Building>(entity) &&
                entityManager.HasComponent<C3ConstructionSite>(entity) &&
                entityManager.GetComponentData<C3ConstructionSite>(entity)
                    .Status == C3ConstructionStatus.Complete &&
                definition.Definition.SlowDeath;
            if (completedSlowDeathBuilding)
            {
                C3DeathRules death = DeathRules(entityManager);
                if (health.CurrentHitPoints > death.SlowDeathHitPoints)
                {
                    ulong entityId = entityManager.GetComponentData<
                        WorldEntityIdentity>(entity).Id.Value;
                    uint seed = C3CombatMath.Seed(entityId ^ tick);
                    int randomDamage = (int)MathF.Floor(
                        C3CombatMath.UnitFraction(seed) *
                        death.SlowDeathRandomRange);
                    entityManager.GetBuffer<C3HealthRequest>(entity).Add(
                        new C3HealthRequest
                        {
                            CurrentHitPoints = death.SlowDeathHitPoints - randomDamage,
                            IsAbsolute = 1
                        });
                }

                return false;
            }

            QueueDeath(entityManager, entity, definition.Definition.Combat.CorpseProfile,
                tick);
            return true;
        }

        // Each deleted wall piece takes its neighbours within
        // C3WallAuthority.BreachRadius down with it, of any owner.
        // Killing a player's units sets the death tag directly and breaches
        // nothing, so only the delete command calls this.
        public static void Breach(EntityManager entityManager, IReadOnlyList<Entity> deleted, ulong tick)
        {
            if (deleted.Count == 0)
            {
                return;
            }

            C3NationUnitCatalog catalog = C3WorldCatalogAccess.Get(entityManager).NationUnits;
            float breach = C3WallAuthority.BreachRadius(entityManager);
            // Unit cells: every piece within the radius lies this many cells out.
            int reach = (int)math.floor(breach) + 1;
            using EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3WallPiece>(),
                ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3LifeState>());
            using NativeArray<Entity> pieces = query.ToEntityArray(Allocator.Temp);
            using NativeParallelMultiHashMap<int2, Entity> cells = new(pieces.Length, Allocator.Temp);
            foreach (Entity piece in pieces)
            {
                if (entityManager.GetComponentData<C3LifeState>(piece).IsAlive)
                {
                    cells.Add(Cell(entityManager, piece), piece);
                }
            }

            foreach (Entity piece in deleted)
            {
                float2 position = entityManager.GetComponentData<LocalTransform>(piece).Position.xz;
                int2 center = Cell(entityManager, piece);
                for (int x = -reach; x <= reach; x++)
                {
                    for (int z = -reach; z <= reach; z++)
                    {
                        if (!cells.TryGetFirstValue(center + new int2(x, z), out Entity neighbor,
                                out NativeParallelMultiHashMapIterator<int2> iterator))
                        {
                            continue;
                        }

                        do
                        {
                            if (neighbor != piece &&
                                math.distance(entityManager.GetComponentData<LocalTransform>(neighbor).Position.xz,
                                    position) < breach)
                            {
                                QueueDeath(entityManager, neighbor, catalog.DefinitionAt(entityManager
                                    .GetComponentData<C3NationUnitIndex>(neighbor).BlobArrayIndex - 1)
                                    .Definition.Combat.CorpseProfile, tick);
                            }
                        }
                        while (cells.TryGetNextValue(out neighbor, ref iterator));
                    }
                }
            }
        }

        private static int2 Cell(EntityManager entityManager, Entity piece) =>
            (int2)math.floor(entityManager.GetComponentData<LocalTransform>(piece).Position.xz);

        public static bool IsValidTarget(
            EntityManager entityManager,
            Entity entity,
            uint playerSlot) =>
            entity != Entity.Null &&
            entityManager.HasComponent<WorldEntityOwner>(entity) &&
            entityManager.GetComponentData<WorldEntityOwner>(entity)
                .SlotId.Value == playerSlot &&
            entityManager.HasComponent<C3LifeState>(entity) &&
            entityManager.GetComponentData<C3LifeState>(entity).IsAlive &&
            entityManager.HasComponent<C3NationUnitIndex>(entity) &&
            entityManager.HasComponent<C3Health>(entity) &&
            entityManager.HasBuffer<C3LifeRequest>(entity) &&
            entityManager.HasBuffer<C3HealthRequest>(entity) &&
            // Aboard a ferry or inside a mine it is off the map; its host
            // decides its fate.
            !entityManager.HasComponent<C3Interior>(entity) &&
            IsDeletable(entityManager, entity);

        public static void QueueDeath(
            EntityManager entityManager,
            Entity entity,
            C3CorpseProfile corpseProfile,
            ulong tick)
        {
            DynamicBuffer<C3LifeRequest> requests = entityManager.GetBuffer<
                C3LifeRequest>(entity);
            if (requests.Length != 0)
            {
                return;
            }

            ulong entityId = entityManager.GetComponentData<WorldEntityIdentity>(
                entity).Id.Value;
            uint seed = C3CombatMath.Seed(entityId ^ tick);
            requests.Add(new C3LifeRequest
            {
                Kind = C3LifeRequestKind.Kill,
                Tick = tick,
                DespawnTick = tick + CorpseLifetimeTicks(entityManager, entity,
                    corpseProfile, seed),
                CorpseSeed = seed,
                Activity = C3UnitActivityKind.Idle
            });
        }

        // A building ruin keeps its collision until DeathStage2 destroys it.
        // A site that dies unfinished skips the first stage; a mine stands
        // twice as long in each.
        public static ulong CorpseLifetimeTicks(EntityManager entityManager,
            Entity entity, C3CorpseProfile corpseProfile, uint seed) =>
            CorpseLifetimeTicks(corpseProfile, seed, DeathRules(entityManager),
                entityManager.HasComponent<C3ConstructionSite>(entity) &&
                entityManager.GetComponentData<C3ConstructionSite>(entity).Status != C3ConstructionStatus.Complete,
                entityManager.HasComponent<C3MineRuntime>(entity));

        public static ulong CorpseLifetimeTicks(C3CorpseProfile corpseProfile, uint seed,
            in C3DeathRules times, bool unfinishedSite, bool mine)
        {
            ulong lifetime = C3CorpseStages.Of(corpseProfile, seed, times).LifetimeTicks;
            if (corpseProfile != C3CorpseProfile.Building)
            {
                return lifetime;
            }

            if (unfinishedSite)
            {
                return (ulong)math.round(times.BuildingFirst * C3AuthoredTime.AuthoredFramesPerSecond);
            }

            return lifetime * (mine ? 2UL : 1UL);
        }

        // The original's gate construction takes the pieces down through
        // their death state with gbool_gui_gatefinished set, which mutes the
        // loss log and the explosion; they vanish at once. A ferry or mine
        // stays one corpse tick, so the transport and mine systems take its
        // occupants down as on any other death. Edits arrive between ticks:
        // the kill lands on tick + 1, the corpse on tick + 2.
        public static void QueueRemoval(EntityManager entityManager, Entity entity, ulong tick)
        {
            DynamicBuffer<C3LifeRequest> requests = entityManager.GetBuffer<C3LifeRequest>(entity);
            if (requests.Length != 0) return;
            bool host = entityManager.HasBuffer<C3TransportPassenger>(entity) ||
                entityManager.HasBuffer<C3MineOccupant>(entity);
            requests.Add(new C3LifeRequest
            {
                Kind = C3LifeRequestKind.Kill,
                Tick = tick,
                DespawnTick = host ? tick + 2 : tick,
                Activity = C3UnitActivityKind.Idle,
                Silent = true
            });
        }

        private static bool IsDeletable(EntityManager entityManager, Entity entity)
        {
            return entityManager.HasComponent<C3Unit>(entity) ||
                entityManager.HasComponent<C3Building>(entity);
        }

        // The gameplay data's death times and slow death.
        private static C3DeathRules DeathRules(EntityManager entityManager) =>
            C3WorldCatalogAccess.Get(entityManager).NationUnits.Death;

        private static C3NationUnit Definition(
            EntityManager entityManager,
            Entity entity)
        {
            C3NationUnitIndex index = entityManager.GetComponentData<
                C3NationUnitIndex>(entity);
            int offset = index.BlobArrayIndex - 1;
            C3NationUnitCatalog catalog = C3WorldCatalogAccess
                .Get(entityManager).NationUnits;
            if (!index.IsResolved || offset < 0 || offset >= catalog.Count)
            {
                throw new InvalidOperationException(
                    "The entity gameplay definition is unavailable.");
            }

            return catalog.DefinitionAt(offset);
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3HealthSystem))]
    [UpdateBefore(typeof(C3ServerSettleSystemGroup))]
    public partial class C3BuildingSlowDeathSystem : SystemBase, IC3SnapshotSection
    {
        private EntityQuery buildings;
        private EntityQuery definitionCatalogs;
        private float pendingDrainSeconds;

        public string SnapshotSection => "building-slow-death";

        public void WriteSnapshot(C3SnapshotWriter writer) =>
            writer.Row("state", new SavedState { PendingDrainSeconds = pendingDrainSeconds });

        public void ReadSnapshot(C3SnapshotReader reader) =>
            pendingDrainSeconds = reader.Row<SavedState>("state").PendingDrainSeconds;

        [C3SnapshotRow("building-slow-death-state")]
        private struct SavedState
        {
            public float PendingDrainSeconds;
        }

        // Forecast an isolated slow death from the current clock and queued
        // health changes. Further damage or repairs invalidate this forecast.
        public ulong? PredictedCollapseTick(Entity building)
        {
            if (!buildings.MatchesIgnoreFilter(building) ||
                definitionCatalogs.CalculateEntityCount() != 1 ||
                !EntityManager.GetComponentData<C3LifeState>(building).IsAlive ||
                EntityManager.GetComponentData<C3ConstructionSite>(building).Status != C3ConstructionStatus.Complete)
                return null;
            var catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
            var index = EntityManager.GetComponentData<C3NationUnitIndex>(building);
            if (!catalog.Blob.IsCreated || !index.IsResolved || index.BlobArrayIndex >= catalog.Blob.Value.NationUnits.Length)
                return null;
            int hp = EntityManager.GetComponentData<C3Health>(building).CurrentHitPoints;
            foreach (C3HealthRequest request in EntityManager.GetBuffer<C3HealthRequest>(building))
                hp += request.DeltaHitPoints;
            ref C3DeathRules death = ref catalog.Blob.Value.Death;
            if (!C3BuildingSlowDeath.IsActive(catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex).SlowDeath, hp, death))
                return null;
            float interval = DrainIntervalSeconds(catalog);
            int damage = C3BuildingSlowDeath.DrainDamage(interval, death);
            int intervals = Math.Max(0, (hp - C3BuildingSlowDeath.MinimumHitPoints + damage - 1) / damage) + 1;
            float pending = pendingDrainSeconds;
            ulong tick = GetEntityQuery(typeof(C3SimulationClock)).GetSingleton<C3SimulationClock>().Tick;
            while (intervals > 0)
            {
                tick++;
                if (AdvanceDrainClock(ref pending, 1f / 32, interval)) intervals--;
            }
            return tick;
        }

        private static bool AdvanceDrainClock(ref float pending, float seconds, float interval)
        {
            pending += seconds;
            if (pending < interval) return false;
            pending -= interval;
            return true;
        }

        // The original drains a building on each pass of its state machine,
        // at its prop's interval. The buildings that die slowly share one
        // (refbuilding's), so one clock drains them all: it runs at the
        // shortest of theirs.
        private BlobAssetReference<C3NationUnitCatalogBlob> drainCatalog;
        private float drainInterval;

        private static float DrainIntervalSeconds(ref C3NationUnitCatalogBlob catalog)
        {
            int shortest = int.MaxValue;
            for (int index = 0; index < catalog.GameplayDefinitions.Length; index++)
            {
                ref C3GameplayDefinitionBlob definition = ref catalog.GameplayDefinitions[index];
                if (definition.SlowDeath != 0 && definition.DecisionIntervalMilliseconds > 0)
                    shortest = Math.Min(shortest, definition.DecisionIntervalMilliseconds);
            }
            return shortest == int.MaxValue ? float.PositiveInfinity : shortest / 1000f;
        }

        private float DrainIntervalSeconds(C3NationUnitCatalogReference catalog)
        {
            if (drainCatalog != catalog.Blob)
            {
                drainCatalog = catalog.Blob;
                drainInterval = DrainIntervalSeconds(ref catalog.Blob.Value);
            }
            return drainInterval;
        }

        protected override void OnCreate()
        {
            buildings = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Building, C3ConstructionSite,
                    C3NationUnitIndex, C3Health, C3HealthRequest,
                    C3LifeState, C3LifeRequest>()
                .Build(this);
            definitionCatalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
        }

        protected override void OnUpdate()
        {
            if (definitionCatalogs.CalculateEntityCount() != 1)
            {
                return;
            }

            C3NationUnitCatalogReference catalog = definitionCatalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                return;
            }

            float drainIntervalSeconds = DrainIntervalSeconds(catalog);
            if (!AdvanceDrainClock(ref pendingDrainSeconds, SystemAPI.Time.DeltaTime, drainIntervalSeconds))
            {
                return;
            }

            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            int damage = C3BuildingSlowDeath.DrainDamage(
                drainIntervalSeconds, catalog.Blob.Value.Death);
            using NativeArray<Entity> entities = buildings.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (EntityManager.GetComponentData<C3ConstructionSite>(entity)
                        .Status != C3ConstructionStatus.Complete ||
                    !EntityManager.GetComponentData<C3LifeState>(entity)
                        .IsAlive)
                {
                    continue;
                }

                C3NationUnitIndex index = EntityManager
                    .GetComponentData<C3NationUnitIndex>(entity);
                if (!index.IsResolved || index.BlobArrayIndex >=
                    catalog.Blob.Value.NationUnits.Length)
                {
                    continue;
                }

                ref C3GameplayDefinitionBlob definition = ref catalog.Blob
                    .Value.DefinitionAt(index.BlobArrayIndex);
                C3Health health = EntityManager.GetComponentData<C3Health>(
                    entity);
                if (!C3BuildingSlowDeath.IsActive(
                        definition.SlowDeath,
                        health.CurrentHitPoints,
                        catalog.Blob.Value.Death))
                {
                    continue;
                }

                if (health.CurrentHitPoints <=
                    C3BuildingSlowDeath.MinimumHitPoints)
                {
                    World.GetExistingSystemManaged<C3AchievementFactSystem>()?.BurntOut(
                        EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value);
                    C3EntityDeletion.QueueDeath(
                        EntityManager,
                        entity,
                        definition.CorpseProfile,
                        tick);
                    continue;
                }

                EntityManager.GetBuffer<C3HealthRequest>(entity).Add(
                    new C3HealthRequest { DeltaHitPoints = -damage });
            }
        }
    }
}
