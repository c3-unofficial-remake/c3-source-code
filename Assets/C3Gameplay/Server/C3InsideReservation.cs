// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3Gameplay
{
    // One rule for every order that ends with the unit inside a container
    // with places: building or entering a mine, boarding a ferry. A unit
    // holding one, applied or still waiting to apply this tick, is reserved
    // for that container and goes inside, so later Shift orders onto another
    // container pick from the rest.
    internal static class C3InsideReservation
    {
        // The inside orders a unit holds, or -1 when it holds no order at
        // all, so idle units rank first.
        internal static int Count(EntityManager entityManager, C3WorldEntityLookup entitiesById, Entity unit)
        {
            bool busy = false;
            int count = 0;
            foreach (C3UnitOrder order in entityManager.GetBuffer<C3UnitOrder>(unit))
            {
                busy = true;
                if (EntersInside(entityManager, entitiesById, order)) count++;
            }
            foreach (C3OrderRequest request in entityManager.GetBuffer<C3OrderRequest>(unit))
            {
                if (request.Kind != C3OrderRequestKind.Apply) continue;
                busy = true;
                if (EntersInside(entityManager, entitiesById, request.Order)) count++;
            }
            return busy ? count : -1;
        }

        private static bool EntersInside(EntityManager entityManager, C3WorldEntityLookup entitiesById,
            in C3UnitOrder order)
        {
            if (order.Kind == C3UnitOrderKind.Board) return true;
            bool mineOrder = order.Kind == C3UnitOrderKind.Gather ||
                order.Kind == C3UnitOrderKind.Build && (order.Flags & C3UnitOrderFlags.Repair) == 0;
            return mineOrder && entitiesById.TryGetValue(order.TargetEntityId, out Entity target) &&
                entityManager.HasComponent<C3MineRuntime>(target);
        }
    }
}
