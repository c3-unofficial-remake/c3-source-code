// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Gameplay
{
    // A slow-dying building burns down from the rules' slow-death hit
    // points (C3DeathRules) until it stands at the routine's floor of 10.
    public static class C3BuildingSlowDeath
    {
        public const int MinimumHitPoints = 10;

        public static bool IsActive(byte slowDeath, int currentHitPoints, in C3DeathRules rules) =>
            slowDeath != 0 && currentHitPoints <= rules.SlowDeathHitPoints;

        public static int DrainDamage(float elapsedSeconds, in C3DeathRules rules) =>
            checked((int)MathF.Floor(elapsedSeconds *
                rules.SlowDeathHitPointsPerSecond) + 1);

        public static int SmokeFloor(byte slowDeath, int maximumHitPoints, int slowDeathHitPoints) =>
            slowDeath != 0
                ? Math.Max(slowDeathHitPoints, maximumHitPoints / 4)
                : maximumHitPoints / 4;
    }
}
