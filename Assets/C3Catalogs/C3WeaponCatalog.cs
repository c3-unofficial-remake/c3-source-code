// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using C3World;

namespace C3Gameplay
{
    public sealed class C3WeaponCatalog
    {
        private readonly Dictionary<DefinitionKey, C3Weapon> definitions = new();

        internal C3WeaponCatalog(IReadOnlyList<C3Weapon> source)
        {
            foreach (C3Weapon definition in source)
                if (!definitions.TryAdd(definition.Key, definition))
                    throw new InvalidDataException($"Duplicate weapon definition '{definition.Key}'.");
        }
    }
}
