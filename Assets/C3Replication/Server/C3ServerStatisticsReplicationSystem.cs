// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using C3World;

namespace C3Replication
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    public partial class C3ServerStatisticsReplicationSystem : SystemBase
    {
        private EntityQuery players;
        private EntityQuery connections;
        private EntityQuery diplomacy;
        private readonly C3InspectionAccess inspection = new();
        private readonly Dictionary<(Entity Peer, uint Slot), Baseline> sent = new();
        private readonly List<C3PlayerEconomyState> sampled = new();
        private readonly List<(Entity Entity, C3ConnectionPlayer Player, C3NetworkConnection Network)> recipients = new();
        private readonly HashSet<Entity> active = new();
        private readonly List<(Entity Peer, uint Slot)> removed = new();
        // One player's encodings in this publication, by variant.
        private readonly C3WireWriter[] encoded = new C3WireWriter[8];
        private EntityQuery results;
        private ulong nextPublication;

        // What a peer holds of a player's statistics.
        private readonly struct Baseline
        {
            public readonly uint Revision, UnitsRevision;
            public readonly int Upgrades;
            public readonly ulong Interval;
            public readonly bool Finished;

            public Baseline(C3PlayerStatistics statistics)
            {
                Revision = statistics.Revision;
                UnitsRevision = statistics.UnitsRevision;
                Upgrades = statistics.Upgrades.Count;
                Interval = statistics.SampleInterval;
                Finished = statistics.FinishedTick.HasValue;
            }
        }

        protected override void OnCreate()
        {
            players = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            diplomacy = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            connections = GetEntityQuery(ComponentType.ReadOnly<C3NetworkConnection>(),
                ComponentType.ReadOnly<C3NetworkLiveReplication>(), ComponentType.ReadOnly<C3ConnectionPlayer>());
            // A result change samples at once; otherwise players are read once
            // per publication.
            results = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3PlayerMatchState>());
            results.SetChangedVersionFilter(ComponentType.ReadOnly<C3PlayerMatchState>());
            RequireForUpdate<C3SimulationClock>();
        }

        internal void PublishWhilePaused()
        {
            nextPublication = 0;
            Update();
        }

        protected override void OnUpdate()
        {
            if (players.IsEmpty) return;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            bool publish = clock.Tick >= nextPublication, newlyFinished = false;
            if (!publish && results.IsEmpty) return;
            sampled.Clear();
            C3NationUnitCatalog definitions = C3WorldCatalogAccess.Get(EntityManager).NationUnits;
            using (var values = players.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in values)
                {
                    if (!C3PlayerEconomies.Of(EntityManager).TryGet(EntityManager, entity, out C3PlayerEconomyState? player))
                        continue;
                    if (player.PlayerSlot == C3MercenaryPlayer.Slot.Value) continue;
                    C3PlayerResult result = EntityManager.HasComponent<C3PlayerMatchState>(entity)
                        ? EntityManager.GetComponentData<C3PlayerMatchState>(entity).Result : C3PlayerResult.Playing;
                    newlyFinished |= result != C3PlayerResult.Playing && !player.Statistics.FinishedTick.HasValue;
                    C3StatisticsGauges gauges = default;
                    if (player.Statistics.Due(clock.Tick, result))
                        gauges = C3PlayerStatistics.Gauges(player, definitions,
                            EntityManager.GetComponentData<C3PlayerResourceLedger>(entity));
                    player.Statistics.Sample(clock.Tick, clock.TicksPerSecond, player, gauges, result);
                    sampled.Add(player);
                }
            if (!publish && !newlyFinished) return;
            if (publish) nextPublication = clock.Tick + clock.TicksPerSecond;
            recipients.Clear();
            active.Clear();
            using (var peers = connections.ToEntityArray(Allocator.Temp))
                foreach (Entity peer in peers)
                {
                    active.Add(peer);
                    recipients.Add((peer, EntityManager.GetComponentData<C3ConnectionPlayer>(peer),
                        EntityManager.GetComponentData<C3NetworkConnection>(peer)));
                }
            removed.Clear();
            foreach (var key in sent.Keys) if (!active.Contains(key.Peer)) removed.Add(key);
            foreach (var key in removed) sent.Remove(key);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            var resultsSystem = World.GetExistingSystemManaged<C3MatchResultSystem>();
            bool matchFinished = resultsSystem.IsFinished;
            bool spectatorsBlind = !matchFinished && SystemAPI.TryGetSingleton(out C3MatchRuleSet rules) &&
                rules.Rules.HidesScoresFrom(spectator: true);
            inspection.Refresh(diplomacy.IsEmpty ? default :
                EntityManager.GetBuffer<C3DiplomacyMask>(diplomacy.GetSingletonEntity(), true), resultsSystem.Results);
            foreach (var player in sampled)
            {
                var statistics = player.Statistics;
                bool finished = statistics.FinishedTick.HasValue;
                try
                {
                    foreach (var peer in recipients)
                    {
                        var key = (peer.Entity, player.PlayerSlot);
                        if (!matchFinished && !peer.Network.IsRecorder &&
                            !MayReceive(peer.Player, player.PlayerSlot, spectatorsBlind))
                        {
                            sent.Remove(key);
                            continue;
                        }
                        bool prior = sent.TryGetValue(key, out Baseline previous);
                        if (prior && previous.Revision == statistics.Revision) continue;
                        bool full = !prior || previous.Interval != statistics.SampleInterval || finished && !previous.Finished;
                        bool units = full || previous.UnitsRevision != statistics.UnitsRevision;
                        bool upgrades = full || previous.Upgrades != statistics.Upgrades.Count;
                        int variant = (full ? 4 : 0) | (units ? 1 : 0) | (upgrades ? 2 : 0);
                        if (!encoded[variant].IsCreated)
                        {
                            encoded[variant] = new C3WireWriter(1024, Allocator.Temp);
                            C3StatisticsCodec.Marshal(player.PlayerSlot, clock.TicksPerSecond, statistics, catalogs,
                                ref encoded[variant], full, units, upgrades);
                        }
                        Send(peer.Network.PeerId, player.PlayerSlot, statistics.Revision, ref encoded[variant]);
                        sent[key] = new Baseline(statistics);
                    }
                }
                finally
                {
                    for (int variant = 0; variant < encoded.Length; variant++)
                        if (encoded[variant].IsCreated)
                        {
                            encoded[variant].Dispose();
                            encoded[variant] = default;
                        }
                }
            }
        }

        private bool MayReceive(C3ConnectionPlayer player, uint slot, bool spectatorsBlind)
        {
            if (!player.Controls.IsEmpty) return player.Controls.Contains(new PlayerSlotId(slot));
            if (!player.FinishedControls.IsEmpty && (spectatorsBlind || inspection.ViewControls(player) != 0))
                return inspection.CanInspect(slot, player.FinishedControls.Mask);
            return !spectatorsBlind;
        }

        private void Send(int peer, uint slot, uint revision, ref C3WireWriter state)
        {
            var payload = state.AsSpan();
            if (payload.Length <= C3StatisticsChunks.DataBytes)
            {
                C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.StatisticsState,
                    C3NetworkTarget.Peer, peer, ref state);
                return;
            }
            var chunk = new C3WireWriter(C3StatisticsChunks.DataBytes + 24, Allocator.Temp);
            try
            {
                for (int offset = 0; offset < payload.Length; offset += C3StatisticsChunks.DataBytes)
                {
                    C3StatisticsChunks.Write(ref chunk, slot, revision, payload, offset);
                    C3NetworkOutbox.Enqueue(EntityManager, C3NetworkPacketKind.StatisticsState,
                        C3NetworkTarget.Peer, peer, ref chunk);
                }
            }
            finally { chunk.Dispose(); }
        }
    }
}
