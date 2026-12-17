// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace C3Runtime
{
    // Presets in the user database's presets table, a row per kind and name. A write the database does not take (a file
    // that cannot be used) is lost: the database has logged it.
    internal sealed class C3SqlitePresetStorage : IC3PresetStorage
    {
        private readonly C3UserDatabase database;

        internal C3SqlitePresetStorage(C3UserDatabase database) => this.database = database;

        public IReadOnlyList<C3SavedPreset> List(C3PresetKind kind) => database.Read(connection =>
        {
            var presets = new List<C3SavedPreset>();
            // A read-only file from a build before presets has no table.
            using (SqliteCommand table = C3UserDatabase.Command(connection,
                       "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'presets'"))
            {
                if (Convert.ToInt64(table.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) return presets;
            }
            using SqliteCommand command = C3UserDatabase.Command(connection,
                "SELECT name, payload FROM presets WHERE kind = $kind", ("$kind", KindName(kind)));
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read()) presets.Add(new C3SavedPreset(kind, reader.GetString(0), reader.GetString(1)));
            return presets;
        }, new List<C3SavedPreset>());

        public C3SavedPreset? Find(C3PresetKind kind, string name)
        {
            foreach (C3SavedPreset preset in List(kind))
                if (preset.Name == name) return preset;
            return null;
        }

        public void Save(C3SavedPreset preset) => database.Write(transaction =>
        {
            using SqliteCommand command = C3UserDatabase.Command(transaction,
                "INSERT INTO presets (kind, name, payload, created, changed) VALUES ($kind, $name, $payload, $now, $now) " +
                "ON CONFLICT (kind, name) DO UPDATE SET payload = excluded.payload, changed = excluded.changed",
                ("$kind", KindName(preset.Kind)), ("$name", preset.Name), ("$payload", preset.Payload),
                ("$now", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)));
            command.ExecuteNonQuery();
            return true;
        });

        public void Delete(C3PresetKind kind, string name) => database.Write(transaction =>
        {
            using SqliteCommand command = C3UserDatabase.Command(transaction,
                "DELETE FROM presets WHERE kind = $kind AND name = $name", ("$kind", KindName(kind)), ("$name", name));
            command.ExecuteNonQuery();
            return true;
        });

        // A kind a newer build adds is stored under its own name, which this
        // build never asks for.
        private static string KindName(C3PresetKind kind) => kind == C3PresetKind.Map ? "map" : "match";
    }
}
