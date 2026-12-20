// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Text;
using C3Runtime;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Burst;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3World
{
    public sealed class C3WireFormatException : Exception
    {
        public C3WireFormatException(string message) : base(message)
        {
        }

        public C3WireFormatException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    // Numbered in blocks of 16, one per group, and additive only. The
    // cross-build handshake keeps its numbers whatever else moves: the
    // server's hello (24), the join (30) and its refusal (32), which a peer
    // of another build must still read. What each kind is, its direction,
    // band and senders, is its descriptor (C3PacketDescriptors).
    internal enum C3NetworkPacketKind : byte
    {
        // Client to server, in batches: commands and reports.
        MoveFormationCommand = 1,
        AttackEntitiesCommand = 2,
        GatherEntitiesCommand = 3,
        CombatEntitiesCommand = 4,
        DeleteEntitiesCommand = 5,
        CreateSquadCommand = 6,
        ConstructBuildingCommand = 7,
        CancelConstructionCommand = 8,
        ProductionCommand = 9,
        ResearchCommand = 10,
        MarketTradeCommand = 11,
        ResourceTransferCommand = 12,
        // The client's view of the ground, latest wins.
        CameraView = 13,
        // Client reports stay private to the authority and recorder.
        PlayerViewReport = 14,
        // The bootstrap itself comes on the transfer lane (C3Transfer).
        ReplicaBootstrapReady = 15,

        // The match session, out of band: the join handshake, the roster,
        // the start hold, the end and pre-join connections.
        MatchJoinAccepted = 16,
        MatchRosterChanged = 17,
        MatchLoading = 18,
        MatchLoaded = 19,
        // A hosted room's decided match ends after its grace.
        MatchEndsIn = 20,
        MatchEnded = 21,
        MatchShutdown = 22,
        // The departed host stops the server its process left playing on.
        MatchStopServer = 23,
        MatchServerHello = 24,
        MatchProbe = 25,
        MatchStatus = 26,
        MatchLeave = 27,
        // A saved match's starting world, which comes on the transfer lane.
        MatchWorldRequest = 28,
        MatchTickStatistics = 29,
        MatchJoin = 30,
        // A command's reply or failure, to the client that typed it.
        MatchCommandReply = 31,

        // Match control, out of band.
        MatchJoinRejected = 32,
        MatchSetPaused = 33,
        // The server refused a player's pause.
        MatchSetPausedRejected = 34,
        // The server owns the match speed.
        MatchSetSpeed = 35,
        MatchSpeedChanged = 36,
        MatchSetSpeedRejected = 37,
        MatchChatSend = 38,
        MatchChat = 39,
        MatchSurrender = 40,
        MatchResults = 41,
        // The host asks the server to write its replay recording up to now,
        // and the server answers once it has.
        MatchFlushRecording = 42,
        MatchRecordingFlushed = 43,
        // A save made on the match server and downloaded.
        MatchSaveRequest = 44,
        MatchSaveReady = 45,
        MatchSaveWanted = 46,
        // A typed server command, by name with its words (C3CommandSet).
        MatchCommand = 47,

        // Tools: side control, the editor's placement and debug queries.
        ControlSide = 48,
        SideControlled = 49,
        PlaceObject = 50,
        ObjectPlaced = 51,
        PlaceWall = 52,
#if !C3_BUILD_PRODUCTION
        DebugPoseQuery = 53,
        DebugPoseReply = 54,
#endif
        // A world edit, and what every peer gets back (C3WorldEditCodec).
        WorldEdit = 55,
        WorldEdited = 56,
        // The match's recording lost its replay or stopped; out of band.
        MatchRecordingTrouble = 57,
        // A player's ping, and what its team gets.
        MatchPingSend = 58,
        MatchPing = 59,

        // Server to client, in batches: replication and state on the State
        // channel.
        EntitySnapshotBegin = 64,
        EntitySnapshotBatch = 65,
        EntitySnapshotEnd = 66,
        ReplicationFrame = 67,
        // Unit movement keys.
        MovementFrame = 68,
        EventBatch = 69,
        FogRevealed = 70,
        Notification = 71,
        CommandRejected = 72,
        EconomyCommandResult = 73,
        SquadCommandResult = 74,
        ResourceState = 75,
        EconomyState = 76,
        StatisticsState = 77,
        // The shared exchange table.
        MarketRates = 78,
        PlayerScores = 79,

        // The state lane's datagrams and their acks (C3StateDatagram).
        StateDatagram = 80,
        StateAck = 81,
        // Every player's enemy mask.
        Diplomacy = 82,
        // Client to server: entities whose records the client dropped, to
        // be brought up to date (C3ReplicaResync).
        ReplicaResync = 83,

        // External spectator streaming, isolated spectator chat and live
        // player views, out of band.
        SpectatorJoin = 96,
        SpectatorAccepted = 97,
        SpectatorRejected = 98,
        SpectatorWorldRequest = 99,
        SpectatorStreamRequest = 100,
        SpectatorSeekRejected = 101,
        SpectatorStatus = 102,
        SpectatorChatSend = 103,
        SpectatorChat = 104,
        LivePlayerView = 105,
        // Who watches the delayed broadcast, to the players, and the host's
        // administration of external spectators; out of band.
        MatchWatchers = 106,
        MatchSetSpectatorPolicy = 107,
        MatchSpectatorPolicyChanged = 108,
        MatchKickSpectator = 109,
        MatchSpectatorAdminRejected = 110,

        // Mission state, dialogs, camera moves and scripted selection; out of band.
        MissionState = 112,
        MissionDialog = 113,
        MissionDialogReply = 114,
        MissionCameraMove = 115,
        MissionSelection = 116,
        MissionCheckpointLoad = 117,

        // A fact toward a player's achievements, to its clients; out of band.
        AchievementFact = 118
    }

    internal enum C3NetworkDelivery : byte
    {
        ReliableOrdered,
        // Within one link packet, never retransmitted (C3StateDatagram).
        Unreliable
    }

    internal enum C3NetworkTarget : byte
    {
        Server,
        Peer
    }

    internal static class C3NetworkChannels
    {
        public const byte Commands = 0;
        public const byte State = 1;
        public const byte Events = 2;
        public const byte Content = 3;
        public const byte Control = 4;
        public const byte Debug = 5;
        public const int Count = 6;
    }

    public delegate void C3WireMarshaller<T>(in T message, ref C3WireWriter writer);
    public delegate void C3WireWriteAction(ref C3WireWriter writer);
    public delegate T C3WireUnmarshaller<out T>(ref C3WireReader reader);

    // A match packet: the magic, then its kind. The handshake compares
    // C3NetworkProtocol.Version (C3JoinCheck) so hotfixes with the same
    // protocol play together without per-packet versions.
    public static class C3NetworkProtocol
    {
        // Multiplayer wire protocol version shared by lobby, match and
        // spectator handshakes; bump only on incompatible wire changes.
        public const int Version = 5;
        public const byte Magic = 0xC3;
        public const int HeaderSize = 2;
        public const int MaximumPacketBytes = C3NetworkLimits.MaximumMessageBytes;

        internal static byte[] Packet(C3NetworkPacketKind kind) => new[] { Magic, (byte)kind };

        internal static byte[] Packet(C3NetworkPacketKind kind, C3WireWriteAction write, int capacity = 32)
        {
            C3WireWriter writer = new(capacity, Allocator.Temp);
            try
            {
                WriteHeader(ref writer, kind);
                write(ref writer);
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static byte[] Packet<T>(
            C3NetworkPacketKind kind,
            in T message,
            C3WireMarshaller<T> marshal,
            int capacity = 32)
        {
            C3WireWriter writer = new(capacity, Allocator.Temp);
            try
            {
                WriteHeader(ref writer, kind);
                marshal(message, ref writer);
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static void WriteHeader(ref C3WireWriter writer, C3NetworkPacketKind kind)
        {
            writer.WriteByte(Magic);
            writer.WriteByte((byte)kind);
        }

        internal static C3NetworkPacketKind ReadHeader(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < HeaderSize)
            {
                throw new C3WireFormatException("The packet header is truncated.");
            }

            if (packet[0] != Magic)
            {
                throw new C3WireFormatException(
                    "The packet protocol identity is invalid.");
            }

            if (!C3Enums.IsDefined((C3NetworkPacketKind)packet[1]))
            {
                throw new C3WireFormatException("The packet kind is unknown.");
            }

            return (C3NetworkPacketKind)packet[1];
        }

        internal static void WriteVersion(ref C3WireWriter writer, int protocol) =>
            writer.WriteVarUInt32(checked((uint)protocol));

        internal static int ReadVersion(ref C3WireReader reader)
        {
            uint version = reader.ReadVarUInt32();
            if (version > int.MaxValue)
            {
                throw new C3WireFormatException("The protocol version is out of range.");
            }

            return (int)version;
        }
    }

    [InternalBufferCapacity(256)]
    internal struct C3NetworkByte : IBufferElementData
    {
        public byte Value;
    }

    internal struct C3InboundNetworkPacket :
        IComponentData,
        IEnableableComponent
    {
        public C3NetworkPacketKind Kind;
        public Entity SourceConnection;
        public ulong Sequence;
    }

    internal struct C3OutboundNetworkPacket : IComponentData
    {
        public C3NetworkPacketKind Kind;
        public C3NetworkDelivery Delivery;
        public C3NetworkTarget Target;
        public int PeerId;
        public byte Channel;
        public ulong Sequence;
        // Nonzero on packets several connections get with the same payload
        // this tick: the transport compresses them once (C3NetworkBatcher).
        public uint Shared;
    }

    internal struct C3OrderedNetworkPacket
    {
        public Entity Entity;
        public ulong Sequence;
    }

    internal readonly struct C3OrderedNetworkPacketComparer :
        IComparer<C3OrderedNetworkPacket>
    {
        public int Compare(
            C3OrderedNetworkPacket left,
            C3OrderedNetworkPacket right)
        {
            int sequence = left.Sequence.CompareTo(right.Sequence);
            if (sequence != 0)
            {
                return sequence;
            }

            return new C3EntityComparer().Compare(left.Entity, right.Entity);
        }
    }

    internal static class C3NetworkPacketOrdering
    {
        public static NativeArray<C3OrderedNetworkPacket> Inbound(
            EntityQuery query,
            Allocator allocator)
        {
            using NativeArray<Entity> entities =
                query.ToEntityArray(Allocator.Temp);
            using NativeArray<C3InboundNetworkPacket> packets =
                query.ToComponentDataArray<C3InboundNetworkPacket>(
                    Allocator.Temp);
            NativeArray<C3OrderedNetworkPacket> ordered = new(
                entities.Length,
                allocator,
                NativeArrayOptions.UninitializedMemory);
            for (int index = 0; index < ordered.Length; index++)
            {
                ordered[index] = new C3OrderedNetworkPacket
                {
                    Entity = entities[index],
                    Sequence = packets[index].Sequence
                };
            }

            ordered.Sort(new C3OrderedNetworkPacketComparer());
            return ordered;
        }

        public static NativeArray<C3OrderedNetworkPacket> Outbound(
            EntityQuery query,
            Allocator allocator)
        {
            using NativeArray<Entity> entities =
                query.ToEntityArray(Allocator.Temp);
            using NativeArray<C3OutboundNetworkPacket> packets =
                query.ToComponentDataArray<C3OutboundNetworkPacket>(
                    Allocator.Temp);
            NativeArray<C3OrderedNetworkPacket> ordered = new(
                entities.Length,
                allocator,
                NativeArrayOptions.UninitializedMemory);
            for (int index = 0; index < ordered.Length; index++)
            {
                ordered[index] = new C3OrderedNetworkPacket
                {
                    Entity = entities[index],
                    Sequence = packets[index].Sequence
                };
            }

            ordered.Sort(new C3OrderedNetworkPacketComparer());
            return ordered;
        }
    }

    internal struct C3NetworkConnection : IComponentData
    {
        public int PeerId;

        // A server's replay recorder: its peer ids count down from -1
        // (C3NetworkTransportSystem.ConnectRecorder).
        public readonly bool IsRecorder => PeerId < 0;
    }

    internal struct C3NetworkNeedsEntitySnapshot : IComponentData
    {
    }

    internal struct C3NetworkLiveReplication : IComponentData
    {
    }

    internal struct C3NetworkBootstrapSendState : IComponentData
    {
    }

    internal struct C3NetworkAwaitingBootstrap : IComponentData
    {
    }

    internal struct C3ReplicaBootstrapReady : IComponentData
    {
    }

    public struct C3WireWriter : IDisposable
    {
        // Also C3WireReader's: IL2CPP does not keep a ref struct's static
        // reference alive, and a collected encoding sent its calls elsewhere.
        internal static readonly UTF8Encoding Utf8 = new(false, true);
        private NativeList<byte> bytes;

        public C3WireWriter(int initialCapacity, Allocator allocator)
        {
            bytes = new NativeList<byte>(initialCapacity, allocator);
        }

        public readonly bool IsCreated => bytes.IsCreated;
        public readonly int Length => bytes.Length;

        public readonly ReadOnlySpan<byte> AsSpan() => bytes.AsArray().AsReadOnlySpan();

        public void Clear() => bytes.Clear();

        public void Dispose()
        {
            if (bytes.IsCreated)
            {
                bytes.Dispose();
            }
        }

        public void WriteByte(byte value) => bytes.Add(value);

        public void WriteBoolean(bool value) => WriteByte(value ? (byte)1 : (byte)0);

        public void WriteVarUInt32(uint value) => WriteVarUInt64(value);

        public void WriteVarUInt64(ulong value)
        {
            while (value >= 0x80UL)
            {
                bytes.Add((byte)((value & 0x7FUL) | 0x80UL));
                value >>= 7;
            }

            bytes.Add((byte)value);
        }

        // Zigzag: small magnitudes of either sign take few bytes.
        public void WriteVarInt32(int value) =>
            WriteVarUInt64(unchecked((uint)((value << 1) ^ (value >> 31))));

        public void WriteVarInt64(long value) =>
            WriteVarUInt64(unchecked((ulong)((value << 1) ^ (value >> 63))));

        public void WriteFixedUInt16(ushort value)
        {
            bytes.Add((byte)value);
            bytes.Add((byte)(value >> 8));
        }

        public void WriteFixedUInt32(uint value)
        {
            int offset = bytes.Length;
            bytes.ResizeUninitialized(offset + sizeof(uint));
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
            bytes[offset + 2] = (byte)(value >> 16);
            bytes[offset + 3] = (byte)(value >> 24);
        }

        public void WriteInt32(int value) =>
            WriteFixedUInt32(unchecked((uint)value));

        public void WriteFloat(float value) => WriteFixedUInt32(math.asuint(value));

        public void WriteFloat2(float2 value)
        {
            WriteFloat(value.x);
            WriteFloat(value.y);
        }

        public void WriteFloat3(float3 value)
        {
            WriteFloat(value.x);
            WriteFloat(value.y);
            WriteFloat(value.z);
        }

        public void WriteQuaternion(quaternion value)
        {
            WriteFloat(value.value.x);
            WriteFloat(value.value.y);
            WriteFloat(value.value.z);
            WriteFloat(value.value.w);
        }

        public void WriteBytes(ReadOnlySpan<byte> value)
        {
            for (int index = 0; index < value.Length; index++)
            {
                bytes.Add(value[index]);
            }
        }

        public void WriteString(string value)
        {
            byte[] encoded = Utf8.GetBytes(value);
            WriteVarUInt32(checked((uint)encoded.Length));
            WriteBytes(encoded);
        }

        public void WriteClippedString(string value, int maximumBytes) =>
            WriteString(C3WireText.Clip(value, maximumBytes));

        public readonly byte[] ToArray()
        {
            byte[] result = new byte[bytes.Length];
            for (int index = 0; index < bytes.Length; index++)
            {
                result[index] = bytes[index];
            }

            return result;
        }

        internal readonly void CopyTo(DynamicBuffer<C3NetworkByte> destination)
        {
            destination.ResizeUninitialized(bytes.Length);
            destination.AsNativeArray()
                .Reinterpret<byte>()
                .CopyFrom(bytes.AsArray());
        }

        internal readonly NativeArray<byte> AsArray() => bytes.AsArray();

        internal void WriteBytes(NativeArray<byte> value) => bytes.AddRange(value);
    }

    // The layouts of the build that wrote a packet, when they are not this
    // build's; C3.World.Replication reads by them.
    internal abstract class C3WireOlder
    {
    }

    // A span keeps per-byte reads free of NativeArray safety checks; a battle
    // decodes every replicated record through here.
    public ref struct C3WireReader
    {
        private readonly NativeArray<byte> bytes;
        private readonly ReadOnlySpan<byte> span;
        private int offset;

        internal C3WireReader(DynamicBuffer<C3NetworkByte> source)
        {
            bytes = source.AsNativeArray().Reinterpret<byte>();
            span = bytes.AsReadOnlySpan();
            offset = 0;
            Older = null;
        }

        internal C3WireReader(byte[] source) : this(source.AsSpan())
        {
        }

        internal C3WireReader(ReadOnlySpan<byte> source, C3WireOlder? older = null)
        {
            bytes = default;
            span = source;
            offset = 0;
            Older = older;
        }

        // Another build's layouts the generated codecs read this packet in:
        // a replay recorded under them (C3WireOlderLayouts).
        internal C3WireOlder? Older { get; }

        public readonly int RemainingBytes => Length - offset;

        internal readonly int Offset => offset;

        public byte ReadByte()
        {
            if (offset >= Length)
            {
                throw new C3WireFormatException(
                    "The packet ended while reading a byte.");
            }

            return ByteAt(offset++);
        }

        public bool ReadBoolean()
        {
            byte value = ReadByte();
            if (value > 1)
            {
                throw new C3WireFormatException(
                    "The boolean value is invalid.");
            }

            return value != 0;
        }

        public uint ReadVarUInt32()
        {
            ulong value = ReadVarUInt64();
            if (value > uint.MaxValue)
            {
                throw new C3WireFormatException(
                    "The varint does not fit in a uint32.");
            }

            return (uint)value;
        }

        public ulong ReadVarUInt64()
        {
            ulong value = 0;
            for (int byteIndex = 0; byteIndex < 10; byteIndex++)
            {
                byte next = ReadByte();
                if (byteIndex == 9 && next > 1)
                {
                    throw new C3WireFormatException(
                        "The varint does not fit in a uint64.");
                }

                value |= (ulong)(next & 0x7F) << (byteIndex * 7);
                if ((next & 0x80) == 0)
                {
                    return value;
                }
            }

            throw new C3WireFormatException("The varint is malformed.");
        }

        public int ReadVarInt32()
        {
            uint value = ReadVarUInt32();
            return unchecked((int)(value >> 1) ^ -(int)(value & 1));
        }

        public long ReadVarInt64()
        {
            ulong value = ReadVarUInt64();
            return unchecked((long)(value >> 1) ^ -(long)(value & 1));
        }

        public ushort ReadFixedUInt16()
        {
            if (RemainingBytes < sizeof(ushort))
            {
                throw new C3WireFormatException(
                    "The packet ended while reading a uint16.");
            }

            ushort value = (ushort)(ByteAt(offset) | ByteAt(offset + 1) << 8);
            offset += sizeof(ushort);
            return value;
        }

        public uint ReadFixedUInt32()
        {
            if (RemainingBytes < sizeof(uint))
            {
                throw new C3WireFormatException(
                    "The packet ended while reading a uint32.");
            }

            uint value = ByteAt(offset) |
                (uint)ByteAt(offset + 1) << 8 |
                (uint)ByteAt(offset + 2) << 16 |
                (uint)ByteAt(offset + 3) << 24;
            offset += sizeof(uint);
            return value;
        }

        public int ReadInt32() => unchecked((int)ReadFixedUInt32());

        public float ReadFloat() => math.asfloat(ReadFixedUInt32());

        public float2 ReadFloat2() => new(ReadFloat(), ReadFloat());

        public float3 ReadFloat3() => new(ReadFloat(), ReadFloat(), ReadFloat());

        public quaternion ReadQuaternion() => new(
            ReadFloat(),
            ReadFloat(),
            ReadFloat(),
            ReadFloat());

        public byte[] ReadBytes(int count)
        {
            if (count < 0 || count > RemainingBytes)
            {
                throw new C3WireFormatException(
                    "The packet ended while reading bytes.");
            }

            byte[] result = new byte[count];
            for (int index = 0; index < count; index++)
            {
                result[index] = ByteAt(offset++);
            }

            return result;
        }

        internal ReadOnlySpan<byte> ReadSpan(int count)
        {
            if (count < 0 || count > RemainingBytes)
                throw new C3WireFormatException("The packet ended while reading bytes.");
            ReadOnlySpan<byte> result = span.Slice(offset, count);
            offset += count;
            return result;
        }

        public string ReadString(int maximumBytes)
        {
            uint length = ReadVarUInt32();
            if (maximumBytes < 0 || length > maximumBytes ||
                length > RemainingBytes)
            {
                throw new C3WireFormatException(
                    "The UTF-8 string length is invalid.");
            }

            try
            {
                return C3WireWriter.Utf8.GetString(ReadBytes(checked((int)length)));
            }
            catch (DecoderFallbackException exception)
            {
                throw new C3WireFormatException(
                    "The UTF-8 string is invalid.",
                    exception);
            }
        }

        public readonly void EnsureComplete()
        {
            if (offset != Length)
            {
                throw new C3WireFormatException(
                    $"The packet has {Length - offset} trailing bytes.");
            }
        }

        public T ReadEnum<T>(string what) where T : struct, Enum
        {
            object value = Enum.ToObject(typeof(T), ReadByte());
            if (!Enum.IsDefined(typeof(T), value))
            {
                throw new C3WireFormatException($"The {what} is unknown.");
            }

            return (T)value;
        }

        public T ReadComplete<T>(C3WireUnmarshaller<T> unmarshal)
        {
            T value = unmarshal(ref this);
            EnsureComplete();
            return value;
        }

        private readonly int Length => span.Length;

        private readonly byte ByteAt(int index) => span[index];
    }

    // A world's outbound packet numbering and its peer packet event, for
    // C3NetworkOutbox, for as long as the world lives. It never updates.
    [DisableAutoCreation]
    internal sealed partial class C3NetworkOutboxSystem : SystemBase
    {
        internal ulong NextSequence;
        internal uint NextSharedKey;
        // A packet with its bytes, made in one structural change.
        internal EntityArchetype Packet { get; private set; }

        // Every packet for one peer: the authority keeps what a player alone
        // is told on their player-view track.
        internal event C3NetworkOutbox.PeerPacket? PeerEnqueued;

        internal void RaisePeerEnqueued(EntityManager entityManager, C3NetworkPacketKind kind, int peerId,
            NativeArray<byte> payload) => PeerEnqueued?.Invoke(entityManager, kind, peerId, payload);

        protected override void OnCreate()
        {
            Packet = EntityManager.CreateArchetype(typeof(C3OutboundNetworkPacket), typeof(C3NetworkByte));
            Enabled = false;
        }

        protected override void OnUpdate()
        {
        }
    }

    internal static class C3NetworkOutbox
    {
        internal delegate void PeerPacket(EntityManager entityManager, C3NetworkPacketKind kind, int peerId,
            NativeArray<byte> payload);

        public static C3NetworkOutboxSystem Of(World world) =>
            world.GetOrCreateSystemManaged<C3NetworkOutboxSystem>();

        // Queues a batched packet on its kind's lane (C3PacketDescriptors).
        public static Entity Enqueue(
            EntityManager entityManager,
            C3NetworkPacketKind kind,
            C3NetworkTarget target,
            int peerId,
            ref C3WireWriter payload) =>
            Enqueue(entityManager, kind, target, peerId, payload.AsArray());

        public static Entity Enqueue(
            EntityManager entityManager,
            C3NetworkPacketKind kind,
            C3NetworkTarget target,
            int peerId,
            NativeArray<byte> payload,
            uint shared = 0)
        {
            C3PacketDescriptor descriptor = C3PacketDescriptors.Of(kind);
            if (descriptor.OutOfBand)
                throw new ArgumentException($"{kind} is sent out of band.", nameof(kind));
            C3NetworkOutboxSystem outbox = Of(entityManager.World);
            Entity packet = entityManager.CreateEntity(outbox.Packet);
            entityManager.SetComponentData(packet, Header(descriptor, kind, target, peerId, NextSequence(outbox, 1), shared));
            DynamicBuffer<C3NetworkByte> bytes = entityManager.GetBuffer<C3NetworkByte>(packet);
            bytes.ResizeUninitialized(payload.Length);
            bytes.AsNativeArray().Reinterpret<byte>().CopyFrom(payload);
            if (target == C3NetworkTarget.Peer) outbox.RaisePeerEnqueued(entityManager, kind, peerId, payload);
            return packet;
        }

        // Queues a packet for the peer per range of payloads, in order, as
        // Enqueue does one at a time: Shared holds each one's shared key,
        // Packets gets each one's entity.
        public static void Enqueue(
            EntityManager entityManager,
            C3NetworkPacketKind kind,
            int peerId,
            NativeArray<byte> payloads,
            NativeArray<int2> ranges,
            NativeArray<uint> shared,
            NativeArray<Entity> packets)
        {
            if (ranges.Length == 0) return;
            C3PacketDescriptor descriptor = C3PacketDescriptors.Of(kind);
            if (descriptor.OutOfBand)
                throw new ArgumentException($"{kind} is sent out of band.", nameof(kind));
            C3NetworkOutboxSystem outbox = Of(entityManager.World);
            entityManager.CreateEntity(outbox.Packet, packets);
            new FillPacketsJob
            {
                Packets = packets,
                Payloads = payloads,
                Ranges = ranges,
                Shared = shared,
                Header = Header(descriptor, kind, C3NetworkTarget.Peer, peerId,
                    NextSequence(outbox, (ulong)ranges.Length), 0),
                Headers = outbox.GetComponentLookup<C3OutboundNetworkPacket>(),
                Bytes = outbox.GetBufferLookup<C3NetworkByte>()
            }.Run();
            foreach (int2 range in ranges)
                outbox.RaisePeerEnqueued(entityManager, kind, peerId, payloads.GetSubArray(range.x, range.y));
        }

        [BurstCompile]
        private struct FillPacketsJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Packets;
            [ReadOnly] public NativeArray<byte> Payloads;
            [ReadOnly] public NativeArray<int2> Ranges;
            [ReadOnly] public NativeArray<uint> Shared;
            // The first packet's; the others follow in sequence.
            public C3OutboundNetworkPacket Header;
            public ComponentLookup<C3OutboundNetworkPacket> Headers;
            public BufferLookup<C3NetworkByte> Bytes;

            public void Execute()
            {
                for (int index = 0; index < Packets.Length; index++)
                {
                    C3OutboundNetworkPacket header = Header;
                    header.Sequence += (ulong)index;
                    header.Shared = Shared[index];
                    Headers[Packets[index]] = header;
                    DynamicBuffer<C3NetworkByte> bytes = Bytes[Packets[index]];
                    bytes.ResizeUninitialized(Ranges[index].y);
                    bytes.AsNativeArray().Reinterpret<byte>().CopyFrom(Payloads.GetSubArray(Ranges[index].x, Ranges[index].y));
                }
            }
        }

        private static C3OutboundNetworkPacket Header(C3PacketDescriptor descriptor, C3NetworkPacketKind kind,
            C3NetworkTarget target, int peerId, ulong sequence, uint shared) => new()
        {
            Kind = kind,
            Delivery = descriptor.Delivery,
            Channel = descriptor.Lane,
            Target = target,
            PeerId = peerId,
            Sequence = sequence,
            Shared = shared
        };

        // Unique among the packets of a tick; never zero.
        public static uint NextSharedKey(World world)
        {
            C3NetworkOutboxSystem outbox = Of(world);
            if (++outbox.NextSharedKey == 0) outbox.NextSharedKey = 1;
            return outbox.NextSharedKey;
        }

        // The first of count sequence numbers taken in order.
        private static ulong NextSequence(C3NetworkOutboxSystem outbox, ulong count)
        {
            if (outbox.NextSequence > ulong.MaxValue - count)
            {
                throw new InvalidOperationException(
                    "The local outbound packet sequence is exhausted.");
            }

            ulong first = outbox.NextSequence + 1;
            outbox.NextSequence += count;
            return first;
        }
    }
}
