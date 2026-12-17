// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace C3Runtime
{
    // A profile's achievements in the user database's achievements table.
    internal sealed class C3SqliteAchievementStorage : IC3AchievementStorage
    {
        private readonly C3UserDatabase database;

        internal C3SqliteAchievementStorage(C3UserDatabase database) => this.database = database;

        public IReadOnlyDictionary<string, C3AchievementRecord> ReadAll(string profile) =>
            database.Read<IReadOnlyDictionary<string, C3AchievementRecord>>(connection =>
            {
                var records = new Dictionary<string, C3AchievementRecord>(StringComparer.Ordinal);
                if (!TableExists(connection)) return records;
                using SqliteCommand command = C3UserDatabase.Command(connection,
                    "SELECT achievement_id, progress, unlocked, marks FROM achievements WHERE profile_id = $profile",
                    ("$profile", profile));
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    string id = reader.GetString(0);
                    records[id] = new C3AchievementRecord(id, reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : C3AchievementRecord.ParseTime(reader.GetString(2)), reader.GetInt64(3));
                }
                return records;
            }, new Dictionary<string, C3AchievementRecord>(StringComparer.Ordinal));

        public void Write(string profile, IReadOnlyCollection<C3AchievementRecord> records) => database.Write(transaction =>
        {
            foreach (C3AchievementRecord record in records)
            {
                using SqliteCommand command = C3UserDatabase.Command(transaction,
                    "INSERT INTO achievements (profile_id, achievement_id, progress, unlocked, marks) " +
                    "VALUES ($profile, $id, $progress, $unlocked, $marks) " +
                    "ON CONFLICT (profile_id, achievement_id) DO UPDATE SET " +
                    "progress = excluded.progress, unlocked = excluded.unlocked, marks = excluded.marks",
                    ("$profile", profile),
                    ("$id", record.Id),
                    ("$progress", record.Progress),
                    ("$marks", record.Marks),
                    ("$unlocked", record.UnlockedUtc is { } time ? C3AchievementRecord.FormatTime(time) : DBNull.Value));
                command.ExecuteNonQuery();
            }
            return true;
        });

        public IReadOnlyList<string> Profiles() => database.Read<IReadOnlyList<string>>(connection =>
        {
            var list = new List<string>();
            if (!TableExists(connection)) return list;
            using SqliteCommand command = C3UserDatabase.Command(connection, "SELECT DISTINCT profile_id FROM achievements");
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read()) list.Add(reader.GetString(0));
            return list;
        }, Array.Empty<string>());

        private static bool TableExists(SqliteConnection connection)
        {
            using SqliteCommand check = C3UserDatabase.Command(connection,
                "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'achievements'");
            return Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
    }
}
