// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    internal struct C3ScheduledGatherCommand : IComponentData
    {
        public uint PlayerSlot;
        public ulong TargetEntityId;
        public C3OrderQueueMode QueueMode;
    }

    [InternalBufferCapacity(16)]
    internal struct C3GatherCommandMember : IBufferElementData
    {
        public ulong EntityId;
    }

    internal static class C3AuthorityGatherIngress
    {
        public static bool TryEnqueue(
            EntityManager entityManager,
            uint playerSlot,
            IReadOnlyList<WorldEntityId> entityIds,
            WorldEntityId targetEntityId,
            C3OrderQueueMode queueMode,
            ulong tick,
            ref C3AuthorityCommandSequence sequence)
        {
            if (!targetEntityId.IsValid ||
                !Enum.IsDefined(typeof(C3OrderQueueMode), queueMode) ||
                !C3ScheduledCommands.HasUniqueMembers(entityIds, targetEntityId))
            {
                return false;
            }

            C3ScheduledCommands.Enqueue(
                entityManager,
                tick,
                ref sequence,
                C3AuthorityCommandKind.Gather,
                new C3ScheduledGatherCommand
                {
                    PlayerSlot = playerSlot,
                    TargetEntityId = targetEntityId.Value,
                    QueueMode = queueMode
                },
                entityIds,
                id => new C3GatherCommandMember { EntityId = id },
                "C3 Gather Command");
            return true;
        }
    }
}