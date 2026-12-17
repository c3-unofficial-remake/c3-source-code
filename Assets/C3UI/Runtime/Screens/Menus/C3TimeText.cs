// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Globalization;

namespace C3UI.Screens.Menu
{
    // A replay time as the recorder's fields show and take it: m:ss.ff, or
    // h:mm:ss.ff from an hour on; typed as ss, m:ss or h:mm:ss, with or
    // without hundredths.
    public static class C3TimeText
    {
        public static string Format(double seconds)
        {
            long hundredths = (long)Math.Round(Math.Max(0, seconds) * 100);
            long whole = hundredths / 100, fraction = hundredths % 100;
            long hours = whole / 3600, minutes = whole / 60 % 60, rest = whole % 60;
            return hours > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}.{3:00}", hours, minutes, rest, fraction)
                : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}.{2:00}", whole / 60, rest, fraction);
        }

        // Seconds, or null for text that is no time.
        public static double? Parse(string text)
        {
            string[] parts = text.Trim().Replace(',', '.').Split(':');
            if (parts.Length is < 1 or > 3) return null;
            double total = 0;
            for (int index = 0; index < parts.Length; index++)
            {
                bool last = index == parts.Length - 1;
                if (!double.TryParse(parts[index], last ? NumberStyles.AllowDecimalPoint : NumberStyles.None,
                        CultureInfo.InvariantCulture, out double value) || value < 0) return null;
                // Below the leading part, minutes and seconds stay under 60.
                if (index > 0 && value >= 60) return null;
                total = total * 60 + value;
            }
            return total;
        }
    }
}
