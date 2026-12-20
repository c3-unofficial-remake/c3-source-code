// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using C3Replication;

namespace C3World
{
    // A paused server runs no ticks, and bootstrap streaming and snapshots
    // are part of the tick. A player who joins during a pause (the start's
    // hold for every player, or the host's pause) still loads the frozen
    // world: this sends both between ticks, with its economy. A pause stops
    // progression, never commands: every command applies at once and what it
    // sets shows to everyone, as in the original, where an order applies
    // when it arrives, paused or not.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(C3NetworkTransportSystem))]
    [UpdateAfter(typeof(C3ServerPlayerViewSystem))]
    public partial class C3ServerPausedLoadingSystem : SystemBase
    {
        private EntityQuery inboundPackets;
        private C3Gameplay.C3ServerSettleSystemGroup settle = null!;

        protected override void OnCreate()
        {
            inboundPackets = GetEntityQuery(ComponentType.ReadOnly<C3InboundNetworkPacket>());
            settle = World.GetOrCreateSystemManaged<C3Gameplay.C3ServerSettleSystemGroup>();
            RequireForUpdate<C3MatchTime>();
        }

        protected override void OnUpdate()
        {
            C3MatchTime time = SystemAPI.GetSingleton<C3MatchTime>();
            if (time.IsPaused == 0)
            {
                return;
            }

            // The editor's Edit mode commands nobody's units.
            if (time.IsEditing == 0)
            {
                World.GetExistingSystemManaged<C3AuthorityCommandReceiverSystem>()?.Update();
                if (World.GetExistingSystemManaged<C3Gameplay.C3AuthorityCommandExecutionSystem>()?
                        .ExecuteWhilePaused() == true)
                {
                    // The units take the orders the commands gave them; only
                    // pathing and movement wait for the match to run.
                    World.GetExistingSystemManaged<C3Gameplay.C3UnitNavigationSystem>()?.Update();
                    // A new squad's members join it now: its own replicas
                    // show it, and a second click finds them taken.
                    World.GetExistingSystemManaged<C3Gameplay.C3SquadSystem>()?.UpdateWhilePaused();
                    settle.Changed();
                }
            }

            SettleChanges();
            World.GetExistingSystemManaged<C3ServerContentStreamingSystem>().UpdateWhilePaused();
            World.GetExistingSystemManaged<C3ServerReplicationSystem>().SendSnapshotsWhilePaused();
            // A match paused from its start never ticked: without its
            // economy, a loaded player's build menus stay empty.
            World.GetExistingSystemManaged<C3ServerEconomyReplicationSystem>().Update();
            World.GetExistingSystemManaged<C3ServerMarketReplicationSystem>().Update();
            World.GetExistingSystemManaged<C3ServerDiplomacyReplicationSystem>().Update();
            World.GetExistingSystemManaged<C3ServerStatisticsReplicationSystem>().PublishWhilePaused();
            // Every inbound consumer has run, even though no simulation tick
            // will reach its usual cleanup.
            World.GetExistingSystemManaged<C3NetworkTransportSystem>().RecycleInboundPackets(inboundPackets);
        }

        // What changed between ticks (an edit in the editor's Edit mode, a
        // command applied while paused) settles, then reaches the peers. A
        // capture calls it first: what Settle emits leaves with the publish.
        internal void SettleChanges()
        {
            settle.SettleChanges();
            if (!settle.TakeUnpublished()) return;
            World.GetExistingSystemManaged<C3Navigation.C3NavigationObstacleSystem>()?.Update();
            World.GetExistingSystemManaged<C3ServerReplicationSystem>()?.Update();
        }

    }
}
