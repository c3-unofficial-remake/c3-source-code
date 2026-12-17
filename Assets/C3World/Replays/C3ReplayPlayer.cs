// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Replication;
using Unity.Entities;

namespace C3World
{
    // A replay a viewer plays: a replay match, or the editor's replay played
    // in the editor's own client (C3InPlaceReplay). The replay window and
    // the video recorder play either.
    internal interface IC3ReplayPlayer
    {
        C3ReplayRecorderPart Recorder { get; }
        C3ClientSession Client { get; }
        ulong FirstTick { get; }
        ulong Tick { get; }
        ulong EndTick { get; }
        ushort TicksPerSecond { get; }
        bool IsPaused { get; }
        float Speed { get; }
        bool Finished { get; }
        bool Rebuilding { get; }
        double? SeekCheckpointProgress { get; }
        string? Failure { get; }
        bool IsLiveSpectator { get; }
        uint DelaySeconds { get; }
        string? StreamFailure { get; }
        PlayerSlotId Watched { get; }
        bool HidesFog { get; }
        IReadOnlyList<C3MatchFilePlayer> Players { get; }
        IReadOnlyDictionary<int, C3RecordedPlayerView> PlayerViews { get; }
        C3ReplayMinimapSamples? Minimap { get; }
        Task<C3ReplayMinimapSamples.Sample> ReadMinimap(C3ReplayMinimapSamples.Key key, bool background);
        // A country's view, its recorded camera and screen height, once
        // the playback reaches a tick, read ahead (C3ReplayPlayback.ReadPlayerCamera); null where
        // nothing is recorded ahead.
        Task<C3ReplayPlayback.ViewOf?>? ReadPlayerCamera(IReadOnlyList<C3ReplayPlayback.ViewOf> players, ulong since, ulong at,
            CancellationToken cancel);
        void Seek(ulong tick);
        void SetPaused(bool paused);
        void SetSpeed(float speed);
        void Watch(PlayerSlotId slot);
        void HideFog(bool hidden);
        // Its playback ended: it no longer moves its client.
        bool Closed { get; }
        event Action? SeekStarted;
        event Action<string>? SeekFailed;
        event Action<string>? Failed;
    }

    // A replay played in a client that has its own world already: the map
    // editor's, which watches its replay (C3EditorReplay) in place of its
    // server. The client's link to its server stays and carries nothing
    // meanwhile; the client's terrain starts as the replay's and follows
    // its terrain changes. Close hands the client back to its server's
    // link; the editor then brings its world back as Stop does.
    internal sealed class C3InPlaceReplay : IC3ReplayPlayer, IDisposable
    {
        private readonly C3ReplayPlayback playback;
        private readonly C3ReplayPlaybackSystem pacing = null!;
        private readonly C3ClientReplicationReceiveSystem receive;
        private readonly C3NetworkTransportSystem transport;
        private readonly C3NetworkTransportSystem serverTransport;
        private readonly C3InProcessPacketHook silence;
        private bool closed;
        // The side the client controlled before it watched.
        private readonly PlayerSlotId? controlled;

        // The replay's file, read as far as it can fail before a client
        // changes: a failure here leaves the editor as it was.
        internal static C3ReplayPlayback Open(string path, string working, C3ReplayRecorderPart? recorder = null)
        {
            C3ReplayPlayback playback = C3ReplayPlayback.Open(path, working, recorder: recorder);
            try
            {
                _ = playback.WorldTerrain ?? throw new InvalidDataException("The replay has no world terrain.");
                return playback;
            }
            catch
            {
                playback.Dispose();
                throw;
            }
        }

        // playback: the file as Open read it, which this then owns.
        // editorTerrain: the client's terrain to go back to if the replay
        // cannot start; the editor then resyncs it as after Close.
        // side: the country the editor controls, whose eyes, resources and
        // interface the replay starts with, as a player's are.
        internal C3InPlaceReplay(C3ReplayPlayback playback, C3ServerSession server, C3ClientSession client,
            WorldTerrainBlueprint editorTerrain, PlayerSlotId side = default)
        {
            Client = client;
            this.playback = playback;
            controlled = client.Players.ControlledSide;
            transport = client.World.GetExistingSystemManaged<C3NetworkTransportSystem>();
            serverTransport = server.World.GetExistingSystemManaged<C3NetworkTransportSystem>();
            receive = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            silence = new C3InProcessPacketHook { Decide = _ => C3InProcessPacketAction.Drop };
            WorldTerrainBlueprint replayTerrain = playback.WorldTerrain!;
            try
            {
                // What the server still sends goes nowhere; what the client
                // sends is dropped as a recording's client's is.
                serverTransport.SetInProcessPacketHook(silence);
                using (EntityQuery inbound = client.World.EntityManager.CreateEntityQuery(
                           ComponentType.ReadOnly<C3InboundNetworkPacket>()))
                    transport.RecycleInboundPackets(inbound);
                receive.ResetReplica();
                // The replay plays as a replay match's: time runs, and the
                // editor's own view of the world is off.
                client.SetEditorMode(false);
                client.SetPaused(false);
                // It watches as a replay's viewer: no selection or order of its own.
                client.Players.Spectate();
                // The replay starts on its world's terrain, whatever the editor's is now.
                C3TerrainPatchQueue.Of(client.World.EntityManager).Pending.Enqueue(C3ReplayTerrain.From(replayTerrain).Whole());
                playback.AttachInPlace(transport);
                foreach (C3MatchFilePlayer player in playback.Meta.players)
                    if (side.IsValid && player.slot == side.Value) playback.Watch(side);
                pacing = client.World.CreateSystemManaged<C3ReplayPlaybackSystem>();
                SimulationSystemGroup simulation = client.World.GetExistingSystemManaged<SimulationSystemGroup>();
                simulation.AddSystemToUpdateList(pacing);
                simulation.SortSystems();
                FirstTick = playback.DeliverInitial();
                pacing.Failed += _ => SetPaused(true);
                pacing.SeekFinished += () => SetPaused(IsPaused);
                pacing.Play(playback, FirstTick);
            }
            catch
            {
                // The client goes back as Close leaves it.
                Close(editorTerrain);
                throw;
            }
        }

        public C3ClientSession Client { get; }
        public C3ReplayRecorderPart Recorder => playback.Recorder;
        public ulong FirstTick { get; }
        public ulong Tick => pacing.Tick;
        public ulong EndTick => playback.EndTick;
        public ushort TicksPerSecond => playback.TicksPerSecond;
        public bool IsPaused { get; private set; }
        public float Speed { get; private set; } = C3MatchSpeeds.RealTime;
        public bool Finished => playback.Finished;
        public bool Rebuilding => Failure == null && (pacing.Rebuilding || !receive.IsReady);
        public double? SeekCheckpointProgress => playback.SeekCheckpointProgress;
        public string? Failure => pacing.Failure;
        public bool IsLiveSpectator => false;
        public uint DelaySeconds => 0;
        public string? StreamFailure => null;
        public PlayerSlotId Watched => playback.Watched;
        public bool HidesFog => playback.HidesFog;
        public IReadOnlyList<C3MatchFilePlayer> Players => playback.Meta.players;
        public IReadOnlyDictionary<int, C3RecordedPlayerView> PlayerViews => playback.PlayerViews;
        public C3ReplayMinimapSamples? Minimap => null;

        public Task<C3ReplayMinimapSamples.Sample> ReadMinimap(C3ReplayMinimapSamples.Key key, bool background) =>
            playback.ReadMinimap(key, background);

        public Task<C3ReplayPlayback.ViewOf?>? ReadPlayerCamera(IReadOnlyList<C3ReplayPlayback.ViewOf> players, ulong since, ulong at,
            CancellationToken cancel) => closed ? null : playback.ReadPlayerCamera(players, since, at, cancel);

        public bool Closed => closed;

        // Closed, the client is the editor's again: nothing here reaches it.
        public void Seek(ulong tick)
        {
            if (closed) return;
            if (Failure != null) return;
            tick = Math.Clamp(tick, FirstTick, EndTick);
            ulong from = Tick;
            SeekStarted?.Invoke();
            playback.Seek(tick);
            Client.SetPaused(true);
            pacing.Seek(playback, from, tick);
        }

        public void SetPaused(bool paused)
        {
            if (closed) return;
            paused |= Failure != null;
            Client.SetPaused(paused || pacing.Rebuilding);
            pacing.Paused = paused;
            IsPaused = paused;
        }

        public void SetSpeed(float speed)
        {
            if (closed) return;
            Client.SetSpeed(speed);
            Speed = speed;
        }

        public void Watch(PlayerSlotId slot) => playback.Watch(slot);
        public void HideFog(bool hidden) => playback.HideFog(hidden);

        public event Action? SeekStarted;

        public event Action<string>? SeekFailed
        {
            add => pacing.SeekFailed += value;
            remove => pacing.SeekFailed -= value;
        }

        public event Action<string>? Failed
        {
            add => pacing.Failed += value;
            remove => pacing.Failed -= value;
        }

        // The client stops playing: its link to the server carries again,
        // its replica waits for a snapshot and its terrain is the one given.
        internal void Close(WorldTerrainBlueprint terrain)
        {
            if (closed) return;
            closed = true;
            SimulationSystemGroup simulation = Client.World.GetExistingSystemManaged<SimulationSystemGroup>();
            if (pacing != null)
            {
                simulation.RemoveSystemFromUpdateList(pacing);
                Client.World.DestroySystemManaged(pacing);
            }
            // A paused replay holds the simulation off (C3ReplayPlaybackSystem.Paused).
            simulation.Enabled = true;
            Client.SetSpeed(C3MatchSpeeds.RealTime);
            playback.Dispose();
            // The server stays silent toward the client: the editor replaces
            // it, or the client joins it again as a new peer
            // (C3WorldFactory.RejoinOwn).
            transport.StopInPlacePlayback();
            receive.ResetReplica();
            C3TerrainPatchQueue queue = C3TerrainPatchQueue.Of(Client.World.EntityManager);
            queue.Pending.Clear();
            queue.Pending.Enqueue(C3ReplayTerrain.From(terrain).Whole());
            Client.Players.Resume(controlled);
        }

        public void Dispose()
        {
            playback.Dispose();
            silence.Dispose();
        }
    }
}
