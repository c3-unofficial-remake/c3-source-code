// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public struct C3GameplayEventQueue : IComponentData
    {
    }

    // Facts owners publish for replication: visual and audio events and the
    // owning player's notifications.
    public enum C3GameplayEventKind : byte
    {
        ConstructionCompleted = 1,
        ResearchCompleted = 2,
        // A building of OwnerSlot died.
        BuildingDestroyed = 3,
        // OtherSlot captured an object of OwnerSlot.
        Captured = 4,
        // OwnerSlot entered famine or mutiny (C3PlayerEconomyState), or
        // still suffers it.
        Famine = 5,
        Mutiny = 6,
        // A production order of OwnerSlot waits for housing or for the world
        // object limit.
        NotEnoughHousing = 7,
        PopulationLimitReached = 8,
        // OwnerSlot runs low on food or gold, or still does.
        LowFood = 9,
        LowGold = 10,
        // A weapon of OwnerSlot's EntityId cannot pay for its shot.
        NoCoalOrIronToShoot = 11,
        // A repeat order of OwnerSlot waits to afford the subject object.
        NotEnoughResources = 12,
        ObstaclePreventsShot = 13,
        ResourcesTransferred = 14,
        NoGoldToShoot = 15,
        // Gatherers of OwnerSlot have no drop-off they reach for Resource.
        NowhereToCarry = 16
    }

    [InternalBufferCapacity(16)]
    public struct C3GameplayEvent : IBufferElementData
    {
        public ulong Tick;
        public C3GameplayEventKind Kind;
        public ulong EntityId;
        // The other entity the event names: for a gate research, the wall
        // piece that became the gate (EntityId).
        public ulong OtherEntityId;
        public float3 Position;
        public uint OwnerSlot;
        public uint OtherSlot;
        public C3World.C3ResourceKind Resource;
        public int Amount;
        // What the event names: an object, or a research, and another object.
        public C3NationUnitIndex Subject;
        public C3ResearchIndex Research;
        public C3NationUnitIndex Other;
    }

    public static class C3GameplayEventQueueCommands
    {
        public static void Emit(EntityManager entities, in C3GameplayEvent value)
        {
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3GameplayEventQueue>());
            if (query.TryGetSingletonEntity<C3GameplayEventQueue>(out Entity queue))
            {
                entities.GetBuffer<C3GameplayEvent>(queue).Add(value);
            }
        }
    }
}
