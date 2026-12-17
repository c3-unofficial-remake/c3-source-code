// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Globalization;

namespace C3UI.Controls.Hud
{
    public static class C3HudScore
    {
        // Decimal hundredths preserve fractional hundredths in a team average.
        public static string Format(decimal score) =>
            (score / 100m).ToString("F2", CultureInfo.InvariantCulture);
    }
}
