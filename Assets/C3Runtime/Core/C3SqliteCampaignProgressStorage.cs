// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace C3Runtime
{
    // A profile's campaign mission progress in the user database's
    // campaign_progress table.
    internal sealed class C3SqliteCampaignProgressStorage : IC3CampaignProgressStorage
    {
        private readonly C3UserDatabase database;

        internal C3SqliteCampaignProgressStorage(C3UserDatabase database) => this.database = database;

        public IReadOnlyDictionary<string, C3MissionProgressRecord> ReadAll(string profile) =>
            database.Read<IReadOnlyDictionary<string, C3MissionProgressRecord>>(connection =>
            {
                var records = new Dictionary<string, C3MissionProgressRecord>(StringComparer.OrdinalIgnoreCase);
                if (!TableExists(connection)) return records;
                using SqliteCommand command = C3UserDatabase.Command(connection,
                    "SELECT mission_id, campaign_id, completed, highest_difficulty, attempts, updated " +
                    "FROM campaign_progress WHERE profile_id = $profile",
                    ("$profile", profile));
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    string missionId = reader.GetString(0);
                    records[missionId] = new C3MissionProgressRecord(
                        missionId,
                        reader.GetString(1),
                        reader.GetInt64(2) != 0,
                        reader.GetInt32(3),
                        reader.GetInt32(4),
                        reader.GetString(5));
                }
                return records;
            }, new Dictionary<string, C3MissionProgressRecord>(StringComparer.OrdinalIgnoreCase));

        public void Write(string profile, C3MissionProgressRecord record) => database.Write(transaction =>
        {
            using SqliteCommand command = C3UserDatabase.Command(transaction,
                "INSERT INTO campaign_progress (profile_id, mission_id, campaign_id, completed, highest_difficulty, attempts, updated) " +
                "VALUES ($profile, $mission, $campaign, $completed, $difficulty, $attempts, $updated) " +
                "ON CONFLICT (profile_id, mission_id) DO UPDATE SET " +
                "campaign_id = excluded.campaign_id, " +
                "completed = excluded.completed, " +
                "highest_difficulty = excluded.highest_difficulty, " +
                "attempts = excluded.attempts, " +
                "updated = excluded.updated",
                ("$profile", profile),
                ("$mission", record.MissionId),
                ("$campaign", record.CampaignId),
                ("$completed", record.Completed ? 1 : 0),
                ("$difficulty", record.HighestDifficulty),
                ("$attempts", record.Attempts),
                ("$updated", record.UpdatedUtc));
            command.ExecuteNonQuery();
            return true;
        });

        public IReadOnlyList<string> Profiles() => database.Read<IReadOnlyList<string>>(connection =>
        {
            var list = new List<string>();
            if (!TableExists(connection)) return list;
            using SqliteCommand command = C3UserDatabase.Command(connection,
                "SELECT DISTINCT profile_id FROM campaign_progress");
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read()) list.Add(reader.GetString(0));
            return list;
        }, Array.Empty<string>());

        private static bool TableExists(SqliteConnection connection)
        {
            using SqliteCommand check = C3UserDatabase.Command(connection,
                "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'campaign_progress'");
            return Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
    }
}
