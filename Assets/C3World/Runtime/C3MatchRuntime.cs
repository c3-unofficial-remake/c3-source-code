// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Entities;
using C3Runtime;
using C3Net;
using C3Replication;

namespace C3World
{
    public sealed class C3MatchRuntime : IAsyncDisposable
    {
        private static readonly TimeSpan ServerProcessReadyTimeout =
            TimeSpan.FromMinutes(3);
        private readonly SemaphoreSlim launchGate = new(1, 1);
        private readonly SemaphoreSlim transitionGate = new(1, 1);
        internal event Action<C3Match?>? Changed;
        private readonly C3LoadProgress load;
        private readonly C3SessionEditor editor;
        // The session whose interface its matches' HUDs join.
        private readonly C3Session session;
        private C3Match? current;
        private bool disposed;

        public C3MatchRuntime(C3Session session) : this(session.Load, session.Editor, session)
        {
        }

        private C3MatchRuntime(C3LoadProgress load, C3SessionEditor editor, C3Session session)
        {
            this.load = load;
            this.editor = editor;
            this.session = session;
        }

        // The peer-to-peer signals of its matches' links, and of the rooms
        // and pre-join connections that lead to them, which their owner
        // carries (C3RoomPeers, a child server's stdout).
        public C3PeerSignals Signals { get; } = new();

        public C3Match? Current =>
            current != null && current.State == C3MatchState.Active
                ? current
                : null;

        public async ValueTask<DedicatedServerMatch> LaunchAsync(
            DedicatedServerLaunch launch,
            CancellationToken cancellationToken = default) =>
            (DedicatedServerMatch)await LaunchAsync(
                (C3MatchLaunch)launch,
                cancellationToken);

        public async ValueTask<RemoteClientMatch> LaunchAsync(
            RemoteClientLaunch launch,
            CancellationToken cancellationToken = default) =>
            (RemoteClientMatch)await LaunchAsync(
                (C3MatchLaunch)launch,
                cancellationToken);

        public async ValueTask<C3Match> LaunchAsync(
            C3MatchLaunch launch,
            CancellationToken cancellationToken = default)
        {
            // Its edits go in its editor state.
            launch.ServerOptions.Editor = editor;
            await launchGate.WaitAsync(cancellationToken);
            UnityEngine.Debug.Log($"C3 match: loading kind={launch.GetType().Name} map={C3PerformanceEnvironment.Field(C3MatchPerformance.MapName(launch))} {C3LogClock.Now}");
            using C3HangWatchdog.Expected loading = C3HangWatchdog.Expect("match loading");
            C3Match? candidate = null;
            try
            {
                ThrowIfDisposed();
                candidate = launch switch
                {
                    OfflineMatchLaunch offline =>
                        await PrepareOfflineAsync(
                            offline,
                            cancellationToken),
                    DedicatedServerLaunch dedicatedServer =>
                        await PrepareDedicatedServerAsync(
                            dedicatedServer,
                            cancellationToken),
                    RemoteClientLaunch remoteClient =>
                        await PrepareRemoteClientAsync(
                            remoteClient,
                            cancellationToken),
                    C3ServerProcessLaunch serverProcess =>
                        await PrepareServerProcessAsync(
                            serverProcess,
                            cancellationToken),
                    ReplayLaunch replay =>
                        await PrepareReplayAsync(
                            replay,
                            cancellationToken),
                    SpectatorStreamLaunch spectatorStream =>
                        await PrepareSpectatorStreamAsync(
                            spectatorStream,
                            cancellationToken),
                    _ => throw new NotSupportedException(
                        $"{launch.GetType().Name} is not materialized yet.")
                };
                if (candidate is null)
                {
                    throw new InvalidOperationException(
                        "Match preparation produced no match.");
                }

                candidate.PerformanceMap = C3MatchPerformance.MapName(launch);
                candidate.GeneratedSetup = C3MatchPerformance.GeneratedSetup(
                    C3MatchPerformance.Source(launch) ?? (candidate as ServerProcessMatch)?.Source);
                C3Match committed = await CommitPreparedAsync(
                    candidate,
                    cancellationToken);
                // The started match's file becomes the temporary recording
                // only now: a start that failed has replaced nothing.
                if (committed.ReplayPath is { } recording)
                {
                    // A match it replaced may still be finishing its file,
                    // and a start leaves a file still open alone for good.
                    await closing.All();
                    C3MatchFiles.Started(recording);
                }
                if (!launch.DefersLoadedReport)
                {
                    foreach (C3WorldSession session in committed.Sessions)
                    {
                        if (session is C3ClientSession client) client.Control.ReportLoaded();
                    }
                }

                return committed;
            }
            catch (Exception launchFailure)
            {
                if (candidate == null ||
                    candidate.State == C3MatchState.Disposed)
                {
                    throw;
                }

                try
                {
                    await candidate.DisposeAsync();
                }
                catch (Exception teardownFailure)
                {
                    throw new AggregateException(
                        "Match launch and teardown both failed.",
                        launchFailure,
                        teardownFailure);
                }

                throw;
            }
            finally
            {
                launchGate.Release();
            }
        }

        internal async ValueTask<C3Match> CommitPreparedAsync(
            C3Match candidate,
            CancellationToken cancellationToken)
        {
            if (candidate.State != C3MatchState.Ready)
            {
                throw new ArgumentException(
                    "Only a ready match can be committed.",
                    nameof(candidate));
            }

            await transitionGate.WaitAsync(cancellationToken);
            Exception? activationFailure = null;
            Task? teardown = null;
            try
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();

                C3Match? previous = current;
                current = null;
                Changed?.Invoke(null);
                // Its files finish behind the new match, which never waits
                // for them; their trouble is the recording's, not the
                // launch's, and is logged.
                if (previous != null) closing.Add(previous.DisposeAsync().AsTask(), awaited: false);

                try
                {
                    candidate.ActivateSessions();
                    candidate.ActivatePresentation();
                }
                catch (Exception exception)
                {
                    activationFailure = exception;
                    if (candidate.State != C3MatchState.Disposed) teardown = closing.Add(candidate.DisposeAsync().AsTask(), awaited: true);
                }

                if (activationFailure == null)
                {
                    // After activation: a subscriber that throws leaves the
                    // new match current, as it is.
                    current = candidate;
                    Changed?.Invoke(candidate);
                }
            }
            finally
            {
                transitionGate.Release();
            }

            if (activationFailure == null) return candidate;
            // Outside the gate, as an unload waits.
            if (teardown != null)
            {
                try
                {
                    await teardown;
                }
                catch (Exception teardownFailure)
                {
                    throw new AggregateException(
                        "Candidate activation and teardown both failed.",
                        activationFailure,
                        teardownFailure);
                }
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(activationFailure).Throw();
            throw activationFailure;
        }

        public async ValueTask UnloadAsync(
            CancellationToken cancellationToken = default)
        {
            await transitionGate.WaitAsync(cancellationToken);
            Task retired;
            try
            {
                ThrowIfDisposed();
                C3Match? previous = current;
                current = null;
                Changed?.Invoke(null);
                retired = previous != null ? closing.Add(previous.DisposeAsync().AsTask(), awaited: true) : Task.CompletedTask;
            }
            finally
            {
                transitionGate.Release();
            }

            // Outside the gate: a quit meanwhile takes it and waits for this.
            await retired;
        }

        // Matches gone from current whose files are still being written: a
        // dispose waits for them, so a quit never cuts a recording. Changed
        // only under the transition gate.
        private readonly C3PendingCloses closing = new();

        // Its match goes at once once no transition runs. The rest, its
        // recording's last writes, needs no main thread, so a quit may block
        // on it.
        public async ValueTask DisposeAsync()
        {
            await transitionGate.WaitAsync();
            Task pending;
            try
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                C3Match? previous = current;
                current = null;
                Changed?.Invoke(null);
                Task last = previous?.DisposeAsync().AsTask() ?? Task.CompletedTask;
                pending = Task.WhenAll(closing.All(), last);
            }
            finally
            {
                transitionGate.Release();
            }

            await pending.ConfigureAwait(false);
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(C3MatchRuntime));
            }
        }

        private async ValueTask<OfflineMatch> PrepareOfflineAsync(
            OfflineMatchLaunch launch,
            CancellationToken cancellationToken)
        {
            C3FrameBudget preparationBudget = C3FrameBudget.ForLoading(load);
            WorldBootstrap bootstrap = await launch.Source.OpenAsync(
                cancellationToken, load);
            cancellationToken.ThrowIfCancellationRequested();
            await preparationBudget.YieldAsync(cancellationToken);

            MatchId matchId = new(Guid.NewGuid());
            C3JoinCredential credential = C3JoinCredential.Generate();
            C3ServerSession? server = null;
            C3ClientSession? client = null;
            C3PresentationAttachment? presentation = null;
            OfflineMatch? match = null;
            try
            {
                launch.ServerOptions.Map.SeedSky(launch.Source, bootstrap);
                launch.Recording?.Attach(launch.Source, bootstrap);
                if (launch.Recording != null) await launch.Recording.PrepareAsync(cancellationToken, launch.ServerOptions.Install);
                using (C3LoadProfiler.Measure(load, "world/server materialization"))
                {
                    server = await C3WorldFactory.PrepareServerAsync(
                        matchId,
                        bootstrap,
                        // The editor seats its own sides on a map it continues.
                        launch.Continued is { } continued && !launch.Editing
                            ? launch.Countries is { } countries
                                ? continued.Seat(C3MatchRoster.Local(countries, credential, launch.LocalName))
                                : continued.Seat(credential, launch.LocalName)
                            : C3MatchRoster.Local(launch.Source, bootstrap.Blueprint.Participants, credential,
                                launch.Editing ? null : launch.ServerOptions.OfferedBots, launch.LocalName),
                        preparationBudget,
                        cancellationToken,
                        launch.Recording,
                        launch.Continued,
                        launch.ServerOptions);
                }

                launch.ConfigureServer?.Invoke(server);
                server.SetEditorMode(launch.Editing);
                // The editor opens a match's world as a map: the outcome, chat
                // and player views the match reached are not the map's.
                if (launch.Editing && launch.Continued != null)
                {
                    server.World.GetExistingSystemManaged<C3Gameplay.C3MatchResultSystem>().ClearOutcome();
                    server.World.GetExistingSystemManaged<C3ServerPlayerViewSystem>().ClearForEditing();
                }
                // Bootstrap streaming runs while paused; gameplay must not compete
                // with building the local client before the match is visible.
                bool pausedBeforePreparation = server.Control.IsPaused;
                server.Control.SetPaused(true);
                await preparationBudget.YieldIfExceededAsync(cancellationToken);

                using (C3LoadProfiler.Measure(load, "world/client preparation"))
                {
                    client = C3WorldFactory.PrepareClient(
                        matchId,
                        bootstrap.Catalogs,
                        credential,
                        session.Process);
                    client.SetEditorMode(launch.Editing);
                    // The in-process peer joins during the connect.
                    C3WorldFactory.ConnectOffline(server, client);
                    RequireJoined(client);
                }

                await preparationBudget.YieldIfExceededAsync(cancellationToken);

                if (launch.PresentationBuilder != null)
                {
                    using (C3LoadProfiler.Measure(load, "presentation/prepare"))
                    {
                        // Presentation pairs the source's objects with its full
                        // genesis (bootstrap.Baseline), while a continued save's
                        // edited terrain lives on server.Bootstrap.
                        var presented = new WorldBootstrap(bootstrap.Catalogs, bootstrap.Catalog,
                            server.Bootstrap.Blueprint, bootstrap.Baseline, server.Bootstrap.StartRules,
                            bootstrap.StartingGrants, bootstrap.Territory, bootstrap.StartingResources,
                            bootstrap.Elimination, bootstrap.Preview,
                            startingResearch: bootstrap.StartingResearch, mission: bootstrap.Mission);
                        presentation = await launch.PresentationBuilder(
                            new C3PresentationBuildInput(
                                presented,
                                client,
                                session,
                                cancellationToken));
                    }
                }

                if (presentation != null)
                {
                    using (C3LoadProfiler.Measure(load, "presentation/initial replicas"))
                    using (LoadingSnapshot(client, preparationBudget))
                    {
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            server.UpdatePrepared();
                            client.UpdatePrepared();
                            if (presentation.PrepareInitialReplicas(
                                    maximumMilliseconds: preparationBudget.Milliseconds / 2))
                            {
                                break;
                            }

                            await preparationBudget.YieldAsync(cancellationToken);
                        }
                    }

                    await presentation.PrepareFirstFramesAsync(() =>
                    {
                        server.UpdatePrepared();
                        client.UpdatePrepared();
                    }, preparationBudget, cancellationToken);
                    await presentation.WaitForInitialGpuUploadsAsync(
                        preparationBudget,
                        cancellationToken);
                }

                match = new OfflineMatch(
                    matchId,
                    server,
                    client,
                    presentation)
                {
                    ReplayPath = server.ReplayPath
                };
                server.Control.SetPaused(pausedBeforePreparation ||
                    server.Control.StartsPaused && launch.Continued == null && !launch.Editing);
                match.MarkReady();
                // An editing match starts in Edit, frozen by the editing state
                // rather than a players' pause: no tick runs before it, so a
                // map saved from it keeps the tick it opened with.
                if (launch.Editing) match.SetEditing(true);
                return match;
            }
            catch (Exception preparationFailure)
            {
                await DisposeFailedMatchAsync(
                    match,
                    presentation,
                    client,
                    server,
                    preparationFailure);
                throw;
            }
        }

        private async ValueTask<DedicatedServerMatch>
            PrepareDedicatedServerAsync(
                DedicatedServerLaunch launch,
                CancellationToken cancellationToken)
        {
            WorldBootstrap bootstrap = await launch.Source.OpenAsync(
                cancellationToken, load);
            cancellationToken.ThrowIfCancellationRequested();

            MatchId matchId = new(Guid.NewGuid());
            C3ServerSession? server = null;
            DedicatedServerMatch? match = null;
            try
            {
                ushort port;
                if (launch.Peers) launch.ServerOptions.CoordinatorSpectators = true;
                C3ReplayRecording? recording = launch.Recording;
                if (bootstrap.StartRules.Spectators != C3SpectatorsRule.Off &&
                    (bootstrap.StartRules.Spectators != C3SpectatorsRule.AskHost || launch.ServerOptions.CoordinatorSpectators))
                {
                    if (recording == null)
                    {
                        string tempPath = System.IO.Path.Combine(session.Process.UserData.SpectatorCache,
                            $"spectator-{matchId.Value:N}{C3MatchContainer.Extension}");
                        recording = new C3ReplayRecording(tempPath)
                        {
                            CaptureReplay = true,
                            DeleteOnDispose = true,
                            CheckpointsKept = 0,
                            AutosaveSeconds = 0
                        };
                    }
                    else
                    {
                        recording.CaptureReplay = true;
                    }
                }
                launch.ServerOptions.Map.SeedSky(launch.Source, bootstrap);
                recording?.Attach(launch.Source, bootstrap);
                if (recording != null)
                {
                    if (launch.ServerReports != null) recording.ReportMatchId = matchId.Value;
                    // The starting world is read from the file the recording
                    // goes on writing; in rollback journal mode that read
                    // locks out every write until it ends. Its failure is
                    // for its server (ServeWorld).
                    if (recording.Resumes && launch.StartingWorld is { } copying)
                        using (C3LoadProfiler.Measure(load, "world/starting world copy"))
                            await Task.WhenAny(copying);
                    using (C3LoadProfiler.Measure(load, "world/recording preparation"))
                        await recording.PrepareAsync(cancellationToken, launch.ServerOptions.Install);
                }
                using (C3LoadProfiler.Measure(load, "world/server materialization"))
                {
                    server = C3WorldFactory.PrepareServer(
                        matchId,
                        bootstrap,
                        (launch.Roster is { } room && launch.Continued != null
                            ? launch.Continued.Seat(room)
                            : launch.Roster) ?? (launch.LocalHuman.IsValid
                            ? launch.Continued?.Seat(launch.LocalHuman, launch.LocalName) ??
                                C3MatchRoster.Local(launch.Source, bootstrap.Blueprint.Participants, launch.LocalHuman,
                                    launch.ServerOptions.OfferedBots, launch.LocalName)
                            : launch.Continued?.SeatBots() ??
                                new C3MatchRoster(Array.Empty<C3RosterCountry>(), Array.Empty<C3MatchPlayer>())),
                        recording,
                        launch.Continued,
                        launch.ServerOptions,
                        load);
                    port = C3WorldFactory.Listen(server, launch.Endpoint, Signals, launch.Peers);
                }

                // Every player loads the world this server opened, never its
                // own.
                C3PreJoinServerSystem preJoin = server.World.GetExistingSystemManaged<C3PreJoinServerSystem>();
                {
                    IWorldSource source = launch.Source;
                    EntityManager entities = server.World.EntityManager;
                    WorldTerrainBlueprint terrain = server.Bootstrap.Blueprint.Terrain;
                    Func<Task<byte[]>> captured = () =>
                    {
                        try
                        {
                            // The terrain as the editor's brush left it (C3TerrainEditAuthority).
                            C3MatchWorld world = C3MatchWorld.Capture(source, bootstrap)
                                .WithTerrain(C3MapFiles.Edited(entities, terrain));
                            C3SidTable sids = C3WorldCatalogAccess.Get(entities).Match.Table();
                            string[] setup = source switch
                            {
                                C3GeneratedWorldSource generated => generated.Setup?.ToArguments() ?? Array.Empty<string>(),
                                C3MatchWorldSource opened => opened.Setup,
                                _ => Array.Empty<string>()
                            };
                            string working = session.Process.UserData.Working;
                            C3GameInstallation? install = launch.ServerOptions.Install;
                            return Task.Run(() => C3SavedGame.WorldCopy(world, sids, setup, working, install));
                        }
                        catch (Exception exception)
                        {
                            return Task.FromException<byte[]>(exception);
                        }
                    };
                    // A starting world serves until the map's terrain has been
                    // edited (live or from a continued snapshot); joiners draw
                    // the world they load.
                    C3MapState map = server.Editing.Map;
                    Func<Task<byte[]>> worldProvider = launch.StartingWorld is { } starting
                        ? () => map.TerrainModified ? captured() : starting
                        : captured;
                    preJoin.ServeWorld(worldProvider);
                    server.World.GetExistingSystemManaged<C3SpectatorStreamServerSystem>().ServeWorld(worldProvider);
                }
                // Seated players start together: frozen from before the
                // first tick until each has loaded.
                if (server.Players.PlayerCount > 0) server.Control.HoldStart();
                server.Reporting = launch.ServerReports?.Server(server, matchId.Value, launch.Source);
                match = new DedicatedServerMatch(matchId, server, port);
                match.MarkReady();
                return match;
            }
            catch (Exception preparationFailure)
            {
                await DisposeFailedMatchAsync(
                    match,
                    null,
                    null,
                    server,
                    preparationFailure);
                throw;
            }
        }

        private ValueTask<RemoteClientMatch> PrepareRemoteClientAsync(
            RemoteClientLaunch launch,
            CancellationToken cancellationToken) =>
            PrepareClientAsync(
                launch.Source,
                launch.PresentationBuilder,
                launch.Credential,
                async (client, token) =>
                {
                    if (launch.PreJoined is { } preJoined)
                    {
                        C3WorldFactory.Adopt(client, preJoined);
                        return;
                    }

                    Task<NetworkConnectEndpoint> endpoint = launch.Endpoint!;
                    var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (token.Register(() => canceled.TrySetResult(true)))
                    {
                        if (await Task.WhenAny(endpoint, canceled.Task) != endpoint)
                            throw new OperationCanceledException(token);
                    }

                    C3WorldFactory.Connect(client, await endpoint, Signals);
                },
                (matchId, client, presentation) =>
                    RemoteClientMatch.Start(matchId, client, presentation),
                cancellationToken, launch.ClientReports);

        private async ValueTask<ServerProcessMatch>
            PrepareServerProcessAsync(
                C3ServerProcessLaunch launch,
                CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            C3ServerProcess process = launch.Process ?? C3ServerProcess.Start(launch.Server);
            // The child holds the start for this load's progress too.
            process.Load = load;
            // A child that dies while the client waits for replicas fails the launch.
            using CancellationTokenSource childAlive =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _ = process.Exited.ContinueWith(
                _ =>
                {
                    try
                    {
                        childAlive.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The launch already finished.
                    }
                },
                TaskScheduler.Default);
            try
            {
                // The client loads the world from the child once it listens.
                var endpoint = new NetworkConnectEndpoint(launch.Server.ConnectAddress,
                    await process.WaitForReadyAsync(ServerProcessReadyTimeout, childAlive.Token));
                (IWorldSource source, C3PresentationBuilder presentation) =
                    await launch.OpenWorld(endpoint, childAlive.Token);
                return await PrepareClientAsync(
                    source,
                    presentation,
                    launch.Credential,
                    (client, _) =>
                    {
                        C3WorldFactory.Connect(client, endpoint, Signals);
                        return default;
                    },
                    (matchId, client, presentation) =>
                    {
                        ServerProcessMatch started = ServerProcessMatch.Start(matchId, client, presentation, process);
                        started.ReplayPath = launch.Server.ReplayPath;
                        started.Source = source;
                        return started;
                    },
                    childAlive.Token, launch.ClientReports);
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested &&
                      process.Exited.IsCompleted)
            {
                process.Dispose();
                throw process.StartFailure() ?? new InvalidOperationException(process.Exited.Result);
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }

        private async ValueTask<TMatch> PrepareClientAsync<TMatch>(
            IWorldSource source,
            C3PresentationBuilder? presentationBuilder,
            C3JoinCredential credential,
            Func<C3ClientSession, CancellationToken, ValueTask> connect,
            Func<MatchId, C3ClientSession, C3PresentationAttachment?, TMatch>
                createMatch,
            CancellationToken cancellationToken,
            IC3MatchReportTarget? reports = null)
            where TMatch : C3Match
        {
            C3FrameBudget preparationBudget = C3FrameBudget.ForLoading(load);
            WorldBootstrap bootstrap = await source.OpenAsync(cancellationToken, load);
            cancellationToken.ThrowIfCancellationRequested();
            await preparationBudget.YieldAsync(cancellationToken);
            MatchId matchId = new(Guid.NewGuid());
            C3ClientSession? client = null;
            C3PresentationAttachment? presentation = null;
            TMatch? match = null;
            try
            {
                using (C3LoadProfiler.Measure(load, "world/client preparation"))
                {
                    client = C3WorldFactory.PrepareClient(
                        matchId,
                        bootstrap.Catalogs,
                        credential,
                        session.Process);
                }

                C3ClientSession joining = client;
                // No match listens to the connection until the load ends; a
                // drop now, whatever its cause, ends the load with it.
                var transport = client.World.GetExistingSystemManaged<C3NetworkTransportSystem>();
                string? lost = null;
                void Lose(string reason) => lost ??= reason;
                transport.ServerDisconnected += Lose;
                C3ClientReplicationReceiveSystem replication =
                    client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
                void ThrowIfLost()
                {
                    if (lost == null) return;
                    throw new InvalidOperationException(replication.ProtocolFailure ??
                        $"The connection to the server was lost ({lost}).");
                }

                void Receive()
                {
                    joining.UpdatePrepared();
                    joining.Control.ReportProgress(load);
                    if (joining.Players.Rejection is { } rejection)
                    {
                        throw new C3JoinRejectedException(rejection);
                    }

                    ThrowIfLost();
                }

                using SnapshotBudget snapshotBudget = LoadingSnapshot(client, preparationBudget);
                // The bootstrap and the initial snapshot arrive while the
                // presentation prepares; its systems bind them after.
                Task connected = connect(client, cancellationToken).AsTask();
                if (presentationBuilder != null)
                {
                    using (C3LoadProfiler.Measure(load, "presentation/prepare"))
                    using (var preparing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        Task receiving = ReceiveWhilePreparingAsync(connected, Receive, preparing.Token);
                        try
                        {
                            presentation = await presentationBuilder(
                                new C3PresentationBuildInput(
                                    bootstrap,
                                    client,
                                    session,
                                    cancellationToken));
                        }
                        finally
                        {
                            preparing.Cancel();
                        }

                        await receiving;
                    }
                }

                await connected;

                if (presentation != null)
                {
                    using (C3LoadProfiler.Measure(load, "presentation/initial replicas"))
                    {
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            Receive();

                            if (presentation.PrepareInitialReplicas(
                                    maximumMilliseconds: preparationBudget.Milliseconds / 2))
                            {
                                break;
                            }

                            await preparationBudget.YieldAsync(cancellationToken);
                        }
                    }

                    await presentation.PrepareFirstFramesAsync(Receive, preparationBudget, cancellationToken);
                    await presentation.WaitForInitialGpuUploadsAsync(
                        preparationBudget,
                        cancellationToken);
                }

                // The match listens from here on.
                transport.ServerDisconnected -= Lose;
                ThrowIfLost();
                client.Reporting = reports?.Client(client, source, bootstrap);
                match = createMatch(matchId, client, presentation);
                match.MarkReady();
                return match;
            }
            catch (Exception preparationFailure)
            {
                await DisposeFailedMatchAsync(
                    match,
                    presentation,
                    client,
                    null,
                    preparationFailure);
                throw;
            }
        }

        // The replay's world is opened for its catalogs and presentation;
        // the client gets the replay's own bootstrap and initial snapshot
        // before the match is ready, and plays on from there once active.
        private async ValueTask<ReplayMatch> PrepareReplayAsync(
            ReplayLaunch launch,
            CancellationToken cancellationToken)
        {
            C3FrameBudget preparationBudget = C3FrameBudget.ForLoading(load);
            WorldBootstrap bootstrap = await launch.Source.OpenAsync(cancellationToken, load);
            cancellationToken.ThrowIfCancellationRequested();
            MatchId matchId = new(Guid.NewGuid());
            string working = session.Process.UserData.Working;
            C3ReplayPlayback playback = await Task.Run(() => C3ReplayPlayback.Open(launch.Path, working), cancellationToken);
            ReplayMatch match = await PrepareFeedAsync(matchId, bootstrap, playback, launch.PresentationBuilder, preparationBudget,
                null, cancellationToken);
            match.FilePath = launch.Path;
            return match;
        }

        // A feed played into a client of its own, from a file or a live
        // stream: the client gets the feed's bootstrap and initial snapshot
        // before the match is ready, and plays on from there once active.
        // The playback is the match's once this returns, disposed if it
        // throws. stream: the live feed, pumped while the client prepares.
        private async ValueTask<ReplayMatch> PrepareFeedAsync(MatchId matchId, WorldBootstrap bootstrap,
            C3ReplayPlayback playback, C3PresentationBuilder? presentationBuilder, C3FrameBudget preparationBudget,
            C3SpectatorStreamClient? stream, CancellationToken cancellationToken)
        {
            C3ClientSession? client = null;
            C3PresentationAttachment? presentation = null;
            ReplayMatch? match = null;
            try
            {
                client = C3WorldFactory.PrepareClient(matchId, bootstrap.Catalogs, C3JoinCredential.Generate(),
                    session.Process);
                if (stream != null)
                {
                    client.SpectatorChatSender = stream.SendChat;
                    stream.ChatReceived += client.RaiseSpectatorChat;
                }

                C3ReplayPlaybackSystem pacing = client.World.CreateSystemManaged<C3ReplayPlaybackSystem>();
                SimulationSystemGroup simulation = client.World.GetExistingSystemManaged<SimulationSystemGroup>();
                simulation.AddSystemToUpdateList(pacing);
                simulation.SortSystems();
                playback.Attach(client.World.GetExistingSystemManaged<C3NetworkTransportSystem>(),
                    bootstrap.Blueprint.Terrain);
                if (presentationBuilder != null)
                {
                    using (C3LoadProfiler.Measure(load, "presentation/prepare"))
                    {
                        presentation = await presentationBuilder(
                            new C3PresentationBuildInput(bootstrap, client, session, cancellationToken));
                    }
                }

                C3ClientReplicationReceiveSystem receive =
                    client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
                ulong firstTick = 0;
                using (C3LoadProfiler.Measure(load, "presentation/initial replicas"))
                using (LoadingSnapshot(client, preparationBudget))
                {
                    bool verified = false;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        stream?.Update();
                        client.UpdatePrepared();
                        if (receive.ProtocolFailure is { } failure)
                            throw new System.IO.InvalidDataException(failure);
                        // As a server does, the snapshot follows the
                        // client's bootstrap: earlier it would be dropped.
                        if (!verified && client.Bootstrap != null)
                        {
                            verified = true;
                            firstTick = playback.DeliverInitial();
                        }

                        if (verified && receive.IsReady && (presentation == null ||
                                presentation.PrepareInitialReplicas(
                                    maximumMilliseconds: preparationBudget.Milliseconds / 2)))
                        {
                            break;
                        }

                        await preparationBudget.YieldAsync(cancellationToken);
                    }
                }

                if (presentation != null)
                {
                    await presentation.PrepareFirstFramesAsync(() =>
                    {
                        stream?.Update();
                        client.UpdatePrepared();
                    }, preparationBudget, cancellationToken);
                    await presentation.WaitForInitialGpuUploadsAsync(preparationBudget, cancellationToken);
                }

                match = ReplayMatch.Start(matchId, client, presentation, playback, pacing, firstTick);
                match.MarkReady();
                return match;
            }
            catch (Exception preparationFailure)
            {
                if (stream != null && client != null) stream.ChatReceived -= client.RaiseSpectatorChat;
                if (match == null)
                {
                    playback.Dispose();
                }

                await DisposeFailedMatchAsync(
                    match,
                    presentation,
                    client,
                    null,
                    preparationFailure);
                throw;
            }
        }

        private async ValueTask<ReplayMatch> PrepareSpectatorStreamAsync(
            SpectatorStreamLaunch launch,
            CancellationToken cancellationToken)
        {
            C3FrameBudget preparationBudget = C3FrameBudget.ForLoading(load);
            WorldBootstrap bootstrap = await launch.Source.OpenAsync(cancellationToken, load);
            cancellationToken.ThrowIfCancellationRequested();
            MatchId matchId = new(Guid.NewGuid());
            C3SpectatorStreamClient stream = launch.Stream;
            if (!stream.IsAccepted)
                throw new InvalidOperationException(stream.Failure ?? "The spectator connection was not accepted.");

            uint reqId = stream.RequestStream(C3SpectatorStreamRequest.LiveEdge, includeBootstrap: true);
            byte[]? replicaBootstrap = null;
            C3SpectatorChunk? checkpoint = null;
            var initialBatches = new System.Collections.Generic.List<C3SpectatorChunk>();
            bool hasSnapshot = false;
            long lastChunkAt = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Update();
                if (stream.Failure is { } failed)
                    throw new InvalidOperationException(failed);

                while (stream.TryTakeChunk(out C3SpectatorChunk chunk))
                {
                    if (chunk.RequestId != reqId) continue;
                    lastChunkAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (chunk.Kind == C3SpectatorChunkKind.Bootstrap)
                    {
                        replicaBootstrap = chunk.Payload;
                    }
                    else if (chunk.Kind == C3SpectatorChunkKind.Checkpoint)
                    {
                        checkpoint = chunk;
                        hasSnapshot = true;
                    }
                    else if (chunk.Kind == C3SpectatorChunkKind.Batch)
                    {
                        initialBatches.Add(chunk);
                        if (!hasSnapshot && HasSnapshotEnd(chunk.Payload)) hasSnapshot = true;
                    }
                }

                if (replicaBootstrap != null && hasSnapshot)
                {
                    ulong highest = checkpoint?.Tick ?? 0;
                    foreach (C3SpectatorChunk b in initialBatches)
                        if (b.Tick > highest) highest = b.Tick;
                    double idle = lastChunkAt == 0
                        ? 0
                        : (System.Diagnostics.Stopwatch.GetTimestamp() - lastChunkAt) /
                          (double)System.Diagnostics.Stopwatch.Frequency;
                    if (highest >= stream.AllowedTick || idle >= 0.25) break;
                }

                await preparationBudget.YieldAsync(cancellationToken);
            }

            C3ReplayPlayback playback = C3ReplayPlayback.OpenStream(stream, replicaBootstrap!, checkpoint, initialBatches);
            return await PrepareFeedAsync(matchId, bootstrap, playback, launch.PresentationBuilder, preparationBudget,
                stream, cancellationToken);
        }

        private static bool HasSnapshotEnd(byte[] batch)
        {
            C3ReplayFeedCursor records = new(batch);
            while (records.MoveNext())
                if (records.Kind == C3ReplayRecordKind.EntitySnapshotEnd) return true;
            return false;
        }

        // Once connected, receive runs every frame until preparing is
        // cancelled; a failed connect leaves its failure to the caller.
        private static async Task ReceiveWhilePreparingAsync(Task connected, Action receive,
            CancellationToken preparing)
        {
            var frames = new C3FrameBudget(1d);
            try
            {
                while (!connected.IsCompleted || connected.IsCompletedSuccessfully)
                {
                    await frames.YieldAsync(preparing);
                    if (connected.IsCompletedSuccessfully) receive();
                }
            }
            catch (OperationCanceledException) when (preparing.IsCancellationRequested)
            {
            }
        }

        private static void RequireJoined(C3ClientSession client)
        {
            if (!client.Players.IsJoined)
            {
                if (client.Players.Rejection is { } rejection) throw new C3JoinRejectedException(rejection);
                throw new InvalidOperationException("The local player could not join.");
            }
        }

        // The presentation is built from the client's own source; it must be
        // the world the server simulates.
        // While the loading screen waits for the initial replicas, snapshot
        // materialization and replica binding split the loading budget.
        private static SnapshotBudget LoadingSnapshot(C3ClientSession client, C3FrameBudget budget)
        {
            C3ClientReplicationReceiveSystem receive = client.World
                .GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            double previous = receive.SnapshotMilliseconds;
            receive.SnapshotMilliseconds = budget.Milliseconds / 2;
            return new SnapshotBudget(receive, previous);
        }

        private readonly struct SnapshotBudget : IDisposable
        {
            private readonly C3ClientReplicationReceiveSystem receive;
            private readonly double previous;

            public SnapshotBudget(C3ClientReplicationReceiveSystem receive, double previous)
            {
                this.receive = receive;
                this.previous = previous;
            }

            public void Dispose() => receive.SnapshotMilliseconds = previous;
        }

        private static async ValueTask DisposeFailedMatchAsync(
            C3Match? match,
            C3PresentationAttachment? presentation,
            C3ClientSession? client,
            C3ServerSession? server,
            Exception preparationFailure)
        {
            Exception? teardownFailure = null;
            if (match != null)
            {
                try
                {
                    await match.DisposeAsync();
                }
                catch (Exception exception)
                {
                    teardownFailure = exception;
                }
            }
            else
            {
                if (presentation != null)
                {
                    try
                    {
                        await presentation.DisposeAsync();
                    }
                    catch (Exception exception)
                    {
                        teardownFailure = exception;
                    }
                }

                if (client != null)
                {
                    try
                    {
                        await client.DisposeAsync();
                    }
                    catch (Exception exception)
                    {
                        teardownFailure = teardownFailure == null
                            ? exception
                            : new AggregateException(
                                teardownFailure,
                                exception);
                    }
                }

                if (server != null)
                {
                    try
                    {
                        await server.DisposeAsync();
                    }
                    catch (Exception exception)
                    {
                        teardownFailure = teardownFailure == null
                            ? exception
                            : new AggregateException(
                                teardownFailure,
                                exception);
                    }
                }
            }

            if (teardownFailure != null)
            {
                throw new AggregateException(
                    "Match preparation and teardown both failed.",
                    preparationFailure,
                    teardownFailure);
            }
        }
    }
}
