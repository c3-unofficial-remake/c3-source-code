// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Objects;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // How a completed object joins or leaves its owner's score: x1 made, x5
    // captured either way, x2 lost, x3 for a mercenary lost in a rebellion.
    internal enum C3ScoreChange : byte { Made, Captured, Lost }

    internal static class C3EconomyAuthority
    {
        public static bool TryGetPlayer(EntityManager entities, uint slot,
            out Entity entity, out C3PlayerEconomyState state)
        {
            if (C3PlayerEconomies.Of(entities).TryGet(slot, out C3PlayerEconomyState? economy) &&
                entities.World.GetOrCreateSystemManaged<C3PlayerResourceSystem>().TryGetLedger(slot, out entity))
            {
                state = economy;
                return true;
            }
            entity = Entity.Null;
            state = null!;
            return false;
        }

        public static int TotalObjects(EntityManager entities)
        {
            int total = 0;
            foreach (C3PlayerEconomyState player in C3PlayerEconomies.Of(entities).All)
                total += player.TotalObjects;
            return total;
        }

        public static void InitializeCounts(EntityManager entities, C3WorldCatalogs catalogs)
        {
            C3PlayerEconomies players = C3PlayerEconomies.Of(entities);
            using EntityQuery objectQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<C3NationUnitIndex>(), ComponentType.ReadOnly<C3LifeState>());
            using NativeArray<Entity> objects = objectQuery.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in objects)
            {
                if (!entities.GetComponentData<C3LifeState>(entity).IsAlive ||
                    !players.TryGet(entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value, out var player))
                    continue;
                var id = C3WorldCatalogAccess.IdOf(entities, entity);
                if (!catalogs.NationUnits.TryGet(id, out var definition))
                    throw new InvalidOperationException($"Owned object has no gameplay definition: {id}.");
                bool completed = Completed(entities, entity);
                player.ChangeCounts(definition, 1, completed ? 1 : 0);
                if (completed) player.ChangeScore(definition.Definition.Score);
            }
        }

        // count: this entity and its copies.
        public static void Created(EntityManager entities, Entity entity, ulong tick, int count = 1) =>
            ChangeCounts(entities, entity, count, Completed(entities, entity) ? count : 0, tick, C3ScoreChange.Made);

        public static void Created(
            EntityManager entities,
            Entity entity,
            Entity playerEntity,
            C3PlayerEconomyState player,
            C3NationUnitCatalog gameplay,
            ulong tick, bool made = true)
        {
            if (!entities.HasComponent<WorldEntityOwner>(entity) ||
                !entities.HasComponent<C3NationUnitIndex>(entity))
            {
                return;
            }

            C3NationUnitId id = C3WorldCatalogAccess.IdOf(entities, entity);
            if (!gameplay.TryGet(id, out C3NationUnit definition))
            {
                throw new InvalidOperationException(
                    $"Owned object has no gameplay definition: {id}.");
            }

            bool completed = Completed(entities, entity);
            player.ChangeCounts(definition, 1, completed ? 1 : 0);
            if (completed) player.ChangeScore(definition.Definition.Score);
            if (completed && made) player.Statistics.RecordBuilt(id);
            MarkDirty(entities, playerEntity, tick);
        }

        // The editor's delete (count below 0) and its undo: counts and score
        // move as a placement's do, and back, with no built or lost record.
        public static void Counted(EntityManager entities, Entity entity, ulong tick, int count) =>
            ChangeCounts(entities, entity, count, Completed(entities, entity) ? count : 0, tick, C3ScoreChange.Made, made: false);

        public static void CompletedBuilding(EntityManager entities, Entity entity, ulong tick) =>
            ChangeCounts(entities, entity, 0, 1, tick, C3ScoreChange.Made);

        // The editor took a finished building back to a site.
        public static void UncompletedBuilding(EntityManager entities, Entity entity, ulong tick) =>
            ChangeCounts(entities, entity, 0, -1, tick, C3ScoreChange.Made, made: false);

        public static void Died(EntityManager entities, Entity entity, ulong tick, bool loss = true)
        {
            bool completed = Completed(entities, entity);
            ChangeCounts(entities, entity, -1, completed ? -1 : 0, tick, C3ScoreChange.Lost);
            if (loss && completed &&
                entities.HasComponent<WorldEntityOwner>(entity) &&
                entities.HasComponent<C3NationUnitIndex>(entity) &&
                TryGetPlayer(entities, entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value,
                    out Entity player, out var state))
            {
                state.Statistics.RecordLost(C3WorldCatalogAccess.IdOf(entities, entity));
                entities.GetBuffer<C3LossRequest>(player).Add(new C3LossRequest { Tick = tick });
            }
        }

        public static void RequestKillAward(EntityManager entities, uint playerSlot, int score, ulong tick,
            C3NationUnitIndex killer = default, bool enemy = false)
        {
            if (TryGetPlayer(entities, playerSlot, out Entity player, out _))
            {
                entities.GetBuffer<C3KillAwardRequest>(player).Add(
                    new C3KillAwardRequest { Score = score, Tick = tick, Killer = killer, Enemy = enemy });
            }
        }

        // Capture owners must call this transition rather than changing the
        // owner component directly. Paid work is refunded to the previous owner.
        // A rebellion is not a capture.
        public static bool TransferOwnership(World world, Entity entity, uint nextOwner, ulong tick, bool capture)
        {
            var entities = world.EntityManager;
            uint previous = entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value;
            if (previous == nextOwner) return false;
            // Capture requires hostility; an explicit ownership transfer also
            // permits allies and neutrals.
            if (capture && !C3Diplomacy.IsHostile(entities, previous, nextOwner)) return false;
            if (!TryGetPlayer(entities, nextOwner, out _, out C3PlayerEconomyState captor))
                throw new ArgumentException("The new owner has no economy state.", nameof(nextOwner));
            world.GetExistingSystemManaged<C3ResearchSystem>().CancelHost(entity, tick);
            world.GetExistingSystemManaged<C3ProductionSystem>().CancelHost(entity, tick);
            bool completed = Completed(entities, entity);
            ChangeCounts(entities, entity, -1, completed ? -1 : 0, tick,
                capture ? C3ScoreChange.Captured : C3ScoreChange.Lost);
            entities.SetComponentData(entity, new WorldEntityOwner { SlotId = new PlayerSlotId(nextOwner) });
            if (entities.HasComponent<C3SquadRuntime>(entity))
            {
                C3SquadRuntime squad = entities.GetComponentData<C3SquadRuntime>(entity);
                if (squad.SquadId != 0 && squad.OwnerSlot != nextOwner)
                {
                    squad.OwnerSlot = nextOwner;
                    entities.SetComponentData(entity, squad);
                    world.GetExistingSystemManaged<C3SquadSystem>()?.InvalidateMembersIndex();
                }
            }
            // The collision grid carries the owner slot for contact engagement.
            world.GetExistingSystemManaged<C3UnitCollisionSystem>()?.MarkDirty(entity);
            if (entities.HasComponent<C3Building>(entity))
                world.GetExistingSystemManaged<C3ResourceDeliveryIndexSystem>()?.OwnerChanged();
            if (entities.HasComponent<C3Health>(entity) && entities.HasComponent<C3NationUnitIndex>(entity))
            {
                // A site takes the new maximum too: its build progress then
                // scales hit points toward it.
                if (entities.HasComponent<C3Unit>(entity) || entities.HasComponent<C3Building>(entity))
                    TakeOwnerMaximumHitPoints(entities, entity, captor);
                TakeOwnerShield(entities, entity, previous, captor);
            }
            ChangeCounts(entities, entity, 1, completed ? 1 : 0, tick,
                capture ? C3ScoreChange.Captured : C3ScoreChange.Made, made: false);
            // The statistics count what the new owner gained as built, so its
            // later loss never outnumbers what it built.
            if (completed && entities.HasComponent<C3NationUnitIndex>(entity))
                captor.Statistics.RecordBuilt(C3WorldCatalogAccess.IdOf(entities, entity));
            entities.SetComponentEnabled<C3OwnershipReplication>(entity, true);
            if (entities.HasComponent<C3MineRuntime>(entity))
            {
                world.GetExistingSystemManaged<C3MineSystem>().TransferOccupants(entity, nextOwner, tick);
            }
            else if (!entities.HasComponent<C3Interior>(entity) &&
                     entities.HasBuffer<C3UnitOrder>(entity))
            {
                C3OrderCommands.RequestClear(entities, entity);
            }
            return true;
        }

        // The original reads an object's maximum hit points from its owner's
        // upgraded type (gPlayer[pl].objbase) and a change of owner leaves
        // its hit points alone, so it takes the new owner's maximum.
        // Speed stays: its step intervals are written into the unit itself.
        private static void TakeOwnerMaximumHitPoints(EntityManager entities, Entity entity, C3PlayerEconomyState owner)
        {
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(entities, entity);
            if (!C3WorldCatalogAccess.Get(entities).NationUnits.TryGet(id, out var definition))
                throw new InvalidOperationException($"Definition {id} is not in the catalog.");
            int maximumHitPoints = owner.HealthModifier(id).MaximumHitPoints(definition);
            DynamicBuffer<C3HealthRequest> requests = entities.GetBuffer<C3HealthRequest>(entity);
            C3Health health = entities.GetComponentData<C3Health>(entity).ApplyRequests(requests);
            if (health.MaximumHitPoints == maximumHitPoints) return;
            int clampedCurrent = math.min(health.CurrentHitPoints, maximumHitPoints);
            // A lowered maximum caps the hit points at once, so what a script
            // reads before the request applies is never above it.
            C3Health stored = entities.GetComponentData<C3Health>(entity);
            if (stored.CurrentHitPoints > maximumHitPoints)
            {
                stored.CurrentHitPoints = clampedCurrent;
                entities.SetComponentData(entity, stored);
            }
            requests.Add(new C3HealthRequest
            {
                CurrentHitPoints = clampedCurrent,
                DeltaMaximumHitPoints = checked(maximumHitPoints - health.MaximumHitPoints),
                IsAbsolute = 1
            });
        }

        // The original subtracts the shield of the target's current owner's
        // upgraded type, so shield research follows the owner. Only the
        // research part moves: a squad bonus in the stored shield stays.
        private static void TakeOwnerShield(EntityManager entities, Entity entity, uint previous, C3PlayerEconomyState owner)
        {
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(entities, entity);
            int previousShield = TryGetPlayer(entities, previous, out _, out C3PlayerEconomyState previousOwner)
                ? previousOwner.HealthModifier(id).Shield
                : 0;
            int delta = checked(owner.HealthModifier(id).Shield - previousShield);
            if (delta == 0) return;
            entities.GetBuffer<C3HealthRequest>(entity).Add(new C3HealthRequest { DeltaShield = delta });
        }

        public static void MarkDirty(EntityManager entities, Entity player, ulong tick)
        {
            entities.SetComponentEnabled<C3EconomyReplication>(player, true);
        }

        public static void MarkResourcesDirty(EntityManager entities, Entity player, ulong tick)
        {
            entities.SetComponentEnabled<C3ResourceReplication>(player, true);
        }

        private static bool Completed(EntityManager entities, Entity entity) =>
            !entities.HasComponent<C3ConstructionSite>(entity) ||
            entities.GetComponentData<C3ConstructionSite>(entity).Status == C3ConstructionStatus.Complete;

        private static void ChangeCounts(EntityManager entities, Entity entity,
            int allDelta, int completedDelta, ulong tick, C3ScoreChange score, bool made = true)
        {
            if (!entities.HasComponent<WorldEntityOwner>(entity) ||
                !entities.HasComponent<C3NationUnitIndex>(entity) ||
                !TryGetPlayer(entities, entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value,
                    out Entity playerEntity, out var player)) return;
            var id = C3WorldCatalogAccess.IdOf(entities, entity);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            if (!catalogs.NationUnits.TryGet(id, out var definition))
                throw new InvalidOperationException($"Owned object has no gameplay definition: {id}.");
            player.ChangeCounts(definition, allDelta, completedDelta);
            if (made && score == C3ScoreChange.Made && completedDelta > 0) player.Statistics.RecordBuilt(id, completedDelta);
            int factor = score switch
            {
                C3ScoreChange.Made => 1,
                C3ScoreChange.Captured => 5,
                C3ScoreChange.Lost => player.Rebellion && catalogs.Economy.Get(id).Mercenary ? 3 : 2,
                _ => throw new ArgumentOutOfRangeException(nameof(score))
            };
            if (completedDelta != 0) player.ChangeScore(checked(definition.Definition.Score * factor * completedDelta));
            MarkDirty(entities, playerEntity, tick);
        }
    }
}
