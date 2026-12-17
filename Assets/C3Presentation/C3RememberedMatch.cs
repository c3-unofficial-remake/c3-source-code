// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3World;
using UnityEngine;
using C3Net;

namespace C3Presentation
{
    // The last match this player joined on another machine's server, or
    // hosted on a server that plays on without it, kept in the
    // profile so a restarted game can rejoin it: how to
    // reach the server, the seat's credential, the setup the rejoin paper
    // names (none for a saved match), and when
    // the match was last seen running. The credential is a
    // secret: it is stored here and sent to that server, never logged or
    // shown. A missing, stale or unreadable entry means nothing to rejoin.
    internal sealed class C3RememberedMatch
    {
        // How long after it was last seen running a match is offered.
        public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(30);

        // setup: null for a saved match.
        public C3RememberedMatch(NetworkConnectEndpoint server, string room, string coordinator,
            C3JoinCredential credential, C3MatchSetup? setup, DateTimeOffset seen)
        {
            Server = server;
            Room = room;
            Coordinator = coordinator;
            Credential = credential;
            Setup = setup;
            Seen = seen;
        }

        // An address and port on the LAN; online, the match server's peer
        // identity, reached through Room on Coordinator.
        public NetworkConnectEndpoint Server { get; }

        // The coordinator room; empty on the LAN.
        public string Room { get; }
        public string Coordinator { get; }
        public bool IsOnline => Room.Length != 0;
        public C3JoinCredential Credential { get; }
        public C3MatchSetup? Setup { get; }
        public DateTimeOffset Seen { get; }

        // The match's world, from its server over the connection that
        // rejoins it.
        public Task<IWorldSource> OpenWorldAsync(C3Process process, string gameRoot, C3PreJoinClient connection,
            CancellationToken cancellationToken) =>
            C3LanMatchLaunch.FetchWorldAsync(process, gameRoot, connection, null, cancellationToken);

        // A joiner's match once its server is known, not yet saved; null when
        // the room ended before. room and coordinator: an online match's
        // coordinator room name and coordinator.
        public static async Task<C3RememberedMatch?> WhenServedAsync(Task<NetworkConnectEndpoint> server,
            C3LobbyStartMessage start, string? room, Uri? coordinator)
        {
            try
            {
                return new C3RememberedMatch(await server, room ?? string.Empty,
                    coordinator?.ToString() ?? string.Empty, start.Credential, start.Setup, DateTimeOffset.UtcNow);
            }
            catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
            {
                return null;
            }
        }

        // A host's own match, whose server plays on without it; null for a
        // server that ends with its host. room and coordinator: an online
        // match's.
        public static C3RememberedMatch? OfHost(C3Match match, C3JoinCredential credential, C3MatchSetup? setup,
            string? room, Uri? coordinator) =>
            match is ServerProcessMatch { RejoinServer: { } server }
                ? new C3RememberedMatch(server, room ?? string.Empty, coordinator?.ToString() ?? string.Empty,
                    credential, setup, DateTimeOffset.UtcNow)
                : null;

        public C3RememberedMatch SeenAt(DateTimeOffset seen) =>
            new(Server, Room, Coordinator, Credential, Setup, seen);

        // The same match on the server it resumed on, seen now.
        public C3RememberedMatch At(NetworkConnectEndpoint server) =>
            new(server, Room, Coordinator, Credential, Setup, DateTimeOffset.UtcNow);

        public bool IsFresh(DateTimeOffset now) => now - Seen < Freshness;

        public override string ToString() => IsOnline ? $"room {Room}" : Server.ToString();

        // Null when the profile has none or it cannot be read.
        public static C3RememberedMatch? Load(C3Profile profile)
        {
            if (profile.RememberedMatch is not { } stored) return null;
            try
            {
                return new C3RememberedMatch(
                    new NetworkConnectEndpoint(stored.Address, checked((ushort)stored.Port)),
                    stored.Room,
                    stored.Coordinator,
                    C3JoinCredential.Parse(stored.Credential),
                    stored.Setup is { Count: > 0 } setup ? C3MatchSetup.FromArguments(setup) : null,
                    DateTimeOffset.FromUnixTimeMilliseconds(stored.SeenAt));
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
            {
                // The message never quotes the credential: it states the format only.
                Debug.LogWarning($"C3 ignores an unreadable remembered match: {exception.Message}");
                return null;
            }
        }

        public void Save(C3Profile profile) => profile.RememberedMatch = new C3RememberedMatchRecord(Server.Address,
            Server.Port, Room, Coordinator, Credential.ToArgument(), Setup?.ToArguments(), Seen.ToUnixTimeMilliseconds());

        // Deletes the profile's row.
        public static void Forget(C3Profile profile) => profile.RememberedMatch = null;
    }
}
