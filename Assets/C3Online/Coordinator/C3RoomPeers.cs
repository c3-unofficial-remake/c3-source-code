// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using C3Net;
using Debug = UnityEngine.Debug;

namespace C3Lobby
{
    // The warm peer-to-peer link of a central room: every member keeps a
    // GameNetworkingSockets connection to the host over IP or ICE, signaled through
    // the room. It carries no lobby traffic; it proves the host is reachable
    // early, measures the real ping and carries the room's saves on a lane of
    // their own (C3SaveLane), so no save passes the coordinator. It also
    // carries its session's ICE signals (C3PeerSignals) through the room, and
    // once a match starts the
    // signals between the players and the host's match server. Create it
    // before joining the room: the room needs Identity. The owner calls Update
    // after the room's. A match server that took its room over (OfMatchServer)
    // has no link of its own: it only carries its match's signals.
    public sealed class C3RoomPeers : IDisposable, IC3SavePeers, IC3MatchServerPeers
    {
        // A signal frame's first byte: whom on the receiving side it is for.
        private const byte ForPlayer = 0;
        private const byte ForMatchServer = 1;

        private C3GnsLink? link;
        private readonly List<C3LinkEvent> events = new();
        private readonly List<C3LinkMessage> messages = new();
        // Connected peers by connection, with the member each one is.
        private readonly Dictionary<uint, string> peers = new();
        private C3CentralRoom? room;
        private bool listening;
        // A member's connection to the host it connected to.
        private uint hostConnection;
        private string connectedHost = string.Empty;
        // The host's match server (a child process), once the match starts.
        private C3ServerProcess? matchServer;
        private readonly NetworkConnectEndpoint? direct;
        private readonly C3PeerSignals signals;

        // signals: its session's (C3MatchRuntime.Signals), which its match's
        // links signal through too.
        public C3RoomPeers(C3PeerSignals signals, NetworkConnectEndpoint? direct = null)
        {
            this.signals = signals;
            this.direct = direct;
            link = C3SaveLane.CreateLink(signals);
        }

        private C3RoomPeers(C3PeerSignals signals, C3GnsLink? link)
        {
            this.signals = signals;
            this.link = link;
        }

        // A match server's process, whose match link accepts the players.
        public static C3RoomPeers OfMatchServer(C3PeerSignals signals) => new(signals, (C3GnsLink?)null);

        // An external spectator's process, whose spectator stream link
        // connects to the match server. It carries signals as
        // OfMatchServer's does, and holds GameNetworkingSockets up from the
        // join on, so the identity its room knows is the one the stream
        // link opens with later.
        public static C3RoomPeers OfSpectator(C3PeerSignals signals) =>
            new(signals, (C3GnsLink?)null) { held = new C3GnsLink(new[] { 0 }, new ushort[] { 1 }) };

        private C3GnsLink? held;

        // This process's ICE identity and optional fixed endpoint, carried by the room's join request.
        public string Identity => new C3PeerEndpoint(C3GnsLink.ProcessIdentity, direct).ToString();

        // A member reports why it could not reach the host; the host reports
        // nothing (a member that cannot reach it says so itself).
        public event Action<string>? Unreachable;

        // A save-lane message from a connected member.
        public event Action<string, byte[]>? SaveReceived;

        // A save-lane message to a connected member (the host, for a member);
        // false while it is not connected or its link takes no more now.
        public bool SendSave(string member, byte[] data, int length)
        {
            if (link == null) return false;
            foreach (KeyValuePair<uint, string> peer in peers)
                if (peer.Value == member) return link.Send(peer.Key, C3SaveLane.Lane, true, data, length);
            return false;
        }

        public bool TryGetSaveStats(string member, out C3LinkStats stats)
        {
            stats = default;
            return link != null && ConnectionOf(member) is { } connection && link.TryGetStats(connection, out stats);
        }

        public bool SetSaveRate(string member, int minBytesPerSecond, int maxBytesPerSecond) =>
            link != null && ConnectionOf(member) is { } connection &&
            link.SetSendRate(connection, minBytesPerSecond, maxBytesPerSecond);

        private uint? ConnectionOf(string member)
        {
            foreach (KeyValuePair<uint, string> peer in peers)
                if (peer.Value == member) return peer.Key;
            return null;
        }

        public void Attach(C3CentralRoom joined)
        {
            room = joined;
            room.SignalReceived += OnSignal;
            // Before Update starts any connection: joined and the first
            // connection come in the same frame at the earliest.
            room.JoinedRoom += () => UseIceServers(room.IceServers);
        }

        // The coordinator's ICE servers in GameNetworkingSockets' form. Its ICE
        // client speaks UDP only, so TLS and TCP TURN entries are dropped.
        private static void UseIceServers(IReadOnlyList<C3CentralIceServer> servers)
        {
            List<string> stun = new();
            List<string> turn = new();
            List<string> users = new();
            List<string> passwords = new();
            foreach (C3CentralIceServer server in servers)
            {
                foreach (string url in server.urls)
                {
                    if (url.StartsWith("stun:", StringComparison.OrdinalIgnoreCase))
                    {
                        stun.Add(url);
                        continue;
                    }

                    int query = url.IndexOf('?');
                    bool udp = query < 0 || url.IndexOf("transport=udp", query, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (url.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) && udp)
                    {
                        turn.Add(query < 0 ? url : url.Substring(0, query));
                        users.Add(server.username);
                        passwords.Add(server.credential);
                    }
                }
            }

            C3GnsLink.SetIceServers(
                string.Join(",", stun), string.Join(",", turn), string.Join(",", users), string.Join(",", passwords));
            Debug.Log($"Central room: ICE servers {string.Join(", ", stun)}{(turn.Count > 0 ? $", TURN {string.Join(", ", turn)}" : string.Empty)}.");
        }

        // A hosted room's server, whose match runs in this process: the
        // match's link takes the peers from now on (one link of a process
        // listens), and this one only carries signals, as OfMatchServer's
        // does. The caller keeps another link open across the hand-over, so
        // the process keeps the identity its room knows.
        internal void HandToMatchServer()
        {
            link?.Dispose();
            link = null;
            peers.Clear();
            hostConnection = 0;
        }

        // The host: its match server takes the players' signals from now on.
        void IC3MatchServerPeers.AttachMatchServer(C3ServerProcess server)
        {
            matchServer = server;
            server.SendIceServers();
        }

        // The peers this process is connected to, by member.
        public IEnumerable<string> ConnectedMembers => peers.Values;

        // The round trip to a connected member, from GameNetworkingSockets'
        // own pings.
        public bool TryGetPing(string member, out int milliseconds, out string route)
        {
            foreach (KeyValuePair<uint, string> peer in peers)
            {
                if (link != null && peer.Value == member && link.TryGetStats(peer.Key, out C3LinkStats stats))
                {
                    link.TryGetRoute(peer.Key, out _, out route);
                    milliseconds = stats.PingMilliseconds;
                    return true;
                }
            }

            milliseconds = 0;
            route = string.Empty;
            return false;
        }

        public void Update()
        {
            if (room is not { Joined: true })
            {
                return;
            }

            if (link == null)
            {
                CarrySignals();
                return;
            }

            if (room.IsHost && !listening)
            {
                if (direct is { } endpoint) link.Listen(new NetworkListenEndpoint("0.0.0.0", endpoint.Port));
                link.ListenPeers();
                listening = true;
            }

            // A member connects to the host, again when the host changed.
            if (!room.IsHost && connectedHost != room.Host && room.Member(room.Host) is { } host)
            {
                if (hostConnection != 0)
                {
                    link.Close(hostConnection, false);
                    peers.Remove(hostConnection);
                }

                connectedHost = room.Host;
                hostConnection = link.ConnectPeer(host.p2p);
            }

            // A member that left the room is gone, whether or not its close
            // reached here.
            foreach (KeyValuePair<uint, string> peer in new List<KeyValuePair<uint, string>>(peers))
            {
                if (room.Member(peer.Value) == null)
                {
                    peers.Remove(peer.Key);
                    link.Close(peer.Key, false);
                }
            }

            events.Clear();
            link.Poll(events);
            CarrySignals();
            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind == C3LinkEventKind.Connected)
                {
                    link.TryGetRoute(linkEvent.Connection, out string identity, out string route);
                    C3CentralMember? remote = MemberOf(identity);
                    if (direct != null && remote == null)
                    {
                        link.Close(linkEvent.Connection, false);
                        continue;
                    }
                    string member = remote?.member ?? identity;
                    peers[linkEvent.Connection] = member;
                    Debug.Log($"Central room: peer-to-peer with {member} via {route}.");
                    continue;
                }

                peers.Remove(linkEvent.Connection);
                link.Close(linkEvent.Connection, false);
                if (linkEvent.Connection == hostConnection)
                {
                    // ICE failed or the host went away: the failure rate to
                    // watch before adding TURN.
                    Debug.LogWarning($"Central room: cannot reach the host: {linkEvent.Reason}");
                    hostConnection = 0;
                    Unreachable?.Invoke(linkEvent.Reason);
                }
            }

            messages.Clear();
            link.Receive(messages);
            foreach (C3LinkMessage message in messages)
            {
                if (message.Lane == C3SaveLane.Lane && peers.TryGetValue(message.Connection, out string? member))
                    SaveReceived?.Invoke(member, link.Bytes(message).ToArray());
            }
        }

        public void Dispose()
        {
            link?.Dispose();
            held?.Dispose();
        }

        // A member's signal is for this process; a peer that is no member is
        // the host's match server, reached through the host.
        private void CarrySignals()
        {
            while (signals.TryTake(out string peer, out byte[] signal))
            {
                if (MemberOf(peer) is { } member) room!.SendSignal(member.member, Frame(ForPlayer, signal));
                else if (!room!.IsHost) room.SendSignal(room.Host, Frame(ForMatchServer, signal));
            }

            while (matchServer != null && matchServer.TryTakeSignal(out string peer, out byte[] signal))
            {
                if (MemberOf(peer) is { } member) room!.SendSignal(member.member, Frame(ForPlayer, signal));
            }
        }

        private void OnSignal(string from, byte[] frame)
        {
            if (frame.Length < 2) return;
            byte[] signal = frame.AsSpan(1).ToArray();
            if (frame[0] == ForPlayer || link == null) signals.Deliver(signal);
            else if (frame[0] == ForMatchServer) matchServer?.SendSignal(signal);
        }

        private static byte[] Frame(byte target, byte[] signal)
        {
            byte[] frame = new byte[signal.Length + 1];
            frame[0] = target;
            signal.CopyTo(frame, 1);
            return frame;
        }

        private C3CentralMember? MemberOf(string identity) => room?.MemberOfPeer(identity);
    }
}
