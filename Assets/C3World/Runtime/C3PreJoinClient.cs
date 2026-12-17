// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using C3Runtime;
using UnityEngine;
using C3Net;

namespace C3World
{
    // A pre-join connection to a match server: it
    // watches the match's status without joining, can give the seat up
    // (Leave), and becomes the match connection when a client adopts it
    // (C3NetworkTransportSystem.Adopt). The owner calls Update every frame
    // until then. The credential never leaves this object except to the
    // server.
    public sealed class C3PreJoinClient : IDisposable
    {
        // The server drops a pre-join connection that stays silent for its
        // idle timeout; this asks well within it.
        private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(10);

        private readonly C3JoinCredential credential;
        private readonly List<C3LinkEvent> events = new();
        private readonly List<C3LinkMessage> messages = new();
        private C3GnsLink? link;
        private readonly uint connection;
        private bool connected;
        // What a client that adopts this connection must hear first: the
        // ServerHello, then the latest pause and speed broadcasts since.
        private byte[]? hello;
        private byte[]? paused;
        private byte[]? speed;
        private long lastProbe;
        private bool worldAsked;
        private readonly C3TransferReceiver worldReceiver;

        // endpoint: an address and port, or a match server's peer identity
        // online, whose ICE signals the caller carries (C3RoomPeers) through
        // signals, its session's (C3MatchRuntime.Signals).
        public C3PreJoinClient(NetworkConnectEndpoint endpoint, C3JoinCredential credential,
            C3PeerSignals? signals = null)
        {
            if (!credential.IsValid) throw new ArgumentException("A pre-join connection names a seat.", nameof(credential));
            this.credential = credential;
            worldReceiver = new C3TransferReceiver(C3TransferKind.MatchWorld, C3MatchWorldTransfer.MaximumBytes, asks: 1,
                (message, length) => link?.Send(connection, C3NetworkTransportSystem.TransferLane, true, message,
                    length) == true);
            link = new C3GnsLink(C3NetworkTransportSystem.LanePriorities, C3NetworkTransportSystem.LaneWeights, signals);
            try
            {
                connection = link.Connect(endpoint);
            }
            catch
            {
                link.Dispose();
                link = null;
                throw;
            }
        }

        internal bool StrictProtocol { get; set; } = C3Build.Strict;

        public C3ServerHello? Hello { get; private set; }

        // The latest status; null until the server answers the first probe.
        public C3MatchStatus? Status { get; private set; }

        // Why the connection ended; null while it is open.
        public string? Failure { get; private set; }

        // The server said the match is over (MatchEnded), or that it runs
        // another build, which this client can never join.
        public bool MatchOver { get; private set; }

        public C3JoinRejectReason? Rejection { get; private set; }

        // A saved match's starting world once it arrived whole (RequestWorld),
        // until the owner takes it.
        public byte[]? World { get; private set; }

        // The status arrived, or the connection ended.
        public event Action? Changed;

        public bool CanPromote => link != null && connected && hello != null && Failure == null;

        public void Update()
        {
            if (link == null || Failure != null) return;
            events.Clear();
            link.Poll(events);
            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind == C3LinkEventKind.Connected && linkEvent.Connection == connection) connected = true;
            }

            messages.Clear();
            link.Receive(messages);
            foreach (C3LinkMessage message in messages)
            {
                // A Changed handler may dispose this connection mid-batch.
                if (link == null) return;
                if (message.Connection != connection || Failure != null) continue;
                ReadOnlySpan<byte> bytes = link.Bytes(message);
                if (message.Lane == C3NetworkTransportSystem.TransferLane)
                {
                    ReceiveWorld(bytes);
                    continue;
                }

                // A server never streams to a connection that has not joined.
                if (C3NetworkBatch.IsBatch(bytes)) continue;
                try
                {
                    Receive(bytes.ToArray());
                }
                catch (C3WireFormatException exception)
                {
                    End($"The server sent a malformed packet: {exception.Message}");
                }
            }

            if (link == null) return;
            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind == C3LinkEventKind.Closed && linkEvent.Connection == connection)
                {
                    End(linkEvent.Reason);
                }
            }

            worldReceiver.Update();
            if (worldReceiver.Failure is { } stalled) End($"The server stopped sending the world: {stalled}");
            if (Failure == null && hello != null && Stopwatch.GetTimestamp() - lastProbe >= ProbeInterval.TotalSeconds * Stopwatch.Frequency) Probe();
        }

        // The seat is given up for good; the status that follows says Gone.
        public void Leave()
        {
            if (link == null || !connected || Failure != null) return;
            Send(C3MatchLeaveCodec.Packet(new C3MatchLeave(credential)));
        }

        // The departed host stops its server (C3MatchStopServer); the match
        // ending closes this connection with MatchEnded.
        public void StopServer()
        {
            if (link == null || !connected || Failure != null) return;
            Send(C3MatchStopServerCodec.Packet(new C3MatchStopServer(credential)));
        }

        // Once the server answered; a seat without a world ends the connection.
        public void RequestWorld()
        {
            if (link == null || hello == null || Failure != null || worldAsked) return;
            worldAsked = true;
            worldReceiver.Want(transfer => Send(C3MatchWorldTransfer.Request(new C3MatchWorldRequest(credential, transfer))));
        }

        public byte[] TakeWorld()
        {
            byte[] world = World ?? throw new InvalidOperationException("The world has not arrived.");
            World = null;
            return world;
        }

        // Hands the connection to the client that adopts it, with what the
        // server said that the client has to hear.
        internal (C3GnsLink Link, uint Connection, IReadOnlyList<byte[]> Said) Promote()
        {
            if (!CanPromote)
            {
                throw new InvalidOperationException(Failure ?? "The match server has not answered yet.");
            }

            C3GnsLink adopted = link!;
            link = null;
            List<byte[]> said = new() { hello! };
            if (paused != null) said.Add(paused);
            if (speed != null) said.Add(speed);
            return (adopted, connection, said);
        }

        public void Dispose()
        {
            worldReceiver.Dispose();
            if (link == null) return;
            link.Close(connection, linger: true);
            link.Dispose();
            link = null;
        }

        private void Receive(byte[] packet)
        {
            C3NetworkPacketKind kind = C3NetworkProtocol.ReadHeader(packet);
            C3WireReader reader = new(packet.AsSpan(C3NetworkProtocol.HeaderSize).ToArray());
            switch (kind)
            {
                case C3NetworkPacketKind.MatchServerHello:
                {
                    // A strict build plays no other protocol (C3JoinCheck).
                    int serverProtocol = C3ServerHelloCodec.ReadProtocol(packet.AsSpan(C3NetworkProtocol.HeaderSize).ToArray());
                    if (serverProtocol != C3NetworkProtocol.Version)
                    {
                        UnityEngine.Debug.LogWarning(
                            $"C3 pre-join: match server uses protocol {serverProtocol}; this build uses {C3NetworkProtocol.Version}.");
                        if (C3JoinCheck.Refuses(serverProtocol, C3NetworkProtocol.Version, StrictProtocol))
                        {
                            Rejection = C3JoinRejectReason.BuildMismatch;
                            End(C3JoinRejection.Describe(C3JoinRejectReason.BuildMismatch));
                            break;
                        }
                    }

                    Hello = C3ServerHelloCodec.Unmarshal(ref reader);
                    hello = packet;
                    Probe();
                    break;
                }
                case C3NetworkPacketKind.MatchSetPaused:
                    C3SetPausedCodec.Unmarshal(ref reader);
                    paused = packet;
                    break;
                case C3NetworkPacketKind.MatchSpeedChanged:
                    C3SpeedChangedCodec.Unmarshal(ref reader);
                    speed = packet;
                    break;
                case C3NetworkPacketKind.MatchStatus:
                    Status = C3MatchStatusCodec.Unmarshal(ref reader);
                    Changed?.Invoke();
                    break;
                case C3NetworkPacketKind.MatchEnded:
                    MatchOver = true;
                    End(C3MatchEndedCodec.Unmarshal(ref reader).Reason);
                    break;
                case C3NetworkPacketKind.MatchJoinRejected:
                    Rejection = C3JoinRejectedCodec.Unmarshal(ref reader).Reason;
                    End(C3JoinRejection.Describe(Rejection.Value));
                    break;
            }
        }

        private void ReceiveWorld(ReadOnlySpan<byte> message)
        {
            if (worldReceiver.Receive(message) is { } arrived)
            {
                World = arrived.Bytes;
                Changed?.Invoke();
            }
            else if (worldReceiver.Failure is { } failure)
            {
                End($"The server sent a malformed world: {failure}");
            }
        }

        private void Probe()
        {
            lastProbe = Stopwatch.GetTimestamp();
            Send(C3MatchProbeCodec.Packet(new C3MatchProbe(credential)));
        }

        private void Send(byte[] packet) => link!.Send(connection, C3NetworkChannels.Control, true, packet, packet.Length);

        private void End(string reason)
        {
            if (Failure != null) return;
            Failure = reason;
            link?.Close(connection, linger: false);
            Changed?.Invoke();
        }
    }
}
