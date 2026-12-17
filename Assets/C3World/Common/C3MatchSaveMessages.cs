// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Security.Cryptography;
using Unity.Collections;

namespace C3World
{
    // A save or replay made on the match server and downloaded: a player asks the server to save, the server
    // answers with a size estimate and an opaque offer token, and the client
    // asks for the export on the match connection's transfer lane.

    // Client to server: save the match under this name and offer the saved
    // file. A player the match's download rules do not allow is refused.
    public readonly struct C3SaveRequest
    {
        public C3SaveRequest(string name, bool replay = false, uint request = 0)
        {
            Name = name ?? string.Empty;
            Replay = replay;
            Request = request;
        }

        public string Name { get; }
        // The replay alone: a copy without the checkpoint.
        public bool Replay { get; }
        public uint Request { get; }
    }

    public enum C3SaveReadyStatus : byte
    {
        Ready = 0,
        // The requester may not save this match.
        Refused = 1,
        // The server could not write the save or its file.
        Failed = 2,
        // The server is still making another save.
        Busy = 3
    }

    // Server to client: the export offer and the tick it captures, or why
    // the download cannot start.
    public readonly struct C3SaveReady
    {
        public C3SaveReady(C3SaveReadyStatus status, ulong snapshotTick = 0, long size = 0, byte[]? digest = null, uint request = 0)
        {
            Status = status;
            SnapshotTick = snapshotTick;
            Size = size;
            Digest = digest ?? Array.Empty<byte>();
            Request = request;
        }

        public C3SaveReadyStatus Status { get; }
        public ulong SnapshotTick { get; }
        public long Size { get; }
        public byte[] Digest { get; }
        public uint Request { get; }
    }

    // Client to server: start the offered export on the transfer lane.
    // Transfer zero cancels, including while the offer is being prepared.
    public readonly struct C3SaveWanted
    {
        public C3SaveWanted(byte[] digest, uint transfer, uint request = 0)
        {
            Digest = digest;
            Transfer = transfer;
            Request = request;
        }

        public byte[] Digest { get; }
        public uint Transfer { get; }
        public uint Request { get; }
    }

    internal static class C3MatchSaveCodec
    {
        public const int MaximumNameBytes = C3FlushRecordingCodec.MaximumNameBytes;
        public const int DigestBytes = 32;
        internal static byte[] PendingOffer => new byte[DigestBytes];

        internal static byte[] NewOffer()
        {
            byte[] token = new byte[DigestBytes];
            RandomNumberGenerator.Fill(token);
            return token;
        }

        public static byte[] Request(in C3SaveRequest message) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MatchSaveRequest, message, static (in C3SaveRequest m, ref C3WireWriter writer) =>
            {
                writer.WriteClippedString(m.Name, MaximumNameBytes);
                writer.WriteBoolean(m.Replay);
                writer.WriteVarUInt32(m.Request);
            });

        public static C3SaveRequest UnmarshalRequest(ref C3WireReader reader)
        {
            string name = reader.ReadString(MaximumNameBytes);
            bool replay = reader.ReadBoolean();
            uint request = reader.ReadVarUInt32();
            reader.EnsureComplete();
            return new C3SaveRequest(name, replay, request);
        }

        public static byte[] Ready(in C3SaveReady message)
        {
            if (message.Status == C3SaveReadyStatus.Ready && (message.Size <= 0 || message.Digest.Length != DigestBytes))
                throw new ArgumentException("A ready save names its size estimate and offer token.", nameof(message));
            return C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchSaveReady, message,
                static (in C3SaveReady m, ref C3WireWriter writer) =>
                {
                    writer.WriteByte((byte)m.Status);
                    writer.WriteVarUInt32(m.Request);
                    if (m.Status != C3SaveReadyStatus.Ready) return;
                    writer.WriteVarUInt64(m.SnapshotTick);
                    writer.WriteVarUInt64((ulong)m.Size);
                    writer.WriteBytes(m.Digest);
                }, 64);
        }

        public static C3SaveReady UnmarshalReady(ref C3WireReader reader)
        {
            C3SaveReadyStatus status = reader.ReadEnum<C3SaveReadyStatus>("save status");
            uint request = reader.ReadVarUInt32();
            if (status != C3SaveReadyStatus.Ready)
            {
                reader.EnsureComplete();
                return new C3SaveReady(status, request: request);
            }

            ulong tick = reader.ReadVarUInt64();
            ulong size = reader.ReadVarUInt64();
            byte[] digest = reader.ReadBytes(DigestBytes);
            reader.EnsureComplete();
            if (size == 0 || size > long.MaxValue) throw new C3WireFormatException("The save's size is out of range.");
            return new C3SaveReady(C3SaveReadyStatus.Ready, tick, (long)size, digest, request);
        }

        public static byte[] Wanted(in C3SaveWanted message)
        {
            if (message.Digest.Length != DigestBytes) throw new ArgumentException("A digest is 32 bytes.", nameof(message));
            return C3NetworkProtocol.Packet(C3NetworkPacketKind.MatchSaveWanted, message,
                static (in C3SaveWanted m, ref C3WireWriter writer) =>
                {
                    writer.WriteBytes(m.Digest);
                    writer.WriteVarUInt32(m.Transfer);
                    writer.WriteVarUInt32(m.Request);
                }, 48);
        }

        public static C3SaveWanted UnmarshalWanted(ref C3WireReader reader)
        {
            byte[] digest = reader.ReadBytes(DigestBytes);
            uint transfer = reader.ReadVarUInt32();
            uint request = reader.ReadVarUInt32();
            reader.EnsureComplete();
            return new C3SaveWanted(digest, transfer, request);
        }
    }
}
