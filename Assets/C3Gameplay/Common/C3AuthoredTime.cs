// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Gameplay
{
    public static class C3AuthoredTime
    {
        public const int AuthoredFramesPerSecond = 32;
        // The original's pixels a tile: its projectile and dispersion units
        // over world units.
        public const float PixelsPerTile = 53.3333333f;
        private const int MillisecondsPerSecond = 1000;
        private const int ProjectileTicksPerSecond = 32;
        public const float SecondsPerAuthoredFrame =
            1f / AuthoredFramesPerSecond;

        public static float ProjectileSpeedPerTick(float speed)
        {
            return System.MathF.Floor(speed * MillisecondsPerSecond) /
                PixelsPerTile * (1f / MillisecondsPerSecond) *
                ProjectileTicksPerSecond;
        }

        public static ulong MillisecondsToAuthorityTicksCeiling(
            int milliseconds)
        {
            if (milliseconds <= 0)
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(milliseconds));
            }

            return (ulong)((milliseconds * AuthoredFramesPerSecond + 999) /
                1000);
        }
    }
}
