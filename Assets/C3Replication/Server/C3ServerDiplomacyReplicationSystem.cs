// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Replication
{
    // Sends every player's enemy mask to every live peer: in full on join and
    // at once after a change. Diplomacy is public: a replica decides from it
    // who its selection may attack.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    [UpdateAfter(typeof(C3ServerReplicationSystem))]
    public partial class C3ServerDiplomacyReplicationSystem : SystemBase
    {
        private EntityQuery connections;
        private EntityQuery diplomacy;
        private readonly HashSet<Entity> sent = new();
        private readonly HashSet<Entity> active = new();

        protected override void OnCreate()
        {
            connections = GetEntityQuery(ComponentType.ReadOnly<C3NetworkConnection>(),
                ComponentType.ReadOnly<C3NetworkLiveReplication>());
            diplomacy = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            RequireForUpdate(diplomacy);
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            using NativeArray<Entity> peers = connections.ToEntityArray(Allocator.Temp);
            active.Clear();
            foreach (Entity peer in peers) active.Add(peer);
            sent.IntersectWith(active);

            Entity entity = diplomacy.GetSingletonEntity();
            bool changed = EntityManager.HasComponent<C3DiplomacyReplication>(entity) &&
                EntityManager.IsComponentEnabled<C3DiplomacyReplication>(entity);
            if (changed) EntityManager.SetComponentEnabled<C3DiplomacyReplication>(entity, false);
            if (!changed && sent.Count == peers.Length) return;

            C3DiplomacyState state = C3DiplomacyState.Of(EntityManager.GetBuffer<C3DiplomacyMask>(entity, true),
                SystemAPI.GetSingleton<C3SimulationClock>().Tick);
            C3WireWriter writer = new(16 + state.Masks.Length * 12, Allocator.Temp);
            try
            {
                state.Marshal(ref writer);
                foreach (Entity peer in peers)
                {
                    if (!changed && sent.Contains(peer)) continue;
                    C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.Diplomacy, C3NetworkTarget.Peer,
                        EntityManager.GetComponentData<C3NetworkConnection>(peer).PeerId, ref writer);
                    sent.Add(peer);
                }
            }
            finally { writer.Dispose(); }
        }
    }
}
