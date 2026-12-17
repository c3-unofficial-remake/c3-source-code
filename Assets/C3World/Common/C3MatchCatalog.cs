// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Gameplay;

namespace C3World
{
    // The kinds of identifier a match numbers, as the sids table stores them.
    internal enum C3SidKind : byte
    {
        Definition = 0,
        Research = 1,
        Country = 2
    }

    // A match's numbering as SIDs, per kind in match order: what a match file
    // stores in its sids table and the bootstrap sends.
    internal sealed class C3SidTable
    {
        public static readonly C3SidTable Empty = new(Array.Empty<C3NationUnitId>(),
            Array.Empty<C3ResearchId>(), Array.Empty<string>());

        public C3SidTable(IReadOnlyList<C3NationUnitId> definitions, IReadOnlyList<C3ResearchId> research,
            IReadOnlyList<string> countries)
        {
            Definitions = definitions;
            Research = research;
            Countries = countries;
        }

        public IReadOnlyList<C3NationUnitId> Definitions { get; }
        public IReadOnlyList<C3ResearchId> Research { get; }
        public IReadOnlyList<string> Countries { get; }

        public int Count(C3SidKind kind) => kind switch
        {
            C3SidKind.Definition => Definitions.Count,
            C3SidKind.Research => Research.Count,
            _ => Countries.Count
        };
    }

    // The match catalog: the only mapping between the SIDs a
    // match names and the numbers its server, clients, snapshots and replay
    // feed use. A new match numbers the whole export in export order; a match
    // file keeps its own numbering for good, under any export, with the SIDs
    // it lacks appended (For). The world's gameplay definition catalog, and
    // so its blob, is laid out in this order, so a definition index is one
    // array lookup.
    public sealed class C3MatchCatalog
    {
        private readonly C3ResearchId[] research;
        private readonly Dictionary<C3ResearchId, uint> researchIndices;
        private readonly string[] countries;
        private readonly Dictionary<string, uint> countryIndices;
        // The definitions' ids in match order when no definitions stand
        // behind them (Names); null otherwise.
        private readonly IReadOnlyList<C3NationUnitId>? names;

        private C3MatchCatalog(C3NationUnitCatalog definitions, C3ResearchId[] research, string[] countries,
            IReadOnlyList<C3NationUnitId>? names = null)
        {
            Definitions = definitions;
            this.names = names;
            this.research = research;
            this.countries = countries;
            researchIndices = new Dictionary<C3ResearchId, uint>(research.Length);
            for (int index = 0; index < research.Length; index++)
            {
                if (!researchIndices.TryAdd(research[index], (uint)index))
                    throw new InvalidDataException($"The match catalog names research '{research[index]}' twice.");
            }

            countryIndices = new Dictionary<string, uint>(countries.Length, StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < countries.Length; index++)
            {
                if (!countryIndices.TryAdd(countries[index], (uint)index))
                    throw new InvalidDataException($"The match catalog names country '{countries[index]}' twice.");
            }
        }

        // The definitions in match order: a C3NationUnitIndex is an
        // offset here plus one.
        public C3NationUnitCatalog Definitions { get; }
        public int ResearchCount => research.Length;
        public int CountryCount => countries.Length;

        // The export's own numbering, as a new match takes it.
        internal static C3MatchCatalog ForExport(C3NationUnitCatalog? definitions, C3ResearchCatalog? catalog,
            IReadOnlyList<string> countries)
        {
            definitions ??= new C3NationUnitCatalog(Array.Empty<C3NationUnit>());
            C3ResearchId[] research = new C3ResearchId[catalog?.Count ?? 0];
            for (int index = 0; index < research.Length; index++) research[index] = catalog!.ResearchAt(index);
            string[] slots = new string[countries.Count];
            for (int index = 0; index < slots.Length; index++) slots[index] = countries[index];
            return new C3MatchCatalog(definitions, research, slots);
        }

        // A stored numbering alone, without the data its definitions come
        // from: it names what a file's numbers stand for, so a reader needs
        // no game install, and it numbers no id.
        internal static C3MatchCatalog Names(C3SidTable table)
        {
            var research = new C3ResearchId[table.Research.Count];
            for (int index = 0; index < research.Length; index++) research[index] = table.Research[index];
            var countries = new string[table.Countries.Count];
            for (int index = 0; index < countries.Length; index++) countries[index] = table.Countries[index];
            return new C3MatchCatalog(new C3NationUnitCatalog(Array.Empty<C3NationUnit>()), research, countries,
                table.Definitions);
        }

        // A stored numbering under this export: kept as it is, with what the
        // export has beyond it appended in export order. A SID the export
        // lacks fails here, before anything is decoded with the numbering.
        internal static C3MatchCatalog For(C3SidTable table, C3MatchCatalog export)
        {
            List<string> missing = new();
            C3NationUnitCatalog exported = export.Definitions;
            List<C3NationUnitId> definitions = new(exported.Count);
            HashSet<C3NationUnitId> named = new();
            foreach (C3NationUnitId id in table.Definitions)
            {
                if (!named.Add(id)) throw new InvalidDataException($"The match catalog names '{id}' twice.");
                if (exported.TryGet(id, out _)) definitions.Add(id);
                else missing.Add("object " + id);
            }

            for (int offset = 0; offset < exported.Count; offset++)
            {
                C3NationUnitId id = exported.DefinitionAt(offset).Id;
                if (!named.Contains(id)) definitions.Add(id);
            }

            List<C3ResearchId> research = new(export.research.Length);
            foreach (C3ResearchId id in table.Research)
            {
                if (export.researchIndices.ContainsKey(id)) research.Add(id);
                else missing.Add("research " + id);
            }

            HashSet<C3ResearchId> stored = new(table.Research);
            foreach (C3ResearchId id in export.research)
                if (!stored.Contains(id)) research.Add(id);

            List<string> countries = new(export.countries.Length);
            foreach (string country in table.Countries)
            {
                if (export.countryIndices.ContainsKey(country)) countries.Add(country);
                else missing.Add("country " + country);
            }

            HashSet<string> storedCountries = new(table.Countries, StringComparer.OrdinalIgnoreCase);
            foreach (string country in export.countries)
                if (!storedCountries.Contains(country)) countries.Add(country);

            if (missing.Count != 0)
            {
                throw new InvalidDataException(
                    $"The match names {missing.Count} identifiers this export lacks, first {string.Join(", ", missing.GetRange(0, Math.Min(5, missing.Count)))}.");
            }

            bool same = research.Count == export.research.Length && countries.Count == export.countries.Length;
            for (int offset = 0; same && offset < definitions.Count; offset++)
                same = definitions[offset].Equals(exported.DefinitionAt(offset).Id);
            for (int index = 0; same && index < research.Count; index++)
                same = research[index].Equals(export.research[index]);
            for (int index = 0; same && index < countries.Count; index++)
                same = string.Equals(countries[index], export.countries[index], StringComparison.OrdinalIgnoreCase);
            if (same) return export;
            return new C3MatchCatalog(
                definitions.Count == exported.Count && SameDefinitions(definitions, exported)
                    ? exported
                    : exported.InOrder(definitions),
                research.ToArray(), countries.ToArray());
        }

        private static bool SameDefinitions(List<C3NationUnitId> definitions, C3NationUnitCatalog catalog)
        {
            for (int offset = 0; offset < definitions.Count; offset++)
                if (!definitions[offset].Equals(catalog.DefinitionAt(offset).Id)) return false;
            return true;
        }

        internal bool SameNumbering(C3MatchCatalog other)
        {
            if (Definitions.Count != other.Definitions.Count || research.Length != other.research.Length ||
                countries.Length != other.countries.Length) return false;
            for (int offset = 0; offset < Definitions.Count; offset++)
                if (!Definitions.DefinitionAt(offset).Id.Equals(other.Definitions.DefinitionAt(offset).Id)) return false;
            for (int index = 0; index < research.Length; index++)
                if (!research[index].Equals(other.research[index])) return false;
            for (int index = 0; index < countries.Length; index++)
                if (!string.Equals(countries[index], other.countries[index], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        internal C3SidTable Table()
        {
            C3NationUnitId[] definitions = new C3NationUnitId[Definitions.Count];
            for (int offset = 0; offset < definitions.Length; offset++) definitions[offset] = Definitions.DefinitionAt(offset).Id;
            return new C3SidTable(definitions, research, countries);
        }

        internal C3NationUnitIndex Index(in C3NationUnitId id) =>
            Definitions.TryResolve(id, out C3NationUnitIndex index, out _)
                ? index
                : throw new ArgumentException($"The gameplay definition '{id}' is not in the match catalog.", nameof(id));

        internal C3NationUnitId Definition(C3NationUnitIndex index) =>
            !index.IsResolved || index.Value > (names?.Count ?? Definitions.Count)
                ? throw new C3WireFormatException("The object identity is unknown.")
                : names != null
                    ? names[index.BlobArrayIndex - 1]
                    : Definitions.DefinitionAt(index.BlobArrayIndex - 1).Id;

        // An id's number, 0 for none (the default id or one the catalog
        // lacks, as a command may name), and back.
        internal C3NationUnitIndex IndexOrNone(in C3NationUnitId id) =>
            id.IsValid && Definitions.TryResolve(id, out C3NationUnitIndex index, out _) ? index : default;

        internal C3NationUnitId IdOrNone(C3NationUnitIndex index) =>
            index.IsResolved ? Definition(index) : default;

        internal C3ResearchIndex ResearchIndexOrNone(in C3ResearchId id) =>
            id.IsValid && researchIndices.TryGetValue(id, out uint position) ? C3ResearchIndex.FromPosition(position) : default;

        internal C3ResearchId ResearchOrNone(C3ResearchIndex index) =>
            index.IsResolved ? Research(index.Position) : default;

        internal uint ResearchIndex(in C3ResearchId id) =>
            researchIndices.TryGetValue(id, out uint index)
                ? index
                : throw new ArgumentException($"The research '{id}' is not in the match catalog.", nameof(id));

        internal C3ResearchId Research(uint index) =>
            index < research.Length
                ? research[index]
                : throw new C3WireFormatException("The research identity is unknown.");

        internal uint CountryIndex(string countrySid) =>
            countryIndices.TryGetValue(countrySid, out uint index)
                ? index
                : throw new ArgumentException($"The country '{countrySid}' is not in the match catalog.", nameof(countrySid));

        internal string Country(uint index) =>
            index < countries.Length
                ? countries[index]
                : throw new C3WireFormatException("The country identity is unknown.");

        private const int MaximumRows = 1 << 20;
        private const int MaximumSidBytes = 256;

        // The numbering as SIDs, for a bootstrap: the countries the rows
        // name go once, the rows by their position among them.
        internal void Marshal(ref C3WireWriter writer)
        {
            List<string> names = new();
            Dictionary<string, uint> pooled = new(StringComparer.Ordinal);
            uint Pool(string country)
            {
                if (!pooled.TryGetValue(country, out uint at))
                {
                    at = (uint)names.Count;
                    pooled.Add(country, at);
                    names.Add(country);
                }

                return at;
            }

            foreach (string country in countries) Pool(country);
            foreach (C3ResearchId id in research) Pool(id.NationSid.ToString());
            for (int offset = 0; offset < Definitions.Count; offset++) Pool(Definitions.DefinitionAt(offset).Id.NationSid.ToString());
            writer.WriteVarUInt32((uint)names.Count);
            foreach (string name in names) writer.WriteString(name);
            writer.WriteVarUInt32((uint)countries.Length);
            foreach (string country in countries) writer.WriteVarUInt32(pooled[country]);
            writer.WriteVarUInt32((uint)research.Length);
            foreach (C3ResearchId id in research)
            {
                writer.WriteVarUInt32(pooled[id.NationSid.ToString()]);
                writer.WriteString(id.ResearchSid.ToString());
            }

            writer.WriteVarUInt32((uint)Definitions.Count);
            for (int offset = 0; offset < Definitions.Count; offset++)
            {
                C3NationUnitId id = Definitions.DefinitionAt(offset).Id;
                writer.WriteVarUInt32(pooled[id.NationSid.ToString()]);
                writer.WriteString(id.ObjectSid.ToString());
            }
        }

        internal static C3SidTable Unmarshal(ref C3WireReader reader)
        {
            string[] names = new string[Rows(ref reader)];
            for (int index = 0; index < names.Length; index++) names[index] = reader.ReadString(MaximumSidBytes);
            string Name(ref C3WireReader from)
            {
                uint at = from.ReadVarUInt32();
                return at < names.Length ? names[at] : throw new C3WireFormatException("The country identity is unknown.");
            }

            try
            {
                string[] countries = new string[Rows(ref reader)];
                for (int index = 0; index < countries.Length; index++) countries[index] = Name(ref reader);
                C3ResearchId[] research = new C3ResearchId[Rows(ref reader)];
                for (int index = 0; index < research.Length; index++)
                    research[index] = new C3ResearchId(Name(ref reader), reader.ReadString(MaximumSidBytes));
                C3NationUnitId[] definitions = new C3NationUnitId[Rows(ref reader)];
                for (int index = 0; index < definitions.Length; index++)
                    definitions[index] = new C3NationUnitId(Name(ref reader), reader.ReadString(MaximumSidBytes));
                return new C3SidTable(definitions, research, countries);
            }
            catch (ArgumentException exception)
            {
                throw new C3WireFormatException($"The match catalog holds an invalid SID: {exception.Message}");
            }
        }

        private static int Rows(ref C3WireReader reader)
        {
            uint count = reader.ReadVarUInt32();
            return count <= MaximumRows ? (int)count : throw new C3WireFormatException("The match catalog is too large.");
        }
    }
}
