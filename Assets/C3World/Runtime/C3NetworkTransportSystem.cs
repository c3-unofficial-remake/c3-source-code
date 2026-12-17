// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using Unity.Collections;
using Unity.Entities;
using Unity.Profiling;
using UnityEngine;
using C3Net;

namespace C3World
{
    internal enum C3InProcessPacketAction : byte
    {
        Deliver,
        Drop,
        Delay
    }

    internal readonly struct C3InProcessPacket
    {
        public C3InProcessPacket(
            C3NetworkPacketKind kind,
            C3NetworkDelivery delivery,
            byte channel,
            bool isServerToClient,
            int peerId,
            byte[] payload,
            uint shared)
        {
            Shared = shared;
            Kind = kind;
            Delivery = delivery;
            Channel = channel;
            IsServerToClient = isServerToClient;
            PeerId = peerId;
            Payload = payload;
        }

        public C3NetworkPacketKind Kind { get; }
        public C3NetworkDelivery Delivery { get; }
        public byte Channel { get; }
        public bool IsServerToClient { get; }
        // The client's peer on the server: the receiver of a server packet,
        // the sender of a client packet.
        public int PeerId { get; }
        public byte[] Payload { get; }
        public uint Shared { get; }
    }

    // What crossed a network link: messages, their bytes as sent, the
    // packets in them and the packets' bytes before compression. In-process
    // packets are not counted.
    internal struct C3NetworkTraffic
    {
        public long Messages;
        public long Bytes;
        public long Packets;
        public long PacketBytes;
    }

    // Takes the packets a server sends to a recording peer (C3ReplayRecorder),
    // without their header.
    internal interface IC3PacketRecorder
    {
        void Record(C3NetworkPacketKind kind, ReadOnlySpan<byte> payload);
    }

    internal sealed class C3InProcessPacketHook : IDisposable
    {
        private readonly List<Action> delayedDeliveries = new();

        public Func<C3InProcessPacket, C3InProcessPacketAction>? Decide { get; set; }
        public int DelayedCount => delayedDeliveries.Count;

        internal void Route(C3InProcessPacket packet, Action deliver)
        {
            switch (Decide?.Invoke(packet) ?? C3InProcessPacketAction.Deliver)
            {
                case C3InProcessPacketAction.Deliver:
                    deliver();
                    break;
                case C3InProcessPacketAction.Drop:
                    break;
                case C3InProcessPacketAction.Delay:
                    delayedDeliveries.Add(deliver);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        public void ReleaseDelayed()
        {
            while (delayedDeliveries.Count > 0)
            {
                Action deliver = delayedDeliveries[0];
                delayedDeliveries.RemoveAt(0);
                deliver();
            }
        }

        public void DropDelayed() => delayedDeliveries.Clear();

        public void Dispose() => DropDelayed();
    }

    [WorldSystemFilter(
        WorldSystemFilterFlags.ServerSimulation |
        WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderFirst = true)]
    public partial class C3NetworkTransportSystem :
        SystemBase,
        C3ClientTransportControl,
        IC3SendPacing,
        IC3TransferLane
    {
        // The peer ID of the server on a client, for in-process and network
        // connections alike.
        internal const int ServerPeerId = 0;
        internal const int MaximumUnjoinedPeers = 16;
        private const int MaximumRecordedPacketBytes = 8 * 1024 * 1024;
        private static readonly ProfilerMarker PollEventsMarker = new(
            "C3.Transport.PollEvents");
        private static readonly ProfilerMarker OrderOutboundMarker = new(
            "C3.Transport.OrderOutbound");
        private static readonly ProfilerMarker SendOutboundMarker = new(
            "C3.Transport.SendOutbound");
        private static readonly ProfilerMarker CompressMarker = new("C3.Transport.Compress");
        private static readonly ProfilerMarker LinkSendMarker = new("C3.Transport.LinkSend");
        private static readonly ProfilerMarker LinkReceiveMarker = new("C3.Transport.LinkReceive");
        private static readonly ProfilerMarker DecompressMarker = new("C3.Transport.Decompress");

        // One lane per C3NetworkChannels entry, by its priority (lower is
        // sent first): control and commands, then state and events, then
        // debug, then bulk content. The transfer lane (C3Transfer) comes
        // after them all: the replica bootstrap, a saved match's world or a
        // save on its way never holds the match up.
        // A pre-join connection (C3PreJoinClient) uses the same lanes.
        internal static readonly int[] LanePriorities = { 0, 1, 1, 3, 0, 2, 4 };
        internal static readonly ushort[] LaneWeights = { 1, 1, 1, 1, 1, 1, 1 };
        internal const int TransferLane = C3NetworkChannels.Count;

        private readonly Dictionary<int, uint> peerConnections = new();
        // A server's send rate and queue per network peer (C3SendPacer).
        private readonly Dictionary<int, C3SendPacer> pacers = new();
        private readonly Dictionary<uint, int> connectionPeers = new();
        private readonly Dictionary<int, Entity> connectionEntities = new();
        private readonly Stack<Entity> inboundPacketPool = new();
        private readonly List<C3LinkEvent> linkEvents = new();
        private readonly List<C3LinkMessage> linkMessages = new();
        private readonly C3NetworkBatcher batcher = new();
        private NativeList<byte> decodedPackets = new(4096, Allocator.Persistent);
        // Each peer lane's streamed packets, which its next streamed batch may
        // match (C3NetworkBatch).
        private readonly Dictionary<(int PeerId, int Lane), NativeList<byte>> receivedStreams = new();
        // Packets each peer sent since the link was last read.
        private readonly Dictionary<int, int> receivedPackets = new();
        // Polls continue during pauses and start holds.
        // Commands past it wait for the next poll, in order; a peer that
        // keeps more waiting than the caps is flooding and is disconnected.
        private const int CommandsPerPeerPerPoll = 64;
        private const int MaximumDeferredCommands = 64 * CommandsPerPeerPerPoll;
        private const long MaximumDeferredBytes = 4 * 1024 * 1024;
        private readonly Dictionary<int, int> commandCounts = new();
        private readonly Dictionary<int, Queue<(C3NetworkPacketKind Kind, byte[] Bytes, bool OutOfBand)>>
            deferredCommands = new();
        private readonly Dictionary<int, long> deferredBytes = new();
        private bool releasingDeferred;
        private enum Admission { Admit, Defer, Drop }
        // Peers whose messages this tick could not all be sent.
        private readonly HashSet<int> droppedPeers = new();
        private readonly HashSet<int> reliableSendFailures = new();
        private byte[] sendBuffer = new byte[4096];

        private EntityQuery outboundPackets;
        private IC3NetworkLink? link;
        // A client's connection to its server, set from Connect; connected
        // once the link reports it.
        private uint serverConnection;
        private bool serverConnected;
        private int nextPeerId;
        // A server accepts any number of in-process clients; a client has at
        // most one in-process server, which knows it by inProcessPeerId.
        private readonly Dictionary<int, C3NetworkTransportSystem> inProcessClients = new();
        private C3NetworkTransportSystem? inProcessServer;
        private int inProcessPeerId;

        // This client's peer on the in-process server.
        internal int InProcessPeerId => inProcessPeerId;
        private int nextInProcessPeerId;
        private C3InProcessPacketHook? inProcessPacketHook;
        // A server's recording peers have negative peer IDs and no link.
        private readonly Dictionary<int, IC3PacketRecorder> recorders = new();
        private C3NetworkOutboxSystem? recorderOutbox;
        private int nextRecorderPeerId = -1;
        // A client playing a recording: its server is the recording, and
        // what it sends goes nowhere.
        private bool playback;
        private ulong nextInboundSequence;
        private bool isServer;
        private bool shuttingDown;

        public bool IsConnected => inProcessServer != null || serverConnected || playback;
        public string? TickStatistics { get; private set; }

        internal C3NetworkTraffic SentTraffic;
        internal C3NetworkTraffic ReceivedTraffic;

        // Raised on a client when its server connection closes or fails,
        // with the reason.
        internal event Action<string>? ServerDisconnected;

        // Raised on a server when a peer connects or disconnects, with its peer ID.
        internal event Action<int>? PeerConnected;
        internal event Action<int>? PeerDisconnected;

        // Failed recordings still owe save replies after disconnecting.
        internal event Action? Polled;

        // A message on the transfer lane, raw (C3Transfer framing).
        public event C3TransferHandler? TransferReceived;

        // The handlers of each out-of-band kind, by kind (C3Packets).
        private readonly Delegate?[] handlers = new Delegate?[256];
        private readonly HashSet<C3NetworkPacketKind> unhandled = new();

        // Out-of-band packets are handled outside the simulation, as they
        // arrive. The peer ID is the sender's (the server is peer 0 on a
        // client).
        internal void Handle<T>(C3Packet<T> packet, C3PacketHandler<T> handler) =>
            handlers[(byte)packet.Kind] = Delegate.Combine(handlers[(byte)packet.Kind], handler);

        internal void Unhandle<T>(C3Packet<T> packet, C3PacketHandler<T> handler) =>
            handlers[(byte)packet.Kind] = Delegate.Remove(handlers[(byte)packet.Kind], handler);

        internal int ServerPingMilliseconds =>
            serverConnected && link!.TryGetStats(serverConnection, out C3LinkStats stats)
                ? stats.PingMilliseconds
                : 0;

        // The peers of a server, or the server (peer 0) of a client, with a
        // network connection; in-process peers have no statistics.
        internal IEnumerable<int> NetworkPeerIds => peerConnections.Keys;

        public bool Paces(int peerId) => pacers.ContainsKey(peerId);

        public bool Congested(int peerId) => pacers.TryGetValue(peerId, out C3SendPacer pacer) && pacer.Congested;

        public bool TryReserve(int peerId, int bytes) =>
            !pacers.TryGetValue(peerId, out C3SendPacer pacer) || pacer.TryReserve(bytes);

        public void Lost(int peerId, int bytes)
        {
            if (pacers.TryGetValue(peerId, out C3SendPacer pacer)) pacer.Lost(bytes);
        }

        public int PingMilliseconds(int peerId) =>
            pacers.TryGetValue(peerId, out C3SendPacer pacer) ? pacer.PingMilliseconds : 0;

        internal bool TryGetPeerStats(int peerId, out C3LinkStats stats)
        {
            stats = default;
            return link != null && peerConnections.TryGetValue(peerId, out uint connection) &&
                link.TryGetStats(connection, out stats);
        }

        internal bool TryGetPeerAddress(int peerId, out string address)
        {
            address = string.Empty;
            if (link is C3GnsLink gns && peerConnections.TryGetValue(peerId, out uint connection) &&
                gns.TryGetRoute(connection, out string identity, out string route))
            {
                if (!string.IsNullOrEmpty(route) && !route.StartsWith("a TURN relay", StringComparison.Ordinal) &&
                    route != "no route yet")
                {
                    address = StripPort(route);
                    return address.Length > 0;
                }
                if (!string.IsNullOrEmpty(identity))
                {
                    address = identity;
                    return true;
                }
            }
            return false;
        }

        // The peer's GameNetworkingSockets identity, as a coordinator
        // member's p2p endpoint names it before its '@'.
        internal bool TryGetPeerIdentity(int peerId, out string identity)
        {
            identity = string.Empty;
            return link is C3GnsLink gns && peerConnections.TryGetValue(peerId, out uint connection) &&
                gns.TryGetRoute(connection, out identity, out _) && identity.Length != 0;
        }

        private static string StripPort(string endpoint)
        {
            if (endpoint.StartsWith("[", StringComparison.Ordinal))
            {
                int close = endpoint.IndexOf(']');
                return close > 1 ? endpoint.Substring(1, close - 1) : endpoint;
            }
            int colon = endpoint.LastIndexOf(':');
            return colon > 0 ? endpoint[..colon] : endpoint;
        }

        protected override void OnCreate()
        {
            isServer =
                (World.Flags & WorldFlags.GameServer) ==
                WorldFlags.GameServer;
            outboundPackets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3OutboundNetworkPacket, C3NetworkByte>()
                .Build(this);
            if (!isServer)
            {
                C3ClientTransportBridge.Register(World, this);
                Handle(C3Packets.TickStatistics, (int _, in string readout) => TickStatistics = readout);
            }
        }

        protected override void OnDestroy()
        {
            shuttingDown = true;
            foreach (int peerId in new List<int>(inProcessClients.Keys))
            {
                DisconnectInProcessClient(peerId, null);
            }

            inProcessServer?.DisconnectInProcessClient(inProcessPeerId, null);
            if (recorderOutbox != null) recorderOutbox.PeerEnqueued -= Record;
            recorders.Clear();
            link?.Dispose();
            link = null;
            serverConnection = 0;
            serverConnected = false;
            peerConnections.Clear();
            pacers.Clear();
            connectionPeers.Clear();
            connectionEntities.Clear();
            inboundPacketPool.Clear();
            batcher.Dispose();
            decodedPackets.Dispose();
            foreach (NativeList<byte> stream in receivedStreams.Values) stream.Dispose();
            receivedStreams.Clear();
        }

        protected override void OnUpdate()
        {
            receivedPackets.Clear();
            commandCounts.Clear();
            ReleaseDeferredCommands();
            using (PollEventsMarker.Auto())
            {
                PollLink();
            }

            foreach (C3SendPacer pacer in pacers.Values) pacer.Update();

            Polled?.Invoke();
            if ((link == null && !HasInProcessPeers && recorders.Count == 0 && !playback) ||
                outboundPackets.IsEmpty)
            {
                return;
            }

            if (playback)
            {
                EntityManager.DestroyEntity(outboundPackets);
                return;
            }

            NativeArray<C3OrderedNetworkPacket> packets;
            using (OrderOutboundMarker.Auto())
            {
                packets = C3NetworkPacketOrdering.Outbound(
                    outboundPackets,
                    Allocator.Temp);
            }
            using var packetLifetime = packets;
            using (SendOutboundMarker.Auto())
            {
                try
                {
                    if (HasInProcessPeers)
                    {
                        foreach (C3OrderedNetworkPacket queuedPacket in packets)
                        {
                            C3OutboundNetworkPacket packet =
                                EntityManager.GetComponentData<C3OutboundNetworkPacket>(queuedPacket.Entity);
                            if (IsRecorded(packet)) continue;
                            SendInProcess(packet, EntityManager.GetBuffer<C3NetworkByte>(queuedPacket.Entity));
                        }
                    }
                    else
                    {
                        SendBatches(packets);
                    }
                }
                finally
                {
                    // A send may fail after earlier packets have already arrived.
                    EntityManager.DestroyEntity(outboundPackets);
                }

                // Close callbacks can queue notifications for surviving peers.
                // Resolve failures after consuming this frame's outgoing packets.
                if (reliableSendFailures.Count != 0) PollLink();
                foreach (int peerId in droppedPeers)
                {
                    if (!peerConnections.ContainsKey(peerId)) continue;
                    if (reliableSendFailures.Contains(peerId))
                        Debug.LogError($"Disconnecting peer {peerId}: its reliable send failed.");
                    Disconnect(peerId);
                }
                droppedPeers.Clear();
                reliableSendFailures.Clear();
                if (link != null)
                {
                    foreach (uint connection in connectionPeers.Keys)
                    {
                        link.Flush(connection);
                    }
                }
            }
        }

        internal void ConnectInProcess(C3NetworkTransportSystem client)
        {
            if (!isServer)
            {
                throw new InvalidOperationException(
                    "Only a server transport can create an in-process pair.");
            }

            if (ReferenceEquals(this, client) || client.isServer)
            {
                throw new ArgumentException(
                    "The in-process peer must be a separate client transport.",
                    nameof(client));
            }

            if (link != null)
            {
                throw new InvalidOperationException(
                    "A listening server cannot also have in-process clients.");
            }

            client.EnsureStopped();
            int peerId = nextInProcessPeerId++;
            inProcessClients.Add(peerId, client);
            client.inProcessServer = this;
            client.inProcessPeerId = peerId;
            try
            {
                CreateConnection(peerId);
                client.CreateConnection(ServerPeerId);
            }
            catch
            {
                DisconnectInProcessClient(peerId, null);
                throw;
            }

            PeerConnected?.Invoke(peerId);
        }

        // A peer of this server that records what it is sent instead of
        // sending it; it joins nothing until the caller binds it.
        internal int ConnectRecorder(IC3PacketRecorder recorder)
        {
            if (!isServer)
            {
                throw new InvalidOperationException("Only a server records its packets.");
            }

            if (recorders.Count == 0)
            {
                recorderOutbox = C3NetworkOutbox.Of(World);
                recorderOutbox.PeerEnqueued += Record;
            }
            int peerId = nextRecorderPeerId--;
            recorders.Add(peerId, recorder);
            CreateConnection(peerId);
            return peerId;
        }

        internal void DisconnectRecorder(int peerId)
        {
            if (recorders.Remove(peerId))
            {
                if (recorders.Count == 0)
                {
                    recorderOutbox!.PeerEnqueued -= Record;
                    recorderOutbox = null;
                }
                RemoveConnection(peerId);
            }
        }

        // A client whose server is a recording: DeliverRecorded hands it
        // what the server sent, and what it sends is dropped.
        internal void ConnectPlayback()
        {
            if (isServer)
            {
                throw new InvalidOperationException("Only a client plays a recording.");
            }

            EnsureStopped();
            playback = true;
            CreateConnection(ServerPeerId);
        }

        // A client with an in-process server plays a recording meanwhile
        // (C3InPlaceReplay): it sends nothing and DeliverRecorded hands it
        // what the recording's server sent, until it stops.
        internal void StartInPlacePlayback()
        {
            if (isServer || inProcessServer == null)
                throw new InvalidOperationException("Only a client of an in-process server plays a recording in place.");
            playback = true;
        }

        internal void StopInPlacePlayback() => playback = false;

        // What it gets is a recording's, and what it sends goes nowhere.
        internal bool PlaysRecording => playback;

        internal void DeliverRecordedTransfer(byte[] message, int length)
        {
            if (!playback)
            {
                throw new InvalidOperationException("The transport is not playing a recording.");
            }

            TransferReceived?.Invoke(ServerPeerId, message.AsSpan(0, length));
        }

        internal void DeliverRecorded(C3NetworkPacketKind kind, ReadOnlySpan<byte> payload)
        {
            if (!playback)
            {
                throw new InvalidOperationException("The transport is not playing a recording.");
            }

            if (C3PacketDescriptors.Of(kind).OutOfBand)
            {
                byte[] packet = new byte[C3NetworkProtocol.HeaderSize + payload.Length];
                packet[0] = C3NetworkProtocol.Magic;
                packet[1] = (byte)kind;
                payload.CopyTo(packet.AsSpan(C3NetworkProtocol.HeaderSize));
                ReceiveOutOfBand(ServerPeerId, packet);
            }
            else
            {
                if (payload.Length > MaximumRecordedPacketBytes - C3NetworkProtocol.HeaderSize)
                    throw new C3WireFormatException("The recorded packet exceeds the replay size limit.");

                ReceiveQueued(ServerPeerId, kind, payload);
            }
        }

        // A replay's world view, which no packet carries alone
        // (C3ReplayRecordKind.WorldView).
        internal void DeliverRecordedView(in C3WorldSky sky, ulong tick, C3FogState? fog)
        {
            if (!playback)
            {
                throw new InvalidOperationException("The transport is not playing a recording.");
            }

            RecordedViewReceived?.Invoke(sky, tick, fog);
        }

        internal event Action<C3WorldSky, ulong, C3FogState?>? RecordedViewReceived;

        internal void SetInProcessPacketHook(C3InProcessPacketHook? hook)
        {
            if (!HasInProcessPeers)
            {
                throw new InvalidOperationException(
                    "An in-process hook requires a connected in-process peer.");
            }

            inProcessPacketHook = hook;
        }

        // In-process packets go as they are again.
        internal void ClearInProcessPacketHook() => inProcessPacketHook = null;

        // Returns the bound port, which the OS chose when the endpoint's is zero.
        // peers: an online room's server, which players connect to peer-to-peer.
        internal ushort Listen(NetworkListenEndpoint endpoint, IC3NetworkLink? networkLink = null,
            C3PeerSignals? signals = null, bool peers = false)
        {
            if (!isServer)
            {
                throw new InvalidOperationException(
                    "A client transport cannot listen.");
            }

            EnsureStopped();
            link = networkLink ?? new C3GnsLink(LanePriorities, LaneWeights, signals);
            try
            {
                ushort port = link.Listen(endpoint);
                if (peers && link is C3GnsLink gns) gns.ListenPeers();
                return port;
            }
            catch
            {
                link.Dispose();
                link = null;
                throw;
            }
        }

        internal void Connect(NetworkConnectEndpoint endpoint, IC3NetworkLink? networkLink = null,
            C3PeerSignals? signals = null)
        {
            if (isServer)
            {
                throw new InvalidOperationException(
                    "A server transport cannot connect as a client.");
            }

            EnsureStopped();
            link = networkLink ?? new C3GnsLink(LanePriorities, LaneWeights, signals);
            try
            {
                serverConnection = link.Connect(endpoint);
            }
            catch
            {
                link.Dispose();
                link = null;
                throw;
            }
        }

        // Takes a pre-join connection over as this client's server connection: no second connect. What the server said
        // before, its ServerHello first, is delivered as if it arrived now.
        internal void Adopt(C3PreJoinClient probe)
        {
            if (isServer)
            {
                throw new InvalidOperationException("Only a client adopts a pre-join connection.");
            }

            EnsureStopped();
            (C3GnsLink adopted, uint connection, IReadOnlyList<byte[]> said) = probe.Promote();
            link = adopted;
            serverConnection = connection;
            Debug.Log("C3 the pre-join connection becomes the match connection.");
            OnConnected(connection);
            foreach (byte[] packet in said)
            {
                ReceiveOutOfBand(ServerPeerId, packet);
            }
        }

        internal void Disconnect(int peerId) => Disconnect(peerId, null);

        // Disconnects a peer, optionally with a final match control packet,
        // which is delivered before the connection closes.
        internal void Disconnect(int peerId, byte[]? final)
        {
            if (inProcessClients.ContainsKey(peerId))
            {
                DisconnectInProcessClient(peerId, final);
                return;
            }

            if (inProcessServer != null)
            {
                inProcessServer.DisconnectInProcessClient(inProcessPeerId, null);
                return;
            }

            if (link == null)
            {
                return;
            }

            if (peerConnections.TryGetValue(peerId, out uint connection))
            {
                if (final != null)
                {
                    link.Send(connection, ChannelOf(final), true, final, final.Length);
                }

                link.Close(connection, linger: true);
                connectionPeers.Remove(connection);
                DropPeer(peerId, "Disconnected locally.");
            }
            else if (!isServer && serverConnection != 0)
            {
                // Still connecting.
                link.Close(serverConnection, linger: false);
                serverConnection = 0;
                if (!shuttingDown)
                {
                    ServerDisconnected?.Invoke("Disconnected locally.");
                }
            }
        }

        internal bool TryGetConnection(int peerId, out Entity connection) =>
            connectionEntities.TryGetValue(peerId, out connection);

        internal List<int> ExternalSpectators()
        {
            var watchers = new List<int>();
            foreach (int peerId in peerConnections.Keys)
                if (IsExternalSpectator(peerId)) watchers.Add(peerId);
            return watchers;
        }

        internal bool IsExternalSpectator(int peerId) =>
            connectionEntities.TryGetValue(peerId, out Entity connection) &&
            EntityManager.HasComponent<C3SpectatorConnection>(connection);

        bool C3ClientTransportControl.IsConnected => IsConnected;

        int C3ClientTransportControl.ServerPingMilliseconds =>
            ServerPingMilliseconds;

        int? C3ClientTransportControl.NetworkPingMilliseconds =>
            serverConnected && link!.TryGetStats(serverConnection, out C3LinkStats stats)
                ? stats.PingMilliseconds
                : null;

        void C3ClientTransportControl.Disconnect(int peerId) =>
            Disconnect(peerId);

        // Connections first, then the messages that arrived, then closures,
        // so a final message is read before its connection is gone.
        private void PollLink()
        {
            if (link == null)
            {
                return;
            }

            linkEvents.Clear();
            link.Poll(linkEvents);
            foreach (C3LinkEvent linkEvent in linkEvents)
            {
                if (linkEvent.Kind == C3LinkEventKind.Connected)
                {
                    OnConnected(linkEvent.Connection);
                }
            }

            linkMessages.Clear();
            using (LinkReceiveMarker.Auto())
            {
                link.Receive(linkMessages);
            }

            foreach (C3LinkMessage message in linkMessages)
            {
                if (connectionPeers.TryGetValue(message.Connection, out int peerId))
                {
                    OnNetworkReceive(peerId, message.Lane, link.Bytes(message));
                }

                if (link == null)
                {
                    return;
                }
            }

            foreach (C3LinkEvent linkEvent in linkEvents)
            {
                if (linkEvent.Kind == C3LinkEventKind.Closed)
                {
                    OnClosed(linkEvent.Connection, linkEvent.Reason);
                }
            }
        }

        private void OnConnected(uint connection)
        {
            int peerId;
            if (isServer)
            {
                int unjoined = 0;
                foreach (int peer in peerConnections.Keys)
                {
                    Entity existing = connectionEntities[peer];
                    if (!EntityManager.HasComponent<C3ConnectionPlayer>(existing) &&
                        !EntityManager.HasComponent<C3SpectatorConnection>(existing))
                        unjoined++;
                }
                if (unjoined >= MaximumUnjoinedPeers)
                {
                    byte[] busy = C3JoinRejectedCodec.Packet(new C3JoinRejected(C3JoinRejectReason.Busy));
                    link!.Send(connection, C3NetworkChannels.Control, true, busy, busy.Length);
                    link.Close(connection, linger: true);
                    return;
                }
                peerId = nextPeerId++;
            }
            else if (connection == serverConnection)
            {
                peerId = ServerPeerId;
                serverConnected = true;
                if (link is C3GnsLink gns && gns.TryGetRoute(connection, out _, out string route))
                    Debug.Log($"C3 match connection to the server via {route}.");
            }
            else
            {
                return;
            }

            peerConnections.Add(peerId, connection);
            connectionPeers.Add(connection, peerId);
            CreateConnection(peerId);
            if (isServer)
            {
                pacers.Add(peerId, new C3SendPacer(link!, connection));
                PeerConnected?.Invoke(peerId);
            }
        }

        private void OnClosed(uint connection, string reason)
        {
            link?.Close(connection, linger: false);
            if (connectionPeers.Remove(connection, out int peerId))
            {
                DropPeer(peerId, reason);
            }
            else if (!isServer && connection == serverConnection)
            {
                // The connection failed before it was established.
                serverConnection = 0;
                if (!shuttingDown)
                {
                    ServerDisconnected?.Invoke(reason);
                }
            }
        }

        private void DropPeer(int peerId, string reason)
        {
            peerConnections.Remove(peerId);
            pacers.Remove(peerId);
            batcher.Forget(peerId);
            foreach (var key in new List<(int PeerId, int Lane)>(receivedStreams.Keys))
            {
                if (key.PeerId != peerId) continue;
                receivedStreams[key].Dispose();
                receivedStreams.Remove(key);
            }

            RemoveConnection(peerId);
            if (!isServer)
            {
                serverConnection = 0;
                serverConnected = false;
                if (!shuttingDown)
                {
                    ServerDisconnected?.Invoke(reason);
                }
            }
            else if (!shuttingDown)
            {
                // Why the link ended: GameNetworkingSockets' debug text and end code.
                Debug.Log($"C3 match server: peer {peerId} disconnected: {reason}");
                PeerDisconnected?.Invoke(peerId);
            }
        }

        private void OnNetworkReceive(int peerId, int lane, ReadOnlySpan<byte> message)
        {
            ReceivedTraffic.Messages++;
            ReceivedTraffic.Bytes += message.Length;
            try
            {
                if (message.Length > C3GnsLink.MaximumMessageBytes)
                {
                    throw new C3WireFormatException("The message is too large.");
                }

                if (lane == TransferLane)
                {
                    TransferReceived?.Invoke(peerId, message);
                    return;
                }

                if (!C3NetworkBatch.IsBatch(message))
                {
                    C3NetworkPacketKind kind = C3NetworkProtocol.ReadHeader(message);
                    if (C3PacketDescriptors.Find(kind) is not { OutOfBand: true })
                    {
                        throw new C3WireFormatException($"{kind} arrived outside a batch.");
                    }

                    ReceivedTraffic.Packets++;
                    CountReceivedPackets(peerId, 1);
                    ReceiveOutOfBand(peerId, message.ToArray());
                    return;
                }

                NativeList<byte> stream = decodedPackets;
                if (C3NetworkBatch.IsStreamed(message))
                {
                    if (isServer && !EntityManager.HasComponent<C3ConnectionPlayer>(connectionEntities[peerId]))
                        throw new C3WireFormatException("An unjoined peer sent a streamed batch.");
                    if (!receivedStreams.TryGetValue((peerId, lane), out stream))
                    {
                        stream = new NativeList<byte>(C3NetworkBatch.HistoryCapacity, Allocator.Persistent);
                        receivedStreams.Add((peerId, lane), stream);
                    }
                }
                else
                {
                    stream.Clear();
                }

                int start;
                using (DecompressMarker.Auto())
                {
                    if (!C3NetworkBatch.TryDecode(message, stream, out start))
                    {
                        throw new C3WireFormatException("The batch is invalid.");
                    }
                }

                ReceivedTraffic.PacketBytes += stream.Length - start;
                ReadOnlySpan<byte> packets = stream.AsArray().AsReadOnlySpan().Slice(start);
                C3NetworkBatch.CheckPackets(packets);
                int count = 0;
                int offset = 0;
                while (C3NetworkBatch.TryReadPacket(packets, ref offset, out byte kindByte, out _, out _))
                {
                    if (C3PacketDescriptors.Find((C3NetworkPacketKind)kindByte) is not { OutOfBand: false } packet)
                    {
                        throw new C3WireFormatException($"The batch holds a packet of kind {kindByte}.");
                    }
                    // Gameplay excess is dropped by admission, never treated as
                    // a transport violation that disconnects the sender.
                    if (packet.Admission != C3PacketAdmission.Command) count++;
                }

                // A client sends a few packets a tick; more than a message
                // holds before the server reads them again is an attack.
                CountReceivedPackets(peerId, count);

                if (connectionEntities.TryGetValue(peerId, out Entity sourceConnection))
                {
                    offset = 0;
                    while (C3NetworkBatch.TryReadPacket(packets, ref offset, out byte kindByte, out int packetStart,
                               out int length))
                    {
                        ReceivedTraffic.Packets++;
                        Admit(peerId, (C3NetworkPacketKind)kindByte, packets.Slice(packetStart, length), sourceConnection);
                        // A refused packet disconnected the peer, which
                        // disposed its streams and with them these bytes.
                        if (!connectionEntities.ContainsKey(peerId)) return;
                    }
                }

                if (C3NetworkBatch.IsStreamed(message)) C3NetworkBatch.TrimHistory(stream);
            }
            catch (C3WireFormatException exception)
            {
                Debug.LogWarning($"Disconnecting peer {peerId}: {exception.Message}");
                Disconnect(peerId);
            }
        }

        private void CountReceivedPackets(int peerId, int count)
        {
            int received = (receivedPackets.TryGetValue(peerId, out int earlier) ? earlier : 0) + count;
            receivedPackets[peerId] = received;
            if (isServer && received > C3NetworkBatch.MaximumPacketsPerMessage)
                throw new C3WireFormatException($"The peer sent {received} packets in one update.");
        }

        private DynamicBuffer<C3NetworkByte> NewInbound(C3NetworkPacketKind kind, Entity sourceConnection)
        {
            Entity inbound;
            DynamicBuffer<C3NetworkByte> payload;
            if (inboundPacketPool.TryPop(out Entity pooledInbound))
            {
                inbound = pooledInbound;
                EntityManager.SetComponentEnabled<C3InboundNetworkPacket>(inbound, true);
                payload = EntityManager.GetBuffer<C3NetworkByte>(inbound);
            }
            else
            {
                inbound = EntityManager.CreateEntity(typeof(C3InboundNetworkPacket));
                payload = EntityManager.AddBuffer<C3NetworkByte>(inbound);
            }

            EntityManager.SetComponentData(inbound, new C3InboundNetworkPacket
            {
                Kind = kind,
                SourceConnection = sourceConnection,
                Sequence = NextInboundSequence()
            });
            return payload;
        }

        private Admission AdmitCommand(int peerId, C3PacketDescriptor packet)
        {
            if (!isServer || !packet.IsBudgeted) return Admission.Admit;
            if (!connectionEntities.ContainsKey(peerId)) return Admission.Drop;
            if (!releasingDeferred && deferredCommands.ContainsKey(peerId)) return Admission.Defer;

            commandCounts.TryGetValue(peerId, out int count);
            if (count >= CommandsPerPeerPerPoll) return Admission.Defer;
            commandCounts[peerId] = count + 1;
            return Admission.Admit;
        }

        private void Admit(int peerId, C3NetworkPacketKind kind, ReadOnlySpan<byte> bytes, Entity sourceConnection)
        {
            C3PacketDescriptor packet = C3PacketDescriptors.Of(kind);
            if (!connectionEntities.ContainsKey(peerId) || !Accepts(peerId, packet)) return;
            Admission admission = AdmitCommand(peerId, packet);
            if (admission == Admission.Defer) Defer(peerId, kind, bytes.ToArray(), false);
            if (admission != Admission.Admit) return;
            DynamicBuffer<C3NetworkByte> payload = NewInbound(kind, sourceConnection);
            payload.ResizeUninitialized(bytes.Length);
            bytes.CopyTo(payload.AsNativeArray().Reinterpret<byte>().AsSpan());
        }

        private void Defer(int peerId, C3NetworkPacketKind kind, byte[] bytes, bool outOfBand)
        {
            if (!deferredCommands.TryGetValue(peerId, out var waiting))
                deferredCommands[peerId] = waiting = new Queue<(C3NetworkPacketKind, byte[], bool)>();
            deferredBytes.TryGetValue(peerId, out long queued);
            if (waiting.Count >= MaximumDeferredCommands || queued + bytes.Length > MaximumDeferredBytes)
                throw new C3WireFormatException($"The peer has {waiting.Count} commands, {queued} bytes waiting.");
            deferredBytes[peerId] = queued + bytes.Length;
            waiting.Enqueue((kind, bytes, outOfBand));
        }

        // The commands earlier polls had no budget left for, first.
        private void ReleaseDeferredCommands()
        {
            if (deferredCommands.Count == 0) return;
            releasingDeferred = true;
            try
            {
                foreach (int peerId in new List<int>(deferredCommands.Keys))
                {
                    var waiting = deferredCommands[peerId];
                    try
                    {
                        while (waiting.Count != 0 && connectionEntities.TryGetValue(peerId, out Entity connection) &&
                               (!commandCounts.TryGetValue(peerId, out int count) || count < CommandsPerPeerPerPoll))
                        {
                            (C3NetworkPacketKind kind, byte[] bytes, bool outOfBand) = waiting.Dequeue();
                            deferredBytes[peerId] -= bytes.Length;
                            if (outOfBand) ReceiveOutOfBand(peerId, bytes);
                            else Admit(peerId, kind, bytes, connection);
                        }
                    }
                    catch (C3WireFormatException exception)
                    {
                        Debug.LogWarning($"Disconnecting peer {peerId}: {exception.Message}");
                        Disconnect(peerId);
                    }
                    if (waiting.Count == 0 || !connectionEntities.ContainsKey(peerId))
                    {
                        deferredCommands.Remove(peerId);
                        deferredBytes.Remove(peerId);
                    }
                }
            }
            finally { releasingDeferred = false; }
        }

        // Sends a match control or debug packet to one peer.
        internal void SendOutOfBand(int peerId, byte[] packet)
        {
            if (inProcessClients.TryGetValue(peerId, out C3NetworkTransportSystem client))
            {
                CheckInProcessMessageSize(packet);
                client.ReceiveOutOfBand(ServerPeerId, packet);
            }
            else if (recorders.TryGetValue(peerId, out IC3PacketRecorder recorder))
            {
                if (!C3PacketDescriptors.Of(C3NetworkProtocol.ReadHeader(packet)).Recorded) return;
                recorder.Record(C3NetworkProtocol.ReadHeader(packet),
                    packet.AsSpan(C3NetworkProtocol.HeaderSize));
            }
            else if (link != null && peerConnections.TryGetValue(peerId, out uint connection))
            {
                link.Send(connection, ChannelOf(packet), true, packet, packet.Length);
            }
        }

        // A client's peer is its server. In process a message arrives at once
        // and is never paced; a recorder takes none.
        public bool SendTransfer(int peerId, byte[] message, int length, bool paced)
        {
            if (inProcessClients.TryGetValue(peerId, out C3NetworkTransportSystem client))
            {
                client.TransferReceived?.Invoke(ServerPeerId, message.AsSpan(0, length));
                return true;
            }

            if (inProcessServer != null)
            {
                inProcessServer.TransferReceived?.Invoke(inProcessPeerId, message.AsSpan(0, length));
                return true;
            }

            if (link == null || !peerConnections.TryGetValue(peerId, out uint connection)) return false;
            if (!paced || !pacers.TryGetValue(peerId, out C3SendPacer pacer))
                return link.Send(connection, TransferLane, true, message, length);
            if (!pacer.TryReserve(length) || !link.Send(connection, TransferLane, true, message, length)) return false;
            pacer.Sent(length);
            return true;
        }

        internal void SendOutOfBandToServer(byte[] packet)
        {
            if (playback) return;
            if (inProcessServer != null)
            {
                CheckInProcessMessageSize(packet);
                inProcessServer.ReceiveOutOfBand(inProcessPeerId, packet);
            }
            else if (serverConnected)
            {
                link!.Send(serverConnection, ChannelOf(packet), true, packet, packet.Length);
            }
        }

        private static void CheckInProcessMessageSize(byte[] packet)
        {
            if (packet.Length > C3NetworkProtocol.MaximumPacketBytes)
                throw new C3WireFormatException("The in-process message exceeds the network size limit.");
        }

        internal void BroadcastOutOfBand(byte[] packet, byte[]? recordingPacket = null)
        {
            foreach (int peerId in new List<int>(inProcessClients.Keys))
            {
                if (IsExternalSpectator(peerId)) continue;
                SendOutOfBand(peerId, packet);
            }

            foreach (int peerId in new List<int>(peerConnections.Keys))
            {
                if (IsExternalSpectator(peerId)) continue;
                SendOutOfBand(peerId, packet);
            }

            foreach (int peerId in new List<int>(recorders.Keys))
            {
                SendOutOfBand(peerId, recordingPacket ?? packet);
            }
        }

        // Disconnects every peer with a final match control packet.
        internal void DisconnectAll(byte[] packet)
        {
            foreach (int peerId in new List<int>(inProcessClients.Keys))
            {
                DisconnectInProcessClient(peerId, packet);
            }

            foreach (int peerId in new List<int>(peerConnections.Keys))
            {
                Disconnect(peerId, packet);
            }

            foreach (int peerId in new List<int>(recorders.Keys))
            {
                SendOutOfBand(peerId, packet);
                DisconnectRecorder(peerId);
            }
        }

        // Disconnects from the server with a final match control packet.
        internal void DisconnectFromServer(byte[] packet)
        {
            if (inProcessServer != null)
            {
                SendOutOfBandToServer(packet);
            }
            else
            {
                Disconnect(ServerPeerId, packet);
            }
        }

        private static byte ChannelOf(byte[] packet) =>
            C3PacketDescriptors.Of(C3NetworkProtocol.ReadHeader(packet)).Lane;

        // A packet the receiver never takes in this direction, or from the
        // sender's connection state, is a fault of that peer: it is
        // disconnected with the reason.
        private bool Accepts(int peerId, C3PacketDescriptor packet)
        {
            string? fault = Refusal(peerId, packet);
            if (fault == null) return true;
            Debug.LogWarning($"Disconnecting peer {peerId}: {fault}");
            Disconnect(peerId);
            return false;
        }

        private string? Refusal(int peerId, C3PacketDescriptor packet)
        {
            C3PacketDirection arriving = isServer ? C3PacketDirection.ToServer : C3PacketDirection.ToClient;
            if ((packet.Direction & arriving) == 0)
                return $"{packet.Kind} never travels to a {(isServer ? "server" : "client")}.";
            if (!isServer) return null;
            Entity connection = connectionEntities[peerId];
            C3PacketSenders sender = EntityManager.HasComponent<C3ConnectionPlayer>(connection)
                ? C3PacketSenders.Player
                : EntityManager.HasComponent<C3SpectatorConnection>(connection)
                    ? C3PacketSenders.Spectator
                    : C3PacketSenders.Unjoined;
            return (packet.Senders & sender) == 0 ? $"{sender} connection may not send {packet.Kind}." : null;
        }

        internal bool StrictProtocol { get; set; } = C3Build.Strict;

        // A strict build refuses a peer on another protocol (C3JoinCheck) from
        // the protocol its hello or join names first: a server with the
        // reason, a client by refusing the server itself. Otherwise the peer
        // plays on, logged here and shown by the match control.
        private bool MayPlayWith(int peerId, int protocol, Func<byte[]> refusal)
        {
            if (protocol == C3NetworkProtocol.Version) return true;
            Debug.LogWarning($"C3 peer {peerId} uses protocol {protocol}; this build uses {C3NetworkProtocol.Version}.");
            if (!C3JoinCheck.Refuses(protocol, C3NetworkProtocol.Version, StrictProtocol)) return true;
            if (isServer)
            {
                Disconnect(peerId, refusal());
            }
            else
            {
                // The client refuses the server as the server would refuse it.
                ReceiveOutOfBand(peerId, refusal());
                Disconnect(peerId);
            }

            return false;
        }

        // Decodes an out-of-band packet for its handlers; returns false for
        // a batched kind.
        private bool ReceiveOutOfBand(int peerId, byte[] packet)
        {
            C3NetworkPacketKind kind = C3NetworkProtocol.ReadHeader(packet);
            if (C3PacketDescriptors.Find(kind) is not { OutOfBand: true } descriptor)
            {
                return false;
            }
            // A packet from a peer that has since left is dropped.
            if (!connectionEntities.ContainsKey(peerId) || !Accepts(peerId, descriptor)) return true;
            Admission admission = AdmitCommand(peerId, descriptor);
            if (admission == Admission.Defer) Defer(peerId, kind, packet, true);
            if (admission != Admission.Admit) return true;

            byte[] payload = new byte[packet.Length - C3NetworkProtocol.HeaderSize];
            Array.Copy(packet, C3NetworkProtocol.HeaderSize, payload, 0, payload.Length);
            C3Packet handled = C3Packets.Find(kind)!;
            if (handled.ReadProtocol is { } readProtocol &&
                !MayPlayWith(peerId, readProtocol(payload), handled.Refusal!)) return true;
            Delegate? handler = handlers[(byte)kind];
            if (handler == null)
            {
                if (unhandled.Add(kind)) Debug.LogWarning($"C3 nothing handles {kind} from peer {peerId}.");
                return true;
            }

            handled.Deliver(peerId, payload, handler);
            return true;
        }

        internal void RecycleInboundPackets(EntityQuery packets)
        {
            using NativeArray<Entity> entities =
                packets.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities) RecycleInboundPacket(entity);
        }

        internal void RecycleInboundPacket(Entity entity)
        {
            EntityManager.SetComponentEnabled<C3InboundNetworkPacket>(entity, false);
            inboundPacketPool.Push(entity);
        }

        private ulong NextInboundSequence()
        {
            if (nextInboundSequence == ulong.MaxValue)
            {
                throw new InvalidOperationException(
                    "The local inbound packet sequence is exhausted.");
            }

            return ++nextInboundSequence;
        }

        private bool HasInProcessPeers =>
            inProcessServer != null || inProcessClients.Count != 0;

        private void EnsureStopped()
        {
            if (link != null || HasInProcessPeers)
            {
                throw new InvalidOperationException(
                    "The transport is already running.");
            }
        }

        private Entity CreateConnection(int peerId)
        {
            Entity connection = EntityManager.CreateEntity(
                typeof(C3NetworkConnection));
            EntityManager.SetComponentData(connection, new C3NetworkConnection
            {
                PeerId = peerId
            });
            // A server connection streams nothing until it joins a slot
            // (C3MatchPlayersServer).
            EntityManager.SetName(connection, "C3 Network Peer");
            connectionEntities.Add(peerId, connection);
            return connection;
        }

        private void RemoveConnection(int peerId)
        {
            if (!isServer) TickStatistics = null;
            commandCounts.Remove(peerId);
            deferredCommands.Remove(peerId);
            deferredBytes.Remove(peerId);
            if (connectionEntities.Remove(peerId, out Entity connection) &&
                !shuttingDown && EntityManager.Exists(connection))
            {
                EntityManager.DestroyEntity(connection);
            }
        }

        // Ends one in-process pair on both sides; a final match control
        // packet reaches the client first, as on a network disconnect.
        private void DisconnectInProcessClient(int peerId, byte[]? final)
        {
            if (!inProcessClients.TryGetValue(peerId, out C3NetworkTransportSystem client))
            {
                return;
            }

            if (final != null) CheckInProcessMessageSize(final);
            inProcessClients.Remove(peerId);
            if (final != null)
            {
                client.ReceiveOutOfBand(ServerPeerId, final);
            }

            RemoveConnection(peerId);
            client.inProcessServer = null;
            client.RemoveConnection(ServerPeerId);
            if (!shuttingDown)
            {
                PeerDisconnected?.Invoke(peerId);
            }
        }

        private void SendInProcess(
            C3OutboundNetworkPacket packet,
            DynamicBuffer<C3NetworkByte> payload)
        {
            if (packet.Target != (isServer ? C3NetworkTarget.Peer : C3NetworkTarget.Server))
            {
                throw new InvalidOperationException(
                    "An in-process packet targets an unavailable peer.");
            }

            C3NetworkTransportSystem? peer;
            int sourcePeerId;
            if (isServer)
            {
                // As on the network, a packet for a peer that just left is dropped.
                if (!inProcessClients.TryGetValue(packet.PeerId, out peer))
                {
                    return;
                }

                sourcePeerId = ServerPeerId;
            }
            else
            {
                // As on the network, a packet after the server ended this
                // client's connection is dropped.
                if (inProcessServer == null) return;
                peer = inProcessServer;
                sourcePeerId = inProcessPeerId;
            }

            if (!C3NetworkBatcher.Fits(payload.Length))
                throw new C3WireFormatException($"A {payload.Length}-byte {packet.Kind} packet does not fit a network batch.");

            C3InProcessPacketHook? hook = inProcessPacketHook;
            if (hook == null)
            {
                peer.ReceiveQueued(sourcePeerId, packet.Kind, payload.AsNativeArray().Reinterpret<byte>().AsSpan());
                return;
            }

            byte[] retainedPayload = new byte[payload.Length];
            for (int index = 0; index < retainedPayload.Length; index++)
            {
                retainedPayload[index] = payload[index].Value;
            }

            hook.Route(
                new C3InProcessPacket(
                    packet.Kind,
                    packet.Delivery,
                    packet.Channel,
                    isServer,
                    isServer ? packet.PeerId : inProcessPeerId,
                    retainedPayload,
                    packet.Shared),
                () => peer.ReceiveQueued(sourcePeerId, packet.Kind, retainedPayload));
        }

        private void ReceiveQueued(
            int sourcePeerId,
            C3NetworkPacketKind kind,
            ReadOnlySpan<byte> sourcePayload)
        {
            // A delayed packet from a peer that has since left is dropped.
            if (!connectionEntities.TryGetValue(
                    sourcePeerId,
                    out Entity sourceConnection))
            {
                return;
            }

            Admit(sourcePeerId, kind, sourcePayload, sourceConnection);
        }

        // Every packet of the tick goes into its connection lane's batch; see
        // C3NetworkBatcher. Building a batch moves its lane's stream on, so a
        // peer that misses one of its messages is disconnected and its
        // streams end: one that would not fit a message, or one the link
        // refuses. Every other peer still gets its messages.
        private bool IsRecorded(in C3OutboundNetworkPacket packet) =>
            packet.Target == C3NetworkTarget.Peer && recorders.ContainsKey(packet.PeerId);

        // Several simulation ticks can run between transport polls. Record
        // each packet while the server clock still names the tick that sent it.
        private void Record(EntityManager _, C3NetworkPacketKind kind, int peerId, NativeArray<byte> payload)
        {
            if (recorders.TryGetValue(peerId, out IC3PacketRecorder recorder) && C3PacketDescriptors.Of(kind).Recorded)
                recorder.Record(kind, payload.AsReadOnlySpan());
        }

        private void SendBatches(NativeArray<C3OrderedNetworkPacket> packets)
        {
            batcher.Clear();
            droppedPeers.Clear();
            reliableSendFailures.Clear();
            foreach (C3OrderedNetworkPacket queuedPacket in packets)
            {
                C3OutboundNetworkPacket packet = EntityManager
                    .GetComponentData<C3OutboundNetworkPacket>(queuedPacket.Entity);
                int peerId = packet.Target switch
                {
                    C3NetworkTarget.Server => ServerPeerId,
                    C3NetworkTarget.Peer => packet.PeerId,
                    _ => throw new ArgumentOutOfRangeException()
                };
                // A packet for a peer that just left is dropped; a recorder's
                // was recorded.
                if (IsRecorded(packet) || !peerConnections.ContainsKey(peerId) || droppedPeers.Contains(peerId)) continue;
                NativeArray<byte> payload = EntityManager.GetBuffer<C3NetworkByte>(queuedPacket.Entity, true)
                    .AsNativeArray().Reinterpret<byte>();
                if (!batcher.Add(peerId, packet.Channel, packet.Delivery == C3NetworkDelivery.ReliableOrdered,
                        packet.Kind, packet.Shared, payload))
                {
                    Debug.LogError($"Disconnecting peer {peerId}: a {payload.Length}-byte {packet.Kind} packet " +
                        "does not fit a network message.");
                    droppedPeers.Add(peerId);
                }
            }

            using (CompressMarker.Auto())
            {
                batcher.Build();
            }

            SentTraffic.Packets += batcher.PacketCount;
            SentTraffic.PacketBytes += batcher.PacketBytes;
            for (int index = 0; index < batcher.MessageCount; index++)
            {
                var (peerId, lane, reliable) = batcher.Target(index);
                if (droppedPeers.Contains(peerId) || !peerConnections.TryGetValue(peerId, out uint connection)) continue;
                NativeArray<byte> message = batcher.Bytes(index);
                if (sendBuffer.Length < message.Length)
                {
                    sendBuffer = new byte[Math.Max(message.Length, sendBuffer.Length * 2)];
                }

                NativeArray<byte>.Copy(message, sendBuffer, message.Length);
                SentTraffic.Messages++;
                SentTraffic.Bytes += message.Length;
                bool sent;
                using (LinkSendMarker.Auto())
                {
                    try
                    {
                        sent = link!.Send(connection, lane, reliable, sendBuffer, message.Length);
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception);
                        sent = false;
                    }
                }

                if (sent && pacers.TryGetValue(peerId, out C3SendPacer pacer)) pacer.Sent(message.Length, reliable);
                // A lost reliable message would desynchronise the peer.
                if (!sent && reliable)
                {
                    reliableSendFailures.Add(peerId);
                    droppedPeers.Add(peerId);
                }
            }

        }
    }

    [WorldSystemFilter(
        WorldSystemFilterFlags.ServerSimulation |
        WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup), OrderLast = true)]
    public partial class C3NetworkIngressCleanupSystem : SystemBase
    {
        private EntityQuery inboundPackets;

        protected override void OnCreate()
        {
            inboundPackets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3InboundNetworkPacket, C3NetworkByte>()
                .Build(this);
            RequireForUpdate(inboundPackets);
        }

        protected override void OnUpdate()
        {
            World.GetExistingSystemManaged<C3NetworkTransportSystem>()
                .RecycleInboundPackets(inboundPackets);
        }
    }
}
