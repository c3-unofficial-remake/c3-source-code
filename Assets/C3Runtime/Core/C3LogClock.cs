// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;

namespace C3Runtime
{
    // Seconds since start, the clock hitch lines use, so a freeze reads
    // against the window and match events around it.
    internal static class C3LogClock
    {
        internal static string At(double seconds) => FormattableString.Invariant($"t={seconds:F2}s");

        internal static string Now => At(Time.realtimeSinceStartupAsDouble);
    }
}
