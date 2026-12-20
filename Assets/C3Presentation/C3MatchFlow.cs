// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3MapGenerator;
using C3Net;
using C3Replication;
using C3Runtime;
using C3UI.Localization;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // A match a launch starts: the world it opens first, under the loading
    // screen, then the match it launches over that world, which is null
    // when the match loads its world from its server. Abandon undoes what
    // either left behind when the launch fails or is cancelled.
    internal sealed class C3MatchStart
    {
        public C3MatchStart(Func<CancellationToken, Task<IWorldSource?>> openWorld,
            Func<IWorldSource?, CancellationToken, Task<C3Match>> launch, Action? abandon = null)
        {
            OpenWorld = openWorld;
            Launch = launch;
            Abandon = abandon;
        }

        public Func<CancellationToken, Task<IWorldSource?>> OpenWorld { get; }
        public Func<IWorldSource?, CancellationToken, Task<C3Match>> Launch { get; }
        public Action? Abandon { get; }
    }

    // A session's way into and out of its matches:
    // the start of each kind of match, the start hold, the end of a match
    // whose server is elsewhere, and leaving one. What the player sees of
    // it, the loading screen and the papers, is its UI host's.
    public sealed class C3MatchFlow
    {
        // The server drops a connection that gives its seat up; past this
        // wait the give-up goes on in the background.
        private static readonly TimeSpan AbandonWait = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan ServerExitWait = TimeSpan.FromSeconds(2);

        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly C3MatchRuntime match;
        private readonly C3SessionRooms rooms;
        private readonly C3Rejoins rejoins;
        private readonly C3MatchHosting hosting;
        private readonly C3MatchSaves saves;
        private string? gameRoot;

        public C3MatchFlow(C3Process process, C3UiText text, C3MatchRuntime match, C3SessionRooms rooms,
            C3Rejoins rejoins, C3MatchHosting hosting, C3MatchSaves saves)
        {
            this.process = process;
            this.text = text;
            this.match = match;
            this.rooms = rooms;
            this.rejoins = rejoins;
            this.hosting = hosting;
            this.saves = saves;
        }

        // A launch or an unload is under way: the screens wait for it, and
        // nothing but the session's lifetime cancels it.
        private Transition? transition;
        internal bool Transitioning => transition != null;

        internal Transition? TryBeginTransition()
        {
            if (transition != null) return null;
            return transition = new Transition(this);
        }

        internal sealed class Transition : IDisposable
        {
            private readonly C3MatchFlow flow;

            internal Transition(C3MatchFlow flow) => this.flow = flow;

            public void Dispose()
            {
                if (flow.transition == this) flow.transition = null;
            }
        }

        // A remembered match whose connection dropped goes on without this
        // player, frozen until its rejoin: the match, its entry and why.
        internal event Action<C3Match, C3RememberedMatch, string>? Dropped;

        // The host's own match whose server stopped unexpectedly, which
        // resumes from its file (ResumeHosted): the match and its launch,
        // start and listing.
        internal event Action<C3Match, C3HostLaunch, C3LobbyStart, C3LobbySummary>? HostedServerStopped;

        // A match whose server is elsewhere ended under the player, and is
        // unloaded: the match and why.
        internal event Action<C3Match, string>? Ended;

        // Resolved where the session's menus open, before any start.
        private string GameRoot => gameRoot ??= process.Install.ResolveGameRoot();

        internal static string? ChildServer(C3Process process) =>
            C3ServerProcessSettings.ResolveExecutable(process);

        // Local play the interface starts runs in this process meanwhile,
        // whatever the child server setting says: a scenario's, which drives
        // and films only a match whose server runs here.
        internal bool InProcess { get; set; }

        private string? LocalServer => InProcess ? null : ChildServer(process);

        // Custom Game: with a child server, the child generates the map and
        // this client loads it from there, as every player does; without one, local plays in process.
        internal static async Task<C3Match> LaunchGameAsync(C3Session session, string gameRoot, C3MatchSetup setup,
            IWorldSource? local, string? server, CancellationToken cancellationToken)
        {
            C3Process process = session.Process;
            C3MatchLaunch launch = server != null
                ? C3PresentationLaunch.CreateServerProcess(process, gameRoot, setup, new C3ServerProcessOptions(server))
                : C3PresentationLaunch.CreateOffline(process, (C3GeneratedWorldSource)local!);
            launch.DefersLoadedReport = true;
            return await session.Match.LaunchAsync(launch, cancellationToken);
        }

        // Continue as new match: the cut copy the match goes on in, made
        // off the main thread as it starts, so a pick that never starts
        // leaves no copy.
        // A working file's match (an import, a save handed over with its
        // room) goes into the match files, where Load Game lists it, never
        // into the working file, which goes once the match started
        // (C3MatchFiles.DeleteTemporaryAsync).
        internal static Task<string> ForkIfNewMatchAsync(C3UserData userData, string path, ulong? tick, bool asNewMatch,
            CancellationToken cancellationToken)
        {
            string? into = C3MatchFiles.IsTemporary(userData, path) ? userData.Matches : null;
            bool forks = asNewMatch && tick != null;
            if (!forks && into == null) return Task.FromResult(path);
            return Task.Run(() => forks ? C3MatchFiles.Fork(path, tick!.Value, into) : C3MatchFiles.Adopt(path, into!),
                cancellationToken);
        }

        // session: the one this flow is, which a launch hands its match.
        internal C3MatchStart CustomGame(C3Session session, C3MatchSetup setup,
            Func<Task<GeneratedMap>> preview)
        {
            string? server = LocalServer;
            return new C3MatchStart(
                async token => server != null ? null : new C3GeneratedWorldSource(GameRoot, process.Install,
                    await C3GeneratedWorldSource.PreviewIsMatchMapAsync(setup, process.Install, token)
                        ? await WaitAsync(preview(), token)
                        : await C3GeneratedWorldSource.GenerateAsync(GameRoot, process.Install, setup, token, session.Load), setup),
                (source, token) => LaunchGameAsync(session, GameRoot, setup, source, server, token));
        }

        internal C3MatchStart Replay(string path) => new(
            async token => (IWorldSource)await C3PresentationLaunch.OpenReplayWorldAsync(process, GameRoot, path, token),
            async (source, token) => await match.LaunchAsync(
                C3PresentationLaunch.CreateReplay(process, path, (C3MatchWorldSource)source!), token));

        // A match file continues from a checkpoint (the last saved without a
        // tick), and goes on in the same file, or in a cut copy made as the
        // match starts; on the child server when there is one. countries
        // and rules: Custom Game's, which seat the save as its rows chose.
        internal C3MatchStart Continue(string path, ulong? tick, bool asNewMatch,
            IReadOnlyList<C3RosterCountry>? countries, C3MatchRules? rules, bool unloadFirst = false)
        {
            C3MatchLaunch? continued = null;
            return new C3MatchStart(
                async token =>
                {
                    if (unloadFirst)
                    {
                        Task exited = Task.CompletedTask;
                        if (match.Current is ServerProcessMatch child)
                        {
                            child.StopServer();
                            exited = child.ServerExited;
                        }
                        await match.UnloadAsync(token);
                        await exited;
                        token.ThrowIfCancellationRequested();
                    }
                    path = await ForkIfNewMatchAsync(process.UserData, path, tick, asNewMatch, token);
                    await saves.RememberNameAsync(path, token);
                    if (LocalServer is { } server)
                    {
                        continued = await C3PresentationLaunch.CreateContinuedServerProcessAsync(process,
                            GameRoot, path, new C3ServerProcessOptions(server) { ReplayPath = path }, token, countries, tick,
                            rules);
                        return null;
                    }

                    OfflineMatchLaunch offline = await C3PresentationLaunch.OpenContinuedAsync(process, GameRoot, path, token, tick,
                        rules);
                    offline.Recording = C3PresentationLaunch.Recording(process, path);
                    offline.Countries = countries;
                    continued = offline;
                    return offline.Source;
                },
                async (_, token) =>
                {
                    C3MatchLaunch launch = continued!;
                    launch.DefersLoadedReport = true;
                    return await match.LaunchAsync(launch, token);
                });
        }


        // Joins over the connection a rejoin reached, in the match's world
        // from its server. lost: the dropped match this replaces, unloaded
        // under the loading screen.
        internal C3MatchStart Rejoin(C3Session session, C3Rejoin offered, C3Match? lost)
        {
            bool stopsServer = offered.CanStopServer;
            (C3PreJoinClient connection, IC3Room? room) = offered.Take();
            C3RememberedMatch remembered = offered.Match;
            rejoins.PreJoined = connection;
            if (room != null) TakeMatchRoom(room, joiner: true);
            rejoins.Remember(remembered);
            return new C3MatchStart(
                async token =>
                {
                    if (lost != null && match.Current == lost)
                        await match.UnloadAsync(token);
                    return await remembered.OpenWorldAsync(process, GameRoot, connection, token);
                },
                async (source, token) =>
                {
                    C3Match joined = await C3LanMatchLaunch.RejoinAsync(session, connection, remembered.Credential, source,
                        defersLoadedReport: true, token, room?.MatchReports);
                    rejoins.PreJoined = null;
                    rejoins.RejoinedHost = stopsServer ? (joined, remembered.Credential) : null;
                    rejoins.Watch(joined);
                    return joined;
                },
                () =>
                {
                    rejoins.ReleasePreJoined();
                    rooms.ReleaseMatchRoom();
                });
        }

        // The joiner loads once the host's server is up: the match's world
        // comes from that server, over the pre-join connection the joiner
        // then joins over.
        internal C3MatchStart Joined(C3Session session, C3JoinRoom room, C3LobbyStartMessage start)
        {
            IC3Room? taken = room.TakeRoom();
            if (taken != null) TakeMatchRoom(taken, joiner: true);
            _ = rejoins.RememberWhenServedAsync(room.MatchServer, start, taken);
            C3PreJoinClient? connection = null;
            return new C3MatchStart(
                async token =>
                {
                    var fetched = await C3LanMatchLaunch.ConnectAsync(process, GameRoot, await room.MatchServer,
                        start.Credential, start.Setup == null ? start.Rules : null, token, match.Signals);
                    connection = fetched.Connection;
                    rejoins.PreJoined = connection;
                    return fetched.Source;
                },
                async (source, token) =>
                {
                    C3Match joined = await C3LanMatchLaunch.RejoinAsync(session, connection!, start.Credential, source,
                        defersLoadedReport: true, token, taken?.MatchReports);
                    if (rejoins.PreJoined == connection) rejoins.PreJoined = null;
                    rejoins.Watch(joined);
                    return joined;
                },
                () =>
                {
                    if (connection == null) return;
                    if (rejoins.PreJoined == connection) rejoins.PreJoined = null;
                    connection.Dispose();
                });
        }

        // The host: the child server starts at once and its joiners get
        // Start; this client loads the world from it, as they do. Null when
        // the room is no longer hosted (stillHosted) once the server is
        // under way. The room stops serving its save at Start.
        internal async Task<C3MatchStart?> HostAsync(C3HostRoom room, C3LobbyStart start, string server,
            Func<bool> stillHosted, CancellationToken lifetime)
        {
            string? savePath = room.SavePath;
            C3LobbySummary summary = room.Summary;
            IC3Room? taken = null;
            if (savePath != null)
                savePath = await ForkIfNewMatchAsync(process.UserData, savePath, start.Save?.Tick, room.SaveAsNewMatch, lifetime);
            C3HostLaunch launch = C3HostLaunch.Create(process, room.Lobby, start, GameRoot, server, room.Peers, lifetime,
                savePath: savePath, saveTick: start.Save?.Tick);
            if (!stillHosted())
            {
                launch.Abandon();
                return null;
            }
            taken = room.TakeRoom();
            TakeMatchRoom(taken, joiner: false);
            // The room lists the match once its server is up.
            launch.ServerReady += (address, port) =>
            {
                if (taken != null && rooms.MatchRoom == taken)
                    taken.Started(summary, address, port, room.Lobby, start, launch, lifetime);
            };

            hosting.Launch(launch, start, summary);
            return new C3MatchStart(_ => Task.FromResult<IWorldSource?>(null),
                async (_, token) =>
                {
                    C3Match joined = await launch.JoinAsync(match, token, taken?.MatchReports);
                    hosting.Joined(launch, joined);
                    rejoins.RememberHosted(joined, start.Credentials[C3LobbyState.HostPlayer], start.Setup, taken);
                    return joined;
                },
                launch.Abandon);
        }

        // The stopped match again on a new child server, under the loading
        // screen: the host rejoins its seat, its joiners theirs. Throws when
        // it cannot resume.
        internal C3MatchStart ResumeHosted(C3Match lost, C3HostLaunch stopped, C3LobbyStart start,
            C3LobbySummary summary, CancellationToken lifetime)
        {
            C3HostLaunch launch = stopped.Resume(lifetime);
            hosting.Launch(launch, start, summary);
            IC3Room? room = rooms.MatchRoom;
            return new C3MatchStart(
                async token =>
                {
                    if (match.Current == lost) await match.UnloadAsync(token);
                    return null;
                },
                async (source, token) =>
                {
                    C3Match joined = await launch.JoinAsync(match, token, room?.MatchReports);
                    hosting.Joined(launch, joined);
                    if (room != null && rooms.MatchRoom == room && launch.Endpoint is { } served)
                        room.Resumed(summary, served.Address, served.Port, start, launch, token);

                    rejoins.RememberHosted(joined, start.Credentials[C3LobbyState.HostPlayer], start.Setup, room);
                    return joined;
                },
                () =>
                {
                    launch.Abandon();
                    ReleaseHosted();
                    rooms.Release();
                });
        }

        // A match broadcast this player watches, from its match server.
        internal C3MatchStart SpectatorStream(NetworkConnectEndpoint endpoint, string name, string password,
            C3PeerSignals? signals)
        {
            C3SpectatorStreamClient? stream = null;
            return new C3MatchStart(
                async token =>
                {
                    stream = new C3SpectatorStreamClient(endpoint, name, password, signals);
                    try
                    {
                        return await C3LanMatchLaunch.FetchSpectatorWorldAsync(process, GameRoot, stream, token);
                    }
                    catch (InvalidOperationException) when (stream.Rejection is { } reason)
                    {
                        throw new InvalidOperationException(text.Key(
                            C3SpectatorRejection.Key(reason), C3SpectatorRejection.Describe(reason)));
                    }
                },
                async (source, token) =>
                {
                    C3SpectatorStreamClient connected = stream!;
                    stream = null;
                    return await match.LaunchAsync(
                        C3PresentationLaunch.CreateSpectatorStream(process, connected, source!), token);
                },
                () =>
                {
                    stream?.Dispose();
                    stream = null;
                    rooms.ReleaseMatchRoom();
                });
        }

        // joiner: the room is a joiner's, which joins it again whenever it
        // drops; its host says where the match server moved, or that it
        // stopped, for the paper over the dropped match.
        internal void TakeMatchRoom(IC3Room? room, bool joiner) =>
            rooms.TakeMatchRoom(room, joiner, rejoins.MatchServerMoved,
                () => rejoins.MatchServerStopped(match.Current));

        internal void ReleaseHosted()
        {
            hosting.Release();
            rooms.MatchRoom?.EndAnnouncement();
        }

        // A match whose server is elsewhere ends when the server ends it, its
        // process exits or the connection drops: no worlds remain and Ended
        // says why. A remembered match's dropped connection is Dropped
        // instead. -c3-log-units logs poses for multiplayer checks.
        internal void Watch(C3Match watched, CancellationToken lifetime)
        {
            rejoins.StoppedMatch = null;
            rejoins.MovedServer = null;
            if (watched is ServerProcessMatch serverMatch) _ = WatchEndAsync(watched, serverMatch.Ended, lifetime);
            else if (watched is RemoteClientMatch remoteMatch) _ = WatchEndAsync(watched, remoteMatch.Ended, lifetime);
            int loggedUnits = process.Config.Dev.LogUnits;
            if (loggedUnits > 0) _ = C3PlayerHost.LogUnitsAsync(watched, loggedUnits, lifetime);
        }

        // The loading screen is hidden: this client reports loaded and,
        // while the server holds the start, waits for every other player
        // with input blocked, then for its presentation to reach the shared
        // start tick, where every client begins the opening transition. A
        // match that ends meanwhile stops the wait; Watch takes it from
        // there.
        internal async Task WaitForStartAsync(C3Match started, CancellationToken cancellationToken)
        {
            if (ClientOf(started) is not { } client) return;
            client.Control.ReportLoaded();
            if (!client.Control.WaitingForPlayers) return;
            var begun = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnStarted() => begun.TrySetResult(true);
            client.Control.Started += OnStarted;
            try
            {
                Task ended = started switch
                {
                    ServerProcessMatch serverMatch => serverMatch.Ended,
                    RemoteClientMatch remoteMatch => remoteMatch.Ended,
                    _ => Task.Delay(Timeout.Infinite, cancellationToken)
                };
                using (cancellationToken.Register(() => begun.TrySetCanceled(cancellationToken)))
                {
                    await Task.WhenAny(begun.Task, ended);
                }

                cancellationToken.ThrowIfCancellationRequested();
                while (!client.Control.StartPresented && !ended.IsCompleted)
                {
                    await Awaitable.NextFrameAsync(cancellationToken);
                }
            }
            finally
            {
                client.Control.Started -= OnStarted;
            }
        }

        // Out of the current match: one every side of has its result is
        // forgotten, as nothing is left to rejoin.
        internal async Task LeaveAsync(CancellationToken cancellationToken)
        {
            if (match.Current is { } current && ClientOf(current) is { } client &&
                client.Players.Results.Count > 0 &&
                client.Players.Results.All(entry => entry.Result != C3PlayerResult.Playing))
                rejoins.Forget(current);
            await match.UnloadAsync(cancellationToken);
        }

        // Gives the seat up over the match connection: true once the server
        // took the leave, false when the wait passed first.
        internal static async Task<bool> GiveUpSeatAsync(RemoteClientMatch leaving, CancellationToken cancellationToken)
        {
            leaving.Client.Players.Leave();
            await Task.WhenAny(leaving.Ended, Task.Delay(AbandonWait, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            return leaving.Ended.IsCompleted && !leaving.ConnectionLost;
        }

        internal static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
        {
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => canceled.TrySetResult(true)))
            {
                if (await Task.WhenAny(task, canceled.Task) != task)
                    throw new OperationCanceledException(cancellationToken);
            }

            return await task;
        }

        private async Task WatchEndAsync(C3Match watched, Task<string?> ended, CancellationToken lifetime)
        {
            string? failure = await ended;
            // A dropped connection may end the match before the child's exit
            // says whether it stopped unexpectedly.
            if (failure != null && watched is ServerProcessMatch processMatch)
                await Task.WhenAny(processMatch.ServerExited, Task.Delay(ServerExitWait));
            // Members of the host's room learn the match server is gone
            // before its room goes with the host, or the host resumes it.
            if (watched is ServerProcessMatch { ServerStoppedUnexpectedly: true } && match.Current == watched)
                rooms.MatchRoom?.TellServerStopped();

            // The host's own match whose server stopped resumes from its file
            // if the host continues it.
            if (failure != null && watched is ServerProcessMatch { ServerStoppedUnexpectedly: true } &&
                hosting.Hosted is { } stopped && stopped.Match == watched && !lifetime.IsCancellationRequested &&
                await stopped.Launch.CanResumeAsync())
            {
                try
                {
                    while (Transitioning) await Awaitable.NextFrameAsync(lifetime);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (match.Current == watched && hosting.Hosted?.Match == watched)
                {
                    Debug.LogWarning($"C3 match server stopped: {failure}");
                    HostedServerStopped?.Invoke(watched, stopped.Launch, stopped.Start, stopped.Summary);
                    return;
                }
            }
            // A remembered match whose connection dropped goes on without this
            // player: it is not over, and the reconnect enters its room again.
            bool Lost() => failure != null && watched is RemoteClientMatch { ConnectionLost: true } &&
                watched == rejoins.RememberedMatch && rejoins.Remembering != null;
            // Over, results or not: the room is no longer joined again.
            if (match.Current == watched && !Lost()) rooms.MatchRoom?.StopKeeping("the match ended");
            // A UI host gone meanwhile left nothing to show the end on.
            if (failure == null || lifetime.IsCancellationRequested) return;
            try
            {
                // A launch still fading in owns the screens until it finishes.
                while (Transitioning) await Awaitable.NextFrameAsync(lifetime);
                if (match.Current != watched) return;
                if (Lost())
                {
                    Debug.LogWarning($"C3 match connection lost: {failure}");
                    Dropped?.Invoke(watched, rejoins.Remembering!, failure);
                    return;
                }

                using (Transition? ending = TryBeginTransition())
                {
                    if (ending == null) return;
                    rooms.MatchRoom?.StopKeeping("the match ended");
                    Debug.LogError($"C3 match ended: {failure}");
                    try { await match.UnloadAsync(lifetime); }
                    catch (Exception exception) when (exception is not OperationCanceledException) { Debug.LogException(exception); }
                }
                Ended?.Invoke(watched, failure);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }

        private static C3ClientSession? ClientOf(C3Match? launched) => launched switch
        {
            OfflineMatch offline => offline.Client,
            ServerProcessMatch server => server.Client,
            RemoteClientMatch remote => remote.Client,
            _ => null
        };
    }
}
