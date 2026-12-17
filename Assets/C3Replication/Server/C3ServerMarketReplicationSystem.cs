// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using C3World;

namespace C3Replication
{
    // Sends the shared market table to every live peer: in full on join, at
    // once after a trade, and at most once per second while it recovers.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    [UpdateAfter(typeof(C3ServerReplicationSystem))]
    public partial class C3ServerMarketReplicationSystem : SystemBase
    {
        private EntityQuery connections;
        private readonly HashSet<Entity> sent = new();
        private readonly HashSet<Entity> active = new();
        private ulong lastSentTick;

        protected override void OnCreate()
        {
            connections = GetEntityQuery(ComponentType.ReadOnly<C3NetworkConnection>(),
                ComponentType.ReadOnly<C3NetworkLiveReplication>());
            RequireForUpdate<C3MarketRates>();
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            using NativeArray<Entity> peers = connections.ToEntityArray(Allocator.Temp);
            active.Clear();
            foreach (Entity peer in peers) active.Add(peer);
            sent.IntersectWith(active);

            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            Entity entity = SystemAPI.GetSingletonEntity<C3MarketRates>();
            bool due = false;
            if (EntityManager.IsComponentEnabled<C3MarketReplication>(entity))
                due = EntityManager.GetComponentData<C3MarketReplication>(entity).Traded ||
                    clock.Tick - lastSentTick >= clock.TicksPerSecond;

            C3MarketRates rates = EntityManager.GetComponentData<C3MarketRates>(entity);
            foreach (Entity peer in peers)
            {
                if (!due && sent.Contains(peer)) continue;
                C3WireWriter writer = new(64, Allocator.Temp);
                try
                {
                    C3MarketRatesState.Of(rates, clock.Tick).Marshal(ref writer);
                    C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.MarketRates, C3NetworkTarget.Peer,
                        EntityManager.GetComponentData<C3NetworkConnection>(peer).PeerId, ref writer);
                }
                finally { writer.Dispose(); }
                sent.Add(peer);
            }

            if (!due) return;
            lastSentTick = clock.Tick;
            EntityManager.SetComponentData(entity, new C3MarketReplication());
            EntityManager.SetComponentEnabled<C3MarketReplication>(entity, false);
        }
    }
}
