// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace C3Runtime
{
    // The folders the game writes and lists per user, all under one root
    // and one cache root: a player's and the editor's are Unity's per-user
    // data and cache folders, a server's its data folder, a test's its own
    // temporary ones. Game code takes every such path
    // from here.
    public sealed class C3UserData
    {
        public C3UserData(string root, string cache, string? maps = null, string? matches = null,
            string? addons = null, string? logs = null)
        {
            Root = Path.GetFullPath(root);
            Cache = Path.GetFullPath(cache);
            Maps = maps ?? Path.Combine(Root, "Maps");
            Matches = matches ?? Path.Combine(Root, "Matches");
            Addons = addons ?? Path.Combine(Root, "Addons");
            Logs = logs ?? Path.Combine(Root, "Logs");
            Working = Path.Combine(WorkingRoot, ProcessName);
        }

        // This OS process's working folder name. The process id alone is no
        // name: containers that share a data folder each run the game as the
        // same id, and one's start or room end would remove another's files
        // while it writes them.
        [C3ProcessShared("the OS process's own name, the same for every root of it")]
        private static readonly string ProcessName =
            System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + "-" +
            Guid.NewGuid().ToString("N");

        // The user's own folders. Unity answers them on the main thread only.
        public static C3UserData ForUser() => new(Application.persistentDataPath, Application.temporaryCachePath);

        // A dedicated or room server's own folders, under its data folder:
        // the configured one, else the working directory, else, when that is
        // read-only, Server/ in the per-user data folder. A configured
        // subfolder replaces its default; a relative one is under the data folder.
        public static C3UserData ForServer(C3ServerConfig server) =>
            ForServer(server, Environment.CurrentDirectory, Path.Combine(Application.persistentDataPath, "Server"));

        internal static C3UserData ForServer(C3ServerConfig server, string workingDirectory, string readOnlyFallback)
        {
            string root = server.DataFolder.Length != 0 ? Path.GetFullPath(server.DataFolder)
                : Writable(workingDirectory) ? workingDirectory : readOnlyFallback;
            string Folder(string configured, string name) =>
                Path.GetFullPath(Path.Combine(root, configured.Length != 0 ? configured : name));
            return new C3UserData(root, Folder(server.CacheFolder, "Cache"), Folder(server.MapFolder, "Maps"),
                Folder(server.MatchFolder, "Matches"), Folder(server.AddonFolder, "Addons"),
                Folder(server.LogFolder, "Logs"));
        }

        private static bool Writable(string directory)
        {
            try
            {
                string probe = Path.Combine(directory, ".c3-write-" + Guid.NewGuid().ToString("N"));
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                }

                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3: {directory} is read-only ({exception.Message}); the server keeps its data elsewhere.");
                return false;
            }
        }

        public string Root { get; }
        public string Cache { get; }

        // The editor's maps and its autosave (C3MapFiles).
        public string Maps { get; }
        // Match files: recordings, saves and replays (C3MatchFiles).
        public string Matches { get; }
        public string Screenshots => Path.Combine(Root, "Screenshots");
        // The video recorder's videos (C3RecorderMode).
        public string Videos => Path.Combine(Root, "Videos");
        // Where exec finds a script file by its path.
        public string Scripts => Path.Combine(Root, "Scripts");
        // The Addons folder (C3GameInstallation).
        public string Addons { get; }
        // A server's session logs.
        public string Logs { get; }
        // The player's database: settings and what else the player keeps (C3UserDatabase).
        public string UserDatabase => Path.Combine(Root, C3UserDatabase.FileName(C3Build.Kind == C3BuildKind.Production));
        public string FrameReport => Path.Combine(Root, "c3-player-frame-report.json");

        // Every process's working files, a folder each (C3MatchFiles.DeleteLeftoversAsync).
        public string WorkingRoot => Path.Combine(Cache, "Matches");
        // This process's working files, outside Matches so Load Game never
        // lists them: imports, received saves, replay checkpoint spills.
        public string Working { get; }
        // Where imports go, among the working files (C3MatchImport).
        public string Imported => Path.Combine(Working, "Imported");
        // The editor's map history files (C3EditorHistory).
        public string EditorHistory => Path.Combine(Cache, "editor-history");
        // Temporary recordings created only to serve external spectators;
        // stale leftovers from crashes are removed at startup (C3MatchFiles).
        public string SpectatorCache => Path.Combine(Cache, "Spectator");

        // The editor's replays, one per open map, which live only while it
        // is open (C3EditorReplay).
        public string EditorReplays => Path.Combine(Cache, "EditorReplays");
    }
}
