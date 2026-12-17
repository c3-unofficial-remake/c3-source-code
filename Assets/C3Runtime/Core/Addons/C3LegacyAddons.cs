// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Gameloop.Vdf;
using Gameloop.Vdf.Linq;

namespace C3Runtime
{
    // How much of an original Workshop item the game loads.
    public enum C3LegacySupport { Supported, Partial, Unsupported }

    public sealed class C3LegacyAddon
    {
        public C3LegacyAddon(ulong item, C3LegacySupport support, IReadOnlyList<string> ignored, bool gameplay = false)
        {
            Item = item;
            Support = support;
            Ignored = ignored;
            Gameplay = gameplay;
        }

        // The Workshop item its folder is named by; 0 for a folder no item names.
        public ulong Item { get; }
        // Whether the item holds scripts: it is then a common addon, and its
        // data folder overlays the game's in the data stages unless its
        // adapter reads it by address alone.
        public bool Gameplay { get; }
        public C3LegacySupport Support { get; }
        // The kinds of content in the item the game does not load.
        public IReadOnlyList<string> Ignored { get; }
    }

    // The original's mods as legacy addons: every installed one
    // is listed, classified by the paths inside it.
    public static class C3LegacyAddons
    {
        public const string IdPrefix = "workshop-";
        public const ulong SixteenPlayers = 3258435811;
        // A folder no Workshop item names goes by its own name.
        public const string FolderPrefix = "original-";
        public static string Id(ulong item) => IdPrefix + item.ToString(CultureInfo.InvariantCulture);

        // A legacy addon's id: its Workshop item's where its folder is named
        // by one, else one made of the folder's name, alike on every machine.
        public static string Id(string root)
        {
            if (ItemOf(root) is { } item) return Id(item);
            string name = Path.GetFileName(root.TrimEnd('/', '\\'));
            var id = new System.Text.StringBuilder();
            foreach (char character in name.ToLowerInvariant())
                if (character is >= 'a' and <= 'z' or >= '0' and <= '9') id.Append(character);
                else if (id.Length != 0 && id[^1] != '-') id.Append('-');
            string text = id.ToString().TrimEnd('-');
            // A name of no Latin letters or digits at all.
            if (text.Length == 0)
            {
                using var sha = System.Security.Cryptography.SHA256.Create();
                text = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(name)), 0, 6)
                    .Replace("-", string.Empty).ToLowerInvariant();
            }
            return FolderPrefix + text;
        }

        // The Workshop item an addon id names, or null for another addon's.
        public static ulong? Item(string id) =>
            id.StartsWith(IdPrefix, StringComparison.Ordinal) &&
            ulong.TryParse(id.Substring(IdPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out ulong item)
                ? item
                : null;

        // The folder a legacy addon's id names when no Workshop item does, or null.
        public static string? Folder(string id) =>
            id.StartsWith(FolderPrefix, StringComparison.Ordinal) ? id.Substring(FolderPrefix.Length) : null;

        // The Workshop item a folder is named by, or null.
        public static ulong? ItemOf(string root) =>
            ulong.TryParse(Path.GetFileName(root.TrimEnd('/', '\\')), NumberStyles.None, CultureInfo.InvariantCulture, out ulong item)
                ? item
                : null;

        // The items whose adapter takes its maps alone: their data folders lie
        // over nothing and are read by address only, so the rest of the mod
        // (its scripts, texts, generator files, art and sounds) reaches no
        // match.
        private static readonly IReadOnlyCollection<ulong> ReadByAddress = new HashSet<ulong> { SixteenPlayers };

        // The folder under an item's data that its adapter reads (ReadByAddress).
        private const string AdaptedMaps = "gen/terrainmasks.dlc5/";

        // Whether a legacy addon's data folder lies over the game's.
        internal static bool Overlays(ulong item) => !ReadByAddress.Contains(item);

        // Whether a folder is a legacy addon: it holds a mod.ini, a data folder or both.
        public static bool LooksLike(string folder) =>
            File.Exists(Path.Combine(folder, "mod.ini")) || Directory.Exists(Path.Combine(folder, "data"));

        // Whether an asset override is read whole: an item the game handles
        // itself, or a folder of files that is no legacy addon, which a
        // named one's mod.ini tells apart. Another legacy addon gives only
        // the content the game reads (Loads).
        public static bool LoadsWhole(string root) =>
            ItemOf(root) is { } item ? C3WorkshopAssets.Handles(item) : !File.Exists(Path.Combine(root, "mod.ini"));

        // Whether a file of a legacy addon read for its content loads.
        public static bool Loads(string root, string file)
        {
            string data = Path.Combine(root, "data");
            return C3FileResolver.Contains(data, file) && IgnoredKind(Path.GetRelativePath(data, file)) == null;
        }

        // Enumerable.Contains keeps the set's lookup and comparer.
        private static readonly IReadOnlyCollection<string> Loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".dds", ".tga", ".bmp", ".png", ".jpg", ".osm", ".md2", ".oss", ".tlf", ".aaf", ".ogg", ".wav", ".snd",
            ".mat", ".lib", ".palette", ".season", ".presets"
        };

        // What a file under an item's data folder is, when the game does
        // not load it; null when it does. path is relative to data.
        // An item that holds scripts gives its scripts, settings, texts and
        // sections to the data stages as well.
        internal static string? IgnoredKind(string path, bool gameplay = false)
        {
            string? kind = ContentKind(path);
            return gameplay && kind is "scripts" or "settings" or "texts" or "other files" ? null : kind;
        }

        private static string? ContentKind(string path)
        {
            string normalized = path.Replace('\\', '/').ToLowerInvariant();
            string folder = normalized.Split('/')[0];
            string extension = Path.GetExtension(path).ToLowerInvariant();
            // The map generator reads the game's own data alone.
            if (folder is "gen" or "pattern" || extension == ".pattern" || normalized == "game/var/generator.cfg")
                return "generator data";
            // Only unit and scenery initial states run in the gameplay stage.
            if (extension == ".inc" && !IsInitialState(normalized)) return "other scripts";
            if (extension is ".script" or ".inc" or ".global" || folder is "scripts" or "gui") return "scripts";
            if (extension == ".map" || folder == "maps") return "maps";
            if (extension is ".cfg" or ".ini") return "settings";
            if (folder == "locale") return "texts";
            if (folder == "shaders") return "shaders";
            return Loaded.Contains(extension) ? null : "other files";
        }

        private static bool IsInitialState(string path) => path.Replace('\\', '/').ToLowerInvariant() is
            "scripts/units/unit.inc/initial.inc" or "scripts/env/env.inc/initial.inc";

        public static C3LegacyAddon Classify(string root, ulong item)
        {
            if (C3WorkshopAssets.Handles(item)) return new C3LegacyAddon(item, C3LegacySupport.Supported, Array.Empty<string>());
            string data = Path.Combine(root, "data");
            string[] files = Directory.Exists(data)
                ? C3FileResolver.EnumerateFiles(data).Select(file => Path.GetRelativePath(data, file)).ToArray()
                : Array.Empty<string>();
            // The gameplay stage reads scripts, their shared constants and initial states.
            bool gameplay = files.Any(file => Path.GetExtension(file).Equals(".script", StringComparison.OrdinalIgnoreCase) ||
                file.Replace('\\', '/').Equals("scripts/dmscript.global", StringComparison.OrdinalIgnoreCase) || IsInitialState(file));
            bool loads = false;
            SortedSet<string> ignored = new(StringComparer.Ordinal);
            if (ReadByAddress.Contains(item))
            {
                foreach (string file in files.Where(file => !file.Replace('\\', '/').StartsWith(AdaptedMaps, StringComparison.OrdinalIgnoreCase)))
                    // Its .map files are no match's either, but the mod's maps are
                    // what the player turns it on for: they are not listed.
                    if (ContentKind(file) is not "maps" and var kind) ignored.Add(kind ?? "art and sounds");
                return new C3LegacyAddon(item, C3LegacySupport.Partial, ignored.ToArray(), gameplay);
            }
            foreach (string file in files)
            {
                if (IgnoredKind(file, gameplay) is { } kind) ignored.Add(kind);
                else loads = true;
            }
            return new C3LegacyAddon(item, !loads ? C3LegacySupport.Unsupported
                : ignored.Count != 0 ? C3LegacySupport.Partial : C3LegacySupport.Supported, ignored.ToArray(), gameplay);
        }

        // The items that are another's fork and read its files: the AoP
        // balance mod names Mod 16 Players' masks rather than ship its own.
        [C3ProcessShared("constant table")]
        private static readonly IReadOnlyDictionary<ulong, ulong> Requires = new Dictionary<ulong, ulong> { [3769798567] = SixteenPlayers };

        // An item as an addon: presentation only. Its name is the title its
        // own mod.ini gives, the file the original's Workshop tool writes
        // into every item; an item without one goes by its id, a folder no
        // item names by its name.
        public static C3Addon Read(string root)
        {
            string full = Path.GetFullPath(root);
            ulong item = ItemOf(full) ?? 0;
            string stamp = Stamp(full);
            Parsed parsed = ReadItems.TryGetValue(full, out Parsed? known) && known.Item == item && known.Stamp == stamp
                ? known
                : ReadItems[full] = Parse(full, item, stamp);
            return new C3Addon(root, new C3AddonManifest
                {
                    Id = Id(full), Name = parsed.Name, Icon = parsed.Icon,
                    Gameplay = parsed.Legacy.Gameplay ? new C3AddonManifest.GameplaySection() : null,
                    Dependencies = Requires.TryGetValue(item, out ulong needed)
                        ? new[] { new C3AddonManifest.Dependency { Id = Id(needed) } }
                        : Array.Empty<C3AddonManifest.Dependency>()
                },
                C3AddonSource.Legacy, parsed.Legacy);
        }

        // Each item read once per update, for every root: reading walks
        // every file of the item.
        [C3ProcessShared("content-keyed: Workshop item folders by path and Steam update or write time")]
        private static readonly ConcurrentDictionary<string, Parsed> ReadItems = new(StringComparer.OrdinalIgnoreCase);

        // Steam's update times of a library's Workshop items, by item id, per
        // appworkshop_<app>.acf and its write time.
        [C3ProcessShared("content-keyed: Steam's Workshop manifests by path and write time")]
        private static readonly ConcurrentDictionary<string, (DateTime Written, IReadOnlyDictionary<string, string> Updated)>
            SteamUpdates = new(StringComparer.OrdinalIgnoreCase);

        private sealed class Parsed
        {
            public Parsed(ulong item, string stamp, string name, string? icon, C3LegacyAddon legacy)
            {
                Item = item;
                Stamp = stamp;
                Name = name;
                Icon = icon;
                Legacy = legacy;
            }

            // The Workshop item its folder is named by; 0 for a folder no item names.
        public ulong Item { get; }
            public string Stamp { get; }
            public string Name { get; }
            public string? Icon { get; }
            public C3LegacyAddon Legacy { get; }
        }

        // What marks an update of the item: Steam's update time where its
        // library lists it, else its folder's and its mod.ini's write times.
        // An update can change files deep in data/ and leave both unchanged.
        private static string Stamp(string root)
        {
            if (SteamUpdated(root) is { } updated) return "steam " + updated;
            return "files " + Directory.GetLastWriteTimeUtc(root).Ticks.ToString(CultureInfo.InvariantCulture) + " " +
                File.GetLastWriteTimeUtc(Path.Combine(root, "mod.ini")).Ticks.ToString(CultureInfo.InvariantCulture);
        }

        // An item of steamapps/workshop/content/<app>/<item> is listed in
        // steamapps/workshop/appworkshop_<app>.acf.
        private static string? SteamUpdated(string root)
        {
            DirectoryInfo? app = Directory.GetParent(root);
            DirectoryInfo? workshop = app?.Parent?.Parent;
            if (app == null || workshop == null) return null;
            string manifest = Path.Combine(workshop.FullName, $"appworkshop_{app.Name}.acf");
            if (!File.Exists(manifest)) return null;
            DateTime written = File.GetLastWriteTimeUtc(manifest);
            if (!SteamUpdates.TryGetValue(manifest, out var known) || known.Written != written)
                SteamUpdates[manifest] = known = (written, ReadSteamUpdates(manifest));
            return known.Updated.TryGetValue(Path.GetFileName(root), out string? updated) ? updated : null;
        }

        private static IReadOnlyDictionary<string, string> ReadSteamUpdates(string manifest)
        {
            var updated = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                VProperty workshop = VdfConvert.Deserialize(File.ReadAllText(manifest));
                if (workshop.Value["WorkshopItemsInstalled"] is VObject installed)
                    foreach (VProperty item in installed.Children<VProperty>())
                        if (item.Value["timeupdated"]?.Value<string>() is { Length: > 0 } time)
                            updated[item.Key] = time;
            }
            catch (Exception exception) when (exception is IOException or VdfException or InvalidOperationException)
            {
                // The items' own write times stand in.
                UnityEngine.Debug.LogWarning($"Steam Workshop manifest {manifest} is unreadable: {exception.Message}");
            }

            return updated;
        }

        private static Parsed Parse(string root, ulong item, string stamp)
        {
            string name = item != 0 ? $"Workshop mod {item}" : Path.GetFileName(root);
            string ini = Path.Combine(root, "mod.ini");
            if (File.Exists(ini))
                foreach (string line in File.ReadLines(ini))
                {
                    string[] pair = line.Split('=', 2);
                    if (pair.Length == 2 && pair[0].Trim() == "title" && pair[1].Trim().Length != 0) name = pair[1].Trim();
                }
            // Its icon is the picture it shows on the Workshop: the first under data/images, else beside mod.ini.
            string? icon = new[] { Path.Combine(root, "data", "images"), root }.Where(Directory.Exists)
                .SelectMany(folder => Directory.GetFiles(folder).OrderBy(file => file, StringComparer.Ordinal))
                .FirstOrDefault(file => Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".png");
            return new Parsed(item, stamp, name, icon == null ? null : Path.GetRelativePath(root, icon),
                Classify(root, item));
        }

        // The items in Steam's Workshop folders: the ones the game handles
        // itself in their own order, then the others by id.
        public static IEnumerable<C3Addon> Installed(C3GameInstallation install) => install.Workshop.Items()
            .Where(found => found.Item != 0)
            .OrderBy(found => C3WorkshopAssets.Handled.ToList().IndexOf(found.Item) is var place && place >= 0 ? place : int.MaxValue)
            .ThenBy(found => found.Item)
            .Select(found => Read(found.Root));
    }
}
