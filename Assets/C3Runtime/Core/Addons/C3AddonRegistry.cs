// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace C3Runtime
{
    public enum C3AddonSource { BuiltIn, Local, Legacy }

    // An installed addon: its folder and manifest, and why it is not loaded
    // when it cannot be.
    public sealed class C3Addon
    {
        private readonly (string? Target, long Size, DateTime Written, DateTime Created) manifestStamp;
        private string? failedLoadStamp;

        public C3Addon(string directory, C3AddonManifest manifest, C3AddonSource source, C3LegacyAddon? legacy = null)
        {
            Directory = directory;
            Manifest = manifest;
            Source = source;
            Legacy = legacy;
            Refused = legacy is { Support: C3LegacySupport.Unsupported } ? "Holds nothing the game loads."
                : manifest.Core && source != C3AddonSource.BuiltIn ? "Only the game's own packages are core." : null;
            manifestStamp = ManifestStamp();
        }

        public string Directory { get; }
        public C3AddonManifest Manifest { get; }
        public C3AddonSource Source { get; }
        // What a legacy addon is: an original Workshop item.
        public C3LegacyAddon? Legacy { get; }
        public string Id => Manifest.Id;
        public string Name => Manifest.Name;
        public C3Version Version => C3Version.Parse(Manifest.Version);
        public string? Icon => Manifest.Icon == null ? null : C3FileResolver.Resolve(Directory, Manifest.Icon);
        public string? Refused { get; internal set; }
        internal bool ManifestUnreadable { get; private set; }

        internal static C3Addon? Unreadable(string directory, C3AddonSource source, C3AddonManifest? parsed, string reason)
        {
            string folder = Path.GetFileName(directory.TrimEnd('/', '\\'));
            string id = C3AddonManifest.IsId(parsed?.Id) ? parsed!.Id : folder;
            if (!C3AddonManifest.IsId(id) || id is C3AddonManifest.Game or C3AddonManifest.Api)
                return null;
            var manifest = new C3AddonManifest
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(parsed?.Name) ? folder : parsed!.Name,
                Version = C3Version.TryParse(parsed?.Version, out _) ? parsed!.Version : "0.0.0"
            };
            return new C3Addon(directory, manifest, source)
            {
                ManifestUnreadable = true, Refused = reason, failedLoadStamp = C3AddonSet.ContentStampOf(directory)
            };
        }

        // Whether its data folder lies over the game's in the data stages: a
        // Workshop item's does unless its adapter reads it by address alone.
        public bool Overlays => Legacy != null && C3LegacyAddons.Overlays(Legacy.Item);

        // The version the player chose, no longer installed, that this one
        // loads in place of (C3AddonRegistry).
        public string? Replaces { get; internal set; }

        // Found unable to load after the addons were listed.
        internal void Refuse(string reason, string stamp)
        {
            if (Refused != null) return;
            failedLoadStamp = stamp;
            Refused = reason;
        }

        internal bool HasChanges() => manifestStamp != ManifestStamp() ||
            failedLoadStamp is { } failed && failed != C3AddonSet.ContentStampOf(Directory);

        private (string? Target, long Size, DateTime Written, DateTime Created) ManifestStamp()
        {
            var file = new FileInfo(Path.Combine(Directory, C3AddonManifest.FileName));
            if (!file.Exists) return default;
            string? target = null;
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                target = C3FileResolver.PhysicalPath(file.FullName);
                if (target == null) return default;
                file = new FileInfo(target);
            }
            try { return (target, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return default; }
        }

        // A data layer is off until its player turns it on; a core package
        // is always on, and bots are on until turned off.
        public bool EnabledByDefault =>
            Manifest.Core || !ManifestUnreadable && Manifest.Gameplay == null && Manifest.Assets == null && Manifest.Texts == null && Manifest.Entry == null &&
            Legacy == null;
    }

    // The installed addons, in the order Installed finds them.
    public sealed class C3AddonRegistry
    {
        private readonly List<C3Addon> addons = new();
        private readonly Dictionary<string, List<C3Addon>> versions = new();
        private readonly HashSet<string> defaultEnabled;

        // game: the build's version; a development build's is zero and
        // meets every range. chosen: the version the player chose of an id
        // (C3SettingsValues.AddonVersions), or null. defaultEnabled: addon
        // ids from c3.json that start enabled until turned off.
        public C3AddonRegistry(IEnumerable<C3Addon> installed, C3Version game, Func<string, string?>? chosen = null,
            IEnumerable<string>? defaultEnabled = null)
        {
            this.defaultEnabled = new HashSet<string>(defaultEnabled ?? Array.Empty<string>(), StringComparer.Ordinal);
            List<string> ids = new();
            foreach (C3Addon addon in installed)
            {
                if (!versions.TryGetValue(addon.Id, out List<C3Addon>? copies))
                {
                    versions[addon.Id] = copies = new List<C3Addon>();
                    ids.Add(addon.Id);
                }

                // A core package and a Workshop item come in one version.
                int duplicate = copies.FindIndex(copy => copy.Manifest.Core || addon.Legacy != null ||
                    copy.Version.Equals(addon.Version));
                if (duplicate < 0)
                    copies.Add(addon);
                else if (copies[duplicate].ManifestUnreadable && !addon.ManifestUnreadable)
                    copies[duplicate] = addon;
                // A left-out copy is the player's to remove, not a fault.
                else if (!addon.ManifestUnreadable)
                    Debug.LogWarning($"C3 addon {addon.Directory} is not used: another addon already has id {addon.Id} in version {addon.Version}.");
            }

            // One version of an id is active: the chosen one, else the
            // highest that meets every range the other active addons name.
            Dictionary<string, C3Addon> active = new();
            HashSet<string> open = new();
            foreach (string id in ids)
            {
                List<C3Addon> copies = versions[id];
                copies.Sort((first, second) => second.Version.CompareTo(first.Version));
                string? wanted = chosen?.Invoke(id);
                C3Addon? held = wanted != null && C3Version.TryParse(wanted, out C3Version version)
                    ? copies.Find(copy => copy.Version.Equals(version)) : null;
                active[id] = held ?? copies.Find(copy => !copy.ManifestUnreadable) ?? copies[0];
                if (held == null) open.Add(id);
            }

            foreach (string id in open)
            {
                active[id] = versions[id].Find(copy => !copy.ManifestUnreadable && active.Values.All(other => other.Id == id ||
                    other.Manifest.Dependencies.All(dependency => dependency.Optional || dependency.Id != id ||
                        copy.Version.Satisfies(dependency.Version)))) ?? active[id];
                active[id].Replaces = chosen?.Invoke(id);
            }

            // An addon that requires a Workshop item is for its players alone:
            // without the item it is not there, so it is neither offered nor
            // loaded, and one turned on before is inactive. So is one that
            // requires such an addon.
            HashSet<string> absent = new();
            bool more = true;
            while (more)
            {
                more = false;
                foreach (string id in ids)
                    if (!absent.Contains(id) && active[id].Manifest.Dependencies.Any(dependency => !dependency.Optional &&
                            (C3LegacyAddons.Item(dependency.Id) != null && !versions.ContainsKey(dependency.Id) || absent.Contains(dependency.Id))))
                        more |= absent.Add(id);
            }

            addons.AddRange(ids.Where(id => !absent.Contains(id)).Select(id => active[id]));
            foreach (C3Addon addon in versions.Values.SelectMany(copies => copies))
                addon.Refused ??= Refusal(addon, game, new HashSet<string>());
        }

        public IReadOnlyList<C3Addon> Addons => addons;

        internal bool HasChanges() => versions.Values.Any(copies => copies.Exists(addon => addon.HasChanges()));

        public C3Addon? Find(string id) => addons.Find(addon => addon.Id == id);

        // Every installed version of an id, the highest first; one of them is active.
        public IReadOnlyList<C3Addon> Versions(string id) =>
            versions.TryGetValue(id, out List<C3Addon>? copies) ? copies : Array.Empty<C3Addon>();

        private string? Refusal(C3Addon addon, C3Version game, HashSet<string> chain)
        {
            // Lua written for no API version could break silently under any; a
            // Workshop item reaches no API.
            if (addon.Manifest.NeedsApi && addon.Legacy == null &&
                !addon.Manifest.Dependencies.Any(dependency => dependency.Id == C3AddonManifest.Api && !dependency.Optional))
                return $"Names no {C3AddonManifest.Api} version it needs; this is {C3AddonManifest.ApiVersion}.";

            if (!chain.Add(addon.Id)) return "Its dependencies form a cycle.";
            try
            {
                foreach (C3AddonManifest.Dependency dependency in addon.Manifest.Dependencies)
                {
                    if (dependency.Id is C3AddonManifest.Game or C3AddonManifest.Api)
                    {
                        bool isGame = dependency.Id == C3AddonManifest.Game;
                        C3Version version = isGame ? game : C3AddonManifest.ApiVersion;
                        if ((!isGame || !game.Equals(default)) && !version.Satisfies(dependency.Version))
                            return $"Needs {(isGame ? "game" : "addon API")} version {dependency.Version}; this is {version}.";
                        continue;
                    }

                    if (dependency.Optional) continue;
                    C3Addon? needed = Find(dependency.Id);
                    if (needed == null) return $"Needs {dependency.Id}, which is not installed.";
                    if (!needed.Version.Satisfies(dependency.Version))
                        return $"Needs {dependency.Id} version {dependency.Version}; {needed.Version} is installed.";
                    if ((needed.Refused ?? Refusal(needed, game, chain)) is { } reason) return $"Needs {dependency.Id}: {reason}";
                }
            }
            finally
            {
                chain.Remove(addon.Id);
            }

            return null;
        }

        public bool EnabledByDefault(C3Addon addon) =>
            addon.EnabledByDefault || defaultEnabled.Contains(addon.Id);

        // An adapter is on exactly while the item it adapts is.
        public bool Enabled(C3Addon addon, in C3SettingsValues settings) =>
            addon.Refused == null && (addon.Manifest.Core || Requested(addon, settings));

        // The player's choice even if the addon cannot currently load.
        internal bool Requested(C3Addon addon, in C3SettingsValues settings) =>
            addon.Manifest.Adapts is { } item
                ? Find(item) is { } adapted && Enabled(adapted, settings)
                : settings.AddonEnabled(addon.Id) ?? EnabledByDefault(addon);

        // The adapters that go with these addons, each after its item: what a
        // match that names the items loads.
        public IEnumerable<string> WithAdapters(IEnumerable<string> ids)
        {
            foreach (string id in ids)
            {
                yield return id;
                foreach (C3Addon adapter in addons)
                    if (adapter.Manifest.Adapts == id && adapter.Refused == null) yield return adapter.Id;
            }
        }

        // The enabled addons in load order: as the settings order them,
        // then as installed.
        public IReadOnlyList<C3Addon> Enabled(C3SettingsValues settings) => LoadOrder(settings.AddonOrderIds
            .Concat(addons.Select(addon => addon.Id)).Distinct()
            .Where(id => Find(id) is { } addon && Enabled(addon, settings)));

        // The addons a player orders and turns on or off, in load order:
        // all but the core packages and the adapters, which go with their items,
        // each after the ones it depends on.
        public IReadOnlyList<C3Addon> Listed(C3SettingsValues settings)
        {
            List<C3Addon> named = settings.AddonOrderIds.Concat(addons.Select(addon => addon.Id)).Distinct()
                .Select(Find).Where(addon => addon != null && !addon.Manifest.Core && addon.Manifest.Adapts == null)
                .Select(addon => addon!).ToList();
            List<C3Addon> ordered = new();
            HashSet<C3Addon> placing = new();
            foreach (C3Addon addon in named) Place(addon);
            return ordered;

            void Place(C3Addon addon)
            {
                if (ordered.Contains(addon) || !placing.Add(addon)) return;
                foreach (C3AddonManifest.Dependency dependency in addon.Manifest.Dependencies)
                    if (named.Find(other => other.Id == dependency.Id) is { } needed) Place(needed);
                ordered.Add(addon);
            }
        }

        // Whether an addon depends on another, through any number of addons.
        public bool DependsOn(C3Addon addon, C3Addon other, bool required = false) =>
            DependsOn(addon, other, required, new HashSet<string>());

        private bool DependsOn(C3Addon addon, C3Addon other, bool required, HashSet<string> seen)
        {
            if (!seen.Add(addon.Id)) return false;
            foreach (C3AddonManifest.Dependency dependency in addon.Manifest.Dependencies)
            {
                if (required && dependency.Optional) continue;
                if (dependency.Id == other.Id) return true;
                if (Find(dependency.Id) is { } needed && DependsOn(needed, other, required, seen)) return true;
            }

            return false;
        }

        // Puts an addon at a place of the listed order, as near to it as its
        // dependencies allow: below every addon it depends on and above every
        // one that depends on it.
        public void MoveTo(ref C3SettingsValues settings, C3Addon addon, int index)
        {
            List<C3Addon> listed = Listed(settings).ToList();
            if (!listed.Remove(addon)) return;
            int low = listed.FindLastIndex(other => DependsOn(addon, other)) + 1;
            int high = listed.FindIndex(other => DependsOn(other, addon));
            listed.Insert(Math.Max(low, Math.Min(index, high < 0 ? listed.Count : high)), addon);
            settings.AddonOrder = string.Join(";", listed.Select(other => other.Id));
        }

        // The enabled addons that stop loading when this one is turned off;
        // an adapter goes with its item unasked.
        public IReadOnlyList<C3Addon> Dependents(C3SettingsValues settings, C3Addon addon) => addons
            .Where(other => other != addon && other.Manifest.Adapts == null && Enabled(other, settings) &&
                DependsOn(other, addon, required: true)).ToArray();

        // Turns an addon on with the ones it requires, or off with the ones
        // that require it.
        public void SetEnabled(ref C3SettingsValues settings, C3Addon addon, bool enabled)
        {
            foreach (C3Addon other in addons)
                if (!other.Manifest.Core && other != addon && other.Manifest.Adapts == null && other.Refused == null &&
                    Enabled(other, settings) != enabled &&
                    (enabled ? DependsOn(addon, other, required: true) : DependsOn(other, addon, required: true)))
                    settings.SetAddon(other.Id, enabled, EnabledByDefault(other));
            settings.SetAddon(addon.Id, enabled, EnabledByDefault(addon));
        }

        // The named addons in load order, with every core package first,
        // each after the ones it depends on, otherwise as named. One that
        // cannot load, or whose required dependency is not there, is left out.
        public IReadOnlyList<C3Addon> LoadOrder(IEnumerable<string> ids)
        {
            List<C3Addon> named = addons.Where(addon => addon.Manifest.Core).Select(addon => addon.Id).Concat(ids).Distinct()
                .Select(Find).Where(addon => addon is { Refused: null }).Select(addon => addon!)
                .OrderBy(addon => addon.Manifest.Core ? 0 : 1).ToList();
            while (named.RemoveAll(addon => addon.Manifest.Dependencies.Any(dependency => !dependency.Optional &&
                       dependency.Id is not (C3AddonManifest.Game or C3AddonManifest.Api) &&
                       !named.Exists(other => other.Id == dependency.Id))) != 0) { }
            List<C3Addon> ordered = new();
            HashSet<C3Addon> placing = new();
            foreach (C3Addon addon in named) Place(addon);
            return ordered;

            void Place(C3Addon addon)
            {
                // Optional dependencies may name each other: the first named goes first.
                if (ordered.Contains(addon) || !placing.Add(addon)) return;
                foreach (C3AddonManifest.Dependency dependency in addon.Manifest.Dependencies)
                    if (named.Find(other => other.Id == dependency.Id) is { } needed) Place(needed);
                ordered.Add(addon);
            }
        }

        // The addon a folder holds: ours by its manifest, else a legacy one;
        // a folder that is neither holds none. Reading it is the only read
        // of its manifest.
        public static C3Addon Read(string directory, C3AddonSource source = C3AddonSource.Local) =>
            File.Exists(Path.Combine(directory, C3AddonManifest.FileName))
                ? new C3Addon(directory, C3AddonManifest.Load(directory), source)
                : C3LegacyAddons.LooksLike(directory)
                    ? C3LegacyAddons.Read(directory)
                    : throw new InvalidDataException($"{directory} holds no addon: no {C3AddonManifest.FileName}, mod.ini or data folder.");

        // The named addons as a set: LoadOrder's, without the core packages,
        // which every stage lays first by itself.
        public C3AddonSet Resolve(IEnumerable<string> ids) => new(LoadOrder(ids));

        // Where the game's own addons are.
        public static string BuiltInDirectory => C3GameInstallation.Builtin;

        // The folders searched in order: built in, the player's Addons
        // folder, c3.json's addons, then Steam's Workshop folders. A folder
        // that is an addon, ours or a legacy one, is one; any other
        // holds addons as its immediate subfolders. A legacy addon a folder
        // before already gave is left out quietly, as Steam keeps a copy of
        // a mod the player also put elsewhere. An addon that cannot be read
        // is left out, loudly.
        internal static IEnumerable<C3Addon> Installed(C3GameInstallation install)
        {
            List<(string Directory, C3AddonSource Source)> folders = new();
            foreach (string parent in new[] { BuiltInDirectory, Path.Combine(BuiltInDirectory, "bots") })
                folders.AddRange(Search(parent).Select(folder => (folder, C3AddonSource.BuiltIn)));
            if (Directory.Exists(install.AddonsDirectory))
                folders.AddRange(Search(install.AddonsDirectory).Select(folder => (folder, C3AddonSource.Local)));
            foreach (string root in install.AddonFolders())
            {
                if (Directory.Exists(root)) folders.AddRange(Search(root).Select(folder => (folder, C3AddonSource.Local)));
                else Debug.LogError($"C3 addon root {root} is not a folder.");
            }

            HashSet<string> legacy = new();
            // A folder named twice, as a child server's parent passes the folders it read, is read once.
            HashSet<string> read = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string directory, C3AddonSource source) in folders)
            {
                if (!read.Add(Path.GetFullPath(directory).TrimEnd('/', '\\'))) continue;
                C3Addon? addon = null;
                C3AddonManifest? parsed = null;
                bool hasManifest = File.Exists(Path.Combine(directory, C3AddonManifest.FileName));
                try
                {
                    addon = hasManifest ? new C3Addon(directory, C3AddonManifest.Load(directory, out parsed), source)
                        : Read(directory, source);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
                {
                    Debug.LogError($"C3 addon {directory} is not used: {exception.Message}");
                    if (hasManifest) addon = C3Addon.Unreadable(directory, source, parsed, exception.Message);
                }

                if (addon != null && (addon.Legacy == null || legacy.Add(addon.Id))) yield return addon;
            }

            foreach (C3Addon item in C3LegacyAddons.Installed(install))
                if (legacy.Add(item.Id)) yield return item;

            static IEnumerable<string> Search(string root) => IsAddon(root)
                ? new[] { root }
                : Directory.GetDirectories(root).OrderBy(folder => folder, StringComparer.Ordinal).Where(IsAddon);

            static bool IsAddon(string folder) =>
                File.Exists(Path.Combine(folder, C3AddonManifest.FileName)) || C3LegacyAddons.LooksLike(folder);
        }
    }
}
