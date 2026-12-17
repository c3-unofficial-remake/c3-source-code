// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using C3Net;
using C3Runtime;

namespace C3World
{
    public static class C3SpectatorRejection
    {
        public static string Key(C3SpectatorRejectReason reason) => reason switch
        {
            C3SpectatorRejectReason.Disabled => "ui.spectator.rejected.disabled",
            C3SpectatorRejectReason.WrongPassword => "ui.spectator.rejected.wrong_password",
            C3SpectatorRejectReason.Full => "ui.spectator.rejected.full",
            C3SpectatorRejectReason.BuildMismatch => "ui.spectator.rejected.build_mismatch",
            C3SpectatorRejectReason.Kicked => "ui.spectator.rejected.kicked",
            _ => "ui.spectator.rejected.unavailable"
        };

        public static string Describe(C3SpectatorRejectReason reason) => reason switch
        {
            C3SpectatorRejectReason.Disabled => "This match does not allow external spectators.",
            C3SpectatorRejectReason.WrongPassword => "Wrong password.",
            C3SpectatorRejectReason.Full => "The match has reached its spectator limit.",
            C3SpectatorRejectReason.BuildMismatch => "This match runs a different game version.",
            C3SpectatorRejectReason.Kicked => "The host removed you from the broadcast.",
            _ => "The match broadcast is not available."
        };
    }

    // Connects to a running match server as an external delayed spectator:
    // fetches the starting world, streams recording chunks from the nearest
    // checkpoint before now - delay, handles seek refusals and relays isolated
    // spectator chat. The owner calls Update every frame.
    public sealed class C3SpectatorStreamClient : IDisposable
    {
        private const int MaximumChunkStallRetries = 3;
        private readonly string name;
        private readonly string password;
        private readonly List<C3LinkEvent> events = new();
        private readonly List<C3LinkMessage> messages = new();
        private readonly Queue<C3SpectatorChunk> chunks = new();
        // The match's end countdowns, each a MatchEndsIn payload, for the
        // watch's client to show as a player's does.
        private readonly Queue<byte[]> endCountdowns = new();
        private IC3NetworkLink? link;
        private readonly uint connection;
        private bool connected;
        private bool joinSent;
        private bool worldAsked;
        private readonly C3TransferReceiver worldReceiver;
        private readonly C3TransferReceiver chunkReceiver;
        private uint currentRequestId;
        private bool streamRequested;
        private ulong lastRequestedTarget;
        private bool receivedBootstrap;
        private ulong highestReceivedTick;
        private double lastChunkProgressAt;
        private int chunkStallRetries;

        public C3SpectatorStreamClient(NetworkConnectEndpoint endpoint, string name, string password = "",
            C3PeerSignals? signals = null)
            : this(endpoint, name, password, signals, networkLink: null)
        {
        }

        internal C3SpectatorStreamClient(NetworkConnectEndpoint endpoint, string name, string password,
            C3PeerSignals? signals, IC3NetworkLink? networkLink)
        {
            this.name = string.IsNullOrWhiteSpace(name) ? C3MatchRoster.DefaultPlayerName : name.Trim();
            this.password = password ?? string.Empty;
            worldReceiver = new C3TransferReceiver(C3TransferKind.MatchWorld, C3MatchWorldTransfer.MaximumBytes, asks: 1,
                (message, length) => link?.Send(connection, C3NetworkTransportSystem.TransferLane, true, message,
                    length) == true);
            chunkReceiver = new C3TransferReceiver(C3TransferKind.SpectatorChunk,
                C3SpectatorStreamProtocol.MaximumChunkCompressedBytes + 1024, asks: 0,
                (message, length) => link?.Send(connection, C3NetworkTransportSystem.TransferLane, true, message,
                    length) == true);
            chunkReceiver.Want(null);

            link = networkLink ?? new C3GnsLink(C3NetworkTransportSystem.LanePriorities,
                C3NetworkTransportSystem.LaneWeights, signals);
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

        internal Func<double> Clock { get; set; } = () =>
            Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        internal double ChunkStallSeconds { get; set; } = 15.0;
        internal bool StrictProtocol { get; set; } = C3Build.Strict;
        internal int ChunkStallRetries => chunkStallRetries;

        public bool IsAccepted { get; private set; }
        public uint DelaySeconds { get; private set; }
        public ushort TicksPerSecond { get; private set; } = 20;
        public ulong AllowedTick { get; private set; }
        public bool MatchEnded { get; private set; }
        internal C3MatchMeta? Meta { get; private set; }
        public ulong[] CheckpointTicks { get; private set; } = Array.Empty<ulong>();
        public C3SpectatorRejectReason? Rejection { get; private set; }
        public string? Failure { get; private set; }
        public byte[]? World { get; private set; }

        public event Action? Changed;
        public event Action<C3SpectatorChat>? ChatReceived;
        internal event Action<uint, ulong>? SeekRejected;

        public void Update()
        {
            if (link == null || Failure != null) return;
            events.Clear();
            link.Poll(events);
            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind == C3LinkEventKind.Connected && linkEvent.Connection == connection)
                {
                    connected = true;
                }
            }

            messages.Clear();
            link.Receive(messages);
            foreach (C3LinkMessage message in messages)
            {
                if (link == null) return;
                if (message.Connection != connection || Failure != null) continue;
                ReadOnlySpan<byte> bytes = link.Bytes(message);
                if (message.Lane == C3NetworkTransportSystem.TransferLane)
                {
                    ReceiveTransfer(bytes);
                    continue;
                }

                if (C3NetworkBatch.IsBatch(bytes)) continue;
                try
                {
                    Receive(bytes.ToArray());
                }
                catch (C3WireFormatException exception)
                {
                    End($"The server sent a malformed spectator packet: {exception.Message}");
                }
            }

            if (link == null || Failure != null) return;
            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind == C3LinkEventKind.Closed && linkEvent.Connection == connection)
                {
                    End(linkEvent.Reason);
                }
            }

            if (Failure != null) return;
            worldReceiver.Update();
            if (worldReceiver.Failure is { } worldStalled)
            {
                End($"The server stopped sending the world: {worldStalled}");
                return;
            }

            chunkReceiver.Update();
            bool partialStalled = chunkReceiver.Size > 0 && chunkReceiver.Received < chunkReceiver.Size &&
                lastChunkProgressAt > 0 && Clock() - lastChunkProgressAt >= ChunkStallSeconds;
            if (chunkReceiver.Failure != null || partialStalled)
            {
                HandleChunkStall(chunkReceiver.Failure ?? "chunk transfer stalled");
            }
        }

        public void RequestWorld()
        {
            if (link == null || !IsAccepted || Failure != null || worldAsked) return;
            worldAsked = true;
            worldReceiver.Want(transfer => Send(C3SpectatorWorldRequestCodec.Packet(new C3SpectatorWorldRequest(transfer))));
        }

        public byte[] TakeWorld()
        {
            byte[] world = World ?? throw new InvalidOperationException("The world has not arrived.");
            World = null;
            return world;
        }

        internal uint RequestStream(ulong targetTick, bool includeBootstrap)
        {
            if (link == null || !IsAccepted || Failure != null) return 0;
            currentRequestId++;
            if (currentRequestId == 0) currentRequestId = 1;
            streamRequested = true;
            lastRequestedTarget = targetTick;
            chunks.Clear();
            // Drop any partial transfer from the superseded stream so the next chunk's
            // transfer id is accepted immediately instead of stalling on the old id.
            chunkReceiver.Want(null);
            lastChunkProgressAt = 0;
            Send(C3SpectatorStreamRequestCodec.Packet(
                new C3SpectatorStreamRequest(currentRequestId, targetTick, includeBootstrap)));
            return currentRequestId;
        }

        internal bool TryTakeChunk(out C3SpectatorChunk chunk)
        {
            if (chunks.Count > 0)
            {
                chunk = chunks.Dequeue();
                return true;
            }
            chunk = default;
            return false;
        }

        internal bool TryTakeEndCountdown(out byte[] payload) => endCountdowns.TryDequeue(out payload!);

        public void SendChat(string text)
        {
            if (link == null || !IsAccepted || Failure != null) return;
            string trimmed = text?.Trim() ?? string.Empty;
            if (trimmed.Length == 0) return;
            Send(C3SpectatorChatCodec.SendPacket(new C3SpectatorChatSend(trimmed)));
        }

        public void Dispose()
        {
            worldReceiver.Dispose();
            chunkReceiver.Dispose();
            if (link == null) return;
            link.Close(connection, linger: true);
            link.Dispose();
            link = null;
        }

        private void HandleChunkStall(string reason)
        {
            if (!streamRequested || MatchEnded || chunkStallRetries >= MaximumChunkStallRetries)
            {
                End($"The spectator stream failed: {reason}");
                return;
            }

            chunkStallRetries++;
            ulong retryTarget = highestReceivedTick > 0 ? highestReceivedTick : lastRequestedTarget;
            RequestStream(retryTarget, includeBootstrap: !receivedBootstrap);
        }

        private void Receive(byte[] packet)
        {
            C3NetworkPacketKind kind = C3NetworkProtocol.ReadHeader(packet);
            byte[] payload = packet.AsSpan(C3NetworkProtocol.HeaderSize).ToArray();
            C3WireReader reader = new(payload);
            switch (kind)
            {
                case C3NetworkPacketKind.MatchServerHello:
                {
                    int serverProtocol = C3ServerHelloCodec.ReadProtocol(payload);
                    if (serverProtocol != C3NetworkProtocol.Version)
                    {
                        UnityEngine.Debug.LogWarning(
                            $"C3 spectator: match server uses protocol {serverProtocol}; this build uses {C3NetworkProtocol.Version}.");
                        if (C3JoinCheck.Refuses(serverProtocol, C3NetworkProtocol.Version, StrictProtocol))
                        {
                            Rejection = C3SpectatorRejectReason.BuildMismatch;
                            End(C3SpectatorRejection.Describe(C3SpectatorRejectReason.BuildMismatch));
                            break;
                        }
                    }
                    C3ServerHelloCodec.Unmarshal(ref reader);
                    if (!joinSent)
                    {
                        joinSent = true;
                        Send(C3SpectatorJoinCodec.Packet(new C3SpectatorJoin(C3NetworkProtocol.Version, C3Build.Version, name, password)));
                    }
                    break;
                }
                case C3NetworkPacketKind.SpectatorAccepted:
                {
                    C3SpectatorAccepted accepted = C3SpectatorAcceptedCodec.Unmarshal(ref reader);
                    C3MatchMeta meta;
                    try { meta = C3MatchMeta.FromJson(accepted.MetaJson); }
                    catch (InvalidDataException exception)
                    {
                        End($"The server sent invalid match metadata: {exception.Message}");
                        break;
                    }

                    IsAccepted = true;
                    DelaySeconds = accepted.DelaySeconds;
                    TicksPerSecond = accepted.TicksPerSecond;
                    AllowedTick = accepted.AllowedTick;
                    MatchEnded = accepted.MatchEnded;
                    Meta = meta;
                    CheckpointTicks = accepted.CheckpointTicks;
                    Changed?.Invoke();
                    break;
                }
                case C3NetworkPacketKind.SpectatorRejected:
                {
                    C3SpectatorRejected rejected = C3SpectatorRejectedCodec.Unmarshal(ref reader);
                    Rejection = rejected.Reason;
                    End(C3SpectatorRejection.Describe(rejected.Reason));
                    break;
                }
                case C3NetworkPacketKind.SpectatorStatus:
                {
                    C3SpectatorStatus status = C3SpectatorStatusCodec.Unmarshal(ref reader);
                    AllowedTick = Math.Max(AllowedTick, status.AllowedTick);
                    MatchEnded |= status.MatchEnded;
                    CheckpointTicks = status.CheckpointTicks;
                    Changed?.Invoke();
                    break;
                }
                case C3NetworkPacketKind.SpectatorSeekRejected:
                {
                    C3SpectatorSeekRejected rejected = C3SpectatorSeekRejectedCodec.Unmarshal(ref reader);
                    AllowedTick = rejected.AllowedTick;
                    SeekRejected?.Invoke(rejected.RequestId, rejected.AllowedTick);
                    break;
                }
                case C3NetworkPacketKind.SpectatorChat:
                {
                    C3SpectatorChat chat = C3SpectatorChatCodec.UnmarshalChat(ref reader);
                    ChatReceived?.Invoke(chat);
                    break;
                }
                case C3NetworkPacketKind.MatchEndsIn:
                    C3MatchEndsInCodec.Unmarshal(ref reader);
                    endCountdowns.Enqueue(payload);
                    break;
                case C3NetworkPacketKind.MatchEnded:
                {
                    MatchEnded = true;
                    End(C3MatchEndedCodec.Unmarshal(ref reader).Reason);
                    break;
                }
                case C3NetworkPacketKind.MatchJoinRejected:
                {
                    C3JoinRejectReason reason = C3JoinRejectedCodec.Unmarshal(ref reader).Reason;
                    Rejection = reason == C3JoinRejectReason.BuildMismatch
                        ? C3SpectatorRejectReason.BuildMismatch
                        : C3SpectatorRejectReason.Full;
                    End(C3JoinRejection.Describe(reason));
                    break;
                }
            }
        }

        private void ReceiveTransfer(ReadOnlySpan<byte> message)
        {
            if (worldReceiver.Receive(message) is { } arrivedWorld)
            {
                World = arrivedWorld.Bytes;
                Changed?.Invoke();
                return;
            }
            if (worldReceiver.Failure is { } worldFailure)
            {
                End($"The server sent a malformed world: {worldFailure}");
                return;
            }

            long beforeReceived = chunkReceiver.Received;
            long beforeSize = chunkReceiver.Size;
            if (chunkReceiver.Receive(message) is { } arrivedChunk)
            {
                // Rearm for the next chunk in the live stream immediately.
                chunkReceiver.Want(null);
                lastChunkProgressAt = 0;
                chunkStallRetries = 0;
                if (arrivedChunk.Bytes == null) return;
                try
                {
                    C3SpectatorChunk chunk = C3SpectatorChunkCodec.Unpack(arrivedChunk.Bytes);
                    if (chunk.RequestId == currentRequestId)
                    {
                        if (chunk.Kind == C3SpectatorChunkKind.Bootstrap) receivedBootstrap = true;
                        else highestReceivedTick = Math.Max(highestReceivedTick, chunk.Tick);
                        chunks.Enqueue(chunk);
                        Changed?.Invoke();
                    }
                }
                catch (Exception exception) when (exception is C3WireFormatException or InvalidDataException)
                {
                    End($"The server sent a malformed spectator chunk: {exception.Message}");
                }
            }
            else if (chunkReceiver.Failure is { } chunkFailure)
            {
                HandleChunkStall(chunkFailure);
            }
            else if (chunkReceiver.Size != beforeSize || chunkReceiver.Received != beforeReceived)
            {
                lastChunkProgressAt = Clock();
            }
        }

        private void Send(byte[] packet)
        {
            if (link == null || (!connected && !joinSent)) return;
            link.Send(connection, C3NetworkChannels.Control, true, packet, packet.Length);
        }

        private void End(string reason)
        {
            if (Failure != null) return;
            Failure = reason;
            link?.Close(connection, linger: false);
            Changed?.Invoke();
        }
    }
}
