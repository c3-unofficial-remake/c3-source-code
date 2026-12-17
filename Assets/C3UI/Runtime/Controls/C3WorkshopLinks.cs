// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Globalization;
using System.IO;
using C3Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // A Workshop mod named in text: its name as a link to its Workshop page.
    // The link carries the page's web address, which the hover shows; a game
    // that runs from Steam opens the page in Steam's client, any other in
    // the browser.
    public static class C3WorkshopLinks
    {
        private const string PagePrefix = "https://steamcommunity.com/sharedfiles/filedetails/?id=";
        private const string ClientPrefix = "steam://url/CommunityFilePage/";

        public static string PageUrl(ulong item) => PagePrefix + item.ToString(CultureInfo.InvariantCulture);

        // The item a Workshop page's address names, or null for another address.
        public static ulong? Item(string url) =>
            url.StartsWith(PagePrefix, StringComparison.Ordinal) &&
            ulong.TryParse(url.Substring(PagePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out ulong item)
                ? item
                : null;

        // An addon by name, a link where it is a Workshop mod: rich text in
        // the colour of the label's links.
        public static string Name(string addonId, string name, string colour) =>
            C3LegacyAddons.Item(addonId) is { } item
                ? $"<link=\"{PageUrl(item)}\"><color={colour}><u>{C3TextMarkup.Escape(name)}</u></color></link>"
                : C3TextMarkup.Escape(name);

        // Whether the game runs from a Steam library, whose client opens a
        // Workshop page: its folder is steamapps/common/<game>.
        public static bool FromSteam(string gameRoot)
        {
            DirectoryInfo? common = Directory.GetParent(Path.GetFullPath(gameRoot.Trim()).TrimEnd('/', '\\'));
            return string.Equals(common?.Name, "common", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(common?.Parent?.Name, "steamapps", StringComparison.OrdinalIgnoreCase);
        }

        // The same for an install, asked when a link opens: one whose game
        // is not found opens pages in the browser.
        public static bool FromSteam(C3GameInstallation install)
        {
            try
            {
                return FromSteam(install.ResolveGameRoot());
            }
            catch (DirectoryNotFoundException exception)
            {
                Debug.LogWarning($"C3 opens Workshop pages in the browser: {exception.Message}");
                return false;
            }
        }

        // Opens a link: a Workshop page in Steam's client where the game runs
        // from Steam, else as written.
        public static Action<string> Opener(Func<bool> steam, Action<string>? open = null)
        {
            open ??= Application.OpenURL;
            return url => open(Item(url) is { } item && steam() ? ClientPrefix + item.ToString(CultureInfo.InvariantCulture) : url);
        }

        // A label's links open as Opener does (C3TextMarkup.Links).
        public static void Links(Label label, string colour, string hover, Func<bool> steam, Action<string>? open = null) =>
            C3TextMarkup.Links(label, colour, hover, Opener(steam, open));
    }
}
