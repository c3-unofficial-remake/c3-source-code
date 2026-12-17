// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal static class C3MineAuthority
    {
        public static void AddMineComponents(
            EntityManager entityManager,
            Entity mine,
            C3MineDefinition definition)
        {
            entityManager.AddComponentData(mine, new C3MineRuntime
            {
                ResourceKind = definition.ResourceKind,
                BaseCapacity = definition.Capacity,
                Produce = definition.Produce,
                ExitMaximumDelaySeconds = definition.ExitMaximumDelaySeconds
            });
            DynamicBuffer<C3MineExitPoint> points = entityManager.AddBuffer<
                C3MineExitPoint>(mine);
            foreach (float3 point in definition.ExitPoints)
            {
                points.Add(new C3MineExitPoint { WorldOffset = point });
            }

            entityManager.AddBuffer<C3MineOccupant>(mine);
            entityManager.AddBuffer<C3MineReservedWorker>(mine);
            entityManager.AddBuffer<C3MineExitRequest>(mine);
            entityManager.AddBuffer<C3MineAdmissionRequest>(mine);
        }

        public static bool IsCompletedBoundMine(
            EntityManager entityManager,
            Entity mine,
            uint playerSlot)
        {
            if (!entityManager.Exists(mine) ||
                !entityManager.HasComponent<C3MineRuntime>(mine) ||
                !entityManager.HasComponent<C3ConstructionSite>(mine) ||
                !entityManager.HasComponent<C3LifeState>(mine) ||
                !entityManager.GetComponentData<C3LifeState>(mine).IsAlive ||
                !entityManager.HasComponent<WorldEntityOwner>(mine) ||
                entityManager.GetComponentData<WorldEntityOwner>(mine)
                    .SlotId.Value != playerSlot)
            {
                return false;
            }

            C3ConstructionSite site = entityManager.GetComponentData<
                C3ConstructionSite>(mine);
            return site.Status == C3ConstructionStatus.Complete &&
                site.BoundDepositEntityId != 0;
        }

        public static bool IsPeasant(
            EntityManager entityManager,
            Entity worker,
            C3NationUnitCatalog catalog)
        {
            return entityManager.HasComponent<C3NationUnitIndex>(worker) &&
                catalog.TryGet(
                    C3WorldCatalogAccess.IdOf(entityManager, worker),
                    out C3NationUnit? definition) &&
                definition.Definition.Usage == C3ObjectUsage.Peasant;
        }

        public static bool TryQueueAdmission(
            EntityManager entityManager,
            Entity mine,
            Entity worker,
            uint playerSlot,
            C3NationUnitCatalog gameplayCatalog)
        {
            if (!IsCompletedBoundMine(entityManager, mine, playerSlot) ||
                !IsPeasant(entityManager, worker, gameplayCatalog) ||
                !entityManager.HasComponent<WorldEntityOwner>(worker) ||
                entityManager.GetComponentData<WorldEntityOwner>(worker)
                    .SlotId.Value != playerSlot ||
                entityManager.HasComponent<C3MineReservation>(worker) ||
                entityManager.HasComponent<C3Interior>(worker) ||
                entityManager.HasComponent<C3MineCorridor>(worker) ||
                entityManager.HasComponent<C3ExitCorridor>(worker) ||
                !entityManager.HasBuffer<C3MineAdmissionRequest>(mine))
            {
                return false;
            }

            C3MineRuntime runtime = entityManager.GetComponentData<C3MineRuntime>(
                mine);
            DynamicBuffer<C3MineOccupant> occupants = entityManager.GetBuffer<
                C3MineOccupant>(mine);
            DynamicBuffer<C3MineReservedWorker> reservations = entityManager
                .GetBuffer<C3MineReservedWorker>(mine);
            DynamicBuffer<C3MineAdmissionRequest> admissions = entityManager
                .GetBuffer<C3MineAdmissionRequest>(mine);
            ulong mineId = entityManager.GetComponentData<WorldEntityIdentity>(
                mine).Id.Value;
            ulong workerId = entityManager.GetComponentData<WorldEntityIdentity>(
                worker).Id.Value;
            for (int index = 0; index < admissions.Length; index++)
            {
                if (admissions[index].WorkerEntityId == workerId)
                {
                    return true;
                }
            }
            if (occupants.Length + reservations.Length + admissions.Length >=
                runtime.Capacity)
            {
                return false;
            }

            DynamicBuffer<C3MineExitPoint> points = entityManager.GetBuffer<
                C3MineExitPoint>(mine);
            float2 approach = C3MineAuthority.WorldPoint(
                entityManager,
                mine,
                points.Length - 1).xz;

            admissions.Add(new C3MineAdmissionRequest
            {
                WorkerEntityId = workerId,
                PlayerSlot = playerSlot
            });
            C3UnitCommandResult result = C3OrderCommands.Gather(
                entityManager,
                worker,
                mineId,
                approach,
                playerSlot);
            if (result == C3UnitCommandResult.Applied)
            {
                return true;
            }

            admissions.RemoveAt(admissions.Length - 1);
            return false;
        }

        public static void CancelReservation(
            EntityManager entityManager,
            Entity worker)
        {
            if (!entityManager.Exists(worker) ||
                !entityManager.HasComponent<C3MineReservation>(worker))
            {
                return;
            }

            ulong mineId = entityManager.GetComponentData<C3MineReservation>(
                worker).MineEntityId;
            Entity mine = FindEntity(entityManager, mineId);
            ulong workerId = entityManager.HasComponent<WorldEntityIdentity>(worker)
                ? entityManager.GetComponentData<WorldEntityIdentity>(worker)
                    .Id.Value
                : 0;
            RemoveReservation(entityManager, mine, worker, workerId);
        }

        public static bool RequestExit(
            EntityManager entityManager,
            Entity mine,
            ulong workerEntityId)
        {
            if (!entityManager.Exists(mine) || workerEntityId == 0 ||
                !entityManager.HasBuffer<C3MineOccupant>(mine) ||
                !entityManager.HasBuffer<C3MineExitRequest>(mine))
            {
                return false;
            }

            DynamicBuffer<C3MineOccupant> occupants = entityManager.GetBuffer<
                C3MineOccupant>(mine);
            int occupantIndex = IndexOf(occupants, workerEntityId);
            if (occupantIndex < 0)
            {
                return false;
            }

            DynamicBuffer<C3MineExitRequest> requests = entityManager.GetBuffer<
                C3MineExitRequest>(mine);
            if (IndexOf(requests, workerEntityId) >= 0)
            {
                return true;
            }

            C3MineOccupant requested = occupants[occupantIndex];
            occupants.RemoveAt(occupantIndex);
            occupants.Insert(0, requested);
            requests.Add(new C3MineExitRequest
            {
                WorkerEntityId = workerEntityId
            });
            return true;
        }

        public static float3 WorldPoint(
            EntityManager entityManager,
            Entity mine,
            int pointIndex)
        {
            LocalTransform transform = entityManager.GetComponentData<
                LocalTransform>(mine);
            float3 offset = entityManager.GetBuffer<C3MineExitPoint>(mine)[
                pointIndex].WorldOffset;
            return transform.Position + C3BuildingTurn.Turn(offset, C3BuildingTurn.Of(entityManager, mine));
        }

        private static void RemoveReservation(
            EntityManager entityManager,
            Entity mine,
            Entity worker,
            ulong workerId)
        {
            if (entityManager.Exists(mine) &&
                entityManager.HasBuffer<C3MineReservedWorker>(mine))
            {
                DynamicBuffer<C3MineReservedWorker> reservations = entityManager
                    .GetBuffer<C3MineReservedWorker>(mine);
                int index = IndexOf(reservations, workerId);
                if (index >= 0)
                {
                    reservations.RemoveAt(index);
                }
            }

            if (entityManager.Exists(worker) &&
                entityManager.HasComponent<C3MineReservation>(worker))
            {
                entityManager.RemoveComponent<C3MineReservation>(worker);
            }
        }

        internal static int IndexOf(
            DynamicBuffer<C3MineOccupant> values,
            ulong workerId)
        {
            for (int index = 0; index < values.Length; index++)
            {
                if (values[index].WorkerEntityId == workerId)
                {
                    return index;
                }
            }

            return -1;
        }

        internal static int IndexOf(
            DynamicBuffer<C3MineReservedWorker> values,
            ulong workerId)
        {
            for (int index = 0; index < values.Length; index++)
            {
                if (values[index].WorkerEntityId == workerId)
                {
                    return index;
                }
            }

            return -1;
        }

        internal static int IndexOf(
            DynamicBuffer<C3MineExitRequest> values,
            ulong workerId)
        {
            for (int index = 0; index < values.Length; index++)
            {
                if (values[index].WorkerEntityId == workerId)
                {
                    return index;
                }
            }

            return -1;
        }

        private static Entity FindEntity(
            EntityManager entityManager,
            ulong entityId)
        {
            using EntityQuery query = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<WorldEntityIdentity>());
            using NativeArray<Entity> entities = query.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (entityManager.GetComponentData<WorldEntityIdentity>(entity)
                        .Id.Value == entityId)
                {
                    return entity;
                }
            }

            return Entity.Null;
        }
    }
}
