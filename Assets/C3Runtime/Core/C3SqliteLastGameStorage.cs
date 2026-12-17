// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace C3Runtime
{
    // The last game in the user database's last_game table, a row per part. A write the database does not take (a file
    // that cannot be used) is lost: the database has logged it.
    internal sealed class C3SqliteLastGameStorage : IC3LastGameStorage
    {
        private readonly C3UserDatabase database;

        internal C3SqliteLastGameStorage(C3UserDatabase database) => this.database = database;

        public C3LastGamePart? Read(string part) => database.Read<C3LastGamePart?>(connection =>
        {
            // A read-only file from a build before the table has none.
            using (SqliteCommand table = C3UserDatabase.Command(connection,
                       "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'last_game'"))
            {
                if (Convert.ToInt64(table.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return null;
            }
            using SqliteCommand command = C3UserDatabase.Command(connection,
                "SELECT payload, preset FROM last_game WHERE part = $part", ("$part", part));
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            return new C3LastGamePart(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }, null);

        public void Write(string part, C3LastGamePart value) => database.Write(transaction =>
        {
            using SqliteCommand command = C3UserDatabase.Command(transaction,
                "INSERT INTO last_game (part, payload, preset, changed) VALUES ($part, $payload, $preset, $now) " +
                "ON CONFLICT (part) DO UPDATE SET payload = excluded.payload, preset = excluded.preset, changed = excluded.changed",
                ("$part", part), ("$payload", value.Payload), ("$preset", (object?)value.Preset ?? DBNull.Value),
                ("$now", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)));
            command.ExecuteNonQuery();
            return true;
        });
    }
}
