// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace C3World
{
    public enum C3ContentBanState { None, Partial, Full }

    // One nation's version of a building, unit or research as the rules
    // name it: its own entry "country/sid" and the every-nation entry
    // "*/shared" (an object's sid; a research's sid after its country prefix).
    public readonly struct C3ContentEntry : IEquatable<C3ContentEntry>
    {
        public C3ContentEntry(bool research, string country, string sid)
        {
            Research = research;
            Country = country;
            Sid = sid;
            Shared = research && sid.StartsWith(country, StringComparison.Ordinal) ? sid[country.Length..] : sid;
        }

        public bool Research { get; }
        public string Country { get; }
        public string Sid { get; }
        public string Shared { get; }
        public string Own => Country + "/" + Sid;
        public string All => C3MatchContentRules.AllNations + "/" + Shared;
        public string Exception => C3MatchContentRules.Allowed + Own;

        public bool Equals(C3ContentEntry other) => Research == other.Research && Country == other.Country && Sid == other.Sid;
        public override bool Equals(object? obj) => obj is C3ContentEntry other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Research, Country, Sid);
    }

    // The host's bans and per-unit limits. An entry names one nation's
    // object or research as "country/sid", or every nation's as "*/sid"
    // (for research, the sid after its country prefix); "+country/sid"
    // allows one nation what "*/sid" bans. Without a limit a unit keeps
    // the original's.
    public sealed class C3MatchContentRules : IEquatable<C3MatchContentRules>
    {
        public const string BannedObjectsKey = "banned-objects";
        public const string BannedResearchKey = "banned-research";
        public const string UnitLimitsKey = "unit-limits";
        public const string AllNations = "*";
        public const string Allowed = "+";

        [C3Runtime.C3ProcessShared("constant table")]
        public static readonly string[] Keys = { BannedObjectsKey, BannedResearchKey, UnitLimitsKey };

        private readonly string[] objects;
        private readonly string[] research;
        private readonly SortedDictionary<string, int> limits;

        // An exception without the every-nation ban it lifts is dropped.
        public C3MatchContentRules(IEnumerable<string>? bannedObjects = null, IEnumerable<string>? bannedResearch = null,
            IReadOnlyDictionary<string, int>? unitLimits = null)
        {
            objects = Entries(bannedObjects ?? Array.Empty<string>(), research: false);
            research = Entries(bannedResearch ?? Array.Empty<string>(), research: true);
            limits = new SortedDictionary<string, int>(StringComparer.Ordinal);
            if (unitLimits == null) return;
            foreach (var limit in unitLimits)
            {
                if (limit.Value is < 0 or > C3MatchRules.MaximumWorldObjects)
                    throw new FormatException($"Invalid unit limit {limit.Value} for '{limit.Key}'.");
                limits.Add(Entry(limit.Key), limit.Value);
            }
        }

        // Nothing banned, no limit.
        [C3Runtime.C3ProcessShared("immutable: no bans and no limits")]
        public static C3MatchContentRules Default { get; } = new();

        public IReadOnlyList<string> BannedObjects => objects;
        public IReadOnlyList<string> BannedResearch => research;
        public IReadOnlyDictionary<string, int> UnitLimits => limits;

        // The bans, exceptions left out.
        public int BanCount => objects.Concat(research).Count(entry => !entry.StartsWith(Allowed, StringComparison.Ordinal));

        public bool Bans(C3ContentEntry entry) =>
            Matches(entry.Research ? research : objects, entry.Country, entry.Sid, entry.Shared);

        // One nation's version banned or allowed: its own entry, or its
        // exception to the every-nation ban.
        public C3MatchContentRules WithBanned(C3ContentEntry entry, bool banned)
        {
            var edited = new HashSet<string>(entry.Research ? research : objects);
            edited.Remove(entry.Own);
            edited.Remove(entry.Exception);
            if (edited.Contains(entry.All) != banned) edited.Add(banned ? entry.Own : entry.Exception);
            return With(entry.Research, edited);
        }

        // Every nation's versions banned or allowed through their every-nation
        // entries, each nation's own entries and exceptions going.
        public C3MatchContentRules WithBannedEverywhere(IEnumerable<C3ContentEntry> entries, bool banned)
        {
            var edited = new[] { new HashSet<string>(objects), new HashSet<string>(research) };
            foreach (C3ContentEntry entry in entries)
            {
                HashSet<string> set = edited[entry.Research ? 1 : 0];
                set.Remove(entry.Own);
                set.Remove(entry.Exception);
                if (banned) set.Add(entry.All); else set.Remove(entry.All);
            }
            return new C3MatchContentRules(edited[0], edited[1], limits);
        }

        // A unit's limit for one nation or, with AllNations, for every one;
        // no value or the original's keeps the original's, unless an
        // every-nation limit would then stand in for one nation's.
        public C3MatchContentRules WithLimit(string country, string objectSid, int? limit, int? original)
        {
            var edited = new Dictionary<string, int>(limits);
            string key = country + "/" + objectSid;
            int? value = limit is { } count ? Math.Clamp(count, 0, C3MatchRules.MaximumWorldObjects) : null;
            bool everyNation = country != AllNations && limits.ContainsKey(AllNations + "/" + objectSid);
            if (value == null || value == original && !everyNation) edited.Remove(key);
            else edited[key] = value ?? original ?? 0;
            return new C3MatchContentRules(objects, research, edited);
        }

        public bool Holds(C3MatchContentPreset preset) => PresetState(preset) == C3ContentBanState.Full;

        public C3ContentBanState PresetState(C3MatchContentPreset preset)
        {
            var states = preset.Objects.Select(entry => BanState(objects, Entry(entry), false))
                .Concat(preset.Research.Select(entry => BanState(research, Entry(entry), true)));
            C3ContentBanState? common = null;
            foreach (C3ContentBanState state in states)
            {
                if (state == C3ContentBanState.Partial || common != null && common != state)
                    return C3ContentBanState.Partial;
                common = state;
            }
            return common ?? C3ContentBanState.Full;
        }

        internal bool IsFullyBanned(string entry, bool isResearch) =>
            BanState(isResearch ? research : objects, entry, isResearch) == C3ContentBanState.Full;

        private static C3ContentBanState BanState(string[] entries, string entry, bool isResearch)
        {
            if (!entry.StartsWith(AllNations + "/", StringComparison.Ordinal))
            {
                C3ContentEntry target = NamedEntry(entry, isResearch);
                return Matches(entries, target.Country, target.Sid, target.Shared) ? C3ContentBanState.Full : C3ContentBanState.None;
            }

            bool wildcard = Array.IndexOf(entries, entry) >= 0;
            foreach (string candidate in entries)
            {
                bool allowed = candidate.StartsWith(Allowed, StringComparison.Ordinal);
                if (allowed == wildcard && candidate != entry && NamedEntry(allowed ? candidate[1..] : candidate, isResearch).All == entry)
                    return C3ContentBanState.Partial;
            }
            return wildcard ? C3ContentBanState.Full : C3ContentBanState.None;
        }

        // Picking a ban again takes back the exceptions it covers.
        internal static void AddBan(HashSet<string> entries, string entry, bool isResearch)
        {
            entries.RemoveWhere(candidate => candidate.StartsWith(Allowed, StringComparison.Ordinal) &&
                (candidate.AsSpan(1).SequenceEqual(entry) || NamedEntry(candidate[1..], isResearch).All == entry));
            entries.Add(entry);
        }

        // A preset's bans added, or taken away but for those another preset
        // that holds keeps (C3ContentSelects claims bans the same way).
        public C3MatchContentRules WithPreset(C3MatchContentPreset preset, bool on, IEnumerable<C3MatchContentPreset> presets)
        {
            var kept = presets.Where(other => other != preset && Holds(other)).ToList();
            var edited = new[] { new HashSet<string>(objects), new HashSet<string>(research) };
            void Edit(HashSet<string> set, IEnumerable<string> entries, Func<C3MatchContentPreset, IEnumerable<string>> others, bool isResearch)
            {
                foreach (string entry in entries.Select(Entry))
                    if (on) AddBan(set, entry, isResearch);
                    else if (!kept.Any(other => others(other).Select(Entry).Contains(entry))) set.Remove(entry);
            }
            Edit(edited[0], preset.Objects, other => other.Objects, isResearch: false);
            Edit(edited[1], preset.Research, other => other.Research, isResearch: true);
            return new C3MatchContentRules(edited[0], edited[1], limits);
        }

        private C3MatchContentRules With(bool researchEntries, IEnumerable<string> edited) => researchEntries
            ? new C3MatchContentRules(objects, edited, limits)
            : new C3MatchContentRules(edited, research, limits);

        public bool Bans(string country, string objectSid) => Matches(objects, country, objectSid, objectSid);

        public bool Bans(string country, string researchSid, string suffix) =>
            Matches(research, country, researchSid, suffix);

        public int? Limit(string country, string objectSid) =>
            limits.TryGetValue(country + "/" + objectSid, out int own) ? own
            : limits.TryGetValue(AllNations + "/" + objectSid, out int all) ? all
            : null;

        private static bool Matches(string[] entries, string country, string sid, string suffix)
        {
            if (Array.IndexOf(entries, Allowed + country + "/" + sid) >= 0) return false;
            foreach (string entry in entries)
            {
                if (entry.StartsWith(Allowed, StringComparison.Ordinal)) continue;
                int slash = entry.IndexOf('/');
                if (entry.AsSpan(0, slash).SequenceEqual(AllNations)
                        ? entry.AsSpan(slash + 1).SequenceEqual(suffix)
                        : entry.AsSpan(0, slash).SequenceEqual(country) && entry.AsSpan(slash + 1).SequenceEqual(sid))
                    return true;
            }
            return false;
        }

        // Only what differs from the defaults is written.
        public void AddTo(IDictionary<string, string> values)
        {
            if (objects.Length != 0) values[BannedObjectsKey] = string.Join(",", objects);
            if (research.Length != 0) values[BannedResearchKey] = string.Join(",", research);
            if (limits.Count != 0)
                values[UnitLimitsKey] = string.Join(",", limits.Select(limit =>
                    limit.Key + ":" + limit.Value.ToString(CultureInfo.InvariantCulture)));
        }

        public static C3MatchContentRules FromMap(IReadOnlyDictionary<string, string> values)
        {
            Dictionary<string, int>? unitLimits = null;
            if (values.TryGetValue(UnitLimitsKey, out string text))
            {
                unitLimits = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (string item in List(text))
                {
                    int colon = item.LastIndexOf(':');
                    if (colon < 0 || !int.TryParse(item.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture,
                            out int count) || !unitLimits.TryAdd(item[..colon], count))
                        throw new FormatException($"Invalid unit limit '{item}'.");
                }
            }
            return new C3MatchContentRules(
                values.TryGetValue(BannedObjectsKey, out string bannedObjects) ? List(bannedObjects) : null,
                values.TryGetValue(BannedResearchKey, out string bannedResearch) ? List(bannedResearch) : null,
                unitLimits);
        }

        private static string[] List(string text) =>
            text.Length == 0 ? Array.Empty<string>() : text.Split(',');

        private static string[] Entries(IEnumerable<string> entries, bool research)
        {
            var sorted = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string entry in entries) sorted.Add(Entry(entry));
            sorted.RemoveWhere(entry => entry.StartsWith(Allowed, StringComparison.Ordinal) &&
                !sorted.Contains(NamedEntry(entry[1..], research).All));
            return sorted.ToArray();
        }

        private static C3ContentEntry NamedEntry(string named, bool research)
        {
            int slash = named.IndexOf('/');
            return new C3ContentEntry(research, named[..slash], named[(slash + 1)..]);
        }

        private static string Entry(string text)
        {
            string entry = text.Trim().ToLowerInvariant();
            // An exception names one nation.
            string named = entry.StartsWith(Allowed, StringComparison.Ordinal) ? entry[1..] : entry;
            int slash = named.IndexOf('/');
            if (slash <= 0 || slash == named.Length - 1 || named.IndexOf('/', slash + 1) >= 0 ||
                named.IndexOfAny(new[] { ',', ':', '+' }) >= 0 ||
                named != entry && named.StartsWith(AllNations + "/", StringComparison.Ordinal))
                throw new FormatException($"Invalid content rule entry '{text}'.");
            return entry;
        }

        public bool Equals(C3MatchContentRules? other) =>
            other != null && objects.SequenceEqual(other.objects) && research.SequenceEqual(other.research) &&
            limits.SequenceEqual(other.limits);

        public override bool Equals(object? obj) => obj is C3MatchContentRules other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(objects.Length, research.Length, limits.Count);
    }
}
