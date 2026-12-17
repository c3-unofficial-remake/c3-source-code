// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SQLitePCL;

namespace C3Launcher
{
    /// <summary>Finds a GOG copy of Cossacks 3.</summary>
    // GOG sells the Windows build only: Linux finds it through Heroic, and
    // macOS has no GOG copy to find.
    internal static class C3GogInstallation
    {
        internal const long CossacksGogId = 1797227701;

        internal static string? Find()
        {
            if (OperatingSystem.IsWindows())
                return FindOnWindows(
                    SteamPath.SteamPath.ReadLocalMachineString($@"SOFTWARE\WOW6432Node\GOG.com\Games\{CossacksGogId}", "path"),
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        "GOG.com",
                        "Galaxy",
                        "storage",
                        "galaxy-2.0.db"));
            if (!OperatingSystem.IsLinux()) return null;
            string home = SteamPath.SteamPath.Home();
            string? config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            return FindInHeroic(new[]
            {
                Path.Combine(string.IsNullOrEmpty(config) ? Path.Combine(home, ".config") : config, "heroic"),
                Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic")
            });
        }

        // registryPath: the installers' registry value; Galaxy's library
        // database is the fallback when it is missing or stale.
        internal static string? FindOnWindows(string? registryPath, string galaxyDatabase) =>
            ExistingDirectory(registryPath) ?? FindInGalaxy(galaxyDatabase);

        internal static string? FindInGalaxy(string database)
        {
            if (!File.Exists(database)) return null;
            InitializeSqlite();
            try
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = database,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
                connection.Open();
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "SELECT installationPath FROM InstalledBaseProducts WHERE productId = $id";
                command.Parameters.AddWithValue("$id", CossacksGogId);
                return ExistingDirectory(command.ExecuteScalar() as string);
            }
            catch (SqliteException exception)
            {
                Warn($"GOG Galaxy library {database} could not be read: {exception.Message}");
                return null;
            }
        }

        internal static string? FindInHeroic(IEnumerable<string> configDirectories)
        {
            foreach (string directory in configDirectories)
            {
                string installed = Path.Combine(directory, "gog_store", "installed.json");
                if (!File.Exists(installed)) continue;
                JArray? games;
                try
                {
                    games = JObject.Parse(File.ReadAllText(installed))["installed"] as JArray;
                }
                catch (JsonException exception)
                {
                    Warn($"Heroic GOG installs {installed} could not be read: {exception.Message}");
                    continue;
                }

                if (games == null) continue;
                foreach (JToken game in games)
                {
                    if (game is JObject entry
                        && (string?)entry["appName"] == CossacksGogId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        && ExistingDirectory((string?)entry["install_path"]) is string path)
                    {
                        return path;
                    }
                }
            }

            return null;
        }

        // Only Windows reads SQLite here (Galaxy's database, the settings
        // file), and Windows 10 and later ship winsqlite3 in System32, so the
        // launcher bundles no SQLite.
        internal static void InitializeSqlite() => raw.SetProvider(new SQLite3Provider_winsqlite3());

        private static void Warn(string message) => Console.Error.WriteLine($"C3 launcher: {message}");

        private static string? ExistingDirectory(string? path) =>
            !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? Path.GetFullPath(path) : null;
    }
}
