// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;

namespace C3World
{
    // The original's rule values that only ban, which the rule selects still
    // offer: each is a set of content presets (C3MatchContentPreset), and
    // Fleet's no-warships the units defeat besides. The rules hold the bans
    // alone; a select shows the value whose bans they hold, and a ban set no
    // value describes shows as the select's default.
    public static class C3ContentSelects
    {
        // A select of no rule of its own: its values are bans.
        public const string Fleet = "fleet";
        public const string Default = "default";
        private const string DefeatKey = "defeat";

        // The selects and their ban values as rules on the wire and in saved
        // settings name them; which content each value bans, and the order
        // the selects claim it, are the gameplay data's (C3MatchPresets.Selects).
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (string Key, string Value)[] Vocabulary =
        {
            ("cannons", "no-cannons-towers-walls-toughness"), ("cannons", "no-cannons-towers-walls"),
            ("mortars", "without"), ("balloon", "no"), ("market-dip", "no-both"), ("market-dip", "no-market"),
            ("market-dip", "no-dip"), (Fleet, "no-warships")
        };

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Keys = Vocabulary.Select(row => row.Key).Distinct().ToArray();

        public static bool IsSelect(string key) => Array.IndexOf(Keys, key) >= 0;
        public static bool Bans(string key, string value) => Array.Exists(Vocabulary, row => row.Key == key && row.Value == value);

        // The data's selects hold every ban value of the vocabulary and no
        // other: a value bans content exactly when the wire knows it as a ban.
        internal static void Check(IReadOnlyList<C3ContentSelect> selects, IReadOnlyList<C3MatchContentPreset> content)
        {
            var listed = new HashSet<(string, string)>();
            foreach (C3ContentSelect select in selects)
            foreach (C3ContentSelectValue value in select.Values)
            {
                if (!listed.Add((select.Key, value.Id)))
                    throw new System.IO.InvalidDataException($"The select '{select.Key}' lists '{value.Id}' twice.");
                if ((value.Bans.Count > 0) != Bans(select.Key, value.Id))
                    throw new System.IO.InvalidDataException(value.Bans.Count > 0
                        ? $"The select '{select.Key}' value '{value.Id}' bans content, which its rule cannot carry."
                        : $"The select '{select.Key}' value '{value.Id}' must ban content.");
                foreach (string preset in value.Bans)
                    if (!content.Any(row => row.Key == preset))
                        throw new System.IO.InvalidDataException($"The select '{select.Key}' value '{value.Id}' bans the unknown preset '{preset}'.");
            }
            foreach ((string key, string value) in Vocabulary)
                if (!listed.Contains((key, value)))
                    throw new System.IO.InvalidDataException($"The selects do not list the ban '{key}' = '{value}'.");
        }

        // Every ban value in the order they claim bans: the selects in the
        // data's order, a select's widest value first, so No cannons does not
        // show its mortars as Mortars: Without.
        private static IEnumerable<(string Key, string Value)> Claims(C3MatchPresets presets) =>
            presets.Selects.SelectMany(select => select.Values.Where(value => value.Bans.Count > 0)
                .OrderByDescending(value => Entries(select.Key, value.Id, presets).Count)
                .Select(value => (select.Key, value.Id)));

        // The rules by key as the selects show them: each select a value of
        // its rule's own when it has one, else the value its bans make.
        public static Dictionary<string, string> Settings(C3MatchRules rules, C3MatchPresets presets)
        {
            Dictionary<string, string> settings = rules.ToMap();
            settings[Fleet] = Default;
            foreach ((string key, string value) in Shown(rules.Content, presets))
                if (settings[key] == Default) settings[key] = value;
            return settings;
        }

        // The rules settings name, each select's value made its bans. Only a
        // select whose value differs from what the bans showed changes them:
        // its old value's bans go, but for those another select's value
        // holds, and its new value's come. Fleet's value sets the defeat.
        public static C3MatchRules Rules(IReadOnlyDictionary<string, string> settings, C3MatchPresets presets)
        {
            C3MatchContentRules content = C3MatchContentRules.FromMap(settings);
            Dictionary<string, string> shown = Shown(content, presets);
            var chosen = new Dictionary<string, string>();
            var rules = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string key, string value) in settings)
            {
                if (Bans(key, value)) chosen[key] = value;
                if (C3MatchRules.IsContentKey(key) || key == Fleet) continue;
                rules[key] = Bans(key, value) ? Default : value;
            }
            var removed = new HashSet<string>();
            var added = new HashSet<string>();
            foreach (string key in Keys)
            {
                string? was = shown.GetValueOrDefault(key), now = chosen.GetValueOrDefault(key);
                if (was == now) continue;
                if (was != null) removed.UnionWith(Entries(key, was, presets));
                if (now != null) added.UnionWith(Entries(key, now, presets));
                if (key == Fleet) rules[DefeatKey] = C3MatchArgument.EnumName(now != null ? C3DefeatRule.Units : C3DefeatRule.Buildings);
            }
            foreach ((string key, string value) in chosen) removed.ExceptWith(Entries(key, value, presets));
            var objects = content.BannedObjects.Where(entry => !removed.Contains(ObjectPrefix + entry)).ToHashSet();
            var research = content.BannedResearch.Where(entry => !removed.Contains(ResearchPrefix + entry)).ToHashSet();
            foreach (string entry in added)
            {
                bool isResearch = entry.StartsWith(ResearchPrefix, StringComparison.Ordinal);
                C3MatchContentRules.AddBan(isResearch ? research : objects, entry[ObjectPrefix.Length..], isResearch);
            }
            return C3MatchRules.FromMap(rules).WithContent(new C3MatchContentRules(objects, research, content.UnitLimits));
        }

        // Each select's value whose bans these are, by the claim order.
        private static Dictionary<string, string> Shown(C3MatchContentRules content, C3MatchPresets presets)
        {
            var claimed = new HashSet<string>();
            var shown = new Dictionary<string, string>();
            foreach ((string key, string value) in Claims(presets))
            {
                if (shown.ContainsKey(key)) continue;
                HashSet<string> entries = Entries(key, value, presets);
                if (entries.Count == 0 || claimed.IsSupersetOf(entries) || entries.Any(entry =>
                    !content.IsFullyBanned(entry[ObjectPrefix.Length..], entry.StartsWith(ResearchPrefix, StringComparison.Ordinal))))
                    continue;
                shown[key] = value;
                claimed.UnionWith(entries);
            }
            return shown;
        }

        private const string ObjectPrefix = "o:", ResearchPrefix = "r:";

        private static HashSet<string> Entries(string key, string value, C3MatchPresets presets)
        {
            var entries = new HashSet<string>();
            C3ContentSelectValue? row = presets.Selects.FirstOrDefault(select => select.Key == key)?.Values
                .FirstOrDefault(entry => entry.Id == value);
            foreach (string name in row?.Bans ?? Array.Empty<string>())
                if (presets.Content.FirstOrDefault(preset => preset.Key == name) is { } preset)
                {
                    // As the rules hold entries (C3MatchContentRules).
                    entries.UnionWith(preset.Objects.Select(entry => ObjectPrefix + entry.ToLowerInvariant()));
                    entries.UnionWith(preset.Research.Select(entry => ResearchPrefix + entry.ToLowerInvariant()));
                }
            return entries;
        }
    }
}
