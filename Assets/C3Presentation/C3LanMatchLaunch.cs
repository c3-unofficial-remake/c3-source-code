// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3World;
using C3Net;

namespace C3Presentation
{
    // The host's start sequence of a LAN room.
    // Creating it sends every joiner Start with only its own
    // credential, so the whole room loads together, and spawns the child
    // server on every interface with the final roster. Once the child
    // reports its port, every joiner gets MatchServer. JoinAsync then joins
    // the host's own server over loopback.
    //
    // An online room's server also accepts peer-to-peer connections:
    // MatchServer carries its identity, and the room's peers carry the
    // players' ICE signals to it.
    internal sealed class C3HostLaunch
    {
        private static readonly TimeSpan ServerReadyTimeout = TimeSpan.FromMinutes(3);

        private readonly C3Process host;
        private readonly C3LobbyStart start;
        private readonly C3ServerProcessOptions options;
        private readonly string gameRoot;
        private readonly IC3MatchServerPeers? peers;
        private readonly C3ServerProcessStartInfo server;
        private readonly C3ServerProcess process;
        private readonly bool resumed;
        private string[] roomMembers = Array.Empty<string>();

        // peers: an online room's, null on the LAN. savePath: the host's
        // copy of the save a room continues, which the match goes on in.
        public static C3HostLaunch Create(C3Process host, C3LobbyHost lobby, C3LobbyStart start, string gameRoot,
            string serverExecutable,
            IC3MatchServerPeers? peers, CancellationToken cancellationToken, string? savePath = null, ulong? saveTick = null)
        {
            List<string> arguments = new();
            // A host started with -c3-debug hands it to its server (measurement).
            if (host.Config.Dev.Debug) arguments.Add("-c3-debug");
            if (peers != null) arguments.Add(C3ServerProcess.PeersArgument);
            arguments.AddRange(C3ServerProcessSettings.AddonArguments(host));
            var options = new C3ServerProcessOptions(serverExecutable, "0.0.0.0", arguments.ToArray())
            {
                ReplayPath = savePath ?? C3MatchFiles.NewMatchFile(host.UserData),
                AutosaveSeconds = C3MatchSave.LocalAutosaveSeconds(host),
                CheckpointsKept = host.Config.Server.CheckpointsKept,
                SpectatorPassword = lobby.State.Password
            };
            var server = start.Setup is { } setup
                ? C3ServerProcessStartInfo.ForSetup(options, gameRoot, setup, start.Roster)
                : C3ServerProcessStartInfo.ForContinue(options, gameRoot,
                    savePath ?? throw new ArgumentException("A room continuing a save needs its file.", nameof(savePath)),
                    start.Roster, saveTick, start.Rules);
            C3ServerProcess process = C3ServerProcess.Start(server);
            try
            {
                return new C3HostLaunch(host, lobby, start, options, gameRoot, server, process, peers,
                    cancellationToken, resumed: false);
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }

        private C3HostLaunch(C3Process host, C3LobbyHost? lobby, C3LobbyStart start, C3ServerProcessOptions options,
            string gameRoot, C3ServerProcessStartInfo server, C3ServerProcess process, IC3MatchServerPeers? peers,
            CancellationToken cancellationToken, bool resumed)
        {
            this.host = host;
            this.start = start;
            this.options = options;
            this.gameRoot = gameRoot;
            this.peers = peers;
            this.server = server;
            this.process = process;
            this.resumed = resumed;
            if (!resumed)
            {
                // Until the match starts the room tells the child how its
                // joiners load, and who left (the start hold).
                lobby!.JoinerProgressed += (player, progress) => process.SendPlayerProgress(RosterIndex(player), progress);
                lobby.JoinerLeft += player => process.SendPlayerLeft(RosterIndex(player));
                lobby.Start(start);
            }

            // A resumed match's room is gone: the host tells its joiners.
            JoinersServed = ServeJoinersAsync(resumed ? null : lobby, cancellationToken);
        }

        // The match's file, which its server records into and resumes from:
        // the one a Save as another name moved the match to, once joined.
        public string? MatchFile => joined?.ReplayPath ?? server.ReplayPath;
        private C3Match? joined;

        // Where the match runs once JoinersServed: an online server's peer
        // identity (empty on the LAN) and its port.
        public (string Address, ushort Port)? Endpoint { get; private set; }

        // Raised once the child match server reports ready with its peer identity
        // (empty on LAN) and UDP port.
        public event Action<string, ushort>? ServerReady;

        // Whether the match's file holds a checkpoint to resume from, read
        // off the main thread.
        public Task<bool> CanResumeAsync() => Task.Run(() =>
        {
            if (MatchFile is not { } file) return false;
            try
            {
                using C3MatchContainerReader archive = C3MatchContainerReader.Open(file);
                return archive.LatestSnapshot != null;
            }
            catch (Exception exception) when (exception is System.IO.IOException or System.IO.InvalidDataException
                                                   or UnauthorizedAccessException)
            {
                UnityEngine.Debug.LogWarning($"C3 cannot read the stopped match's file: {exception.Message}");
                return false;
            }
        });

        // The match again from its file's latest checkpoint, after its server
        // stopped unexpectedly: the
        // same roster, so each player rejoins its seat with its credential and
        // bots take their countries again, on the LAN on the same port, so
        // joiners reach it where they did. It records on into the same file.
        public C3HostLaunch Resume(CancellationToken cancellationToken)
        {
            string file = MatchFile ?? throw new InvalidOperationException("A match without its file cannot resume.");
            var resumed = new C3ServerProcessOptions(options.Executable, options.ListenAddress, options.Arguments.ToArray())
            {
                ReplayPath = file,
                AutosaveSeconds = options.AutosaveSeconds,
                CheckpointsKept = options.CheckpointsKept,
                Port = peers == null && Endpoint is { } served ? served.Port : (ushort)0,
                SpectatorPassword = options.SpectatorPassword
            };
            var info = C3ServerProcessStartInfo.ForContinue(resumed, gameRoot, file, start.Roster);
            C3ServerProcess next = C3ServerProcess.Start(info);
            try
            {
                return new C3HostLaunch(host, null, start, resumed, gameRoot, info, next, peers, cancellationToken,
                    resumed: true) { roomMembers = roomMembers };
            }
            catch
            {
                next.Dispose();
                throw;
            }
        }

        // Completes once every joiner has been sent MatchServer.
        public Task JoinersServed { get; }

        // What an online host's room hands to the match server, which plays
        // on once its host left (online play): the server, the start, and
        // the room's member per roster player for its match report.
        internal C3ServerProcess ServerProcess => process;
        internal C3LobbyStart LobbyStart => start;
        internal string[] RoomMembers
        {
            get => roomMembers;
            set => roomMembers = value;
        }

        // The host loads the world from its child, as its joiners do, into
        // its session's match.
        public async Task<C3Match> JoinAsync(C3MatchRuntime runtime, CancellationToken cancellationToken,
            IC3MatchReportTarget? reports = null)
        {
            C3ServerProcessLaunch launch = C3PresentationLaunch.FromChild(host, server,
                start.Credentials[C3LobbyState.HostPlayer], gameRoot, start.Setup == null ? start.Rules : null, process);
            launch.DefersLoadedReport = true;
            launch.ClientReports = reports;
            C3Match match = await runtime.LaunchAsync(launch, cancellationToken);
            joined = match;
            await JoinersServed;
            return match;
        }

        // The roster index of a lobby player: the player its credential seats.
        private int RosterIndex(int lobbyPlayer)
        {
            C3JoinCredential credential = start.Credentials[lobbyPlayer];
            for (int index = 0; index < start.Roster.Players.Count; index++)
            {
                if (start.Roster.Players[index].Credential == credential) return index;
            }

            throw new InvalidOperationException($"Lobby player {lobbyPlayer} has no roster seat.");
        }

        // Releases the child when the host's launch fails; a launched match owns it.
        // Its joiners are then never served: the room's close tells them.
        public void Abandon()
        {
            process.Dispose();
            _ = JoinersServed.ContinueWith(served => _ = served.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        private async Task ServeJoinersAsync(C3LobbyHost? served, CancellationToken cancellationToken)
        {
            ushort port = await process.WaitForReadyAsync(ServerReadyTimeout, cancellationToken);
            // Empty address: the joiners connect to the host they reached the lobby at.
            string address = string.Empty;
            if (peers != null)
            {
                peers.AttachMatchServer(process);
                address = process.PeerIdentity;
            }

            Endpoint = (address, port);
            ServerReady?.Invoke(address, port);
            served?.ServeMatch(address, port);
        }
    }

    public static class C3LanMatchLaunch
    {
        // Joiner: loads the room's world with its own credential and
        // connects once the host sends where the match runs. A caller behind
        // a loading screen defers the loaded report to when it is hidden.
        public static async Task<C3Match> JoinAsync(
            C3Session session,
            C3LobbyStartMessage start,
            Task<NetworkConnectEndpoint> matchServer,
            IWorldSource source,
            bool defersLoadedReport,
            CancellationToken cancellationToken)
        {
            return await session.Match.LaunchAsync(
                new RemoteClientLaunch(source, matchServer, start.Credential,
                    input => C3PresentationAttachment.PrepareAsync(session.Process, source, input))
                {
                    DefersLoadedReport = defersLoadedReport
                },
                cancellationToken);
        }

        // Joins over a pre-join connection: a remembered
        // match's, which showed its status, or a started room's, which
        // brought its world.
        internal static async Task<C3Match> RejoinAsync(
            C3Session session,
            C3PreJoinClient preJoined,
            C3JoinCredential credential,
            IWorldSource source,
            bool defersLoadedReport,
            CancellationToken cancellationToken,
            IC3MatchReportTarget? reports = null)
        {
            return await session.Match.LaunchAsync(
                new RemoteClientLaunch(source, preJoined, credential,
                    input => C3PresentationAttachment.PrepareAsync(session.Process, source, input))
                {
                    ClientReports = reports,
                    DefersLoadedReport = defersLoadedReport
                },
                cancellationToken);
        }

        // The match's world, from its server over the pre-join connection
        // the client then joins over, under the rules
        // a room continues a save with (null: the world's). Updates the
        // connection until the world arrives; its owner keeps updating it
        // after. Nothing stays on this machine: the world is a working file
        // only while it opens.
        public static async Task<IWorldSource> FetchWorldAsync(
            C3Process process,
            string gameRoot,
            C3PreJoinClient connection,
            C3MatchRules? rules,
            CancellationToken cancellationToken)
        {
            while (connection.World == null)
            {
                connection.Update();
                if (connection.Failure is { } failure)
                {
                    if (connection.Rejection is { } reason) throw new C3JoinRejectedException(reason);
                    throw new InvalidOperationException(failure);
                }
                connection.RequestWorld();
                await UnityEngine.Awaitable.NextFrameAsync(cancellationToken);
            }

            byte[] world = connection.TakeWorld();
            string working = process.UserData.Working;
            string path = System.IO.Path.Combine(working, Guid.NewGuid().ToString("N") + C3MatchContainer.Extension);
            try
            {
                await Task.Run(() =>
                {
                    System.IO.Directory.CreateDirectory(working);
                    System.IO.File.WriteAllBytes(path, world);
                }, cancellationToken);
                return await OpenSaveWorldAsync(process, gameRoot, path, rules, cancellationToken);
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }

        // The same over a new connection, which the caller then joins over.
        // A server may not take connections yet: a few tries a second apart;
        // a refusal or the match's end is final. signals: the session's an
        // online server's ICE signals go through (C3MatchRuntime.Signals).
        public static async Task<(C3PreJoinClient Connection, IWorldSource Source)> ConnectAsync(
            C3Process process,
            string gameRoot,
            NetworkConnectEndpoint server,
            C3JoinCredential credential,
            C3MatchRules? rules,
            CancellationToken cancellationToken,
            C3PeerSignals? signals = null)
        {
            for (int attempt = 1; ; attempt++)
            {
                var connection = new C3PreJoinClient(server, credential, signals);
                try
                {
                    return (connection, await FetchWorldAsync(process, gameRoot, connection, rules, cancellationToken));
                }
                // A world the server could not make, it makes again.
                catch (InvalidOperationException) when (attempt < 5 && !connection.MatchOver &&
                                                        connection.Rejection is null or C3JoinRejectReason.WorldUnavailable)
                {
                    connection.Dispose();
                    await UnityEngine.Awaitable.WaitForSecondsAsync(1, cancellationToken);
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            }
        }

        // The same for a client that joins over another connection.
        public static async Task<IWorldSource> FetchWorldAsync(
            C3Process process,
            string gameRoot,
            NetworkConnectEndpoint server,
            C3JoinCredential credential,
            C3MatchRules? rules,
            CancellationToken cancellationToken,
            C3PeerSignals? signals = null)
        {
            (C3PreJoinClient connection, IWorldSource source) =
                await ConnectAsync(process, gameRoot, server, credential, rules, cancellationToken, signals);
            connection.Dispose();
            return source;
        }

        // The starting world of a running match, fetched by an external
        // delayed spectator before opening the streaming replay session.
        public static async Task<IWorldSource> FetchSpectatorWorldAsync(
            C3Process process,
            string gameRoot,
            C3SpectatorStreamClient stream,
            CancellationToken cancellationToken)
        {
            while (stream.World == null)
            {
                stream.Update();
                if (stream.Failure is { } failure) throw new InvalidOperationException(failure);
                if (stream.IsAccepted) stream.RequestWorld();
                await UnityEngine.Awaitable.NextFrameAsync(cancellationToken);
            }

            byte[] world = stream.TakeWorld();
            string working = process.UserData.Working;
            string path = System.IO.Path.Combine(working, Guid.NewGuid().ToString("N") + C3MatchContainer.Extension);
            try
            {
                await Task.Run(() =>
                {
                    System.IO.Directory.CreateDirectory(working);
                    System.IO.File.WriteAllBytes(path, world);
                }, cancellationToken);
                return await OpenSaveWorldAsync(process, gameRoot, path, null, cancellationToken);
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }

        // The world of a save on this machine, under the rules the room
        // continues it with (null: the save's); its addons stay the ones the
        // save recorded.
        public static async Task<IWorldSource> OpenSaveWorldAsync(
            C3Process process,
            string gameRoot,
            string savePath,
            C3MatchRules? rules,
            CancellationToken cancellationToken)
        {
            C3MatchWorldSource source = await C3PresentationLaunch.OpenMatchWorldAsync(process, gameRoot, savePath,
                cancellationToken);
            return rules is { } continued ? source.WithRules(continued.WithAddons(source.World.Rules.Addons)) : source;
        }
    }
}
