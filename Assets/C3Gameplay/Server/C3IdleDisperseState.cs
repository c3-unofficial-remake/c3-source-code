// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    internal struct C3IdleDisperseState : IComponentData
    {
        public ulong StandingSinceTick;
        public ulong NextCheckTick;
        public uint IntervalTicks;
        public Random Random;
        public bool Standing;
        public bool CheckQueued;
    }

    // Survives entity destruction long enough to release sampled occupancy.
    internal struct C3IdleDisperseCell : ICleanupComponentData
    {
        public int2 Coordinates;
        public readonly bool IsRegistered => Coordinates.x >= 0;
    }
}
