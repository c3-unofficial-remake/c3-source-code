// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // The one rule placement answers with, on the client's preview and in
    // the server's reply alike.
    public enum C3ConstructionPlacementResult : byte
    {
        Valid,
        OutsideMap,
        BlockedTerrain,
        UnevenTerrain,
        UnitCollision,
        ResourceCollision,
        BuildingNearby,
        EnemyWall,
        WallExists,
        // The original's wall placement rules: a piece near a wall or an
        // obstacle must close the gap to it.
        WallGap,
        // A port with no open water within reach of its ships.
        NoWater,
        // No selected builder can walk to the site.
        Unreachable,
        // Something the sender may not see is in the way: the server's
        // reply never names a cause hidden in the sender's fog.
        Blocked,
        // An order to a site or a damaged building that sends no worker
        // there: its builder places are taken or out of reach, or the sent
        // workers already build there.
        SiteFull
    }

    // Every economy command gets one of these for each part it schedules, or
    // one for all of it when refused, on the State
    // channel after any CommandRejected for the same request.
    public struct C3EconomyCommandResult : IBufferElementData
    {
        public ulong RequestId;
        public C3EconomyBlockReason Reason;
        // Why an InvalidConstruction placement failed; Valid otherwise.
        public C3ConstructionPlacementResult Placement;
        // The authority tick the command ran at; replicated state at or past
        // it includes the command's effect.
        public ulong Tick;
    }

    // Where the outcome of a sender's command goes: a connection, or a bot's
    // reply entity.
    internal struct C3ReplyAddress
    {
        public Entity Connection;
        public ulong RequestId;
    }

    internal static class C3EconomyReplies
    {
        public static void Send(EntityManager entityManager, C3ReplyAddress reply, in C3EconomyCommandResult result)
        {
            // A player without a connection (a bot) reads its replies from a
            // buffer on its reply entity; one that never reads keeps the latest.
            if (entityManager.Exists(reply.Connection) &&
                entityManager.HasBuffer<C3EconomyCommandResult>(reply.Connection))
            {
                DynamicBuffer<C3EconomyCommandResult> replies =
                    entityManager.GetBuffer<C3EconomyCommandResult>(reply.Connection);
                if (replies.Length == 256) replies.RemoveAt(0);
                replies.Add(result);
                return;
            }

            if (reply.RequestId == 0 || !entityManager.Exists(reply.Connection) ||
                !entityManager.HasComponent<C3NetworkConnection>(reply.Connection)) return;
            C3WireWriter writer = new(24, Allocator.Temp);
            try
            {
                writer.WriteVarUInt64(result.RequestId);
                writer.WriteByte((byte)result.Reason);
                writer.WriteByte((byte)result.Placement);
                writer.WriteVarUInt64(result.Tick);
                C3NetworkOutbox.Enqueue(entityManager, C3NetworkPacketKind.EconomyCommandResult, C3NetworkTarget.Peer,
                    entityManager.GetComponentData<C3NetworkConnection>(reply.Connection).PeerId, ref writer);
            }
            finally { writer.Dispose(); }
        }

        public static C3EconomyCommandResult Read(ref C3WireReader reader)
        {
            ulong requestId = reader.ReadVarUInt64();
            byte reason = reader.ReadByte();
            byte placement = reader.ReadByte();
            ulong tick = reader.ReadVarUInt64();
            reader.EnsureComplete();
            if (requestId == 0 || !Enum.IsDefined(typeof(C3EconomyBlockReason), reason) ||
                !Enum.IsDefined(typeof(C3ConstructionPlacementResult), placement))
                throw new C3WireFormatException("Invalid economy command result.");
            return new C3EconomyCommandResult
            {
                RequestId = requestId, Reason = (C3EconomyBlockReason)reason,
                Placement = (C3ConstructionPlacementResult)placement, Tick = tick
            };
        }
    }
}
