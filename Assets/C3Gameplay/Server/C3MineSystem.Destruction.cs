// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3MineSystem
    {
        private void HandleDestroyedMines(ulong tick)
        {
            using NativeArray<Entity> mineEntities = mines.ToEntityArray(
                Allocator.Temp);
            foreach (Entity mine in mineEntities)
            {
                C3MineRuntime runtime = EntityManager.GetComponentData<
                    C3MineRuntime>(mine);
                if (EntityManager.GetComponentData<C3LifeState>(mine).IsAlive ||
                    runtime.DestructionHandled != 0)
                {
                    continue;
                }

                ulong mineId = EntityManager.GetComponentData<WorldEntityIdentity>(
                    mine).Id.Value;
                DynamicBuffer<C3MineOccupant> occupants = EntityManager.GetBuffer<
                    C3MineOccupant>(mine);
                for (int index = 0; index < occupants.Length; index++)
                {
                    if (entitiesById.TryGetValue(
                            occupants[index].WorkerEntityId,
                            out Entity worker) &&
                        EntityManager.Exists(worker) &&
                        EntityManager.HasComponent<C3LifeState>(worker) &&
                        EntityManager.GetComponentData<C3LifeState>(worker)
                            .IsAlive)
                    {
                        KillInsideWorker(worker, mineId, tick);
                    }
                }

                occupants.Clear();
                using NativeArray<C3MineReservedWorker> reserved = EntityManager
                    .GetBuffer<C3MineReservedWorker>(mine).ToNativeArray(Allocator.Temp);
                EntityManager.GetBuffer<C3MineReservedWorker>(mine).Clear();
                for (int index = 0; index < reserved.Length; index++)
                {
                    if (entitiesById.TryGetValue(
                            reserved[index].WorkerEntityId,
                            out Entity worker) &&
                        EntityManager.Exists(worker))
                    {
                        C3OrderCommands.RequestClear(EntityManager, worker);
                        if (EntityManager.HasComponent<C3MineReservation>(worker))
                        {
                            EntityManager.RemoveComponent<C3MineReservation>(
                                worker);
                        }
                        if (EntityManager.HasComponent<C3MineCorridor>(worker))
                        {
                            ReleaseDestroyedMineEntry(worker, mineId, tick);
                            continue;
                        }
                        if (EntityManager.HasComponent<C3LifeState>(worker) &&
                            EntityManager.GetComponentData<C3LifeState>(worker)
                                .IsAlive)
                        {
                            C3UnitActivityCommands.SetKind(
                                EntityManager,
                                worker,
                                C3UnitActivityKind.Idle);
                        }
                    }
                }

                EntityManager.GetBuffer<C3MineExitRequest>(mine).Clear();
                runtime.DestructionHandled = 1;
                EntityManager.SetComponentData(mine, runtime);
            }
        }

        private void ReleaseDestroyedMineEntry(Entity worker, ulong mineId, ulong tick)
        {
            EntityManager.RemoveComponent<C3MineCorridor>(worker);
            C3OrderCommands.RequestClear(EntityManager, worker);
            C3UnitActivityCommands.SetKind(EntityManager, worker, C3UnitActivityKind.Idle);
            ref C3NavigationMapBlob map = ref SystemAPI.GetSingleton<C3NavigationMap>().Blob.Value;
            // The original checks terrain, ignoring building locks.
            bool onMap = C3NavigationMapQueries.TryWorldToCell(ref map,
                EntityManager.GetComponentData<LocalTransform>(worker).Position, out C3NavigationCell cell);
            int tag = onMap ? C3NavigationMapQueries.GetTag(ref map, cell) : C3NavigationTraversalProfiles.LandBorderTag;
            if (tag is C3NavigationTraversalProfiles.WaterTag or
                C3NavigationTraversalProfiles.LandBorderTag or C3NavigationTraversalProfiles.WaterBorderTag)
            {
                KillInsideWorker(worker, mineId, tick, C3UnitActivityKind.Idle);
            }
        }

        private void KillInsideWorker(
            Entity worker,
            ulong mineId,
            ulong tick,
            C3UnitActivityKind activity = C3UnitActivityKind.Interior)
        {
            ulong workerId = EntityManager.GetComponentData<WorldEntityIdentity>(
                worker).Id.Value;
            uint seed = C3CombatMath.Seed(workerId ^ tick);
            ulong despawnTick = tick + C3AuthoredTime
                .AuthoredFramesPerSecond;
            if (definitionCatalogs.CalculateEntityCount() == 1 &&
                EntityManager.HasComponent<C3NationUnitIndex>(worker))
            {
                C3NationUnitCatalogReference catalog =
                    definitionCatalogs.GetSingleton<
                        C3NationUnitCatalogReference>();
                C3NationUnitIndex index = EntityManager.GetComponentData<
                    C3NationUnitIndex>(worker);
                if (catalog.Blob.IsCreated && index.IsResolved &&
                    index.BlobArrayIndex < catalog.Blob.Value.NationUnits.Length)
                {
                    despawnTick = tick + C3CorpseStages.Of(
                        catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex).CorpseProfile,
                        seed, catalog.Blob.Value.Death).LifetimeTicks;
                }
            }

            if (EntityManager.HasBuffer<C3LifeRequest>(worker))
            {
                EntityManager.GetBuffer<C3LifeRequest>(worker).Add(
                    new C3LifeRequest
                    {
                        Kind = C3LifeRequestKind.Kill,
                        Tick = tick,
                        SourceEntityId = mineId,
                        DespawnTick = despawnTick,
                        CorpseSeed = seed,
                        Activity = activity
                    });
            }
            else
            {
                return;
            }
        }

        private void CleanupOccupants()
        {
            var job = new CleanupOccupantsJob
            {
                EntitiesById = entitiesById.Native,
                Life = GetComponentLookup<C3LifeState>(true),
                Interiors = GetComponentLookup<C3Interior>(true),
                Reservations = GetComponentLookup<C3MineReservation>(true)
            };
            Dependency.Complete();
            job.Run(mines);
        }

        [BurstCompile]
        private partial struct CleanupOccupantsJob : IJobEntity
        {
            [ReadOnly] public NativeParallelHashMap<ulong, Entity>.ReadOnly EntitiesById;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3MineReservation> Reservations;

            private void Execute(in WorldEntityIdentity identity,
                ref DynamicBuffer<C3MineOccupant> occupants,
                ref DynamicBuffer<C3MineReservedWorker> reserved)
            {
                ulong mineId = identity.Id.Value;
                for (int index = occupants.Length - 1; index >= 0; index--)
                {
                    if (!EntitiesById.TryGetValue(
                            occupants[index].WorkerEntityId,
                            out Entity worker) ||
                        !Life.HasComponent(worker) || !Life[worker].IsAlive ||
                        !Interiors.HasComponent(worker) ||
                        Interiors[worker].HostEntityId != mineId)
                    {
                        occupants.RemoveAt(index);
                    }
                }

                for (int index = reserved.Length - 1; index >= 0; index--)
                {
                    if (!EntitiesById.TryGetValue(
                            reserved[index].WorkerEntityId,
                            out Entity worker) ||
                        !Life.HasComponent(worker) || !Life[worker].IsAlive ||
                        !Reservations.HasComponent(worker) ||
                        Reservations[worker].MineEntityId != mineId)
                    {
                        reserved.RemoveAt(index);
                    }
                }
            }
        }
    }
}
