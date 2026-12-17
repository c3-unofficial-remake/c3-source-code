// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    public enum C3SquadCreationResult : byte
    {
        Created,
        InvalidOfficer,
        RequireDrummer,
        RequireMoreUnits
    }

    public struct C3SquadCommandResult : IBufferElementData
    {
        public ulong OfficerId;
        public C3SquadCreationResult Result;
    }

    internal static class C3SquadReplies
    {
        // A player without a connection (a bot) gets no squad reply.
        public static void Send(EntityManager entityManager, C3ReplyAddress reply, ulong officer,
            C3SquadCreationResult result)
        {
            if (!entityManager.Exists(reply.Connection) ||
                !entityManager.HasComponent<C3NetworkConnection>(reply.Connection)) return;
            C3WireWriter writer = new(16, Allocator.Temp);
            try
            {
                writer.WriteVarUInt64(officer);
                writer.WriteByte((byte)result);
                C3NetworkOutbox.Enqueue(entityManager, C3NetworkPacketKind.SquadCommandResult, C3NetworkTarget.Peer,
                    entityManager.GetComponentData<C3NetworkConnection>(reply.Connection).PeerId, ref writer);
            }
            finally { writer.Dispose(); }
        }
    }
}
