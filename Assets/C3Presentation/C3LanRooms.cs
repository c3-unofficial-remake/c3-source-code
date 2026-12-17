// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Net;
using C3Runtime;
using C3UI.Screens.Lobby;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // The LAN's rooms: announced on the local network
    // and joined straight at their host's lobby address.
    internal sealed class C3LanRooms : IC3RoomConnector
    {
        public C3MultiplayerMode Mode => C3MultiplayerMode.Lan;
        public bool OpensLinks => false;
        public string? Nickname => null;
        public bool Ready => true;

        public Task ReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public IC3RoomDirectory Directory(C3MultiplayerMenu menu) => new C3LanDirectory(menu);

        public Task<IC3Room> HostAsync(string password, CancellationToken cancellationToken) =>
            Task.FromResult<IC3Room>(new C3LanRoom());

        // A LAN room's key is its lobby address:port.
        public Task<IC3Room> JoinAsync(string key, string password, CancellationToken cancellationToken)
        {
            int separator = key.LastIndexOf(':');
            return Task.FromResult<IC3Room>(new C3LanRoom(key[..separator],
                ushort.Parse(key[(separator + 1)..], CultureInfo.InvariantCulture)));
        }

        // A started LAN room announces its match server's address:port.
        public Task<(IC3Room? Room, NetworkConnectEndpoint Server, string Password)> WatchAsync(C3MultiplayerRoom listed,
            string password, CancellationToken cancellationToken)
        {
            int separator = listed.WatchEndpoint.LastIndexOf(':');
            if (separator <= 0 || !ushort.TryParse(listed.WatchEndpoint[(separator + 1)..], NumberStyles.None,
                    CultureInfo.InvariantCulture, out ushort port) || port == 0)
                throw new C3RoomRefusedException(C3RoomText.BroadcastUnavailable);
            return Task.FromResult<(IC3Room?, NetworkConnectEndpoint, string)>((null,
                new NetworkConnectEndpoint(listed.WatchEndpoint[..separator].Trim('[', ']'), port), password));
        }

        // A LAN match is rejoined at its server, with no room on the way.
        public bool Reaches(C3RememberedMatch match) => false;

        public Task<(IC3Room? Room, string? Gone, bool Ended)> EnterMatchRoomAsync(C3RememberedMatch remembered,
            C3PeerSignals signals, CancellationToken cancellationToken) =>
            Task.FromResult<(IC3Room?, string?, bool)>((null, null, false));

        public void SetStatus(string status)
        {
        }

        public void Update()
        {
        }

        public void Dispose()
        {
        }
    }

    // The LAN's rooms on the multiplayer screen, as their announcements
    // arrive.
    internal sealed class C3LanDirectory : IC3RoomDirectory
    {
        private readonly C3MultiplayerMenu menu;
        private C3LobbyBrowser? browser;

        public C3LanDirectory(C3MultiplayerMenu menu)
        {
            this.menu = menu;
        }

        // A new browser forgets the rooms heard so far and lists what answers now.
        public void Show()
        {
            C3MultiplayerScreen screen = menu.Screen;
            screen.ShowRooms(Array.Empty<C3MultiplayerRoom>());
            try
            {
                C3LobbyBrowser listening = new();
                listening.RoomsChanged += () => screen.ShowRooms(listening.Rooms.Select(room => LanRoom(room)).ToList());
                browser = listening;
            }
            catch (InvalidOperationException exception)
            {
                Debug.LogWarning($"C3 LAN discovery is unavailable: {exception.Message}");
                screen.ShowStatus(menu.Text.Key("ui.lobby.no_discovery",
                    "Games on the local network cannot be listed; join by address."));
            }
        }

        public void Hide()
        {
            browser?.Dispose();
            browser = null;
        }

        public void ForgetLink()
        {
        }

        public void OpenLink(C3GameLink link)
        {
        }

        public void Update() => browser?.Update();

        internal static C3MultiplayerRoom LanRoom(C3LobbyRoom room, int ownProtocol = C3NetworkProtocol.Version,
            bool? strict = null)
        {
            C3LobbySummary summary = room.Announce.Summary;
            return new C3MultiplayerRoom(room.Key, summary.GameName, summary.HostName, summary.HostColor,
                summary.Map.Parameters(1), summary.Resources, summary.PeaceTime, summary.HasPassword,
                summary.Players, summary.Seats, room.Ping, summary.Cheats,
                otherBuild: C3MultiplayerMenu.OtherBuild(room.Announce.Protocol, room.Announce.Version, ownProtocol: ownProtocol),
                buildRefused: C3MultiplayerMenu.Refused(room.Announce.Protocol, ownProtocol, strict),
                started: room.Announce.Started, version: room.Announce.Version,
                spectators: summary.Rules.Spectators == C3SpectatorsRule.AskHost
                    ? C3SpectatorsRule.Off
                    : summary.Rules.Spectators,
                spectatorDelay: summary.Rules.SpectatorDelay,
                watchEndpoint: room.Announce.Started ? room.Key : string.Empty);
        }
    }

    // A LAN room: its lobby straight at the host's address, announced on the
    // local network while it is open (C3LobbyHost), and its running match
    // while others may watch it.
    internal sealed class C3LanRoom : IC3Room
    {
        private readonly string? address;
        private readonly ushort port;
        private C3LobbyAnnouncer? matchAnnouncer;

        // A room this player hosts.
        public C3LanRoom()
        {
        }

        // A room at its host's lobby address.
        public C3LanRoom(string address, ushort port)
        {
            this.address = address;
            this.port = port;
        }

        public string? Key => null;
        public Uri? Coordinator => null;
        public IC3MatchServerPeers? Peers => null;
        public bool HandsHost => false;
        public bool IsClosed => false;
        public C3RoomRemoval Removal => C3RoomRemoval.None;
        public bool HostAway => false;
        public bool Hosted => false;
        public IC3MatchReportTarget? MatchReports => null;

        // A LAN room has no coordinator to keep it, hand it over or relay
        // requests to watch: these never come.
        public event Action<string>? KeepFailed { add { } remove { } }
        public event Action<string>? HandOverRefused { add { } remove { } }
        public event Action? StatusChanged { add { } remove { } }
        public event Action? JoinedRoom { add { } remove { } }
        public event Action<string>? Closed { add { } remove { } }
        public event Action? ServerStopped { add { } remove { } }
        public event Action<NetworkConnectEndpoint>? ServerMoved { add { } remove { } }
        public event Action<string, string>? SpectatorRequested { add { } remove { } }
        public event Action<string>? SpectatorRequestCancelled { add { } remove { } }

        public C3LobbyHost HostLobby(C3LobbyState state) => new(state, C3NetworkProtocol.Version, announces: true);

        public C3LobbyClient JoinLobby(string name, string password, C3GameInstallation install,
            IReadOnlyList<C3BotType> offeredBots) =>
            new(address ?? throw new InvalidOperationException("A hosted LAN room has no address to join."), port,
                name, password, C3NetworkProtocol.Version, install, offeredBots);

        public void KeepPassword(string password)
        {
        }

        public void Publish(C3LobbySummary summary, bool started)
        {
        }

        public void InLobby()
        {
        }

        public void TakeForMatch(bool joiner, Action<NetworkConnectEndpoint> serverMoved, Action serverStopped)
        {
        }

        public void Started(C3LobbySummary summary, string address, ushort port, C3LobbyHost lobby, C3LobbyStart start,
            C3HostLaunch launch, CancellationToken lifetime)
        {
            if (start.Rules.Spectators != C3SpectatorsRule.Off && port != 0) Announce(summary, port);
        }

        public void Resumed(C3LobbySummary summary, string address, ushort port, C3LobbyStart start, C3HostLaunch launch,
            CancellationToken cancellationToken)
        {
            if (port > 0 && start.Rules.Spectators != C3SpectatorsRule.Off) Announce(summary, port);
        }

        // LAN players find the running match at its server's port.
        private void Announce(C3LobbySummary summary, ushort server)
        {
            matchAnnouncer?.Dispose();
            matchAnnouncer = new C3LobbyAnnouncer(() => new C3LobbyAnnounce(
                C3NetworkProtocol.Version, summary, server, started: true, version: C3Build.Version));
        }

        public void EndAnnouncement()
        {
            matchAnnouncer?.Dispose();
            matchAnnouncer = null;
        }

        public void StopKeeping(string reason)
        {
        }

        public void TellServerStopped()
        {
        }

        public void DecideSpectator(string id, bool allow)
        {
        }

        public void RepublishSpectators(C3SpectatorsRule mode, string? password, bool hasPassword,
            C3SpectatorDelayRule delay)
        {
        }

        public void KickWatcher(C3MatchWatcher watcher)
        {
        }

        public void KickSpectatorSeat(int player)
        {
        }

        public void Update() => matchAnnouncer?.Update();

        public void Dispose() => EndAnnouncement();
    }
}
