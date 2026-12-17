// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using C3World;

namespace C3Lobby
{
    // A room heard on the LAN: where its lobby listens and what it announced.
    public readonly struct C3LobbyRoom
    {
        public C3LobbyRoom(string address, C3LobbyAnnounce announce, int? ping = null)
        {
            Address = address;
            Announce = announce;
            Ping = ping;
        }

        public string Address { get; }
        public ushort Port => Announce.LobbyPort;
        public C3LobbyAnnounce Announce { get; }
        public string Key => $"{Address}:{Port}";

        // The last round trip to the announcing host in milliseconds, once measured.
        public int? Ping { get; }
    }

    // Lists the rooms announced on the LAN in the last three seconds. It binds
    // the discovery port with address reuse, so several clients on one
    // machine can browse, and pings each room's announcer from a socket of its
    // own: a reused port could not route the echo back to this browser. The
    // owner calls Update every frame.
    public sealed class C3LobbyBrowser : IDisposable
    {
        private static readonly long Expiry = 3 * Stopwatch.Frequency;
        // An announcement can arrive on several interfaces at once.
        private static readonly long PingInterval = Stopwatch.Frequency / 2;

        private readonly Socket socket;
        private readonly Socket pings;
        // Receive the whole IPv4 datagram so the lobby header can reject oversized packets.
        private readonly byte[] buffer = new byte[ushort.MaxValue];
        private readonly Dictionary<string, Heard> rooms = new();
        private readonly List<string> expired = new();

        public C3LobbyBrowser(ushort port = C3LobbyAnnouncer.DiscoveryPort)
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                EnableBroadcast = true,
                Blocking = false
            };
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.Bind(new IPEndPoint(IPAddress.Any, port));
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                throw new InvalidOperationException($"The room browser could not listen on UDP {port}.", exception);
            }

            pings = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            pings.Bind(new IPEndPoint(IPAddress.Any, 0));
        }

        public ushort Port => (ushort)((IPEndPoint)socket.LocalEndPoint!).Port;

        public IReadOnlyCollection<C3LobbyRoom> Rooms
        {
            get
            {
                List<C3LobbyRoom> list = new();
                foreach (Heard heard in rooms.Values)
                    list.Add(new C3LobbyRoom(heard.Room.Address, heard.Room.Announce, heard.Ping));
                list.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
                return list;
            }
        }

        // Raised when a room appears, changes, disappears or its ping changes.
        public event Action? RoomsChanged;

        public void Update()
        {
            EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
            while (socket.Available > 0)
            {
                int length;
                try
                {
                    length = socket.ReceiveFrom(buffer, ref sender);
                }
                catch (SocketException)
                {
                    break;
                }

                OnAnnounce((IPEndPoint)sender, length);
            }

            ReceivePongs();
            long now = Stopwatch.GetTimestamp();
            expired.Clear();
            foreach (KeyValuePair<string, Heard> entry in rooms)
                if (now - entry.Value.HeardAt > Expiry) expired.Add(entry.Key);
            foreach (string key in expired) rooms.Remove(key);
            if (expired.Count != 0) RoomsChanged?.Invoke();
        }

        public void Dispose()
        {
            socket.Dispose();
            pings.Dispose();
        }

        private void OnAnnounce(IPEndPoint sender, int length)
        {
            try
            {
                if (C3LobbyProtocol.ReadHeader(buffer.AsSpan(0, length), out C3WireReader payload) !=
                    C3LobbyPacketKind.Announce) return;
                C3LobbyAnnounce announce = C3LobbyAnnounceCodec.Unmarshal(ref payload);
                IPAddress address = sender.Address.IsIPv4MappedToIPv6 ? sender.Address.MapToIPv4() : sender.Address;
                C3LobbyRoom room = new(address.ToString(), announce);
                long now = Stopwatch.GetTimestamp();
                // The same room heard through another of the host's
                // interfaces, or over loopback, keeps its first address.
                foreach (KeyValuePair<string, Heard> entry in rooms)
                {
                    if (entry.Key == room.Key || entry.Value.Room.Port != room.Port ||
                        !Same(entry.Value.Room.Announce, announce)) continue;
                    entry.Value.HeardAt = now;
                    return;
                }

                bool changed = !rooms.TryGetValue(room.Key, out Heard? known) || !Same(known.Room.Announce, announce);
                if (known == null) rooms[room.Key] = known = new Heard(new IPEndPoint(address, sender.Port));
                known.Room = room;
                known.HeardAt = now;
                if (changed) RoomsChanged?.Invoke();
                if (now - known.PingedAt < PingInterval) return;
                known.PingedAt = now;
                pings.SendTo(C3LobbyDiscoveryPingCodec.Packet(C3LobbyPacketKind.DiscoveryPing,
                    new C3LobbyDiscoveryPing(now)), known.Announcer);
            }
            catch (C3WireFormatException)
            {
                // Not a room announcement; the port is shared.
            }
            catch (SocketException)
            {
                // The ping did not go out; the next announcement pings again.
            }
        }

        private void ReceivePongs()
        {
            EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
            while (pings.Available > 0)
            {
                int length;
                try
                {
                    length = pings.ReceiveFrom(buffer, ref sender);
                }
                catch (SocketException)
                {
                    break;
                }

                try
                {
                    if (C3LobbyProtocol.ReadHeader(buffer.AsSpan(0, length), out C3WireReader payload) !=
                        C3LobbyPacketKind.DiscoveryPong) continue;
                    long sent = C3LobbyDiscoveryPingCodec.Unmarshal(ref payload).Sent;
                    long now = Stopwatch.GetTimestamp();
                    if (sent > now) continue;
                    int ping = (int)Math.Min(int.MaxValue, (now - sent) * 1000 / Stopwatch.Frequency);
                    foreach (Heard heard in rooms.Values)
                    {
                        if (!heard.Announcer.Equals(sender) || heard.Ping == ping) continue;
                        heard.Ping = ping;
                        RoomsChanged?.Invoke();
                    }
                }
                catch (C3WireFormatException)
                {
                    // Not a pong.
                }
            }
        }

        private static bool Same(C3LobbyAnnounce left, C3LobbyAnnounce right) =>
            left.Summary.Equals(right.Summary) && left.Protocol == right.Protocol &&
            left.Started == right.Started && left.Version == right.Version;

        // A listed room and the announcer socket its pings go to.
        private sealed class Heard
        {
            public Heard(IPEndPoint announcer) => Announcer = announcer;

            public IPEndPoint Announcer { get; }
            public C3LobbyRoom Room { get; set; }
            public long HeardAt { get; set; }
            public long PingedAt { get; set; } = long.MinValue / 2;
            public int? Ping { get; set; }
        }
    }
}
