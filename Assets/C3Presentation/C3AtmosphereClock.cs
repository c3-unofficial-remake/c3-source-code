// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Presentation
{
    // Match time can stand still while a spectator changes views. Advance
    // such a fade on frames, then return to the exact clock on play or seek.
    internal struct C3AtmosphereClock
    {
        private double? previous;
        public double Seconds { get; private set; }

        public void Advance(double presentedSeconds, double pausedStep = 0d)
        {
            Seconds = previous == presentedSeconds ? Seconds + pausedStep : presentedSeconds;
            previous = presentedSeconds;
        }
    }
}
