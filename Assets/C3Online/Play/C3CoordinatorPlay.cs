// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Net;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // A session's online play: its coordinator presence, from the first
    // online screen to the main menu, and the coordinator's rooms it lists
    // and enters through it.
    internal sealed class C3CoordinatorPlay : IC3RoomConnector
    {
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly C3MatchRuntime match;
        private C3OnlinePresence? presence;

        // welcomed: a presence of the caller's own in place of the menu's.
        public C3CoordinatorPlay(C3Process process, C3UiText text, C3MatchRuntime match,
            Func<CancellationToken, Task<C3CentralClient>>? welcomed = null)
        {
            this.process = process;
            this.text = text;
            this.match = match;
            this.welcomed = welcomed;
        }

        private readonly Func<CancellationToken, Task<C3CentralClient>>? welcomed;

        public C3MultiplayerMode Mode => C3MultiplayerMode.Online;
        public bool OpensLinks => true;

        // The text its rooms tell their refusals in.
        internal C3UiText Text => text;

        // The coordinator connection, while the player is online.
        internal C3OnlinePresence? Presence => presence;

        public string? Nickname => presence?.Nickname;

        // The menu's presence. One that failed for good is replaced, so going
        // online again tries again.
        internal C3OnlinePresence GoOnline()
        {
            if (presence is { Failure: not null })
            {
                presence.Dispose();
                presence = null;
            }

            return presence ??= new C3OnlinePresence(process, text);
        }

        public IC3RoomDirectory Directory(C3MultiplayerMenu menu) =>
            new C3OnlineBrowser(process, text, menu, GoOnline);

        // A lobby's room rejoins on its own, with presence when it is up, else
        // the session it joined with: presence may be reconnecting too.
        private Func<CancellationToken, Task<C3CentralClient>> RoomPresence()
        {
            C3CentralClient joined = presence!.Client!;
            return _ => Task.FromResult(presence?.Client is { Welcomed: true } now ? now : joined);
        }

        // A lobby's room joins again when it drops, for a while.
        private C3OnlineRoom KeepInLobby(C3OnlineRoom room)
        {
            room.Through(this);
            room.KeepJoined(RoomPresence(), text, C3OnlineRoom.LobbyGrace);
            return room;
        }

        // The menu's presence once the coordinator welcomed it.
        internal async Task<C3CentralClient> WelcomedAsync(CancellationToken cancellationToken)
        {
            if (welcomed != null) return await welcomed(cancellationToken);
            C3OnlinePresence online = GoOnline();
            while (online.Client is not { Welcomed: true })
            {
                if (online.Failure is { } failure)
                {
                    // A refusal carries its code: the rejoin paper says why.
                    if (online.Refusal is { } refusal) throw new C3RoomRefusedException(refusal, failure);
                    throw new InvalidOperationException(failure);
                }
                await Awaitable.NextFrameAsync(cancellationToken);
            }

            return online.Client;
        }

        // The presence once the coordinator welcomed it, else null.
        private C3CentralClient? WelcomedClient => presence?.Client is { Welcomed: true } welcomed ? welcomed : null;

        public bool Ready => WelcomedClient != null;

        public async Task ReadyAsync(CancellationToken cancellationToken)
        {
            using CancellationTokenSource waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waiting.CancelAfter(TimeSpan.FromSeconds(20));
            await WelcomedAsync(waiting.Token);
        }

        public async Task<IC3Room> HostAsync(string password, CancellationToken cancellationToken)
        {
            C3CentralClient welcomed = WelcomedClient ?? throw new InvalidOperationException("Not online.");
            return KeepInLobby(await C3OnlineRoom.JoinAsync(welcomed, C3CentralProtocol.NewRoomName(), create: true,
                new C3RoomPeers(match.Signals), cancellationToken,
                passwordHash: C3CentralProtocol.HashRoomPassword(password)));
        }

        public async Task<IC3Room> JoinAsync(string key, string password, CancellationToken cancellationToken)
        {
            C3CentralClient welcomed = WelcomedClient ?? throw new InvalidOperationException("Not online.");
            return KeepInLobby(await C3OnlineRoom.JoinAsync(welcomed, key, create: false, new C3RoomPeers(match.Signals),
                cancellationToken, password: password));
        }

        // In AskHost mode, the room socket itself waits without membership,
        // ICE, or signalling until the host approves (joined + ICE),
        // denies/expires (error + close), or the player cancels (socket close).
        // The stream reaches the match server's peer address the room lists,
        // with a password only where the room asks for one.
        public async Task<(IC3Room? Room, NetworkConnectEndpoint Server, string Password)> WatchAsync(
            C3MultiplayerRoom listed, string password, CancellationToken cancellationToken)
        {
            C3CentralClient welcomed = WelcomedClient ?? throw new InvalidOperationException("Not online.");
            string joinPassword = listed.Spectators == C3SpectatorsRule.Password ? password : string.Empty;
            C3OnlineRoom room = await C3OnlineRoom.JoinAsync(welcomed, listed.Key, create: false,
                C3RoomPeers.OfSpectator(match.Signals), cancellationToken, signallingOnly: true, spectator: true,
                password: joinPassword);
            return (room.Through(this), C3UIHost.OnlineWatchEndpoint(listed), joinPassword);
        }

        public bool Reaches(C3RememberedMatch remembered) => remembered.IsOnline;

        public async Task<(IC3Room? Room, string? Gone, bool Ended)> EnterMatchRoomAsync(
            C3RememberedMatch remembered, C3PeerSignals signals, CancellationToken cancellationToken)
        {
            C3CentralClient client = await WelcomedAsync(cancellationToken);
            if (client.Server.ToString() != remembered.Coordinator)
                return (null, $"the match was played on {remembered.Coordinator}", false);

            C3OnlineRoom joined = await C3OnlineRoom.JoinAsync(client, remembered.Room, create: false,
                new C3RoomPeers(signals), cancellationToken, signallingOnly: true);
            // A hosted room whose match ended lists itself as open again.
            if (!cancellationToken.IsCancellationRequested &&
                client.Rooms.TryGetValue(remembered.Room, out C3CentralListing listing) && !listing.started)
            {
                joined.Dispose();
                return (null, "its room has no match running", true);
            }

            return (joined.Through(this), null, false);
        }

        public void SetStatus(string status) => presence?.SetStatus(status);

        public void Update() => presence?.Update();

        public void Dispose()
        {
            presence?.Dispose();
            presence = null;
        }
    }
}
