// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace C3World
{
    // What a starting-resources row gives: a fixed amount of each resource,
    // one of the fixed amounts drawn when the match starts, or each
    // player's ledger as the map saved it, and none without one.
    public enum C3ResourcePresetKind : byte { Amount, Random, FromMap }

    // A value a preset rule or a generator's setting may take: the id
    // the rules or the map settings carry, and its label, a text key
    // ('@'-prefixed, else literal text) whose %value% LabelValue fills.
    public class C3MatchPreset
    {
        public C3MatchPreset(string id, string label, string? labelValue = null)
        {
            Id = id;
            Label = label;
            LabelValue = labelValue;
        }

        public string Id { get; }
        public string Label { get; }
        public string? LabelValue { get; }
    }

    // A start option: the generator's start-point peasants, or what the
    // gameplay data's starts give and place for it.
    public sealed class C3StartPreset : C3MatchPreset
    {
        public C3StartPreset(string id, string label, bool peasants) : base(id, label) => Peasants = peasants;

        public bool Peasants { get; }
    }

    public sealed class C3ResourcePreset : C3MatchPreset
    {
        public C3ResourcePreset(string id, string label, C3ResourcePresetKind kind, int amount) : base(id, label)
        {
            Kind = kind;
            Amount = amount;
        }

        public C3ResourcePresetKind Kind { get; }
        // Of every resource, for Amount.
        public int Amount { get; }
    }

    // A peace time or a time limit; zero minutes is none.
    public sealed class C3DurationPreset : C3MatchPreset
    {
        public C3DurationPreset(string id, string label, int minutes) : base(id, label) => Minutes = minutes;

        public int Minutes { get; }
    }

    // A cap on each player's housing, zero for housing alone, and whether
    // housing stops limiting at all.
    public sealed class C3PopulationPreset : C3MatchPreset
    {
        public C3PopulationPreset(string id, string label, string? labelValue, int units, bool noHousing)
            : base(id, label, labelValue)
        {
            Units = units;
            NoHousing = noHousing;
        }

        public int Units { get; }
        public bool NoHousing { get; }
    }

    // The speed factor a match starts at (C3MatchSpeeds).
    public sealed class C3SpeedPreset : C3MatchPreset
    {
        public C3SpeedPreset(string id, string label, float speed, bool isDefault = false) : base(id, label)
        {
            Speed = speed;
            IsDefault = isDefault;
        }

        public float Speed { get; }
        // The row the presets start a match at when no speed is named.
        public bool IsDefault { get; }
    }

    // The rows of one preset rule or map setting, in the order they are
    // offered; an empty id is the default row.
    public sealed class C3PresetList<T> where T : C3MatchPreset
    {
        public C3PresetList(string key, IReadOnlyList<T> rows, int defaultIndex)
        {
            Key = key;
            Rows = rows;
            this.defaultIndex = defaultIndex;
        }

        private readonly int defaultIndex;

        // The rule's or setting's key.
        public string Key { get; }
        public IReadOnlyList<T> Rows { get; }
        public int Count => Rows.Count;

        public T Default => defaultIndex >= 0 && defaultIndex < Rows.Count
            ? Rows[defaultIndex]
            : throw new FormatException($"The gameplay data has no default '{Key}'.");

        public T? Find(string id)
        {
            if (id.Length == 0) return defaultIndex >= 0 && defaultIndex < Rows.Count ? Rows[defaultIndex] : null;
            foreach (T row in Rows)
                if (row.Id == id) return row;
            return null;
        }

        public T this[string id] => Find(id) ?? throw new FormatException($"The gameplay data has no '{Key}' '{id}'.");

        public int IndexOf(string id) => Find(id) is { } row ? IndexOf(row) : -1;

        private int IndexOf(T row)
        {
            for (int index = 0; index < Rows.Count; index++)
                if (ReferenceEquals(Rows[index], row)) return index;
            return -1;
        }
    }

    public enum C3SettingKind : byte { Choice, Integer, Toggle }

    // The numbers a field may take while a value is picked, by its
    // generator or the value itself: a field of that generator's, by its
    // values' numbers, or the map's start points (Players).
    public sealed class C3SettingLimit
    {
        public const string Players = "start-points";

        public C3SettingLimit(string field, int? minimum, int? maximum)
        {
            Field = field;
            Minimum = minimum;
            Maximum = maximum;
        }

        public string Field { get; }
        public int? Minimum { get; }
        public int? Maximum { get; }

        public bool Allows(double number) => !(number < Minimum) && !(number > Maximum);
    }

    // A value a generator's field may take; Value is its number (a size's
    // cells). Drawn: the field's Random may draw it. Limits: what other
    // fields may take while it is picked (C3Generator.Limit).
    public sealed class C3SettingChoice : C3MatchPreset
    {
        public C3SettingChoice(string id, string label, string? labelValue, double value, bool drawn,
            IReadOnlyList<C3SettingLimit>? limits = null) : base(id, label, labelValue)
        {
            Value = value;
            Drawn = drawn;
            Limits = limits ?? Array.Empty<C3SettingLimit>();
        }

        public double Value { get; }
        public bool Drawn { get; }
        public IReadOnlyList<C3SettingLimit> Limits { get; }
        // The game's own Random, which no step reads: a map that takes it
        // is generated with a value drawn for it.
        public bool IsRandom => Id == C3SettingField.Random;
    }

    // One field of a generator's settings: its key in the map settings, its
    // label and the values it takes. A choice lists them; an integer runs
    // from Minimum to Maximum by Step; a toggle is 0 or 1. A field that
    // allows it takes Random too, the game's own value, first in its list.
    public sealed class C3SettingField
    {
        public const string Off = "0", On = "1";
        // The value of a field left to the draw, and its label.
        public const string Random = "random", RandomLabel = "@text.random";

        public static C3SettingChoice RandomChoice { get; } = new(Random, RandomLabel, null, double.NaN, drawn: false);

        public C3SettingField(string id, string label, C3SettingKind kind, IReadOnlyList<C3SettingChoice> values, string defaultValue)
        {
            Id = id;
            Label = label;
            Kind = kind;
            Values = values;
            Default = defaultValue;
        }

        public string Id { get; }
        public string Label { get; }
        public C3SettingKind Kind { get; }
        // Every value the field takes, in the order it is offered.
        public IReadOnlyList<C3SettingChoice> Values { get; }
        public string Default { get; }

        public C3SettingChoice? Value(string id)
        {
            foreach (C3SettingChoice value in Values)
                if (value.Id == id) return value;
            return null;
        }

        // Whether the field takes a setting: one of its values, Random only
        // where the field allows it.
        public bool Accepts(string text) => Value(text) != null;

        // A setting's number: its value's.
        public double Number(string text) =>
            (Value(text) ?? throw new FormatException($"Invalid value for map setting '{Id}'.")).Value;

        // The field's value in a map's settings: its default where they leave it out.
        public string Of(IReadOnlyDictionary<string, string> values) => values.TryGetValue(Id, out string value) ? value : Default;

        // The value Random is for a map of this seed: one of the values it
        // may draw and the picked values allow, the same wherever it is
        // drawn; null where they allow none of them.
        public C3SettingChoice? Draw(ulong seed, Func<C3SettingChoice, bool> allowed)
        {
            var drawn = new List<C3SettingChoice>();
            foreach (C3SettingChoice value in Values)
                if (value.Drawn && allowed(value)) drawn.Add(value);
            return drawn.Count == 0 ? null : drawn[Draw(seed, Id, drawn.Count)];
        }

        // One of count by a seed and a field's id: each field of a map draws its own.
        public static int Draw(ulong seed, string field, int count)
        {
            ulong hash = seed ^ 14695981039346656037UL;
            foreach (char letter in field) hash = (hash ^ letter) * 1099511628211UL;
            hash ^= hash >> 33;
            hash *= 0xff51afd7ed558ccdUL;
            hash ^= hash >> 33;
            return (int)(hash % (ulong)count);
        }
    }

    // What a generator's resolve makes of map settings: each shown field's
    // pick, the start points (0 for Auto), the shown fields in order with
    // the values each allows by id, and the counts of start points some
    // picks seat.
    public sealed class C3GeneratorResolution
    {
        public C3GeneratorResolution(IReadOnlyDictionary<string, string> settings, int players,
            IReadOnlyList<(string Id, IReadOnlyCollection<string> Values)> shown, IReadOnlyCollection<int> counts)
        {
            Settings = settings;
            Players = players;
            Shown = shown.Select(field => field.Id).ToArray();
            Fields = shown.ToDictionary(field => field.Id, field => field.Values);
            Counts = counts;
        }

        public IReadOnlyDictionary<string, string> Settings { get; }
        public int Players { get; }
        public IReadOnlyList<string> Shown { get; }
        public IReadOnlyDictionary<string, IReadOnlyCollection<string>> Fields { get; }
        public IReadOnlyCollection<int> Counts { get; }
    }

    // An addon a generator recommends (C3Generator.MoreStarts): its id and
    // the name it goes by where it is not installed.
    public sealed class C3GeneratorAddon
    {
        public C3GeneratorAddon(string id, string name)
        {
            Id = id;
            Name = name;
        }

        public string Id { get; }
        public string Name { get; }
    }

    // A map generator as the addons' entries compose it:
    // its id, which the server runtime runs it by and the map settings name
    // it by (Key), its label, the fields it shows with the values it
    // offers, and the limits that hold whatever is picked.
    public sealed class C3Generator
    {
        public C3Generator(string id, string label, IReadOnlyList<C3SettingField> fields, IReadOnlyList<C3SettingLimit>? limits = null,
            IReadOnlyList<C3GeneratorAddon>? moreStarts = null)
        {
            Id = id;
            Label = label;
            Fields = fields;
            Limits = limits ?? Array.Empty<C3SettingLimit>();
            MoreStarts = moreStarts ?? Array.Empty<C3GeneratorAddon>();
        }

        // The map settings' key for the generator.
        public const string Key = "generator";

        public string Id { get; }
        public string Label { get; }
        public IReadOnlyList<C3SettingField> Fields { get; }
        // The limits that hold whatever is picked.
        public IReadOnlyList<C3SettingLimit> Limits { get; }
        // The addons that would let it take more start points than its
        // own limit does, which a setup past that limit recommends.
        public IReadOnlyList<C3GeneratorAddon> MoreStarts { get; }

        public C3SettingField? Find(string key)
        {
            foreach (C3SettingField field in Fields)
                if (field.Id == key) return field;
            return null;
        }

        // The limit that keeps a field from a number while these values are
        // picked, the generator's or a picked value's own; null where the
        // field may take it. Random is no value and limits nothing.
        public C3SettingLimit? Limit(IReadOnlyDictionary<string, string> values, string field, double number)
        {
            foreach (C3SettingLimit limit in Limits)
                if (limit.Field == field && !limit.Allows(number)) return limit;
            foreach (C3SettingField each in Fields)
            {
                if (each.Id == field) continue;
                foreach (C3SettingLimit limit in each.Value(each.Of(values))?.Limits ?? Array.Empty<C3SettingLimit>())
                    if (limit.Field == field && !limit.Allows(number)) return limit;
            }
            return null;
        }

        // The picked value whose limit keeps a field from a number, for the
        // words that say why; null where the generator's own limit does.
        public C3SettingChoice? Limiting(IReadOnlyDictionary<string, string> values, string field, double number)
        {
            foreach (C3SettingField each in Fields)
            {
                if (each.Id == field) continue;
                if (each.Value(each.Of(values)) is not { } picked) continue;
                foreach (C3SettingLimit limit in picked.Limits)
                    if (limit.Field == field && !limit.Allows(number)) return picked;
            }
            return null;
        }

        // What the generator's resolve makes of
        // map settings: changed, the setting the player just changed; most,
        // the most start points a map may have. The server's runtime runs it
        // where the presets came from one, else the settings stay as they are.
        public C3GeneratorResolution Resolve(IReadOnlyDictionary<string, string> values, int players, string? changed, int most,
            CancellationToken cancellationToken = default)
            => Resolve(values, players, changed, most, cancellationToken, forGeneration: false);

        internal C3GeneratorResolution Resolve(IReadOnlyDictionary<string, string> values, int players, string? changed, int most,
            CancellationToken cancellationToken, bool forGeneration)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (forGeneration ? GenerationResolver ?? Resolver : Resolver)?.Invoke(values, players, changed, most, cancellationToken)
                ?? Unresolved(values, players, most);
        }

        internal Func<IReadOnlyDictionary<string, string>, int, string?, int, CancellationToken, C3GeneratorResolution>? Resolver { get; set; }
        internal Func<IReadOnlyDictionary<string, string>, int, string?, int, CancellationToken, C3GeneratorResolution>? GenerationResolver { get; set; }

        // Every field shown with every value its limits allow.
        private C3GeneratorResolution Unresolved(IReadOnlyDictionary<string, string> values, int players, int most)
        {
            var settings = new Dictionary<string, string>(StringComparer.Ordinal);
            var fields = new List<(string, IReadOnlyCollection<string>)>();
            foreach (C3SettingField field in Fields)
            {
                settings[field.Id] = field.Of(values);
                fields.Add((field.Id, field.Values.Where(value => !value.IsRandom && Limit(values, field.Id, value.Value) == null)
                    .Select(value => value.Id).ToArray()));
            }
            return new C3GeneratorResolution(settings, players, fields,
                Enumerable.Range(1, most).Where(count => Limit(values, C3SettingLimit.Players, count) == null).ToArray());
        }

        // Why these values are not this generator's settings, or null: a
        // field it does not show, or a value a field does not take.
        public string? Refusal(IReadOnlyDictionary<string, string> values)
        {
            foreach ((string key, string value) in values)
            {
                if (key == Key) continue;
                if (Find(key) is not { } field) return $"The map generator '{Id}' has no setting '{key}'.";
                if (!field.Accepts(value)) return $"The map setting '{key}' has no value '{value}'.";
            }
            return null;
        }
    }

    // Count peasants in rows of three, Spacing apart, each nudged by up to
    // half of Jitter either way.
    public readonly struct C3StartPeasants
    {
        public C3StartPeasants(int count, float spacing, float jitter)
        {
            Count = count;
            Spacing = spacing;
            Jitter = jitter;
        }

        public readonly int Count;
        public readonly float Spacing;
        public readonly float Jitter;
    }

    // The values the preset match rules may take, as the gameplay data
    // defines them (C3GameplayData.Presets), and the map generators with
    // their settings, as the addons' entries register them.
    public sealed class C3MatchPresets
    {
        public C3MatchPresets(C3PresetList<C3StartPreset> startOptions, C3PresetList<C3ResourcePreset> resources,
            C3PresetList<C3DurationPreset> peaceTimes, C3PresetList<C3DurationPreset> timeLimits,
            C3PresetList<C3PopulationPreset> populationLimits, C3PresetList<C3SpeedPreset> speeds,
            IReadOnlyList<C3Generator> generators, IReadOnlyList<C3MatchContentPreset>? content = null,
            IReadOnlyList<C3ContentSelect>? selects = null, C3StartPeasants startPeasants = default)
        {
            StartPeasants = startPeasants;
            Content = content ?? Array.Empty<C3MatchContentPreset>();
            Selects = selects ?? Array.Empty<C3ContentSelect>();
            StartOptions = startOptions;
            Resources = resources;
            PeaceTimes = peaceTimes;
            TimeLimits = timeLimits;
            PopulationLimits = populationLimits;
            Speeds = speeds;
            Generators = generators;
        }

        public C3PresetList<C3StartPreset> StartOptions { get; }
        public C3PresetList<C3ResourcePreset> Resources { get; }
        public C3PresetList<C3DurationPreset> PeaceTimes { get; }
        public C3PresetList<C3DurationPreset> TimeLimits { get; }
        public C3PresetList<C3PopulationPreset> PopulationLimits { get; }
        public C3PresetList<C3SpeedPreset> Speeds { get; }
        // The map generators the match's addons bring, Classic first.
        public IReadOnlyList<C3Generator> Generators { get; }
        // The one-click sets of bans the data's objects and research make.
        public IReadOnlyList<C3MatchContentPreset> Content { get; }
        // The rule selects whose values may be bans, in the order they claim
        // bans (C3ContentSelects).
        public IReadOnlyList<C3ContentSelect> Selects { get; }
        // Where the peasants a start point gets stand, the generator's and
        // the starting set's alike.
        public C3StartPeasants StartPeasants { get; }

        // No rows: what a process offers while it has no gameplay data.
        public static C3MatchPresets None { get; } = new(Empty<C3StartPreset>("starting-units"),
            Empty<C3ResourcePreset>("resources"), Empty<C3DurationPreset>("peace-time"),
            Empty<C3DurationPreset>("time-limit"), Empty<C3PopulationPreset>("limit"), Empty<C3SpeedPreset>("game-speed"),
            Array.Empty<C3Generator>());

        private static C3PresetList<T> Empty<T>(string key) where T : C3MatchPreset => new(key, Array.Empty<T>(), -1);

        // The game's field of the landmass's shape, whose base game values
        // an install makes only as far as it has their terrain types.
        public const string ShapeField = "shape";

        // The generator of an id; without one, the first.
        public C3Generator? GeneratorOf(string? id)
        {
            foreach (C3Generator generator in Generators)
                if (id == null || generator.Id == id) return generator;
            return null;
        }

        // The generator these map settings name.
        public C3Generator? GeneratorOf(IReadOnlyDictionary<string, string> values) =>
            GeneratorOf(values.TryGetValue(C3Generator.Key, out string id) ? id : null);

        // What Generator lists: every generator, Classic first, each
        // with the limits that hold whatever it picks.
        public IReadOnlyList<C3SettingChoice> GeneratorChoices()
        {
            var choices = new List<C3SettingChoice>();
            for (int index = 0; index < Generators.Count; index++)
                choices.Add(new C3SettingChoice(Generators[index].Id, Generators[index].Label, null, index, drawn: false,
                    Generators[index].Limits));
            return choices;
        }

        // Whether this install makes a generator's value: the base game's
        // shapes only of the terrain types it has. An addon's shape, named
        // by its addon's id first, brings its own masks.
        public bool Installed(C3Generator generator, C3SettingField field, C3SettingChoice value, int terrainTypes) =>
            Generators.Count == 0 || !ReferenceEquals(generator, Generators[0]) || field.Id != ShapeField || value.IsRandom ||
            value.Id.Contains('/') || value.Value < terrainTypes;

        // A field's label for a value of these map settings, for lists
        // that name a room's or a save's map; empty where the settings'
        // generator has no such field or value.
        public string Label(IReadOnlyDictionary<string, string> values, string field)
        {
            C3SettingField? found = GeneratorOf(values)?.Find(field);
            return found?.Value(found.Of(values))?.Label ?? string.Empty;
        }

        // The first row that takes a map's own resources.
        public C3ResourcePreset FromMap
        {
            get
            {
                foreach (C3ResourcePreset row in Resources.Rows)
                    if (row.Kind == C3ResourcePresetKind.FromMap) return row;
                throw new FormatException("The gameplay data has no starting resources from the map.");
            }
        }

        // The fixed amount with the most resources.
        public C3ResourcePreset Most
        {
            get
            {
                C3ResourcePreset? most = null;
                foreach (C3ResourcePreset row in Resources.Rows)
                    if (row.Kind == C3ResourcePresetKind.Amount && (most == null || row.Amount > most.Amount)) most = row;
                return most ?? throw new FormatException("The gameplay data has no fixed starting resources.");
            }
        }

        // Whether the preset rule of this key has a row of this id.
        public bool Has(string key, string id) => key switch
        {
            _ when key == StartOptions.Key => StartOptions.Find(id) != null,
            _ when key == Resources.Key => Resources.Find(id) != null,
            _ when key == PeaceTimes.Key => PeaceTimes.Find(id) != null,
            _ when key == TimeLimits.Key => TimeLimits.Find(id) != null,
            _ when key == PopulationLimits.Key => PopulationLimits.Find(id) != null,
            _ when key == Speeds.Key => Speeds.Find(id) != null,
            _ => false
        };

        public bool IsFromMap(C3MatchRules rules) => Resources.Find(rules.Resources)?.Kind == C3ResourcePresetKind.FromMap;

        // The rules with every preset they leave to the default named.
        public C3MatchRules Complete(C3MatchRules rules) => rules.WithPresets(
            Named(Resources, rules.Resources), Named(PeaceTimes, rules.PeaceTime), Named(StartOptions, rules.StartingUnits),
            Named(PopulationLimits, rules.Limit), Named(Speeds, rules.GameSpeed), Named(TimeLimits, rules.TimeLimit));

        private static string Named<T>(C3PresetList<T> list, string id) where T : C3MatchPreset =>
            id.Length == 0 && list.Find(id) is { } row ? row.Id : id;

        // The rules a match starts with: under Random resources, one of the
        // fixed amounts drawn for every player.
        public C3MatchRules Drawn(C3MatchRules rules, Random random)
        {
            if (Resources[rules.Resources].Kind != C3ResourcePresetKind.Random) return rules;
            var amounts = new List<C3ResourcePreset>();
            foreach (C3ResourcePreset row in Resources.Rows)
                if (row.Kind == C3ResourcePresetKind.Amount) amounts.Add(row);
            if (amounts.Count == 0) throw new FormatException("The gameplay data has no starting resources to draw.");
            return rules.WithResources(amounts[random.Next(amounts.Count)].Id);
        }

        // Each resource a player starts with; zero for a map's own.
        public int ResourceAmount(C3MatchRules rules)
        {
            C3ResourcePreset row = Resources[rules.Resources];
            return row.Kind switch
            {
                C3ResourcePresetKind.Amount => row.Amount,
                C3ResourcePresetKind.FromMap => 0,
                _ => throw new InvalidOperationException("Random resources are drawn at the start.")
            };
        }

        // The original converts minutes to seconds and ends peace once game time
        // exceeds them; the authority counts simulation ticks.
        public ulong PeaceEndTick(C3MatchRules rules, ushort simulationTicksPerSecond) =>
            (ulong)PeaceTimes[rules.PeaceTime].Minutes * 60UL * simulationTicksPerSecond;

        // The tick the best team wins at; zero under Elimination, which has
        // no time limit.
        public ulong TimeLimitEndTick(C3MatchRules rules, ushort simulationTicksPerSecond) =>
            rules.Victory == C3VictoryRule.Elimination
                ? 0UL
                : (ulong)TimeLimits[rules.TimeLimit].Minutes * 60UL * simulationTicksPerSecond;

        // The speed preset closest to a speed, for the speed keys and Settings.
        public int NearestSpeed(float speed)
        {
            int nearest = -1;
            for (int index = 0; index < Speeds.Count; index++)
                if (nearest < 0 || Math.Abs(Speeds.Rows[index].Speed - speed) < Math.Abs(Speeds.Rows[nearest].Speed - speed))
                    nearest = index;
            return nearest;
        }
    }
}
