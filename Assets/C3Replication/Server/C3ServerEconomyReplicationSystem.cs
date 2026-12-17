// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;
using C3World;

namespace C3Replication
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    public partial class C3ServerEconomyReplicationSystem : SystemBase
    {
        private EntityQuery players;
        private EntityQuery connections;
        private EntityQuery hosts;
        private EntityQuery diplomacyMasks;
        private readonly C3InspectionAccess inspectionAccess = new();
        private readonly Dictionary<uint, ulong> revisions = new();
        private readonly Dictionary<Entity, Dictionary<uint, (ulong Revision, ulong Tick)>> sent = new();
        private readonly HashSet<Entity> active = new();
        private readonly List<Entity> removed = new();
        private readonly Dictionary<ulong, C3ResearchHostState> ownedHosts = new();
        private readonly HashSet<Entity> scoresSent = new();
        private readonly Dictionary<uint, int> lastScores = new();
        private bool scoresDecided;
        private readonly List<C3PlayerScoreRow> scoreRows = new();
        private readonly Dictionary<uint, Built> built = new();
        private readonly Dictionary<C3EconomyParts, C3WireWriter> writers = new();

        // A player's last encoded state, and the revision each of its parts
        // last changed at: a peer gets the parts that changed since it was
        // last sent the state.
        private sealed class Built
        {
            public C3EconomyState State;
            public int DefinitionResearchRevision = -1;
            public readonly ulong[] Changed = new ulong[4];
        }

        protected override void OnCreate()
        {
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            players = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            connections = GetEntityQuery(ComponentType.ReadOnly<C3NetworkConnection>(),
                ComponentType.ReadOnly<C3NetworkLiveReplication>(), ComponentType.ReadOnly<C3ConnectionPlayer>());
            hosts = GetEntityQuery(ComponentType.ReadOnly<C3ResearchHostState>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<WorldEntityOwner>());
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            using var peers = connections.ToEntityArray(Allocator.Temp);
            active.Clear();
            foreach (Entity peer in peers) active.Add(peer);
            removed.Clear();
            foreach (Entity peer in sent.Keys) if (!active.Contains(peer)) removed.Add(peer);
            foreach (Entity peer in removed) sent.Remove(peer);
            if (peers.Length == 0) return;

            using var values = players.ToEntityArray(Allocator.Temp);
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            C3PlayerEconomies economies = C3PlayerEconomies.Of(EntityManager);
            inspectionAccess.Refresh(diplomacyMasks.IsEmpty ? default :
                EntityManager.GetBuffer<C3DiplomacyMask>(diplomacyMasks.GetSingletonEntity(), true),
                World.GetExistingSystemManaged<C3MatchResultSystem>().Results,
                World.GetExistingSystemManaged<C3ServerReplicationSystem>()?.MissionAlone == true);
            SendScores(peers, economies.All, tick);
            ulong inspectionInterval = (ulong)System.Math.Max(1, (int)SystemAPI.GetSingleton<C3SimulationClock>().TicksPerSecond);
            foreach (Entity entity in values)
            {
                if (!economies.TryGet(EntityManager, entity, out C3PlayerEconomyState? player)) continue;
                bool dirty = EntityManager.IsComponentEnabled<C3EconomyReplication>(entity);
                revisions.TryGetValue(player.PlayerSlot, out ulong revision);
                if (dirty) revisions[player.PlayerSlot] = ++revision;
                bool encoded = false;
                Built? state = null;
                try
                {
                    foreach (Entity peer in peers)
                    {
                        if (!sent.TryGetValue(peer, out var held)) sent.Add(peer, held = new());
                        C3ConnectionPlayer connection = EntityManager.GetComponentData<C3ConnectionPlayer>(peer);
                        uint controls = connection.Controls.Mask;
                        if (!inspectionAccess.CanInspect(player.PlayerSlot, inspectionAccess.ViewControls(connection)))
                        {
                            if (!held.Remove(player.PlayerSlot)) continue;
                            C3WireWriter revoked = new(32, Allocator.Temp);
                            try
                            {
                                C3EconomyStateCodec.Revoke(player.PlayerSlot, tick, ref revoked);
                                C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.EconomyState, C3NetworkTarget.Peer,
                                    EntityManager.GetComponentData<C3NetworkConnection>(peer).PeerId, ref revoked);
                            }
                            finally { revoked.Dispose(); }
                            continue;
                        }
                        bool known = held.TryGetValue(player.PlayerSlot, out var previous);
                        bool controlled = C3ControlSet.FromMask(controls).Contains(new PlayerSlotId(player.PlayerSlot));
                        if (known && (previous.Revision == revision ||
                            !controlled && tick - previous.Tick < inspectionInterval)) continue;
                        if (!encoded)
                        {
                            encoded = true;
                            state = Build(player, tick, revision);
                        }
                        C3EconomyParts parts = known ? Changed(state!, previous.Revision) : C3EconomyParts.All;
                        if (!writers.TryGetValue(parts, out C3WireWriter writer))
                        {
                            writer = new C3WireWriter(4096, Allocator.Temp);
                            C3EconomyState update = state!.State;
                            update.Kept = C3EconomyParts.All & ~parts;
                            update.Marshal(ref writer);
                            writers.Add(parts, writer);
                        }
                        C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.EconomyState, C3NetworkTarget.Peer,
                            EntityManager.GetComponentData<C3NetworkConnection>(peer).PeerId, ref writer);
                        held[player.PlayerSlot] = (revision, tick);
                    }
                }
                finally
                {
                    foreach (C3WireWriter writer in writers.Values) writer.Dispose();
                    writers.Clear();
                }
                EntityManager.SetComponentEnabled<C3EconomyReplication>(entity, false);
            }
        }

        private Built Build(C3PlayerEconomyState player, ulong tick, ulong revision)
        {
            ownedHosts.Clear();
            using var hostEntities = hosts.ToEntityArray(Allocator.Temp);
            foreach (Entity host in hostEntities)
                if (EntityManager.GetComponentData<WorldEntityOwner>(host).SlotId.Value == player.PlayerSlot)
                    ownedHosts.Add(EntityManager.GetComponentData<WorldEntityIdentity>(host).Id.Value,
                        EntityManager.GetComponentData<C3ResearchHostState>(host));
            bool known = built.TryGetValue(player.PlayerSlot, out Built? state);
            if (!known) built.Add(player.PlayerSlot, state = new Built());
            // The definitions table is the largest and changes only with research.
            bool definitions = state!.DefinitionResearchRevision != player.DefinitionResearchRevision;
            C3EconomyState next = C3EconomyStateCodec.State(player, tick, ownedHosts,
                C3WorldCatalogAccess.Get(EntityManager), definitions);
            C3EconomyState held = state.State;
            if (!definitions)
            {
                next.DefinitionResearch = held.DefinitionResearch;
                next.Protection = held.Protection;
                next.Prices = held.Prices;
            }
            if (!known || !Same(held.Counts, next.Counts)) state.Changed[0] = revision;
            if (!known || !Same(held.Research, next.Research) || !Same(held.DisabledResearch, next.DisabledResearch) ||
                !Same(held.EnabledObjects, next.EnabledObjects) || !Same(held.DisabledObjects, next.DisabledObjects) ||
                !Same(held.UnitLimits, next.UnitLimits) ||
                !Same(held.Efficiencies, next.Efficiencies) || !Same(held.HealthModifiers, next.HealthModifiers))
                state.Changed[1] = revision;
            if (!known || !Same(held.Hosts, next.Hosts)) state.Changed[2] = revision;
            if (!known || definitions && (!Same(held.DefinitionResearch, next.DefinitionResearch) ||
                    !Same(held.Protection, next.Protection) || !Same(held.Prices, next.Prices)))
                state.Changed[3] = revision;
            state.State = next;
            state.DefinitionResearchRevision = player.DefinitionResearchRevision;
            return state;
        }

        private static C3EconomyParts Changed(Built state, ulong since)
        {
            C3EconomyParts parts = C3EconomyParts.None;
            for (int part = 0; part < state.Changed.Length; part++)
                if (state.Changed[part] > since) parts |= (C3EconomyParts)(1 << part);
            return parts;
        }

        private static bool Same<T>(T[] left, T[] right) where T : unmanaged =>
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(left.AsSpan())
                .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(right.AsSpan()));

        private void SendScores(NativeArray<Entity> peers, IList<C3PlayerEconomyState> values, ulong tick)
        {
            scoresSent.IntersectWith(active);
            bool decided = World.GetExistingSystemManaged<C3MatchResultSystem>().IsFinished;
            bool changed = lastScores.Count != values.Count || decided != scoresDecided;
            foreach (C3PlayerEconomyState player in values)
            {
                if (!lastScores.TryGetValue(player.PlayerSlot, out int score) || score != player.Score)
                    changed = true;
            }
            if (!changed && scoresSent.Count == peers.Length) return;
            C3MatchRules rules = SystemAPI.TryGetSingleton(out C3MatchRuleSet set) ? set.Rules : C3MatchRules.Default;
            foreach (Entity peer in peers)
            {
                if (!changed && scoresSent.Contains(peer)) continue;
                // Hide opponent scores: an undecided match shows a player its
                // own and its allies' only; the replay
                // recorder keeps them all.
                C3ConnectionPlayer viewer = EntityManager.GetComponentData<C3ConnectionPlayer>(peer);
                uint view = inspectionAccess.ViewControls(viewer);
                C3NetworkConnection network = EntityManager.GetComponentData<C3NetworkConnection>(peer);
                // A player that surrendered or lost watches as a spectator.
                bool hidden = !decided && !network.IsRecorder &&
                    rules.HidesScoresFrom(spectator: viewer.Controls.IsEmpty);
                scoreRows.Clear();
                foreach (C3PlayerEconomyState player in values)
                    if (!hidden || view != 0 && inspectionAccess.CanInspect(player.PlayerSlot, view))
                        scoreRows.Add(new C3PlayerScoreRow { Slot = player.PlayerSlot, Score = player.Score });
                C3WireWriter writer = new(128, Allocator.Temp);
                try
                {
                    new C3PlayerScoresState { Tick = tick, Scores = scoreRows.ToArray() }.Marshal(ref writer);
                    C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.PlayerScores, C3NetworkTarget.Peer,
                        network.PeerId, ref writer);
                }
                finally { writer.Dispose(); }
                scoresSent.Add(peer);
            }
            scoresDecided = decided;
            lastScores.Clear();
            foreach (C3PlayerEconomyState player in values)
            {
                lastScores.Add(player.PlayerSlot, player.Score);
            }
        }
    }
}
