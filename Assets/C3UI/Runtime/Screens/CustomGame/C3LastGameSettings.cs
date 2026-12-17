// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Lobby;
using C3Runtime;
using C3World;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace C3UI.Screens.CustomGame
{
    // The last game's settings in the player's database (C3LastGame), which
    // Custom Game and every room share, as the original's profile keeps one
    // custom map for both: the map's fields by id, the rules by key, and
    // Custom Game's seats. A value that does not read as this build's takes
    // its default, field by field.
    internal static class C3LastGameSettings
    {
        // A Custom Game seat as its row was left: choice keys, which stay
        // meaningful when lists are reordered.
        [JsonObject(MemberSerialization.OptIn)]
        internal sealed class Seat
        {
            [JsonProperty] public string? Player;
            [JsonProperty] public string? Nation;
            [JsonProperty] public string? Team;
        }

        // The map's fields by id, or null when none are kept.
        internal static Dictionary<string, string>? Map(C3Process process)
        {
            Dictionary<string, string>? values = Values(process.LastGame.Read(C3LastGame.Map), (key, value) =>
            {
                if (!C3LobbyMap.NationPoolKeys.Contains(key)) C3LobbyMap.FromMap(new Dictionary<string, string> { [key] = value });
            });
            if (values == null || !C3LobbyMap.NationPoolKeys.Any(values.ContainsKey)) return values;
            // The pool's mode and nations read together: alone, a whitelist
            // names no nation and its nations would read as a blacklist's.
            try
            {
                C3NationPool.Parse(values.GetValueOrDefault("nation-pool", "blacklist"), values.GetValueOrDefault("nation-pool-nations", string.Empty));
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                foreach (string key in C3LobbyMap.NationPoolKeys) values.Remove(key);
            }
            return values;
        }

        // The rules by key, or null when none are kept.
        internal static Dictionary<string, string>? Rules(C3Process process) =>
            Values(process.LastGame.Read(C3LastGame.Match), (key, value) =>
            {
                if (key == C3MatchRules.WorldObjectLimitKey)
                    C3MatchRules.Received(new Dictionary<string, string> { [key] = value });
                else if (C3MatchRules.IsContentKey(key))
                    C3MatchContentRules.FromMap(new Dictionary<string, string> { [key] = value });
                else if (!key.StartsWith(C3MatchRules.AddonKey, StringComparison.Ordinal))
                    C3MatchRules.FindRule(key).Parse(value);
                else if (value is not ("on" or "off")) throw new FormatException("An addon is on or off.");
            });

        // Custom Game's seats in row order, a seat that does not read as one
        // null in its place so later seats keep theirs; null when none are kept.
        internal static Seat?[]? Seats(C3Process process)
        {
            if (Parse(process.LastGame.Read(C3LastGame.Seats)) is not JArray rows) return null;
            var seats = new Seat?[rows.Count];
            for (int index = 0; index < rows.Count; index++)
            {
                if (rows[index] is not JObject row) continue;
                seats[index] = new Seat { Player = Text(row, nameof(Seat.Player)), Nation = Text(row, nameof(Seat.Nation)),
                    Team = Text(row, nameof(Seat.Team)) };
            }
            return seats;
        }

        internal static void SaveSeats(C3Process process, IEnumerable<Seat> seats) =>
            process.LastGame.Write(C3LastGame.Seats, JsonConvert.SerializeObject(seats,
                new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));

        // A map's fields as the last game keeps them: never the map's keys or
        // authored layout, which each game draws itself.
        internal static Dictionary<string, string> SavedMap(C3LobbyMap map)
        {
            Dictionary<string, string> values = map.ToMap();
            values.Remove("seed");
            values.Remove("assignment-seed");
            values.Remove("fixed-start-points");
            return values;
        }

        // Put the started map's fields first so a room restore can prefer
        // them even when the controller lacks the generator's schema.
        // Fields the match did not show stay kept for another generator.
        internal static Dictionary<string, string> Merged(IReadOnlyDictionary<string, string>? saved, C3LobbyMap map)
        {
            Dictionary<string, string> values = SavedMap(map);
            if (saved != null)
                foreach ((string key, string value) in saved) values.TryAdd(key, value);
            return values;
        }

        // A started match's map and rules become the last game's, each with
        // the saved preset its panel held unchanged, or null.
        internal static void Save(C3Process process, C3LobbyMap map, C3MatchRules rules, string? mapPreset = null,
            string? rulesPreset = null)
        {
            process.LastGame.Write(C3LastGame.Map, JsonConvert.SerializeObject(Merged(Map(process), map)), mapPreset);
            process.LastGame.Write(C3LastGame.Match, JsonConvert.SerializeObject(rules.ToMap()), rulesPreset);
        }

        // The saved preset the last game's panel of this kind was started
        // from unchanged, or null.
        internal static string? Preset(C3Process process, C3PresetKind kind) =>
            process.LastGame.Preset(kind == C3PresetKind.Map ? C3LastGame.Map : C3LastGame.Match);

        // The player's Settings game speed when the presets offer it, else the
        // presets' default.
        internal static string DefaultGameSpeed(C3Process process, C3MatchPresets presets)
        {
            string preferred = process.Settings.Current.GameSpeed ?? string.Empty;
            if (preferred.Length > 0 && presets.Speeds.Find(preferred) is { } chosen) return chosen.Id;
            return presets.Speeds.Find(string.Empty)?.Id ?? string.Empty;
        }

        // The saved settings with the current map's keys. Its generator
        // and fields still need fitting where the map will be made.
        internal static C3LobbyMap RestoreMap(C3Process process, C3LobbyMap map, int players) =>
            RestoreMap(Map(process), map, players);

        internal static C3LobbyMap RestoreMap(IReadOnlyDictionary<string, string>? saved, C3LobbyMap map, int players)
        {
            Dictionary<string, string> mapValues = map.ToMap();
            foreach (string field in map.Values.Keys) mapValues.Remove(field);
            foreach ((string key, string value) in saved ?? SavedMap(default))
                if (key is not ("seed" or "assignment-seed" or "fixed-start-points")) mapValues[key] = value;
            int count = int.Parse(mapValues["start-points"], CultureInfo.InvariantCulture);
            if (count > 0 && count < players) mapValues["start-points"] = players.ToString(CultureInfo.InvariantCulture);
            return C3LobbyMap.FromMap(mapValues);
        }

        internal static C3LobbyMap FitMap(C3MatchPresets presets, C3LobbyMap map)
        {
            try { return C3RoomOptions.Fit(presets, map); }
            catch (C3PresetLoadException)
            {
                // Comparing presets can visit a different generator. Its
                // settings report the failure when that generator is used.
                return map;
            }
        }

        // The last game's rules with the addons the panel is using and
        // the Settings game speed, with every preset named.
        internal static C3MatchRules RestoreRules(C3Process process, C3MatchPresets? presets, IReadOnlyList<string> addons)
        {
            C3MatchRules rules = C3MatchRules.FromMap(Rules(process) ?? new Dictionary<string, string>()).WithAddons(addons);
            return presets == null ? rules.WithGameSpeed(process.Settings.Current.GameSpeed ?? string.Empty)
                : presets.Complete(rules.WithGameSpeed(DefaultGameSpeed(process, presets)));
        }

        // A new room takes its saved settings under the host's addon configuration.
        internal static (C3LobbyMap Map, C3MatchRules Rules) Saved(C3Process process, C3LobbyMap map, int players,
            bool fitMap = true)
        {
            // A room opening on the UI thread starts its own preset load.
            C3MatchPresets? presets = fitMap
                ? C3WorldCatalogLoader.LocalPresetsAsync(process.Install, process.Settings.Current).GetAwaiter().GetResult()
                : null;
            C3LobbyMap restored = RestoreMap(process, map, players);
            return (presets != null ? FitMap(presets, restored) : restored,
                RestoreRules(process, presets, C3WorldCatalogLoader.LocalRules(process.Install.Addons, process.Settings.Current).Addons));
        }

        internal static void ApplyChoice(C3UI.Controls.C3Select control, string? choice)
        {
            if (choice != null && control.choices.Contains(choice)) control.SetValueWithoutNotify(choice);
        }

        // A part's text values by key, each one check accepts; null when the
        // part is missing or no object.
        private static Dictionary<string, string>? Values(string? payload, Action<string, string> check)
        {
            if (Parse(payload) is not JObject fields) return null;
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JProperty field in fields.Properties())
            {
                if (field.Value.Type != JTokenType.String) continue;
                string value = field.Value.Value<string>()!;
                try
                {
                    check(field.Name, value);
                    values[field.Name] = value;
                }
                catch (FormatException) { } // A value this build does not read takes its default.
            }
            return values;
        }

        private static JToken? Parse(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) return null;
            try
            {
                return JToken.Parse(payload, new JsonLoadSettings
                    { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            }
            catch (JsonException) { return null; }
        }

        private static string? Text(JObject row, string name) =>
            row.TryGetValue(name, out JToken? value) && value.Type == JTokenType.String ? value.Value<string>() : null;
    }
}
