// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using C3Objects;
using C3Runtime;
using C3World;
using UnityEngine;

namespace C3Lobby
{
    // What the game coordinator names a seat by, whatever language this game
    // shows: its nation as the base game's English text names it and its
    // player colour as hex RGB. Null where the game has
    // neither: the coordinator falls back to the id and the index.
    internal static class C3SeatLabels
    {
        [C3ProcessShared("the base game's text and palette, keyed by its folder")]
        private static readonly ConcurrentDictionary<string, Lazy<Task<C3UnitControlLocalization?>>> english = new();

        [C3ProcessShared("the base game's text and palette, keyed by its folder")]
        private static readonly ConcurrentDictionary<string, string[]> palettes = new();

        public static string? NationName(C3GameInstallation? install, string? nation)
        {
            if (nation == null) return null;
            // The nations the project names itself, as C3UiText.Country does.
            switch (nation)
            {
                case "tat": return "Tatars";
                case "lit": return "Lithuania";
                case "mis": return "Other";
            }

            if (Root(install) is not { } root) return null;
            Task<C3UnitControlLocalization?> loading = english.GetOrAdd(root, path =>
                new Lazy<Task<C3UnitControlLocalization?>>(() => C3Assets.C3AssetSet.ContentReady(path, C3AddonSet.Empty)
                    ? Task.FromResult(Read(path, "English names", () => C3UnitControlLocalization.Load(path, C3VanillaLocales.English)))
                    : Task.Run(() => Read(path, "English names", () => C3UnitControlLocalization.Load(path, C3VanillaLocales.English)))))
                .Value;
            if (!loading.IsCompletedSuccessfully) return null;
            C3UnitControlLocalization? texts = loading.Result;
            string? name = texts?.UnitName(nation);
            return string.IsNullOrWhiteSpace(name) || name == nation ? null : name;
        }

        public static string? ColorRgb(C3GameInstallation? install, int color)
        {
            if (Root(install) is not { } root) return null;
            if (!palettes.TryGetValue(root, out string[]? palette))
            {
                if (C3InterfaceData.Ready(root) is not { } data) return null;
                palette = palettes.GetOrAdd(root, _ => Array.ConvertAll(data.PlayerColors, shade =>
                {
                    Color32 rgb = shade;
                    return string.Format(CultureInfo.InvariantCulture, "#{0:x2}{1:x2}{2:x2}", rgb.r, rgb.g, rgb.b);
                }));
            }
            return color >= 0 && color < palette.Length ? palette[color] : null;
        }

        // An installation without the game has no labels: a lobby without it
        // shows ids and indices as it does.
        private static string? Root(C3GameInstallation? install)
        {
            if (install == null) return null;
            try { return install.ResolveGameRoot(); }
            catch (DirectoryNotFoundException) { return null; }
        }

        // Read once per game; a failure is logged once and leaves the labels out.
        private static T? Read<T>(string root, string what, Func<T> read) where T : class
        {
            try { return read(); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                C3GameplayDataException or FormatException)
            {
                Debug.LogWarning($"C3 seat labels: the game's {what} at {root} could not be read: {exception.Message}");
                return null;
            }
        }
    }
}
