// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using C3Bot;
using C3Lobby;
using C3Runtime;
using C3World;
using UnityEngine;
using UnityEngine.Scripting;

namespace C3Presentation
{
    // A headless check of online play through the game coordinator: the player started with
    //   -c3-central-probe <server url> -c3-central-nickname <name> [-c3-central-host] [-c3-central-seconds N]
    // goes online; the host creates a room, a joiner joins the first open
    // listed room (the coordinator lists rooms of the same build only), or
    // the first one hosted by -c3-central-join-host <nickname>. Both
    // warm the peer-to-peer link and log the ping once per second, then quit:
    // 0 when connected, 1 otherwise.
    //
    // With -c3-central-play the joiner plays a real room instead: it joins
    // the first open room through the lobby (C3LobbyClient over the room),
    // gets ready, and on Start joins the host's match server peer-to-peer,
    // logging its state once per second and taking a screenshot after
    // -c3-central-seconds of play (-c3-central-shot <path>).
    //
    // In a hosted room (C3HostedRoomServer) a playing probe also logs when
    // it controls the room; with -c3-central-start <players> its controller
    // starts the match once that many players are in and ready. In the match
    // it logs whether it may control it, and pauses or resumes it once it may,
    // then toggles it back.
    //
    // With -c3-central-play -c3-central-host the probe hosts a lobby like the
    // menu does; with -c3-central-leave <players> it quits once that many
    // players are in, before the start. A playing joiner the coordinator
    // promotes then hosts the lobby, and with -c3-central-start <players> it
    // starts the match on its own child server and plays it. With
    // -c3-central-hand-host <players> instead, the host hands the room to its
    // oldest joiner once that many players are in, and plays on as a joiner;
    // a hosted room's controller hands control to another player instead.
    // A probe that becomes the host either way sets millions of starting
    // resources before it starts.
    //
    // A playing probe remembers its match as the menu does
    // (C3RememberedMatch, -c3-user-database <path> for one database per
    // probe). Started again with -c3-central-rejoin, it rejoins that match
    // over the pre-join connection that showed its status (C3Rejoin) and
    // plays on as above; with -c3-central-abandon it gives the seat up and
    // quits 0 once the match is forgotten.
    [Preserve]
    internal sealed class C3CentralProbe : MonoBehaviour
    {
        private int startPlayers;
        private bool controlled;
        private bool startSent;
        // The pause toggles sent: one to prove the controller may, then one
        // back, so the match plays on.
        private int pauseToggles;
        private Uri server = null!;
        private string nickname = string.Empty;
        private bool hosting;
        private float deadline;
        private float nextReport;
        private C3CentralClient? central;
        private C3CentralRoom? room;
        private C3RoomPeers? peers;
        private bool requested;
        private bool connected;
        private bool play;
        private string shot = string.Empty;
        private C3OnlineRoom? online;
        private C3LobbyClient? lobby;
        private C3Match? match;
        private float playSeconds;
        private bool rejoining;
        private bool abandoning;
        private bool abandonSent;
        private C3Rejoin? rejoin;
        private C3PreJoinClient? preJoined;
        private int leavePlayers;
        private int handPlayers;
        private bool handSent;
        // Asked on the next frame: the joiner that tipped the count has no
        // lobby connection yet while its join raises Changed.
        private int? handTo;
        private string joinHost = string.Empty;
        private C3Process process = null!;
        // The game its matches play in; it ends with the process.
        private C3Session session = null!;
        private C3LobbyHost? hostLobby;
        private bool hostStarted;

        internal static void Start(C3Process process)
        {
#if !UNITY_EDITOR
            if (process.Settings.StartupFailed) return;
            C3DevFlags dev = process.Config.Dev;
            if (dev.CentralProbe.Length == 0)
            {
                return;
            }

            var server = new Uri(dev.CentralProbe);
            string nickname = dev.CentralNickname.Length != 0
                ? dev.CentralNickname
                : throw new C3CommandLineException("-c3-central-nickname", "-c3-central-nickname is required.");
            C3CentralProbe probe = new GameObject(nameof(C3CentralProbe)).AddComponent<C3CentralProbe>();
            DontDestroyOnLoad(probe.gameObject);
            probe.process = process;
            probe.session = C3Session.Create(process);
            process.DebugWindow?.Attach(probe.session);
            probe.server = server;
            probe.nickname = nickname;
            probe.hosting = dev.CentralHost;
            probe.deadline = Time.realtimeSinceStartup + dev.CentralSeconds;
            probe.play = dev.CentralPlay;
            probe.playSeconds = dev.CentralSeconds;
            probe.shot = dev.CentralShot;
            probe.startPlayers = dev.CentralStart;
            probe.rejoining = dev.CentralRejoin;
            probe.abandoning = dev.CentralAbandon;
            probe.leavePlayers = dev.CentralLeave;
            probe.handPlayers = dev.CentralHandHost;
            probe.joinHost = dev.CentralJoinHost;
            probe.play |= probe.rejoining;
            if (probe.play || probe.abandoning) probe.deadline = float.MaxValue;
            Application.runInBackground = true;
            probe.Connect();
#endif
        }

        private void OnDestroy() => session?.Dispose();

        private void Connect() =>
            C3Background.Run("probe connect", () => ConnectAsync(), destroyCancellationToken);

        private async Task ConnectAsync()
        {
            try
            {
                // A fresh key per probe run: two probes on one machine are two clients.
                central = await C3CentralClient.ConnectAsync(
                    server, process.Config.Server.CoordinatorToken, nickname, Guid.NewGuid().ToString("N"), CancellationToken.None);
                central.ErrorReceived += (code, message) => Debug.LogWarning($"Central probe: {code}: {message}");
                central.Closed += reason => Debug.LogWarning($"Central probe: presence closed: {reason}");
                central.Welcome += () => Debug.Log($"Central probe: online as {central.Nickname}.");
            }
            catch (Exception exception)
            {
                Debug.LogError($"Central probe: cannot reach {server}: {exception.Message}");
                Application.Quit(1);
            }
        }

        private void EnterRoom(string roomId, bool create) =>
            C3Background.Run("probe room entry", () => EnterRoomAsync(roomId, create), destroyCancellationToken);

        private async Task EnterRoomAsync(string roomId, bool create)
        {
            peers = new C3RoomPeers(session.Match.Signals);
            room = await C3CentralRoom.ConnectAsync(
                server, process.Config.Server.CoordinatorToken, roomId, central!.Token, peers.Identity, create, CancellationToken.None);
            peers.Attach(room);
            room.JoinedRoom += () =>
            {
                Debug.Log($"Central probe: joined room {roomId} as {(room.IsHost ? "host" : "member")} ({peers.Identity}).");
                if (room.IsHost)
                {
                    room.PublishSummary(new C3LobbySummary($"{nickname}'s probe", nickname, 0, 1,
                        2, false, new C3LobbyMap(324508639, 610839776),
                        new C3MatchRules(C3VanillaPresets.StartingResources.Millions)), false);
                }
            };
            room.MembersChanged += () => Debug.Log($"Central probe: {room.Members.Count} members.");
            room.Closed += reason => Debug.LogWarning($"Central probe: room closed: {reason}");
            room.ErrorReceived += (code, message) => Debug.LogWarning($"Central probe: room {code}: {message}");
        }

        // Joins through the lobby like a player, gets ready and waits for Start.
        private void PlayRoom(string roomId) =>
            C3Background.Run("probe room play", () => PlayRoomAsync(roomId), destroyCancellationToken);

        private async Task PlayRoomAsync(string roomId)
        {
            try
            {
                online = await C3OnlineRoom.JoinAsync(central!, roomId, create: false,
                    new C3RoomPeers(session.Match.Signals), CancellationToken.None);
                Debug.Log($"Central probe: joined room {roomId} as {online.Room.You}.");
                online.Room.HandOverRefused += code => Debug.LogWarning($"Central probe: hand-over refused: {code}.");
                Follow(C3CentralLobbyLink.JoinLobby(online.Room, nickname, string.Empty, C3NetworkProtocol.Version, process.Install, process.OfferedBots,
                    online.Peers));
            }
            catch (Exception exception)
            {
                Debug.LogError($"Central probe: cannot join {roomId}: {exception.Message}");
                Application.Quit(1);
            }
        }

        // Plays a joiner's lobby: gets ready and waits for Start.
        private void Follow(C3LobbyClient joined)
        {
            lobby = joined;
            joined.RoomChanged += () =>
            {
                C3LobbySnapshot snapshot = joined.Room!;
                Debug.Log($"Central probe: lobby has {snapshot.Players.Count} players, controller " +
                    $"{(snapshot.Host?.Name ?? "none")}, seat {joined.Self?.Seat}, resources {snapshot.Rules.Resources}.");
                bool controls = joined.Self?.IsHost == true;
                if (controls != controlled)
                {
                    controlled = controls;
                    Debug.Log($"Central probe: {(controls ? "controls" : "does not control")} the room.");
                }

                if (controls && !startSent && startPlayers > 0 && snapshot.Players.Count >= startPlayers &&
                    snapshot.StartBlock == C3LobbyStartBlock.None)
                {
                    startSent = true;
                    Debug.Log("Central probe: starts the match as the controller.");
                    joined.ControlStart();
                }

                if (controls && handPlayers > 0 && !handSent && snapshot.Players.Count >= handPlayers)
                {
                    foreach (C3LobbyPlayer player in snapshot.Players)
                    {
                        if (player.Id == joined.Player) continue;
                        handSent = true;
                        Debug.Log($"Central probe: the controller hands control to {player.Name}.");
                        joined.HandOverControl(player.Id);
                        break;
                    }
                }

                // Again after a host change: the new host's room starts unready.
                if (joined.Self is { IsHost: false, Ready: false }) joined.SetReady(true);
            };
            joined.RequestRejected += reason => Debug.LogWarning($"Central probe: request rejected: {reason}");
            joined.Rejected += reason => Debug.LogWarning($"Central probe: rejected: {reason}");
            joined.Kicked += reason => Debug.LogWarning($"Central probe: kicked: {reason}");
            joined.Started += start => StartMatch(start);
            joined.Promoted += (host, handedOver) =>
            {
                Debug.Log(handedOver
                    ? "Central probe: the host handed the room over; this probe hosts it now."
                    : "Central probe: the host left; this probe hosts the room now.");
                lobby = null;
                host.State.SetSettings(host.State.GameName, host.State.Map,
                    new C3MatchRules(C3VanillaPresets.StartingResources.Millions));
                Debug.Log("Central probe: the new host sets millions of starting resources.");
                HostLobby(host);
            };
        }

        // Hosts a lobby as the menu does (C3HostRoom).
        private void HostRoom() =>
            C3Background.Run("probe room host", () => HostRoomAsync(), destroyCancellationToken);

        private async Task HostRoomAsync()
        {
            try
            {
                online = await C3OnlineRoom.JoinAsync(central!, C3CentralProtocol.NewRoomName(), create: true,
                    new C3RoomPeers(session.Match.Signals), CancellationToken.None);
                // As the menu's host room does, through its lobby and match.
                online.KeepJoined(_ => Task.FromResult(central!), session.Text, C3OnlineRoom.LobbyGrace);
                C3LobbyState state = new(process.OfferedBots, process.Install, $"{nickname}'s probe", nickname, new C3LobbyMap(1, 2),
                    C3MatchRules.Default);
                if (process.OfferedBots is { Count: > 0 } offered)
                    state.SetSeat(1, C3LobbySeatKind.Ai, offered[0].Id);
                HostLobby(C3CentralLobbyLink.HostLobby(state, C3NetworkProtocol.Version, online.Room, online.Peers));
                Debug.Log($"Central probe: hosts room {online.Room.Room}.");
            }
            catch (Exception exception)
            {
                Debug.LogError($"Central probe: cannot host: {exception.Message}");
                Application.Quit(1);
            }
        }

        private void HostLobby(C3LobbyHost host)
        {
            hostLobby = host;
            C3LobbyState state = host.State;
            void Changed()
            {
                if (hostStarted) return;
                online!.Room.PublishSummary(state.Summary, started: false);
                Debug.Log($"Central probe: hosting {state.PlayerCount} players, {state.StartBlock}.");
                if (handPlayers > 0 && !handSent && state.PlayerCount >= handPlayers)
                {
                    // The oldest joiner: the lowest player id after the host.
                    foreach (C3LobbyPlayer player in state.Snapshot().Players)
                    {
                        if (player.IsHost) continue;
                        handSent = true;
                        Debug.Log($"Central probe: the host hands the room to {player.Name}.");
                        handTo = player.Id;
                        break;
                    }
                }
                else if (leavePlayers > 0 && state.PlayerCount >= leavePlayers)
                {
                    Debug.Log("Central probe: the host leaves the lobby.");
                    hostStarted = true;
                    deadline = 0;
                    connected = true;
                }
                else if (startPlayers > 0 && state.PlayerCount >= startPlayers &&
                    state.StartBlock == C3LobbyStartBlock.None)
                {
                    hostStarted = true;
                    StartHostedMatch(host);
                }
            }

            host.HandedOver += client =>
            {
                Debug.Log("Central probe: handed the room over; plays on as a joiner.");
                hostStarted = true;
                hostLobby = null;
                Follow(client);
            };
            online!.Room.HandOverRefused += code => Debug.LogWarning($"Central probe: hand-over refused: {code}.");
            state.Changed += Changed;
            Changed();
        }

        private void StartHostedMatch(C3LobbyHost host) =>
            C3Background.Run("probe hosted match start", () => StartHostedMatchAsync(host), destroyCancellationToken);

        private async Task StartHostedMatchAsync(C3LobbyHost host)
        {
            Debug.Log("Central probe: starts the match as the host.");
            try
            {
                C3LobbyStart start = host.State.Finalize(new System.Random());
                string gameRoot = process.Install.ResolveGameRoot();
                C3HostLaunch launch = C3HostLaunch.Create(process, host, start, gameRoot,
                    C3ServerProcessSettings.ResolveLanExecutable(process)!, online!.Peers, CancellationToken.None);
                online.Room.PublishSummary(host.State.Summary, started: true);
                C3OnlineRoom room = online;
                // As the menu does: the room lists the match server's watch
                // endpoint, and the server takes the room over and reports.
                launch.ServerReady += (address, port) =>
                {
                    room.Room.PublishSummary(host.State.Summary, started: true, watchEndpoint: address);
                    C3Background.Run("probe room handover",
                        () => room.LeaveRoomToServerAsync(launch, server, CancellationToken.None, host), destroyCancellationToken);
                };
                match = await launch.JoinAsync(session.Match, CancellationToken.None);
                // As the menu does once its loading screen is gone: the start hold waits for it.
                ((ServerProcessMatch)match).Client.Control.ReportLoaded();
                Debug.Log("Central probe: hosts the match.");
                deadline = Time.realtimeSinceStartup + playSeconds;
                connected = true;
            }
            catch (Exception exception)
            {
                Debug.LogError($"Central probe: the hosted start failed: {exception}");
                Application.Quit(1);
            }
        }

        private void StartMatch(C3LobbyStartMessage start) =>
            C3Background.Run("probe match start", () => StartMatchAsync(start), destroyCancellationToken);

        private async Task StartMatchAsync(C3LobbyStartMessage start)
        {
            Debug.Log("Central probe: Start.");
            // As the menu does: the match keeps its room joined (its presence
            // token serves an hour, which a probe outlives seldom).
            online?.KeepJoined(_ => Task.FromResult(central!), session.Text);
            try
            {
                string gameRoot = process.Install.ResolveGameRoot();
                C3Background.Run("probe remember match", () => RememberAsync(start), destroyCancellationToken);
                IWorldSource source = await C3LanMatchLaunch.FetchWorldAsync(process, gameRoot, await lobby!.MatchServer,
                    start.Credential, start.Setup == null ? start.Rules : null, CancellationToken.None,
                    session.Match.Signals);
                match = await C3LanMatchLaunch.JoinAsync(session, start, lobby!.MatchServer, source, defersLoadedReport: false,
                    CancellationToken.None);
                Debug.Log("Central probe: joined the match.");
                deadline = Time.realtimeSinceStartup + playSeconds;
                connected = true;
            }
            catch (Exception exception)
            {
                Debug.LogError($"Central probe: the match join failed: {exception}");
                Application.Quit(1);
            }
        }

        private async Task RememberAsync(C3LobbyStartMessage start)
        {
            if (await C3RememberedMatch.WhenServedAsync(lobby!.MatchServer, start, online?.Room.Room, server) is not { } remembered)
                return;
            remembered.Save(process.Profile);
            Debug.Log($"Central probe: remembers the match ({remembered}).");
        }

        private void StartRejoin()
        {
            if (C3RememberedMatch.Load(process.Profile) is not { } remembered)
            {
                Debug.LogError("Central probe: there is no remembered match.");
                Application.Quit(1);
                return;
            }

            Debug.Log($"Central probe: {(abandoning ? "abandons" : "rejoins")} the remembered match ({remembered}).");
            C3Rejoin offered = new(process, session.Text, session.Match.Signals, remembered,
                new C3CoordinatorPlay(process, session.Text, session.Match, _ => Task.FromResult(central!)));
            rejoin = offered;
            offered.Changed += () => Debug.Log($"Central probe: remembered match: {offered.Text}");
            offered.Gone += _ =>
            {
                Debug.Log("Central probe: forgot the remembered match.");
                rejoin = null;
                if (!abandoning) Debug.LogError("Central probe: the match to rejoin is gone.");
                Application.Quit(abandoning ? 0 : 1);
            };
        }

        private void RejoinMatch(C3Rejoin offered) =>
            C3Background.Run("probe rejoin", () => RejoinMatchAsync(offered), destroyCancellationToken);

        private async Task RejoinMatchAsync(C3Rejoin offered)
        {
            try
            {
                (C3PreJoinClient connection, IC3Room? taken) = offered.Take();
                preJoined = connection;
                online = (C3OnlineRoom?)taken;
                string gameRoot = process.Install.ResolveGameRoot();
                IWorldSource source = await offered.Match.OpenWorldAsync(process, gameRoot, connection,
                    CancellationToken.None);
                match = await C3LanMatchLaunch.RejoinAsync(session, connection, offered.Match.Credential, source,
                    defersLoadedReport: false, CancellationToken.None);
                Debug.Log("Central probe: rejoined the match.");
                deadline = Time.realtimeSinceStartup + playSeconds;
                connected = true;
            }
            catch (Exception exception)
            {
                Debug.LogError($"Central probe: the rejoin failed: {exception}");
                Application.Quit(1);
            }
        }

        private void Update()
        {
            central?.Update();
            room?.Update();
            peers?.Update();
            online?.Update();
            lobby?.Update();
            hostLobby?.Update();
            if (handTo is { } to)
            {
                handTo = null;
                hostLobby?.HandOver(to);
            }

            rejoin?.Update();
            preJoined?.Update();
            if (rejoin is { CanRejoin: true } offered)
            {
                if (!abandoning)
                {
                    rejoin = null;
                    RejoinMatch(offered);
                }
                else if (!abandonSent)
                {
                    abandonSent = true;
                    Debug.Log("Central probe: gives the seat up.");
                    offered.Abandon();
                }
            }

            if (play && match != null && Time.realtimeSinceStartup >= nextReport)
            {
                nextReport = Time.realtimeSinceStartup + 1f;
                C3ClientSession? client = (match as RemoteClientMatch)?.Client ?? (match as ServerProcessMatch)?.Client;
                bool mayControl = client?.Players.MayControlMatch == true;
                Debug.Log($"Central probe: in the match, {match.GetType().Name}, " +
                    $"{(mayControl ? "may" : "may not")} control it, {(client?.Control.IsPaused == true ? "paused" : "running")}.");
                if (mayControl && client!.Control is { WaitingForPlayers: false } && pauseToggles < 2)
                {
                    pauseToggles++;
                    bool pause = !client.Control.IsPaused;
                    Debug.Log($"Central probe: {(pause ? "pauses" : "resumes")} the match as its controller.");
                    client.Control.RequestPaused(pause);
                }
            }

            if (play && match != null && shot.Length != 0 && Time.realtimeSinceStartup >= deadline - 1f)
            {
                ScreenCapture.CaptureScreenshot(shot);
                shot = string.Empty;
            }
            if (central is { Welcomed: true } && !requested)
            {
                if (rejoining || abandoning)
                {
                    requested = true;
                    StartRejoin();
                }
                else if (hosting)
                {
                    requested = true;
                    if (play) HostRoom();
                    else EnterRoom(C3CentralProtocol.NewRoomName(), true);
                }
                else
                {
                    foreach (C3CentralListing listing in central.Rooms.Values)
                    {
                        if (listing.started || (joinHost.Length != 0 && listing.host != joinHost))
                        {
                            continue;
                        }

                        requested = true;
                        Debug.Log($"Central probe: joining {listing.name} hosted by {listing.host}.");
                        if (play) PlayRoom(listing.room);
                        else EnterRoom(listing.room, false);
                        break;
                    }
                }
            }

            if (Time.realtimeSinceStartup >= nextReport && peers != null && room != null)
            {
                nextReport = Time.realtimeSinceStartup + 1f;
                foreach (string member in peers.ConnectedMembers)
                {
                    if (peers.TryGetPing(member, out int ping, out string route))
                    {
                        connected = true;
                        string name = room.Member(member)?.nickname ?? member;
                        Debug.Log($"Central probe: peer {name} ping {ping} ms via {route}.");
                    }
                }
            }

            if (Time.realtimeSinceStartup >= deadline)
            {
                Debug.Log($"Central probe: done, {(connected ? "connected" : "NOT connected")}.");
                enabled = false;
                rejoin?.Dispose();
                preJoined?.Dispose();
                lobby?.Dispose();
                hostLobby?.Leave();
                online?.Dispose();
                peers?.Dispose();
                room?.Dispose();
                central?.Dispose();
                Application.Quit(connected ? 0 : 1);
            }
        }
    }
}
