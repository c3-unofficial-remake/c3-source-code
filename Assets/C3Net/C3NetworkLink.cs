// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Net
{
    internal enum C3LinkEventKind : byte
    {
        Connected,
        // The peer closed the connection or it failed; the owner closes the
        // handle with Close.
        Closed
    }

    internal readonly struct C3LinkEvent
    {
        public C3LinkEvent(uint connection, C3LinkEventKind kind, string reason)
        {
            Connection = connection;
            Kind = kind;
            Reason = reason;
        }

        public uint Connection { get; }
        public C3LinkEventKind Kind { get; }
        public string Reason { get; }
    }

    // A received message: its bytes are Bytes(message) until the next Receive.
    internal readonly struct C3LinkMessage
    {
        public C3LinkMessage(uint connection, int lane, int offset, int length)
        {
            Connection = connection;
            Lane = lane;
            Offset = offset;
            Length = length;
        }

        public uint Connection { get; }
        public int Lane { get; }
        public int Offset { get; }
        public int Length { get; }
    }

    public struct C3LinkStats
    {
        public int PingMilliseconds;
        public float QualityLocal;
        public float QualityRemote;
        public float OutBytesPerSecond;
        public float InBytesPerSecond;
        public float OutPacketsPerSecond;
        public float InPacketsPerSecond;
        public int SendRateBytesPerSecond;
        public int PendingReliableBytes;
        public int PendingUnreliableBytes;
        public int SentUnackedReliableBytes;
        // How long a message queued now would wait before it is sent.
        public long QueueTimeMicroseconds;
    }

    // The wire under the C3 transport: connections, lanes and messages. One link
    // owns the connections of one endpoint (a match server or client, a lobby
    // host or client). Not thread-safe: everything runs on the owner's thread.
    internal interface IC3NetworkLink : IDisposable
    {
        // Returns the bound port, which the OS chose when the endpoint's is zero.
        ushort Listen(NetworkListenEndpoint endpoint);

        // Returns the new connection; a Connected or Closed event follows.
        uint Connect(NetworkConnectEndpoint endpoint);

        // False when the connection is gone or its send buffer is full.
        bool Send(uint connection, int lane, bool reliable, byte[] data, int length);

        // Sends what is queued without waiting to batch more.
        void Flush(uint connection);

        // Closes a connection, raising no event; with linger, queued reliable
        // messages are delivered first.
        void Close(uint connection, bool linger);

        // Status changes since the last poll.
        void Poll(List<C3LinkEvent> events);

        // Messages received since the last call, in arrival order per lane.
        void Receive(List<C3LinkMessage> messages);

        ReadOnlySpan<byte> Bytes(in C3LinkMessage message);

        bool TryGetStats(uint connection, out C3LinkStats stats);

        // Bounds the connection's send rate from now on (equal bounds fix
        // it); false when the connection is gone or the link sets none.
        bool SetSendRate(uint connection, int minBytesPerSecond, int maxBytesPerSecond);
    }
}
