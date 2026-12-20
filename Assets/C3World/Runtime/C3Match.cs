// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Net;
using C3Lobby;
using C3Replication;

namespace C3World
{
    public enum C3MatchState : byte
    {
        Preparing,
        Ready,
        Activating,
        Active,
        Stopping,
        Disposed
    }

    internal enum C3MatchMissionKind
    {
        Campaign,
        Battle
    }

    // A campaign's mission or a historical battle, by the name the player
    // picked it under.
    internal sealed class C3MatchMission
    {
        public C3MatchMission(C3MatchMissionKind kind, string name)
        {
            Kind = kind;
            Name = name;
        }

        public C3MatchMissionKind Kind { get; }
        public string Name { get; }
    }

    public abstract class C3Match : IAsyncDisposable
    {
        private readonly C3WorldSession[] sessions;
        private readonly IReadOnlyList<C3WorldSession> sessionView;
        private readonly C3PresentationAttachment? presentation;

        private protected C3Match(
            MatchId matchId,
            C3PresentationAttachment? ownedPresentation,
            params C3WorldSession[] ownedSessions)
        {
            if (!matchId.IsValid)
            {
                throw new ArgumentException(
                    "The match ID is invalid.",
                    nameof(matchId));
            }

            if (ownedSessions.Length == 0)
            {
                throw new ArgumentException(
                    "A match must own at least one world session.",
                    nameof(ownedSessions));
            }

            sessions = new C3WorldSession[ownedSessions.Length];
            HashSet<WorldSessionId> sessionIds = new();
            for (int index = 0; index < ownedSessions.Length; index++)
            {
                C3WorldSession session = ownedSessions[index];
                if (!sessionIds.Add(session.SessionId))
                {
                    throw new ArgumentException(
                        $"Session {session.SessionId} is duplicated.",
                        nameof(ownedSessions));
                }

                sessions[index] = session;
            }

            MatchId = matchId;
            presentation = ownedPresentation;
            sessionView = Array.AsReadOnly(sessions);
            State = C3MatchState.Preparing;
        }

        public MatchId MatchId { get; }
        public C3MatchState State { get; private set; }

        internal bool IsLocalPlay => this is OfflineMatch or ServerProcessMatch { Local: true };

        private int openPauseOverlays;
        private protected bool HasPauseOverlay => openPauseOverlays != 0;

        internal void SetPauseOverlayOpen(bool open)
        {
            if (State != C3MatchState.Active) return;
            bool held = HasPauseOverlay;
            openPauseOverlays += open ? 1 : -1;
            if (held != HasPauseOverlay) SetPauseOverlayHold(HasPauseOverlay);
        }

        private protected virtual void SetPauseOverlayHold(bool held) { }

        // The archive this match's server records to on this machine; null
        // when nothing here records it.
        public string? ReplayPath { get; internal set; }
        public IReadOnlyList<C3WorldSession> Sessions => sessionView;

        // previous closes behind next: the match's own close waits for it.
        private protected void ReplaceSession(C3WorldSession previous, C3WorldSession next) =>
            sessions[Array.IndexOf(sessions, previous)] = next;

        // A session the match let go closes behind it: the match's own close
        // waits for it, and nobody else does.
        private protected void Retire(C3WorldSession previous) =>
            replaced.Add(previous.DisposeAsync().AsTask(), awaited: false);

        private readonly C3PendingCloses replaced = new();

        public C3PresentationAttachment? Presentation => presentation;
        internal string PerformanceMap { get; set; } = "unknown";
        // A generated match's setup, which names its map by size and shape.
        internal C3MatchSetup? GeneratedSetup { get; set; }
        // The campaign mission or historical battle this match plays, set by
        // the launch that starts one; null for any other match.
        internal C3MatchMission? Mission { get; set; }

        internal void MarkReady()
        {
            Transition(C3MatchState.Preparing, C3MatchState.Ready);
        }

        internal void ActivateSessions()
        {
            if (State != C3MatchState.Ready)
            {
                throw new InvalidOperationException(
                    $"Cannot activate a match in state {State}.");
            }

            try
            {
                foreach (C3WorldSession session in sessions)
                {
                    session.Activate();
                }

                State = C3MatchState.Activating;
            }
            catch (Exception activationFailure)
            {
                Exception? teardownFailure = null;
                for (int index = sessions.Length - 1; index >= 0; index--)
                {
                    try
                    {
                        sessions[index].DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    catch (Exception exception)
                    {
                        teardownFailure ??= exception;
                    }
                }

                try
                {
                    ReleaseOwnedResources();
                }
                catch (Exception exception)
                {
                    teardownFailure ??= exception;
                }

                State = teardownFailure == null
                    ? C3MatchState.Disposed
                    : C3MatchState.Stopping;
                if (teardownFailure != null)
                {
                    throw new AggregateException(
                        "Match activation and teardown both failed.",
                        activationFailure,
                        teardownFailure);
                }

                throw;
            }
        }

        internal void ActivatePresentation()
        {
            if (State != C3MatchState.Activating)
            {
                throw new InvalidOperationException(
                    $"Cannot activate presentation while match is {State}.");
            }

            presentation?.Activate();
            State = C3MatchState.Active;
            foreach (C3WorldSession session in sessions)
            {
                C3Runtime.C3MatchPerformance.Start(this, session, presentation?.Map?.Name ?? PerformanceMap);
            }
        }

        // Its presentation and worlds go at once, on the calling thread; the
        // task completes once what outlives them, its recording's last
        // writes, is done. It needs no main thread to complete, so a quit
        // may block on it.
        public ValueTask DisposeAsync() => new(Close());

        private Task Close()
        {
            if (closed != null) return closed;
            if (State == C3MatchState.Disposed) return Task.CompletedTask;
            UnityEngine.Debug.Log($"C3 match: unloading map={C3Runtime.C3PerformanceEnvironment.Field(PerformanceMap)} {C3Runtime.C3LogClock.Now}");
            BeforeDispose();
            foreach (C3WorldSession session in sessions)
                if (session is C3ClientSession client && client.State != WorldSessionState.Disposed)
                    client.World.GetExistingSystemManaged<C3Runtime.C3ClientPerformanceSystem>()?.Finish();
            State = C3MatchState.Stopping;
            var finishing = new List<Task>(sessions.Length + 1);
            Exception? firstFailure = null;
            if (presentation != null)
            {
                try
                {
                    finishing.Add(presentation.DisposeAsync().AsTask());
                }
                catch (Exception exception)
                {
                    firstFailure = exception;
                }
            }

            for (int index = sessions.Length - 1; index >= 0; index--)
                finishing.Add(sessions[index].DisposeAsync().AsTask());
            finishing.Add(replaced.All());

            try
            {
                ReleaseOwnedResources();
            }
            catch (Exception exception)
            {
                firstFailure ??= exception;
            }

            if (firstFailure == null) State = C3MatchState.Disposed;
            // Its worlds are gone; its files may still be finishing.
            UnityEngine.Debug.Log($"C3 match: unloaded {C3Runtime.C3LogClock.Now}");
            return closed = Finish(finishing, firstFailure);
        }

        private Task? closed;

        private static async Task Finish(List<Task> finishing, Exception? firstFailure)
        {
            foreach (Task task in finishing)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    firstFailure ??= exception;
                }
            }

            if (firstFailure != null) throw firstFailure;
        }

        // Runs once before the presentation and sessions are disposed.
        private protected virtual void BeforeDispose()
        {
        }

        // Runs once after the sessions are disposed.
        private protected virtual void ReleaseOwnedResources()
        {
        }

        private void Transition(C3MatchState expected, C3MatchState next)
        {
            if (State != expected)
            {
                throw new InvalidOperationException(
                    $"Cannot move a match from {State} to {next}.");
            }

            State = next;
        }
    }

    public sealed class OfflineMatch : C3Match
    {
        internal OfflineMatch(
            MatchId matchId,
            C3ServerSession server,
            C3ClientSession client,
            C3PresentationAttachment? presentation)
            : base(matchId, presentation, server, client)
        {
            Server = server;
            Client = client;
            // The editor edits the server it runs in process directly.
            client.Editing.Server = () => Server;
        }

        public C3ServerSession Server { get; private set; }
        public C3ClientSession Client { get; }

        public bool IsPaused => Server.Control.IsPaused;

        public bool PlayerPaused => (Server.Control.Holds & C3PauseHolds.Player) != 0;

        private protected override void SetPauseOverlayHold(bool held) => Server.Control.SetOverlayHold(held);

        // The editor's Play→Edit: a server built from the snapshot, as
        // Continue builds one, takes this one's place. The client keeps its
        // world, presentation and camera: its replica waits for a snapshot
        // as a seeking replay's does, keeping drawn what it still holds, and
        // it joins the new server in process, which sends that snapshot
        // without the bootstrap the client already holds.
        // moved: true once the client left this server, false if a failure
        // joined it back; past true without false the previous is lost.
        internal async ValueTask ReplaceServerAsync(C3WorldSnapshot snapshot, CancellationToken cancellationToken,
            Action<bool>? moved = null)
        {
            if (State != C3MatchState.Active)
                throw new InvalidOperationException($"Cannot replace the server of a match in state {State}.");
            origin ??= Server.Bootstrap;
            C3ServerSession previous = Server;
            // A mission dialog's hold comes again from its mission.
            bool paused = PlayerPaused;
            bool left = false;
            try
            {
                (C3ServerSession next, _) = await C3WorldFactory.ReplaceServerAsync(MatchId, previous, Client, origin,
                    snapshot, cancellationToken, () =>
                    {
                        if (State != C3MatchState.Active) throw new ObjectDisposedException(nameof(OfflineMatch));
                        if (Server != previous) throw new InvalidOperationException("The match's server changed during replacement.");
                    }, movedFromPrevious =>
                    {
                        left = movedFromPrevious;
                        moved?.Invoke(movedFromPrevious);
                    });
                ReplaceSession(previous, next);
                Server = next;
                ReplayPath = null;
                try
                {
                    next.Activate();
                    if (paused) next.Control.SetPaused(true);
                    if (HasPauseOverlay) next.Control.SetOverlayHold(true);
                    if (editing) Edit(true);
                    C3Runtime.C3MatchPerformance.Start(this, next, Presentation?.Map?.Name ?? PerformanceMap);
                }
                finally
                {
                    // Its recording finishes behind the next server.
                    Retire(previous);
                }
            }
            catch (Exception failure) when (left && State == C3MatchState.Active)
            {
                try { await DisposeAsync(); }
                catch (Exception disposal) { throw new AggregateException(failure, disposal); }
                throw;
            }
        }

        // The bootstrap the match opened with, which every replaced server
        // continues from.
        private WorldBootstrap? origin;

        public void SetPaused(bool paused)
        {
            if (State == C3MatchState.Disposed)
            {
                throw new ObjectDisposedException(nameof(OfflineMatch));
            }

            if (State != C3MatchState.Active)
            {
                throw new InvalidOperationException(
                    $"Cannot pause a match in state {State}.");
            }

            Server.Control.SetPaused(paused);
        }

        // The editor's Edit mode: the server runs no ticks and applies edits
        // between them (C3ServerPausedLoadingSystem); the client keeps
        // simulating on the frozen time, so they show.
        // A ready match takes it before it activates (C3MatchRuntime).
        public void SetEditing(bool editing)
        {
            if (State is not (C3MatchState.Ready or C3MatchState.Active))
                throw new InvalidOperationException($"Cannot edit a match in state {State}.");
            this.editing = editing;
            Edit(editing);
        }

        private bool editing;

        private void Edit(bool editing)
        {
            Server.SetEditorMode(editing);
            Client.SetEditorMode(editing);
            // Play runs, even after a Play left paused.
            if (!editing && !Server.Control.HoldingStart) Server.Control.SetPaused(false);
            Server.Control.SetEditingHold(editing);
            // The client hears the pause from match control too, but after
            // a server swap its control still holds the old server's state
            // and would take an unchanged one for no change.
            Client.SetPaused(Server.Control.IsPaused, simulate: true);
            if (editing) Server.World.GetExistingSystemManaged<C3Gameplay.C3ServerSettleSystemGroup>()?.Changed();
        }
    }

    public sealed class DedicatedServerMatch : C3Match
    {
        internal DedicatedServerMatch(
            MatchId matchId,
            C3ServerSession server,
            ushort port)
            : base(matchId, null, server)
        {
            Server = server;
            Port = port;
        }

        public C3ServerSession Server { get; }

        // The bound listen port.
        public ushort Port { get; }

        // Pauses the server and tells every client, like a Pause message.
        public void SetPaused(bool paused)
        {
            if (State != C3MatchState.Active)
            {
                throw new InvalidOperationException(
                    $"Cannot pause a match in state {State}.");
            }

            Server.Control.SetPaused(paused);
        }
    }

    // A local match whose server runs in a child process. The match owns the child, except that a host leaving
    // a match others still play leaves them its server.
    public sealed class ServerProcessMatch : C3Match
    {
        private readonly C3ServerProcess process;
        private bool stopsServer;
        private bool leftServer;
        private readonly TaskCompletionSource<string?> end = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly C3NetworkTransportSystem transport;

        private ServerProcessMatch(
            MatchId matchId,
            C3ClientSession client,
            C3PresentationAttachment? presentation,
            C3ServerProcess process)
            : base(matchId, presentation, client)
        {
            Client = client;
            this.process = process;
            transport = client.World
                .GetExistingSystemManaged<C3NetworkTransportSystem>();
        }

        // The match watches its server's connection, its end and its exit.
        internal static ServerProcessMatch Start(
            MatchId matchId,
            C3ClientSession client,
            C3PresentationAttachment? presentation,
            C3ServerProcess process)
        {
            var match = new ServerProcessMatch(matchId, client, presentation, process);
            match.transport.ServerDisconnected += match.OnServerDisconnected;
            client.Control.MatchEnded += match.OnMatchEnded;
            _ = match.ObserveExitAsync();
            return match;
        }

        public C3ClientSession Client { get; }

        // The world this client loaded from its child.
        internal IWorldSource? Source { get; set; }
        public int ServerProcessId => process.Id;

        // This machine's own match: its server takes no one else.
        public bool Local => process.Local;

        // The server's pause state, which the client world follows.
        public bool IsPaused => Client.Control.IsPaused;

        private protected override void SetPauseOverlayHold(bool held) => process.SendOverlayHold(held);

        // Players besides this one connected to its server, which plays on
        // for them when this player leaves, unless it stops it.
        public int OthersPlaying => process.OutlivesParent ?Math.Max(0, process.Players.Connected - 1) : 0;

        // Leaving ends the match for everyone.
        public void StopServer() => stopsServer = true;

        // Where this player gets back to a server that plays on without it: its port on this machine, or online
        // its peer identity; null for a server that ends with this player.
        public NetworkConnectEndpoint? RejoinServer => !process.OutlivesParent || process.Port == 0 ? null
            : process.PeerIdentity.Length != 0 ? new NetworkConnectEndpoint(process.PeerIdentity, process.Port)
            : NetworkConnectEndpoint.Loopback(process.Port);

        // Completes once the child has exited, also after this player left it.
        public Task ServerExited => process.Exited;

        // See C3ServerProcess.StoppedUnexpectedly.
        public bool ServerStoppedUnexpectedly => process.StoppedUnexpectedly;

        // Completes with a failure message when the server ends the match, the
        // child exits or the connection drops, or with null when the match is
        // released first.
        public Task<string?> Ended => end.Task;

        // Asks the server to pause or resume; IsPaused follows its answer.
        public void SetPaused(bool paused)
        {
            if (State != C3MatchState.Active)
            {
                throw new InvalidOperationException(
                    $"Cannot pause a match in state {State}.");
            }

            Client.Control.RequestPaused(paused);
        }

        private protected override void BeforeDispose()
        {
            end.TrySetResult(null);
            Client.Reporting?.Left(C3MatchLeft.Left);
            leftServer = !stopsServer && OthersPlaying > 0;
            if (leftServer)
            {
                UnityEngine.Debug.Log($"C3 server process {process.Id} plays on for {OthersPlaying} other players.");
            }
            else if (Client.State != WorldSessionState.Disposed)
            {
                Client.Control.RequestShutdown("The player left the match.");
            }
        }

        private protected override void ReleaseOwnedResources()
        {
            transport.ServerDisconnected -= OnServerDisconnected;
            Client.Control.MatchEnded -= OnMatchEnded;
            end.TrySetResult(null);
            if (leftServer) process.Release();
            else process.Dispose();
        }

        private async Task ObserveExitAsync()
        {
            if (end.TrySetResult(await process.Exited))
            {
                Client.Reporting?.Left(C3MatchLeft.HostGone);
            }
        }

        private void OnMatchEnded(string reason)
        {
            if (end.TrySetResult($"The server ended the match: {reason}\n{process.LastOutput()}"))
            {
                Client.Reporting?.Left(C3MatchLeft.HostGone);
            }
        }

        private void OnServerDisconnected(string reason)
        {
            if (end.TrySetResult($"The connection to the server process was lost ({reason}).\n" + process.LastOutput()))
            {
                Client.Reporting?.Left(process.Exited.IsCompleted ? C3MatchLeft.HostGone : C3MatchLeft.LostConnection);
            }
        }
    }

    // A client of a server in another process or on another machine: a LAN
    // joiner. Leaving only disconnects.
    public sealed class RemoteClientMatch : C3Match
    {
        private readonly TaskCompletionSource<string?> end = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly C3NetworkTransportSystem transport;

        private RemoteClientMatch(
            MatchId matchId,
            C3ClientSession client,
            C3PresentationAttachment? presentation)
            : base(matchId, presentation, client)
        {
            Client = client;
            transport = client.World.GetExistingSystemManaged<C3NetworkTransportSystem>();
        }

        // The match watches its server's connection and its end.
        internal static RemoteClientMatch Start(
            MatchId matchId,
            C3ClientSession client,
            C3PresentationAttachment? presentation)
        {
            var match = new RemoteClientMatch(matchId, client, presentation);
            match.transport.ServerDisconnected += match.OnServerDisconnected;
            client.Control.MatchEnded += match.OnMatchEnded;
            return match;
        }

        public C3ClientSession Client { get; }

        // The server's pause state, which the client world follows.
        public bool IsPaused => Client.Control.IsPaused;

        // Completes with the reason when the server ends the match or the
        // connection drops, or with null when the match is released first.
        public Task<string?> Ended => end.Task;

        // The match ended because its connection dropped, not by the server.
        public bool ConnectionLost { get; private set; }

        // Asks the server, which honours a playing player's request.
        public void SetPaused(bool paused)
        {
            if (State != C3MatchState.Active)
            {
                throw new InvalidOperationException(
                    $"Cannot pause a match in state {State}.");
            }

            Client.Control.RequestPaused(paused);
        }

        private protected override void BeforeDispose()
        {
            Client.Reporting?.Left(C3MatchLeft.Left);
            end.TrySetResult(null);
        }

        private protected override void ReleaseOwnedResources()
        {
            transport.ServerDisconnected -= OnServerDisconnected;
            Client.Control.MatchEnded -= OnMatchEnded;
            end.TrySetResult(null);
        }

        private void OnMatchEnded(string reason)
        {
            if (end.TrySetResult($"The server ended the match: {reason}"))
            {
                Client.Reporting?.Left(C3MatchLeft.HostGone);
            }
        }

        private void OnServerDisconnected(string reason)
        {
            if (!end.TrySetResult($"The connection to the server was lost ({reason}).")) return;
            ConnectionLost = true;
            Client.Reporting?.Left(C3MatchLeft.LostConnection);
        }
    }


    // A recorded match played back into one client world; nothing simulates.
    public sealed class ReplayMatch : C3Match, IC3ReplayPlayer
    {
        private readonly C3ReplayPlayback playback;
        private readonly C3ReplayPlaybackSystem pacing;
        private readonly C3ClientReplicationReceiveSystem receive;
        private readonly ulong firstTick;

        private ReplayMatch(
            MatchId matchId,
            C3ClientSession client,
            C3PresentationAttachment? presentation,
            C3ReplayPlayback playback,
            C3ReplayPlaybackSystem pacing,
            ulong firstTick)
            : base(matchId, presentation, client)
        {
            Client = client;
            this.playback = playback;
            this.pacing = pacing;
            this.firstTick = firstTick;
            receive = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
        }

        // The recording plays from firstTick.
        internal static ReplayMatch Start(
            MatchId matchId,
            C3ClientSession client,
            C3PresentationAttachment? presentation,
            C3ReplayPlayback playback,
            C3ReplayPlaybackSystem pacing,
            ulong firstTick)
        {
            var match = new ReplayMatch(matchId, client, presentation, playback, pacing, firstTick);
            pacing.Failed += _ => match.SetPaused(true);
            pacing.SeekFinished += () => match.SetPaused(match.IsPaused);
            pacing.Play(playback, firstTick);
            return match;
        }

        // The tick the recording's initial snapshot completes at.
        public ulong FirstTick => firstTick;
        internal C3ReplayMinimapSamples? Minimap => playback.Minimap;
        internal Task<C3ReplayMinimapSamples.Sample> ReadMinimap(C3ReplayMinimapSamples.Key key, bool background) =>
            playback.ReadMinimap(key, background);

        public C3ClientSession Client { get; }
        // The match file a replay reads, null for a live watch.
        public string? FilePath { get; internal set; }
        public bool IsLiveSpectator => playback.IsLiveStream;
        public uint DelaySeconds => playback.DelaySeconds;
        public string? StreamFailure => playback.Stream?.Failure;

        public void SendSpectatorChat(string text) => playback.Stream?.SendChat(text);

        C3ReplayMinimapSamples? IC3ReplayPlayer.Minimap => Minimap;
        bool IC3ReplayPlayer.Closed => State is C3MatchState.Stopping or C3MatchState.Disposed;
        C3ReplayRecorderPart IC3ReplayPlayer.Recorder => playback.Recorder;
        Task<C3ReplayMinimapSamples.Sample> IC3ReplayPlayer.ReadMinimap(C3ReplayMinimapSamples.Key key, bool background) =>
            ReadMinimap(key, background);
        Task<C3ReplayPlayback.ViewOf?>? IC3ReplayPlayer.ReadPlayerCamera(IReadOnlyList<C3ReplayPlayback.ViewOf> players, ulong since,
            ulong at, CancellationToken cancel) => playback.ReadPlayerCamera(players, since, at, cancel);
        IReadOnlyList<C3MatchFilePlayer> IC3ReplayPlayer.Players => Players;

        public event Action<C3SpectatorChat>? SpectatorChatReceived
        {
            add { if (playback.Stream != null) playback.Stream.ChatReceived += value; }
            remove { if (playback.Stream != null) playback.Stream.ChatReceived -= value; }
        }

        public ushort TicksPerSecond => playback.TicksPerSecond;

        // The server tick playback has reached, and the last recorded one.
        public ulong Tick => pacing.Tick;
        public ulong EndTick => playback.EndTick;
        public bool Finished => playback.Finished;
        // Private tracks are available only from a recording. Keys are roster
        // player indices, including spectators and players controlling several countries.
        public IReadOnlyDictionary<int, C3RecordedPlayerView> PlayerViews => playback.PlayerViews;

        public bool IsPaused { get; private set; }
        public float Speed { get; private set; } = C3MatchSpeeds.RealTime;

        // The player whose eyes the viewer watches through; invalid sees all.
        public PlayerSlotId Watched => playback.Watched;

        // The recorded countries, as the replay's metadata lists them.
        internal IReadOnlyList<C3MatchFilePlayer> Players => playback.Meta.players;
        internal C3MatchMeta Meta => playback.Meta;

        public void Watch(PlayerSlotId slot) => playback.Watch(slot);

        // The viewer's fog toggle, kept across watched players.
        public bool HidesFog => playback.HidesFog;
        public void HideFog(bool hidden) => playback.HideFog(hidden);

        // The replica rebuilds at the tick from the replay's checkpoints and
        // restores the viewer's pause there; Rebuilding until it is ready.
        public void Seek(ulong tick)
        {
            if (Failure != null) return;
            // A watched match's server holds it from its start, before the join.
            tick = Math.Clamp(tick, IsLiveSpectator ? 0 : firstTick, EndTick);
            ulong from = Tick;
            UnityEngine.Debug.Log($"C3 match: seek from={from} to={tick} {C3Runtime.C3LogClock.Now}");
            SeekStarted?.Invoke();
            playback.Seek(tick);
            Client.SetPaused(true);
            pacing.Seek(playback, from, tick);
        }

        // A seek begins; the replica is still as before it.
        public event Action? SeekStarted;

        public bool Rebuilding => Failure == null && (pacing.Rebuilding || !receive.IsReady);

        public double? SeekCheckpointProgress => playback.SeekCheckpointProgress;

        // A malformed feed cannot recover with another server snapshot.
        public string? Failure => pacing.Failure;
        public event Action<string>? Failed
        {
            add => pacing.Failed += value;
            remove => pacing.Failed -= value;
        }

        // A seek failed, with why; playback went on from where it was.
        public event Action<string>? SeekFailed
        {
            add => pacing.SeekFailed += value;
            remove => pacing.SeekFailed -= value;
        }

        // The ticks the replay's checkpoints complete at.
        public IReadOnlyList<ulong> CheckpointTicks => playback.CheckpointTicks;

        public void SetPaused(bool paused)
        {
            paused |= Failure != null;
            Client.SetPaused(paused || pacing.Rebuilding);
            pacing.Paused = paused;
            IsPaused = paused;
        }

        public void SetSpeed(float speed)
        {
            Client.SetSpeed(speed);
            Speed = speed;
        }

        private protected override void ReleaseOwnedResources()
        {
            if (playback.Stream != null) playback.Stream.ChatReceived -= Client.RaiseSpectatorChat;
            Client.SpectatorChatSender = null;
            playback.Dispose();
        }
    }

}
