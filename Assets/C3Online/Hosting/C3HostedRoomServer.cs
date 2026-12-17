// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using C3Bot;
using C3Lobby;
using C3Net;
using C3Runtime;
using C3World;
using UnityEngine;
using UnityEngine.Scripting;

namespace C3Presentation
{
    // A hosted room: the headless player started with
    //   -batchmode -nographics -c3-server and no match input, configured through C3Config
    // registers one room with the game coordinator as its server and serves
    // it until it quits: it holds the lobby, takes the host's requests only
    // from the controller the coordinator names, serves one match in this
    // process and quits once it ended (0, or 1 on failure), and resets a lobby
    // whose last player has left (C3HostedRoomOccupancy). It never plays. A
    // presence or room connection that drops comes back, the room created
    // again as the same host if the coordinator ended it, and its match goes
    // on; the coordinator refusing it quits it with 1.
    [Preserve]
    internal sealed class C3HostedRoomServer : MonoBehaviour, C3Scripting.IC3ScriptRoom
    {
        // The wait before each reconnect try, doubled up to the maximum
        // (C3Backoff): kept short, for the room is gone for its players until
        // the server creates it again.
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ReconnectTimeout = TimeSpan.FromSeconds(20);
        // The most a quit waits for its room's close to go out.
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

        private C3Process process = null!;
        // The game its match plays in; it ends with the process.
        private C3Session session = null!;
        private Uri server = null!;
        private string nickname = string.Empty;
        private string key = string.Empty;
        private string credential = string.Empty;
        private string gameName = string.Empty;
        private string gameRoot = string.Empty;
        private NetworkConnectEndpoint? direct;
        private C3RoomAddonPolicy policy = null!;
        // Written after this server started: quit once nobody plays (C3HostedRoomDrain).
        private string drainFile = string.Empty;
        // Its match writes its file here; the hoster prunes it.
        private string matches = string.Empty;
        private readonly DateTime started = DateTime.UtcNow;
        private readonly C3HostedRoomDrain drain = new();
        private readonly C3ServerConsoleInput consoleLines = new();
        private C3ServerConsole? console;
        private C3InputThread? consoleInput;
        private readonly CancellationTokenSource lifetime = new();
        private C3CentralClient? presence;
        private C3OnlineRoom? online;
        private C3LobbyState? state;
        private C3LobbyHost? lobby;
        // Set at Start; the match once it serves.
        private C3LobbyStart? start;
        private DedicatedServerMatch? match;
        // The started match seats a human player: one of bots alone, watched
        // or not, plays to its result.
        private bool humanSeats;
        private readonly C3HostedRoomOccupancy occupancy = new();
        private string matchController = string.Empty;
        // The roster player the coordinator names the match's controller,
        // null while it names none the match knows.
        private int? namedHost;
        private C3HostedMatchHost matchHost = new();
        // The controller changed the external spectators mid-match: the
        // summary lists the mode and delay it set, and whether a password
        // guards them now.
        private (C3SpectatorsRule Mode, C3SpectatorDelayRule Delay, bool HasPassword)? spectatorPolicy;
        private bool reconnecting;
        // Across drops: reset only once presence and the room are both back.
        private readonly C3Backoff backoff = new(ReconnectDelay, MaximumReconnectDelay);
        // The coordinator turned it away while players were on its match:
        // why it quits once they are gone.
        private string? quitAfterMatch;
        private bool quitting;
        // The controller's latest save pick, so an older one read later is
        // dropped.
        private int savePick;
        // The server's script (-c3-script), which drives its room, and the
        // match its server.room.start waits for.
        private C3Scripting.C3ServerScripts? scripts;
        private TaskCompletionSource<bool>? matchServed;

        internal static void Start(C3Process process)
        {
#if !UNITY_EDITOR
            if (process.Settings.StartupFailed || !Application.isBatchMode) return;
            try
            {
                if (C3HeadlessHostOptions.RoleOf(process.Config.Dev, process.Config.Match, process.Config.Server) !=
                    C3ServerRole.Room) return;
            }
            catch (C3CommandLineException)
            {
                // The headless host has reported it and quits.
                return;
            }

            Uri server;
            string nickname;
            string drainFile;
            string matches;
            NetworkConnectEndpoint? direct;
            C3ServerConfig config;
            C3RoomAddonPolicy policy;
            try
            {
                config = process.Config.Server;
                direct = DirectEndpoint(config);
                server = C3OnlinePresence.Coordinator(config);
                nickname = config.OnlineName;
                if (nickname.Length == 0) nickname = "room-" + Guid.NewGuid().ToString("N")[..8];
                if (!C3OnlinePresence.ValidNickname.IsMatch(nickname))
                    throw new C3CommandLineException(
                        "-c3-online-name", "The online name needs 3 to 16 letters, digits, _, - or .");
                drainFile = config.DrainFile.Length != 0 ? Path.GetFullPath(config.DrainFile) : string.Empty;
                matches = process.UserData.Matches;
                // Read once: a change of the policy takes a restart.
                policy = C3RoomAddonPolicy.Read(config, process.Install.Addons, process.Settings.Current);
                string script = process.Config.Dev.Script;
                if (script.Length != 0 && !File.Exists(Path.GetFullPath(script)))
                    throw new C3CommandLineException("-c3-script", $"-c3-script names no file: {Path.GetFullPath(script)}");
            }
            catch (Exception exception) when (exception is C3CommandLineException or UriFormatException)
            {
                Debug.LogError($"Hosted room: {exception.Message}");
                Application.Quit(exception is C3CommandLineException ? C3ServerExitCode.InvalidCommandLine : 1);
                return;
            }

            C3HostedRoomServer room = new GameObject(nameof(C3HostedRoomServer)).AddComponent<C3HostedRoomServer>();
            DontDestroyOnLoad(room.gameObject);
            room.process = process;
            room.session = C3Session.Create(process);
            room.server = server;
            room.nickname = nickname;
            room.key = InstanceKey(config);
            room.credential = config.HostingToken;
            room.gameName = config.RoomName is { Length: > 0 } gameName ? gameName : room.nickname;
            room.drainFile = drainFile;
            room.matches = matches;
            room.direct = direct;
            room.policy = policy;
            Application.runInBackground = true;
            // Batch mode runs frames uncapped; the room's sockets need few.
            Application.targetFrameRate = 30;
            room.StartConsole();
            C3Background.Run("leftover match files", () => C3MatchFiles.DeleteLeftoversAsync(process.UserData),
                room.lifetime.Token);
            C3Background.Run("room server", () => room.RunAsync(), room.lifetime.Token);
#endif
        }

        // Never borrow a player's saved key. An operator may persist a unique
        // onlineKey per instance; otherwise this process has its own identity.
        internal static string InstanceKey(C3ServerConfig config) =>
            config.OnlineKey is { Length: > 0 } configured ? configured : Guid.NewGuid().ToString("N");

        internal static string HostingRefusal(string code, string message) => code == "auth_required"
            ? "auth_required: configure the account hosting token privately through C3_HOSTING_TOKEN"
            : message;

        internal static NetworkConnectEndpoint? DirectEndpoint(C3ServerConfig config)
        {
            if (config.PublicAddress.Length == 0) return null;
            if (config.Port is < 1 or > ushort.MaxValue ||
                !IPAddress.TryParse(config.PublicAddress, out IPAddress address) ||
                address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any) ||
                address.Equals(IPAddress.Broadcast) || address.GetAddressBytes()[0] is >= 224)
                throw new C3CommandLineException("-c3-public-address",
                    "Set publicAddress to a public IPv4 address and port to a fixed UDP port, or leave publicAddress unset.");
            return new NetworkConnectEndpoint(address.ToString(), (ushort)config.Port);
        }

        private async Task RunAsync()
        {
            try
            {
                gameRoot = process.Install.ResolveGameRoot();
                // Loaded before any player comes: Start only builds its world.
                if (await C3WorldCatalogLoader.ValidateAsync(gameRoot, lifetime.Token) is { } error)
                    throw new InvalidOperationException(error);
                using CancellationTokenSource connecting = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                connecting.CancelAfter(ReconnectTimeout);
                presence = await ConnectPresenceAsync(connecting.Token);
                // Its own secret for the room: with it the server creates the room
                // again, as the same host, once the coordinator ended it.
                online = await C3OnlineRoom.JoinAsync(presence, C3CentralProtocol.NewRoomName(), create: true,
                    new C3RoomPeers(session.Match.Signals, direct), connecting.Token, Guid.NewGuid().ToString("N"));
                C3CentralRoom room = online.Room;
                room.Closed += reason => Lost($"the room closed: {reason}", room.CloseCode);
                room.ErrorReceived += (code, message) => Debug.LogWarning($"Hosted room: room {code}: {message}");
                // Back in a room the coordinator created again, the lobby and its
                // settings wait for its players. Raised while the room updates,
                // before the next Update could read it.
                room.JoinedRoom += () => occupancy.Rejoined();
                Debug.Log($"Hosted room '{gameName}' ({room.Room}) served by {presence.Nickname}.");
                Open();
                if (process.Config.Dev.Script is { Length: > 0 } script)
                {
                    C3LobbyState opened = state!;
                    await opened.PrepareSettingsAsync(cancellation: lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (state != opened) return;
                    // Its failure before the match ends the server with the configuration exit code.
                    scripts = C3Scripting.C3ServerScripts.LaunchRoom(gameRoot, script, process.Config.Dev.ScriptArgs,
                        process.UserData, this, code => QuitClosing(code));
                }
            }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
            {
                Quit("timed out connecting to the coordinator");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Debug.LogException(exception);
                Quit(exception is C3RoomRefusedException refused
                    ? HostingRefusal(refused.Code, refused.Message) : exception.Message);
            }
        }

        // Presence, once welcomed. A refusal throws
        // RefusedException, any other failure what it failed with.
        private async Task<C3CentralClient> ConnectPresenceAsync(CancellationToken cancellationToken)
        {
            C3CentralClient client = await C3CentralClient.ConnectAsync(
                server, process.Config.Server.CoordinatorToken, nickname, key, cancellationToken, roomServer: true,
                hostingCredential: credential);
            string? refusal = null;
            client.ErrorReceived += (code, message) => refusal = HostingRefusal(code, message);
            string? closed = null;
            void Failed(string reason) => closed = reason;
            client.Closed += Failed;
            try
            {
                while (!client.Welcomed && closed == null && refusal == null)
                {
                    client.Update();
                    await Awaitable.NextFrameAsync(cancellationToken);
                }
            }
            catch
            {
                client.Dispose();
                throw;
            }

            client.Closed -= Failed;
            if (refusal != null)
            {
                client.Dispose();
                throw new RefusedException(refusal);
            }
            if (closed != null)
            {
                client.Dispose();
                string why = $"presence closed: {closed}";
                throw new IOException(why);
            }

            client.Closed += reason => Lost($"presence closed: {reason}", null);
            return client;
        }

        // The coordinator closes deliberately with its own codes (replaced,
        // rejected, rate limited, the room ended); a connection that broke,
        // or a restart of the coordinator, comes back.
        private static bool Deliberate(int? closeCode) => closeCode >= 4000;

        private void Lost(string why, int? closeCode)
        {
            if (quitting || quitAfterMatch != null) return;
            if (Deliberate(closeCode))
            {
                Quit(why);
                return;
            }

            Debug.LogWarning($"Hosted room: {why}; reconnecting.");
            if (reconnecting) return;
            reconnecting = true;
            C3Background.Run("room reconnect", () => ReconnectAsync(), lifetime.Token);
        }

        // Brings presence and the room back, with backoff, until both are or
        // the coordinator refuses: then it quits. The room comes back as the
        // member it was (C3OnlineRoom.RejoinAsync), so its lobby and match go
        // on, and what the players missed is sent again.
        private async Task ReconnectAsync()
        {
            while (!quitting)
            {
                try
                {
                    await backoff.WaitAsync(lifetime.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                attempt.CancelAfter(ReconnectTimeout);
                try
                {
                    if (presence!.IsClosed)
                    {
                        presence.Dispose();
                        presence = await ConnectPresenceAsync(attempt.Token);
                        Debug.Log("Hosted room: presence is back.");
                    }

                    if (online is { Room: { IsClosed: true } })
                    {
                        string host = online.Room.You;
                        await online.RejoinAsync(presence, attempt.Token);
                        // A coordinator that does not derive the host from the secret
                        // hands the room over under another id: its lobby is lost.
                        if (online.Room.You != host) throw new RefusedException("the coordinator gave the room another host");
                        Debug.Log($"Hosted room: back in the room ({online.Room.Room}).");
                        if (state != null) Publish(match != null ? online.Peers.Identity : null);
                        match?.Server.Reporting?.Connect(online.Room.MatchReports());
                    }

                    if (!presence.IsClosed && online?.Room.IsClosed != true)
                    {
                        backoff.Reset();
                        break;
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is RefusedException or C3RoomRefusedException)
                {
                    Quit("the coordinator refused to reconnect: " + (exception is C3RoomRefusedException refused
                        ? HostingRefusal(refused.Code, refused.Message) : exception.Message));
                    return;
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"Hosted room: reconnecting failed ({exception.Message}); next try in about {backoff.Next.TotalSeconds:0}s.");
                }
            }

            reconnecting = false;
        }

        private void Update()
        {
            if (quitting) return;
            double now = Time.unscaledTimeAsDouble;
            if (lobby != null) drain.CheckFile(now, drainFile, started);
            if (console != null &&
                UpdateConsole(consoleLines, console, drain, now, lobby == null && start == null && match == null) is { } exitCode)
                QuitClosing(exitCode);
            if (quitting) return;
            presence?.Update();
            if (online == null || lobby == null || state == null) return;
            online.Update();
            lobby.Update();
            C3CentralRoom room = online.Room;
            if (start == null)
            {
                // A controller that has not said Hello yet takes over once it has.
                state.SetController(room.Controller.Length == 0 ? null : lobby.PlayerOf(room.Controller));
            }
            else if (match != null)
            {
                // The match follows the coordinator's naming, not the leave
                // that comes before it. A controller the lobby does not know (none,
                // or a player back in a room the coordinator re-opened) leaves the
                // match its host: its players may still play it over its own links.
                if (room.Controller != matchController)
                {
                    matchController = room.Controller;
                    namedHost = null;
                    if (matchController.Length != 0 && lobby.PlayerOf(matchController) is { } controller &&
                        start!.Credentials.TryGetValue(controller, out C3JoinCredential credential) &&
                        start.Roster.Players.ToList().FindIndex(player => player.Credential == credential) is var seat and >= 0)
                    {
                        Debug.Log($"Hosted room: the coordinator names lobby player {controller} the match's controller.");
                        namedHost = seat;
                    }
                }
                matchHost.Update(Time.unscaledTimeAsDouble, namedHost, match.Server.Players);
            }

            // The server is the room's one other member. Players connected to the
            // match count too: they play on over its own links, whether or not
            // the coordinator still has them in the room (it may have ended it).
            // A server on its way out (quitAfterMatch) waits for the match only.
            C3MatchPlayersServer? players = match?.Server.Players;
            bool roomPlayersIn = C3HostedRoomOccupancy.PlayersIn(room.Members) && quitAfterMatch == null;
            bool playersIn = roomPlayersIn || players?.ConnectedPlayers > 0;
            if (quitAfterMatch != null && !playersIn)
            {
                Debug.LogError($"Hosted room: {quitAfterMatch}; nobody plays its match, quitting.");
                QuitClosing(1);
                return;
            }

            string? why = start == null
                ? occupancy.UpdateLobby(roomPlayersIn)
                : occupancy.UpdateMatch(Time.unscaledTimeAsDouble, humanSeats, players,
                    match?.Server.Control.HoldingStart ?? true, roomPlayersIn);
            if (why != null) Reset(why);

            if (!drain.Requested) return;

            // A room that is gone has nobody in its lobby.
            bool lobbyOccupied = !room.IsClosed && C3HostedRoomOccupancy.PlayersIn(room.Members);
            bool matchRunning = C3HostedRoomDrain.MatchHeld(start != null, playersIn,
                match?.Server.Players.RejoinablePlayers ?? 0,
                match?.Server.World.GetExistingSystemManaged<C3SpectatorStreamServerSystem>()?.Count ?? 0);
            if (DrainExitCode(drain, now, matchRunning, lobbyOccupied) is { } drained) QuitClosing(drained);
        }

        internal static int? UpdateConsole(C3ServerConsoleInput input, C3ServerConsole console,
            C3HostedRoomDrain drain, double now, bool starting)
        {
            input.Update(console);
            return starting && !console.Ended
                ? DrainExitCode(drain, now, matchRunning: false, lobbyOccupied: false)
                : null;
        }

        private static int? DrainExitCode(C3HostedRoomDrain drain, double now, bool matchRunning, bool lobbyOccupied)
        {
            if (!drain.MayQuit(now, matchRunning, lobbyOccupied)) return null;
            Debug.Log(lobbyOccupied
                ? "Hosted room: drained; its lobby's players had their wait, quitting."
                : "Hosted room: drained; quitting.");
            return C3ServerExitCode.Success;
        }

        private void StartConsole()
        {
            console = CreateConsole(new C3ServerConsole.LogWriter(), () => start == null ? lobby : null,
                () => match?.Server, drain, () => Time.unscaledTimeAsDouble,
                active => C3ServerConsole.MatchScripts(active, gameRoot, process.UserData),
                () => QuitClosing(0, "The console ended the room."));
            consoleInput = new C3InputThread("C3 room server console", consoleLines.ReadStream);
            consoleInput.Start();
        }

        internal static C3ServerConsole CreateConsole(TextWriter output, Func<C3LobbyHost?> lobby,
            Func<C3ServerSession?> match, C3HostedRoomDrain drain, Func<double> now,
            Func<C3ServerSession, C3Scripting.C3ServerScripts> scripts, Action quit)
        {
            string Status()
            {
                string draining = C3ServerConsole.Boolean(drain.Requested);
                if (C3ServerConsole.RunningMatch(match()) is { } active)
                    return FormattableString.Invariant(
                        $"phase=match players={active.Players.ConnectedPlayers} draining={draining} tick={C3ServerConsole.Tick(active)}");
                return lobby() is { } open
                    ? FormattableString.Invariant($"phase=lobby players={open.State.PlayerCount} draining={draining}")
                    : $"phase=idle players=0 draining={draining}";
            }

            void Say(string text)
            {
                if (C3ServerConsole.RunningMatch(match()) is { } active) active.Players.SendServerChat(text);
                else if (lobby() is { } open) open.SendServerChat(text);
                else throw new C3CommandFailed("No lobby or match is running.");
            }

            return C3ServerConsole.Live(output, match, scripts, quit, Status, Say, () => drain.Begin(now()));
        }

        private void StopConsole()
        {
            consoleLines.Stop();
            consoleInput?.Stop();
            consoleInput = null;
            console?.Dispose();
            console = null;
        }

        private void OnDestroy()
        {
            StopConsole();
            lifetime.Cancel();
            Close();
            online?.Dispose();
            presence?.Dispose();
            scripts?.Dispose();
            session?.Dispose();
        }

        // A fresh empty room: the Custom Game defaults with new random keys.
        private void Open()
        {
            // A host without a player: the room plays with the addons of its
            // server's policy, in their order and versions, which only its
            // controller turns on and off.
            state = new C3LobbyState(process.OfferedBots, process.Install, gameName, C3LobbyMap.Fresh(new System.Random()),
                C3MatchRules.Default, (parameters, rules) => C3MapGeneration.StartPoints(process.Install, rules, parameters));
            state.ReadTerrainTypes(gameRoot);
            state.UsePolicy(policy, process.Settings.Current);
            // The room's maps are made with the generator-only addons its
            // controller turned on (C3MatchAddons.GeneratorAddons).
            C3LobbyState room = state;
            process.Install.Settings = () => room.PolicySettings;
            // No host player to answer a Request: it shares or it does not.
            state.SetAddonSharing(process.Settings.Current.AddonSharing == C3AddonSharing.On
                ? C3AddonSharing.On : C3AddonSharing.Off);
            lobby = C3CentralLobbyLink.HostLobby(state, C3NetworkProtocol.Version, online!.Room, online.Peers);
            lobby.GenerateMap = (parameters, rules) => C3MapGeneration.Generate(process.Install, rules, parameters);
            lobby.Motd = process.Config.Server.Motd;
            lobby.StartRequested += StartMatch;
            lobby.ChatReceived += chat =>
            {
                if (chat.Sender != C3LobbyChat.ServerSender) Debug.Log($"Hosted room chat: {chat.Sender}: {chat.Text}");
            };
            lobby.SaveSent += (path, tick) => Continue(path, tick);
            lobby.RoomMatchPicked += (name, tick) =>
            {
                // A name only: the server continues its own files, nothing else.
                string path = Path.Combine(matches, Path.GetFileName(name));
                if (Path.GetFileName(name) == name && File.Exists(path))
                {
                    Continue(path, tick);
                    return;
                }

                Debug.LogWarning($"Hosted room: the controller picked '{name}', which is none of its match files.");
                lobby?.RejectSave(C3LobbyRequestRejectReason.SaveFailed);
            };
            state.Changed += PublishOpen;
            occupancy.Opened();
            matchController = string.Empty;
            namedHost = null;
            matchHost = new C3HostedMatchHost();
            Publish();
            C3LobbyHost offered = lobby;
            C3Background.Run("room match list", () => OfferRoomMatchesAsync(offered), lifetime.Token);
            PruneReceived(lobby);
        }

        // The server's own matches that continue, newest first, for its
        // controller to pick (C3LobbyHost.OfferRoomMatches).
        private async Task OfferRoomMatchesAsync(C3LobbyHost offered)
        {
            try
            {
                string folder = matches;
                List<C3MatchListing> listings = await Task.Run(() => C3MatchFiles.List(folder, quiet: true)
                    .Where(listing => listing.HasWorldSnapshot).ToList());
                if (lobby == offered) offered.OfferRoomMatches(listings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"Hosted room: cannot list its match files: {exception.Message}");
            }
        }

        // The controller's pick: the room continues the save it sent or one
        // of the server's own matches, or goes back to a generated map (null).
        // As a host's room does (C3HostRoom.PickSaveAsync).
        private void Continue(string? path, ulong? tick) =>
            C3Background.Run("room save pick", () => ContinueAsync(path, tick), lifetime.Token);

        private async Task ContinueAsync(string? path, ulong? tick)
        {
            int pick = ++savePick;
            C3LobbyHost room = lobby!;
            try
            {
                if (path == null)
                {
                    if (room.State.SetSave(null, () => room.ServeSave(null)) is { } refusal)
                        room.RejectSave(refusal);
                    return;
                }

                var prepared = await C3HostRoom.PrepareSaveAsync(process.Install, path, tick);
                if (pick != savePick || lobby != room || start != null) return;
                C3LobbyRequestRejectReason? rejected = C3HostRoom.ContinueSave(room, prepared);
                if (rejected == null)
                {
                    PruneReceived(room);
                    return;
                }

                Debug.LogWarning($"Hosted room: the picked save was refused: {rejected}.");
                room.RejectSave(rejected.Value);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The file is the controller's: anything it holds is no reason to fail.
                if (pick != savePick || lobby != room) return;
                Debug.LogWarning($"Hosted room: cannot continue the picked save: {exception}");
                room.State.SetSave(null, () => room.ServeSave(null));
                room.RejectSave(C3LobbyRequestRejectReason.SaveFailed);
            }
        }

        // Received saves are working files for the pick the room serves: the
        // others go with every pick, and all of them once its match started
        // or the room closed (null). Part files stay while an upload may be
        // writing one; a fresh room has none.
        private void PruneReceived(C3LobbyHost? room) =>
            C3Background.Run("received saves prune", () => PruneReceivedAsync(room), CancellationToken.None);

        private Task PruneReceivedAsync(C3LobbyHost? room)
        {
            string directory = process.UserData.Working;
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (room?.Save is { } save) kept.Add(Path.GetFullPath(save.Path));
            bool parts = room == null || !room.State.SavePending;
            return Task.Run(() =>
            {
                if (!Directory.Exists(directory)) return;
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (kept.Contains(Path.GetFullPath(file)) || !parts && file.EndsWith(".part", StringComparison.Ordinal))
                        continue;
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        Debug.LogWarning($"Hosted room: keeps the received file {Path.GetFileName(file)}: {exception.Message}");
                    }
                }
            });
        }

        private void Close()
        {
            savePick++;
            if (state != null) state.Changed -= PublishOpen;
            lobby?.Dispose();
            lobby = null;
            state = null;
            PruneReceived(null);
        }

        // A lobby starts afresh; a started room quits with its match.
        private void Reset(string why)
        {
            if (start != null)
            {
                Debug.Log($"Hosted room: its match ends, {why}; quitting.");
                QuitClosing(0);
                return;
            }

            Debug.Log($"Hosted room: reset, {why}.");
            Close();
            Open();
        }

        private void PublishOpen() => Publish();

        private void Publish(string? watchEndpoint = null, string? passwordHash = null) => online!.Room.PublishSummary(Summary(),
            started: start != null,
            state!.Snapshot().Addons.Where(addon => addon.State == C3RoomAddonState.Required).Select(addon => addon.Id).ToArray(),
            watchEndpoint: watchEndpoint, passwordHash: passwordHash);

        private C3LobbySummary Summary()
        {
            C3LobbySummary summary = state!.Summary;
            if (spectatorPolicy is not { } policy) return summary;
            return new C3LobbySummary(summary.GameName, summary.HostName, summary.HostColor, summary.Players,
                summary.Seats, policy.HasPassword, summary.Map,
                summary.Rules.WithSpectators(policy.Mode).WithSpectatorDelay(policy.Delay), summary.Roster);
        }

        // password: null kept it, empty cleared it.
        private void OnSpectatorPolicyApplied(C3SpectatorsRule mode, string? password, C3SpectatorDelayRule delay)
        {
            bool hasPassword = password != null ? password.Length != 0 : spectatorPolicy?.HasPassword ?? state!.HasPassword;
            spectatorPolicy = (mode, delay, hasPassword);
            Publish(online!.Peers.Identity,
                password == null ? null : password.Length == 0 ? string.Empty : C3CentralProtocol.HashRoomPassword(password));
        }

        // A watcher is the room member whose p2p endpoint names its peer
        // identity on the match server's link.
        private void OnWatcherKicked(C3MatchWatcher watcher) =>
            KickMember(watcher.Identity.Length == 0 ? null : online!.Room.MemberOfPeer(watcher.Identity)?.member,
                $"watcher '{watcher.Name}'");

        // A live seat is the lobby player its credential was given to.
        private void OnSpectatorKicked(int player)
        {
            C3JoinCredential credential = start!.Roster.Players[player].Credential;
            int? seated = start.Credentials.Where(entry => entry.Value == credential).Select(entry => (int?)entry.Key)
                .FirstOrDefault();
            KickMember(seated is { } lobbyPlayer
                ? online!.Room.Members.FirstOrDefault(member => lobby!.PlayerOf(member.member) == lobbyPlayer)?.member
                : null, $"spectator seat {player}");
        }

        private void KickMember(string? member, string who)
        {
            if (member == null)
            {
                Debug.LogWarning($"Hosted room: the kicked {who} is no room member; the coordinator keeps whoever it is.");
                return;
            }

            online!.Room.Kick(member, online.Room.Controller, refusal =>
            {
                if (refusal != null) Debug.LogWarning($"Hosted room: the coordinator refused to kick the {who}: {refusal}.");
            });
        }

        // server.room.setup: the map, rules and seats its script gives the
        // lobby, as the controller's settings and seat requests would.
        Task C3Scripting.IC3ScriptRoom.Setup(C3Scripting.C3ScriptRoomSetup setup, CancellationToken cancellationToken)
        {
            C3LobbyState room = state ?? throw new C3Lua.C3LuaException("server.room.setup: the room is not open.");
            if (start != null) throw new C3Lua.C3LuaException("server.room.setup: the room's match started.");
            return SetUp(room, setup, cancellationToken, () => state == room && start == null);
        }

        internal static async Task SetUp(C3LobbyState room, C3Scripting.C3ScriptRoomSetup setup,
            CancellationToken cancellation = default, Func<bool>? stillOpen = null)
        {
            const string call = "server.room.setup";
            await room.PrepareSettingsAsync(cancellation: cancellation);
            if (stillOpen?.Invoke() == false) throw new C3Lua.C3LuaException($"{call}: the room changed while loading.");
            C3LobbyMap map = room.Map;
            C3MatchRules rules = room.Rules;
            try
            {
                if (setup.Map is { } values)
                {
                    C3LobbyMap given = C3LobbyMap.FromMap(values);
                    // A map naming no seed keeps the lobby's fresh one.
                    map = values.ContainsKey(C3MapSettings.Seed) ? given : new C3LobbyMap(map.Randkey0, map.Randkey1,
                        given.Values, given.PlayerCount, given.StartPositions, given.AssignmentSeed, given.FixedPlayerCount,
                        given.Preview, given.CountriesLocked, given.NationPool, given.TeamsLocked);
                }

                if (setup.Rules != null) rules = C3MatchRules.FromMap(setup.Rules);
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new C3Lua.C3LuaException($"{call}: {exception.Message}");
            }

            if (room.Policy == null && !rules.Addons.SequenceEqual(room.Rules.Addons))
            {
                await room.PrepareSettingsAsync(rules, cancellation);
                if (stillOpen?.Invoke() == false) throw new C3Lua.C3LuaException($"{call}: the room changed while loading.");
            }
            if (setup.Map != null && room.MapRefusal(map, rules) is { } words)
                throw new C3Lua.C3LuaException($"{call}: the room refuses the map: {words}");
            if (room.SetSettings(room.GameName, map, rules) is { } refused)
                throw new C3Lua.C3LuaException($"{call}: the room refuses the map and rules: {refused}.");
            if (setup.Seats is not { } seats) return;
            if (seats.Count > C3LobbyState.MaximumPlaying)
                throw new C3Lua.C3LuaException($"{call}: a room seats at most {C3LobbyState.MaximumPlaying}.");
            for (int seat = 0; seat < C3LobbyState.MaximumPlaying; seat++)
            {
                C3LobbySeatKind kind = seat >= seats.Count ? C3LobbySeatKind.Closed
                    : seats[seat].Bot != null ? C3LobbySeatKind.Ai : C3LobbySeatKind.Open;
                string? bot = seat < seats.Count ? seats[seat].Bot : null;
                if (bot != null && room.BotType(bot) == null)
                {
                    throw new C3Lua.C3LuaException($"{call}: seat {seat + 1}: the room offers no bot type '{bot}'; it offers " +
                        string.Join(", ", room.BotTypes.Select(type => type.Id)) + ".");
                }

                if (room.SetSeat(seat, kind, bot) is { } seatRefused)
                    throw new C3Lua.C3LuaException($"{call}: seat {seat + 1}: {seatRefused}.");
                if (seat >= seats.Count) continue;
                C3Scripting.C3ScriptRoomSeat given = seats[seat];
                C3LobbySeat current = room.Snapshot().Seats[seat];
                C3Nation? nation = current.Nation;
                if (given.Nation is { } id)
                {
                    nation = room.Nations.Where(playable => playable.Id == id).Select(playable => (C3Nation?)playable)
                        .FirstOrDefault() ?? throw new C3Lua.C3LuaException($"{call}: seat {seat + 1}: no nation '{id}' plays here.");
                }

                int team = given.Team ?? current.Team;
                if (team is < 0 or > C3LobbySeat.MaximumTeam)
                    throw new C3Lua.C3LuaException($"{call}: seat {seat + 1}: a team is 0 to {C3LobbySeat.MaximumTeam}.");
                room.SetSeatDetails(seat, nation, team, current.Color);
                if (given.Color is { } colour)
                {
                    if (colour is < 0 or >= C3LobbyState.Colours)
                        throw new C3Lua.C3LuaException($"{call}: seat {seat + 1}: a colour is 0 to {C3LobbyState.Colours - 1}.");
                    if (room.SetColour(seat, colour) is { } colourRefused)
                        throw new C3Lua.C3LuaException($"{call}: seat {seat + 1}: {colourRefused}.");
                }
            }
        }

        // server.room.start: the lobby's match starts as the controller's
        // Start would start it; the task ends once it runs.
        async Task C3Scripting.IC3ScriptRoom.Start(CancellationToken cancellationToken)
        {
            const string call = "server.room.start";
            C3LobbyState room = state ?? throw new C3Lua.C3LuaException($"{call}: the room is not open.");
            await room.PrepareLobbyAsync(cancellationToken);
            if (state != room) throw new C3Lua.C3LuaException($"{call}: the room changed while loading.");
            if (start != null) throw new C3Lua.C3LuaException($"{call}: the room's match started.");
            if (drain.Requested) throw new C3Lua.C3LuaException($"{call}: the room is draining.");
            if (room.StartBlock != C3LobbyStartBlock.None)
                throw new C3Lua.C3LuaException($"{call}: the room cannot start: {room.StartBlock}.");
            var served = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            matchServed = served;
            StartMatch();
            using CancellationTokenRegistration registration = cancellationToken.Register(() => served.TrySetCanceled(cancellationToken));
            await served.Task.ConfigureAwait(false);
        }

        // The match runs in this process, as local play's does; players load
        // its world from it.
        private void StartMatch() => C3Background.Run("room match start", () => StartMatchAsync(), lifetime.Token);

        private async Task StartMatchAsync()
        {
            if (start != null) return;
            C3LobbyState starting = state!;
            C3LobbyStart started = start = starting.Finalize(new System.Random());
            humanSeats = started.Roster.Players.Any(player => player.Kind == C3PlayerKind.Human);
            // The room stops serving its save at Start.
            string? savePath = lobby!.Save?.Path;
            starting.Changed -= PublishOpen;
            matchController = online!.Room.Controller;
            string[] reportMembers = Array.Empty<string>();
            C3OnlineMatchReport.Try(() => reportMembers = C3MatchReportServer.Members(started, lobby, online.Room));
            lobby.Start(started);
            Publish();
            Debug.Log($"Hosted room: match started for {started.Roster.Players.Count} players.");
            DedicatedServerMatch served;
            Task<byte[]>? startingWorld = null;
            try
            {
                // A continued match goes on in a file that keeps its replay
                // from the match's start.
                C3DedicatedMatchPlan plan = await C3DedicatedMatchPlan.PrepareAsync(gameRoot, process.Install,
                    process.UserData.Working, matches, process.Config.Server, string.Empty,
                    started.Setup != null ? null
                        : new C3DedicatedContinue(savePath!, started.Save?.Tick, null, started.Rules.ContinueMap()),
                    async () => new C3GeneratedWorldSource(gameRoot, process.Install,
                        await C3GeneratedWorldSource.GenerateAsync(gameRoot, process.Install, started.Setup!, lifetime.Token),
                        started.Setup!), lifetime.Token);
                startingWorld = plan.StartingWorld;
                // The bots of the addons the room had on play its AI seats.
                C3ServerOptions options = C3ServerOptions.From(process);
                options.Settings = starting.PolicySettings;
                options.OfferedBots = starting.BotTypes;
                options.SpectatorPassword = starting.Password;
                // The room's script plays on in the match's runtime.
                options.Scripts = scripts;
                // One link of a process listens for peers: the match's from
                // now on. This one keeps GameNetworkingSockets up meanwhile,
                // so the process keeps its identity and ICE servers.
                using (new C3GnsLink(new[] { 0 }, new ushort[] { 1 }))
                {
                    online!.Peers.HandToMatchServer();
                    served = await session.Match.LaunchAsync(new DedicatedServerLaunch(plan.Source,
                        new NetworkListenEndpoint("0.0.0.0", direct?.Port ?? 0), roster: started.Roster)
                    {
                        Recording = plan.Recording(process.Config.Server),
                        Continued = plan.Continued,
                        Peers = true,
                        ServerReports = new C3OnlineMatchReports(),
                        StartingWorld = startingWorld,
                        ServerOptions = options
                    }, lifetime.Token);
                }

                served.Server.Reporting?.Connect(online.Room.MatchReports(), reportMembers);
                if (startingWorld != null) await startingWorld;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Debug.LogException(exception);
                QuitClosing(1);
                return;
            }

            served.Server.EnableTickLog();
            match = served;
            matchServed?.TrySetResult(true);
            C3HeadlessHost.PaceFrames(served);
            served.Server.Control.EndGrace = TimeSpan.FromSeconds(process.Config.Server.EndGraceSeconds);
            // The controller stopped it or its grace ran out. Raised inside
            // the transport's update: the quit unloads it a frame later.
            served.Server.Control.ShutdownRequested += reason =>
            {
                Debug.Log($"Hosted room: the match ended ({reason}); quitting.");
                QuitClosing(0, reason);
            };
            served.Server.Control.SpectatorPolicyApplied += OnSpectatorPolicyApplied;
            served.Server.Control.WatcherKicked += OnWatcherKicked;
            served.Server.Control.SpectatorKicked += OnSpectatorKicked;
            lobby.ServeMatch(online!.Peers.Identity, served.Port);
            Publish(online.Peers.Identity);
            PruneReceived(null);
        }

        // Every caller is the coordinator turning the server away (or Run
        // failing before any match), so dropped players waiting to rejoin are
        // no reason to stay: an online rejoin reaches the match server only
        // through the room's signals, which this server no longer has.
        private void Quit(string why)
        {
            if (quitting || quitAfterMatch != null) return;
            if (match?.Server.Players.ConnectedPlayers > 0)
            {
                // Its players play on over the match's own links.
                quitAfterMatch = why;
                Debug.LogError($"Hosted room: {why}; quitting once nobody plays its match.");
                return;
            }

            Debug.LogError($"Hosted room: {why}; quitting.");
            QuitClosing(1);
        }

        // Its match ends first, unloaded, so its file, replay and statistics
        // are written (C3DedicatedMatchEnd). Its room ends at once with the
        // 1000 close; a quit that cut it would leave its players waiting for
        // the coordinator to give up on it.
        private void QuitClosing(int exitCode, string matchEnd = "The room server shut down.")
        {
            if (quitting) return;
            quitting = true;
            StopConsole();
            lifetime.Cancel();
            C3Background.Run("room quit", () => QuitClosingAsync(exitCode, matchEnd), CancellationToken.None);
        }

        private async Task QuitClosingAsync(int exitCode, string matchEnd)
        {
            try
            {
                // Raised inside the transport's update: the unload waits a frame.
                if (match != null) await Awaitable.NextFrameAsync();
                if (!await C3DedicatedMatchEnd.RunAsync(session.Match, matchEnd, () =>
                    {
                        Task closed = online?.Room.CloseAsync() ?? Task.CompletedTask;
                        presence?.Dispose();
                        return closed;
                    }, CloseTimeout))
                    exitCode = 1;
            }
            finally
            {
                Application.Quit(exitCode);
            }
        }

        // The coordinator turned this server away on purpose: reconnecting
        // cannot help.
        private sealed class RefusedException : Exception
        {
            public RefusedException(string message)
                : base(message)
            {
            }
        }
    }
}
