// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Catalogs;
using Unity.Entities;

namespace C3Gameplay
{
    // Shared factual damageable state. Units, buildings, trees, and mines use
    // the same component; C3HealthSystem is the only authority writer.
    [C3ScriptComponent(Client = true)]
    public struct C3Health : IComponentData
    {
        public int CurrentHitPoints;
        public int MaximumHitPoints;
        public int CurrentShield;

        public C3Health ApplyRequests(DynamicBuffer<C3HealthRequest> requests)
        {
            C3Health next = this;
            foreach (C3HealthRequest request in requests)
            {
                next.MaximumHitPoints = Math.Max(1, checked(next.MaximumHitPoints + request.DeltaMaximumHitPoints));
                next.CurrentHitPoints = request.IsAbsolute != 0
                    ? request.CurrentHitPoints
                    : checked(next.CurrentHitPoints + request.DeltaHitPoints);
                next.CurrentHitPoints = Math.Clamp(next.CurrentHitPoints, 0, next.MaximumHitPoints);
                next.CurrentShield = Math.Max(0, checked(next.CurrentShield + request.DeltaShield));
            }
            return next;
        }
    }

    // Rarely filled: the unit's chunk keeps only the buffer header, and
    // the few units with requests hold them on the heap.
    [InternalBufferCapacity(0)]
    public struct C3HealthRequest : IBufferElementData
    {
        public int CurrentHitPoints;
        public int DeltaHitPoints;
        public int DeltaMaximumHitPoints;
        public int DeltaShield;
        public byte IsAbsolute;
    }

}
