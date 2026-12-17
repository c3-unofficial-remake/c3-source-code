// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    [UpdateAfter(typeof(C3CombatDamageResolutionSystem))]
    [UpdateAfter(typeof(C3CombatCaptureSystem))]
    public partial class C3MineSystem : SystemBase
    {
        private readonly C3WorldEntityLookup entitiesById = new();
        private readonly HashSet<Entity> busyMines = new();
        private readonly Dictionary<uint, long> goldIncomeByPlayer = new();
        private readonly Dictionary<uint, long> ironIncomeByPlayer = new();
        private readonly Dictionary<uint, long> coalIncomeByPlayer = new();
        private EntityQuery identities;
        private EntityQuery mines;
        private EntityQuery reservations;
        private EntityQuery corridors;
        private EntityQuery admissionMines;
        private EntityQuery ledgers;
        private EntityQuery definitionCatalogs;

        protected override void OnCreate()
        {
            identities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity>()
                .WithAny<C3Unit, C3MineRuntime>()
                .Build(this);
            mines = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner, LocalTransform,
                    C3MineRuntime, C3MineExitPoint, C3MineOccupant,
                    C3MineReservedWorker>()
                .WithAll<C3MineExitRequest, C3ConstructionSite, C3LifeState>()
                .Build(this);
            admissionMines = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MineRuntime, C3MineAdmissionRequest>()
                .Build(this);
            reservations = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3MineReservation,
                    C3UnitOrder, C3UnitActivity, C3LifeState>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            corridors = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3MineCorridor, C3UnitActivity,
                    C3NavigationGoal, C3LifeState>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            ledgers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3PlayerResourceLedger,
                    C3ResourceDeliveryRequest>()
                .Build(this);
            definitionCatalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
        }

        protected override void OnDestroy()
        {
            entitiesById.Dispose();
            busyMines.Clear();
            goldIncomeByPlayer.Clear();
            ironIncomeByPlayer.Clear();
            coalIncomeByPlayer.Clear();
        }

        protected override void OnUpdate()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            bool hasWorkerWork = HasMineWorkerWork();
            if (hasWorkerWork)
            {
                SynchronizeEntityIndex();
                ProcessAdmissionRequests();
                HandleDestroyedMines(clock.Tick);
                CleanupReservations();
                CleanupOccupants();
                AdvanceCorridors(clock.Tick);
                AdvanceEntryApproaches();
                QueueRequiredExits();
                ProcessExits(clock);
            }

            AccumulateProduction(clock);
            MarkChangedMines(clock.Tick);
        }

        private bool HasMineWorkerWork()
        {
            using NativeArray<Entity> admissionEntities = admissionMines
                .ToEntityArray(Allocator.Temp);
            foreach (Entity mine in admissionEntities)
            {
                if (EntityManager.GetBuffer<C3MineAdmissionRequest>(mine)
                    .Length > 0)
                {
                    return true;
                }
            }

            if (!reservations.IsEmpty || !corridors.IsEmpty)
            {
                return true;
            }

            using NativeArray<Entity> mineEntities = mines.ToEntityArray(
                Allocator.Temp);
            foreach (Entity mine in mineEntities)
            {
                C3MineRuntime runtime = EntityManager.GetComponentData<
                    C3MineRuntime>(mine);
                if ((!EntityManager.GetComponentData<C3LifeState>(mine).IsAlive &&
                     runtime.DestructionHandled == 0) ||
                    EntityManager.GetBuffer<C3MineOccupant>(mine).Length != 0 ||
                    EntityManager.GetBuffer<C3MineReservedWorker>(mine).Length !=
                        0 ||
                    EntityManager.GetBuffer<C3MineExitRequest>(mine).Length != 0)
                {
                    return true;
                }
            }

            return false;
        }

        // A mine that just emptied replicates once more, so its last
        // occupant or reservation leaves the replica too.
        private void MarkChangedMines(ulong tick)
        {
            using NativeArray<Entity> mineEntities = mines.ToEntityArray(
                Allocator.Temp);
            foreach (Entity mine in mineEntities)
            {
                if (!EntityManager.HasComponent<C3ConstructionReplication>(mine))
                {
                    continue;
                }

                if (EntityManager.GetBuffer<C3MineOccupant>(mine).Length == 0 &&
                    EntityManager.GetBuffer<C3MineReservedWorker>(mine).Length == 0 &&
                    EntityManager.GetBuffer<C3MineExitRequest>(mine).Length == 0)
                {
                    if (!busyMines.Remove(mine)) continue;
                }
                else
                {
                    busyMines.Add(mine);
                }

                EntityManager.SetComponentEnabled<C3ConstructionReplication>(
                    mine,
                    true);
            }
        }

        // A mine whose death is due this tick lets nobody in or out: it
        // falls with its workers where they are.
        private bool Stands(Entity mine) =>
            EntityManager.GetComponentData<C3LifeState>(mine).IsAlive &&
            (!EntityManager.HasBuffer<C3LifeRequest>(mine) || EntityManager.GetBuffer<C3LifeRequest>(mine).IsEmpty);

        private void SynchronizeEntityIndex()
        {
            entitiesById.Synchronize(EntityManager, identities);
        }
    }
}
