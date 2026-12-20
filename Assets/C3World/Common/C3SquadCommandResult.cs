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
        RequireMoreUnits,
        // Formed, with troops the server chose in place of sent ones that
        // could no longer join (died, or taken meanwhile).
        CreatedFilled,
        Disbanded,
        // A disband the server could not take: a named member is not the
        // sender's or takes no squad orders.
        NotDisbanded
    }

    public struct C3SquadCommandResult : IBufferElementData
    {
        // The squad command's own request id, as the sender numbered it.
        public ulong RequestId;
        // The officer of a create, none for a disband.
        public ulong OfficerId;
        public C3SquadCreationResult Result;
    }

    internal static class C3SquadReplies
    {
        // A player without a connection (a bot) gets no squad reply.
        // The answer names the request it answers, the squad a create formed
        // and its members (a disband's: the members it set loose).
        public static void Send(EntityManager entityManager, C3ReplyAddress reply, ulong officer,
            C3SquadCreationResult result, ulong squad, ulong[] members)
        {
            if (!entityManager.Exists(reply.Connection) ||
                !entityManager.HasComponent<C3NetworkConnection>(reply.Connection)) return;
            C3WireWriter writer = new(32 + members.Length * 5, Allocator.Temp);
            try
            {
                writer.WriteVarUInt64(reply.RequestId);
                writer.WriteVarUInt64(officer);
                writer.WriteByte((byte)result);
                writer.WriteVarUInt64(squad);
                writer.WriteVarUInt32((uint)members.Length);
                foreach (ulong member in members) writer.WriteVarUInt64(member);
                C3NetworkOutbox.Enqueue(entityManager, C3NetworkPacketKind.SquadCommandResult, C3NetworkTarget.Peer,
                    entityManager.GetComponentData<C3NetworkConnection>(reply.Connection).PeerId, ref writer);
            }
            finally { writer.Dispose(); }
        }
    }
}
