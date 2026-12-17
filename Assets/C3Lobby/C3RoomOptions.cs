// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3World;

namespace C3Lobby
{
    // A value a room option may take. Name is what the map and rules records
    // carry; Label a text key ('@'-prefixed, else literal text) whose
    // %value% LabelValue fills; Unavailable, a text key, why it cannot be
    // picked now.
    public sealed class C3RoomOptionValue
    {
        public C3RoomOptionValue(string name, string label, string? labelValue = null, string? unavailable = null)
        {
            Name = name;
            Label = label;
            LabelValue = labelValue;
            Unavailable = unavailable;
        }

        public string Name { get; }
        public string Label { get; }
        public string? LabelValue { get; }
        public string? Unavailable { get; }
        public bool Available => Unavailable == null;
    }

    // A map setting or match rule the room offers: its key in the map or
    // rules record, its label key, its values and whether it can change now.
    public sealed class C3RoomOption
    {
        public C3RoomOption(string key, string label, IReadOnlyList<C3RoomOptionValue> values, bool editable)
        {
            Key = key;
            Label = label;
            Values = values;
            Editable = editable;
        }

        public string Key { get; }
        public string Label { get; }
        public IReadOnlyList<C3RoomOptionValue> Values { get; }
        public bool Editable { get; }

        public C3RoomOptionValue? Find(string name)
        {
            foreach (C3RoomOptionValue value in Values)
                if (value.Name == name) return value;
            return null;
        }

        // Whether a setting is a value available now.
        public bool Takes(string text) => Find(text) is { Available: true };
    }

    // The room's option schema: the server publishes it in the room state
    // and clients build their settings panels from it. The current values
    // stay in the room's map and rules records.
    public sealed class C3RoomOptions
    {
        // Every terrain type the presets list.
        public const int AllTerrainTypes = int.MaxValue;
        public static readonly IReadOnlyList<string> PrivacyRules = new[] { "hide-names", "hide-scores", "spectator-view" };
        // The rules only a match of several humans follows: the privacy
        // rules, spectators, pauses, speed changes and downloads. A single
        // human pauses and changes speed freely and keeps its match file.
        public static readonly IReadOnlyList<string> RoomRules = PrivacyRules
            .Concat(new[] { "spectators", "spectator-delay", "pauses", "adjustable-speed", "downloads" }).ToArray();

        public C3RoomOptions(IReadOnlyList<C3RoomOption> options,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? labels = null)
        {
            Options = options;
            Labels = labels ?? new Dictionary<string, IReadOnlyDictionary<string, string>>();
        }

        public IReadOnlyList<C3RoomOption> Options { get; }

        // The text of each label key the options use that the base game
        // does not have, by locale, as the addons that give it ship it.
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Labels { get; }

        // With the labels these addons give its keys which the base game
        // lacks: their texts layers, and the locale tables of the legacy
        // ones over the base game's at gameRoot. A player may have the addon
        // off, or not have its text loaded. An addon's text wins over a
        // Workshop mod's own in a locale both name, as C3UiText.Key gives it
        // to a player with the addon on.
        public C3RoomOptions WithLabels(C3Runtime.C3AddonSet addons, string? gameRoot = null)
        {
            return WithLabels(ReadLabels(addons, gameRoot, LabelKeys().ToArray()));
        }

        internal C3RoomOptions WithLabels(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? available)
        {
            if (available == null || available.Count == 0) return this;
            var labels = new Dictionary<string, IReadOnlyDictionary<string, string>>();
            foreach (string key in LabelKeys())
                if (available.TryGetValue(key, out var byLocale)) labels[key] = byLocale;
            return labels.Count == 0 ? this : new C3RoomOptions(Options, labels);
        }

        private IEnumerable<string> LabelKeys() =>
            Options.SelectMany(option => option.Values.Select(value => value.Label).Prepend(option.Label))
                .Where(source => source.StartsWith('@') &&
                    !source[1..].StartsWith(C3Runtime.C3GameRoot.TextPrefix, StringComparison.Ordinal))
                .Select(source => source[1..]).Distinct(StringComparer.OrdinalIgnoreCase);

        private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ReadLabels(
            C3Runtime.C3AddonSet addons, string? gameRoot, IReadOnlyCollection<string>? keys = null)
        {
            var labels = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            C3Runtime.C3AddonSet legacy = new(addons.Items);
            C3Runtime.C3AddonSet textAddons = new(addons.Where(addon => addon.Legacy == null && addon.Manifest.Texts != null));
            if (keys?.Count == 0 || (legacy.Count == 0 && textAddons.Count == 0))
                return new Dictionary<string, IReadOnlyDictionary<string, string>>();
            var builtIn = C3UI.Localization.C3UiOverlayLocalization.Table(C3Runtime.C3SettingsValues.DefaultLocale);
            if (gameRoot != null && legacy.Count != 0)
            {
                Dictionary<string, Dictionary<string, string>> shipped =
                    C3Objects.C3UnitControlLocalization.TableTexts(gameRoot, legacy, keys);
                HashSet<string> known = C3Objects.C3UnitControlLocalization
                    .TableTexts(gameRoot, C3Runtime.C3AddonSet.Empty, shipped.Keys).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in shipped)
                    if (!known.Contains(pair.Key) && !builtIn.ContainsKey(pair.Key)) labels[pair.Key] = pair.Value;
            }
            if (textAddons.Count != 0)
            {
                C3UI.Localization.C3UiOverlayLocalization texts = C3UI.Localization.C3UiOverlayLocalization.For(textAddons);
                foreach (string locale in texts.Locales)
                {
                    var table = texts.Own(locale);
                    foreach (string key in keys ?? table.Keys.ToArray())
                    {
                        if (builtIn.ContainsKey(key) || !table.TryGetValue(key, out string value)) continue;
                        if (!labels.TryGetValue(key, out var found)) labels[key] = found = new Dictionary<string, string>();
                        found[locale] = value;
                    }
                }
            }
            return labels.ToDictionary(pair => pair.Key, pair => (IReadOnlyDictionary<string, string>)pair.Value,
                StringComparer.OrdinalIgnoreCase);
        }

        // With the labels the addons its choices come from give: the rules'
        // addons and this end's generator-only ones, which a player may have
        // off or, generator-only, lack.
        public C3RoomOptions WithLabels(C3Runtime.C3GameInstallation install, C3MatchRules rules)
        {
            C3Runtime.C3AddonSet addons = LabelAddons(install, rules);
            return WithLabels(addons, addons.Items.Count == 0 ? null : install.ResolveGameRoot());
        }

        private static C3Runtime.C3AddonSet LabelAddons(C3Runtime.C3GameInstallation install, C3MatchRules rules)
        {
            C3Runtime.C3AddonRegistry registry = install.Addons;
            return new(rules.Addons.Concat(C3MatchAddons.GeneratorAddons(install)).Select(registry.Find)
                .Where(addon => addon is { Refused: null }).Select(addon => addon!));
        }

        internal static Func<Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?>> LabelReader(
            C3Runtime.C3GameInstallation install, C3MatchRules rules, CancellationToken cancellation)
        {
            C3Runtime.C3AddonSet addons = LabelAddons(install, rules);
            return addons.All(addon => addon.Legacy == null && addon.Manifest.Texts == null)
                ? () => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?>(null)
                : () => Task.Run<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?>(
                    () =>
                    {
                        try { return ReadLabels(addons, addons.Items.Count == 0 ? null : install.ResolveGameRoot()); }
                        catch (Exception failure) when (C3WorldCatalogLoader.IsPresetFailure(failure))
                        {
                            throw C3WorldCatalogLoader.PresetFailure(addons, failure);
                        }
                    }, cancellation);
        }

        public C3RoomOption? Find(string key)
        {
            foreach (C3RoomOption option in Options)
                if (option.Key == key) return option;
            return null;
        }

        // The options as the server offers them with this map and the
        // presets of its rules (C3MatchPresets): playing seats set the least
        // player count, terrainTypes how many terrain types the server
        // generates, and a continued save locks the map and the rules a
        // continued match keeps (C3MatchRules.Continued), but a map's own
        // resources (fromMap) stay a choice, and so do the environment rules
        // of a map nobody played yet (unplayed); Custom Game, one human,
        // offers none of the room's rules (RoomRules).
        public static C3RoomOptions Build(C3MatchPresets presets, C3LobbyMap map, int playing = 1, int? terrainTypes = null,
            bool continuing = false, bool room = true, bool fromMap = false, bool hasPassword = false,
            bool includeGeneratorFields = true, bool unplayed = false)
        {
            bool generated = !continuing;
            bool startSky = generated || unplayed;
            // Generator, every generator the presets bring, then the fields
            // the picked one shows with the values it offers (C3Generator):
            // the base game's shapes only of the terrain types the server
            // generates. What the picked values' limits keep a field from
            // is unavailable (C3Generator.Limit), and so is a generator or a
            // value that takes fewer players than play.
            var options = new List<C3RoomOption>();
            C3Generator? generator = includeGeneratorFields ? presets.GeneratorOf(map.Values) : null;
            int least = Math.Max(1, playing);
            bool TakesPlayers(IReadOnlyList<C3SettingLimit> limits) =>
                limits.All(limit => limit.Field != C3SettingLimit.Players || !(limit.Maximum < least));
            if (generator != null)
                options.Add(new C3RoomOption(C3MapSettings.Generator, GeneratorLabel, presets.GeneratorChoices()
                    .Select(value => new C3RoomOptionValue(value.Id, value.Label, null,
                        TakesPlayers(value.Limits) ? null : "@ui.room.option.shape_players")).ToArray(), generated));
            // The fields and values the generator's resolve gives these
            // settings (C3Generator.Resolve): the server's, sent to every
            // joiner with the options.
            C3GeneratorResolution? resolved = generator?.Resolve(map.Values, map.PlayerCount, null, C3LobbyState.MaximumPlaying);
            foreach (C3SettingField field in resolved?.Shown.Select(id => generator!.Find(id)!) ?? Array.Empty<C3SettingField>())
                options.Add(new C3RoomOption(field.Id, field.Label, field.Values
                    .Where(value => presets.Installed(generator!, field, value, terrainTypes ?? AllTerrainTypes))
                    .Select(value => new C3RoomOptionValue(value.Id, value.Label, value.LabelValue,
                        value.IsRandom ? null
                        : !TakesPlayers(value.Limits) ? "@ui.room.option.shape_players"
                        : !Allowed(generator!, map, resolved!, field, value) ? ShapeLimit : null))
                    .ToArray(), generated));
            options.AddRange(new[]
            {
                new C3RoomOption("resources", "@customgame.text.initialresources", presets.Resources.Rows.Select(resources =>
                    new C3RoomOptionValue(resources.Id, resources.Label, null,
                        resources.Kind == C3ResourcePresetKind.FromMap && !fromMap ? "@ui.room.option.needs_map" : null)).ToArray(),
                    generated || fromMap),
                // A count some picks seat; picking it moves the picks that
                // keep it out (Fit).
                PlayerCount(map, playing, generated, count => resolved == null || resolved.Counts.Contains(count)),
                new("map-preview", "@ui.spawn.map_preview", new[]
                {
                    Named(C3MapPreview.Full, "@ui.spawn.preview_full"),
                    Named(C3MapPreview.TerrainOnly, "@ui.spawn.preview_terrain"),
                    Named(C3MapPreview.Hidden, "@ui.spawn.preview_hidden")
                }, true),
                // Manual places players on the shown points, teammates may share one.
                new("start-positions", "@ui.spawn.start_positions", new[]
                {
                    Named(C3StartPositions.Random, "@ui.spawn.random"),
                    Named(C3StartPositions.AlliesNearby, "@ui.spawn.allies_nearby"),
                    Named(C3StartPositions.AlliesShare, "@ui.spawn.allies_share"),
                    Named(C3StartPositions.Manual, "@ui.spawn.manual",
                        map.Preview == C3MapPreview.Full ? null : "@ui.room.option.needs_full_preview")
                }, generated)
            });

            // The original's 'additional' combo lists these categories in this
            // order and 'additional_options' each one's values with the
            // original's ids. Teams and Adviser assistant are not offered:
            // Start positions places allies.
            options.Add(Preset(presets.StartOptions, "@randommap.settings.startingunits", generated));
            AddSelect(options, presets, "balloon");
            AddSelect(options, presets, "cannons");
            options.Add(Preset(presets.PeaceTimes, "@randommap.settings.peacetime", generated));
            options.Add(Rule("century", "@randommap.settings.century18", generated,
                Ids("@randommap.settings.century18", "default", "no", "with")));
            options.Add(Rule("capture", "@randommap.settings.capture", generated, Ids("@randommap.settings.capture",
                "default", "nopeasants", "nocenterspeasants", "onlyartillery")));
            options.Add(Rule("capture-outcome", "@ui.match.capture_outcome", generated,
                ((int)C3CaptureOutcomeRule.Default, "@ui.match.capture_outcome.default", null),
                ((int)C3CaptureOutcomeRule.NoKills, "@ui.match.capture_outcome.no_kills", null),
                ((int)C3CaptureOutcomeRule.WithKills, "@ui.match.capture_outcome.with_kills", null)));
            AddSelect(options, presets, "market-dip");
            options.Add(Preset(presets.PopulationLimits, "@randommap.settings.limit", generated));
            // The original's online adjustable speed -1 is the adjustable-speed rule.
            options.Add(Preset(presets.Speeds, "@CFG.PROFILE.GAMESPEED", generated));
            AddSelect(options, presets, "mortars");
            AddSelect(options, presets, C3ContentSelects.Fleet);
            options.Add(Rule("paid-walls", "@ui.match.paid_walls", generated,
                ((int)C3PaidWallsRule.Off, "@ui.match.paid_walls.off", null),
                ((int)C3PaidWallsRule.On, "@ui.match.paid_walls.on", null)));
            options.Add(Rule("unreachable-construction", "@ui.match.unreachable_construction", generated,
                ((int)C3UnreachableConstructionRule.Allowed, "@ui.match.unreachable_construction.allowed", null),
                ((int)C3UnreachableConstructionRule.Forbidden, "@ui.match.unreachable_construction.forbidden", null)));
            options.Add(Rule("squads-in-ships", "@ui.match.squads_in_ships", generated,
                ((int)C3SquadsInShipsRule.Off, "@ui.match.squads_in_ships.off", null),
                ((int)C3SquadsInShipsRule.On, "@ui.match.squads_in_ships.on", null)));
            options.Add(Rule("patrol", "@ui.match.patrol", generated,
                ((int)C3PatrolRule.Off, "@ui.match.patrol.off", null),
                ((int)C3PatrolRule.On, "@ui.match.patrol.on", null)));
            options.Add(Rule("resource-transfers", "@randommap.settings.sendresources", generated,
                ((int)C3ResourceTransferRule.Disabled, "@randommap.settings.sendresources.disabled", null),
                ((int)C3ResourceTransferRule.Allies, "@randommap.settings.sendresources.allies", null),
                ((int)C3ResourceTransferRule.Everyone, "@randommap.settings.sendresources.everyone", null)));
            options.Add(Rule("shortages", "@ui.match.shortages", generated,
                ((int)C3ShortagesRule.Mild, "@ui.match.shortages.mild", null),
                ((int)C3ShortagesRule.Normal, "@ui.match.shortages.normal", null),
                ((int)C3ShortagesRule.Harsh, "@ui.match.shortages.harsh", null)));
            options.Add(Rule("cheats", "@ui.cheats.title", generated,
                ((int)C3CheatsRule.Off, "@ui.cheats.off", null), ((int)C3CheatsRule.On, "@ui.cheats.on", null)));
            options.Add(Rule("helpers", "@ui.match.helpers", generated,
                ((int)C3HelpersRule.Allowed, "@ui.match.helpers.allowed", null),
                ((int)C3HelpersRule.Off, "@ui.match.helpers.off", null)));
            if (room)
            {
                options.Add(Rule("pauses", "@ui.match.pauses", generated,
                    ((int)C3PauseRule.Competitive, "@ui.match.pauses.competitive", null),
                    ((int)C3PauseRule.Unlimited, "@ui.match.pauses.unlimited", null),
                    ((int)C3PauseRule.Off, "@ui.match.pauses.off", null)));
                options.Add(Rule("adjustable-speed", "@ui.match.adjustable_speed", generated,
                    ((int)C3AdjustableSpeedRule.Off, "@ui.match.adjustable_speed.off", null),
                    ((int)C3AdjustableSpeedRule.On, "@ui.match.adjustable_speed.on", null)));
            }
            options.Add(Rule("start-paused", "@ui.match.start_paused", generated,
                ((int)C3StartPausedRule.Off, "@ui.match.start_paused.off", null),
                ((int)C3StartPausedRule.On, "@ui.match.start_paused.on", null)));
            options.Add(Rule("victory", "@ui.match.victory_condition", generated,
                ((int)C3VictoryRule.Elimination, "@ui.match.victory_condition.elimination", null),
                ((int)C3VictoryRule.Territory, "@ui.match.victory_condition.territory", null),
                ((int)C3VictoryRule.Score, "@ui.match.victory_condition.score", null)));
            options.Add(Preset(presets.TimeLimits, "@ui.match.time_limit", generated));
            options.Add(Rule("defeat", "@ui.match.defeat_condition", generated,
                ((int)C3DefeatRule.Buildings, "@ui.match.defeat_condition.buildings", null),
                ((int)C3DefeatRule.Units, "@ui.match.defeat_condition.units", null)));
            if (room)
            {
                options.Add(Rule("downloads", "@ui.match.downloads", generated,
                    ((int)C3DownloadRule.Host, "@ui.match.downloads.host", null),
                    ((int)C3DownloadRule.AfterMatch, "@ui.match.downloads.after_match", null),
                    ((int)C3DownloadRule.TeamOut, "@ui.match.downloads.team_out", null),
                    ((int)C3DownloadRule.Anytime, "@ui.match.downloads.anytime", null),
                    ((int)C3DownloadRule.Nobody, "@ui.match.downloads.nobody", null)));
                foreach (string key in PrivacyRules)
                    options.Add(Rule(key, "@ui.match." + key.Replace('-', '_'), generated,
                        ((int)C3PrivacyRule.Off, "@ui.cheats.off", null), ((int)C3PrivacyRule.On, "@ui.cheats.on", null)));
                options.Add(new C3RoomOption("spectators", "@ui.match.spectators", new[]
                {
                    new C3RoomOptionValue("off", "@ui.match.spectators.off"),
                    new C3RoomOptionValue("ask-host", "@ui.match.spectators.ask_host"),
                    new C3RoomOptionValue("password", "@ui.match.spectators.password", null,
                        hasPassword ? null : "@ui.room.option.needs_password"),
                    new C3RoomOptionValue("open", "@ui.match.spectators.open")
                }, true));
                options.Add(Rule("spectator-delay", "@ui.match.spectator_delay", generated,
                    ((int)C3SpectatorDelayRule.NoDelay, "@ui.match.spectator_delay.none", null),
                    ((int)C3SpectatorDelayRule.Minutes2, "@ui.match.spectator_delay.2_min", null),
                    ((int)C3SpectatorDelayRule.Minutes5, "@ui.match.spectator_delay.5_min", null)));
            }
            // A generated map has no sky of its own: no As the map there
            // (C3MatchRules.OnGeneratedMap).
            (int, string, string?)[] SkyValues(int asMap, params (int, string, string?)[] values) =>
                generated ? values : values.Prepend((asMap, "@ui.match.as_map", null)).ToArray();
            options.Add(Rule("time-of-day", "@ui.match.time_of_day", startSky, SkyValues((int)C3TimeOfDayRule.AsMap,
                ((int)C3TimeOfDayRule.Dawn, "@ui.match.time_of_day.dawn", null),
                ((int)C3TimeOfDayRule.Day, "@ui.match.time_of_day.day", null),
                ((int)C3TimeOfDayRule.Dusk, "@ui.match.time_of_day.dusk", null),
                ((int)C3TimeOfDayRule.Night, "@ui.match.time_of_day.night", null))));
            options.Add(Rule("day-cycle", "@ui.match.day_cycle", startSky, SkyValues((int)C3DayCycleRule.AsMap,
                ((int)C3DayCycleRule.Off, "@ui.cheats.off", null),
                ((int)C3DayCycleRule.Slow, "@ui.match.day_cycle.slow", null),
                ((int)C3DayCycleRule.Normal, "@ui.match.day_cycle.normal", null),
                ((int)C3DayCycleRule.Fast, "@ui.match.day_cycle.fast", null))));
            options.Add(Rule("weather", "@ui.match.weather", startSky, SkyValues((int)C3WeatherRule.AsMap,
                ((int)C3WeatherRule.Off, "@ui.cheats.off", null),
                ((int)C3WeatherRule.On, "@ui.cheats.on", null))));
            options.Add(Rule("weather-strength", "@ui.match.weather_strength", startSky,
                ((int)C3WeatherStrengthRule.Light, "@ui.match.weather_strength.light", null),
                ((int)C3WeatherStrengthRule.Moderate, "@ui.match.weather_strength.moderate", null),
                ((int)C3WeatherStrengthRule.Heavy, "@ui.match.weather_strength.heavy", null)));
            return new C3RoomOptions(options);
        }

        // Whether an option counts under the others' values: Weather
        // strength only under Weather On.
        public static bool Counts(string key, IReadOnlyDictionary<string, string> values) =>
            key != "weather-strength" || !values.TryGetValue("weather", out string? weather) ||
            weather == C3MatchRules.FindRule("weather").TextFromId((int)C3WeatherRule.On);

        // Whether an option is a field of the map's generator: a map
        // setting that is none of the room's own.
        public static bool GeneratorField(string key) => C3LobbyMap.ContainsKey(key) &&
            key is not ("resources" or "start-points" or "map-preview" or "start-positions" or "lock-countries" or
                "lock-teams" or "nation-pool" or "nation-pool-nations");

        // The map with the generator and every field it shows set: a
        // generator the presets lack is the first, a value a field does not
        // take is its default, and a key the generator lacks is dropped. A
        // value the picked values' limits keep its field from, a named
        // player count among them, moves to the nearest they allow. Without
        // gameplay data, the map as it is.
        // previous: the settings before the player's change, which the
        // generator's resolve is told of (C3Generator.Resolve).
        public static C3LobbyMap Fit(C3MatchPresets presets, C3LobbyMap map, C3LobbyMap? previous = null)
        {
            if ((presets.GeneratorOf(map.Values) ?? presets.GeneratorOf((string?)null)) is not { } generator) return map;
            var values = new Dictionary<string, string>(StringComparer.Ordinal) { [C3MapSettings.Generator] = generator.Id };
            foreach (C3SettingField field in generator.Fields)
            {
                string value = field.Of(map.Values);
                values.Add(field.Id, field.Accepts(value) ? value : field.Default);
            }
            string? changed = previous is not { } before ? null
                : before.PlayerCount != map.PlayerCount ? "start-points"
                : generator.Fields.Select(field => field.Id).FirstOrDefault(id =>
                    !before.Values.TryGetValue(id, out string? was) || was != values[id]);
            bool named = map.PlayerCount > 0 && map.FixedPlayerCount == 0;
            C3GeneratorResolution resolved = generator.Resolve(values, named ? map.PlayerCount : 0, changed, C3LobbyState.MaximumPlaying);
            var fitted = new Dictionary<string, string>(resolved.Settings, StringComparer.Ordinal) { [C3MapSettings.Generator] = generator.Id };
            map = map.WithValues(fitted);
            return named ? map.WithPlayerCount(resolved.Players) : map;
        }

        // Whether the resolve allows a value: a choice's by its list, an
        // integer's by the limits.
        private static bool Allowed(C3Generator generator, C3LobbyMap map, C3GeneratorResolution resolved, C3SettingField field,
            C3SettingChoice value) => field.Kind == C3SettingKind.Choice
            ? resolved.Fields[field.Id].Contains(value.Id)
            : generator.Limit(map.Values, field.Id, value.Value) == null;

        public const string GeneratorLabel = "@ui.map.generator";
        private const string ShapeLimit = "@ui.room.option.shape_limit";

        // Why these settings cannot replace the current ones: an option that
        // changes while it cannot, or to a value it does not offer.
        public C3LobbyRequestRejectReason? Check(IReadOnlyDictionary<string, string> current,
            IReadOnlyDictionary<string, string> next)
        {
            foreach (C3RoomOption option in Options)
            {
                if (!next.TryGetValue(option.Key, out string value) ||
                    current.TryGetValue(option.Key, out string old) && old == value) continue;
                if (!option.Editable || !option.Takes(value))
                    return C3LobbyRequestRejectReason.OptionUnavailable;
            }

            return null;
        }

        // How many terrain types this install generates; every one when its
        // generator cfg is unreadable, and generating reports why.
        public static int InstalledTerrainTypes(string gameRoot) => C3MapGeneration.InstalledTerrainTypes(gameRoot);

        // allowed: whether the map's shape takes a count of start points.
        private static C3RoomOption PlayerCount(C3LobbyMap map, int playing, bool generated, Func<int, bool> allowed)
        {
            string current = map.PlayerCount.ToString(CultureInfo.InvariantCulture);
            // An authored layout's count comes with the map.
            if (map.FixedPlayerCount > 0)
                return new C3RoomOption("start-points", "@ui.spawn.start_points", new[]
                    { new C3RoomOptionValue(current, map.FixedPlayerCount.ToString(CultureInfo.InvariantCulture)) }, false);
            var values = new List<C3RoomOptionValue>
                { new("0", "@ui.spawn.auto", null, allowed(Math.Max(1, playing)) ? null : ShapeLimit) };
            for (int count = Math.Max(1, playing); count <= C3LobbyState.MaximumPlaying; count++)
            {
                string text = count.ToString(CultureInfo.InvariantCulture);
                values.Add(new C3RoomOptionValue(text, text, null, allowed(count) ? null : ShapeLimit));
            }
            return new C3RoomOption("start-points", "@ui.spawn.start_points", values, generated);
        }

        private static C3RoomOptionValue[] Values(IEnumerable<C3MatchPreset> rows) =>
            rows.Select(row => new C3RoomOptionValue(row.Id, row.Label, row.LabelValue)).ToArray();

        // A preset rule's rows, named by their ids.
        private static C3RoomOption Preset<T>(C3PresetList<T> rows, string label, bool generated) where T : C3MatchPreset =>
            new(rows.Key, label, Values(rows.Rows), generated || C3MatchRules.FindRule(rows.Key).ChangesOnContinue);

        private static C3RoomOptionValue Named(Enum value, string label, string? unavailable = null) =>
            new(C3MatchArgument.EnumName(value), label, null, unavailable);

        private static (int, string, string?)[] Ids(string key, params string[] names)
        {
            var values = new (int, string, string?)[names.Length];
            for (int index = 0; index < names.Length; index++) values[index] = (index, key + "." + names[index], null);
            return values;
        }

        // A select whose values may be bans (C3ContentSelects), as the
        // gameplay data lists it; none without data. It changes when a match
        // continues, as the content rules do.
        private static void AddSelect(List<C3RoomOption> options, C3MatchPresets presets, string key)
        {
            if (presets.Selects.FirstOrDefault(select => select.Key == key) is not { } select) return;
            options.Add(new C3RoomOption(key, select.Label, select.Values
                .Select(value => new C3RoomOptionValue(value.Id, value.Label)).ToArray(), true));
        }

        // A rule's values by the original's id, named as the rules record names them.
        private static C3RoomOption Rule(string key, string label, bool generated,
            params (int Id, string Label, string? Amount)[] values)
        {
            C3MatchRule rule = C3MatchRules.FindRule(key);
            return new C3RoomOption(key, label, Array.ConvertAll(values,
                value => new C3RoomOptionValue(rule.TextFromId(value.Id), value.Label, value.Amount)),
                generated || rule.ChangesOnContinue);
        }
    }
}
