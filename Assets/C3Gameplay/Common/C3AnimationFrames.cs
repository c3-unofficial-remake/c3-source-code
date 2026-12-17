// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Gameplay
{
    /// <summary>
    /// Shared ACL clock, timed as the original times it. Domain runtimes own their state machines and
    /// call this primitive to advance authored animation frames.
    /// </summary>
    public static class C3AnimationFrames
    {
        public static int ConsumeFrameAdvances(
            ref uint frameCreditMilliseconds32,
            int animationIntervalMilliseconds)
        {
            if (animationIntervalMilliseconds <= 0)
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(animationIntervalMilliseconds));
            }

            uint denominator = checked((uint)(
                animationIntervalMilliseconds *
                C3AuthoredTime.AuthoredFramesPerSecond));
            frameCreditMilliseconds32 = checked(
                frameCreditMilliseconds32 + 1000u);
            if (frameCreditMilliseconds32 <= denominator)
            {
                return 0;
            }

            int advances = checked((int)(
                frameCreditMilliseconds32 / denominator));
            frameCreditMilliseconds32 %= denominator;
            return advances;
        }
    }
}
