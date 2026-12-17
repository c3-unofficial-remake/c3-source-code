// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Mathematics;

namespace C3World
{
    // Debug packets, separate from match control: a server answers them only
    // with -c3-debug or in development builds, and release builds have none.

    // Client to server: log or report one entity's server pose.
    public readonly struct C3DebugPoseQuery
    {
        public C3DebugPoseQuery(ulong entityId, string label)
        {
            EntityId = entityId;
            Label = label;
        }

        public ulong EntityId { get; }

        // Echoed in the reply so the client can match it.
        public string Label { get; }
    }

    // Server to client: the pose at the server's current tick.
    public readonly struct C3DebugPoseReply
    {
        public C3DebugPoseReply(
            string label,
            ulong entityId,
            ulong tick,
            bool found,
            float3 position,
            float yaw,
            ulong interest)
        {
            Label = label;
            EntityId = entityId;
            Tick = tick;
            Found = found;
            Position = position;
            Yaw = yaw;
            Interest = interest;
        }

        public string Label { get; }
        public ulong EntityId { get; }
        public ulong Tick { get; }
        public bool Found { get; }
        public float3 Position { get; }

        // Degrees; 0 faces +Z.
        public float Yaw { get; }

        // The fog groups whose connections hold the entity.
        public ulong Interest { get; }
    }

#if !C3_BUILD_PRODUCTION
    internal static class C3DebugPoseQueryCodec
    {
        public const int MaximumLabelBytes = 64;

        public static byte[] Packet(in C3DebugPoseQuery message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.DebugPoseQuery, message, Marshal);

        public static void Marshal(in C3DebugPoseQuery message, ref C3WireWriter writer)
        {
            writer.WriteVarUInt64(message.EntityId);
            writer.WriteClippedString(message.Label, MaximumLabelBytes);
        }

        public static C3DebugPoseQuery Unmarshal(ref C3WireReader reader)
        {
            ulong entityId = reader.ReadVarUInt64();
            string label = reader.ReadString(MaximumLabelBytes);
            reader.EnsureComplete();
            return new C3DebugPoseQuery(entityId, label);
        }
    }

    internal static class C3DebugPoseReplyCodec
    {
        public const int MaximumLabelBytes = 64;

        public static byte[] Packet(in C3DebugPoseReply message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.DebugPoseReply, message, Marshal, 48);

        public static void Marshal(in C3DebugPoseReply message, ref C3WireWriter writer)
        {
            writer.WriteClippedString(message.Label, MaximumLabelBytes);
            writer.WriteVarUInt64(message.EntityId);
            writer.WriteVarUInt64(message.Tick);
            writer.WriteBoolean(message.Found);
            writer.WriteFloat3(message.Position);
            writer.WriteFloat(message.Yaw);
            writer.WriteVarUInt64(message.Interest);
        }

        public static C3DebugPoseReply Unmarshal(ref C3WireReader reader)
        {
            string label = reader.ReadString(MaximumLabelBytes);
            ulong entityId = reader.ReadVarUInt64();
            ulong tick = reader.ReadVarUInt64();
            bool found = reader.ReadBoolean();
            float3 position = reader.ReadFloat3();
            float yaw = reader.ReadFloat();
            ulong interest = reader.ReadVarUInt64();
            if (!math.all(math.isfinite(position)) || !math.isfinite(yaw))
            {
                throw new C3WireFormatException("The debug pose is not finite.");
            }

            reader.EnsureComplete();
            return new C3DebugPoseReply(label, entityId, tick, found, position, yaw, interest);
        }
    }
#endif
}
