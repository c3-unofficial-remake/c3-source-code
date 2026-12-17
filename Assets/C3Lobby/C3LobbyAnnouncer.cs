// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using C3World;

namespace C3Lobby
{
    // Broadcasts a room's Announce on the LAN discovery port every second: to
    // the limited broadcast address, to the directed broadcast of every IPv4
    // interface that is up (Windows sends the limited one on a single
    // interface) and to loopback, and echoes the browsers' pings from the same
    // socket. The owner calls Update every frame.
    public sealed class C3LobbyAnnouncer : IDisposable
    {
        // UDP port every browser listens on.
        public const ushort DiscoveryPort = 47624;
        private static readonly long Interval = Stopwatch.Frequency;

        private readonly Socket socket;
        private readonly Func<C3LobbyAnnounce> announce;
        private readonly ushort port;
        private readonly HashSet<IPAddress> targets = new();
        private readonly byte[] buffer = new byte[64];
        private long nextAnnounce;

        public C3LobbyAnnouncer(Func<C3LobbyAnnounce> announce, ushort port = DiscoveryPort)
        {
            this.announce = announce;
            this.port = port;
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                EnableBroadcast = true,
                Blocking = false
            };
            // Bound up front: a browser pings the address an announcement came from.
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        }

        public void Update()
        {
            Echo();
            long now = Stopwatch.GetTimestamp();
            if (now < nextAnnounce) return;
            nextAnnounce = now + Interval;
            byte[] packet = C3LobbyAnnounceCodec.Packet(announce());
            foreach (IPAddress target in Targets())
            {
                try
                {
                    socket.SendTo(packet, new IPEndPoint(target, port));
                }
                catch (SocketException)
                {
                    // An interface that went away; the next round skips it.
                }
            }
        }

        public void Dispose() => socket.Dispose();

        private void Echo()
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

                try
                {
                    byte[] packet = buffer.AsSpan(0, length).ToArray();
                    if (C3LobbyProtocol.ReadHeader(packet, out C3WireReader payload) !=
                        C3LobbyPacketKind.DiscoveryPing) continue;
                    C3LobbyDiscoveryPing ping = C3LobbyDiscoveryPingCodec.Unmarshal(ref payload);
                    socket.SendTo(C3LobbyDiscoveryPingCodec.Packet(C3LobbyPacketKind.DiscoveryPong, ping), sender);
                }
                catch (Exception exception) when (exception is C3WireFormatException or SocketException)
                {
                    // Not a ping, or the browser went away.
                }
            }
        }

        private HashSet<IPAddress> Targets()
        {
            targets.Clear();
            targets.Add(IPAddress.Broadcast);
            targets.Add(IPAddress.Loopback);
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null)
                        continue;
                    byte[] address = unicast.Address.GetAddressBytes();
                    byte[] mask = unicast.IPv4Mask.GetAddressBytes();
                    for (int index = 0; index < 4; index++) address[index] |= (byte)~mask[index];
                    targets.Add(new IPAddress(address));
                }
            }

            return targets;
        }
    }
}
