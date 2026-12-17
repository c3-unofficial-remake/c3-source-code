// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Runtime;
using C3UI.Localization;
using C3World;

namespace C3Lobby
{
    // How a match file names its generated map's settings (the metadata's
    // map labels): each field of the generator its
    // match ran with, with the value it took (a Random one as drawn), as the
    // label's text key and its text by locale: every locale an addon gives
    // a key the base game lacks, else English alone, as every reader has
    // the base game's. A reader needs neither the generator nor its addons.
    internal static class C3MapLabels
    {
        private const string Value = ".value", Name = ".name";

        // A label's text key; one of the game's own text (C3GameRoot.TextPrefix)
        // is the game's key.
        private static string KeyOf(string label) => label[1..].StartsWith(C3GameRoot.TextPrefix, StringComparison.Ordinal)
            ? label[(1 + C3GameRoot.TextPrefix.Length)..]
            : label[1..];

        // Where the match's generator and addons are loaded: its server.
        internal static async Task<string> WriteAsync(C3GameInstallation install, C3MatchSetup setup,
            CancellationToken cancellation)
        {
            C3MatchPresets presets = await C3WorldCatalogLoader.SummaryPresetsAsync(install, setup.Rules,
                cancellationToken: cancellation).ConfigureAwait(false);
            return await Task.Run(() => Write(install, setup, presets), cancellation).ConfigureAwait(false);
        }

        private static string Write(C3GameInstallation install, C3MatchSetup setup, C3MatchPresets presets)
        {
            MapParameters drawn;
            try { drawn = C3MapGeneration.Resolve(presets, setup.Map); }
            // Settings this build cannot generate keep their Random.
            catch (FormatException) { drawn = setup.Map; }
            return C3MatchArgument.Write(Labels(install, setup.Rules, presets, drawn));
        }

        // A report names the lobby's choices, including Random, before the
        // generator draws them. Only the server may have its generator.
        internal static async Task<string?> EnglishAsync(C3GameInstallation install, C3MatchRules rules, MapParameters map)
        {
            C3MatchPresets presets = await C3WorldCatalogLoader.SummaryPresetsAsync(install, rules).ConfigureAwait(false);
            if (presets.GeneratorOf(map.Values) == null) return null;
            var labels = await Task.Run(() => Labels(install, rules, presets, map)).ConfigureAwait(false);
            string[] fields = { C3MatchChoices.TerrainType, C3MatchChoices.MapSize, "relief", "season", "mines" };
            string[] values = fields.Select(field => field + "." + C3SettingsValues.DefaultLocale)
                .Where(labels.ContainsKey).Select(key => labels[key]).ToArray();
            return values.Length == 0 ? null : string.Join(" · ", values);
        }

        private static Dictionary<string, string> Labels(C3GameInstallation install, C3MatchRules rules,
            C3MatchPresets presets, MapParameters parameters)
        {
            C3LobbyMap map = C3RoomOptions.Fit(presets, C3LobbyMap.FromMap(C3MapSettings.ToMap(parameters)));
            if (presets.GeneratorOf(map.Values) is not { } generator) return new Dictionary<string, string>();
            C3RoomOptions options = C3RoomOptions.Build(presets, map).WithLabels(install, rules);
            Dictionary<string, Dictionary<string, string>> original = C3Objects.C3UnitControlLocalization.TableTexts(
                install.ResolveGameRoot(), C3Runtime.C3AddonSet.Empty, options.Options
                    .SelectMany(option => option.Values.Select(value => value.Label).Prepend(option.Label))
                    .Where(label => label.StartsWith('@')).Select(KeyOf).ToHashSet());
            const string english = C3SettingsValues.DefaultLocale;
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            void Add(string at, string label, string? substitute)
            {
                labels[at] = label;
                if (!label.StartsWith('@'))
                {
                    labels[at + "." + english] = label;
                    return;
                }
                string key = KeyOf(label);
                var texts = new Dictionary<string, string>(StringComparer.Ordinal);
                if (options.Labels.TryGetValue(key, out var addon))
                    foreach ((string locale, string text) in addon) texts[locale] = text;
                if (!texts.ContainsKey(english))
                    texts[english] = original.TryGetValue(key, out var game) && game.TryGetValue(english, out string text)
                        ? text
                        : C3UiOverlayLocalization.Get(english, key, key);
                foreach ((string locale, string text) in texts) labels[at + "." + locale] = Substituted(text, substitute);
            }

            foreach (C3SettingField field in generator.Fields)
            {
                if (options.Find(field.Id) is not { } option || !map.Values.TryGetValue(field.Id, out string chosen) ||
                    option.Find(chosen) is not { } value) continue;
                Add(field.Id, value.Label, value.LabelValue);
                if (value.LabelValue != null) labels[field.Id + Value] = value.LabelValue;
                Add(field.Id + Name, option.Label, null);
            }
            return labels;
        }

        // Whether a file names no labels but its generator is one these
        // presets (the base game's) have, as a match file before map labels
        // was: its settings read by them, as they did.
        internal static bool ByPresets(C3MatchPresets presets, C3MatchSetup setup, string written) =>
            written.Length == 0 && presets.GeneratorOf(setup.Map.Values) != null;

        // A field's setting and value in the reader's locale: the key as its
        // loaded texts give it, else the file's text in its locale, else the
        // file's English; null where the file names no such field.
        internal static (string Setting, string Value)? Read(C3UiText text, string written, string field)
        {
            Dictionary<string, string> labels = C3MatchArgument.Read(written);
            if (!labels.TryGetValue(field, out string value)) return null;
            labels.TryGetValue(field + Value, out string? substitute);
            return (Shown(text, labels, field + Name, null), Shown(text, labels, field, substitute));
        }

        private static string Shown(C3UiText text, Dictionary<string, string> labels, string key, string? substitute)
        {
            string label = labels.TryGetValue(key, out string found) ? found : string.Empty;
            string stored = labels.TryGetValue(key + "." + text.Locale, out string own) ? own
                : labels.TryGetValue(key + "." + C3SettingsValues.DefaultLocale, out string english) ? english
                : label;
            return label.StartsWith('@') ? Substituted(text.Key(label[1..], stored), substitute) : stored;
        }

        private static string Substituted(string text, string? value) => value == null ? text : text.Replace("%value%", value);
    }
}
