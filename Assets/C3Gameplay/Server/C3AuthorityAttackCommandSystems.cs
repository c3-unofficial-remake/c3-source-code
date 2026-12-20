// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    internal struct C3ScheduledAttackCommand : IComponentData
    {
        public uint PlayerSlot;
        public ulong TargetEntityId;
        public C3OrderQueueMode QueueMode;
        public C3CombatEntityCommandKind Kind;
        public bool PreferLongRange;
    }

    [InternalBufferCapacity(16)]
    internal struct C3AttackCommandMember : IBufferElementData
    {
        public ulong EntityId;
    }

    internal static class C3AuthorityAttackIngress
    {
        public static bool TryEnqueue(
            EntityManager entityManager,
            uint playerSlot,
            IReadOnlyList<WorldEntityId> entityIds,
            WorldEntityId targetEntityId,
            C3OrderQueueMode queueMode,
            ulong tick,
            ref C3AuthorityCommandSequence sequence,
            C3CombatEntityCommandKind kind = C3CombatEntityCommandKind.Attack,
            bool preferLongRange = false,
            C3ReplyAddress reply = default)
        {
            if ((!targetEntityId.IsValid && kind is C3CombatEntityCommandKind.Attack or C3CombatEntityCommandKind.Guard or
                    C3CombatEntityCommandKind.Capture or C3CombatEntityCommandKind.Board) ||
                !Enum.IsDefined(typeof(C3OrderQueueMode), queueMode) ||
                !Enum.IsDefined(typeof(C3CombatEntityCommandKind), kind) ||
                !C3ScheduledCommands.HasUniqueMembers(entityIds,
                    kind == C3CombatEntityCommandKind.Guard ? default : targetEntityId))
            {
                return false;
            }

            C3ScheduledCommands.Enqueue(
                entityManager,
                tick,
                ref sequence,
                C3AuthorityCommandKind.Attack,
                new C3ScheduledAttackCommand
                {
                    PlayerSlot = playerSlot,
                    TargetEntityId = targetEntityId.Value,
                    QueueMode = queueMode,
                    Kind = kind,
                    PreferLongRange = preferLongRange
                },
                entityIds,
                id => new C3AttackCommandMember { EntityId = id },
                "C3 Attack Command",
                // A disband answers its sender, who shows it at once.
                kind == C3CombatEntityCommandKind.DisbandSquad ? reply : default);
            return true;
        }
    }

}
