// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;
using C3MapGenerator;
using C3Lobby;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Scripting;
using C3Net;

namespace C3Runtime
{
    internal delegate Task C3TakeOverRoom(Uri coordinator, string room, string summary, string credential,
        string secret, string passwordHash, C3PeerSignals signals,
        Action<IC3MatchReportTarget>? reportThrough,
        CancellationToken cancellationToken);

    // The process's headless server, one per process: the player entry
    // starts it (C3ProcessEntry).
    [Preserve]
    internal sealed class C3HeadlessHost
    {
        private static readonly Regex OldSnapshotCopy = new(@"\.m\d+\.c3match$", RegexOptions.IgnoreCase);

        // A server playing on after its host left ends this long after its
        // last player dropped, or after its match was decided.
        private static readonly TimeSpan HostlessTimeout = TimeSpan.FromMinutes(2);
        // The most a quit waits for its report and its taken room's close.
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

        // Takes an online host's coordinator room over once its host left:
        // the coordinator, the room and the summary to list it with
        // (C3ServerControl.Room), and the match's signals to carry
        // through it. C3DetachedRoom's. Completes once the room is let go
        // after the token is cancelled.
        private readonly C3TakeOverRoom? takeOverRoom;
        private readonly IC3MatchReports? reports;
        private CancellationTokenSource? takenRoom;
        private Task takenRoomReleased = Task.CompletedTask;

        private CancellationTokenSource? shutdown;
        private SynchronizationContext? mainThread;
        private string endReason = "The server shut down.";
        // The parent carries the match's ICE signals until it is gone.
        private bool parentCarriesSignals = true;
        private bool teardownComplete;
        private int exitCode;

        private C3HeadlessHost(C3TakeOverRoom? takeOverRoom, IC3MatchReports? reports)
        {
            this.takeOverRoom = takeOverRoom;
            this.reports = reports;
        }

        // Null when this process runs no headless server.
        internal static C3HeadlessHost? Start(C3Process process)
        {
            // A recording draws offscreen in batch mode too (C3CommandLineRecording).
            if (process.Settings.StartupFailed || !Application.isBatchMode || process.Config.Dev.Record.Length > 0)
            {
                return null;
            }

            // First thing: the parent of a local match names a build mismatch when it fails.
            new C3ServerControl.Build(C3Build.Identity).Send();
            C3HeadlessHost host = new(process.Online?.TakeOverRoom(process), process.Online?.Reports);
            if (process.Config.Dev.Standby)
            {
                _ = host.StandbyAsync(process);
                return host;
            }

            host.Begin(process);
            return host;
        }

        // A child its parent started before the match was chosen: it loads
        // the gameplay data, then runs as a child started with the command line its
        // parent sends (C3ServerProcess.Begin).
        private async Task StandbyAsync(C3Process process)
        {
            try
            {
                string root = process.Install.ResolveGameRoot(process.Config.Server.GameRoot);
                _ = PreloadAsync(process, root);
            }
            catch (DirectoryNotFoundException)
            {
            }

            IReadOnlyList<string>? arguments;
            try
            {
                arguments = await Task.Run(C3ServerProcess.ReadStandbyArguments);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException)
            {
                C3ServerFailure.Report($"The server did not receive its command line: {exception.Message}");
                Application.Quit(C3ServerExitCode.InvalidCommandLine);
                return;
            }

            if (arguments == null)
            {
                // The parent left before choosing a match.
                Application.Quit(C3ServerExitCode.Success);
                return;
            }

            process.Config.Replace(arguments);
            // The player may have turned addons on or off, or put new ones in
            // place, since this child booted: it reads the addons its parent
            // found, and its bots play by the addon settings it passes now.
            process.Install.ReloadAddons();
            process.Settings.Reload();
            Begin(process);
        }

        // The base game's catalogs, then those under the addons the player
        // has on, which a local match most likely names: one load after the
        // other, as the player's menu runs its own beside them. The match's
        // own run reports a failed load.
        private static async Task PreloadAsync(C3Process process, string root)
        {
            try { await C3WorldCatalogLoader.LoadAsync(root, CancellationToken.None); }
            catch (Exception) { return; }
            await C3WorldCatalogLoader.PreloadAddonDataAsync(process.Install, process.Settings.Current);
        }

        private void Begin(C3Process process)
        {
            // What a match may name here, for its log: what this server found.
            Debug.Log("C3 server addons: " + string.Join(", ", process.Install.Addons.Addons
                .Where(addon => addon.Source != C3AddonSource.BuiltIn).Select(addon => addon.Id + " (" + addon.Directory + ")")));
            try
            {
                if (C3HeadlessHostOptions.RoleOf(process.Config.Dev, process.Config.Match, process.Config.Server) !=
                    C3ServerRole.Dedicated)
                {
                    return;
                }
            }
            catch (C3CommandLineException exception)
            {
                Debug.LogError($"C3 headless host: {exception.Message}");
                C3ServerFailure.Report($"The server rejected its command line: {exception.Message}");
                Application.Quit(C3ServerExitCode.InvalidCommandLine);
                return;
            }

            C3HeadlessHostOptions options;
            try
            {
                options = C3HeadlessHostOptions.Read(process.Config.Sources);
            }
            catch (C3CommandLineException exception)
            {
                Debug.LogError($"C3 headless host: {exception.Message}");
                C3ServerFailure.Report($"The server rejected its command line: {exception.Message}");
                Application.Quit(C3ServerExitCode.InvalidCommandLine);
                return;
            }

            C3Background.Run("leftover match files", () => C3MatchFiles.DeleteLeftoversAsync(process.UserData),
                process.Lifetime);

            // Parallel jobs write their results in the order their workers
            // finish; on the main thread alone, in schedule order.
            if (process.Config.Dev.SingleThreaded) Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount = 0;
            Application.runInBackground = true;
            mainThread = SynchronizationContext.Current;
            shutdown = CancellationTokenSource.CreateLinkedTokenSource(
                process.Lifetime);
            Application.wantsToQuit += WantsToQuit;
            AppDomain.CurrentDomain.DomainUnload += DomainUnload;
            _ = RunAsync(process, options, shutdown.Token);
        }

        // Lets go of Unity's quit hooks when the process entry ends.
        internal void End()
        {
            Application.wantsToQuit -= WantsToQuit;
            AppDomain.CurrentDomain.DomainUnload -= DomainUnload;
            shutdown?.Cancel();
            shutdown?.Dispose();
            shutdown = null;
            mainThread = null;
            takenRoom?.Cancel();
            takenRoom = null;
        }

        private async Task RunAsync(
            C3Process process,
            C3HeadlessHostOptions options,
            CancellationToken cancellationToken)
        {
            using var session = C3Session.Create(process);
            C3MatchRuntime matchRuntime = session.Match;
            Task<IWorldSource>? generating = null;
            C3ServerSession? liveMatch = null;
            C3ServerConsoleInput? consoleLines = options.UsesConsole ? new(options.Stepped) : null;
            C3ServerConsole? liveConsole = null;
            try
            {
                if (consoleLines != null)
                {
                    StartInput("server console", consoleLines.ReadStream);
                    if (!options.Stepped)
                    {
                        liveConsole = C3ServerConsole.Live(new C3ServerConsole.LogWriter(), () => liveMatch,
                            match => C3ServerConsole.MatchScripts(match, process.Install.ResolveGameRoot(), process.UserData), () =>
                            {
                                endReason = "The console ended the match.";
                                shutdown?.Cancel();
                            });
                        C3Background.Run("server console", () => RunLiveConsoleAsync(consoleLines, liveConsole, cancellationToken),
                            cancellationToken);
                    }
                }

                // The map generates while the gameplay data loads; neither waits for the other.
                if (options.ContinuePath.Length == 0 &&
                    options.MatchSetup is { } early && TryResolveGameRoot(process.Install, options.GameRoot) is { } root)
                    generating = OpenGeneratedAsync(root, process.Install, early, session.Load, cancellationToken);
                exitCode = ResolveGameRoot(process.Install, options);
                if (exitCode != C3ServerExitCode.Success)
                {
                    return;
                }

                NetworkListenEndpoint endpoint = options.ListenEndpoint;
                // One line per log entry keeps the child's forwarded log readable.
                Application.SetStackTraceLogType(
                    LogType.Log,
                    StackTraceLogType.None);
                // A console's new and load play one match after another.
                while (true)
                {
                    // A hoster's server records into its match folder unless
                    // -c3-match names a file; the game's children get theirs
                    // from the game.
                    C3HeadlessHostOptions current = options;
                    C3DedicatedMatchPlan plan;
                    using (C3LoadProfiler.Measure(session.Load, "server/match file"))
                    plan = await C3DedicatedMatchPlan.PrepareAsync(current.GameRoot, process.Install,
                        process.UserData.Working,
                        C3DedicatedMatchPlan.Folder(process.UserData.Matches, current.ReplayPath, current.LocalPlayer),
                        process.Config.Server, current.ReplayPath,
                        current.ContinuePath.Length == 0 ? null : new C3DedicatedContinue(current.ContinuePath,
                            current.ContinueTick, current.ContinueMinute, current.ContinueRules),
                        () => OpenNewAsync(process, current, generating, session.Load, cancellationToken), cancellationToken);
                    Task<byte[]>? startingWorld = plan.StartingWorld;
                    DedicatedServerMatch match = await matchRuntime.LaunchAsync(
                        new DedicatedServerLaunch(
                            plan.Source,
                            endpoint,
                            options.Credential,
                            options.Roster)
                        {
                            Recording = plan.Recording(process.Config.Server, savesAs: process.Config.Dev.ChildServer),
                            Continued = plan.Continued,
                            Peers = process.Config.Dev.Peers,
                            ServerReports = options.LocalPlayer && process.Config.Dev.Peers ? reports : null,
                            ServerOptions = WithSpectatorPassword(C3ServerOptions.From(process), options.SpectatorPassword),
                            LocalName = options.PlayerName,
                            StartingWorld = startingWorld
                        },
                        cancellationToken);
                    // Its joiners load this world; the save may go after this.
                    if (startingWorld != null) await startingWorld;
                    Serve(match, options, matchRuntime.Signals, cancellationToken);
                    // The match's script runs with it; its quit ends the run.
                    if (process.Config.Dev.Script.Length != 0)
                        C3Scripting.C3ServerScripts.Launch(match.Server, process.Install.ResolveGameRoot(), process.Config.Dev.Script,
                            process.Config.Dev.ScriptArgs, process.UserData, code =>
                            {
                                exitCode = code;
                                endReason = "The match's script ended the run.";
                                shutdown?.Cancel();
                            });
                    bool peers = process.Config.Dev.Peers;
                    if (peers) new C3ServerControl.PeerIdentity(C3GnsLink.ProcessIdentity).Send();
                    Debug.Log($"C3 dedicated server listening on {endpoint.Address}:{match.Port}.");
                    // The parent of a local match is ready once it reads this.
                    new C3ServerControl.Listening(match.Port).Send();
                    if (!options.Stepped)
                    {
                        liveMatch = match.Server;
                        if (peers) await CarrySignalsAsync(matchRuntime.Signals, cancellationToken);
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }

                    IReadOnlyList<string>? next = await PlaySteppedAsync(match, consoleLines!, process.Install.Addons,
                        process.Install.ResolveGameRoot(), process.UserData, cancellationToken);
                    if (next == null)
                    {
                        endReason = "The console ended the match.";
                        return;
                    }

                    await matchRuntime.UnloadAsync();
                    string gameRoot = options.GameRoot;
                    process.Config.Replace(C3ServerConsole.Arguments(Environment.GetCommandLineArgs(), next));
                    options = C3HeadlessHostOptions.Read(process.Config.Sources);
                    options.GameRoot = gameRoot;
                    generating = null;
                }
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (GameplayFailure(exception) is { } gameplay)
            {
                exitCode = C3ServerExitCode.GameplayDataNotReady;
                Debug.LogError($"C3 server: {gameplay.Message}");
                C3ServerFailure.Report(gameplay.Message);
            }
            catch (Exception exception)
            {
                exitCode = C3ServerExitCode.Failure;
                string reason = options.ContinuePath.Length != 0 && exception is InvalidDataException
                    ? OldSnapshotCopy.IsMatch(options.ContinuePath)
                        // Bot corpora named their saves <match>.m<minute>.c3match.
                        ? "Saves beside a match (.mNN files) are gone: continue the match file itself with " +
                          "-c3-continue-minute."
                        : "The saved game could not be read. It may be damaged or from another build. " + exception.Message
                    : exception.Message.Split('\n')[0].Trim();
                C3ServerFailure.Report(reason);
                Debug.LogException(exception);
            }
            finally
            {
                // A server that stopped before it served observes the map's failure.
                _ = generating?.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                shutdown?.Cancel();
                consoleLines?.Stop();
                foreach (C3InputThread input in inputs) input.Stop();
                liveConsole?.Dispose();
                // The room ends at once only with its close sent: one cut by the
                // quit keeps its players waiting on the coordinator.
                if (!await C3DedicatedMatchEnd.RunAsync(matchRuntime, endReason, () =>
                    {
                        takenRoom?.Cancel();
                        return takenRoomReleased;
                    }, CloseTimeout))
                    exitCode = C3ServerExitCode.Failure;
                teardownComplete = true;
                Application.wantsToQuit -= WantsToQuit;
                AppDomain.CurrentDomain.DomainUnload -= DomainUnload;
                shutdown?.Dispose();
                shutdown = null;
                Application.Quit(exitCode);
            }
        }

        private static int ResolveGameRoot(C3GameInstallation install, C3HeadlessHostOptions options)
        {
            try
            {
                options.GameRoot = install.ResolveGameRoot(options.GameRoot);
                return C3ServerExitCode.Success;
            }
            catch (DirectoryNotFoundException exception)
            {
                Debug.LogError($"C3 server: {exception.Message}");
                C3ServerFailure.Report($"The server did not find the Cossacks 3 game data: {exception.Message}");
                return C3ServerExitCode.GameDataNotFound;
            }
        }

        // The match loads the catalogs of its own addons, and nothing loads
        // them before: a launch that failed on them, or on the presets a
        // generated map reads from the same data, exits with their code.
        private static Exception? GameplayFailure(Exception exception) => exception switch
        {
            C3GameplayDataException or C3PresetLoadException => exception,
            AggregateException all => all.InnerExceptions.Select(GameplayFailure).FirstOrDefault(found => found != null),
            { InnerException: { } inner } => GameplayFailure(inner),
            _ => null
        };

        // ResolveGameRoot reports a game root that is not found.
        private static string? TryResolveGameRoot(C3GameInstallation install, string gameRoot)
        {
            try { return install.ResolveGameRoot(gameRoot); }
            catch (DirectoryNotFoundException) { return null; }
        }

        // A new match's world: generated, or an original map.
        private static async Task<IWorldSource> OpenNewAsync(C3Process process, C3HeadlessHostOptions options,
            Task<IWorldSource>? generating, C3LoadProgress load, CancellationToken cancellationToken)
        {
            // The folders of the match's addons: an addon this server cannot load fails here, named.
            if (options.MatchSetup is { } named)
                Debug.Log("C3 match addons: " + string.Join(", ", C3MatchAddons.GeneratorSet(process.Install, named.Rules).Select(addon => addon.Directory)));
            return options.MatchSetup is { } setup
                ? await (generating ?? OpenGeneratedAsync(options.GameRoot, process.Install, setup, load, cancellationToken))
                : throw new NotSupportedException("This build opens no original .map files.");
        }

        // The same generator run as the client's Custom Game screen.
        private static async Task<IWorldSource> OpenGeneratedAsync(
            string gameRoot,
            C3GameInstallation install,
            C3MatchSetup setup,
            C3LoadProgress load,
            CancellationToken cancellationToken)
        {
            using var timing = C3LoadProfiler.Measure(load, "server/map generation");
            GeneratedMap map = await C3GeneratedWorldSource.GenerateAsync(gameRoot, install, setup, cancellationToken, load);
            return new C3GeneratedWorldSource(gameRoot, install, map, setup);
        }

        private void Serve(
            DedicatedServerMatch match,
            C3HeadlessHostOptions options,
            C3PeerSignals signals,
            CancellationToken cancellationToken)
        {
            World world = match.Server.World;
            match.Server.EnableTickLog();
            if (options.FixtureSupply > 0)
            {
                C3FixtureSupply.Grant(world.EntityManager, options.FixtureSupply);
            }

            SynchronizationContext context = mainThread ??
                throw new InvalidOperationException(
                    "The headless host has no main-thread context.");
            match.Server.Debug.Enabled = options.Debug || Debug.isDebugBuild;
            C3MatchControlServer control = match.Server.Control;
            PaceFrames(match);
            if (options.Speed is { } speed)
            {
                control.SetSpeed(C3HeadlessHostOptions.SpeedOf(speed,
                    C3WorldCatalogAccess.Get(match.Server.World.EntityManager).Presets));
            }

            if (options.Roster is { Hosted: true })
            {
                control.EndGrace = TimeSpan.FromSeconds(options.EndGraceSeconds);
            }

            Debug.Log(FormattableString.Invariant(
                $"C3 server match speed {control.Speed:0.##}x{(control.SpeedAdjustable ? " (adjustable)" : string.Empty)}."));
            // Raised inside the transport's update; unloading there would
            // dispose the world under a running system, so it waits a frame.
            control.ShutdownRequested += reason => context.Post(_ =>
            {
                Debug.Log($"C3 server shutting down: {reason}");
                endReason = reason;
                shutdown?.Cancel();
            }, null);
            if (options.LocalPlayer)
            {
                C3ChildProcess.BindToParent();
                StartInput("server parent watch", stdin => WaitForParentExit(stdin, context, match.Server, signals, options));
                _ = ReportConnectedPlayersAsync(match.Server.Players, cancellationToken);
            }
        }

        // The parent learns who still plays over the match's own links (a
        // hosted room's members on the coordinator may be gone meanwhile) and
        // who may still come back to it.
        private static async Task ReportConnectedPlayersAsync(C3MatchPlayersServer players,
            CancellationToken cancellationToken)
        {
            (int Connected, int Rejoinable) reported = (-1, -1);
            try
            {
                while (true)
                {
                    (int Connected, int Rejoinable) now = (players.ConnectedPlayers, players.RejoinablePlayers);
                    if (now != reported)
                    {
                        reported = now;
                        new C3ServerControl.Players(now.Connected, now.Rejoinable).Send();
                    }

                    await Awaitable.NextFrameAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        // Ticks come from the fixed-rate manager; the cap keeps an idle server
        // from spinning a core and bounds how late a tick starts: four frames
        // per tick at the match speed. A paused server only answers match
        // control, at one frame per tick. A hosted room's process paces too.
        internal static void PaceFrames(DedicatedServerMatch match)
        {
            C3MatchControlServer control = match.Server.Control;
            ushort ticksPerSecond = match.Server.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond;
            control.SpeedChanged += speed => CapFrameRate(ticksPerSecond, speed, control.IsPaused);
            control.PausedChanged += paused => CapFrameRate(ticksPerSecond, control.Speed, paused);
            CapFrameRate(ticksPerSecond, control.Speed, control.IsPaused);
        }

        private static void CapFrameRate(ushort ticksPerSecond, float speed, bool paused) =>
            Application.targetFrameRate = paused
                ? ticksPerSecond
                : (int)Math.Ceiling(4 * ticksPerSecond * Math.Max(1f, speed));

        // The match's ICE signals for players go to the parent, which carries
        // them through the game coordinator room.
        private async Task CarrySignalsAsync(C3PeerSignals signals, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && parentCarriesSignals)
            {
                while (signals.TryTake(out string peer, out byte[] signal))
                {
                    new C3ServerControl.PeerSignal(peer, signal).Send();
                }

                await Awaitable.NextFrameAsync(cancellationToken);
            }
        }

        private readonly List<C3InputThread> inputs = new();

        private void StartInput(string name, Action<Stream> read)
        {
            var input = new C3InputThread("C3 " + name, read);
            inputs.Add(input);
            input.Start();
        }

        internal static async Task RunLiveConsoleAsync(C3ServerConsoleInput input, C3ServerConsole console,
            CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && !console.Ended)
            {
                input.Update(console);
                if (input.Finished || console.Ended) return;
                await Awaitable.NextFrameAsync(cancellationToken);
            }
        }

        // A stepped console's new and load name the next match, and EOF ends the server.
        private static async Task<IReadOnlyList<string>?> PlaySteppedAsync(DedicatedServerMatch match,
            C3ServerConsoleInput input, C3AddonRegistry addons, string gameRoot, C3UserData userData, CancellationToken cancellationToken)
        {
            IRateManager rate = match.Server.World.GetExistingSystemManaged<SimulationSystemGroup>().RateManager;
            C3FixedRateManager clock = ((rate as C3ServerTickLog)?.Inner ?? rate) as C3FixedRateManager
                ?? throw new InvalidOperationException("The server has no fixed rate to step.");
            TextWriter consoleOutput = new C3ServerConsole.LogWriter();
            using C3ServerConsole console = C3ServerConsole.CreateStepped(match.Server.World, () => match.Server.Recorder, clock, consoleOutput,
                addons, () => C3ServerConsole.MatchScripts(match.Server, gameRoot, userData), match.Server);
            // The seed comes from whoever runs the console: one it does not
            // name was drawn, and only this line tells the match again.
            if (match.Server.Options.BotSeed == 0)
                consoleOutput.WriteLine(FormattableString.Invariant(
                    $"!drawn-seed seed={match.Server.World.GetExistingSystemManaged<C3Bot.C3BotSystem>().Seed}"));
            consoleOutput.WriteLine("!ready");
            while (!console.Ended)
            {
                input.Update(console);
                if (console.Ended) break;
                if (input.Finished) return null;

                // An idle console spins no core.
                Application.targetFrameRate = console.Busy ? -1 : 30;
                await Awaitable.NextFrameAsync(cancellationToken);
            }

            return console.Next;
        }

        // The parent of a local match holds the write end of stdin; the end
        // of the stream means the parent is gone. Before that it writes the
        // players' ICE signals for the match (C3ServerProcess.SendSignal) and
        // the room's news for the start hold, or holds local play while an
        // overlay is open.
        private void WaitForParentExit(Stream stdin, SynchronizationContext context, C3ServerSession server,
            C3PeerSignals signals, C3HeadlessHostOptions options)
        {
            C3MatchPlayersServer players = server.Players;
            bool playsOn = options.Roster != null;
            bool localPlay = !players.Multiplayer && IPAddress.IsLoopback(IPAddress.Parse(options.ListenEndpoint.Address));
            bool stopped = false;
            (Uri Coordinator, string Room, string Summary, string Credential, string Secret, string PasswordHash, string[] Members)? room = null;
            try
            {
                using var input = new StreamReader(stdin);
                while (input.ReadLine() is { } line)
                {
                    try
                    {
                        switch (C3ServerControl.Read(line))
                        {
                            case C3ServerControl.IceServers ice:
                                // Here, not posted: a player's first signal, on the
                                // next line, starts a connection with the servers set now.
                                C3GnsLink.SetIceServers(ice.Stun, ice.Turn, ice.Users, ice.Passwords);
                                Debug.Log("C3 server: uses the parent's ICE servers.");
                                break;
                            case C3ServerControl.Signal signal:
                                signals.Deliver(signal.Bytes);
                                break;
                            case C3ServerControl.PlayerProgress progress:
                                context.Post(_ => players.NoteProgress(progress.Player, progress.Progress), null);
                                break;
                            case C3ServerControl.PlayerLeft left:
                                context.Post(_ => players.LeftRoom(left.Player), null);
                                break;
                            case C3ServerControl.OverlayHold overlay when localPlay:
                                context.Post(_ =>
                                {
                                    if (server.State == WorldSessionState.Active) server.Control.SetOverlayHold(overlay.Held);
                                }, null);
                                break;
                            case C3ServerControl.Room message:
                                var online = (Coordinator: new Uri(message.Coordinator), Room: message.Id,
                                    Summary: message.Summary, Credential: message.Credential, Secret: message.Secret,
                                    PasswordHash: message.PasswordHash, Members: message.Members);
                                room = online;
                                string coordinatorToken = message.CoordinatorToken;
                                if (online.Credential.Length > 0 && reports != null)
                                    context.Post(_ =>
                                    {
                                        if (server.State != WorldSessionState.Disposed)
                                            server.Reporting?.Connect(reports.Target(
                                                online.Coordinator, coordinatorToken, online.Credential, online.Room), online.Members);
                                    }, null);
                                break;
                            case C3ServerControl.Stop:
                                stopped = true;
                                break;
                        }
                    }
                    catch (FormatException exception)
                    {
                        // The parent runs this build, so it never writes one; the
                        // next line still reads, and only the end of stdin is the
                        // parent gone.
                        Debug.LogError($"C3 server: the parent sent a malformed control message: {exception.Message}");
                    }
                }
            }
            catch (IOException)
            {
                // The parent is gone mid-line: the same as the end of stdin.
            }

            context.Post(_ =>
            {
                parentCarriesSignals = false;
                // The host may come back to its seat (AnyoneMayRejoin), so a
                // host that leaves no one else plays on for itself too.
                if (playsOn && !stopped && shutdown is { } running)
                {
                    Debug.Log("C3 server plays on without its host.");
                    server.HostLeft();
                    _ = ServeWithoutHostAsync(players, running.Token);
                    if (room is { } online && takeOverRoom != null)
                    {
                        takenRoom = CancellationTokenSource.CreateLinkedTokenSource(running.Token);
                        takenRoomReleased = takeOverRoom(online.Coordinator, online.Room, online.Summary,
                            online.Credential, online.Secret, online.PasswordHash, signals,
                            target =>
                            {
                                if (server.State != WorldSessionState.Disposed)
                                    server.Reporting?.Connect(target, online.Members);
                            },
                            takenRoom.Token);
                    }
                    return;
                }

                Debug.Log("C3 server shutting down: the parent process is gone.");
                endReason = "The parent process is gone.";
                shutdown?.Cancel();
            }, null);
        }

        // A server whose host left ends once nobody is left to play: at once
        // when no one is connected or may still rejoin, the host included, or
        // HostlessTimeout after everyone dropped or the match was decided.
        private async Task ServeWithoutHostAsync(C3MatchPlayersServer players, CancellationToken cancellationToken)
        {
            Stopwatch? dropped = null;
            Stopwatch? decided = null;
            try
            {
                while (true)
                {
                    bool connected = players.AnyoneConnected;
                    dropped = connected ? null : dropped ?? Stopwatch.StartNew();
                    if (players.MatchDecided) decided ??= Stopwatch.StartNew();
                    string? reason = !connected && !players.AnyoneMayRejoin ? "Every player has left."
                        : dropped?.Elapsed >= HostlessTimeout ? "Every player has dropped."
                        : decided?.Elapsed >= HostlessTimeout ? "The match is over."
                        : null;
                    if (reason != null)
                    {
                        Debug.Log($"C3 server shutting down: {reason}");
                        endReason = reason;
                        shutdown?.Cancel();
                        return;
                    }

                    await Awaitable.WaitForSecondsAsync(1, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static C3ServerOptions WithSpectatorPassword(C3ServerOptions options, string password)
        {
            options.SpectatorPassword = password;
            return options;
        }

        private bool WantsToQuit()
        {
            if (teardownComplete)
            {
                return true;
            }

            // Cancelling inline would run the whole teardown, its Application.Quit
            // included, inside this quit request (SIGTERM), and Unity drops it.
            mainThread?.Post(_ => shutdown?.Cancel(), null);
            return false;
        }

        private void DomainUnload(object? sender, EventArgs eventArgs)
        {
            shutdown?.Cancel();
        }
    }
}
