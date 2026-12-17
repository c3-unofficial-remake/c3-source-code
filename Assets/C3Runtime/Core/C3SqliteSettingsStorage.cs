// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;

namespace C3Runtime
{
    // Where settings persist, by key: the user database's settings, which
    // the game reads and writes and the launcher reads.
    internal interface IC3SettingsStorage
    {
        string? Read(string key);
        void Write(string key, string value);
    }

    // The keys settings are stored under.
    internal static class C3SettingsKeys
    {
        internal const string Settings = "c3.settings";
    }

    // Settings in the user database's settings table, a row per key. A
    // write the database does not take (the editor's read-only one, a file
    // that cannot be used) holds in memory for the session.
    internal sealed class C3SqliteSettingsStorage : IC3SettingsStorage
    {
        private readonly C3UserDatabase database;
        private readonly Dictionary<string, string> memory = new();

        internal C3SqliteSettingsStorage(C3UserDatabase database) => this.database = database;

        public string? Read(string key)
        {
            if (memory.TryGetValue(key, out string? held)) return held;
            return database.Read<string?>(connection =>
            {
                using var command = C3UserDatabase.Command(connection, "SELECT value FROM settings WHERE key = $key", ("$key", key));
                return command.ExecuteScalar() as string;
            }, null);
        }

        public void Write(string key, string value)
        {
            if (!database.Write(transaction =>
                {
                    Upsert(transaction, key, value);
                    return true;
                }))
                memory[key] = value;
        }

        private static void Upsert(Microsoft.Data.Sqlite.SqliteTransaction transaction, string key, string value)
        {
            using var command = C3UserDatabase.Command(transaction,
                "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
                ("$key", key), ("$value", value));
            command.ExecuteNonQuery();
        }
    }
}
