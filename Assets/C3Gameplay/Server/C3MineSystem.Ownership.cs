// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    public partial class C3MineSystem
    {
        // The living workers inside go with the mine in the same transition,
        // so no mine ever holds workers its new owner has not taken.
        internal void TransferOccupants(Entity mine, uint nextOwner, ulong tick)
        {
            using NativeArray<C3MineOccupant> occupants = EntityManager
                .GetBuffer<C3MineOccupant>(mine).ToNativeArray(Allocator.Temp);
            if (occupants.Length == 0) return;
            SynchronizeEntityIndex();
            foreach (C3MineOccupant occupant in occupants)
            {
                if (entitiesById.TryGetValue(occupant.WorkerEntityId, out Entity worker) &&
                    EntityManager.GetComponentData<C3LifeState>(worker).IsAlive)
                {
                    C3EconomyAuthority.TransferOwnership(World, worker, nextOwner, tick, capture: true);
                }
            }
        }
    }
}
