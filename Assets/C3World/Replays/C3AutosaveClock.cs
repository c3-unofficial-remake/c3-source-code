// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    // The match server saves each time game time reaches a multiple of its
    // interval (autosaveSeconds), as the original does. One clock per
    // match: the first reading only places it, so a continued match waits
    // for the next multiple.
    internal sealed class C3AutosaveClock
    {
        private readonly double intervalSeconds;
        private long? reached;

        internal C3AutosaveClock(int intervalSeconds)
        {
            if (intervalSeconds <= 0)
                throw new ArgumentOutOfRangeException(nameof(intervalSeconds), intervalSeconds, "An autosave interval is positive.");
            this.intervalSeconds = intervalSeconds;
        }

        internal bool Due(double gameSeconds)
        {
            long interval = (long)Math.Floor(gameSeconds / intervalSeconds);
            if (reached is not { } last)
            {
                reached = interval;
                return false;
            }

            if (interval <= last) return false;
            reached = interval;
            return true;
        }
    }
}
