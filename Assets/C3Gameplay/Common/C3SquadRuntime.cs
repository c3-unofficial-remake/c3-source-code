// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // C3SquadSystem owns authority membership. Replicas receive it with the
    // durable combat track, including the bonuses used by health and damage.
    // The field order is the wire's (C3ReplicatedCombatState).
    [C3ScriptComponent(Client = true)]
    public struct C3SquadRuntime : IComponentData
    {
        public float2 SlotPosition;
        public float2 Facing;
        // The hold as a curve: HoldAccrued ticks held at HoldAnchorTick, one
        // more each tick after it while the anchor is set, up to HoldTicks.
        // No anchor while the hold pauses or is complete; all zero without
        // a hold. They change only when the hold starts, pauses, resumes,
        // breaks or completes.
        public ulong HoldAnchorTick;
        public uint HoldAccrued;
        public uint HoldTicks;
        // The squad's group position as its last move order left it, queued
        // or not: the middle of that formation, its facing, and how far ahead
        // of the middle its first row stands.
        public float2 GroupCenter;
        public float2 GroupFacing;
        public float GroupFrontRow;
        public ulong SquadId;
        public int FormationDefinitionId;
        public int SlotIndex;
        public int ShieldBonus;
        public int DamageBonus;
        public int RosterIndex;
        public int GridWidth;
        public int GridHeight;
        public uint OwnerSlot;

        // Ticks held by tick, at most HoldTicks.
        public readonly ulong HeldTicks(ulong tick) => math.min(HoldTicks,
            HoldAccrued + (HoldAnchorTick != 0 && tick > HoldAnchorTick ? tick - HoldAnchorTick : 0UL));

        // The hold out of 255 at tick, as the squad's progress bar counts it.
        public readonly byte HoldProgress(ulong tick) =>
            HoldTicks == 0 ? (byte)0 : (byte)(HeldTicks(tick) * 255 / HoldTicks);
    }

    public struct C3SquadRequest : IBufferElementData
    {
        public C3UnitOrder Order;
        public byte Disband;
        public byte Restore;
        public C3World.WorldSquadBonuses Bonuses;
        public int RosterIndex;
        public int GridWidth;
        public int GridHeight;
        // A formation order's group position (C3SquadRuntime.GroupCenter).
        public byte Placed;
        public float2 GroupCenter;
        public float2 GroupFacing;
        public float GroupFrontRow;
    }
}
