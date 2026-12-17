// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Collections;
using Unity.Entities;
using C3Replication;

namespace C3Objects
{
    // A wall piece upgraded to a gate hands its selection to the gate, so the
    // Open and Close commands are at hand. The original selects the gate only
    // when nothing else stays selected; here every gate whose piece was still
    // selected joins the selection.
    public partial class C3SelectionSystem
    {
        // How long a gate may take to be presented, and how long a piece that
        // stopped working its gate waits for a completion still in flight.
        private const double PendingGateSeconds = 5;

        private struct GateHost
        {
            // Whether the piece was selected when its replica was last seen:
            // the server removes the piece as the gate spawns, before the
            // completion event is presented.
            public bool Selected;
            // The economy tick that first showed the piece no longer working
            // its gate; zero while it works.
            public ulong IdleSince;
        }

        private struct ArrivingGate
        {
            public ulong Id;
            // The selection the gate joins; a later change by the player
            // leaves it out.
            public int SelectionVersion;
            public double Deadline;
        }

        private readonly Dictionary<ulong, GateHost> gateHosts = new();
        private readonly List<ulong> gateHostIds = new();
        private readonly List<ArrivingGate> arrivingGates = new();
        private EntityQuery eventTracks;
        private ulong lastGateEventSequence;
        private uint gateEventRestarts;

        internal int PendingGateHosts => gateHosts.Count;
        internal int PendingGates => arrivingGates.Count;

        private void SelectUpgradedGates()
        {
            if (!localPlayers.TryGetSingleton(out C3LocalPlayer local) || local.IsSpectator ||
                local.Controls.IsEmpty || eventTracks.CalculateEntityCount() != 1 ||
                !SystemAPI.TryGetSingleton(out C3ReplicaClock clock) || clock.TicksPerSecond == 0)
            {
                gateHosts.Clear();
                arrivingGates.Clear();
                return;
            }

            Entity track = eventTracks.GetSingletonEntity();
            uint restarts = EntityManager.GetComponentData<C3ClientEventTrackState>(track).Restarts;
            if (restarts != gateEventRestarts)
            {
                gateEventRestarts = restarts;
                lastGateEventSequence = 0;
                gateHosts.Clear();
                arrivingGates.Clear();
            }

            double grace = PendingGateSeconds * clock.TicksPerSecond;
            C3LocalEconomyState? economy = C3ClientReplicationReceiveSystem.LocalEconomyOf(EntityManager);
            if (economy != null)
            {
                C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
                foreach ((ulong id, C3ResearchHostState state) in economy.Hosts)
                    if (state.IsWorking &&
                        catalogs.Research.TryGet(catalogs.Match.ResearchOrNone(state.Research), out C3Research? definition) &&
                        definition.Effect is C3ResearchEffect.BuildGate)
                        gateHosts[id] = new GateHost
                        {
                            Selected = gateHosts.TryGetValue(id, out GateHost known) && known.Selected
                        };
            }

            gateHostIds.Clear();
            gateHostIds.AddRange(gateHosts.Keys);
            foreach (ulong id in gateHostIds)
            {
                GateHost host = gateHosts[id];
                if (replication!.TryGetEntity(id, out Entity piece) && EntityManager.Exists(piece))
                    host.Selected = IsSelected(piece);
                // A cancelled, finished or destroyed piece: its completion, if
                // any, comes no later than the economy that showed it idle.
                if (economy != null && (!economy.Hosts.TryGetValue(id, out C3ResearchHostState state) ||
                        !state.IsWorking))
                {
                    if (host.IdleSince == 0) host.IdleSince = economy.Tick;
                    else if (clock.ViewTick > host.IdleSince + grace)
                    {
                        gateHosts.Remove(id);
                        continue;
                    }
                }
                gateHosts[id] = host;
            }

            int version = EntityManager.GetComponentData<C3SelectionView>(viewEntity).Version;
            foreach (C3VisualEvent entry in EntityManager.GetBuffer<C3VisualEvent>(track, true))
            {
                C3ReplicatedEvent value = entry.Value;
                if (value.Sequence <= lastGateEventSequence) continue;
                lastGateEventSequence = value.Sequence;
                if (value.Kind == C3ReplicatedEventKind.ResearchCompleted && value.TargetEntityId != 0 &&
                    gateHosts.Remove(value.TargetEntityId, out GateHost host) && host.Selected)
                    arrivingGates.Add(new ArrivingGate
                    {
                        Id = value.SourceEntityId,
                        SelectionVersion = version,
                        Deadline = clock.ViewTick + grace
                    });
            }

            if (arrivingGates.Count == 0) return;
            using NativeList<Entity> gates = new(arrivingGates.Count, Allocator.TempJob);
            for (int index = arrivingGates.Count - 1; index >= 0; index--)
            {
                ArrivingGate arriving = arrivingGates[index];
                bool exists = replication!.TryGetEntity(arriving.Id, out Entity gate) && EntityManager.Exists(gate);
                if (exists && arriving.SelectionVersion == version && clock.ViewTick <= arriving.Deadline &&
                    !EntityManager.HasComponent<C3Selected>(gate))
                    continue; // The gate waits for its presentation before it can be selected.
                arrivingGates.RemoveAt(index);
                if (exists && arriving.SelectionVersion == version && clock.ViewTick <= arriving.Deadline &&
                    EntityManager.GetComponentData<C3Owner>(gate).PlayerIndex == InterfacePlayerIndex)
                    gates.Add(gate);
            }

            if (gates.Length == 0) return;
            ApplySelection(gates.AsArray(), append: true);
            // Gates still on their way join this selection too.
            version = EntityManager.GetComponentData<C3SelectionView>(viewEntity).Version;
            for (int index = 0; index < arrivingGates.Count; index++)
            {
                ArrivingGate arriving = arrivingGates[index];
                arriving.SelectionVersion = version;
                arrivingGates[index] = arriving;
            }
        }

        private bool IsSelected(Entity entity) =>
            EntityManager.HasComponent<C3Selected>(entity) && EntityManager.IsComponentEnabled<C3Selected>(entity);
    }
}
