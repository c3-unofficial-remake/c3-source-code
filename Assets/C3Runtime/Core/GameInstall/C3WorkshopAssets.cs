// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace C3Runtime
{
    /// <summary>Visual assets stay in Steam's Workshop installation.</summary>
    public static class C3WorkshopAssets
    {
        public const ulong HdTerrain = 3678752694;
        public const ulong BrightLighting = 1124830564;
        public const ulong Lights = 855882129;
        public const ulong BetterShadows = 3639921645;
        public const ulong DarkWater = 855818461;
        public const ulong Misc = 855977051;
        public const ulong Interface = 855916926;
        public const ulong ImprovedMinimap = 1785097228;

        // The items the game has behaviour of its own for: each is read
        // whole, scripts and settings included, where another item gives
        // only content (C3LegacyAddons). They are in the order they load
        // when the player gave none: a later one's files win.
        internal static readonly IReadOnlyList<ulong> Handled =
            new[] { ImprovedMinimap, Interface, Misc, DarkWater, Lights, BrightLighting, HdTerrain, BetterShadows };

        public static bool Handles(ulong item) => Handled.Contains(item);

        // The folders of the enabled legacy addons, the first to hold a
        // file winning: the reverse of their load order, which is the
        // player's order of the addons, then Handled, then the other
        // installed items. A missing item adds nothing: loading resets its
        // setting.
        public static string[] GetRoots(C3SettingsValues settings, C3GameInstallation install)
        {
            var enabled = new HashSet<ulong>();
            if (settings.ShadowSampling != C3ShadowSamplingStyle.Default) enabled.Add(BetterShadows);
            if (settings.HdTerrain) enabled.Add(HdTerrain);
            // Both lighting items may be on: the order decides whose files win.
            if (settings.AddonEnabled(C3LegacyAddons.Id(BrightLighting)) == true) enabled.Add(BrightLighting);
            if (settings.AddonEnabled(C3LegacyAddons.Id(Lights)) == true) enabled.Add(Lights);
            if (settings.DarkWater) enabled.Add(DarkWater);
            if (settings.AlternateUnitIndicators) enabled.Add(Misc);
            if (settings.MGraphicsInterface) enabled.Add(Interface);
            if (settings.ImprovedMinimap) enabled.Add(ImprovedMinimap);
            var order = new List<string>(settings.AddonOrderIds);
            foreach (ulong item in Handled) order.Add(C3LegacyAddons.Id(item));
            // An item the game does not know loads what it holds of the
            // content the game reads (C3LegacyAddons.Loads); the installed
            // addons are read only when one is turned on.
            bool others = false;
            foreach (string id in settings.AddonIds)
                others |= (C3LegacyAddons.Item(id) != null || C3LegacyAddons.Folder(id) != null) && settings.AddonEnabled(id) == true &&
                    Handled.All(item => C3LegacyAddons.Id(item) != id);
            if (others)
                foreach (C3Addon addon in install.Addons.Addons)
                    if (addon.Legacy != null) order.Add(addon.Id);
            var roots = new List<string>();
            var seen = new HashSet<string>();
            foreach (string id in order)
            {
                if (!seen.Add(id)) continue;
                ulong known = Handled.FirstOrDefault(item => C3LegacyAddons.Id(item) == id);
                string? root = known != 0
                    ? enabled.Contains(known) ? FindRoot(install, known) : null
                    // An item with scripts is a common addon: it overlays a match that names it, not every asset set.
                    : others && settings.AddonEnabled(id) == true &&
                      install.Addons.Find(id) is { Legacy: { Gameplay: false }, Refused: null } addon ? addon.Directory : null;
                if (root != null) roots.Add(root);
            }
            roots.Reverse();
            return roots.ToArray();
        }

        // A setting whose item is no longer installed goes back to its default.
        public static void ResetMissing(ref C3SettingsValues values, C3SettingsValues defaults, C3GameInstallation install)
        {
            bool Missing(ulong item)
            {
                if (IsInstalled(install, item)) return false;
                UnityEngine.Debug.LogWarning($"Steam Workshop item {item} is not installed; its setting is back to the default.");
                return true;
            }

            if (values.ShadowSampling != C3ShadowSamplingStyle.Default && Missing(BetterShadows))
                values.ShadowSampling = defaults.ShadowSampling;
            if (values.HdTerrain && Missing(HdTerrain)) values.HdTerrain = defaults.HdTerrain;
            foreach (ulong lighting in new[] { BrightLighting, Lights })
                if (values.AddonEnabled(C3LegacyAddons.Id(lighting)) == true && Missing(lighting))
                    values.SetAddon(C3LegacyAddons.Id(lighting), false);
            if (values.DarkWater && Missing(DarkWater)) values.DarkWater = defaults.DarkWater;
            if (values.AlternateUnitIndicators && Missing(Misc)) values.AlternateUnitIndicators = defaults.AlternateUnitIndicators;
            if (values.MGraphicsInterface && Missing(Interface)) values.MGraphicsInterface = defaults.MGraphicsInterface;
            if (values.ImprovedMinimap && Missing(ImprovedMinimap)) values.ImprovedMinimap = defaults.ImprovedMinimap;
        }

        // The folder of an installed item, wherever the addons were found.
        public static string? FindRoot(C3GameInstallation install, ulong itemId) =>
            install.Addons.Find(C3LegacyAddons.Id(itemId))?.Directory;

        public static bool IsInstalled(C3GameInstallation install, ulong itemId) => FindRoot(install, itemId) != null;

        // The folders the original's Workshop items are read from, the first
        // to hold an item winning: the configured ones in their order, which
        // the launcher fills. The player looks for none of its own.
        internal static IEnumerable<string> ContentRoots(IEnumerable<string> configured)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in configured)
                if (!string.IsNullOrWhiteSpace(root) && seen.Add(Path.GetFullPath(root.Trim())))
                    yield return Path.GetFullPath(root.Trim());
        }
    }
}
