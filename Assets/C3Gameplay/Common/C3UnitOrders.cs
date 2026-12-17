// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{

    public enum C3UnitCommandResult : byte
    {
        Applied,
        InvalidRecipient,
        InvalidDestination,
        InvalidDirection,
        InvalidTarget
    }

    public enum C3OrderQueueMode : byte
    {
        Replace,
        Append,
        Prepend
    }

    public enum C3OrderRequestKind : byte
    {
        Apply,
        CompleteHead,
        Clear,
        UpdateAttackTarget,
        UpdateGatherAnchor,
        DisbandSquad,
        UpdateBuilderPoint
    }

    public enum C3CombatEntityCommandKind : byte
    {
        Attack = 1,
        Guard = 2,
        Capture = 3,
        DisbandSquad = 4,
        FillSquad = 5,
        HoldPosition = 6,
        ReleasePosition = 7,
        EnableAttack = 8,
        DisableAttack = 9,
        CancelGuard = 10,
        Board = 11,
        Stop = 12
    }

    public enum C3UnitOrderKind : byte
    {
        Move = 1,
        Attack = 2,
        Build = 3,
        Gather = 4,
        AttackPoint = 5,
        Guard = 6,
        // A fishing boat's standing work: sail, fill up, unload at a port.
        Fish = 7,
        // Walk to a moored ferry's landing point and go aboard.
        Board = 8,
        Patrol = 9
    }

    [System.Flags]
    public enum C3UnitOrderFlags : byte
    {
        None = 0,
        LockedTarget = 1 << 0,
        AutoAcquired = 1 << 1,
        // An attack-move that leaves the weapon stance as it is.
        Leave = 1 << 2,
        Repair = 1 << 3,
        AttackMove = 1 << 4,
        Retaliation = 1 << 5,
        // A ferry moors where the move ends.
        Landing = 1 << 6,
        PreferLongRange = 1 << 7
    }

    [C3ScriptComponent]
    public struct C3UnitOrder : IBufferElementData
    {
        public C3UnitOrderKind Kind;
        public C3UnitOrderFlags Flags;
        public ulong TargetEntityId;
        public float2 Destination;
        public float2 PatrolOrigin;
        public float2 TargetDirection;
        public uint CommandPlayerSlot;
        public ulong FormationId;
        public int FormationDefinitionId;
        public int FormationSlotIndex;
        public byte ResetSquadBonuses;
        public int FormationWidth;
        public int FormationHeight;
        public float2 BuilderPoint;
        public C3ResourceKind GatherResourceKind;
        public byte IsSurfaceGather;

        public readonly bool IsLanding => Kind == C3UnitOrderKind.Move && (Flags & C3UnitOrderFlags.Landing) != 0;
    }

    [C3ScriptComponent]
    public struct C3UnitOrderRevision : IComponentData
    {
        public uint Value;
    }

    // Rarely filled: the unit's chunk keeps only the buffer header, and
    // the few units with requests hold them on the heap.
    [InternalBufferCapacity(0)]
    public struct C3OrderRequest : IBufferElementData
    {
        public C3OrderRequestKind Kind;
        public C3UnitOrder Order;
        public C3OrderQueueMode QueueMode;
        public byte CancelCombat;
        public byte ReplaceInfiniteGather;
        public ulong AttackTargetEntityId;
        public C3UnitOrderFlags AttackFlags;
        public float2 GatherAnchor;
    }

    public static class C3UnitOrderAccess
    {
        public static bool TryGet(
            DynamicBuffer<C3UnitOrder> orders,
            out C3UnitOrder order)
        {
            if (orders.Length == 0)
            {
                order = default;
                return false;
            }

            order = orders[0];
            return true;
        }

        public static bool TryGet(
            EntityManager entityManager,
            Entity entity,
            out C3UnitOrder order)
        {
            if (!entityManager.Exists(entity) ||
                !entityManager.HasBuffer<C3UnitOrder>(entity))
            {
                order = default;
                return false;
            }

            return TryGet(entityManager.GetBuffer<C3UnitOrder>(entity), out order);
        }

        public static bool IsActive(
            EntityManager entityManager,
            Entity entity,
            C3UnitOrderKind kind,
            out C3UnitOrder order)
        {
            return TryGet(entityManager, entity, out order) &&
                order.Kind == kind;
        }
    }


}
