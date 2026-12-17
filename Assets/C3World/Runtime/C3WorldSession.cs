// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using C3Navigation;
using C3Runtime;
using Unity.Entities;
using C3Replication;

namespace C3World
{
    public enum WorldSessionRole : byte
    {
        Server,
        Client
    }

    public enum WorldSessionState : byte
    {
        Prepared,
        Active,
        Disposed
    }

    public abstract class C3WorldSession : IAsyncDisposable
    {
        private World? world;

        private protected C3WorldSession(
            WorldSessionId sessionId,
            WorldSessionRole role,
            World ownedWorld)
        {
            if (!sessionId.IsValid)
            {
                throw new ArgumentException(
                    "The session ID is invalid.",
                    nameof(sessionId));
            }

            world = ownedWorld;
            if (!world.IsCreated)
            {
                throw new ArgumentException(
                    "The session world is not created.",
                    nameof(ownedWorld));
            }

            SessionId = sessionId;
            Role = role;
            State = WorldSessionState.Prepared;
        }

        public WorldSessionId SessionId { get; }
        public WorldSessionRole Role { get; }
        public WorldSessionState State { get; private set; }

        internal World World => world ?? throw new ObjectDisposedException(
            nameof(C3WorldSession));

        internal bool IsEditorMode => MatchTime(LiveWorld()).IsEditing != 0;

        internal void SetEditorMode(bool editing)
        {
            World ownedWorld = LiveWorld();
            C3MatchTime time = MatchTime(ownedWorld);
            time.IsEditing = editing ? (byte)1 : (byte)0;
            SetMatchTime(ownedWorld, time);
        }

        // simulate: a paused client that keeps simulating on the frozen
        // time, as a match's pause and the editor's Edit mode do, so what
        // the paused server sends still shows.
        internal void SetPaused(bool paused, bool simulate = false)
        {
            World ownedWorld = LiveWorld();
            C3MatchTime time = MatchTime(ownedWorld);
            time.IsPaused = paused ? (byte)1 : (byte)0;
            SetMatchTime(ownedWorld, time);
            using (EntityQuery elapsed = ownedWorld.EntityManager.CreateEntityQuery(
                       ComponentType.ReadWrite<C3MatchElapsedTime>()))
            {
                elapsed.SetSingleton(new C3MatchElapsedTime { ElapsedTime = ownedWorld.Time.ElapsedTime });
            }

            SimulationSystemGroup? simulation = ownedWorld
                .GetExistingSystemManaged<SimulationSystemGroup>();
            if (simulation != null)
            {
                // A client still loading keeps receiving, so it can join a
                // paused match (C3ServerPausedLoadingSystem). It keeps
                // running once loaded, on the frozen match time: its
                // presentation needs the simulation's transforms, and the
                // next pause change applies as usual.
                bool loading = ownedWorld.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>() is
                    { IsReady: false };
                simulation.Enabled = !paused || loading || simulate;
            }
        }

        // World time runs speed times faster than real time; see C3MatchTime.
        internal void SetSpeed(float speed)
        {
            if (!C3MatchSpeeds.IsValid(speed))
            {
                throw new ArgumentOutOfRangeException(nameof(speed));
            }

            World ownedWorld = LiveWorld();
            C3MatchTime time = MatchTime(ownedWorld);
            time.Speed = speed;
            SetMatchTime(ownedWorld, time);
            if (Role == WorldSessionRole.Server)
            {
                using EntityQuery clock = ownedWorld.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3SimulationClock>());
                ownedWorld.MaximumDeltaTime = ServerMaximumDeltaTime(
                    clock.GetSingleton<C3SimulationClock>().TicksPerSecond, speed);
            }
        }

        // The fixed-rate manager runs at most two ticks per frame at any
        // speed; a longer frame is caught up over the following frames.
        internal static float ServerMaximumDeltaTime(ushort ticksPerSecond, float speed) =>
            2f * speed / ticksPerSecond;

        private World LiveWorld()
        {
            if (State == WorldSessionState.Disposed)
            {
                throw new ObjectDisposedException(nameof(C3WorldSession));
            }

            return World;
        }

        private static C3MatchTime MatchTime(World world)
        {
            using EntityQuery query = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3MatchTime>());
            return query.GetSingleton<C3MatchTime>();
        }

        private static void SetMatchTime(World world, C3MatchTime time)
        {
            using EntityQuery query = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadWrite<C3MatchTime>());
            query.SetSingleton(time);
        }

        internal void Activate()
        {
            if (State != WorldSessionState.Prepared)
            {
                throw new InvalidOperationException(
                    $"Cannot activate a session in state {State}.");
            }

            if (world == null || !world.IsCreated)
            {
                throw new ObjectDisposedException(nameof(C3WorldSession));
            }

            if (!ScriptBehaviourUpdateOrder.IsWorldInCurrentPlayerLoop(world))
            {
                ScriptBehaviourUpdateOrder.AppendWorldToCurrentPlayerLoop(world);
            }

            State = WorldSessionState.Active;
        }

        internal void UpdatePrepared()
        {
            if (State != WorldSessionState.Prepared)
            {
                throw new InvalidOperationException(
                    $"Cannot update a prepared session in state {State}.");
            }

            if (world == null || !world.IsCreated)
            {
                throw new ObjectDisposedException(nameof(C3WorldSession));
            }

            world.GetExistingSystemManaged<InitializationSystemGroup>()?.Update();
            world.GetExistingSystemManaged<SimulationSystemGroup>()?.Update();
            world.EntityManager.CompleteAllTrackedJobs();
        }

        // The world goes at once, on the calling thread; the task completes
        // once what outlives it, a recording's last writes, is done. It
        // needs no main thread to complete, so a quit may block on it.
        public ValueTask DisposeAsync()
        {
            if (closed != null) return new ValueTask(closed);

            // A script's failure callback can ask to close the same session.
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            closed = completion.Task;
            _ = CompleteDisposal();
            return new ValueTask(closed);

            async Task CompleteDisposal()
            {
                try
                {
                    await DisposeOwnedWorld().ConfigureAwait(false);
                    completion.SetResult(true);
                }
                catch (OperationCanceledException exception)
                {
                    completion.TrySetCanceled(exception.CancellationToken);
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            }
        }

        private Task? closed;

        private Task DisposeOwnedWorld()
        {
            Task finishing = Task.CompletedTask;
            World? ownedWorld = world;
            world = null;
            State = WorldSessionState.Disposed;
            Exception? failure = null;
            bool releaseAttempted = false;
            if (ownedWorld != null && ownedWorld.IsCreated)
            {
                try
                {
                    if (ScriptBehaviourUpdateOrder.IsWorldInCurrentPlayerLoop(
                            ownedWorld))
                    {
                        ScriptBehaviourUpdateOrder.RemoveWorldFromCurrentPlayerLoop(
                            ownedWorld);
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                try
                {
                    ownedWorld.EntityManager.CompleteAllTrackedJobs();
                }
                catch (Exception exception)
                {
                    failure = Combine(failure, exception);
                }

                try
                {
                    // A bot's think reads the navigation map and the terrain
                    // on a worker: the workers end before either is freed.
                    ownedWorld.GetExistingSystemManaged<C3Bot.C3BotSystem>()?.StopThinking();
                }
                catch (Exception exception)
                {
                    failure = Combine(failure, exception);
                }

                releaseAttempted = true;
                try
                {
                    finishing = ReleaseOwnedResources();
                }
                catch (Exception exception)
                {
                    failure = Combine(failure, exception);
                }

                if (ReferenceEquals(
                        Unity.Entities.World.DefaultGameObjectInjectionWorld,
                        ownedWorld))
                {
                    Unity.Entities.World.DefaultGameObjectInjectionWorld = null!;
                }

                try
                {
                    ownedWorld.Dispose();
                }
                catch (Exception exception)
                {
                    failure = Combine(failure, exception);
                }
            }

            if (!releaseAttempted)
            {
                try
                {
                    finishing = ReleaseOwnedResources();
                }
                catch (Exception exception)
                {
                    failure = Combine(failure, exception);
                }
            }

            return Finish(finishing, failure);
        }

        private static async Task Finish(Task finishing, Exception? failure)
        {
            try
            {
                await finishing.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = Combine(failure, exception);
            }

            if (failure != null)
            {
                throw failure;
            }
        }

        private static Exception Combine(Exception? current, Exception next) =>
            current == null ? next : new AggregateException(current, next);

        // What it returns finishes after the world is gone.
        protected virtual Task ReleaseOwnedResources() => Task.CompletedTask;
    }

    public sealed class C3ServerSession : C3WorldSession
    {
        private C3NavigationMapInstance? navigationMap;
        private C3MatchPlayersServer? players;
        private C3MatchControlServer? control;
        private C3DebugServer? debug;
        private C3WorldEditingServer? editing;
        private C3ReplayRecorder? recorder;
        private C3SpectatorStreamServerSystem? spectatorStream;
        private C3ServerTickLog? tickLog;
        private Action? onTerrainChanged;

        internal C3ServerSession(
            WorldSessionId sessionId,
            World world,
            WorldBootstrap bootstrap,
            C3ServerOptions? options = null,
            CanonicalWorldGenesis? worldGenesis = null)
            : base(sessionId, WorldSessionRole.Server, world)
        {
            Bootstrap = bootstrap;
            Options = options ?? new C3ServerOptions();
            WorldGenesis = worldGenesis ?? bootstrap.Baseline;
        }

        internal C3ServerOptions Options { get; }
        internal IC3ServerMatchReport? Reporting { get; set; }

        // The match's one server script runtime,
        // which goes with the match.
        internal C3Scripting.C3ServerScripts? Scripts { get; private set; }

        internal void AdoptScripts(C3Scripting.C3ServerScripts scripts)
        {
            if (Scripts != null)
                throw new InvalidOperationException("The match already runs a server script runtime.");
            Scripts = scripts;
        }

        internal void EnableTickLog() => tickLog!.LogToConsole = true;
        internal void StartPerformance() => tickLog?.StartPerformance();

        internal void CollectTickTimings()
        {
            if (tickLog != null) return;
            SimulationSystemGroup simulation = World.GetExistingSystemManaged<SimulationSystemGroup>();
            tickLog = new C3ServerTickLog(simulation.RateManager, World, Options.ProfileSystems, Options.SystemsReport);
            simulation.RateManager = tickLog;
            var logging = World.GetOrCreateSystemManaged<C3ServerTickLogSystem>();
            logging.Log = tickLog;
            World.GetExistingSystemManaged<InitializationSystemGroup>().AddSystemToUpdateList(logging);
        }

        internal WorldBootstrap Bootstrap { get; }

        // The match's rules as they are now (C3Rules.Live); the start rules
        // until materialization gives the world its own.
        internal C3MatchRules Rules
        {
            get
            {
                EntityManager entities = World.EntityManager;
                using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MatchRuleSet>());
                return query.IsEmptyIgnoreFilter ? Bootstrap.StartRules : C3Rules.Live(entities, query);
            }
        }

        // The genesis of the world its source opened, which the world
        // file's object records pair with. A continued server materializes
        // the snapshot's genesis instead (Bootstrap): only the entities it
        // kept, then its saved buildings.
        internal CanonicalWorldGenesis WorldGenesis { get; }

        public C3MatchPlayersServer Players => players ??
            throw new InvalidOperationException("The server session has no players.");

        public C3MatchControlServer Control => control ??
            throw new InvalidOperationException("The server session has no match control.");

        public C3DebugServer Debug => debug ??
            throw new InvalidOperationException("The server session has no debug endpoint.");

        internal void AttachMatchControl(
            C3MatchPlayersServer matchPlayers,
            C3MatchControlServer matchControl,
            C3DebugServer debugServer,
            bool replacing)
        {
            players = matchPlayers;
            editing = C3WorldEditingServer.Start(this, World.GetExistingSystemManaged<C3NetworkTransportSystem>(), replacing);
            control = matchControl;
            debug = debugServer;
        }

        // The archive this server records its match to, if it records.
        public string? ReplayPath => recorder?.Path;

        internal void AttachRecorder(C3ReplayRecorder replayRecorder) => recorder = replayRecorder;
        internal void AttachSpectatorStream(C3SpectatorStreamServerSystem stream) => spectatorStream = stream;
        internal C3SpectatorStreamServerSystem? SpectatorStream => spectatorStream;
        internal C3ReplayRecorder? Recorder => recorder;

        internal C3WorldEditingServer Editing => editing ??
            throw new InvalidOperationException("The server session has no editing.");

        internal void WaitUntilRecorded() => recorder?.WaitUntilWritten();

        // The host's process left; the server's
        // autosave goes on.
        internal void HostLeft() => Control.HostLeft();

        internal void WatchTerrain(Action handler)
        {
            UnwatchTerrain();
            onTerrainChanged = handler;
            Options.Map.TerrainChanged += handler;
        }

        internal void UnwatchTerrain()
        {
            if (onTerrainChanged == null) return;
            Options.Map.TerrainChanged -= onTerrainChanged;
            onTerrainChanged = null;
        }

        internal void AttachNavigation(C3NavigationMapInstance instance)
        {
            if (navigationMap != null)
            {
                throw new InvalidOperationException(
                    "The server session already owns navigation state.");
            }

            navigationMap = instance;
        }

        protected override Task ReleaseOwnedResources()
        {
            Task recorded;
            try
            {
                UnwatchTerrain();
                Reporting?.Dispose();
                tickLog?.Dispose();
                // Stop spectator readers before closing or deleting the recording.
                spectatorStream?.Stop();
                spectatorStream = null;
                recorded = RecordedAsync(recorder, Reporting);
                recorder = null;
            }
            finally
            {
                // The recorder's last autosave keeps the scripts' state.
                C3Scripting.C3ServerScripts? scripts = Scripts;
                Scripts = null;
                scripts?.EndMatch();
            }
            control?.Dispose();
            players?.Dispose();
            debug?.Dispose();
            editing?.Dispose();
            navigationMap?.Destroy();
            navigationMap = null;
            return recorded;
        }

        // The report hashes the file once the recorder let it go.
        private static async Task RecordedAsync(C3ReplayRecorder? recorder, IC3ServerMatchReport? reporting)
        {
            if (recorder == null) return;
            await recorder.CloseAsync().ConfigureAwait(false);
            if (System.IO.File.Exists(recorder.Path)) reporting?.Recorded(recorder.Path);
        }
    }

    public sealed class C3ClientSession : C3WorldSession
    {
        private readonly C3NetworkTransportSystem clientTransport;

        private C3ClientSession(WorldSessionId sessionId, World world)
            : base(sessionId, WorldSessionRole.Client, world) =>
            clientTransport = world.GetExistingSystemManaged<C3NetworkTransportSystem>();

        // The client's parts, built and hooked on world's transport. On a
        // failure the caller disposes world, and the hooks with it.
        internal static C3ClientSession Start(WorldSessionId sessionId, World world, C3JoinCredential credential,
            string working)
        {
            var session = new C3ClientSession(sessionId, world);
            C3NetworkTransportSystem transport = session.clientTransport;
            try
            {
                session.Commands = new PlayerCommandGateway(world, () => session.State == WorldSessionState.Active);
                session.Control = C3MatchControlClient.Start(session, transport);
                session.Players = C3MatchPlayersClient.Start(session, transport, credential);
                session.PlayerView = new C3ClientPlayerView(session);
                session.Commands.Submitted += request => session.PlayerView.Input(C3PlayerInputKind.Command, requestId: request);
                session.Debug = C3DebugClient.Start(transport);
                session.Editing = C3WorldEditingClient.Start(session, transport);
                session.RemoteSave = C3RemoteSaveClient.Start(transport, working);
                session.Mission = C3MissionClient.Start(transport);
                transport.Handle(C3Packets.LivePlayerView, session.OnLivePlayerView);
                return session;
            }
            catch
            {
                session.ReleaseOwnedResources().GetAwaiter().GetResult();
                throw;
            }
        }

        private void OnLivePlayerView(int peerId, in C3PlayerViewSample sample) => ApplyLivePlayerView(sample);

        // The client keeps its world and takes its state from a replaced
        // server: what the old one sent and what went to it are dropped,
        // match-only state (results, fog reveal, side override, chat) is
        // cleared, and its replica waits for a snapshot as a seeking replay's
        // does, keeping drawn what it still holds.
        internal void SwitchSource()
        {
            EntityManager entities = World.EntityManager;
            using (EntityQuery inbound = entities.CreateEntityQuery(ComponentType.ReadOnly<C3InboundNetworkPacket>()))
                clientTransport.RecycleInboundPackets(inbound);
            using (EntityQuery outbound = entities.CreateEntityQuery(ComponentType.ReadOnly<C3OutboundNetworkPacket>()))
                entities.DestroyEntity(outbound);
            World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().ResetReplica();
            C3TerrainPatchQueue.Of(entities).Pending.Clear();
            Editing.ResetForSourceSwitch();
            Players.ResetForSourceSwitch();
            Control.ClearChat();
        }

        public PlayerCommandGateway Commands { get; private set; } = null!;
        public C3ClientPlayerView PlayerView { get; private set; } = null!;
        // The recorded player a replay or live spectator follows; their interface draws from it.
        public C3RecordedPlayerView? Followed { get; set; }
        // The side the followed player plays.
        public PlayerSlotId FollowedSlot { get; set; }
        // External delayed spectator chat: isolated from players' match chat.
        internal Action<string>? SpectatorChatSender { get; set; }
        internal event Action<C3SpectatorChat>? SpectatorChatReceived;
        internal void RaiseSpectatorChat(C3SpectatorChat message) => SpectatorChatReceived?.Invoke(message);
        // Live player view tracks forwarded to in-room spectators.
        private readonly Dictionary<int, C3RecordedPlayerView> livePlayerViews = new();
        public IReadOnlyDictionary<int, C3RecordedPlayerView> LivePlayerViews => livePlayerViews;
        internal void ApplyLivePlayerView(in C3PlayerViewSample sample) =>
            C3PlayerViewCodec.Apply(livePlayerViews, sample);
        public C3MatchControlClient Control { get; private set; } = null!;
        internal IC3ClientMatchReport? Reporting { get; set; }
        public C3MatchPlayersClient Players { get; private set; } = null!;
        public C3DebugClient Debug { get; private set; } = null!;
        // The match's client runtime while it is presented (C3PresentationAttachment).
        internal C3Scripting.C3ClientScripts? Scripts { get; set; }
        internal C3ClientPerformanceSystem? Performance { get; set; }
        public C3WorldEditingClient Editing { get; private set; } = null!;
        public C3RemoteSaveClient RemoteSave { get; private set; } = null!;
        public C3MissionClient Mission { get; private set; } = null!;

        // The slots this client commands; empty for a spectator and until
        // the join is accepted.
        public C3ControlSet ControlledSlots => Players.ControlledSlots;

        // The first controlled slot (HUD resources and colours); invalid for
        // a spectator and until the join is accepted.
        public PlayerSlotId PrimarySlot => Players.PrimarySlot;

        // Every country and player of the match with its connected state.
        public C3RosterView Roster => Players.Roster;

        protected override Task ReleaseOwnedResources()
        {
            // Also undoes a Start that failed part way, so a part may be missing.
            clientTransport.Unhandle(C3Packets.LivePlayerView, OnLivePlayerView);
            Performance?.Finish();
            Reporting?.Dispose();
            Control?.Dispose();
            Players?.Dispose();
            Debug?.Dispose();
            Editing?.Dispose();
            RemoteSave?.Dispose();
            Mission?.Dispose();
            return Task.CompletedTask;
        }

        public C3ReplicaBootstrap? Bootstrap =>
            State == WorldSessionState.Disposed
                ? null
                : World.GetExistingSystemManaged<C3ClientContentStreamingSystem>()
                    ?.Bootstrap;
        public C3MatchRules? LiveRules => Editing.Fog?.Rules;
        public bool CheatsEnabled => LiveRules?.Cheats ?? Bootstrap?.Cheats ?? false;
        public bool PatrolEnabled => LiveRules?.Patrol ?? Bootstrap?.Patrol ?? false;
    }
}
