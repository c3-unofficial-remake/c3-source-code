// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Gameplay
{
    public enum C3EditorPaletteCategory { Infantry, Cavalry, Diplomacy, Artillery, Ships, Buildings, Misc }

    public readonly struct C3EditorPaletteEntry
    {
        internal C3EditorPaletteEntry(C3NationUnit unit, C3EditorPaletteCategory category)
        {
            Unit = unit;
            Category = category;
        }

        public C3NationUnit Unit { get; }
        public C3EditorPaletteCategory Category { get; }
    }

    public sealed class C3NationUnits
    {
        internal C3NationUnits(string sid, IReadOnlyList<C3NationUnit> units,
            IReadOnlyList<C3EditorPaletteEntry>? editorPalette = null)
        {
            Sid = sid;
            Units = Array.AsReadOnly(new List<C3NationUnit>(units).ToArray());
            EditorPalette = Array.AsReadOnly(new List<C3EditorPaletteEntry>(editorPalette ?? Array.Empty<C3EditorPaletteEntry>()).ToArray());
        }

        public string Sid { get; }
        public IReadOnlyList<C3NationUnit> Units { get; }
        public IReadOnlyList<C3EditorPaletteEntry> EditorPalette { get; }
    }
}
