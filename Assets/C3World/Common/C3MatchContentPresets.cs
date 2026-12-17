// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using C3Gameplay;

namespace C3World
{
    // One-click sets of bans for every nation: the original's options that
    // only banned. A preset is its entries alone; it holds while every one
    // of them is banned.
    public sealed class C3MatchContentPreset
    {
        internal C3MatchContentPreset(string key, IEnumerable<string> objects, IEnumerable<string> research)
        {
            Key = key;
            Objects = objects.Distinct().ToArray();
            Research = research.Distinct().ToArray();
        }

        // Its label's localization key.
        public string Key { get; }
        public IReadOnlyList<string> Objects { get; }
        public IReadOnlyList<string> Research { get; }

        public const string Balloons = "ui.match.restrictions.preset.balloons";
        public const string Cannons = "ui.match.restrictions.preset.cannons";
        public const string CannonsToughness = "ui.match.restrictions.preset.cannons_toughness";
        public const string Mortars = "ui.match.restrictions.preset.mortars";
        public const string Warships = "ui.match.restrictions.preset.warships";
        public const string Market = "ui.match.restrictions.preset.market";
        public const string Diplomacy = "ui.match.restrictions.preset.diplomacy";

        internal static string All(string sid) => C3MatchContentRules.AllNations + "/" + sid;
    }

    // A rule select whose values may be bans (C3ContentSelects), as the
    // gameplay data lists it.
    public sealed class C3ContentSelect
    {
        internal C3ContentSelect(string key, string label, IReadOnlyList<C3ContentSelectValue> values)
        {
            Key = key;
            Label = label;
            Values = values;
        }

        public string Key { get; }
        public string Label { get; }
        // In the order the lobby offers them.
        public IReadOnlyList<C3ContentSelectValue> Values { get; }
    }

    // A select's value: a rule's own, or with bans the content presets, by
    // key, it stands for.
    public sealed class C3ContentSelectValue
    {
        internal C3ContentSelectValue(string id, string label, IReadOnlyList<string> bans)
        {
            Id = id;
            Label = label;
            Bans = bans;
        }

        public string Id { get; }
        public string Label { get; }
        public IReadOnlyList<string> Bans { get; }
    }
}
