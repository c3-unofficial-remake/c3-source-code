// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using C3Gameplay;
using C3Runtime;

namespace C3World
{
    // The common addons whose layers a match loads after the core packages.
    internal static class C3MatchAddons
    {
        // Why a load of these addons failed, naming them and where to turn
        // them off. The one addon of a load is refused: it cannot load with
        // the core packages alone.
        public static C3GameplayDataException Blamed(C3AddonSet addons, C3GameplayDataException failure, string stamp)
        {
            if (addons.Count == 0) return failure;
            if (addons.Count == 1) addons[0].Refuse(failure.Message, stamp);
            string names = string.Join(", ", addons.Select(addon => addon.Name));
            return new C3GameplayDataException((addons.Count == 1
                    ? $"The addon {names} cannot load: {failure.Message}"
                    : $"The addons {names} cannot load together: {failure.Message}") + "\nTurn it off in the Addons window.",
                failure);
        }

        // The addons a match loads, in load order: the ones its rules name.
        // A match file's are the ones it recorded
        // (C3MatchWorldSource.OpenAsync), so an editing session, a save and
        // a replay load what their match had.
        public static C3AddonSet Set(C3GameInstallation install, C3MatchRules rules) =>
            rules.Addons.Count == 0 ? C3AddonSet.Empty : Set(install.Addons, rules);

        internal static C3AddonSet Set(C3AddonRegistry registry, C3MatchRules rules) =>
            rules.Addons.Count == 0 ? C3AddonSet.Empty : Named(registry, rules.Addons);

        // The generator-only addons this end turned on: no rules name them,
        // and they run where a map is made.
        public static IReadOnlyList<string> GeneratorAddons(C3GameInstallation install) =>
            install.Settings?.Invoke() is { } settings
                ? GeneratorAddons(install.Addons, settings)
                : Array.Empty<string>();

        internal static IReadOnlyList<string> GeneratorAddons(C3AddonRegistry registry, C3SettingsValues settings) =>
            registry.Enabled(settings).Where(addon => addon.Manifest.GeneratorOnly && !addon.Manifest.Core).Select(addon => addon.Id).ToArray();

        // The addons a map is made with here, in load order: the match's
        // common addons, then this end's generator-only ones.
        public static C3AddonSet GeneratorSet(C3GameInstallation install, C3MatchRules rules)
            => GeneratorSet(install.Addons, rules, GeneratorAddons(install));

        internal static C3AddonSet GeneratorSet(C3AddonRegistry registry, C3MatchRules rules, IReadOnlyList<string> generators)
        {
            C3AddonSet addons = rules.Addons.Count == 0 ? C3AddonSet.Empty : Named(registry, rules.Addons);
            if (generators.Count == 0) return addons;
            return new C3AddonSet(registry.Resolve(rules.Addons.Concat(generators))
                .Where(addon => rules.Addons.Contains(addon.Id) || generators.Contains(addon.Id)));
        }

        // The addons a match server's runtime runs: those a map of its rules
        // is made with here, the match's and this end's generator-only ones.
        public static C3AddonSet Of(C3ServerSession server) =>
            server.Options.Install is { } install ? GeneratorSet(install, server.Bootstrap.StartRules) : C3AddonSet.Empty;

        // What a file records of the addons it needs: the match's, which
        // its rules name, in load order, each with the version it runs with
        // as the file is written, so a file opened under a newer version
        // records that one (Require).
        public static C3MatchAddon[] Requirements(C3AddonRegistry registry, IEnumerable<string> ids)
        {
            List<string> order = registry.LoadOrder(ids).Select(addon => addon.Id).ToList();
            return ids.Distinct().OrderBy(id => order.IndexOf(id) is var at and >= 0 ? at : int.MaxValue)
                .Select(id => registry.Find(id)!).Select(addon => new C3MatchAddon
            {
                id = addon.Id, version = addon.Manifest.Version
            }).ToArray();
        }

        // What a file's addons table needs: each version or a newer one of
        // its major, whatever its content (Require).
        public static C3AddonNeed[] Needs(IEnumerable<C3MatchAddon> requirements) =>
            requirements.Select(needed => new C3AddonNeed(needed.id, needed.version, true)).ToArray();

        // A file opens with each addon it needs loaded in the version it was
        // written with or a newer one of its major; otherwise it says which
        // one is not. A new major is an author's breaking change.
        public static void Require(C3AddonRegistry registry, IReadOnlyList<C3MatchAddon> requirements)
        {
            foreach (C3MatchAddon needed in requirements)
            {
                if (!C3Version.TryParse(needed.version, out C3Version saved))
                    throw new InvalidDataException($"The file's addon requirement '{needed.id} {needed.version}' has no version.");
                C3Addon? addon = registry.Find(needed.id);
                if (addon is not { Refused: null })
                    throw new InvalidDataException(C3LegacyAddons.Item(needed.id) is { } item
                        ? $"The file needs the Steam Workshop mod {item}, which is not installed or cannot load: subscribe to Workshop item {item}."
                        : C3LegacyAddons.Folder(needed.id) is { } folder
                            ? $"The file needs the legacy addon in a folder named {folder}, which is not installed or cannot load."
                            : $"The file needs the addon {needed.id} {needed.version}, which is not installed or cannot load.");
                if (addon.Version.Major != saved.Major || addon.Version.CompareTo(saved) < 0)
                    throw new InvalidDataException(
                        $"The file needs the addon {addon.Name} {saved.Major}.x from {needed.version}; {addon.Manifest.Version} is installed.");
            }
        }

        private static C3AddonSet Named(C3AddonRegistry registry, IReadOnlyList<string> ids)
        {
            C3AddonSet loaded = registry.Resolve(ids);
            // Only a common addon's folder is a layer, or a generator-only one the rules
            // name where this end makes the map: a bot's is none.
            foreach (string id in ids)
                if (!loaded.Any(addon => addon.Id == id && (addon.Manifest.Common || addon.Manifest.GeneratorOnly)))
                    throw new InvalidDataException(C3LegacyAddons.Item(id) is { } item
                        ? $"The match needs the Steam Workshop mod {item}, which is not installed or cannot load: subscribe to Workshop item {item}."
                        : C3LegacyAddons.Folder(id) is { } folder
                            ? $"The match needs the legacy addon in a folder named {folder}, which is not installed or cannot load."
                            : $"The match needs the common addon '{id}', which is not installed or cannot load.");
            return new C3AddonSet(loaded.Where(addon => addon.Manifest.Common || addon.Manifest.GeneratorOnly));
        }
    }
}
