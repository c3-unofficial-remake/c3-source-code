// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Gameplay;

namespace C3World
{
    // A match file's sids table: the match catalog's numbering (C3SidTable),
    // written once when the file is made and appended to when a match goes
    // on under an export with more SIDs.
    internal static class C3SidTables
    {
        private const int MaximumSidBytes = 256;

        internal static C3SidTable Read(C3MatchDatabase db)
        {
            List<C3NationUnitId> definitions = new();
            List<C3ResearchId> research = new();
            List<string> countries = new();
            foreach (C3SidKind kind in new[] { C3SidKind.Definition, C3SidKind.Research, C3SidKind.Country })
            {
                long next = 0;
                db.Query("SELECT idx,country,name,length(CAST(country AS BLOB)),length(CAST(name AS BLOB)) FROM sids " +
                    "WHERE kind=@p1 ORDER BY idx", row =>
                {
                    if (row.GetInt64(0) != next++) throw new InvalidDataException("The match file's SID numbering has gaps.");
                    if (row.GetInt64(3) > MaximumSidBytes || row.GetInt64(4) > MaximumSidBytes)
                        throw new InvalidDataException("The match file holds an oversized SID.");
                    string country = row.GetString(1);
                    string name = row.GetString(2);
                    try
                    {
                        switch (kind)
                        {
                            case C3SidKind.Definition: definitions.Add(new C3NationUnitId(country, name)); break;
                            case C3SidKind.Research: research.Add(new C3ResearchId(country, name)); break;
                            default:
                                if (country.Length == 0 || name.Length != 0) throw new ArgumentException("A country row names one country.");
                                countries.Add(country);
                                break;
                        }
                    }
                    catch (ArgumentException exception)
                    {
                        throw new InvalidDataException($"The match file holds an invalid SID: {exception.Message}", exception);
                    }
                }, (long)kind);
            }

            if (db.ScalarLong("SELECT count(*) FROM sids WHERE kind NOT IN (0,1,2)") != 0)
                throw new InvalidDataException("The match file holds SIDs of an unknown kind.");
            return new C3SidTable(definitions, research, countries);
        }

        // Writes what the file's table lacks of a numbering that numbers
        // what the file holds as the file does.
        internal static void Write(C3MatchDatabase db, C3SidTable table)
        {
            C3SidTable stored = Read(db);
            foreach (C3SidKind kind in new[] { C3SidKind.Definition, C3SidKind.Research, C3SidKind.Country })
                Same(stored.Count(kind) <= table.Count(kind));
            for (int index = 0; index < stored.Definitions.Count; index++)
                Same(stored.Definitions[index].Equals(table.Definitions[index]));
            for (int index = 0; index < stored.Research.Count; index++)
                Same(stored.Research[index].Equals(table.Research[index]));
            for (int index = 0; index < stored.Countries.Count; index++)
                Same(string.Equals(stored.Countries[index], table.Countries[index], StringComparison.OrdinalIgnoreCase));
            for (int index = stored.Definitions.Count; index < table.Definitions.Count; index++)
                Insert(db, C3SidKind.Definition, index, table.Definitions[index].NationSid.ToString(),
                    table.Definitions[index].ObjectSid.ToString());
            for (int index = stored.Research.Count; index < table.Research.Count; index++)
                Insert(db, C3SidKind.Research, index, table.Research[index].NationSid.ToString(),
                    table.Research[index].ResearchSid.ToString());
            for (int index = stored.Countries.Count; index < table.Countries.Count; index++)
                Insert(db, C3SidKind.Country, index, table.Countries[index], string.Empty);

            void Same(bool same)
            {
                if (!same) throw new InvalidOperationException("The match does not number by its file's SID table.");
            }
        }

        private static void Insert(C3MatchDatabase db, C3SidKind kind, int index, string country, string name) =>
            db.Execute("INSERT INTO sids VALUES(@p1,@p2,@p3,@p4)", (long)kind, (long)index, country, name);
    }
}
