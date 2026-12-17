// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using UnityEngine;

namespace C3Objects
{
    // The owner colours objects are tinted with, by participant colour index.
    public static class C3PlayerColors
    {
        internal static Color[] All(C3Runtime.C3Process process) => process.Interface.PlayerColors;

        internal static Color[] All(C3Runtime.C3Process process, C3Runtime.C3AddonSet? addons)
        {
            if (addons == null) return All(process);
            try { return C3World.C3InterfaceData.Ready(process.Install.ResolveGameRoot(), addons)?.PlayerColors ?? All(process); }
            catch (System.Exception exception) when (exception is C3World.C3GameplayDataException or System.IO.InvalidDataException or
                System.IO.IOException or System.UnauthorizedAccessException)
            {
                return All(process);
            }
        }

        public static Color Of(C3Runtime.C3Process process, int index) => In(All(process), index);

        // addons: a match's own; the menu's when null.
        public static Color Of(C3Runtime.C3Process process, int index, C3Runtime.C3AddonSet? addons) =>
            In(All(process, addons), index);

        // A colour of a palette, a match's own.
        public static Color In(IReadOnlyList<Color> colors, int index) => colors[Mathf.Clamp(index, 0, colors.Count - 1)];

        // The original's flag brightens the shared key colour.
        public static Color FlagOf(C3Runtime.C3Process process, int index) => Flag(Of(process, index));

        // The flag of a palette's colour, a match's own.
        public static Color FlagIn(IReadOnlyList<Color> colors, int index) => Flag(In(colors, index));

        private static Color Flag(Color key) => new(key.r * 1.1f, key.g * 1.1f, key.b * 1.1f);
    }
}
