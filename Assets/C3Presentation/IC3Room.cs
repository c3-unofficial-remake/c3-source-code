// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Net;
using C3Runtime;
using C3UI.Screens.Lobby;
using C3World;

namespace C3Presentation
{
    // How the coordinator put this player out of a room.
    internal enum C3RoomRemoval
    {
        None,
        Kicked,
        // Another connection of this player took its place.
        Replaced
    }

    // One network's rooms: the LAN's, and with online
    // play the coordinator's (C3Process.ComposeOnline). It lists them on the
    // multiplayer screen and connects this player to them; a session holds
    // every one its build has (C3SessionRooms).
    internal interface IC3RoomConnector : IDisposable
    {
        // The multiplayer screen's mode that lists its rooms.
        C3MultiplayerMode Mode { get; }

        // Game links open its rooms.
        bool OpensLinks { get; }

        // This player's name in its rooms; null: the Settings player name.
        string? Nickname { get; }

        // It takes this player into its rooms now.
        bool Ready { get; }

        // Ready again after the network dropped: a room entered again after
        // it dropped waits a while for it. Throws
        // C3RoomRefusedException when the network refuses this player,
        // and InvalidOperationException when the player cannot reach it.
        Task ReadyAsync(CancellationToken cancellationToken);

        // The multiplayer screen's listing of its rooms, for one menu.
        IC3RoomDirectory Directory(C3MultiplayerMenu menu);

        // A new room this player hosts under password, or a listed one (its
        // key) it joins; kept while its lobby lasts. Throws
        // C3RoomRefusedException when the network refuses it.
        Task<IC3Room> HostAsync(string password, CancellationToken cancellationToken);
        Task<IC3Room> JoinAsync(string key, string password, CancellationToken cancellationToken);

        // A listed started room's match to watch: the room kept meanwhile,
        // null for none, the match server's endpoint and the password the
        // stream joins with. Throws C3RoomRefusedException when the
        // network refuses it.
        Task<(IC3Room? Room, NetworkConnectEndpoint Server, string Password)> WatchAsync(C3MultiplayerRoom listed,
            string password, CancellationToken cancellationToken);

        // The remembered match's room is one of its rooms.
        bool Reaches(C3RememberedMatch match);

        // The remembered match's room, which its rejoin goes through; null
        // with why when the match is gone for good (ended: its room lists no
        // match).
        Task<(IC3Room? Room, string? Gone, bool Ended)> EnterMatchRoomAsync(C3RememberedMatch remembered,
            C3PeerSignals signals, CancellationToken cancellationToken);

        // What this player is doing, for those its network shows it to: idle,
        // lobby or game.
        void SetStatus(string status);

        void Update();
    }

    // The multiplayer screen's listing of one network's rooms while its
    // menu is up (IC3RoomConnector.Directory).
    internal interface IC3RoomDirectory
    {
        // The screen turned to its mode.
        void Show();

        // Out of its mode, or before showing it again: nothing listed, nothing listened to.
        void Hide();

        // The player turned to another mode: a link waits no longer.
        void ForgetLink();

        // A link's room opens once the list holds it.
        void OpenLink(C3GameLink link);

        void Update();
    }

    internal interface IC3RoomBlocks
    {
        void BindBlocks(C3LobbyRoomScreen screen, C3LobbyHost? host = null);
    }

    // A room this player is in, from a network
    // (IC3RoomConnector): a lobby's room, then its match's, which keeps the
    // player reachable for the match's signals and lists the match. The
    // owner calls Update every frame.
    internal interface IC3Room : IDisposable
    {
        // The coordinator room's key, and the coordinator it is on; null for
        // a room with none.
        string? Key { get; }
        Uri? Coordinator { get; }

        // The match server's peers over the room; null for a direct one.
        IC3MatchServerPeers? Peers { get; }

        // Its host may hand it to another member, or leave it to one: the
        // lobby goes on without its host (C3LobbyHost.Leave).
        bool HandsHost { get; }

        // The socket is gone; Removal says whether the coordinator put this
        // player out.
        bool IsClosed { get; }
        C3RoomRemoval Removal { get; }

        // The room waits for its host's lost socket.
        bool HostAway { get; }

        // A hosted room's: its server hosts it.
        bool Hosted { get; }

        // Where the room's match is recorded; null for nowhere.
        IC3MatchReportTarget? MatchReports { get; }

        // Keeping the room gave up: why.
        event Action<string>? KeepFailed;

        // The coordinator refused a hand-over: its error code.
        event Action<string>? HandOverRefused;

        // HostAway changed.
        event Action? StatusChanged;

        // In the room, also again after the socket dropped.
        event Action? JoinedRoom;

        // The socket is gone, and why.
        event Action<string>? Closed;

        // The room's host says its match server stopped, or where it runs now.
        event Action? ServerStopped;
        event Action<NetworkConnectEndpoint>? ServerMoved;

        // A request to watch the match came (its id and nickname), or was withdrawn.
        event Action<string, string>? SpectatorRequested;
        event Action<string>? SpectatorRequestCancelled;

        // The lobby on the room: hosted by this player, or joined.
        C3LobbyHost HostLobby(C3LobbyState state);
        C3LobbyClient JoinLobby(string name, string password, C3GameInstallation install,
            IReadOnlyList<C3BotType> offeredBots);

        // A promoted host keeps the lobby's password on the room.
        void KeepPassword(string password);

        // Lists the room, or updates it.
        void Publish(C3LobbySummary summary, bool started);

        // This player shows in the room's lobby.
        void InLobby();

        // The started match took the room. joiner: the room is a joiner's,
        // kept joined so the player stays reachable for its match's signals;
        // its host says where the match server moved, or that it stopped.
        void TakeForMatch(bool joiner, Action<NetworkConnectEndpoint> serverMoved, Action serverStopped);

        // The host's match server is up at address and port: the room lists
        // it, and hands itself to the server, which plays on when the host
        // leaves.
        void Started(C3LobbySummary summary, string address, ushort port, C3LobbyHost lobby, C3LobbyStart start,
            C3HostLaunch launch, CancellationToken lifetime);

        // The host's match resumed on a new server: the room lists it there,
        // and its members learn where it runs.
        void Resumed(C3LobbySummary summary, string address, ushort port, C3LobbyStart start, C3HostLaunch launch,
            CancellationToken cancellationToken);

        // The listing of the host's running match ends.
        void EndAnnouncement();

        // Over, results or not: the room is no longer joined again.
        void StopKeeping(string reason);

        // Members of the host's room learn its match server is gone.
        void TellServerStopped();

        // The host's answer to a request to watch.
        void DecideSpectator(string id, bool allow);

        // The started room lists who may watch as the match server now lets
        // them. password: null keeps the one the match has.
        void RepublishSpectators(C3SpectatorsRule mode, string? password, bool hasPassword, C3SpectatorDelayRule delay);

        // The room bars a kicked watcher from coming straight back.
        void KickWatcher(C3MatchWatcher watcher);

        // The room bars a kicked spectator seat.
        void KickSpectatorSeat(int player);

        void Update();
    }

    // A network refused a room (its error code; the coordinator's: no_room,
    // auth_required, rejected, unavailable, player_room_limit) or closed its
    // socket (the close reason); or the coordinator refused this player's
    // presence.
    internal sealed class C3RoomRefusedException : Exception
    {
        public C3RoomRefusedException(string code, string? message = null, Exception? inner = null)
            // Shown by code where a player reads it (C3RoomText.Refusal); the message is for logs and servers.
            : base(code == "no_room" ? "The room is gone." : message ?? code, inner)
        {
            Code = code;
        }

        public string Code { get; }
    }
}
