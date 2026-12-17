// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;

namespace C3Runtime
{
    // The user database's schema ladder (C3UserDatabase): step n takes a
    // file of version n to n + 1, and a new file climbs every step. Each
    // table belongs to one repository; a new one is a new step at the end,
    // and a change to a table is a step of its own, never an edit of a step
    // a player's file may have climbed. Not STRICT:
    // the launcher on Windows opens the file with the OS's SQLite, which
    // may predate it.
    internal static class C3UserDatabaseSchema
    {
        internal static readonly IReadOnlyList<string> Steps = new[]
        {
            // 1: settings by key (C3SqliteSettingsStorage).
            "CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID",
            // 2: saved presets by kind and name (C3SavedPresets).
            "CREATE TABLE presets (id INTEGER PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, payload TEXT NOT NULL, " +
            "created TEXT NOT NULL, changed TEXT NOT NULL, UNIQUE (kind, name))",
            // 3: the last game's settings by part, each with the preset it
            // was started from unchanged (C3SqliteLastGameStorage).
            "CREATE TABLE last_game (part TEXT PRIMARY KEY, payload TEXT NOT NULL, preset TEXT, changed TEXT NOT NULL) WITHOUT ROWID",
            // 4: the settings drop the one value that held the last game.
            "DELETE FROM settings WHERE key = 'c3.settings.custom-game'",
            // 5: profiles by id, an empty text for a value never set
            // (C3SqliteProfileStorage).
            "CREATE TABLE profiles (id TEXT PRIMARY KEY, nickname TEXT NOT NULL) WITHOUT ROWID",
            // 6: the one built-in profile.
            "INSERT INTO profiles (id, nickname) VALUES ('default', '')",
            // 7: a profile's standing with each coordinator by origin, its
            // guest key and its account session if signed in, and its
            // remembered match, one at most (C3SqliteProfileStorage).
            "CREATE TABLE profile_accounts (profile_id TEXT NOT NULL REFERENCES profiles (id), origin TEXT NOT NULL, " +
            "guest_key TEXT NOT NULL, session TEXT, session_expires INTEGER, PRIMARY KEY (profile_id, origin)) WITHOUT ROWID; " +
            "CREATE TABLE remembered_matches (profile_id TEXT PRIMARY KEY REFERENCES profiles (id), address TEXT NOT NULL, " +
            "port INTEGER NOT NULL, room TEXT NOT NULL, coordinator TEXT NOT NULL, credential TEXT NOT NULL, setup TEXT, " +
            "seen_at INTEGER NOT NULL) WITHOUT ROWID",
            // 8: a profile's progress in each campaign mission
            // (C3SqliteCampaignProgressStorage).
            "CREATE TABLE campaign_progress (profile_id TEXT NOT NULL REFERENCES profiles (id), mission_id TEXT NOT NULL, " +
            "campaign_id TEXT NOT NULL, completed INTEGER NOT NULL, highest_difficulty INTEGER NOT NULL, " +
            "attempts INTEGER NOT NULL, updated TEXT NOT NULL, PRIMARY KEY (profile_id, mission_id)) WITHOUT ROWID",
            // 9: a profile's progress toward each achievement, the marks of
            // one of separate deeds, and when it was unlocked
            // (C3SqliteAchievementStorage).
            "CREATE TABLE achievements (profile_id TEXT NOT NULL REFERENCES profiles (id), achievement_id TEXT NOT NULL, " +
            "progress INTEGER NOT NULL, unlocked TEXT, marks INTEGER NOT NULL, PRIMARY KEY (profile_id, achievement_id)) WITHOUT ROWID"
        };
    }
}
