// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Lobby;
using C3Net;
using C3Runtime;
using C3UI.Screens.Lobby;
using C3World;

namespace C3Presentation
{
    // A session's rooms: the networks that list them
    // and connect this player to them, the LAN's and with online play the
    // coordinator's, and its match's room, from Start to the main menu, with
    // the requests to watch that room brings its host.
    public sealed class C3SessionRooms : IDisposable
    {
        private const int MaxSpectatorRequests = 16;

        private readonly C3MatchRuntime match;
        private readonly IC3RoomConnector[] networks;
        // Request id to nickname, oldest first.
        private readonly Dictionary<string, string> spectatorRequests = new();
        private IC3Room? matchRoom;

        // online: online play's network; null in a build without it.
        internal C3SessionRooms(C3MatchRuntime match, IC3RoomConnector? online)
        {
            this.match = match;
            var lan = new C3LanRooms();
            networks = online != null ? new IC3RoomConnector[] { lan, online } : new IC3RoomConnector[] { lan };
        }

        // Every network this build has, the LAN's first.
        internal IReadOnlyList<IC3RoomConnector> Networks => networks;

        // The network that lists its rooms in the multiplayer screen's mode.
        internal IC3RoomConnector In(C3MultiplayerMode mode) => networks.First(network => network.Mode == mode);

        // Game links open rooms of one of its networks.
        internal bool OpensLinks => networks.Any(network => network.OpensLinks);

        // The match's room, from Start to the main menu.
        internal IC3Room? MatchRoom => matchRoom;

        // The requests to watch still waiting for the host's answer, by id,
        // oldest first.
        internal IReadOnlyDictionary<string, string> SpectatorRequests => spectatorRequests;

        // Whether the HUD's request lines show the requests.
        internal bool SpectatorRequestsShown { get; set; } = true;

        // A request came or was withdrawn.
        internal event Action? SpectatorRequestsChanged;

        // What this player is doing, on every network that shows it.
        internal void SetStatus(string status)
        {
            foreach (IC3RoomConnector network in networks) network.SetStatus(status);
        }

        internal void Update()
        {
            foreach (IC3RoomConnector network in networks) network.Update();
            matchRoom?.Update();
        }

        // joiner: the room is a joiner's (IC3Room.TakeForMatch).
        internal void TakeMatchRoom(IC3Room? room, bool joiner, Action<NetworkConnectEndpoint> serverMoved,
            Action serverStopped)
        {
            // A start tried again keeps the room it took.
            if (room != null && room == matchRoom) return;
            ClearSpectatorRequests();
            matchRoom?.Dispose();
            matchRoom = room;
            if (room == null) return;
            room.SpectatorRequested += (id, nickname) =>
            {
                if (matchRoom == room) AddSpectatorRequest(id, nickname);
            };
            room.SpectatorRequestCancelled += CancelSpectatorRequest;
            room.TakeForMatch(joiner, serverMoved, serverStopped);
        }

        internal void ReleaseMatchRoom()
        {
            matchRoom?.Dispose();
            matchRoom = null;
        }

        // Back at the main menu the player is in no room and on no network.
        internal void Release()
        {
            Dispose();
            match.Signals.Clear();
        }

        internal void ClearSpectatorRequests()
        {
            spectatorRequests.Clear();
            SpectatorRequestsShown = false;
        }

        // The host's answer, which its room passes on; false when no such
        // request waits.
        internal bool DecideSpectatorRequest(string id, bool allow, out string nickname)
        {
            if (matchRoom == null || !spectatorRequests.Remove(id, out string? asked))
            {
                nickname = string.Empty;
                return false;
            }
            SpectatorRequestsShown = false;
            matchRoom.DecideSpectator(id, allow);
            nickname = asked;
            return true;
        }

        public void Dispose()
        {
            matchRoom?.EndAnnouncement();
            ReleaseMatchRoom();
            foreach (IC3RoomConnector network in networks) network.Dispose();
        }

        private void AddSpectatorRequest(string requestId, string nickname)
        {
            if (spectatorRequests.ContainsKey(requestId)) return;
            while (spectatorRequests.Count >= MaxSpectatorRequests)
            {
                string oldest = spectatorRequests.Keys.First();
                spectatorRequests.Remove(oldest);
            }
            spectatorRequests[requestId] = nickname;
            SpectatorRequestsShown = false;
            SpectatorRequestsChanged?.Invoke();
        }

        private void CancelSpectatorRequest(string requestId)
        {
            if (!spectatorRequests.Remove(requestId)) return;
            SpectatorRequestsShown = false;
            SpectatorRequestsChanged?.Invoke();
        }
    }
}
