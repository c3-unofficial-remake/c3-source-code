// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3Gameplay
{
    // A balloon (rules.balloon): the object the original launches beside the academy
    // that researched the balloon (C3BalloonLaunch). It is scenery: every
    // player may see it, under the fog like the rest of the world, and it
    // lends no sight (the reveal is the research's, C3VisionTeam.Revealed).
    // Its owner only colours it. Fog of war leaves it out of its memberships.
    // Replicated in the entity baseline, so clients time its inflation and
    // flight from the launch.
    public struct C3Balloon : IComponentData
    {
        // A placed balloon starts in flight. Its tick still anchors drift and replay seeks.
        private const ulong PlacedFlag = 1UL << 63;

        public ulong LaunchTick;
        public readonly bool Placed => (LaunchTick & PlacedFlag) != 0;
        public readonly ulong StartedAt => LaunchTick & ~PlacedFlag;
        public static C3Balloon PlacedAt(ulong tick) => new() { LaunchTick = tick | PlacedFlag };
    }
}
