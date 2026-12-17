// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Microsoft.Data.Sqlite;

namespace C3Runtime
{
    // Profiles in the user database's profiles, profile_accounts and
    // remembered_matches tables. A write the database does not take (the
    // editor's read-only one, a file that cannot be used) holds in memory
    // for the session.
    internal sealed class C3SqliteProfileStorage : IC3ProfileStorage
    {
        private readonly C3UserDatabase database;
        private readonly C3MemoryProfileStorage memory = new();
        private readonly System.Collections.Generic.HashSet<(string, string)> heldKeys = new();
        private readonly System.Collections.Generic.HashSet<(string, string)> heldSessions = new();
        private readonly System.Collections.Generic.HashSet<string> heldMatches = new();

        internal C3SqliteProfileStorage(C3UserDatabase database) => this.database = database;

        public string? Read(string profile, C3ProfileField field)
        {
            if (memory.Read(profile, field) is { } held) return held;
            return database.Read<string?>(connection =>
            {
                if (!HasTables(connection)) return null;
                using SqliteCommand command = C3UserDatabase.Command(connection,
                    $"SELECT {Column(field)} FROM profiles WHERE id = $id", ("$id", profile));
                return command.ExecuteScalar() as string;
            }, null);
        }

        public void Write(string profile, C3ProfileField field, string value)
        {
            if (!database.Write(transaction =>
                {
                    using SqliteCommand command = C3UserDatabase.Command(transaction,
                        $"UPDATE profiles SET {Column(field)} = $value WHERE id = $id", ("$id", profile), ("$value", value));
                    return command.ExecuteNonQuery() == 1;
                }))
                memory.Write(profile, field, value);
        }

        public string? ReadGuestKey(string profile, string origin)
        {
            if (heldKeys.Contains((profile, origin))) return memory.ReadGuestKey(profile, origin);
            return database.Read<string?>(connection =>
            {
                if (!HasTables(connection)) return null;
                using SqliteCommand command = C3UserDatabase.Command(connection,
                    "SELECT guest_key FROM profile_accounts WHERE profile_id = $profile AND origin = $origin",
                    ("$profile", profile), ("$origin", origin));
                return command.ExecuteScalar() as string;
            }, null);
        }

        public void WriteGuestKey(string profile, string origin, string key)
        {
            if (database.Write(transaction =>
                {
                    using SqliteCommand command = C3UserDatabase.Command(transaction,
                        "INSERT INTO profile_accounts (profile_id, origin, guest_key) VALUES ($profile, $origin, $key) " +
                        "ON CONFLICT (profile_id, origin) DO UPDATE SET guest_key = excluded.guest_key",
                        ("$profile", profile), ("$origin", origin), ("$key", key));
                    command.ExecuteNonQuery();
                    return true;
                }))
                return;
            heldKeys.Add((profile, origin));
            memory.WriteGuestKey(profile, origin, key);
        }

        public C3AccountSession? ReadSession(string profile, string origin)
        {
            if (heldSessions.Contains((profile, origin))) return memory.ReadSession(profile, origin);
            return database.Read<C3AccountSession?>(connection =>
            {
                if (!HasTables(connection)) return null;
                using SqliteCommand command = C3UserDatabase.Command(connection,
                    "SELECT session, session_expires FROM profile_accounts WHERE profile_id = $profile AND origin = $origin",
                    ("$profile", profile), ("$origin", origin));
                using SqliteDataReader reader = command.ExecuteReader();
                return reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1)
                    ? new C3AccountSession(reader.GetString(0), reader.GetInt64(1))
                    : null;
            }, null);
        }

        // The coordinator's row is there already: C3Profile makes it with
        // its guest key first.
        public void WriteSession(string profile, string origin, C3AccountSession? session)
        {
            if (database.Write(transaction =>
                {
                    using SqliteCommand command = C3UserDatabase.Command(transaction,
                        "UPDATE profile_accounts SET session = $session, session_expires = $expires " +
                        "WHERE profile_id = $profile AND origin = $origin",
                        ("$profile", profile), ("$origin", origin),
                        ("$session", session == null ? (object)DBNull.Value : session.Session),
                        ("$expires", session == null ? (object)DBNull.Value : session.Expires));
                    command.ExecuteNonQuery();
                    return true;
                }))
                return;
            heldSessions.Add((profile, origin));
            memory.WriteSession(profile, origin, session);
        }

        public C3RememberedMatchRecord? ReadRememberedMatch(string profile)
        {
            if (heldMatches.Contains(profile)) return memory.ReadRememberedMatch(profile);
            return database.Read<C3RememberedMatchRecord?>(connection =>
            {
                if (!HasTables(connection)) return null;
                using SqliteCommand command = C3UserDatabase.Command(connection,
                    "SELECT address, port, room, coordinator, credential, setup, seen_at FROM remembered_matches WHERE profile_id = $profile",
                    ("$profile", profile));
                using SqliteDataReader reader = command.ExecuteReader();
                if (!reader.Read()) return null;
                return new C3RememberedMatchRecord(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : Newtonsoft.Json.JsonConvert.DeserializeObject<string[]>(reader.GetString(5)),
                    reader.GetInt64(6));
            }, null);
        }

        public void WriteRememberedMatch(string profile, C3RememberedMatchRecord? match)
        {
            if (database.Write(transaction =>
                {
                    using SqliteCommand command = match == null
                        ? C3UserDatabase.Command(transaction,
                            "DELETE FROM remembered_matches WHERE profile_id = $profile", ("$profile", profile))
                        : C3UserDatabase.Command(transaction,
                            "INSERT INTO remembered_matches (profile_id, address, port, room, coordinator, credential, setup, seen_at) " +
                            "VALUES ($profile, $address, $port, $room, $coordinator, $credential, $setup, $seen) " +
                            "ON CONFLICT (profile_id) DO UPDATE SET address = excluded.address, port = excluded.port, " +
                            "room = excluded.room, coordinator = excluded.coordinator, credential = excluded.credential, " +
                            "setup = excluded.setup, seen_at = excluded.seen_at",
                            ("$profile", profile), ("$address", match.Address), ("$port", match.Port), ("$room", match.Room),
                            ("$coordinator", match.Coordinator), ("$credential", match.Credential),
                            ("$setup", match.Setup == null ? (object)DBNull.Value : Newtonsoft.Json.JsonConvert.SerializeObject(match.Setup)),
                            ("$seen", match.SeenAt));
                    command.ExecuteNonQuery();
                    return true;
                }))
                return;
            heldMatches.Add(profile);
            memory.WriteRememberedMatch(profile, match);
        }

        // A read-only file from a build before the tables has none.
        private static bool HasTables(SqliteConnection connection)
        {
            using SqliteCommand command = C3UserDatabase.Command(connection,
                "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('profiles', 'profile_accounts', 'remembered_matches')");
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 3;
        }

        private static string Column(C3ProfileField field) => field switch
        {
            C3ProfileField.Nickname => "nickname",
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
    }
}
