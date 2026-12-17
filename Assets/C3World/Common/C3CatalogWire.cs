// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;

namespace C3World
{
    // Catalog entries on the wire and in match files: their number in the
    // match catalog (C3MatchCatalog), never their SIDs. Every end of a match
    // and every reader of its file numbers by the same catalog. Reads reject
    // a number the catalog lacks.
    internal static class C3CatalogWire
    {
        // The gameplay definition index (match offset + 1).
        public static void WriteObject(ref C3WireWriter writer, C3WorldCatalogs catalogs, in C3NationUnitId id) =>
            writer.WriteVarUInt32(catalogs.Match.Index(id).Value);

        public static C3NationUnitId ReadObject(ref C3WireReader reader, C3WorldCatalogs catalogs) =>
            catalogs.Match.Definition(new C3NationUnitIndex { Value = reader.ReadVarUInt32() });

        public static C3NationUnitIndex Index(C3WorldCatalogs catalogs, in C3NationUnitId id) =>
            catalogs.Match.Index(id);

        public static C3NationUnitId Object(C3WorldCatalogs catalogs, C3NationUnitIndex index) =>
            catalogs.Match.Definition(index);

        // Through the world's definitions, which are its match catalog's.
        public static C3NationUnitId Object(C3NationUnitCatalog definitions, C3NationUnitIndex index) =>
            index.IsResolved && index.Value <= definitions.Count
                ? definitions.DefinitionAt(index.BlobArrayIndex - 1).Id
                : throw new C3WireFormatException("The object identity is unknown.");

        public static void WriteResearch(ref C3WireWriter writer, C3WorldCatalogs catalogs, in C3ResearchId id) =>
            writer.WriteVarUInt32(catalogs.Match.ResearchIndex(id));

        public static C3ResearchId ReadResearch(ref C3WireReader reader, C3WorldCatalogs catalogs) =>
            catalogs.Match.Research(reader.ReadVarUInt32());
        public static void WriteCountry(ref C3WireWriter writer, C3WorldCatalogs catalogs, string countrySid) =>
            writer.WriteVarUInt32(catalogs.Match.CountryIndex(countrySid));

        public static string ReadCountry(ref C3WireReader reader, C3WorldCatalogs catalogs) =>
            catalogs.Match.Country(reader.ReadVarUInt32());
    }
}
