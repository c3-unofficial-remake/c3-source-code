// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    internal struct C3ScheduledCancelConstructionCommand : IComponentData
    {
        public ulong HostId;
        public uint PlayerSlot;
    }

    internal static class C3ConstructionCancellation
    {
        public static C3EconomyBlockReason Apply(EntityManager entities, Entity site, uint player, ulong tick)
        {
            if (site == Entity.Null || !entities.HasComponent<C3ConstructionSite>(site) ||
                !entities.HasComponent<WorldEntityOwner>(site) ||
                entities.GetComponentData<WorldEntityOwner>(site).SlotId.Value != player ||
                entities.GetComponentData<C3ConstructionSite>(site).Status != C3ConstructionStatus.Unfinished ||
                !entities.GetComponentData<C3LifeState>(site).IsAlive)
                return C3EconomyBlockReason.InvalidConstruction;
            // The original's WriteDeath kills unfinished sites; OnDeath refunds paid
            // production/research only. Accepted construction has no refund.
            C3EntityDeletion.QueueDeath(entities, site, C3CorpseProfile.Building, tick);
            return C3EconomyBlockReason.None;
        }
    }
}
