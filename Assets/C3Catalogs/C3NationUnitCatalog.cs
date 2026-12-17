// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace C3Gameplay
{
    public sealed class C3NationUnitCatalog
    {
        private readonly Dictionary<C3NationUnitId, CatalogEntry> entries;
        private readonly C3NationUnit[] definitions;
        private readonly Dictionary<string, IReadOnlyList<string>> countriesByObjectSid;

        internal C3NationUnitCatalog(
            IReadOnlyList<C3NationUnit> sourceDefinitions, C3ExplosionCatalog? explosions = null,
            C3NationUnitCatalog? root = null, C3HitRules hits = default,
            C3CombatRules combat = default, C3DeathRules death = default)
        {
            if (sourceDefinitions == null)
            {
                throw new ArgumentNullException(nameof(sourceDefinitions));
            }

            Explosions = explosions;
            Root = root;
            Hits = hits;
            Combat = combat;
            Death = death;
            entries = new Dictionary<C3NationUnitId, CatalogEntry>(
                sourceDefinitions.Count);
            definitions = new C3NationUnit[sourceDefinitions.Count];
            Dictionary<string, List<string>> countryListsByObjectSid =
                new(StringComparer.Ordinal);
            for (int offset = 0; offset < sourceDefinitions.Count; offset++)
            {
                C3NationUnit definition = sourceDefinitions[offset] ??
                    throw new InvalidDataException(
                        "Gameplay definition catalog contains an empty entry.");
                C3NationUnitIndex index =
                    C3NationUnitIndex.FromCatalogOffset(offset);
                if (!entries.TryAdd(
                        definition.Id,
                        new CatalogEntry(index, definition)))
                {
                    throw new InvalidDataException(
                        $"Duplicate gameplay definition '{definition.Id}'.");
                }

                definitions[offset] = definition;
                string objectSid = definition.Id.ObjectSid.ToString();
                if (!countryListsByObjectSid.TryGetValue(
                        objectSid,
                        out List<string> countries))
                {
                    countries = new List<string>();
                    countryListsByObjectSid.Add(objectSid, countries);
                }

                countries.Add(definition.Id.NationSid.ToString());
            }

            countriesByObjectSid = new Dictionary<string, IReadOnlyList<string>>(
                countryListsByObjectSid.Count,
                StringComparer.Ordinal);
            foreach ((string objectSid, List<string> countries) in
                     countryListsByObjectSid)
            {
                countriesByObjectSid.Add(objectSid, countries.AsReadOnly());
            }
        }

        public int Count => definitions.Length;
        public C3ExplosionCatalog? Explosions { get; }
        public C3HitRules Hits { get; }
        public C3CombatRules Combat { get; }
        public C3DeathRules Death { get; }
        // The catalog this one renumbers (InOrder), or null for one built
        // from its definitions.
        internal C3NationUnitCatalog? Root { get; }

        // The same definitions numbered in a match's order (C3MatchCatalog):
        // every one of them, each once.
        internal C3NationUnitCatalog InOrder(IReadOnlyList<C3NationUnitId> order)
        {
            if (order.Count != definitions.Length)
            {
                throw new ArgumentException("A catalog order names every definition once.", nameof(order));
            }

            C3NationUnit[] ordered = new C3NationUnit[order.Count];
            for (int offset = 0; offset < ordered.Length; offset++)
            {
                ordered[offset] = entries.TryGetValue(order[offset], out CatalogEntry entry)
                    ? entry.Definition
                    : throw new ArgumentException($"The catalog has no '{order[offset]}'.", nameof(order));
            }

            return new C3NationUnitCatalog(ordered, Explosions, Root ?? this, Hits, Combat, Death);
        }

        public bool TryGet(
            C3NationUnitId id,
            [NotNullWhen(true)] out C3NationUnit? definition)
        {
            if (entries.TryGetValue(id, out CatalogEntry entry))
            {
                definition = entry.Definition;
                return true;
            }

            definition = null;
            return false;
        }

        public bool TryResolve(
            C3NationUnitId id,
            out C3NationUnitIndex index,
            [NotNullWhen(true)] out C3NationUnit? definition)
        {
            if (entries.TryGetValue(id, out CatalogEntry entry))
            {
                index = entry.Index;
                definition = entry.Definition;
                return true;
            }

            index = default;
            definition = null;
            return false;
        }

        public bool TryGet(
            string countrySid,
            string objectSid,
            [NotNullWhen(true)] out C3NationUnit? definition)
        {
            if (string.IsNullOrWhiteSpace(countrySid) ||
                string.IsNullOrWhiteSpace(objectSid))
            {
                definition = null;
                return false;
            }

            return TryGet(
                new C3NationUnitId(countrySid, objectSid),
                out definition);
        }

        public IReadOnlyList<string> CountryCandidates(string objectSid)
        {
            if (string.IsNullOrWhiteSpace(objectSid))
            {
                return Array.Empty<string>();
            }

            string normalized = objectSid.Trim().ToLowerInvariant();
            return countriesByObjectSid.TryGetValue(
                normalized,
                out IReadOnlyList<string>? countries)
                ? countries
                : Array.Empty<string>();
        }

        public bool TryResolveEquivalentObject(
            string objectSid,
            out C3NationUnitIndex index,
            [NotNullWhen(true)] out C3NationUnit? definition)
        {
            index = default;
            definition = null;
            IReadOnlyList<string> countries = CountryCandidates(objectSid);
            if (countries.Count == 0)
            {
                return false;
            }

            C3NationUnitId firstId = new(countries[0], objectSid);
            CatalogEntry first = entries[firstId];
            for (int countryIndex = 1;
                 countryIndex < countries.Count;
                 countryIndex++)
            {
                C3NationUnitId candidateId = new(
                    countries[countryIndex],
                    objectSid);
                if (!HaveSameRuntimeValues(
                        first.Definition,
                        entries[candidateId].Definition))
                {
                    return false;
                }
            }

            index = first.Index;
            definition = first.Definition;
            return true;
        }

        public C3NationUnit DefinitionAt(int catalogOffset)
        {
            return definitions[catalogOffset];
        }

        public C3NationUnit DefinitionAt(C3NationUnitIndex index) =>
            index.IsResolved
                ? definitions[index.BlobArrayIndex - 1]
                : throw new ArgumentException("The definition index names no definition.", nameof(index));

        private static bool HaveSameRuntimeValues(C3NationUnit left, C3NationUnit right) =>
            ReferenceEquals(left.Definition, right.Definition);
        private readonly struct CatalogEntry
        {
            public CatalogEntry(
                C3NationUnitIndex index,
                C3NationUnit definition)
            {
                Index = index;
                Definition = definition;
            }

            public C3NationUnitIndex Index { get; }
            public C3NationUnit Definition { get; }
        }
    }
}
