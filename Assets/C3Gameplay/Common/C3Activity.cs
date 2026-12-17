// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    public enum C3UnitActivityKind : byte
    {
        Idle,
        Navigating,
        Turning,
        Attacking,
        Building,
        GatheringWood,
        GatheringStone,
        GatheringFood,
        Interior,
        LeavingInterior
    }

    public struct C3UnitActivity : IComponentData
    {
        public C3UnitActivityKind Kind;

        public static C3UnitActivity Initial => new()
        {
            Kind = C3UnitActivityKind.Idle
        };
    }

    // Cross-owner ingress only. C3UnitSystem consumes and clears these
    // requests; it remains the sole runtime writer of C3UnitActivity.
    [InternalBufferCapacity(4)]
    public struct C3ActivityRequest : IBufferElementData
    {
        public C3UnitActivityKind Kind;
    }

    public static class C3UnitActivityCommands
    {
        public static void SetKind(
            EntityManager entityManager,
            Entity entity,
            C3UnitActivityKind kind)
        {
            if (!entityManager.Exists(entity) ||
                !entityManager.HasBuffer<C3ActivityRequest>(entity))
            {
                return;
            }

            entityManager.GetBuffer<C3ActivityRequest>(entity).Add(
                new C3ActivityRequest { Kind = kind });
        }
    }
}
