// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Replication;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3World
{
    // A mission's engine side: it runs the mission's progression in the
    // match's server script runtime, which owns every decision, and serves
    // it the world, the players and the mission's presentation.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3MatchResultSystem))]
    public sealed partial class C3MissionRuntimeSystem : SystemBase
    {
        private WorldBootstrap? bootstrap;
        private C3MissionBlueprint? blueprint;
        private C3NetworkTransportSystem? transport;
        private C3MatchPlayersServer? players;
        private C3MatchControlServer? control;
        private C3Scripting.C3ServerScripts? scripts;

        public bool IsActive => blueprint != null;
        internal bool IsTriggerActive(int index) => scripts?.MissionTriggerActive(index) == true;

        // The recorder takes these between ticks, after the script's call returned.
        public event Action? CheckpointSaveRequested;
        public event Action? CheckpointLoadRequested;

        internal ulong Tick => SystemAPI.GetSingleton<C3SimulationClock>().Tick;

        protected override void OnCreate() => CreateQueries();

        protected override void OnDestroy()
        {
            if (transport != null) transport.Unhandle(C3Packets.MissionDialogReply, OnDialogReply);
            if (players != null) players.Joined -= OnPlayerJoined;
            scripts = null;
        }

        internal void Configure(
            C3ServerSession session,
            WorldBootstrap worldBootstrap,
            C3NetworkTransportSystem serverTransport,
            C3MatchPlayersServer serverPlayers,
            C3MatchControlServer serverControl,
            int selectedDifficulty)
        {
            bootstrap = worldBootstrap;
            blueprint = worldBootstrap.Mission;
            if (blueprint == null) return;
            transport = serverTransport;
            players = serverPlayers;
            control = serverControl;
            transport.Handle(C3Packets.MissionDialogReply, OnDialogReply);
            players.Joined += OnPlayerJoined;
            // An offline mission's outcome is the mission's own.
            if (players.Roster.Players.Count == 1 &&
                World.GetExistingSystemManaged<C3ServerReplicationSystem>() is { } replication)
                replication.MissionAlone = true;

            scripts = C3Scripting.C3ServerScripts.ForMatch(session);
            scripts.StartMission(blueprint, selectedDifficulty, this);
            World.GetOrCreateSystemManaged<C3WorldScriptStateSystem>().Bind("mission", scripts.SaveMission, saved =>
            {
                scripts.LoadMission(saved);
                scripts.SyncMissionWorld(IsOnline());
            });
            scripts.SyncMissionWorld(IsOnline());
        }

        // The mission seats its AI once the match's bots are served.
        internal void SyncAiSeats() => scripts?.SyncMissionAi();

        protected override void OnUpdate()
        {
            if (blueprint == null || control?.IsPaused == true ||
                World.GetExistingSystemManaged<C3MatchResultSystem>()?.IsFinished == true) return;
            try
            {
                scripts!.StepMission(Seconds(), IsOnline());
            }
            finally
            {
                ForgetLiving();
            }
        }

        private float Seconds()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            return (float)clock.Tick / clock.TicksPerSecond;
        }

        // A battle with more than one player runs on; a mission alone pauses
        // for its dialogs.
        private bool IsOnline() => blueprint is { IsBattle: true } && players != null && players.Roster.Players.Count > 1;

        private void OnDialogReply(int peerId, in C3MissionDialogReply reply)
        {
            if (blueprint == null || players == null || !players.TryGetPlayer(peerId, out int rosterIndex) ||
                SeatOf(rosterIndex) is not { } slot) return;
            try
            {
                scripts!.ReplyMission((int)slot.Value, reply.QueryIndex, reply.ResultIndex, Seconds(), IsOnline());
            }
            finally
            {
                ForgetLiving();
            }
        }

        private void OnPlayerJoined(int rosterIndex)
        {
            if (blueprint == null || players == null) return;
            scripts!.MissionJoined(players.PeerFor(rosterIndex) ?? -1, SeatOf(rosterIndex) is { } slot ? (int)slot.Value : 0);
        }

        // The slot a roster player plays; none for a spectator.
        private PlayerSlotId? SeatOf(int rosterIndex)
        {
            C3RosterPlayer player = players!.Roster.Players[rosterIndex];
            return player.Kind == C3PlayerKind.Spectator || player.Controls.IsEmpty ? null : player.Controls.Primary;
        }

        internal IEnumerable<(PlayerSlotId Slot, bool Human)> Seats()
        {
            if (players == null) yield break;
            for (int index = 0; index < players.Roster.Players.Count; index++)
                if (SeatOf(index) is { } slot)
                    yield return (slot, players.Roster.Players[index].Kind == C3PlayerKind.Human);
        }

        internal void RequestCheckpointSave() => CheckpointSaveRequested?.Invoke();

        internal void RequestCheckpointLoad()
        {
            if (IsOnline()) throw new C3Lua.C3LuaException("A battle with other players reloads no checkpoint.");
            SetDialogPause(true);
            CheckpointLoadRequested?.Invoke();
        }

        internal void SetDialogPause(bool held)
        {
            if (control == null) return;
            held = held && !IsOnline();
            if (held)
            {
                World.GetExistingSystemManaged<C3ServerReplicationSystem>()?.PublishConstructionNow();
                World.GetExistingSystemManaged<C3Gameplay.C3ServerSettleSystemGroup>()?.Changed();
            }
            control.SetMissionDialogHold(held);
        }

        internal void CompleteCheckpointLoad(ulong? tick)
        {
            if (tick is { } saved) transport?.BroadcastOutOfBand(C3MissionMessageCodec.CheckpointLoadPacket(saved));
            else
            {
                SetDialogPause(false);
                Debug.LogError("The mission has no committed autosave to reload.");
            }
        }

        internal void ShowDialog(int slot, int peer, C3MissionDialogMessage dialog)
        {
            // What the dialog shows has replicated before it opens.
            if (dialog.Open) World.GetExistingSystemManaged<C3ServerReplicationSystem>()?.PublishConstructionNow();
            byte[] packet = C3MissionMessageCodec.DialogPacket(dialog);
            if (peer >= 0) transport?.SendOutOfBand(peer, packet);
            else Send(slot, packet);
        }

        internal void ReportAchievement(string tag)
        {
            C3AchievementFactSystem? facts = World.GetExistingSystemManaged<C3AchievementFactSystem>();
            if (facts == null) return;
            foreach ((PlayerSlotId slot, bool human) in Seats())
                if (human) facts.Report(slot, new C3AchievementFact(C3AchievementFactKind.MissionTag, tag));
        }

        internal void MoveCamera(int slot, float2 to, float seconds) =>
            Send(slot, C3MissionMessageCodec.CameraMovePacket(new C3MissionCameraMoveMessage(to, math.max(0f, seconds))));

        internal void Select(int slot, WorldEntityId[] units, bool clear)
        {
            var living = new List<WorldEntityId>();
            foreach (WorldEntityId id in units)
                if (Living().ContainsKey(id)) living.Add(id);
            Send(slot, C3MissionMessageCodec.SelectionPacket(new C3MissionSelectionMessage(clear, living)));
        }

        internal readonly struct Marker
        {
            public Marker(int index, int kind, string prop, float2 position, WorldEntityId[]? entities)
            {
                Index = index;
                Kind = kind;
                Prop = prop;
                Position = position;
                Entities = entities;
            }

            public int Index { get; }
            public int Kind { get; }
            public string Prop { get; }
            public float2 Position { get; }
            public WorldEntityId[]? Entities { get; }
        }

        internal void Publish(int slot, string table, string name, int difficulty, C3MissionObjectiveView[] objectives,
            Marker[] markers, C3MissionRevealView[] reveals, WorldEntityId[] unplayable)
        {
            Dictionary<WorldEntityId, LivingUnit> living = Living();
            var shown = new List<C3MissionMarkerView>();
            foreach (Marker marker in markers)
            {
                if (marker.Entities == null)
                    shown.Add(new C3MissionMarkerView(marker.Index, marker.Kind, marker.Prop, marker.Position, default));
                else
                    foreach (WorldEntityId id in marker.Entities)
                        if (living.ContainsKey(id)) shown.Add(new C3MissionMarkerView(marker.Index, marker.Kind, marker.Prop, default, id));
            }
            var standing = new List<WorldEntityId>();
            foreach (WorldEntityId id in unplayable)
                if (living.ContainsKey(id)) standing.Add(id);
            Send(slot, C3MissionMessageCodec.StatePacket(new C3MissionStateMessage(table, objectives, shown, reveals,
                standing, name, difficulty)));
        }

        // To the players of the slot, or to every one below 1.
        private void Send(int slot, byte[] packet)
        {
            if (transport == null) return;
            if (slot < 1 || players == null)
            {
                transport.BroadcastOutOfBand(packet);
                return;
            }
            for (int index = 0; index < players.Roster.Players.Count; index++)
                if (players.PeerFor(index) is int peer && SeatOf(index) is { } seat && seat.Value == (uint)slot)
                    transport.SendOutOfBand(peer, packet);
        }
    }
}
