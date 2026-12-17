// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Scripting;
using C3Net;

namespace C3Presentation
{
    // The process's scripted player, one per process: the player entry
    // starts it (C3ProcessEntry).
    [Preserve]
    internal sealed class C3PlayerHost
    {
        private CancellationTokenSource? shutdown;
        private bool teardownComplete;
        private int exitCode;

        // Null when this process plays no scripted match.
        internal static C3PlayerHost? Start(C3Process process)
        {
#if UNITY_EDITOR
            return null;
#else
            if (process.Settings.StartupFailed || !process.Config.Dev.PlayerHost)
            {
                return null;
            }

            C3PlayerHostOptions options;
            try
            {
                options = C3PlayerHostOptions.Read(process.Config.Sources);
            }
            catch (Exception exception) when (
                exception is C3CommandLineException or ArgumentException)
            {
                Debug.LogError($"C3 player host: {exception.Message}");
                Application.Quit(2);
                return null;
            }

            try
            {
                EnsureRuntime();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                Application.Quit(2);
                return null;
            }

            C3PlayerHost host = new();
            Application.runInBackground = true;
            host.shutdown = CancellationTokenSource.CreateLinkedTokenSource(
                process.Lifetime);
            Application.wantsToQuit += host.WantsToQuit;
            AppDomain.CurrentDomain.DomainUnload += host.DomainUnload;
            _ = host.RunAsync(process, options, host.shutdown.Token);
            return host;
#endif
        }

        // Lets go of Unity's quit hooks when the process entry ends.
        internal void End()
        {
            Application.wantsToQuit -= WantsToQuit;
            AppDomain.CurrentDomain.DomainUnload -= DomainUnload;
            shutdown?.Cancel();
            shutdown?.Dispose();
            shutdown = null;
        }

        private static void EnsureRuntime()
        {
            // C3EcsBootstrap ran.
            if (World.DefaultGameObjectInjectionWorld != null)
            {
                return;
            }

            if (World.All.Count != 0)
            {
                throw new InvalidOperationException(
                    "The C3 player host cannot initialize beside an existing ECS world.");
            }

            new C3EcsBootstrap().Initialize("C3 Player Process Infrastructure");
        }

        private async Task RunAsync(
            C3Process process,
            C3PlayerHostOptions options,
            CancellationToken cancellationToken)
        {
            using var session = C3Session.Create(process);
            process.DebugWindow?.Attach(session);
            C3MatchRuntime matchRuntime = session.Match;
            try
            {
                IWorldSource? source = await options.OpenSourceAsync(process, cancellationToken);
                using CancellationTokenSource launchTimeout =
                    CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken);
                launchTimeout.CancelAfter(options.LaunchTimeout);
                C3Match match = await matchRuntime.LaunchAsync(
                    options.CreateLaunch(process, source),
                    launchTimeout.Token);
                Debug.Log(
                    $"C3 player started {options.ModeName} match " +
                    $"{match.MatchId}.");
                // Only in a user database of its own: the default is the player's.
                if (options is C3HostPlayerHostOptions remembering && process.Config.Dev.UserDatabase.Length != 0)
                {
                    C3RememberedMatch.OfHost(match, remembering.Credential, remembering.MatchSetup,
                        null, null)?.Save(process.Profile);
                }

                if (options is C3HostPlayerHostOptions { LeavesOnceJoined: true } host &&
                    match is ServerProcessMatch hosted)
                {
                    while (hosted.OthersPlaying < host.OtherPlayers)
                        await Awaitable.WaitForSecondsAsync(1, cancellationToken);
                    Debug.Log($"C3 player host leaves its match to {hosted.OthersPlaying} other players.");
                    return;
                }

                if (options.LoggedUnits > 0)
                {
                    await LogUnitsAsync(match, options.LoggedUnits, cancellationToken);
                }

                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                exitCode = 1;
                Debug.LogException(exception);
            }
            finally
            {
                try
                {
                    await matchRuntime.UnloadAsync();
                }
                catch (Exception exception)
                {
                    exitCode = 1;
                    Debug.LogException(exception);
                }

                teardownComplete = true;
                Application.wantsToQuit -= WantsToQuit;
                AppDomain.CurrentDomain.DomainUnload -= DomainUnload;
                shutdown?.Dispose();
                shutdown = null;
                Application.Quit(exitCode);
            }
        }

        // Diagnostics for multiplayer checks: once per second, the client pose
        // and rendered animation of the first units of every slot, and the
        // server pose of the same units (answered when the server has -c3-debug).
        internal static async Task LogUnitsAsync(
            C3Match match,
            int unitsPerSlot,
            CancellationToken cancellationToken)
        {
            C3ClientSession client = match.Sessions.OfType<C3ClientSession>().Single();
            client.Debug.PoseReceived += pose => Debug.Log(pose.Found
                ? FormattableString.Invariant(
                    $"C3 server pose: label={pose.Label} id={pose.EntityId} tick={pose.Tick} position={pose.Position.x:F2},{pose.Position.z:F2} yaw={pose.Yaw:F1} interest={pose.Interest:X}")
                : $"C3 server pose: label={pose.Label} id={pose.EntityId} missing");
            Debug.Log($"C3 player controls {client.ControlledSlots}; roster: " +
                string.Join("; ", client.Roster.Players));
            client.Players.RosterChanged += () => Debug.Log("C3 player roster: " +
                string.Join("; ", client.Roster.Players));
            EntityManager entities = client.World.EntityManager;
            using EntityQuery units = entities.CreateEntityQuery(
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<C3Unit>());
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            while (!cancellationToken.IsCancellationRequested && client.State == WorldSessionState.Active)
            {
                using NativeArray<Entity> found = units.ToEntityArray(Allocator.Temp);
                var logged = found
                    .Select(entity => (Entity: entity,
                        Id: entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                        Owner: entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value))
                    .GroupBy(unit => unit.Owner)
                    .OrderBy(group => group.Key)
                    .SelectMany(group => group.OrderBy(unit => unit.Id).Take(unitsPerSlot));
                double seconds = clock.Elapsed.TotalSeconds;
                // Every unit this client holds, by owner: what fog lets it know.
                Debug.Log(FormattableString.Invariant($"C3 held: t={seconds:F0} local={client.ControlledSlots} ") +
                    string.Join(" ", found
                        .Select(entity => (Id: entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                            Owner: entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value))
                        .GroupBy(unit => unit.Owner)
                        .OrderBy(group => group.Key)
                        .Select(group => $"slot{group.Key}=[{string.Join(",", group.Select(unit => unit.Id).OrderBy(id => id))}]")));
                using EntityQuery replicaClock = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
                double viewTick = replicaClock.TryGetSingleton(out C3ReplicaClock view) ? view.ViewTick : 0;
                foreach (var unit in logged)
                {
                    LocalTransform pose = entities.GetComponentData<LocalTransform>(unit.Entity);
                    float3 forward = math.mul(pose.Rotation, new float3(0f, 0f, 1f));
                    byte kind = entities.HasComponent<C3ObjectAnimationRuntime>(unit.Entity)
                        ? entities.GetComponentData<C3ObjectAnimationRuntime>(unit.Entity).RenderedKind
                        : (byte)0;
                    string label = FormattableString.Invariant($"t={seconds:F0}");
                    client.Debug.QueryPose(unit.Id, label);
                    Debug.Log(FormattableString.Invariant(
                        $"C3 unit: {label} local={client.ControlledSlots} speed={client.Control.Speed:0.##} viewTick={viewTick:F1} id={unit.Id} owner={unit.Owner} client={pose.Position.x:F2},{pose.Position.z:F2} yaw={math.degrees(math.atan2(forward.x, forward.z)):F1} renderedKind={kind}"));
                }

                await Awaitable.WaitForSecondsAsync(1f, cancellationToken);
            }
        }

        private bool WantsToQuit()
        {
            if (teardownComplete)
            {
                return true;
            }

            shutdown?.Cancel();
            return false;
        }

        private void DomainUnload(object sender, EventArgs eventArgs)
        {
            shutdown?.Cancel();
        }
    }

    internal abstract class C3PlayerHostOptions
    {
        private protected C3PlayerHostOptions(
            string gameRoot,
            string mapPath,
            C3MatchSetup? matchSetup,
            TimeSpan launchTimeout,
            int loggedUnits)
        {
            GameRoot = gameRoot;
            MapPath = mapPath;
            MatchSetup = matchSetup;
            LaunchTimeout = launchTimeout;
            LoggedUnits = loggedUnits;
        }

        public string GameRoot { get; }
        public string MapPath { get; }

        // A generated match: the map is regenerated from the setup, like the
        // child server does.
        public C3MatchSetup? MatchSetup { get; }
        public TimeSpan LaunchTimeout { get; }

        // -c3-log-units: units per slot logged once per second.
        public int LoggedUnits { get; }
        public abstract string ModeName { get; }

        // source: null where the match's server sends the world.
        public abstract C3MatchLaunch CreateLaunch(C3Process process, IWorldSource? source);

        public virtual async Task<IWorldSource?> OpenSourceAsync(C3Process process, CancellationToken cancellationToken)
        {
            if (MatchSetup is not { } setup)
            {
                throw new NotSupportedException("This build opens no original .map files.");
            }

            GeneratedMap map = await C3GeneratedWorldSource.GenerateAsync(GameRoot, process.Install, setup, cancellationToken);
            return new C3GeneratedWorldSource(GameRoot, process.Install, map, setup);
        }

        public static C3PlayerHostOptions Read(C3ConfigSources sources)
        {
            C3ServerConfig server = C3Config.Bind<C3ServerConfig>(sources);
            C3MatchInput match = C3Config.Bind<C3MatchInput>(sources);
            C3DevFlags dev = C3Config.Bind<C3DevFlags>(sources);
            if (server.GameRoot.Length == 0)
            {
                throw new C3CommandLineException("-c3-game-root", "The player host needs a game root.");
            }

            if ((match.MapFile.Length != 0) == match.HasSetup)
            {
                throw new C3CommandLineException("-c3-map-file", "Either a map file or a map and slots are required.");
            }

            C3MatchSetup? setup = null;
            if (match.HasSetup)
            {
                try
                {
                    setup = C3MatchSetup.FromInput(match);
                }
                catch (Exception exception) when (
                    exception is FormatException or ArgumentException or OverflowException)
                {
                    throw new C3CommandLineException("-c3-map", $"The match setup is invalid: {exception.Message}");
                }
            }

            return (dev.Mode ?? C3LaunchMode.Offline) switch
            {
                C3LaunchMode.Offline => new C3OfflinePlayerHostOptions(server.GameRoot, match.MapFile, setup, dev.LogUnits),
                C3LaunchMode.Remote => new C3RemotePlayerHostOptions(
                    server.GameRoot,
                    match.MapFile,
                    setup,
                    new NetworkConnectEndpoint(
                        dev.ConnectAddress,
                        server.Port > 0
                            ? checked((ushort)server.Port)
                            : throw new C3CommandLineException("-c3-port", "A remote player host needs a port.")),
                    Credential(match),
                    TimeSpan.FromSeconds(dev.ConnectTimeoutSeconds),
                    dev.LogUnits),
                C3LaunchMode.Host => new C3HostPlayerHostOptions(
                    server.GameRoot,
                    setup ?? throw new C3CommandLineException("-c3-map", "A host generates its map from a setup."),
                    Roster(match),
                    match.MatchFile,
                    dev.PlayerQuit,
                    dev.LogUnits),
                _ => throw new C3CommandLineException("-c3-mode", "A player host runs in offline, remote or host mode.")
            };
        }

        private static C3MatchRoster Roster(C3MatchInput match)
        {
            try
            {
                return C3MatchRoster.FromInput(match);
            }
            catch (FormatException)
            {
                throw new C3CommandLineException("-c3-player", "The player items are invalid.");
            }
        }

        // The seat this remote client joins, handed over by whoever launched
        // the match.
        private static C3JoinCredential Credential(C3MatchInput match)
        {
            try
            {
                return C3JoinCredential.Parse(match.Credential);
            }
            catch (FormatException exception)
            {
                throw new C3CommandLineException("-c3-credential", exception.Message);
            }
        }
    }

    internal sealed class C3OfflinePlayerHostOptions : C3PlayerHostOptions
    {
        public C3OfflinePlayerHostOptions(
            string gameRoot,
            string mapPath,
            C3MatchSetup? matchSetup,
            int loggedUnits)
            : base(
                gameRoot,
                mapPath,
                matchSetup,
                TimeSpan.FromMinutes(10),
                loggedUnits)
        {
        }

        public override string ModeName => "offline";

        public override C3MatchLaunch CreateLaunch(C3Process process, IWorldSource? source) => source switch
        {
            C3GeneratedWorldSource generated => C3PresentationLaunch.CreateOffline(process, generated),
            _ => throw new ArgumentException("The player host opens maps and generated setups.", nameof(source))
        };
    }

    internal sealed class C3RemotePlayerHostOptions : C3PlayerHostOptions
    {
        private readonly NetworkConnectEndpoint endpoint;
        private readonly C3JoinCredential credential;

        public C3RemotePlayerHostOptions(
            string gameRoot,
            string mapPath,
            C3MatchSetup? matchSetup,
            NetworkConnectEndpoint connectEndpoint,
            C3JoinCredential credential,
            TimeSpan launchTimeout,
            int loggedUnits)
            : base(gameRoot, mapPath, matchSetup, launchTimeout, loggedUnits)
        {
            endpoint = connectEndpoint;
            this.credential = credential;
        }

        public override string ModeName => $"remote {endpoint}";

        // The match's world comes from its server.
        public override async Task<IWorldSource?> OpenSourceAsync(C3Process process, CancellationToken cancellationToken) =>
            await C3LanMatchLaunch.FetchWorldAsync(process, GameRoot, endpoint, credential, null, cancellationToken);

        public override C3MatchLaunch CreateLaunch(C3Process process, IWorldSource? source) =>
            C3PresentationLaunch.CreateRemote(process, source!, endpoint, credential);
    }

    // A LAN host: its child server seats every -c3-player item, and this
    // process plays the host's seat. The server
    // records to -c3-match, else to a new match file. With -c3-player-quit the host leaves
    // once every other player has joined. With -c3-user-database it
    // remembers its match there, as the game's host does.
    internal sealed class C3HostPlayerHostOptions : C3PlayerHostOptions
    {
        private readonly C3MatchRoster roster;
        private readonly string replayPath;

        public C3HostPlayerHostOptions(
            string gameRoot,
            C3MatchSetup matchSetup,
            C3MatchRoster roster,
            string replayPath,
            bool leavesOnceJoined,
            int loggedUnits)
            : base(gameRoot, string.Empty, matchSetup, TimeSpan.FromMinutes(10), loggedUnits)
        {
            this.roster = roster;
            this.replayPath = replayPath;
            LeavesOnceJoined = leavesOnceJoined;
        }

        public bool LeavesOnceJoined { get; }
        public int OtherPlayers => roster.Players.Count - 1;
        public C3JoinCredential Credential => roster.Players.First(player => player.IsHost).Credential;

        public override string ModeName => "host";

        // Its child generates the map; this process loads it from there.
        public override Task<IWorldSource?> OpenSourceAsync(C3Process process, CancellationToken cancellationToken) =>
            Task.FromResult<IWorldSource?>(null);

        public override C3MatchLaunch CreateLaunch(C3Process process, IWorldSource? source)
        {
            string server = C3ServerProcessSettings.ResolveLanExecutable(process) ??
                throw new InvalidOperationException("Hosting needs the built game.");
            var options = new C3ServerProcessOptions(server, "0.0.0.0")
            {
                ReplayPath = replayPath.Length == 0 ? C3MatchFiles.NewMatchFile(process.UserData) : replayPath,
                AutosaveSeconds = C3MatchSave.LocalAutosaveSeconds(process)
            };
            return C3PresentationLaunch.FromChild(process,
                C3ServerProcessStartInfo.ForSetup(options, GameRoot, MatchSetup!, roster), Credential, GameRoot);
        }
    }
}
