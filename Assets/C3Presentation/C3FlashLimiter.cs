// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;

namespace C3Presentation
{
    // Which strikes the view lets flash, on the real clock:
    // only those the match plays through at a watchable speed, never one a
    // seek lands in or skips past, and never two closer than the real gap,
    // so a fast replay or a burst of strikes never flashes faster than a
    // viewer can bear. Thunder and the strikes themselves do not depend on it.
    internal sealed class C3FlashLimiter
    {
        // The fastest play a strike flashes at, against real time, and the
        // longest step of the match a frame that is still play, not a seek.
        public const float FlashSpeed = 2.5f;
        private const double PlayStep = 0.5d;
        // Real seconds between two strikes' flashes: each strike pulses
        // twice within this, so no second ever holds more than three flashes.
        public const float FlashGap = 1.2f;

        private readonly List<C3LightningStrike> shown = new();
        private float lastShown = float.NegativeInfinity;

        // The strikes flashing now.
        public IReadOnlyList<C3LightningStrike> Shown => shown;

        // One frame: the match from one presented time to the next, the real
        // clock now and its step since the last frame, and the strikes
        // falling around it.
        public void Step(IReadOnlyList<C3LightningStrike> falling, double from, double to, float realNow, float realStep)
        {
            double step = to - from;
            if (step < 0d || step > PlayStep)
            {
                shown.Clear();
                return;
            }
            shown.RemoveAll(strike => to - strike.Seconds >= C3Lightning.FlashSeconds || strike.Seconds > to);
            // A pause holds what flashes; faster than watchable adds nothing.
            if (step == 0d || realStep <= 0f || step / realStep > FlashSpeed) return;
            foreach (C3LightningStrike strike in falling)
            {
                if (strike.Seconds <= from || strike.Seconds > to || realNow - lastShown < FlashGap) continue;
                shown.Add(strike);
                lastShown = realNow;
            }
        }
    }
}
