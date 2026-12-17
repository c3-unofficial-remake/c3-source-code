// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using C3Net;

namespace C3Lobby
{
    // The lobby's network link over a game coordinator room: each other member
    // is a connection, lobby packets travel as relay frames. The same
    // C3LobbyHost and C3LobbyClient run a LAN room over GameNetworkingSockets
    // and an online room over this. The room is the owner's; this link only
    // borrows it. When the host leaves an open room the coordinator promotes
    // a member, and a host may hand the room to a member: a member's host
    // connection then leads to the new host and reports Connected again, and
    // the new host's link becomes the host's (C3LobbyClient hands it to its
    // C3LobbyHost). An old host that stays becomes a member's link (C3LobbyHost
    // hands it to a C3LobbyClient). The save lane (C3SaveLane) runs over the
    // room's peer-to-peer link instead, when the owner gives it one. A host
    // the room waits for (Reconnecting) keeps its connection: what goes to it
    // meanwhile is dropped, save chunks included, and once it is back the
    // connection reports Connected again, for a new Hello.
    internal sealed class C3CentralLobbyLink : IC3RoomLink
    {
        private readonly C3CentralRoom room;
        private readonly Dictionary<string, uint> connections = new();
        private readonly Dictionary<uint, string> members = new();
        // Connections this side closed: a member stays in the room after a kick
        // until it leaves, and must not come back as a new connection.
        private readonly HashSet<string> closed = new();
        private readonly List<C3LinkEvent> events = new();
        private readonly List<(uint Connection, int Lane, byte[] Payload)> received = new();
        private readonly IC3SavePeers? peers;
        private string host;
        private byte[] buffer = Array.Empty<byte>();
        private uint nextConnection = 1;

        public C3CentralLobbyLink(C3CentralRoom room, IC3SavePeers? peers = null)
        {
            this.room = room;
            this.peers = peers;
            if (peers != null) peers.SaveReceived += OnSave;
            host = room.Host;
            room.MembersChanged += Sync;
            room.LobbyReceived += OnLobby;
            room.HostChanged += OnHostChanged;
            room.JoinedRoom += OnJoined;
            Sync();
        }

        // Back in the room after its socket dropped: a room the coordinator
        // made again may have new member ids, the host's own included.
        private void OnJoined()
        {
            host = room.Host;
            Sync();
        }

        private bool IsHost => room.You == host;

        internal C3CentralRoom Room => room;

        // An online room's host: the joiners are the room's members; saves go
        // over the room's peer-to-peer link.
        internal static C3LobbyHost HostLobby(C3LobbyState state, int protocol, C3CentralRoom room,
            IC3SavePeers? peers = null) =>
            new(state, protocol, new C3CentralLobbyLink(room, peers));

        // A joiner of an online room; saves come over the room's peer-to-peer link.
        internal static C3LobbyClient JoinLobby(C3CentralRoom room, string name, string password, int protocol,
            C3Runtime.C3GameInstallation install, IReadOnlyList<C3BotType> offeredBots, IC3SavePeers? peers = null) =>
            new(new C3CentralLobbyLink(room, peers), name, password, protocol, install, offeredBots);

        public string You => room.You;
        string IC3RoomLink.Host => room.Host;
        public string Controller => room.Controller;
        public bool Rejoins => room.Kept && room.CloseCode is null or < 4000;

        public event Action<string>? HostChanged
        {
            add => room.HostChanged += value;
            remove => room.HostChanged -= value;
        }

        public event Action? JoinedRoom
        {
            add => room.JoinedRoom += value;
            remove => room.JoinedRoom -= value;
        }

        public event Action? Kicked
        {
            add => room.Kicked += value;
            remove => room.Kicked -= value;
        }

        public event Action<string>? Closed
        {
            add => room.Closed += value;
            remove => room.Closed -= value;
        }

        public bool HasMember(string member) => room.Member(member) != null;

        public string? MemberNamed(string nickname)
        {
            foreach (C3CentralMember member in room.Members)
                if (member.nickname == nickname) return member.member;
            return null;
        }

        public void HandOver(string member) => room.HandOver(member);

        public void Kick(string member, string? controller, Action<string?> completed) =>
            room.Kick(member, controller, completed);

        // A host accepts every member; a member connects to the host only.
        public ushort Listen(NetworkListenEndpoint endpoint) => 0;

        // A member connects to the host only (ConnectHost).
        public uint Connect(NetworkConnectEndpoint endpoint) =>
            throw new NotSupportedException("A coordinator room connects to its host only.");

        public uint ConnectHost() => ConnectionOf(host);

        // The host's connection to a member, and back.
        public bool TryGetConnection(string member, out uint connection) =>
            connections.TryGetValue(member, out connection);

        public bool TryGetMember(uint connection, out string member) =>
            members.TryGetValue(connection, out member!);

        public bool Send(uint connection, int lane, bool reliable, byte[] data, int length)
        {
            if (!members.TryGetValue(connection, out string? member)) return false;
            if (lane == C3SaveLane.Lane) return peers != null && peers.SendSave(member, data, length);
            room.SendLobby(IsHost ? member : null, data.AsSpan(0, length).ToArray());
            return true;
        }

        public void Flush(uint connection)
        {
        }

        public void Close(uint connection, bool linger)
        {
            if (!members.Remove(connection, out string? member)) return;
            connections.Remove(member);
            closed.Add(member);
        }

        public void Poll(List<C3LinkEvent> polled)
        {
            polled.AddRange(events);
            events.Clear();
        }

        public void Receive(List<C3LinkMessage> messages)
        {
            int total = 0;
            foreach ((uint _, int _, byte[] payload) in received) total += payload.Length;
            if (buffer.Length < total) buffer = new byte[total];
            int offset = 0;
            foreach ((uint connection, int lane, byte[] payload) in received)
            {
                payload.CopyTo(buffer, offset);
                messages.Add(new C3LinkMessage(connection, lane, offset, payload.Length));
                offset += payload.Length;
            }

            received.Clear();
        }

        public ReadOnlySpan<byte> Bytes(in C3LinkMessage message) => new(buffer, message.Offset, message.Length);

        // The member's peer-to-peer link (C3RoomPeers), which carries the save lane.
        public bool TryGetStats(uint connection, out C3LinkStats stats)
        {
            stats = default;
            return members.TryGetValue(connection, out string? member) && peers != null &&
                   peers.TryGetSaveStats(member, out stats);
        }

        public bool SetSendRate(uint connection, int minBytesPerSecond, int maxBytesPerSecond) =>
            members.TryGetValue(connection, out string? member) && peers != null &&
            peers.SetSaveRate(member, minBytesPerSecond, maxBytesPerSecond);

        public void Dispose()
        {
            room.MembersChanged -= Sync;
            room.LobbyReceived -= OnLobby;
            room.HostChanged -= OnHostChanged;
            room.JoinedRoom -= OnJoined;
            if (peers != null) peers.SaveReceived -= OnSave;
        }

        private uint ConnectionOf(string member)
        {
            if (connections.TryGetValue(member, out uint connection)) return connection;
            connection = nextConnection++;
            connections[member] = connection;
            members[connection] = member;
            events.Add(new C3LinkEvent(connection, C3LinkEventKind.Connected, string.Empty));
            return connection;
        }

        // Joined members become connections (the host's view), and a member
        // that left the room is a closed connection.
        private void Sync()
        {
            if (!room.Joined) return;
            closed.RemoveWhere(member => room.Member(member) == null);
            if (IsHost)
            {
                foreach (C3CentralMember member in room.Members)
                {
                    if (member.member != room.You && !member.signallingOnly && !closed.Contains(member.member)) ConnectionOf(member.member);
                }
            }

            foreach (KeyValuePair<string, uint> pair in new List<KeyValuePair<string, uint>>(connections))
            {
                if (room.Member(pair.Key) != null) continue;
                connections.Remove(pair.Key);
                members.Remove(pair.Value);
                events.Add(new C3LinkEvent(pair.Value, C3LinkEventKind.Closed, "left the room"));
            }
        }

        private void OnLobby(string from, byte[] packet)
        {
            if (!connections.TryGetValue(from, out uint connection)) return;
            received.Add((connection, 0, packet));
        }

        private void OnSave(string from, byte[] message)
        {
            if (!connections.TryGetValue(from, out uint connection)) return;
            received.Add((connection, C3SaveLane.Lane, message));
        }

        private void OnHostChanged(string newHost)
        {
            bool wasHost = IsHost;
            string old = host;
            host = newHost;
            if (wasHost)
            {
                // Handed over: the host's lobby is gone with its connections,
                // and the member's lobby connects to the new host (ConnectHost).
                connections.Clear();
                members.Clear();
                closed.Clear();
                events.Clear();
                received.Clear();
                return;
            }

            if (!connections.Remove(old, out uint connection)) return;
            members.Remove(connection);
            if (IsHost)
            {
                Sync();
                return;
            }

            // The connection number is reused. A queued state from the old host
            // must not be delivered as the new host's first state.
            received.RemoveAll(message => message.Connection == connection);
            connections[newHost] = connection;
            members[connection] = newHost;
            events.Add(new C3LinkEvent(connection, C3LinkEventKind.Connected, string.Empty));
        }
    }
}
