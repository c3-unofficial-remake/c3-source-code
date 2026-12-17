// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using C3World;

namespace C3Gameplay
{
    public sealed class C3GameplayDefinitionCatalog
    {
        private readonly Dictionary<DefinitionKey, C3GameplayDefinition> definitions = new();

        internal C3GameplayDefinitionCatalog(IReadOnlyList<C3GameplayDefinition> source)
        {
            foreach (C3GameplayDefinition definition in source)
                if (!definitions.TryAdd(definition.Key, definition))
                    throw new InvalidDataException($"Duplicate gameplay definition '{definition.Key}'.");
            All = Array.AsReadOnly(new List<C3GameplayDefinition>(source).ToArray());
        }

        public IReadOnlyList<C3GameplayDefinition> All { get; }
    }
}
