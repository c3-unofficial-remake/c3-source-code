// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Gameplay;
using C3Lobby;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3UI.Screens.Settings;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Bot;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;
using C3Replication;

namespace C3Presentation
{
    // The multiplayer screen and its rooms: hosting, joining and watching
    // them, and the host's answers to requests to watch.
    public sealed partial class C3UIHost
    {
        // The network the room this player is in came from, which enters it
        // again when it drops; null for a room joined by address.
        private IC3RoomConnector? roomNetwork;

        private void OpenMultiplayer(string? message, string? details = null)
        {
            if (session.Flow.Transitioning || controls == null || mainMenu == null) return;
            ReleaseRejoin();
            process.Install.Pin(null);
            ReleaseRooms();
            // Out of any room: its working files go.
            _ = C3MatchFiles.DeleteTemporaryAsync(process.UserData);
            // A launch that failed leaves its room: a hosted one outlives it.
            session.Rooms.ReleaseMatchRoom();
            session.Rooms.SetStatus("idle");
            // Out of a room the multiplayer screen it was in goes on.
            if (multiplayer?.Screen.parent != controls)
            {
                ReleaseMultiplayer();
                multiplayer = new C3MultiplayerMenu(process, session.Text, multiplayerMode, session.Rooms.Networks);
                multiplayer.Screen.CreateRequested += OpenHostRoom;
                multiplayer.Screen.JoinRequested += JoinListedRoom;
                multiplayer.Screen.WatchRequested += WatchListedRoom;
                multiplayer.Screen.JoinAddressRequested += OpenJoinRoom;
                multiplayer.Screen.SettingsRequested += () => OpenSettings("general");
                multiplayer.Screen.AddonsRequested += OpenAddons;
                multiplayer.Screen.BackRequested += ShowMainMenu;
                controls.Clear();
                controls.Add(multiplayer.Screen);
            }

            multiplayer!.Screen.CloseRoom();
            if (message != null) multiplayer.ShowStatus(message, details);
        }

        // The Settings player name; C3LobbyState clips it.
        private string PlayerName => process.Settings.Current.EffectivePlayerName;

        private void OpenHostRoom(string gameName, string password)
        {
            if (session.Flow.Transitioning || controls == null || multiplayer == null) return;
            if (C3ServerProcessSettings.ResolveLanExecutable(process) == null)
            {
                multiplayer.ShowStatus(session.Text.Key("ui.lobby.no_server",
                    "Hosting a room needs the built game (Project Settings > C3)."));
                return;
            }

            IC3RoomConnector network = session.Rooms.In(multiplayer.Screen.Mode);
            _ = EnterRoomAsync(network, null, joined => CreateHostRoom(network, gameName, password, joined),
                password: password);
        }

        private void CreateHostRoom(IC3RoomConnector network, string gameName, string password, IC3Room room)
        {
            if (controls == null || multiplayer == null)
            {
                room.Dispose();
                return;
            }

            try
            {
                hostRoom = new C3HostRoom(process, session.Text, gameRoot, network.Nickname ?? PlayerName, gameName,
                    password, room);
            }
            catch (C3PresetLoadException failure)
            {
                room.Dispose();
                multiplayer.ShowStatus(C3PresetLoadNotice.Message(session.Text, failure));
                return;
            }
            catch (Exception exception)
            {
                room.Dispose();
                Debug.LogException(exception);
                multiplayer.ShowStatus(exception.Message);
                return;
            }

            roomNetwork = network;
            ShowHostRoom();
        }

        private void ShowHostRoom()
        {
            C3HostRoom room = hostRoom!;
            room.StartRequested += StartHostedMatch;
            room.Closed += reason => deferred = () => OpenMultiplayer(reason);
            room.HandedOver += joined => deferred = () => JoinHandedOverRoom(room, joined);
            room.InLobby();
            multiplayer?.Screen.ShowRoom(hostRoom.Screen, hostRoom.RoomKey);
        }

        // The host left the room this player joined and the coordinator
        // promoted this player, or the host handed the room to it: its lobby
        // goes on as a host room.
        private void HostPromotedRoom(C3JoinRoom room, C3LobbyHost lobby, bool handedOver)
        {
            IC3Room? taken = joinRoom == room && controls != null ? room.TakeRoom() : null;
            if (taken == null)
            {
                lobby.Dispose();
                return;
            }

            ReleaseRooms();
            hostRoom = new C3HostRoom(process, session.Text, gameRoot, lobby, taken);
            ShowHostRoom();
            hostRoom.Screen.ShowStatus(handedOver
                ? session.Text.Key("ui.lobby.handed_host", "The host handed the room to you. You host it now.")
                : session.Text.Key("ui.lobby.promoted", "The host left. You host the room now."));
        }

        // This host handed its room to another player: it stays in it as a
        // joiner. Its host screen stays up, disabled, until the new host
        // sends the room.
        private void JoinHandedOverRoom(C3HostRoom room, C3JoinRoom joined)
        {
            if (hostRoom != room || controls == null)
            {
                joined.Dispose();
                return;
            }

            hostRoom = null;
            room.Screen.SetEnabled(false);
            room.Dispose();
            Watch(joined);
        }

        private void JoinListedRoom(C3MultiplayerRoom listed, string password)
        {
            if (multiplayer == null) return;
            IC3RoomConnector network = session.Rooms.In(multiplayer.Screen.Mode);
            _ = EnterRoomAsync(network, listed.Key, joined => OpenJoinRoom(network, password, joined),
                password: password);
        }

        private void WatchListedRoom(C3MultiplayerRoom listed, string password)
        {
            if (session.Flow.Transitioning || controls == null || multiplayer == null || lifetime == null || !listed.Watchable) return;
            _ = WatchRoomAsync(session.Rooms.In(multiplayer.Screen.Mode), listed, password);
        }

        private async Task WatchRoomAsync(IC3RoomConnector network, C3MultiplayerRoom listed, string password)
        {
            if (lifetime == null || multiplayer == null) return;
            C3MultiplayerMenu browser = multiplayer;
            using CancellationTokenSource entry = CancellationTokenSource.CreateLinkedTokenSource(
                lifetime.Token, browser.RoomEntryCancellation);
            using CancellationTokenSource waitWatch = CancellationTokenSource.CreateLinkedTokenSource(entry.Token);
            void ShowWaiting()
            {
                if (listed.Spectators == C3SpectatorsRule.AskHost)
                {
                    browser.ShowEntering(
                        session.Text.Key("ui.spectator.request.waiting", "Waiting for the host to approve your request..."),
                        () => waitWatch.Cancel());
                }
                else
                {
                    browser.ShowEntering(session.Text.Key("internet.connecting", "Connecting..."));
                }
            }

            if (!network.Ready)
            {
                ShowWaiting();
                multiplayer?.ShowStatus(session.Text.Key("ui.multiplayer.not_online", "Not connected to online play yet."));
                return;
            }

            try
            {
                // A network that answers at once shows no wait.
                var watching = network.WatchAsync(listed, password, waitWatch.Token);
                if (!watching.IsCompleted) ShowWaiting();
                (IC3Room? connected, NetworkConnectEndpoint server, string joinPassword) = await watching;
                if (waitWatch.IsCancellationRequested || multiplayer != browser)
                {
                    connected?.Dispose();
                    return;
                }

                if (connected != null)
                {
                    if (listed.Spectators == C3SpectatorsRule.AskHost)
                        browser.ShowEntering(session.Text.Key("internet.connecting", "Connecting..."));
                    session.Flow.TakeMatchRoom(connected, joiner: false);
                }

                // A room carries the stream's ICE signals.
                StartSpectatorStream(server, network.Nickname ?? PlayerName, joinPassword,
                    connected != null ? session.Match.Signals : null, browser.Screen);
            }
            catch (C3RoomRefusedException refused)
            {
                if (waitWatch.IsCancellationRequested) return;
                Debug.Log($"C3 rooms: watching {listed.Key} was refused ({refused.Code}): {refused.Message}");
                multiplayer?.ShowStatus(C3RoomText.Refusal(session.Text, refused.Code));
            }
            catch (OperationCanceledException) when (waitWatch.IsCancellationRequested)
            {
                if (multiplayer == browser) browser.Screen.CloseRoom();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (waitWatch.IsCancellationRequested) return;
                Debug.LogException(exception);
                multiplayer?.ShowStatus(exception.Message);
            }
        }

        // An online room publishes its match server's peer address.
        internal static NetworkConnectEndpoint OnlineWatchEndpoint(C3MultiplayerRoom listed) =>
            new(listed.WatchEndpoint, 0);

        private void StartSpectatorStream(NetworkConnectEndpoint endpoint, string name, string password,
            C3PeerSignals? signals, VisualElement previousScreen)
        {
            if (session.Flow.Transitioning || lifetime == null) return;
            _ = LaunchAsync(session.Flow.SpectatorStream(endpoint, name, password, signals), previousScreen,
                lifetime.Token);
        }

        // A room straight at its host's lobby address.
        private void OpenJoinRoom(string address, ushort port, string password)
        {
            if (session.Flow.Transitioning || controls == null || multiplayer == null) return;
            ReleaseRooms();
            try
            {
                Watch(new C3JoinRoom(process, session.Text, gameRoot, address, port, PlayerName, password));
                roomNetwork = null;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                multiplayer.ShowStatus(exception.Message);
            }
        }

        private void OpenJoinRoom(IC3RoomConnector network, string password, IC3Room room)
        {
            if (controls == null || multiplayer == null)
            {
                room.Dispose();
                return;
            }

            ReleaseRooms();
            C3JoinRoom joined;
            try
            {
                joined = new C3JoinRoom(process, session.Text, gameRoot, room, network.Nickname ?? PlayerName, password);
            }
            catch (Exception exception)
            {
                room.Dispose();
                Debug.LogException(exception);
                multiplayer.ShowStatus(exception.Message);
                return;
            }

            roomNetwork = network;
            Watch(joined);
        }

        // Shows the room once the host sent it, and the multiplayer screen
        // with the reason when it ends.
        private void Watch(C3JoinRoom room)
        {
            joinRoom = room;
            room.Load = session.Load;
            multiplayer?.ShowEntering(session.Text.Key("internet.connecting", "Connecting..."));
            room.Joined += () => deferred = () =>
            {
                if (joinRoom != room || room.Screen == null || controls == null) return;
                room.InLobby();
                multiplayer?.Screen.ShowRoom(room.Screen, room.RoomKey);
            };
            room.Ended += reason => deferred = () =>
            {
                if (joinRoom == room) OpenMultiplayer(reason);
            };
            room.Dropped += key => deferred = () =>
            {
                if (joinRoom != room) return;
                IC3RoomConnector? network = roomNetwork;
                OpenMultiplayer(null);
                if (network != null)
                    _ = EnterRoomAsync(network, key, joined => OpenJoinRoom(network, room.Password, joined),
                        again: true, password: room.Password);
            };
            room.Started += start => deferred = () => StartJoinedMatch(room, start);
            room.Promoted += (lobby, handedOver) => deferred = () => HostPromotedRoom(room, lobby, handedOver);
        }

        // Joins a network's room (key), or with none creates one, then hands
        // it on; a refusal shows on the multiplayer screen. again: a room
        // entered again after it dropped waits a while for its network,
        // which may have dropped too and connects again.
        private async Task EnterRoomAsync(IC3RoomConnector network, string? key, Action<IC3Room> entered,
            bool again = false, string password = "")
        {
            if (lifetime == null || multiplayer == null) return;
            C3MultiplayerMenu browser = multiplayer;
            using CancellationTokenSource entry = CancellationTokenSource.CreateLinkedTokenSource(
                lifetime.Token, browser.RoomEntryCancellation);
            string connecting = session.Text.Key("internet.connecting", "Connecting...");
            bool ready = network.Ready;
            if (!ready) browser.ShowEntering(connecting);
            if (!ready && again)
            {
                try
                {
                    await network.ReadyAsync(entry.Token);
                    ready = true;
                }
                catch (C3RoomRefusedException refused)
                {
                    if (!entry.IsCancellationRequested) browser.Screen.ShowConnectionError(refused.Message);
                    return;
                }
                catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
                {
                    if (entry.IsCancellationRequested) return;
                }
            }

            if (!ready)
            {
                multiplayer?.ShowStatus(session.Text.Key("ui.multiplayer.not_online", "Not connected to online play yet."));
                return;
            }

            try
            {
                Task<IC3Room> entering = key == null
                    ? network.HostAsync(password, entry.Token)
                    : network.JoinAsync(key, password, entry.Token);
                // A network that answers at once shows no wait.
                if (!entering.IsCompleted) browser.ShowEntering(connecting);
                IC3Room connected = await entering;
                if (entry.IsCancellationRequested) connected.Dispose();
                else entered(connected);
            }
            catch (C3RoomRefusedException refused)
            {
                if (entry.IsCancellationRequested) return;
                Debug.Log($"C3 rooms: room {key ?? "(new)"} was refused ({refused.Code}): {refused.Message}");
                multiplayer?.ShowStatus(C3RoomText.Refusal(session.Text, refused.Code));
            }
            catch (OperationCanceledException) when (entry.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (entry.IsCancellationRequested) return;
                Debug.LogException(exception);
                multiplayer?.ShowStatus(exception.Message);
            }
        }

        // The host: the child server starts at once and its joiners get Start;
        // this client loads the world from it, as they do.
        private void StartHostedMatch(C3LobbyStart start) =>
            C3Background.Run("hosted match start", () => StartHostedMatchAsync(start), session.Lifetime);

        private async Task StartHostedMatchAsync(C3LobbyStart start)
        {
            if (session.Flow.Transitioning || hostRoom == null || lifetime == null) return;
            string? server = C3ServerProcessSettings.ResolveLanExecutable(process);
            if (server == null) return;
            C3HostRoom room = hostRoom;
            C3MatchStart? hosted;
            using (C3MatchFlow.Transition? transition = session.Flow.TryBeginTransition())
            {
                if (transition == null) return;
                room.Screen.ShowLaunching();
                try
                {
                    hosted = await session.Flow.HostAsync(room, start, server, () => hostRoom == room, lifetime.Token);
                    if (hosted == null) return;
                }
                catch (Exception exception)
                {
                    if (hostRoom != room || lifetime.IsCancellationRequested) return;
                    Debug.LogException(exception);
                    room.Screen.ShowLaunchFailure(exception.Message, FailureDetails(exception));
                    return;
                }
            }

            _ = LaunchAsync(hosted, room.Screen, lifetime.Token, describe: loading =>
            {
                if (start.Setup is { } setup) room.Screen.ShowIn(loading, setup);
            });
        }

        private void ReleaseHosted() => session.Flow.ReleaseHosted();

        // The joiner loads once the host's server is up: the match's world
        // comes from that server, over the pre-join connection the joiner
        // then joins over.
        private void StartJoinedMatch(C3JoinRoom room, C3LobbyStartMessage start)
        {
            if (session.Flow.Transitioning || joinRoom != room || room.Screen == null || lifetime == null) return;
            C3MatchStart joined = session.Flow.Joined(session, room, start);
            room.Screen.ShowLaunching();
            _ = LaunchAsync(joined, room.Screen, lifetime.Token, describe: loading =>
            {
                if (start.Setup is { } setup) room.Screen?.ShowIn(loading, setup);
            });
        }

        private C3UI.Controls.Hud.C3HudChat? spectatorRequestChat;

        private void FlushPendingSpectatorRequests()
        {
            UnitControlView? hud = MatchHud();
            if (hud?.Chat is not { } chat)
            {
                spectatorRequestChat = null;
                return;
            }
            if (session.Rooms.SpectatorRequestsShown && spectatorRequestChat == chat) return;
            spectatorRequestChat = chat;
            hud.ShowSpectatorRequests(session.Rooms.SpectatorRequests.Values.ToArray());
            hud.ShowSpectatorChatRequests(session.Rooms.SpectatorRequests, DecideSpectatorRequest);
            session.Rooms.SpectatorRequestsShown = true;
        }

        // The game menu's Spectators section follows the requests.
        private Action? spectatorRequestsChanged;

        private void OnSpectatorRequestsChanged() => spectatorRequestsChanged?.Invoke();

        // From the chat's notice or the game menu's list.
        private void DecideSpectatorRequest(string id, bool allow)
        {
            if (!session.Rooms.DecideSpectatorRequest(id, allow, out string nickname)) return;
            MatchHud()?.ResolveSpectatorChatRequest(id);
            string shown = session.Text.StreamerNames.Display(nickname, process.Settings.Current);
            string result = (allow
                ? session.Text.Key("ui.spectator.request.allowed", "Allowed %name% to watch.")
                : session.Text.Key("ui.spectator.request.denied", "Declined %name%'s request to watch."))
                .Replace("%name%", shown);
            MatchHud()?.Notify(result, C3World.C3NotificationKind.Notice);
            spectatorRequestsChanged?.Invoke();
        }

        private void ChangeSpectatorPolicy(C3ClientSession client, C3SpectatorsRule mode, string? password,
            C3SpectatorDelayRule delay)
        {
            client.Control.RequestSpectatorPolicy(mode, password, delay);
            session.Rooms.MatchRoom?.RepublishSpectators(mode, password,
                password != null ? password.Length != 0 : client.Control.SpectatorPolicy.HasPassword, delay);
        }

        // The hold-Tab players overlay: every side's player with
        // its connection, the spectators, then the requests to watch; the
        // host kicks spectators and answers requests there.
        private IReadOnlyList<C3UI.Controls.Hud.C3HudPlayersOverlay.Row> PlayersOverlayRows(C3ClientSession client)
        {
            var rows = new List<C3UI.Controls.Hud.C3HudPlayersOverlay.Row>();
            if (client.Bootstrap is not { } bootstrap) return rows;
            C3RosterView roster = client.Roster;
            C3Settings settings = process.Settings;
            C3MatchNotices? notices = session.Match.Current?.Presentation?.Notices;
            bool admin = client.Players.MayControlMatch;
            // A match of one player has no round trips to show.
            bool online = roster.Players.Count > 1;
            foreach (WorldParticipant side in bootstrap.Blueprint.Participants)
            {
                if (C3MatchRoster.IsNeutral(side)) continue;
                string name = session.Text.PlayerName(roster, side.SlotId, side.DisplayName, settings.Current);
                string state = session.Text.BotLabel(roster, side.SlotId) ?? session.Text.Key("ui.match.connected", "Connected");
                bool dropped = false;
                uint? ping = null;
                for (int index = 0; index < roster.Players.Count; index++)
                {
                    C3RosterPlayer player = roster.Players[index];
                    if (!player.Controls.Contains(side.SlotId)) continue;
                    if (player.Connected && online) ping = Math.Max(ping ?? 0, player.PingMilliseconds);
                    if (!player.Connected || C3MatchNotices.IsDropped(player))
                    {
                        dropped = true;
                        state = notices?.SurrendersIn(index) is { } seconds
                            ? session.Text.Key("ui.match.disconnected_in", "Disconnected %time%")
                                .Replace("%time%", $"{seconds / 60}:{seconds % 60:00}")
                            : session.Text.Key("ui.match.disconnected", "Disconnected");
                    }
                    else if (player.IsHost) state = session.Text.Key("ui.match.host", "Host");
                }
                C3PlayerResult result = C3PlayerResults.Of(client.Players.Results, side.SlotId);
                bool @out = result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered;
                if (@out)
                {
                    dropped = false;
                    state = result == C3PlayerResult.Surrendered
                        ? session.Text.Key("ui.match.surrendered", "Surrendered")
                        : session.Text.Key("ui.match.defeated", "Defeated");
                }
                rows.Add(new C3UI.Controls.Hud.C3HudPlayersOverlay.Row(name,
                    C3Objects.C3PlayerColors.FlagOf(process, side.Color), state, dropped, @out, null, null, ping,
                    C3UI.Localization.C3UiText.PlayerColorOf(session.Text, process, side.Color)));
            }
            string live = session.Text.Key("ui.match.watching_live", "Spectator, live");
            for (int index = 0; index < roster.Players.Count; index++)
            {
                C3RosterPlayer player = roster.Players[index];
                if (!player.Controls.IsEmpty || !player.Connected) continue;
                int seat = index;
                rows.Add(new C3UI.Controls.Hud.C3HudPlayersOverlay.Row(player.Name, null, live, false, false,
                    admin && seat != client.Players.Player ? () => KickSpectatorSeat(client, seat) : null, null,
                    player.PingMilliseconds));
            }
            string? delay = client.Control.SpectatorPolicy.Delay switch
            {
                C3SpectatorDelayRule.Minutes2 => session.Text.Key("ui.match.spectator_delay.2_min", "2 min"),
                C3SpectatorDelayRule.Minutes5 => session.Text.Key("ui.match.spectator_delay.5_min", "5 min"),
                _ => null
            };
            string delayed = delay == null ? live
                : session.Text.Key("ui.match.watching_delayed", "Spectator, delayed %delay%").Replace("%delay%", delay);
            foreach (C3MatchWatcher watcher in client.Players.Watchers)
                rows.Add(new C3UI.Controls.Hud.C3HudPlayersOverlay.Row(watcher.Name, null, delayed, false, false,
                    admin ? () => KickWatcher(client, watcher) : null, null));
            foreach ((string id, string requester) in session.Rooms.SpectatorRequests)
                rows.Add(new C3UI.Controls.Hud.C3HudPlayersOverlay.Row(
                    session.Text.StreamerNames.Display(requester, settings.Current), null,
                    session.Text.Key("ui.match.spectator_request", "Asks to watch"), false, false, null,
                    allow => DecideSpectatorRequest(id, allow)));
            return rows;
        }

        // The match server ends the watcher's broadcast; the room's
        // coordinator kick bars it from coming straight back.
        private void KickWatcher(C3ClientSession client, C3MatchWatcher watcher)
        {
            client.Control.RequestKickWatcher(watcher.Id);
            session.Rooms.MatchRoom?.KickWatcher(watcher);
        }

        // The match server releases the seat, so its credential seats no
        // one again; the coordinator kick bars it from the room.
        private void KickSpectatorSeat(C3ClientSession client, int player)
        {
            client.Control.RequestKickSpectator(player);
            session.Rooms.MatchRoom?.KickSpectatorSeat(player);
        }
    }
}
