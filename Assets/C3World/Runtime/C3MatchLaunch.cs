// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using C3Net;
using C3Lobby;
using C3Runtime;

namespace C3World
{
    public abstract class C3MatchLaunch
    {
        private protected C3MatchLaunch()
        {
        }

        // A launch behind a loading screen reports its client loaded itself,
        // once the screen is hidden (C3MatchControlClient.ReportLoaded).
        // Otherwise the client reports when the match is activated.
        public bool DefersLoadedReport { get; set; }
        // Where an online room's match is recorded; null records nothing.
        internal IC3MatchReportTarget? ClientReports { get; set; }

        // The local player's name in local play: what its save and stats show.
        public string LocalName { get; set; } = C3MatchRoster.DefaultPlayerName;

        // What a server this launch runs in this process takes from the
        // process that launches it.
        public C3ServerOptions ServerOptions { get; set; } = new();
    }

    // What a match's server takes from the process that starts it.
    public sealed class C3ServerOptions
    {
        // The installation it runs from: its addons' bots play the AI seats,
        // a match file records its addons, and the editor's water brush lays
        // its coast tiles. Without one every AI seat stays idle.
        public C3GameInstallation? Install { get; set; }

        // The user's folders: a runtime the match makes for itself has its
        // scripts folder as @pkg and saves under its matches folder.
        public C3UserData? UserData { get; set; }

        // The runtime a room's script runs in, which becomes the match's.
        internal C3Scripting.C3ServerScripts? Scripts { get; set; }

        // The bot types this machine offers (C3Process.OfferedBots): the
        // first plays the AI countries of a match it seats itself. Without
        // them those countries stay idle.
        public IReadOnlyList<C3BotType>? OfferedBots { get; set; }

        // The hosting player's settings: a bot addon turned off there plays
        // no seat. Without them every installed one plays.
        public C3SettingsValues? Settings { get; set; }

        // What every seat's random numbers start from; 0 draws one (the dev
        // flag botSeed).
        public int BotSeed { get; set; }

        // Selected campaign mission difficulty (0..4); -1 keeps the map's default.
        public int MissionDifficulty { get; set; } = -1;

        // Ticks after its turn's start a bot's orders are admitted; null
        // keeps C3BotSystem's default (the dev flag botOrderDelayTicks).
        public int? BotOrderDelayTicks { get; set; }

        // The server times its systems per tick too (the dev flag
        // profileServerSystems).
        public bool ProfileSystems { get; set; }

        // Where the whole run's per-system percentiles go when the match
        // ends (the dev flag serverSystemsReport); empty writes none.
        public string SystemsReport { get; set; } = string.Empty;

        // Room password required from external spectators; empty allows anyone.
        [C3Secret]
        public string SpectatorPassword { get; set; } = string.Empty;

        // Maximum concurrent external spectators the server admits (capped at
        // C3SpectatorStreamServerSystem.MaximumConnections).
        public int MaxSpectators { get; set; } = C3SpectatorStreamServerSystem.MaximumConnections;

        // True when the match runs online behind the coordinator, which gates
        // AskHost spectator requests; LAN and standalone matches treat AskHost as Off.
        internal bool CoordinatorSpectators { get; set; }

        // What its world simulates by; tests change it.
        internal C3Gameplay.C3SimulationOptions Simulation { get; set; } = C3Gameplay.C3SimulationOptions.Default;

        // The editor state its map edits count in: the launching session's
        // (C3MatchRuntime sets it), which the servers Play puts in its
        // place keep.
        internal C3SessionEditor Editor { get; set; } = new();

        // The map its edits change beside the world: the map editor's
        // (C3MapEditor), which the servers Play puts in its place keep.
        internal C3MapState Map { get; set; } = new();

        public static C3ServerOptions From(C3Process process) => new()
        {
            Install = process.Install,
            UserData = process.UserData,
            OfferedBots = process.OfferedBots,
            Settings = process.Settings.Current,
            BotSeed = process.Config.Dev.BotSeed,
            BotOrderDelayTicks = process.Config.Dev.BotOrderDelayTicks,
            MissionDifficulty = process.Config.Match.MissionDifficulty is { } difficulty
                ? difficulty is >= 0 and <= 4 ? difficulty : throw new ArgumentOutOfRangeException(
                    nameof(process.Config.Match.MissionDifficulty), difficulty, "A mission difficulty is 0 to 4.")
                : -1,
            ProfileSystems = process.Config.Dev.ProfileServerSystems || process.Config.Dev.ServerSystemsReport.Length != 0,
            SystemsReport = process.Config.Dev.ServerSystemsReport
        };
    }

    public sealed class OfflineMatchLaunch : C3MatchLaunch
    {
        public OfflineMatchLaunch(IWorldSource source)
        {
            Source = source;
        }

        public IWorldSource Source { get; }

        // The editor grants authoring sight before the first entity snapshot.
        internal bool Editing { get; set; }

        // Where the server records the match; null records nothing.
        public C3ReplayRecording? Recording { get; set; }

        // A match continued from a save: the server starts from this world
        // snapshot of the source's world, and seats its roster.
        internal C3WorldSnapshot? Continued { get; set; }

        // The continued save's countries as Custom Game seated them: a bot
        // plays each country that has one, the local player every other.
        // Null seats the saved roster.
        public IReadOnlyList<C3RosterCountry>? Countries { get; set; }

        internal C3PresentationBuilder? PresentationBuilder { get; }
        internal Action<C3ServerSession>? ConfigureServer { get; }

        internal OfflineMatchLaunch(
            IWorldSource source,
            C3PresentationBuilder presentationBuilder,
            Action<C3ServerSession>? configureServer = null)
            : this(source)
        {
            PresentationBuilder = presentationBuilder;
            ConfigureServer = configureServer;
        }
    }

    internal delegate ValueTask<C3PresentationAttachment>
        C3PresentationBuilder(C3PresentationBuildInput input);

    internal readonly struct C3PresentationBuildInput
    {
        public C3PresentationBuildInput(
            WorldBootstrap bootstrap,
            C3ClientSession client,
            C3Runtime.C3Session? session,
            CancellationToken cancellationToken)
        {
            Bootstrap = bootstrap;
            Client = client;
            Session = session;
            CancellationToken = cancellationToken;
        }

        public WorldBootstrap Bootstrap { get; }
        public C3ClientSession Client { get; }
        // The session whose interface the HUD joins; none outside one.
        public C3Runtime.C3Session? Session { get; }
        public CancellationToken CancellationToken { get; }
    }

    public sealed class DedicatedServerLaunch : C3MatchLaunch
    {
        // A LAN or coordinator match passes its finalized roster. Otherwise
        // a local player with the given credential gets the local roster
        // (C3MatchRoster.Local); without one nobody can join (scenario mode).
        public DedicatedServerLaunch(
            IWorldSource source,
            NetworkListenEndpoint endpoint,
            C3JoinCredential localHuman = default,
            C3MatchRoster? roster = null)
        {
            Source = source;
            if (!endpoint.IsValid)
            {
                throw new ArgumentException(
                    "The listen endpoint is invalid.",
                    nameof(endpoint));
            }

            if (roster != null && localHuman.IsValid)
            {
                throw new ArgumentException(
                    "A roster carries every credential; a local human is for local play.",
                    nameof(localHuman));
            }

            Endpoint = endpoint;
            LocalHuman = localHuman;
            Roster = roster;
        }

        public IWorldSource Source { get; }
        public NetworkListenEndpoint Endpoint { get; }
        public C3JoinCredential LocalHuman { get; }
        public C3MatchRoster? Roster { get; }

        // Where the server records the match; null records nothing.
        public C3ReplayRecording? Recording { get; set; }

        // An online room's server: players also connect peer-to-peer.
        public bool Peers { get; set; }
        // An online room's server records its match; null records nothing.
        internal IC3MatchReports? ServerReports { get; set; }

        // A match continued from a save, as for OfflineMatchLaunch; a room's
        // roster seats the save's countries instead of its saved players.
        internal C3WorldSnapshot? Continued { get; set; }

        // A saved match's starting world, which the server sends the players
        // that join (C3PreJoinServerSystem.ServeWorld); null for a match its
        // joiners generate themselves.
        public Task<byte[]>? StartingWorld { get; set; }
    }

    public sealed class RemoteClientLaunch : C3MatchLaunch
    {
        // The credential of the human seat this client joins, handed over
        // out of band by whoever launched the match. The client decodes the
        // server's replica bootstrap with the catalogs of its own source.
        // A launch with a presentation waits for that bootstrap and checks it
        // is the source's world; a headless launch is ready at connect, before
        // the bootstrap arrives, so nothing compares them (a bootstrap naming
        // definitions the source's catalogs lack still fails to decode).
        public RemoteClientLaunch(
            IWorldSource source,
            NetworkConnectEndpoint endpoint,
            C3JoinCredential credential)
        {
            if (!endpoint.IsValid)
            {
                throw new ArgumentException(
                    "The connect endpoint is invalid.",
                    nameof(endpoint));
            }

            if (!credential.IsValid)
            {
                throw new ArgumentException(
                    "A remote client joins with a credential.",
                    nameof(credential));
            }

            Source = source ?? throw new ArgumentNullException(nameof(source));
            Endpoint = Task.FromResult(endpoint);
            Credential = credential;
        }

        public IWorldSource Source { get; }
        public C3JoinCredential Credential { get; }

        // Completes with where the match runs: a LAN joiner learns it while
        // it loads, and connects once it is known. Null for a launch that
        // adopts a pre-join connection instead.
        internal Task<NetworkConnectEndpoint>? Endpoint { get; }

        // The pre-join connection this client joins over:
        // the owner keeps updating it until the launch adopts it.
        internal C3PreJoinClient? PreJoined { get; }

        internal C3PresentationBuilder? PresentationBuilder { get; }

        internal RemoteClientLaunch(
            IWorldSource source,
            NetworkConnectEndpoint endpoint,
            C3JoinCredential credential,
            C3PresentationBuilder presentationBuilder)
            : this(source, endpoint, credential)
        {
            PresentationBuilder = presentationBuilder;
        }

        internal RemoteClientLaunch(
            IWorldSource source,
            Task<NetworkConnectEndpoint> endpoint,
            C3JoinCredential credential,
            C3PresentationBuilder presentationBuilder)
        {
            if (!credential.IsValid)
            {
                throw new ArgumentException(
                    "A remote client joins with a credential.",
                    nameof(credential));
            }

            Source = source ?? throw new ArgumentNullException(nameof(source));
            Endpoint = endpoint;
            Credential = credential;
            PresentationBuilder = presentationBuilder;
        }

        internal RemoteClientLaunch(
            IWorldSource source,
            C3PreJoinClient preJoined,
            C3JoinCredential credential,
            C3PresentationBuilder? presentationBuilder)
        {
            if (!credential.IsValid)
            {
                throw new ArgumentException(
                    "A remote client joins with a credential.",
                    nameof(credential));
            }

            Source = source ?? throw new ArgumentNullException(nameof(source));
            PreJoined = preJoined ?? throw new ArgumentNullException(nameof(preJoined));
            Credential = credential;
            PresentationBuilder = presentationBuilder;
        }
    }

    // A match whose server runs in a child process of this client: local
    // play, or a LAN host that started the child before handing out the
    // port.
    public sealed class C3ServerProcessLaunch : C3MatchLaunch
    {
        // openWorld: the match's world from the child once it listens there,
        // as every player gets it, and how it is drawn.
        // process: a child this client already started; the match takes
        // ownership.
        internal C3ServerProcessLaunch(
            C3ServerProcessStartInfo server,
            C3JoinCredential credential,
            Func<NetworkConnectEndpoint, CancellationToken, Task<(IWorldSource Source, C3PresentationBuilder Presentation)>> openWorld,
            C3ServerProcess? process = null)
        {
            Server = server;
            Credential = credential;
            OpenWorld = openWorld;
            Process = process;
        }

        internal C3ServerProcessStartInfo Server { get; }
        internal C3ServerProcess? Process { get; }

        // The credential this client passed to the child for its own seat.
        internal C3JoinCredential Credential { get; }
        internal Func<NetworkConnectEndpoint, CancellationToken, Task<(IWorldSource Source, C3PresentationBuilder Presentation)>> OpenWorld { get; }
    }

    // Plays a replay archive on the world the archive itself carries.
    public sealed class ReplayLaunch : C3MatchLaunch
    {
        public ReplayLaunch(string path, C3MatchWorldSource source)
        {
            Path = path;
            Source = source;
        }

        public string Path { get; }
        public C3MatchWorldSource Source { get; }
        internal C3PresentationBuilder? PresentationBuilder { get; }

        internal ReplayLaunch(string path, C3MatchWorldSource source, C3PresentationBuilder presentationBuilder)
            : this(path, source)
        {
            PresentationBuilder = presentationBuilder;
        }
    }

    // Streams a running match as an external delayed spectator over a live
    // C3SpectatorStreamClient connection.
    public sealed class SpectatorStreamLaunch : C3MatchLaunch
    {
        internal SpectatorStreamLaunch(C3SpectatorStreamClient stream, IWorldSource source,
            C3PresentationBuilder? presentationBuilder = null)
        {
            Stream = stream ?? throw new ArgumentNullException(nameof(stream));
            Source = source ?? throw new ArgumentNullException(nameof(source));
            PresentationBuilder = presentationBuilder;
        }

        public C3SpectatorStreamClient Stream { get; }
        public IWorldSource Source { get; }
        internal C3PresentationBuilder? PresentationBuilder { get; }
    }

}
