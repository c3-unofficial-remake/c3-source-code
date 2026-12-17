// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    public struct WorldEntityIdentity : IComponentData
    {
        public WorldEntityId Id;
    }

    public struct WorldContentReference : IComponentData
    {
        public ContentId Id;
    }

    [C3Catalogs.C3ScriptComponent]
    public struct WorldEntityOwner : IComponentData
    {
        public PlayerSlotId SlotId;
    }

    public struct WorldEntityType : IComponentData
    {
        public WorldObjectKind Kind;
    }

    public struct WorldEntitySelectable : IComponentData
    {
    }

    // Client-only marker: a produced unit is visible but cannot be selected
    // until the server-replicated exit movement reaches its final point.
    public struct C3ReplicaProductionExitBirth : IComponentData
    {
    }

    // Client-only marker: a building that left interest, out of reach of its
    // id and of every pick, drawn as last seen until the fog covers all of it
    // (C3ClientFogSystem).
    public struct C3ReplicaOutOfInterest : IComponentData
    {
        // World bounds of what it draws.
        public float3 Low;
        public float3 High;
        // The fog cell last found open over it, where the next check starts;
        // -1 for none.
        public int Open;
    }

    public struct C3ActivityReplication : IComponentData,
        IEnableableComponent
    {
    }

    public struct C3OwnershipReplication : IComponentData,
        IEnableableComponent
    {
    }

    public struct C3CargoReplication : IComponentData,
        IEnableableComponent
    {
    }

    public struct C3ProjectileReplication : IComponentData,
        IEnableableComponent
    {
    }

    public struct C3CombatReplication : IComponentData,
        IEnableableComponent
    {
    }

    public struct C3ConstructionReplication : IComponentData,
        IEnableableComponent
    {
    }

    // Production marks its own facts. The replication system decides when to
    // publish them; no gameplay system relies on implicit change detection.
    public struct C3ProductionReplication : IComponentData,
        IEnableableComponent
    {
        // The queue itself changed, not only the head's progress: the next
        // publish sends it whole.
        public bool QueueChanged;
        // Kept between publishes, unlike QueueChanged.
        public C3Gameplay.C3ProductionStall Stall;

        public static void Mark(EntityManager entityManager, Entity producer, ulong tick, bool queueChanged)
        {
            C3ProductionReplication current = entityManager.GetComponentData<C3ProductionReplication>(producer);
            current.QueueChanged = queueChanged ||
                entityManager.IsComponentEnabled<C3ProductionReplication>(producer) && current.QueueChanged;
            entityManager.SetComponentData(producer, current);
            entityManager.SetComponentEnabled<C3ProductionReplication>(producer, true);
        }
    }

    public struct C3FieldGrowthReplication : IComponentData,
        IEnableableComponent
    {
    }

}
