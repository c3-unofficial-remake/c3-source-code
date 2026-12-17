// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    public partial class C3MineSystem
    {
        private void ProcessAdmissionRequests()
        {
            using NativeArray<Entity> pendingMines = admissionMines.ToEntityArray(
                Allocator.Temp);
            foreach (Entity mine in pendingMines)
            {
                DynamicBuffer<C3MineAdmissionRequest> requests = EntityManager
                    .GetBuffer<C3MineAdmissionRequest>(mine);
                if (requests.Length == 0)
                {
                    continue;
                }

                using NativeArray<C3MineAdmissionRequest> pendingRequests =
                    new(requests.Length, Allocator.Temp);
                requests.AsNativeArray().CopyTo(pendingRequests);
                requests.Clear();

                if (!EntityManager.Exists(mine) ||
                    !EntityManager.HasComponent<C3LifeState>(mine) ||
                    !EntityManager.GetComponentData<C3LifeState>(mine).IsAlive)
                {
                    continue;
                }

                C3MineRuntime runtime = EntityManager.GetComponentData<
                    C3MineRuntime>(mine);
                ulong mineId = EntityManager.GetComponentData<
                    WorldEntityIdentity>(mine).Id.Value;
                int available = runtime.Capacity - EntityManager
                    .GetBuffer<C3MineOccupant>(mine).Length - EntityManager
                    .GetBuffer<C3MineReservedWorker>(mine).Length;
                for (int index = 0; index < pendingRequests.Length; index++)
                {
                    C3MineAdmissionRequest request = pendingRequests[index];
                    if (EntityManager.GetComponentData<WorldEntityOwner>(mine).SlotId.Value != request.PlayerSlot)
                        continue;
                    if (!entitiesById.TryGetValue(request.WorkerEntityId,
                            out Entity worker) ||
                        !EntityManager.Exists(worker) ||
                        !C3MineAuthority.IsPeasant(
                            EntityManager,
                            worker,
                            GameplayCatalog()) ||
                        !EntityManager.HasComponent<C3LifeState>(worker) ||
                        !EntityManager.GetComponentData<C3LifeState>(worker)
                            .IsAlive ||
                        !EntityManager.HasComponent<WorldEntityOwner>(worker) ||
                        EntityManager.GetComponentData<WorldEntityOwner>(worker)
                            .SlotId.Value != request.PlayerSlot ||
                        EntityManager.HasComponent<C3MineReservation>(worker) ||
                        EntityManager.HasComponent<C3Interior>(worker) ||
                        EntityManager.HasComponent<C3MineCorridor>(worker) ||
                        !HasMineGatherOrder(worker, mineId))
                    {
                        ClearMineGatherOrder(worker,
                            EntityManager.GetComponentData<WorldEntityIdentity>(
                                mine).Id.Value);
                        continue;
                    }

                    if (available <= 0)
                    {
                        ClearMineGatherOrder(worker,
                            EntityManager.GetComponentData<WorldEntityIdentity>(
                                mine).Id.Value);
                        continue;
                    }

                    EntityManager.GetBuffer<C3MineReservedWorker>(mine).Add(
                        new C3MineReservedWorker
                        {
                            WorkerEntityId = request.WorkerEntityId
                        });
                    EntityManager.AddComponentData(worker, new C3MineReservation
                    {
                        MineEntityId = mineId
                    });
                    available--;
                }
            }
        }

        private C3NationUnitCatalog GameplayCatalog()
        {
            if (definitionCatalogs.CalculateEntityCount() != 1)
            {
                throw new InvalidOperationException(
                    "The gameplay definition catalog is unavailable.");
            }

            return C3WorldCatalogAccess.Get(EntityManager).NationUnits;
        }

        private void ClearMineGatherOrder(
            Entity worker,
            ulong mineId)
        {
            if (!EntityManager.Exists(worker))
            {
                return;
            }

            bool currentMineOrder = C3UnitOrderAccess.IsActive(
                    EntityManager,
                    worker,
                    C3UnitOrderKind.Gather,
                    out C3UnitOrder currentOrder) &&
                currentOrder.TargetEntityId == mineId;
            if (currentMineOrder || HasPendingMineGather(worker, mineId))
            {
                C3OrderCommands.RequestClear(EntityManager, worker);
            }
        }

        private bool HasMineGatherOrder(Entity worker, ulong mineId)
        {
            if (!EntityManager.Exists(worker))
            {
                return false;
            }

            if (C3UnitOrderAccess.IsActive(
                    EntityManager,
                    worker,
                    C3UnitOrderKind.Gather,
                    out C3UnitOrder order) &&
                order.TargetEntityId == mineId)
            {
                return true;
            }

            return HasPendingMineGather(worker, mineId);
        }

        private void CleanupReservations()
        {
            if (reservations.IsEmpty) return;
            using var cancelled = new NativeList<ReservationCancellation>(Allocator.TempJob);
            var job = new FindCancelledReservationsJob
            {
                EntitiesById = entitiesById.Native,
                Life = GetComponentLookup<C3LifeState>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Corridors = GetComponentLookup<C3MineCorridor>(true),
                OrderRequests = GetBufferLookup<C3OrderRequest>(true),
                Cancelled = cancelled
            };
            Dependency.Complete();
            job.Run(reservations);

            foreach (ReservationCancellation cancellation in cancelled)
            {
                Entity worker = cancellation.Worker;
                C3MineAuthority.CancelReservation(EntityManager, worker);
                if (cancellation.Entering)
                    EntityManager.RemoveComponent<C3MineCorridor>(worker);
                if (cancellation.ClearOrder)
                {
                    C3OrderCommands.RequestClear(EntityManager, worker);
                    C3UnitActivityCommands.SetKind(
                        EntityManager,
                        worker,
                        C3UnitActivityKind.Idle);
                }
            }
        }

        private struct ReservationCancellation
        {
            public Entity Worker;
            public bool Entering;
            public bool ClearOrder;
        }

        [BurstCompile]
        private partial struct FindCancelledReservationsJob : IJobEntity
        {
            [ReadOnly] public NativeParallelHashMap<ulong, Entity>.ReadOnly EntitiesById;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3MineCorridor> Corridors;
            [ReadOnly] public BufferLookup<C3OrderRequest> OrderRequests;
            public NativeList<ReservationCancellation> Cancelled;

            private void Execute(Entity worker, in C3MineReservation reservation,
                in DynamicBuffer<C3UnitOrder> orders)
            {
                bool activeGather = C3UnitOrderAccess.TryGet(orders, out C3UnitOrder order) &&
                    order.Kind == C3UnitOrderKind.Gather &&
                    order.TargetEntityId == reservation.MineEntityId;
                if (!activeGather && OrderRequests.TryGetBuffer(worker, out var requests))
                {
                    activeGather = HasPendingMineGather(requests, reservation.MineEntityId);
                }
                bool entering = Corridors.HasComponent(worker) &&
                    Corridors[worker].Phase == C3MineCorridorPhase.Entering;
                bool validMine = EntitiesById.TryGetValue(
                        reservation.MineEntityId,
                        out Entity mine) &&
                    Life.HasComponent(mine) && Life[mine].IsAlive &&
                    Owners[mine].SlotId.Value == Owners[worker].SlotId.Value;
                if (Life[worker].IsAlive &&
                    validMine && (activeGather || entering))
                {
                    return;
                }

                Cancelled.Add(new ReservationCancellation
                {
                    Worker = worker,
                    Entering = entering,
                    ClearOrder = activeGather && Life[worker].IsAlive
                });
            }
        }

        private bool HasPendingMineGather(Entity worker, ulong mineId)
        {
            if (!EntityManager.HasBuffer<C3OrderRequest>(worker))
            {
                return false;
            }

            return HasPendingMineGather(EntityManager.GetBuffer<C3OrderRequest>(worker), mineId);
        }

        private static bool HasPendingMineGather(
            DynamicBuffer<C3OrderRequest> requests,
            ulong mineId)
        {
            for (int index = 0; index < requests.Length; index++)
            {
                C3OrderRequest request = requests[index];
                if (request.Kind == C3OrderRequestKind.Apply &&
                    request.Order.Kind == C3UnitOrderKind.Gather &&
                    request.Order.TargetEntityId == mineId)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
