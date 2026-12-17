// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3Gameplay
{
    // Settle: what takes a change into the world without advancing it:
    // deaths, the economy's queued requests, corpse removal. It runs inside
    // every tick, and between ticks once something changed the world: an
    // edit, a command applied while paused, a held mission dialog. A capture
    // settles first, so a paused world is always capturable.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3CombatDamageResolutionSystem))]
    [UpdateAfter(typeof(C3MineSystem))]
    public partial class C3ServerSettleSystemGroup : ComponentSystemGroup
    {
        private bool changed;
        private bool unpublished;

        // The world changed between ticks.
        public void Changed() => changed = true;

        // Between ticks, once anything changed since Settle last ran.
        public void SettleChanges()
        {
            if (!changed) return;
            changed = false;
            unpublished = true;
            Update();
        }

        // Whether a Settle between ticks has not been published yet; asking
        // clears it.
        public bool TakeUnpublished()
        {
            bool settled = unpublished;
            unpublished = false;
            return settled;
        }

        protected override void OnUpdate()
        {
            changed = false;
            base.OnUpdate();
        }
    }
}
