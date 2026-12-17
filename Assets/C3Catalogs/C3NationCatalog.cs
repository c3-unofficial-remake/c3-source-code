// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;

namespace C3Gameplay
{
    public sealed class C3NationCatalog
    {
        private readonly Dictionary<string, C3NationUnits> countries = new(StringComparer.OrdinalIgnoreCase);

        internal C3NationCatalog(IReadOnlyList<C3NationUnits> source, IReadOnlyList<string> editorSides)
        {
            EditorSides = editorSides;
            foreach (C3NationUnits country in source)
                if (!countries.TryAdd(country.Sid, country))
                    throw new InvalidDataException($"Duplicate country '{country.Sid}'.");
            All = Array.AsReadOnly(new List<C3NationUnits>(source).ToArray());
        }

        public IReadOnlyList<C3NationUnits> All { get; }

        // The nations of a new editor map's sides, by side; the first is the
        // one side of a map without players.
        public IReadOnlyList<string> EditorSides { get; }
    }
}
