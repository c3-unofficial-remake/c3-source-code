// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;

namespace C3World
{
    // The enums keep the original's ids.
    public enum C3CenturyPolicy : byte { Default, Disabled, Completed }

    public enum C3CaptureRule : byte { Default, NoPeasants, NoCentersPeasants, OnlyArtillery }
    // What a capture destroys, the same for every player: the
    // original's random destruction, nothing, or everything.
    public enum C3CaptureOutcomeRule : byte { Default, NoKills, WithKills }
    // Paid walls: each wall or palisade piece is charged when it is laid.
    public enum C3PaidWallsRule : byte { Off, On }
    // Unreachable construction: a building or wall piece none of the selected
    // builders can walk to is refused; the original lays it anyway.
    public enum C3UnreachableConstructionRule : byte { Allowed, Forbidden }
    // Squads in ships: whether a squad keeps its formation aboard a ferry;
    // the original dissolves it when it is ordered aboard.
    public enum C3SquadsInShipsRule : byte { Off, On }
    public enum C3PatrolRule : byte { Off, On }
    // The privacy rules: hide opponent names, hide opponent scores while the
    // match is undecided, and let spectators see both anyway.
    public enum C3PrivacyRule : byte { Off, On }
    // The original's values that only ban objects or research are content
    // rules here (C3MatchContentRules); the rest keep the original's ids.
    public enum C3BalloonRule : byte { Default, With = 2 }
    public enum C3CannonRule : byte { Default, ExpensiveCannons = 2 }
    public enum C3MortarRule : byte { Default, Stronger, Weaker }
    public enum C3MarketDipRule : byte { Default, ExpensiveMercs = 4 }
    // The bounds of a match's speed factor, simulated seconds per real
    // second, whatever preset or command sets it. The server owns it
    // (C3MatchControlServer). The
    // presets a match starts at are the gameplay data's (C3MatchPresets.Speeds).
    public static class C3MatchSpeeds
    {
        // World time runs at real time until a speed is applied.
        public const float RealTime = 1f;
        public const float Minimum = 0.25f;
        public const float Maximum = 8f;

        public static bool IsValid(float speed) => speed >= Minimum && speed <= Maximum;
    }
    public enum C3AdviserAssistant : byte { Default, Without }
    // Who a player may send resources to; the original allows allies only.
    public enum C3ResourceTransferRule : byte { Allies, Disabled, Everyone }
    public enum C3ShortagesRule : byte { Mild, Normal, Harsh }
    // The lobby's Cheats option: side control and object placement.
    public enum C3CheatsRule : byte { Off, On }
    // Helpers: whether a match's players may use the interface helpers the
    // original does not have.
    public enum C3HelpersRule : byte { Allowed, Off }
    // How the players of a match of several humans pause (C3PauseAllowance):
    // a limited allowance with a timed resume, no limit, or not at all.
    public enum C3PauseRule : byte { Competitive, Unlimited, Off }
    // Adjustable speed: whether the host of a match of several humans
    // changes its speed mid-game; a single human always may.
    public enum C3AdjustableSpeedRule : byte { Off, On }
    // Pause at game start: the match starts paused once the start hold
    // ends, and a player resumes it.
    public enum C3StartPausedRule : byte { Off, On }
    // The victory conditions: elimination alone, or
    // at the time limit the best team by territory or by score.
    public enum C3VictoryRule : byte { Elimination, Territory, Score }
    // What a player must lose to be defeated: the original's buildings, or
    // every unit (C3EliminationRule.AnyUnitKeepsAlive).
    public enum C3DefeatRule : byte { Buildings, Units }
    // Who may download the match's replay, or its save, from the match
    // server (C3MatchDownloads).
    public enum C3DownloadRule : byte { Host, AfterMatch, TeamOut, Anytime, Nobody }
    // Who may watch a running match from the room browser as an external
    // spectator; in-room spectator seats stay live.
    public enum C3SpectatorsRule : byte { Off, AskHost, Password, Open }
    // Delay applied to external spectators watching a running match.
    public enum C3SpectatorDelayRule : byte { NoDelay, Minutes2, Minutes5 }
    // The environment rules: what the server's sky
    // starts from and how it changes (C3Weather). As the map keeps the
    // map's own.
    public enum C3TimeOfDayRule : byte { AsMap, Dawn, Day, Dusk, Night }
    public enum C3DayCycleRule : byte { AsMap, Off, Slow, Normal, Fast }
    public enum C3WeatherRule : byte { AsMap, Off, On }
    // How heavy the weather gets under C3WeatherRule.On.
    public enum C3WeatherStrengthRule : byte { Light, Moderate, Heavy }

    public static class C3SpectatorDelays
    {
        public static int Seconds(C3SpectatorDelayRule rule) => rule switch
        {
            C3SpectatorDelayRule.NoDelay => 0,
            C3SpectatorDelayRule.Minutes2 => 2 * 60,
            C3SpectatorDelayRule.Minutes5 => 5 * 60,
            _ => 0
        };
    }

    // Match-wide inputs: the resource preset and every additional option
    // of the original. The preset rules (resources, peace time, starting
    // units, limit, game speed, time limit) name a row of the gameplay
    // data's C3MatchPresets by its id; an empty id is the data's default
    // row. The adviser assistant is carried only: the original runs its
    // economic AI for the human player, and there is no economic AI here.
    public readonly struct C3MatchRules : IEquatable<C3MatchRules>
    {
        // Defaults follow the original's map settings reset: a zeroed map
        // and the profile's game speed, whose default is mode 1, Fast, the
        // original's real time.
        public C3MatchRules(
            string resources,
            C3CenturyPolicy century = C3CenturyPolicy.Default,
            string peaceTime = "",
            string startingUnits = "",
            C3CaptureRule capture = C3CaptureRule.Default,
            C3BalloonRule balloon = C3BalloonRule.Default,
            C3CannonRule cannons = C3CannonRule.Default,
            C3MarketDipRule marketDip = C3MarketDipRule.Default,
            string limit = "",
            string gameSpeed = "",
            C3AdviserAssistant adviserAssistant = C3AdviserAssistant.Default,
            C3MortarRule mortars = C3MortarRule.Default,
            C3ResourceTransferRule resourceTransfers = C3ResourceTransferRule.Allies,
            C3ShortagesRule shortages = C3ShortagesRule.Normal,
            bool cheats = false,
            C3PauseRule pauses = C3PauseRule.Competitive,
            bool adjustableSpeed = true,
            bool startPaused = false,
            C3CaptureOutcomeRule captureOutcome = C3CaptureOutcomeRule.Default,
            bool paidWalls = false,
            bool forbidUnreachableConstruction = false,
            bool squadsInShips = false,
            bool hideNames = false,
            bool hideScores = false,
            bool spectatorView = false,
            C3VictoryRule victory = C3VictoryRule.Elimination,
            string timeLimit = "",
            C3DefeatRule defeat = C3DefeatRule.Buildings,
            string addons = "",
            C3DownloadRule downloads = C3DownloadRule.Host,
            C3MatchContentRules? content = null,
            bool helpers = true,
            C3SpectatorsRule spectators = C3SpectatorsRule.AskHost,
            C3SpectatorDelayRule spectatorDelay = C3SpectatorDelayRule.Minutes2,
            bool patrol = false)
        {
            this.content = content;
            WorldObjectLimit = null;
            values = new Values();
            values.Addons = Packed(addons.Split(',', StringSplitOptions.RemoveEmptyEntries));
            values.Resources = PresetId(resources, nameof(resources));
            values.Century = Defined(century, nameof(century));
            values.PeaceTime = PresetId(peaceTime, nameof(peaceTime));
            values.StartingUnits = PresetId(startingUnits, nameof(startingUnits));
            values.Capture = Defined(capture, nameof(capture));
            values.Balloon = Defined(balloon, nameof(balloon));
            values.Cannons = Defined(cannons, nameof(cannons));
            values.MarketDip = Defined(marketDip, nameof(marketDip));
            values.Limit = PresetId(limit, nameof(limit));
            values.GameSpeed = PresetId(gameSpeed, nameof(gameSpeed));
            values.AdviserAssistant = Defined(adviserAssistant, nameof(adviserAssistant));
            values.Mortars = Defined(mortars, nameof(mortars));
            values.ResourceTransfers = Defined(resourceTransfers, nameof(resourceTransfers));
            values.Shortages = Defined(shortages, nameof(shortages));
            values.Cheats = cheats ? C3CheatsRule.On : C3CheatsRule.Off;
            values.Helpers = helpers ? C3HelpersRule.Allowed : C3HelpersRule.Off;
            values.Pauses = Defined(pauses, nameof(pauses));
            values.AdjustableSpeed = adjustableSpeed ? C3AdjustableSpeedRule.On : C3AdjustableSpeedRule.Off;
            values.StartPaused = startPaused ? C3StartPausedRule.On : C3StartPausedRule.Off;
            values.CaptureOutcome = Defined(captureOutcome, nameof(captureOutcome));
            values.PaidWalls = paidWalls ? C3PaidWallsRule.On : C3PaidWallsRule.Off;
            values.UnreachableConstruction = forbidUnreachableConstruction ? C3UnreachableConstructionRule.Forbidden : C3UnreachableConstructionRule.Allowed;
            values.SquadsInShips = squadsInShips ? C3SquadsInShipsRule.On : C3SquadsInShipsRule.Off;
            values.Patrol = patrol ? C3PatrolRule.On : C3PatrolRule.Off;
            values.HideNames = hideNames ? C3PrivacyRule.On : C3PrivacyRule.Off;
            values.HideScores = hideScores ? C3PrivacyRule.On : C3PrivacyRule.Off;
            values.SpectatorView = spectatorView ? C3PrivacyRule.On : C3PrivacyRule.Off;
            values.Victory = Defined(victory, nameof(victory));
            values.TimeLimit = PresetId(timeLimit, nameof(timeLimit));
            values.Defeat = Defined(defeat, nameof(defeat));
            values.Downloads = Defined(downloads, nameof(downloads));
            values.Spectators = Defined(spectators, nameof(spectators));
            values.SpectatorDelay = Defined(spectatorDelay, nameof(spectatorDelay));
            values.WeatherStrength = C3WeatherStrengthRule.Moderate;
        }

        private readonly Values values;
        private readonly C3MatchContentRules? content;

        private C3MatchRules(Values values, C3MatchContentRules content, int? worldObjectLimit = null)
        {
            this.values = values;
            this.content = content;
            WorldObjectLimit = worldObjectLimit;
        }

        internal Values Raw => values;
        internal static C3MatchRules Of(Values values, C3MatchContentRules content) => new(values, content);

        public C3MatchContentRules Content => content ?? C3MatchContentRules.Default;
        public C3MatchRules WithContent(C3MatchContentRules rules) => new(values, rules, WorldObjectLimit);

        internal struct Values
        {
            internal Unity.Collections.FixedString64Bytes Resources;
            internal C3CenturyPolicy Century;
            internal Unity.Collections.FixedString64Bytes PeaceTime;
            internal Unity.Collections.FixedString64Bytes StartingUnits;
            internal C3CaptureRule Capture;
            internal C3BalloonRule Balloon;
            internal C3CannonRule Cannons;
            internal C3MarketDipRule MarketDip;
            internal Unity.Collections.FixedString64Bytes Limit;
            internal Unity.Collections.FixedString64Bytes GameSpeed;
            internal C3AdviserAssistant AdviserAssistant;
            internal C3MortarRule Mortars;
            internal C3ResourceTransferRule ResourceTransfers;
            internal C3ShortagesRule Shortages;
            internal C3CheatsRule Cheats;
            internal C3HelpersRule Helpers;
            internal C3PauseRule Pauses;
            internal C3AdjustableSpeedRule AdjustableSpeed;
            internal C3StartPausedRule StartPaused;
            internal C3CaptureOutcomeRule CaptureOutcome;
            internal C3PaidWallsRule PaidWalls;
            internal C3UnreachableConstructionRule UnreachableConstruction;
            internal C3SquadsInShipsRule SquadsInShips;
            internal C3PatrolRule Patrol;
            internal C3PrivacyRule HideNames;
            internal C3PrivacyRule HideScores;
            internal C3PrivacyRule SpectatorView;
            internal C3VictoryRule Victory;
            internal Unity.Collections.FixedString64Bytes TimeLimit;
            internal C3DefeatRule Defeat;
            internal C3DownloadRule Downloads;
            internal C3SpectatorsRule Spectators;
            internal C3SpectatorDelayRule SpectatorDelay;
            internal C3TimeOfDayRule TimeOfDay;
            internal C3DayCycleRule DayCycle;
            internal C3WeatherRule Weather;
            internal C3WeatherStrengthRule WeatherStrength;
            // The match's common addons: their ids, separated by commas.
            internal Unity.Collections.FixedString512Bytes Addons;
        }

        // The key a common addon has in the rules' map, before its id; its
        // value is on or off.
        public const string AddonKey = "addon.";

        // The common addons every end of the match holds,
        // in the order they were named; the base game's is not among them.
        public IReadOnlyList<string> Addons => values.Addons.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);

        public bool HasAddon(string id) => ((IList<string>)Addons).Contains(id);

        public C3MatchRules WithAddons(IEnumerable<string> ids)
        {
            Values next = values;
            next.Addons = Packed(ids);
            return new C3MatchRules(next, Content, WorldObjectLimit);
        }

        // How many common addons a match may name, and how long an id of
        // one may be: what its rules' map and the room's settings carry.
        public const int MaximumAddons = 24;
        public const int MaximumAddonIdLength = 48;

        private static Unity.Collections.FixedString512Bytes Packed(IEnumerable<string> ids)
        {
            var listed = new List<string>();
            foreach (string id in ids)
            {
                if (!C3Runtime.C3AddonManifest.IsId(id) || id.Length > MaximumAddonIdLength)
                    throw new FormatException($"'{id}' is no addon id a match can name.");
                if (listed.Contains(id)) continue;
                listed.Add(id);
            }
            string text = string.Join(",", listed);
            if (listed.Count > MaximumAddons ||
                System.Text.Encoding.UTF8.GetByteCount(text) > Unity.Collections.FixedString512Bytes.UTF8MaxLengthInBytes)
                throw new FormatException($"A match names {MaximumAddons} addons at most.");
            return new Unity.Collections.FixedString512Bytes(text);
        }

        // As many of these addons, in their order, as a match may name. An
        // addon installed here that is not common (a bot's, a legacy one) is
        // no part of a match's set and is left out.
        // An item's adapter goes with it; one whose item is not named does not.
        public static IReadOnlyList<string> Fitting(IEnumerable<string> ids, C3Runtime.C3AddonRegistry registry)
        {
            var fitting = new List<string>();
            foreach (string id in System.Linq.Enumerable.Distinct(registry.WithAdapters(
                         System.Linq.Enumerable.Where(ids, id => registry.Find(id)?.Manifest.Adapts == null))))
            {
                if (registry.Find(id) is { Manifest: { Common: false } }) continue;
                fitting.Add(id);
                try { Packed(fitting); }
                catch (FormatException) { fitting.RemoveAt(fitting.Count - 1); }
            }
            return fitting;
        }

        // The common addons this player has turned on: what a room or a
        // Custom Game they host starts with.
        public static IEnumerable<string> EnabledAddons(C3Runtime.C3AddonRegistry registry, C3Runtime.C3SettingsValues settings)
        {
            foreach ((string id, _) in OfferedAddons(registry))
                if (registry.Enabled(registry.Find(id)!, settings)) yield return id;
        }

        // The common addons a match may be given here: the installed ones
        // that load, without the core packages.
        public static IEnumerable<(string Id, string Name)> OfferedAddons(C3Runtime.C3AddonRegistry registry)
        {
            foreach (C3Runtime.C3Addon addon in registry.Addons)
                if (!addon.Manifest.Core && addon.Manifest.Common && addon.Refused == null)
                    yield return (addon.Id, addon.Name);
        }

        public string Resources => values.Resources.ToString();
        public C3CenturyPolicy Century => values.Century;
        public string PeaceTime => values.PeaceTime.ToString();
        public string StartingUnits => values.StartingUnits.ToString();
        public C3CaptureRule Capture => values.Capture;
        public C3CaptureOutcomeRule CaptureOutcome => values.CaptureOutcome;
        public C3PaidWallsRule PaidWallsRule => values.PaidWalls;
        public bool PaidWalls => PaidWallsRule == C3PaidWallsRule.On;
        public C3UnreachableConstructionRule UnreachableConstructionRule => values.UnreachableConstruction;
        public bool UnreachableConstructionForbidden => UnreachableConstructionRule == C3UnreachableConstructionRule.Forbidden;
        public C3SquadsInShipsRule SquadsInShipsRule => values.SquadsInShips;
        public bool SquadsInShips => SquadsInShipsRule == C3SquadsInShipsRule.On;
        public C3PatrolRule PatrolRule => values.Patrol;
        public bool Patrol => PatrolRule == C3PatrolRule.On;
        public C3PrivacyRule HideNamesRule => values.HideNames;
        public C3PrivacyRule HideScoresRule => values.HideScores;
        public C3PrivacyRule SpectatorViewRule => values.SpectatorView;
        public bool HideNames => HideNamesRule == C3PrivacyRule.On;
        public bool HideScores => HideScoresRule == C3PrivacyRule.On;
        public bool SpectatorView => SpectatorViewRule == C3PrivacyRule.On;

        // Whether the server withholds opponents' names, or scores, from a
        // viewer of an undecided match: a spectator sees them under Spectator
        // view.
        public bool HidesNamesFrom(bool spectator) => HideNames && !(spectator && SpectatorView);
        public bool HidesScoresFrom(bool spectator) => HideScores && !(spectator && SpectatorView);
        public C3BalloonRule Balloon => values.Balloon;
        public C3CannonRule Cannons => values.Cannons;
        public C3MarketDipRule MarketDip => values.MarketDip;
        public string Limit => values.Limit.ToString();
        public string GameSpeed => values.GameSpeed.ToString();
        public C3AdviserAssistant AdviserAssistant => values.AdviserAssistant;
        public C3MortarRule Mortars => values.Mortars;
        public C3ResourceTransferRule ResourceTransfers => values.ResourceTransfers;
        public C3ShortagesRule Shortages => values.Shortages;
        public C3CheatsRule CheatsRule => values.Cheats;
        public bool Cheats => CheatsRule == C3CheatsRule.On;
        public C3HelpersRule HelpersRule => values.Helpers;
        public bool Helpers => HelpersRule == C3HelpersRule.Allowed;
        public C3PauseRule Pauses => values.Pauses;
        public C3AdjustableSpeedRule AdjustableSpeedRule => values.AdjustableSpeed;
        public bool AdjustableSpeed => AdjustableSpeedRule == C3AdjustableSpeedRule.On;
        public C3StartPausedRule StartPausedRule => values.StartPaused;
        public bool StartPaused => StartPausedRule == C3StartPausedRule.On;
        public C3VictoryRule Victory => values.Victory;
        public string TimeLimit => values.TimeLimit.ToString();
        public C3DefeatRule Defeat => values.Defeat;
        public C3DownloadRule Downloads => values.Downloads;
        public C3SpectatorsRule Spectators => values.Spectators;
        public C3SpectatorDelayRule SpectatorDelay => values.SpectatorDelay;
        public C3TimeOfDayRule TimeOfDay => values.TimeOfDay;
        public C3DayCycleRule DayCycle => values.DayCycle;
        public C3WeatherRule Weather => values.Weather;
        public C3WeatherStrengthRule WeatherStrength => values.WeatherStrength;

        public C3MatchRules WithSpectators(C3SpectatorsRule spectators)
        {
            Values next = values;
            next.Spectators = Defined(spectators, nameof(spectators));
            return new C3MatchRules(next, Content, WorldObjectLimit);
        }

        public C3MatchRules WithSpectatorDelay(C3SpectatorDelayRule delay)
        {
            Values next = values;
            next.SpectatorDelay = Defined(delay, nameof(delay));
            return new C3MatchRules(next, Content, WorldObjectLimit);
        }

        // Shared capacity for authority object counts and economy decoding.
        public const int MaximumWorldObjects = 100000;
        public const string WorldObjectLimitKey = "world-object-limit";
        // A limit supplied with the rules, or the limit captured from the world.
        // An omitted value lets Continue keep the checkpoint's limit.
        public int? WorldObjectLimit { get; }
        internal C3MatchRules WithWorldObjectLimit(int? limit) => new(values, Content, limit);
        internal static bool IsValidWorldObjectLimit(int limit) => limit is >= 0 and <= MaximumWorldObjects;
        internal static bool TryParseWorldObjectLimit(string text, out int limit) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) && IsValidWorldObjectLimit(limit);

        private static int ParseWorldObjectLimit(string text) => TryParseWorldObjectLimit(text, out int limit)
            ? limit
            : throw new FormatException($"Invalid value '{text}' for match rule '{WorldObjectLimitKey}'.");

        private void WriteWorldObjectLimit(Dictionary<string, string> stored)
        {
            if (WorldObjectLimit is { } limit) stored.Add(WorldObjectLimitKey, limit.ToString(CultureInfo.InvariantCulture));
        }

        // The single mapping between rule keys, enum names and match inputs.
        public static IReadOnlyList<C3MatchRule> Definitions { get; } = Array.AsReadOnly(new C3MatchRule[]
        {
            Preset("resources", false, rules => rules.Resources, (ref Values rules, string id) => rules.Resources = id),
            new("century", true, C3CenturyPolicy.Default, rules => rules.Century,
                (ref Values rules, object value) => rules.Century = (C3CenturyPolicy)value,
                (C3CenturyPolicy.Default, "default"),
                (C3CenturyPolicy.Disabled, "disabled"),
                (C3CenturyPolicy.Completed, "completed")),
            Preset("peace-time", false, rules => rules.PeaceTime, (ref Values rules, string id) => rules.PeaceTime = id),
            Preset("starting-units", false, rules => rules.StartingUnits,
                (ref Values rules, string id) => rules.StartingUnits = id),
            new("capture", true, C3CaptureRule.Default, rules => rules.Capture,
                (ref Values rules, object value) => rules.Capture = (C3CaptureRule)value,
                (C3CaptureRule.Default, "default"),
                (C3CaptureRule.NoPeasants, "no-peasants"),
                (C3CaptureRule.NoCentersPeasants, "no-centers-peasants"),
                (C3CaptureRule.OnlyArtillery, "only-artillery")),
            new("capture-outcome", true, C3CaptureOutcomeRule.Default, rules => rules.CaptureOutcome,
                (ref Values rules, object value) => rules.CaptureOutcome = (C3CaptureOutcomeRule)value,
                (C3CaptureOutcomeRule.Default, "default"),
                (C3CaptureOutcomeRule.NoKills, "no-kills"),
                (C3CaptureOutcomeRule.WithKills, "with-kills")),
            new("balloon", true, C3BalloonRule.Default, rules => rules.Balloon,
                (ref Values rules, object value) => rules.Balloon = (C3BalloonRule)value,
                (C3BalloonRule.Default, "default"),
                (C3BalloonRule.With, "with")),
            new("cannons", true, C3CannonRule.Default, rules => rules.Cannons,
                (ref Values rules, object value) => rules.Cannons = (C3CannonRule)value,
                (C3CannonRule.Default, "default"),
                (C3CannonRule.ExpensiveCannons, "expensive-cannons")),
            new("market-dip", true, C3MarketDipRule.Default, rules => rules.MarketDip,
                (ref Values rules, object value) => rules.MarketDip = (C3MarketDipRule)value,
                (C3MarketDipRule.Default, "default"),
                (C3MarketDipRule.ExpensiveMercs, "expensive-mercs")),
            Preset("limit", true, rules => rules.Limit, (ref Values rules, string id) => rules.Limit = id),
            Preset("game-speed", true, rules => rules.GameSpeed, (ref Values rules, string id) => rules.GameSpeed = id),
            new("adviser-assistant", C3AdviserAssistant.Default, rules => rules.AdviserAssistant,
                (ref Values rules, object value) => rules.AdviserAssistant = (C3AdviserAssistant)value,
                (C3AdviserAssistant.Default, "default"),
                (C3AdviserAssistant.Without, "without")),
            new("mortars", true, C3MortarRule.Default, rules => rules.Mortars,
                (ref Values rules, object value) => rules.Mortars = (C3MortarRule)value,
                (C3MortarRule.Default, "default"),
                (C3MortarRule.Stronger, "stronger"),
                (C3MortarRule.Weaker, "weaker")),
            new("paid-walls", true, C3PaidWallsRule.Off, rules => rules.PaidWallsRule,
                (ref Values rules, object value) => rules.PaidWalls = (C3PaidWallsRule)value,
                (C3PaidWallsRule.Off, "off"),
                (C3PaidWallsRule.On, "on")),
            new("unreachable-construction", true, C3UnreachableConstructionRule.Allowed, rules => rules.UnreachableConstructionRule,
                (ref Values rules, object value) => rules.UnreachableConstruction = (C3UnreachableConstructionRule)value,
                (C3UnreachableConstructionRule.Allowed, "allowed"),
                (C3UnreachableConstructionRule.Forbidden, "forbidden")),
            new("squads-in-ships", true, C3SquadsInShipsRule.Off, rules => rules.SquadsInShipsRule,
                (ref Values rules, object value) => rules.SquadsInShips = (C3SquadsInShipsRule)value,
                (C3SquadsInShipsRule.Off, "off"),
                (C3SquadsInShipsRule.On, "on")),
            new("patrol", true, C3PatrolRule.Off, rules => rules.PatrolRule,
                (ref Values rules, object value) => rules.Patrol = (C3PatrolRule)value,
                (C3PatrolRule.Off, "off"),
                (C3PatrolRule.On, "on")),
            new("resource-transfers", true, C3ResourceTransferRule.Allies, rules => rules.ResourceTransfers,
                (ref Values rules, object value) => rules.ResourceTransfers = (C3ResourceTransferRule)value,
                (C3ResourceTransferRule.Allies, "allies"),
                (C3ResourceTransferRule.Disabled, "disabled"),
                (C3ResourceTransferRule.Everyone, "everyone")),
            new("shortages", true, C3ShortagesRule.Normal, rules => rules.Shortages,
                (ref Values rules, object value) => rules.Shortages = (C3ShortagesRule)value,
                (C3ShortagesRule.Mild, "mild"),
                (C3ShortagesRule.Normal, "normal"),
                (C3ShortagesRule.Harsh, "harsh")),
            new("cheats", true, C3CheatsRule.Off, rules => rules.CheatsRule,
                (ref Values rules, object value) => rules.Cheats = (C3CheatsRule)value,
                (C3CheatsRule.Off, "off"),
                (C3CheatsRule.On, "on")),
            new("helpers", true, C3HelpersRule.Allowed, rules => rules.HelpersRule,
                (ref Values rules, object value) => rules.Helpers = (C3HelpersRule)value,
                (C3HelpersRule.Allowed, "allowed"),
                (C3HelpersRule.Off, "off")),
            new("pauses", true, C3PauseRule.Competitive, rules => rules.Pauses,
                (ref Values rules, object value) => rules.Pauses = (C3PauseRule)value,
                (C3PauseRule.Competitive, "competitive"),
                (C3PauseRule.Unlimited, "unlimited"),
                (C3PauseRule.Off, "off")),
            new("adjustable-speed", true, C3AdjustableSpeedRule.On, rules => rules.AdjustableSpeedRule,
                (ref Values rules, object value) => rules.AdjustableSpeed = (C3AdjustableSpeedRule)value,
                (C3AdjustableSpeedRule.Off, "off"),
                (C3AdjustableSpeedRule.On, "on")),
            new("start-paused", true, C3StartPausedRule.Off, rules => rules.StartPausedRule,
                (ref Values rules, object value) => rules.StartPaused = (C3StartPausedRule)value,
                (C3StartPausedRule.Off, "off"),
                (C3StartPausedRule.On, "on")),
            new("hide-names", true, C3PrivacyRule.Off, rules => rules.HideNamesRule,
                (ref Values rules, object value) => rules.HideNames = (C3PrivacyRule)value,
                (C3PrivacyRule.Off, "off"), (C3PrivacyRule.On, "on")),
            new("hide-scores", true, C3PrivacyRule.Off, rules => rules.HideScoresRule,
                (ref Values rules, object value) => rules.HideScores = (C3PrivacyRule)value,
                (C3PrivacyRule.Off, "off"), (C3PrivacyRule.On, "on")),
            new("spectator-view", true, C3PrivacyRule.Off, rules => rules.SpectatorViewRule,
                (ref Values rules, object value) => rules.SpectatorView = (C3PrivacyRule)value,
                (C3PrivacyRule.Off, "off"), (C3PrivacyRule.On, "on")),
            new("victory", C3VictoryRule.Elimination, rules => rules.Victory,
                (ref Values rules, object value) => rules.Victory = (C3VictoryRule)value,
                (C3VictoryRule.Elimination, "elimination"),
                (C3VictoryRule.Territory, "territory"),
                (C3VictoryRule.Score, "score")),
            Preset("time-limit", false, rules => rules.TimeLimit, (ref Values rules, string id) => rules.TimeLimit = id),
            new("defeat", true, C3DefeatRule.Buildings, rules => rules.Defeat,
                (ref Values rules, object value) => rules.Defeat = (C3DefeatRule)value,
                (C3DefeatRule.Buildings, "buildings"),
                (C3DefeatRule.Units, "units")),
            new("downloads", true, C3DownloadRule.Host, rules => rules.Downloads,
                (ref Values rules, object value) => rules.Downloads = (C3DownloadRule)value,
                (C3DownloadRule.Host, "host"), (C3DownloadRule.AfterMatch, "after-match"),
                (C3DownloadRule.TeamOut, "team-out"), (C3DownloadRule.Anytime, "anytime"),
                (C3DownloadRule.Nobody, "nobody")),
            new("spectators", true, C3SpectatorsRule.AskHost, rules => rules.Spectators,
                (ref Values rules, object value) => rules.Spectators = (C3SpectatorsRule)value,
                (C3SpectatorsRule.Off, "off"),
                (C3SpectatorsRule.AskHost, "ask-host"),
                (C3SpectatorsRule.Password, "password"),
                (C3SpectatorsRule.Open, "open")),
            new("spectator-delay", true, C3SpectatorDelayRule.Minutes2, rules => rules.SpectatorDelay,
                (ref Values rules, object value) => rules.SpectatorDelay = (C3SpectatorDelayRule)value,
                (C3SpectatorDelayRule.NoDelay, "none"),
                (C3SpectatorDelayRule.Minutes2, "2-min"),
                (C3SpectatorDelayRule.Minutes5, "5-min")),
            new("time-of-day", C3TimeOfDayRule.AsMap, rules => rules.TimeOfDay,
                (ref Values rules, object value) => rules.TimeOfDay = (C3TimeOfDayRule)value,
                (C3TimeOfDayRule.AsMap, "map"), (C3TimeOfDayRule.Dawn, "dawn"), (C3TimeOfDayRule.Day, "day"),
                (C3TimeOfDayRule.Dusk, "dusk"), (C3TimeOfDayRule.Night, "night")),
            new("day-cycle", C3DayCycleRule.AsMap, rules => rules.DayCycle,
                (ref Values rules, object value) => rules.DayCycle = (C3DayCycleRule)value,
                (C3DayCycleRule.AsMap, "map"), (C3DayCycleRule.Off, "off"), (C3DayCycleRule.Slow, "slow"),
                (C3DayCycleRule.Normal, "normal"), (C3DayCycleRule.Fast, "fast")),
            new("weather", C3WeatherRule.AsMap, rules => rules.Weather,
                (ref Values rules, object value) => rules.Weather = (C3WeatherRule)value,
                (C3WeatherRule.AsMap, "map"), (C3WeatherRule.Off, "off"), (C3WeatherRule.On, "on")),
            new("weather-strength", C3WeatherStrengthRule.Moderate, rules => rules.WeatherStrength,
                (ref Values rules, object value) => rules.WeatherStrength = (C3WeatherStrengthRule)value,
                (C3WeatherStrengthRule.Light, "light"), (C3WeatherStrengthRule.Moderate, "moderate"),
                (C3WeatherStrengthRule.Heavy, "heavy"))
        });

        private delegate void PresetSetter(ref Values rules, string id);

        private static C3MatchRule Preset(string key, bool changesOnContinue, Func<C3MatchRules, string> get,
            PresetSetter set) =>
            new(key, changesOnContinue, get, (ref Values rules, object id) => set(ref rules, (string)id));

        // Keys of rules this build renamed or no longer has, which files
        // written before still carry: each with the key it reads as, null
        // for none.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (string Old, string? Now)[] FormerKeys = Array.Empty<(string, string?)>();

        // Whether a key of a settings table is a rule's or a match addon's.
        public static bool IsRule(string key)
        {
            if (key == WorldObjectLimitKey || key.StartsWith(AddonKey, StringComparison.Ordinal))
                return true;
            foreach (C3MatchRule rule in Definitions)
                if (rule.Key == key) return true;
            return false;
        }

        // The unknown keys read on this thread while a match list counts them,
        // each with how many rule tables held it: a list of old files logs a
        // removed rule once, not once per file.
        [ThreadStatic]
        [C3Runtime.C3ProcessShared("per thread, and set only while a match list reads its files")]
        private static Dictionary<string, int>? unknownKeys;

        // Counts the unknown keys read on this thread until the returned
        // counts are passed to EndCountingUnknownKeys, instead of logging each.
        internal static Dictionary<string, int>? BeginCountingUnknownKeys()
        {
            Dictionary<string, int>? outer = unknownKeys;
            unknownKeys = new Dictionary<string, int>(StringComparer.Ordinal);
            return outer;
        }

        internal static Dictionary<string, int> EndCountingUnknownKeys(Dictionary<string, int>? outer)
        {
            Dictionary<string, int> counted = unknownKeys ?? new Dictionary<string, int>();
            unknownKeys = outer;
            return counted;
        }

        // A rules table in this build's keys: a former key under the one it
        // reads as or gone, an unknown key gone with a warning.
        private static Dictionary<string, string> Current(IReadOnlyDictionary<string, string> values)
        {
            var current = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string stored, string value) in values)
            {
                string? key = stored;
                foreach ((string old, string? now) in FormerKeys)
                    if (old == stored) key = now;
                if (key == null) continue;
                if (!IsRule(key) && !IsContentKey(key))
                {
                    if (unknownKeys != null) unknownKeys[stored] = unknownKeys.GetValueOrDefault(stored) + 1;
                    else UnityEngine.Debug.LogWarning($"C3 ignores the unknown match rule '{stored}'.");
                    continue;
                }

                if (!current.TryAdd(key, value)) throw new FormatException($"The rules hold '{key}' twice.");
            }

            return current;
        }

        public static C3MatchRule FindRule(string key)
        {
            foreach (C3MatchRule rule in Definitions)
                if (rule.Key == key) return rule;
            throw new FormatException($"Unknown match rule '{key}'.");
        }

        // Every rule by its key, each of the match's common addons as on, and
        // the content rules.
        public Dictionary<string, string> ToMap()
        {
            Dictionary<string, string> values = SettingsMap();
            WriteWorldObjectLimit(values);
            Content.AddTo(values);
            return values;
        }

        // The rules a room lists as options: all but the content rules.
        public Dictionary<string, string> SettingsMap()
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (C3MatchRule rule in Definitions) values.Add(rule.Key, rule.TextOf(this));
            foreach (string id in Addons) values.Add(AddonKey + id, "on");
            return values;
        }

        public static bool IsContentKey(string key) => Array.IndexOf(C3MatchContentRules.Keys, key) >= 0;

        public static C3MatchRules FromMap(IReadOnlyDictionary<string, string> stored)
        {
            Dictionary<string, string> values = Current(stored);
            var addons = new List<string>();
            foreach ((string key, string value) in values)
            {
                if (!key.StartsWith(AddonKey, StringComparison.Ordinal)) continue;
                if (value == "on") addons.Add(key.Substring(AddonKey.Length));
                else if (value != "off") throw new FormatException($"Invalid value '{value}' for '{key}'.");
            }
            Values rules = new();
            foreach (C3MatchRule rule in Definitions)
                rule.Apply(ref rules, values.TryGetValue(rule.Key, out string value) ? rule.Parse(value) : rule.Default);
            rules.Addons = Packed(addons);
            int? objectLimit = values.TryGetValue(WorldObjectLimitKey, out string limit) ? ParseWorldObjectLimit(limit) : null;
            return new C3MatchRules(rules, C3MatchContentRules.FromMap(values), objectLimit);
        }

        // Rules a peer sent, which runs this build: a key it does not know is
        // another build's, and an error.
        public static C3MatchRules Received(IReadOnlyDictionary<string, string> values)
        {
            foreach (string key in values.Keys)
                if (!IsRule(key) && !IsContentKey(key)) throw new FormatException($"Unknown match rule '{key}'.");
            return FromMap(values);
        }

        // The rules a continued match may change, the content rules among
        // them: Continued applies them over its checkpoint's; the others stay the checkpoint's, its
        // addons too, which its file requires (C3MatchAddons.Require). The
        // resources go along for a map nobody played yet (Continued).
        public Dictionary<string, string> ContinueMap()
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (C3MatchRule rule in Definitions)
                if (rule.ChangesOnContinue || rule.Key == ResourcesKey || SetsStartSky(rule.Key)) values.Add(rule.Key, rule.TextOf(this));
            WriteWorldObjectLimit(values);
            Content.AddTo(values);
            return values;
        }

        private const string ResourcesKey = "resources";

        // The environment rules: what a match's sky
        // starts from, a choice for a map nobody played yet and fixed for a
        // played one, whose sky its save keeps (Continued).
        public static bool SetsStartSky(string key) => key is "time-of-day" or "day-cycle" or "weather" or "weather-strength";

        // A rules table (ToMap's) as a generated map holds it (OnGeneratedMap).
        public static Dictionary<string, string> OnGeneratedMap(IReadOnlyDictionary<string, string> stored)
        {
            var values = new Dictionary<string, string>(stored, StringComparer.Ordinal);
            C3MatchRules generated = Default.OnGeneratedMap();
            foreach (C3MatchRule rule in Definitions)
            {
                if (!SetsStartSky(rule.Key)) continue;
                string asMap = rule.TextOf(Default);
                if (values.GetValueOrDefault(rule.Key, asMap) == asMap && rule.TextOf(generated) != asMap)
                    values[rule.Key] = rule.TextOf(generated);
            }
            return values;
        }

        // A generated map has no sky of its own to keep: As the map is a day
        // with no cycle and no weather there.
        public C3MatchRules OnGeneratedMap()
        {
            Values next = values;
            if (next.TimeOfDay == C3TimeOfDayRule.AsMap) next.TimeOfDay = C3TimeOfDayRule.Day;
            if (next.DayCycle == C3DayCycleRule.AsMap) next.DayCycle = C3DayCycleRule.Off;
            if (next.Weather == C3WeatherRule.AsMap) next.Weather = C3WeatherRule.Off;
            return new C3MatchRules(next, Content, WorldObjectLimit);
        }

        public C3MatchRules WithResources(string resources)
        {
            Values next = values;
            next.Resources = PresetId(resources, nameof(resources));
            return new C3MatchRules(next, Content, WorldObjectLimit);
        }

        public C3MatchRules WithGameSpeed(string gameSpeed)
        {
            Values next = values;
            next.GameSpeed = PresetId(gameSpeed, nameof(gameSpeed));
            return new C3MatchRules(next, Content, WorldObjectLimit);
        }

        internal C3MatchRules WithPresets(string resources, string peaceTime, string startingUnits, string limit,
            string gameSpeed, string timeLimit)
        {
            Values next = values;
            next.Resources = resources;
            next.PeaceTime = peaceTime;
            next.StartingUnits = startingUnits;
            next.Limit = limit;
            next.GameSpeed = gameSpeed;
            next.TimeLimit = timeLimit;
            return new C3MatchRules(next, Content, WorldObjectLimit);
        }

        // fromMap: whether these rules' resources are the map's own; unplayed:
        // whether nobody played the match yet, whose environment rules stay
        // a choice. A content rule missing from changes takes its default,
        // as in FromMap.
        public C3MatchRules Continued(IReadOnlyDictionary<string, string> stored, bool fromMap, bool unplayed = false)
        {
            Dictionary<string, string> changes = Current(stored);
            Values next = values;
            int? objectLimit = WorldObjectLimit;
            foreach ((string key, string text) in changes)
            {
                if (IsContentKey(key)) continue;
                if (key == WorldObjectLimitKey)
                {
                    objectLimit = ParseWorldObjectLimit(text);
                    continue;
                }
                C3MatchRule rule = FindRule(key);
                // Only a map's own resources (From map) give way to the
                // chosen ones; a played match keeps its own.
                if (key == ResourcesKey)
                {
                    if (fromMap) rule.Apply(ref next, rule.Parse(text));
                    continue;
                }
                if (SetsStartSky(key))
                {
                    if (unplayed) rule.Apply(ref next, rule.Parse(text));
                    continue;
                }
                if (!rule.ChangesOnContinue)
                    throw new FormatException($"Match rule '{key}' cannot change when a match continues.");
                rule.Apply(ref next, rule.Parse(text));
            }
            return new C3MatchRules(next, C3MatchContentRules.FromMap(changes), objectLimit);
        }

        public C3MatchRules Continued(C3MatchRules chosen, bool fromMap, bool unplayed = false) =>
            Continued(chosen.ContinueMap(), fromMap, unplayed);

        public string ToText() => C3MatchArgument.Write(ToMap());

        public static C3MatchRules FromText(string text) => FromMap(C3MatchArgument.Read(text));

        [C3Runtime.C3ProcessShared("immutable: the default rules")]
        private static readonly C3MatchRules DefaultRules = FromMap(new Dictionary<string, string>());
        public static C3MatchRules Default => DefaultRules;

        public bool Equals(C3MatchRules other) => WorldObjectLimit == other.WorldObjectLimit &&
            values.Equals(other.values) && Content.Equals(other.Content);
        public override bool Equals(object? obj) => obj is C3MatchRules other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(values, WorldObjectLimit);

        private static T Defined<T>(T value, string name) where T : struct, Enum =>
            Enum.IsDefined(typeof(T), value) ? value : throw new ArgumentOutOfRangeException(name);

        // The longest id a preset row may have, in UTF-8 bytes.
        public const int MaximumPresetIdLength = 48;

        // A preset row's id: lowercase letters, digits, '-', '_' and '.';
        // empty for the data's default row.
        public static bool IsPresetId(string id)
        {
            if (id.Length > MaximumPresetIdLength) return false;
            foreach (char c in id)
                if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.')) return false;
            return true;
        }

        private static Unity.Collections.FixedString64Bytes PresetId(string id, string name) =>
            IsPresetId(id) ? new Unity.Collections.FixedString64Bytes(id) : throw new ArgumentOutOfRangeException(name, id, null);
    }

    // A rule by its key: an enum's named values, or a preset's row id
    // (C3MatchPresets), which the rules carry as text.
    public sealed class C3MatchRule
    {
        internal delegate void Setter(ref C3MatchRules.Values rules, object value);

        private readonly Func<C3MatchRules, object> get;
        private readonly Setter set;
        private readonly Dictionary<string, Enum> values = new(StringComparer.Ordinal);
        private readonly Dictionary<Enum, string> names = new();

        internal C3MatchRule(string key, Enum defaultValue, Func<C3MatchRules, Enum> get, Setter set,
            params (Enum Value, string Name)[] choices) : this(key, false, defaultValue, get, set, choices) { }

        internal C3MatchRule(string key, bool changesOnContinue, Enum defaultValue, Func<C3MatchRules, Enum> get,
            Setter set, params (Enum Value, string Name)[] choices)
        {
            Key = key;
            ChangesOnContinue = changesOnContinue;
            Default = defaultValue;
            EnumType = defaultValue.GetType();
            this.get = get;
            this.set = set;
            foreach (var choice in choices)
            {
                values.Add(choice.Name, choice.Value);
                names.Add(choice.Value, choice.Name);
            }
        }

        // A preset rule, whose default is the data's default row.
        internal C3MatchRule(string key, bool changesOnContinue, Func<C3MatchRules, string> get, Setter set)
        {
            Key = key;
            ChangesOnContinue = changesOnContinue;
            Default = string.Empty;
            this.get = get;
            this.set = set;
        }

        public string Key { get; }
        // Whether a continued match may change it (C3MatchRules.Continued).
        public bool ChangesOnContinue { get; }
        // Null for a preset rule.
        public Type? EnumType { get; }
        public bool IsPreset => EnumType == null;
        // An Enum, or a preset rule's id.
        public object Default { get; }
        public string TextOf(C3MatchRules rules) => IsPreset ? (string)get(rules) : names[(Enum)get(rules)];

        public object Parse(string text) => TryParse(text, out object value)
            ? value
            : throw new FormatException($"Invalid value '{text}' for match rule '{Key}'.");

        public bool TryParse(string text, out object value)
        {
            value = Default;
            if (text == null) return false;
            if (IsPreset)
            {
                if (!C3MatchRules.IsPresetId(text)) return false;
                value = text;
                return true;
            }
            if (!values.TryGetValue(text, out Enum found)) return false;
            value = found;
            return true;
        }

        // The value names, in their declared order; none for a preset rule.
        public IEnumerable<string> Names => names.Values;

        // Control ids use the original enum ids.
        public string TextFromId(int id)
        {
            foreach (var value in names)
                if (Convert.ToInt32(value.Key) == id) return value.Value;
            throw new FormatException($"Invalid id '{id}' for match rule '{Key}'.");
        }

        internal void Apply(ref C3MatchRules.Values rules, object value) => set(ref rules, value);
    }

    // Why a player may not download the match's replay and save.
    public enum C3DownloadDenial : byte { NotHost, Nobody, AfterMatch, TeamOut }

    // Who may download the match's replay and save from its server; the server and the end screens both ask.
    public static class C3MatchDownloads
    {
        // host: the match's host, a hosted room's controller or a departed
        // host back in its seat, which may whenever it may save. teamOut:
        // the player watches the whole match live, its team out or a
        // spectator, so a recording up to now shows it nothing new on the
        // map. Anytime is the host's choice for friendly games.
        public static C3DownloadDenial? Denial(C3DownloadRule rule, bool host, bool decided, bool teamOut) => rule switch
        {
            C3DownloadRule.Nobody => C3DownloadDenial.Nobody,
            _ when host || rule == C3DownloadRule.Anytime || decided && rule != C3DownloadRule.Host => null,
            C3DownloadRule.Host => C3DownloadDenial.NotHost,
            C3DownloadRule.AfterMatch => C3DownloadDenial.AfterMatch,
            _ => teamOut ? null : C3DownloadDenial.TeamOut
        };
    }

    // A start-option resource bonus added on top of the preset for one player.
    public readonly struct C3StartingGrant
    {
        public C3StartingGrant(PlayerSlotId player, C3ResourceKind kind, int amount)
        {
            if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
            Player = player;
            Kind = kind;
            Amount = amount;
        }

        public PlayerSlotId Player { get; }
        public C3ResourceKind Kind { get; }
        public int Amount { get; }

        public static IReadOnlyList<C3StartingGrant> None { get; } = Array.Empty<C3StartingGrant>();
    }

    // A research the start option gives one player completed at the start.
    public readonly struct C3StartingResearch
    {
        public C3StartingResearch(PlayerSlotId player, C3Gameplay.C3ResearchId research)
        {
            Player = player;
            Research = research;
        }

        public PlayerSlotId Player { get; }
        public C3Gameplay.C3ResearchId Research { get; }

        public static IReadOnlyList<C3StartingResearch> None { get; } = Array.Empty<C3StartingResearch>();
    }

    // A player's whole starting ledger, taken from a loaded map instead of
    // the rules' resource preset.
    public readonly struct C3StartingLedger
    {
        public C3StartingLedger(PlayerSlotId player, int food, int wood, int stone, int gold, int iron, int coal)
        {
            if (food < 0 || wood < 0 || stone < 0 || gold < 0 || iron < 0 || coal < 0)
                throw new ArgumentOutOfRangeException(nameof(food), "Starting resources cannot be negative.");
            Player = player;
            Food = food;
            Wood = wood;
            Stone = stone;
            Gold = gold;
            Iron = iron;
            Coal = coal;
        }

        public PlayerSlotId Player { get; }
        public int Food { get; }
        public int Wood { get; }
        public int Stone { get; }
        public int Gold { get; }
        public int Iron { get; }
        public int Coal { get; }

        public static IReadOnlyList<C3StartingLedger> None { get; } = Array.Empty<C3StartingLedger>();
    }
}
