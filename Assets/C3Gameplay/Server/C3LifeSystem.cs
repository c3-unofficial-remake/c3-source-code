// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using C3Objects;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3ServerSettleSystemGroup), OrderFirst = true)]
    public partial class C3LifeSystem : SystemBase
    {
        private static readonly ProfilerMarker DeathMarker = new("C3.Life.Death");
        // One archetype move for every death of the tick.
        private static readonly ComponentTypeSet DeathRemovals = new(typeof(C3UnitCollisionBody),
            typeof(C3IdleDisperseState), typeof(WorldEntitySelectable));
        private EntityQuery requests;
        private EntityQuery outboxes;
        private EntityQuery catalogs;
        private EntityQuery interiorWorkers;
        private EntityQuery diplomacyMasks;
        private C3DiplomacySnapshot diplomacy;

        protected override void OnCreate()
        {
            requests = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3LifeRequest, C3LifeState>()
                .Build(this);
            outboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            catalogs = GetEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            interiorWorkers = GetEntityQuery(ComponentType.ReadOnly<C3Interior>(),
                ComponentType.ReadOnly<C3NationUnitIndex>(), ComponentType.ReadOnly<C3LifeState>());
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
        }

        protected override void OnUpdate()
        {
            Entity outbox = outboxes.CalculateEntityCount() == 1
                ? outboxes.GetSingletonEntity()
                : Entity.Null;
            C3UnitSpatialIndex index = World
                .GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;
            // Sorted by id below, so the scan's order does not matter.
            using NativeList<Entity> entities = C3UnitWorkQuery.RequestsParallel<C3LifeRequest>(
                EntityManager, requests);
            using var dying = new NativeList<DyingEntity>(entities.Length, Allocator.Temp);
            foreach (Entity entity in entities)
                dying.Add(new DyingEntity
                {
                    Id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                    Entity = entity
                });
            dying.Sort();
            if (dying.Length != 0)
                diplomacy = diplomacyMasks.IsEmpty
                    ? default
                    : new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(
                        diplomacyMasks.GetSingletonEntity(), true));
            using var dead = new NativeList<Entity>(dying.Length, Allocator.Temp);
            foreach (DyingEntity dyingEntity in dying)
            {
                Entity entity = dyingEntity.Entity;
                DynamicBuffer<C3LifeRequest> pending = EntityManager
                    .GetBuffer<C3LifeRequest>(entity);
                if (pending.Length == 0)
                {
                    continue;
                }

                C3LifeRequest request = pending[0];
                pending.Clear();
                // Frees the heap block: the buffer keeps no elements in the chunk.
                pending.TrimExcess();
                if (request.Kind != C3LifeRequestKind.Kill ||
                    !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                {
                    continue;
                }

                using var deathScope = DeathMarker.Auto();
                EntityManager.SetComponentData(entity, new C3LifeState
                {
                    Kind = C3LifeKind.Corpse,
                    DeathTick = request.Tick,
                    DespawnTick = request.DespawnTick,
                    CorpseSeed = request.CorpseSeed,
                    DeathWeapon = DeathWeapon(entity)
                });
                if (!request.Silent && EntityManager.HasComponent<C3NationUnitIndex>(entity) &&
                    EntityManager.HasComponent<LocalTransform>(entity))
                    World.GetExistingSystemManaged<C3CombatProjectileSystem>()?.ExplodeDeath(entity,
                        EntityManager.GetComponentData<C3LifeState>(entity));
                AwardKill(entity, request, index);
                World.GetExistingSystemManaged<C3ResearchSystem>()?.CancelHost(entity, request.Tick);
                World.GetExistingSystemManaged<C3ProductionSystem>()?.CancelHost(entity, request.Tick);
                C3EconomyAuthority.Died(EntityManager, entity, request.Tick, !request.Silent);
                // A lost building is logged to its owner.
                if (!request.Silent && EntityManager.HasComponent<C3Building>(entity) &&
                    EntityManager.HasComponent<WorldEntityOwner>(entity) &&
                    EntityManager.HasComponent<C3NationUnitIndex>(entity))
                {
                    C3GameplayEventQueueCommands.Emit(EntityManager, new C3GameplayEvent
                    {
                        Tick = request.Tick,
                        Kind = C3GameplayEventKind.BuildingDestroyed,
                        EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                        Position = EntityManager.GetComponentData<LocalTransform>(entity).Position,
                        OwnerSlot = EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value,
                        Subject = EntityManager.GetComponentData<C3NationUnitIndex>(entity)
                    });
                }
                if (EntityManager.HasBuffer<C3CombatStateRequest>(entity))
                {
                    EntityManager.GetBuffer<C3CombatStateRequest>(entity).Add(
                        new C3CombatStateRequest
                        {
                            Kind = C3CombatStateRequestKind.ResetForDeath
                        });
                }
                MarkReplication(entity, request.Tick);
                C3OrderCommands.RequestDeathClear(EntityManager, entity);
                C3UnitActivityCommands.SetKind(
                    EntityManager,
                    entity,
                    request.Activity);

                dead.Add(entity);
                if (EntityManager.HasComponent<C3UnitCollisionBody>(entity) &&
                    EntityManager.HasComponent<LocalTransform>(entity))
                {
                    index.Update(
                        entity,
                        EntityManager.GetComponentData<LocalTransform>(
                            entity),
                        0.5f);
                }

                // A building ruin blocks until it despawns; a wall piece
                // drops its collision on death.
                if (EntityManager.HasComponent<C3WallPiece>(entity))
                {
                    C3NavigationObstacleCommands.Remove(EntityManager, entity);
                    World.GetExistingSystemManaged<C3UnitCollisionSystem>()?.ForgetWallContact(entity);
                }

                if (!request.Silent && EntityManager.Exists(outbox))
                {
                    C3CombatOutbox.Emit(
                        EntityManager,
                        outbox,
                        request.Tick,
                        C3CombatEventKind.Death,
                        request.SourceEntityId,
                        EntityManager.GetComponentData<WorldEntityIdentity>(
                            entity).Id.Value,
                        EntityManager.HasComponent<LocalTransform>(entity)
                            ? EntityManager.GetComponentData<LocalTransform>(
                                entity).Position
                            : float3.zero,
                        0,
                        0);
                }
            }
            // Every death of the tick sheds these at once: until this line a
            // unit that died earlier in the same tick still carries its
            // collision body, idle dispersal and selectable, so nothing in the
            // loop above, nor anything it calls, may read them to tell the
            // living from the dead.
            EntityManager.RemoveComponent(dead.AsArray(), DeathRemovals);
        }

        private struct DyingEntity : System.IComparable<DyingEntity>
        {
            public ulong Id;
            public Entity Entity;

            public int CompareTo(DyingEntity other) => Id.CompareTo(other.Id);
        }

        // The original's weapon tag: the weapon of the attack in progress,
        // else the ready stance a release left; a plain move clears it.
        private byte DeathWeapon(Entity entity)
        {
            if (!EntityManager.HasComponent<C3CombatRuntime>(entity)) return 0;
            C3CombatRuntime combat = EntityManager.GetComponentData<C3CombatRuntime>(entity);
            if (combat.Phase != C3CombatPhase.Idle) return (byte)(combat.WeaponSlot + 1);
            return combat.ReadySlot != 0 ? combat.ReadySlot : combat.LoweredSlot;
        }

        private void AwardKill(Entity victim, in C3LifeRequest request, C3UnitSpatialIndex index)
        {
            if (EntityManager.HasComponent<WorldEntityIdentity>(victim))
                World.GetExistingSystemManaged<C3AchievementFactSystem>()?.Forget(
                    EntityManager.GetComponentData<WorldEntityIdentity>(victim).Id.Value);
            if (request.SourceEntityId == 0 ||
                !index.TryGetEntity(request.SourceEntityId, out Entity attacker) ||
                !EntityManager.HasComponent<WorldEntityOwner>(attacker) ||
                !EntityManager.HasComponent<WorldEntityOwner>(victim) ||
                !EntityManager.HasComponent<C3NationUnitIndex>(victim) ||
                catalogs.CalculateEntityCount() != 1)
            {
                return;
            }

            uint attackerSlot = EntityManager.GetComponentData<WorldEntityOwner>(attacker).SlotId.Value;
            uint victimSlot = EntityManager.GetComponentData<WorldEntityOwner>(victim).SlotId.Value;
            if (attackerSlot == victimSlot)
            {
                return;
            }

            C3NationUnitCatalogReference catalog = catalogs.GetSingleton<C3NationUnitCatalogReference>();
            int definitionIndex = EntityManager.GetComponentData<C3NationUnitIndex>(victim).BlobArrayIndex;
            int score = checked(catalog.Blob.Value.DefinitionAt(definitionIndex).Score * 2);
            if (EntityManager.HasBuffer<C3MineOccupant>(victim))
            {
                ulong mineId = EntityManager.GetComponentData<WorldEntityIdentity>(victim).Id.Value;
                using NativeArray<Entity> workers = interiorWorkers.ToEntityArray(Allocator.Temp);
                foreach (Entity worker in workers)
                {
                    if (EntityManager.GetComponentData<C3Interior>(worker).HostEntityId != mineId ||
                        !EntityManager.GetComponentData<C3LifeState>(worker).IsAlive)
                    {
                        continue;
                    }
                    int workerDefinition = EntityManager.GetComponentData<C3NationUnitIndex>(worker).BlobArrayIndex;
                    score = checked(score + catalog.Blob.Value.DefinitionAt(workerDefinition).Score * 3);
                }
            }
            // An enemy kill is one country's kill of a hostile country's
            // object: an ally's, the neutral side's or the mercenaries' count
            // only as kills.
            bool enemy = diplomacy.IsHostile(attackerSlot, victimSlot) &&
                IsCountry(attackerSlot) && IsCountry(victimSlot);
            C3EconomyAuthority.RequestKillAward(EntityManager, attackerSlot, score, request.Tick, KillerType(attacker), enemy);
        }

        private bool IsCountry(uint slot) =>
            C3EconomyAuthority.TryGetPlayer(EntityManager, slot, out Entity player, out _) &&
            EntityManager.HasComponent<C3PlayerMatchState>(player);

        // Every kill names a type, so the per-type kills sum to the player's
        // kills; a projectile carries its shooter's definition index only.
        private C3NationUnitIndex KillerType(Entity attacker) =>
            EntityManager.HasComponent<C3NationUnitIndex>(attacker) &&
            EntityManager.GetComponentData<C3NationUnitIndex>(attacker) is { IsResolved: true } index
                ? index
                : throw new System.InvalidOperationException("A kill has an attacker of no gameplay type.");

        private void MarkReplication(Entity entity, ulong tick)
        {
            if (EntityManager.HasComponent<C3CombatReplication>(entity))
            {
                EntityManager.SetComponentEnabled<C3CombatReplication>(
                    entity,
                    true);
            }

            if (EntityManager.HasComponent<C3ConstructionReplication>(entity))
            {
                EntityManager.SetComponentEnabled<C3ConstructionReplication>(
                    entity,
                    true);
            }
        }
    }

    // Life owns both the transition to Corpse and the eventual removal. A
    // corpse is not combat work, so despawning must not depend on a combat
    // queue or a combat-only singleton.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3ServerSettleSystemGroup), OrderLast = true)]
    public partial class C3CorpseDespawnSystem : SystemBase
    {
        private EntityQuery corpses;

        protected override void OnCreate()
        {
            corpses = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3LifeState>()
                .Build(this);
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            corpses.CompleteDependency();
            using var due = new NativeList<DueCorpse>(corpses.CalculateEntityCount(), Allocator.TempJob);
            new CollectDueCorpses
            {
                Tick = tick,
                Entities = GetEntityTypeHandle(),
                Life = GetComponentTypeHandle<C3LifeState>(true),
                Due = due.AsParallelWriter()
            }.ScheduleParallel(corpses, default).Complete();
            // Destroy order moves the entities left in a chunk: keep the
            // query's order.
            due.Sort();
            using var doomed = new NativeList<Entity>(due.Length, Allocator.Temp);
            foreach (DueCorpse corpse in due) doomed.Add(corpse.Entity);
            EntityManager.DestroyEntity(doomed.AsArray());
        }

        private struct DueCorpse : System.IComparable<DueCorpse>
        {
            public long Order;
            public Entity Entity;

            public int CompareTo(DueCorpse other) => Order.CompareTo(other.Order);
        }

        [BurstCompile]
        private struct CollectDueCorpses : IJobChunk
        {
            public ulong Tick;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Life;
            public NativeList<DueCorpse>.ParallelWriter Due;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3LifeState> life = chunk.GetNativeArray(ref Life);
                for (int index = 0; index < chunk.Count; index++)
                    if (life[index].Kind == C3LifeKind.Corpse && life[index].DespawnTick <= Tick)
                        Due.AddNoResize(new DueCorpse
                        {
                            Order = (long)unfilteredChunkIndex << 32 | (uint)index,
                            Entity = entities[index]
                        });
            }
        }
    }
}
