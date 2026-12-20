// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // A relaxed client's request to bring entities up to date after it
    // dropped records it could not apply. No ids
    // asks for every entity the client holds.
    internal static class C3ReplicaResync
    {
        public const int MaximumEntities = C3ReplicationProtocol.MaximumRecordsPerBatch;

        public static void Write(ref C3WireWriter writer, IReadOnlyList<ulong> entityIds)
        {
            writer.WriteVarUInt32((uint)entityIds.Count);
            foreach (ulong id in entityIds) writer.WriteVarUInt64(id);
        }

        // Every held entity when the list comes back empty.
        public static void Read(ref C3WireReader reader, List<ulong> entityIds)
        {
            entityIds.Clear();
            uint count = reader.ReadVarUInt32();
            if (count > MaximumEntities) throw new C3WireFormatException("The resync entity count is invalid.");
            for (uint index = 0; index < count; index++)
            {
                ulong id = reader.ReadVarUInt64();
                if (id == 0) throw new C3WireFormatException("The resync entity ID is invalid.");
                entityIds.Add(id);
            }

            reader.EnsureComplete();
        }

        public static void Send(EntityManager entityManager, IReadOnlyList<ulong> entityIds)
        {
            C3WireWriter writer = new(4 + entityIds.Count * 5, Allocator.Temp);
            try
            {
                Write(ref writer, entityIds);
                C3NetworkOutbox.Enqueue(entityManager, C3NetworkPacketKind.ReplicaResync, C3NetworkTarget.Server, 0,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }
        }
    }
}
