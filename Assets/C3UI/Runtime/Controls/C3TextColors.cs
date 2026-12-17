// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3UI.Controls
{
    // Rich-text tags cannot read USS variables. Value, Bright and Negative
    // repeat the corresponding tokens in C3Controls.uss; Dim is the
    // original's income beside a stock, used only in tags.
    public static class C3TextColors
    {
        public const string Value = "#FFAA00";
        public const string Bright = "#FFDCAA";
        public const string Negative = "#FF0000";
        public const string Dim = "#707070";
        // Links: on dark frames the value colour, hovered the bright text
        // (--c3-text-bright); on paper a red-brown ink that stands apart from
        // --c3-text-ink, hovered a lighter one.
        public const string Link = Value;
        public const string LinkHover = Bright;
        public const string InkLink = "#8A2008";
        public const string InkLinkHover = "#C2410C";
    }
}
