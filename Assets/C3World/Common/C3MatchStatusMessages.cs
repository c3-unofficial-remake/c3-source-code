// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;

namespace C3World
{
    // A pre-join connection: one that watches the match's status without
    // joining, and may join or leave over the same connection.

    // Client to server after ServerHello, and again to stay connected. With
    // a credential the status also tells that player's seat.
    public readonly struct C3MatchProbe
    {
        public C3MatchProbe(C3JoinCredential credential)
        {
            Credential = credential;
        }

        // Invalid for public status only.
        public C3JoinCredential Credential { get; }
    }

    // Client to server: the credential's player leaves the match for good.
    // The server releases its seat and stops waiting for it.
    public readonly struct C3MatchLeave
    {
        public C3MatchLeave(C3JoinCredential credential)
        {
            Credential = credential;
        }

        public C3JoinCredential Credential { get; }
    }

    // Client to server, from a pre-join connection or a joined one: the
    // credential's player, the host whose process left the server playing on
    // without it, stops that server. The match ends for everyone; any other
    // credential is refused.
    public readonly struct C3MatchStopServer
    {
        public C3MatchStopServer(C3JoinCredential credential)
        {
            Credential = credential;
        }

        public C3JoinCredential Credential { get; }
    }

    public enum C3MatchSeat : byte
    {
        // The probe presented no credential.
        Unknown = 0,
        // The seat waits for its player.
        Free = 1,
        // A connection plays it; a join takes it over.
        Taken = 2,
        // No seat has the credential: it never had one, or its player left.
        Gone = 3
    }

    // Server to a pre-join connection, at once and then about once a second.
    // A match that ends closes the connection with MatchEnded instead.
    public readonly struct C3MatchStatus
    {
        public C3MatchStatus(uint gameSeconds, bool paused, bool waitingForPlayers, int players, int connected,
            C3MatchSeat seat, bool mayStopServer = false)
        {
            GameSeconds = gameSeconds;
            Paused = paused;
            WaitingForPlayers = waitingForPlayers;
            Players = players;
            Connected = connected;
            Seat = seat;
            MayStopServer = mayStopServer;
        }

        // Simulated time since the match's first tick.
        public uint GameSeconds { get; }
        public bool Paused { get; }
        public bool WaitingForPlayers { get; }

        // Roster players, and how many of them a connection plays.
        public int Players { get; }
        public int Connected { get; }
        public C3MatchSeat Seat { get; }

        // The presented credential may stop the server (C3MatchStopServer).
        public bool MayStopServer { get; }
    }

    internal static class C3MatchProbeCodec
    {
        public static byte[] Packet(in C3MatchProbe message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchProbe, message, static (in C3MatchProbe m, ref C3WireWriter writer) =>
            {
                writer.WriteBoolean(m.Credential.IsValid);
                if (m.Credential.IsValid) writer.WriteBytes(m.Credential.ToBytes());
            }, 24);

        public static C3MatchProbe Unmarshal(ref C3WireReader reader)
        {
            C3JoinCredential credential = reader.ReadBoolean()
                ? C3JoinCredential.FromBytes(reader.ReadBytes(C3JoinCredential.ByteCount))
                : default;
            reader.EnsureComplete();
            return new C3MatchProbe(credential);
        }
    }

    internal static class C3MatchLeaveCodec
    {
        public static byte[] Packet(in C3MatchLeave message)
        {
            if (!message.Credential.IsValid) throw new ArgumentException("A leave names a credential.", nameof(message));
            return C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchLeave, message,
                static (in C3MatchLeave m, ref C3WireWriter writer) => writer.WriteBytes(m.Credential.ToBytes()), 24);
        }

        public static C3MatchLeave Unmarshal(ref C3WireReader reader)
        {
            C3JoinCredential credential = C3JoinCredential.FromBytes(reader.ReadBytes(C3JoinCredential.ByteCount));
            reader.EnsureComplete();
            if (!credential.IsValid) throw new C3WireFormatException("The leave's credential is empty.");
            return new C3MatchLeave(credential);
        }
    }

    internal static class C3MatchStopServerCodec
    {
        public static byte[] Packet(in C3MatchStopServer message)
        {
            if (!message.Credential.IsValid) throw new ArgumentException("A stop names a credential.", nameof(message));
            return C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchStopServer, message,
                static (in C3MatchStopServer m, ref C3WireWriter writer) => writer.WriteBytes(m.Credential.ToBytes()), 24);
        }

        public static C3MatchStopServer Unmarshal(ref C3WireReader reader)
        {
            C3JoinCredential credential = C3JoinCredential.FromBytes(reader.ReadBytes(C3JoinCredential.ByteCount));
            reader.EnsureComplete();
            if (!credential.IsValid) throw new C3WireFormatException("The stop's credential is empty.");
            return new C3MatchStopServer(credential);
        }
    }

    // Pre-join: a saved match's starting world. The
    // request names a credential and the transfer id the world comes under
    // (C3Transfer); a credential without a seat is rejected.
    internal readonly struct C3MatchWorldRequest
    {
        public C3MatchWorldRequest(C3JoinCredential credential, uint transfer)
        {
            Credential = credential;
            Transfer = transfer;
        }

        public C3JoinCredential Credential { get; }
        public uint Transfer { get; }
    }

    internal static class C3MatchWorldTransfer
    {
        public const int MaximumBytes = 256 * 1024 * 1024;

        public static byte[] Request(in C3MatchWorldRequest request) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchWorldRequest, request,
            static (in C3MatchWorldRequest m, ref C3WireWriter writer) =>
            {
                writer.WriteBytes(m.Credential.ToBytes());
                writer.WriteVarUInt32(m.Transfer);
            }, C3JoinCredential.ByteCount + 8);

        public static C3MatchWorldRequest ReadRequest(ref C3WireReader reader)
        {
            C3JoinCredential credential = C3JoinCredential.FromBytes(reader.ReadBytes(C3JoinCredential.ByteCount));
            uint transfer = reader.ReadVarUInt32();
            reader.EnsureComplete();
            return new C3MatchWorldRequest(credential, transfer);
        }
    }

    internal static class C3TickStatisticsCodec
    {
        public static byte[] Packet(string readout) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchTickStatistics, readout,
            static (in string m, ref C3WireWriter writer) => writer.WriteString(m), 512);

        public static string Read(ref C3WireReader reader)
        {
            string readout = reader.ReadString(1024);
            reader.EnsureComplete();
            return readout;
        }
    }

    internal static class C3MatchStatusCodec
    {
        public static byte[] Packet(in C3MatchStatus message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchStatus, message, static (in C3MatchStatus m, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt32(m.GameSeconds);
                writer.WriteBoolean(m.Paused);
                writer.WriteBoolean(m.WaitingForPlayers);
                writer.WriteVarUInt32(checked((uint)m.Players));
                writer.WriteVarUInt32(checked((uint)m.Connected));
                writer.WriteByte((byte)m.Seat);
                writer.WriteBoolean(m.MayStopServer);
            }, 16);

        public static C3MatchStatus Unmarshal(ref C3WireReader reader)
        {
            uint seconds = reader.ReadVarUInt32();
            bool paused = reader.ReadBoolean();
            bool waiting = reader.ReadBoolean();
            uint players = reader.ReadVarUInt32();
            uint connected = reader.ReadVarUInt32();
            C3MatchSeat seat = reader.ReadEnum<C3MatchSeat>("match seat");
            bool mayStopServer = reader.ReadBoolean();
            reader.EnsureComplete();
            if (players > C3RosterCodec.MaximumPlayers || connected > players)
                throw new C3WireFormatException("The match status is invalid.");

            return new C3MatchStatus(seconds, paused, waiting, (int)players, (int)connected, seat, mayStopServer);
        }
    }
}
