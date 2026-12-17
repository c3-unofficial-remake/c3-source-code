// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace C3Runtime
{
    /// <summary>The process's installed Cossacks 3 root, its Workshop items and asset roots.</summary>
    public sealed class C3GameInstallation
    {
        private readonly object sync = new();
        private C3AddonRegistry? addons;

        public C3GameInstallation(C3Config config, IC3Workshop workshop, Func<string, bool>? unreadableGeneratorFile = null,
            string? addonsDirectory = null, IReadOnlyList<string>? addonFolders = null)
        {
            Config = config;
            AddonsDirectory = addonsDirectory ?? config.Paths.UserData.Addons;
            addonFoldersOverride = addonFolders;
            Workshop = workshop;
            UnreadableGeneratorFile = unreadableGeneratorFile;
        }

        public C3Config Config { get; }

        // The folder of the game's own scripts and built-in addons, and its
        // name both in the repository and in a player's StreamingAssets.
        public const string BuiltinFolder = "builtin";

        // Where this process reads that folder: the repository's own in the
        // editor, so it carries no .meta files; a player's build copies it
        // (C3BuiltinBuild). Catalog loads also start on worker threads, so
        // Unity's paths are read during initialization on the main thread.
        [C3ProcessShared("a fact of the build, the same for every root")]
        public static string Builtin { get; private set; } = string.Empty;

        // The build's version, which an addon names a range of as "game";
        // zero for a build without one.
        [C3ProcessShared("a fact of the build, the same for every root")]
        public static C3Version GameVersion { get; private set; }

        // A player's process entry calls this before it creates the process:
        // Unity does not order load hooks of one type, so a hook of its own
        // could run after the process reads these.
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [C3ProcessShared("captures the build's facts on the main thread")]
        internal static void CaptureBuild()
        {
            Builtin = Path.Combine(Application.isEditor ? Path.GetDirectoryName(Application.dataPath)! : Application.streamingAssetsPath,
                BuiltinFolder);
            GameVersion = C3Version.TryParse(Application.version, out C3Version version) ? version : default;
        }

        // The Workshop items this installation sees.
        internal IC3Workshop Workshop { get; }

        // Tests stand in for a game whose generator cannot read a file (a
        // missing DLC), without touching the shared game root; the
        // generation runs of this installation fail on it.
        internal Func<string, bool>? UnreadableGeneratorFile { get; }

        public C3AssetOverrides Overrides { get; private set; } = new();

        // A new map reads the player's own versions while the open map
        // keeps the versions it needs.
        internal C3GameInstallation WithoutAddonPins()
        {
            lock (sync)
            {
                if (pinned.Count == 0) return this;
                var local = new C3GameInstallation(Config, Workshop, UnreadableGeneratorFile, AddonsDirectory, addonFoldersOverride)
                {
                    Overrides = Overrides,
                    AddonVersions = AddonVersions,
                    Settings = Settings
                };
                if (addons != null && readVersions == null) local.Addons = addons;
                return local;
            }
        }

        // Loads check the installed manifests and retry addons whose files
        // changed after a failure.
        public C3AddonRegistry Addons
        {
            get => GetAddons(checkFiles: true);
            // Tests install their own, kept until null reads the installation again.
            internal set
            {
                lock (sync)
                {
                    addons = value;
                    readVersions = null;
                }
            }
        }

        // Drawing and translating controls can reuse the registry a load checked.
        internal C3AddonRegistry KnownAddons => GetAddons(checkFiles: false);

        private C3AddonRegistry GetAddons(bool checkFiles)
        {
            lock (sync)
            {
                IReadOnlyDictionary<string, string> pin = pinned;
                string chosen = AddonVersions?.Invoke() ?? string.Empty;
                string read = chosen + "|" + string.Join(";", pin.Select(each => each.Key + "=" + each.Value));
                if (addons == null || readVersions != null && (readVersions != read || checkFiles && addons.HasChanges()))
                {
                    addons = ReadAddons(pin, new C3SettingsValues { AddonVersions = chosen });
                    readVersions = read;
                }

                return addons;
            }
        }

        internal C3AddonRegistry AddonsFor(C3SettingsValues values)
        {
            lock (sync)
                return (AddonVersions?.Invoke() ?? string.Empty) == (values.AddonVersions ?? string.Empty) || readVersions == null
                    ? Addons : ReadAddons(pinned, values);
        }

        private C3AddonRegistry ReadAddons(IReadOnlyDictionary<string, string> pin, C3SettingsValues values) =>
            new(WithDownloads(C3AddonRegistry.Installed(this).ToList(), pin), GameVersion,
                id => pin.TryGetValue(id, out string? version) ? version : values.AddonVersion(id), DefaultEnabledAddons());

        private IReadOnlyList<string> DefaultEnabledAddons()
        {
            try { return Config.Server.DefaultEnabledAddons; }
            catch (C3CommandLineException) { return Array.Empty<string>(); }
        }

        // The installed addons, and for each version the file or room the
        // player is in needs and no installed copy is, the one downloaded
        // for it: downloads are no installed addons, and load on demand alone.
        private List<C3Addon> WithDownloads(List<C3Addon> installed, IReadOnlyDictionary<string, string> pin)
        {
            foreach ((string id, string version) in pin)
                if (!installed.Exists(addon => addon.Id == id && addon.Manifest.Version == version) &&
                    C3AddonNeeds.Downloaded(this, new C3AddonNeed(id, version)) is { } downloaded)
                    installed.Add(downloaded);
            return installed;
        }

        // Whether an addon is a copy downloaded for a file or a room.
        public bool IsDownloaded(C3Addon addon) =>
            Path.GetFullPath(addon.Directory).StartsWith(Path.GetFullPath(DownloadedDirectory) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

        // The chosen versions the addons were read with; null for a test's own registry.
        private string? readVersions;

        // The settings' chosen addon versions, read without loading them.
        internal Func<string?>? AddonVersions { get; set; }

        // The settings now, for the generator-only addons this end turned on.
        internal Func<C3SettingsValues>? Settings { get; set; }

        private IReadOnlyDictionary<string, string> pinned = new Dictionary<string, string>();

        // The versions the file or room the player is in needs, by id, which
        // load in place of the player's own choice until it leaves; the
        // settings never change. Null or empty unpins.
        public void Pin(IEnumerable<(string Id, string Version)>? versions)
        {
            Dictionary<string, string> next = new();
            foreach ((string id, string version) in versions ?? Array.Empty<(string, string)>()) next[id] = version;
            lock (sync) pinned = next;
        }

        // Whether the file or room the player is in holds this addon at its version.
        public bool Pinned(string id)
        {
            lock (sync) return pinned.ContainsKey(id);
        }

        // Reads the installed addons again, such as ones dropped into the
        // Addons folder since.
        public void ReloadAddons()
        {
            lock (sync)
                if (readVersions != null) addons = null;
        }

        // The player's own addons, one folder each.
        public string AddonsDirectory { get; }

        // The addons fetched for a file or a room, one folder per id and version.
        public string DownloadedDirectory => Path.Combine(AddonsDirectory, "downloaded");

        private readonly IReadOnlyList<string>? addonFoldersOverride;

        // The folders configured as "addons", relative to c3.json.
        public IReadOnlyList<string> AddonFolders()
        {
            if (addonFoldersOverride != null) return addonFoldersOverride;
            // Relative to the file that names them: the build's defaults or a c3.json.
            C3ConfigSources sources = Config.Sources;
            string directory = Path.GetDirectoryName(sources.FileNaming("addons") ?? sources.FilePath)
                ?? Config.ApplicationDirectory;
            List<string> roots = new();
            foreach (string path in Config.Server.Addons)
                if (!string.IsNullOrWhiteSpace(path)) roots.Add(Path.GetFullPath(Path.Combine(directory, path)));
            return roots;
        }

        public string ResolveGameRoot(string? configuredRoot = null)
        {
            if (!string.IsNullOrWhiteSpace(configuredRoot))
            {
                return C3GameRoot.Validate(configuredRoot, "configured game root");
            }

            string root = Config.Server.GameRoot;
            if (!string.IsNullOrWhiteSpace(root))
            {
                return C3GameRoot.Validate(root, "the game-root setting");
            }

            // The launcher finds the root or asks for it and passes it on;
            // the player looks for none of its own.
            throw new DirectoryNotFoundException(
                "No Cossacks 3 game root: start the game through its launcher, or set \"gameRoot\" in c3.json, C3_GAME_ROOT or -c3-game-root.");
        }
    }
}
