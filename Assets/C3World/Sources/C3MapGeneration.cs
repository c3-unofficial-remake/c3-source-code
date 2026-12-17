// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Runtime;
using C3Scripting;

namespace C3World
{
    // Generating a map: the generator the settings name, one the rules'
    // addons registered (C3MatchPresets), runs its steps in the server
    // runtime (C3ServerScripts).
    public static class C3MapGeneration
    {
        // start: the match's start layout; without one, the parameters-only map.
        public static GeneratedMap Generate(C3GameInstallation install, C3MatchRules rules, MapParameters parameters,
            GeneratorStartLayout? start = null) => Generate(install, rules, parameters, start, null);

        // files: the generator's data where a test's differs from the installed game's.
        internal static GeneratedMap Generate(C3GameInstallation install, C3MatchRules rules, MapParameters parameters,
            GeneratorStartLayout? start, C3GeneratorFileReader? files, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (start != null && (start.Reservations.Count != (start.Seated.Count == 0 ? parameters.Players : start.Seated.Sum()) ||
                    start.Seated.Count != 0 && start.Seated.Count != parameters.Players))
                throw new ArgumentException("The start layout needs every generator player.", nameof(start));
            var (gameRoot, addons, run, generation) = Prepare(install, rules, parameters, start, cancellationToken);
            GeneratedMap map = C3ServerScripts.Generate(gameRoot, addons, run, files ?? Unreadable(install), cancellationToken, generation);
            // As asked for, so whoever asked finds the map by its settings.
            map.Parameters = parameters;
            return map;
        }

        // The start points a parameters-only generation gives its players:
        // the points the lobby places players on, without a map.
        public static IReadOnlyList<GeneratorVector2> StartPoints(C3GameInstallation install, C3MatchRules rules,
            MapParameters parameters)
        {
            var (gameRoot, addons, run, generation) = Prepare(install, rules, parameters, null);
            return C3ServerScripts.Layout(gameRoot, addons, run, Unreadable(install), generation);
        }

        // The parameters with the generator and every field it shows set, a
        // field left out to its default; without a generator, the first. A
        // generator or a field the rules' addons do not bring, or a value a
        // field does not take, is a format error (Refusal).
        public static MapParameters Complete(C3MatchPresets presets, MapParameters parameters) =>
            Complete(presets, parameters, out _);

        private static MapParameters Complete(C3MatchPresets presets, MapParameters parameters, out C3Generator generator)
        {
            if (Refusal(presets, parameters.Values) is { } refusal) throw new FormatException(refusal);
            generator = presets.GeneratorOf(parameters.Values)!;
            var values = new Dictionary<string, string>(StringComparer.Ordinal) { [C3MapSettings.Generator] = generator.Id };
            foreach (C3SettingField field in generator.Fields) values.Add(field.Id, field.Of(parameters.Values));
            return new MapParameters(parameters.Seed, parameters.Players, values);
        }

        // The argument of a refusal past a generator's own start points
        // that names the addons taking more (C3Generator.MoreStarts), by id
        // and comma-separated.
        public const string MoreStartsArgument = "more_starts";

        // Why map settings are refused, in words for a log or a setup's
        // error, or null: a generator these presets lack, Random as the
        // generator, a field the generator does not show, or a value a
        // field does not take. The lobby refuses with it
        // wherever settings come in, and the match server again.
        public static string? Refusal(C3MatchPresets presets, IReadOnlyDictionary<string, string> values)
        {
            values.TryGetValue(C3MapSettings.Generator, out string? id);
            if (id == C3SettingField.Random) return "The map generator is always picked: Random is no generator.";
            if (presets.GeneratorOf(id) is not { } generator)
                return id == null ? "The match's addons bring no map generator." : $"The match's addons bring no map generator '{id}'.";
            return generator.Refusal(values);
        }

        // The settings a generator is run with: the generator and every
        // field it shows, none of them Random. Random is drawn by the map's
        // seed (C3SettingField.Draw), so a map's settings and seed say what
        // it is: a value among those the field may draw, the base game's
        // shapes only of the terrain types the install has. The picked
        // values' limits hold (C3Generator.Limit): Random draws only a value
        // they allow, and settings past a limit are refused in words for the
        // player (GeneratorRefusal).
        public static MapParameters Resolve(C3MatchPresets presets, MapParameters parameters, int terrainTypes = int.MaxValue,
            CancellationToken cancellationToken = default) =>
            Resolve(presets, parameters, terrainTypes, cancellationToken, forGeneration: false);

        private static MapParameters Resolve(C3MatchPresets presets, MapParameters parameters, int terrainTypes,
            CancellationToken cancellationToken, bool forGeneration)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MapParameters complete = Complete(presets, parameters, out C3Generator generator);
            var values = new Dictionary<string, string>(complete.Values, StringComparer.Ordinal);
            // Past the generator's own start points nothing is drawn: the
            // refusal names the addons that take more.
            bool own = generator.Limits.Any(limit => limit.Field == C3SettingLimit.Players && !limit.Allows(parameters.Players));
            if (own) throw Seats(generator, values, parameters.Players, own);
            foreach (C3SettingField field in generator.Fields)
            {
                // A field the generator's resolve hides with these picks,
                // the ones drawn so far included, is left out.
                if (!generator.Resolve(values, parameters.Players, null, parameters.Players, cancellationToken, forGeneration).Fields.ContainsKey(field.Id))
                {
                    values.Remove(field.Id);
                    continue;
                }
                string value = values[field.Id];
                if (value == C3SettingField.Random)
                {
                    C3SettingChoice? taken = field.Draw(parameters.Seed, each =>
                        presets.Installed(generator, field, each, terrainTypes) &&
                        generator.Limit(values, field.Id, each.Value) == null &&
                        Takes(generator, values, each, parameters.Players));
                    if (taken == null) throw Limited(generator, values, field.Id, double.NaN, field.Label);
                    value = taken.Id;
                }
                else
                {
                    if (!presets.Installed(generator, field, field.Value(value)!, terrainTypes))
                        throw new FormatException($"This install makes no '{value}' of '{field.Id}'.");
                    double number = field.Number(value);
                    if (generator.Limit(values, field.Id, number) != null) throw Limited(generator, values, field.Id, number, field.Label);
                }
                values[field.Id] = value;
            }

            if (generator.Limit(values, C3SettingLimit.Players, parameters.Players) != null)
                throw Seats(generator, values, parameters.Players, own);
            return new MapParameters(parameters.Seed, parameters.Players, values);
        }

        // The refusal of a count of start points the picks do not take; own:
        // the generator's own limit keeps it out, which names the addons that
        // take more (C3Generator.MoreStarts), by id.
        private static GeneratorRefusal Seats(C3Generator generator, IReadOnlyDictionary<string, string> values, int players, bool own)
        {
            C3SettingLimit limit = generator.Limit(values, C3SettingLimit.Players, players)!;
            C3SettingChoice? limiting = own ? null : generator.Limiting(values, C3SettingLimit.Players, players);
            string label = limiting?.Label ?? generator.Label;
            if (players > limit.Maximum)
            {
                var arguments = new Dictionary<string, string> { ["shape"] = label, ["maximum"] = Text(limit.Maximum!.Value) };
                if (limiting == null && generator.MoreStarts.Count > 0)
                    arguments[MoreStartsArgument] = string.Join(",", generator.MoreStarts.Select(addon => addon.Id));
                return new GeneratorRefusal("ui.map.limit.players_maximum", arguments);
            }
            return new GeneratorRefusal("ui.map.limit.players_minimum", new Dictionary<string, string>
                { ["shape"] = label, ["minimum"] = Text(limit.Minimum!.Value) });
        }

        // Whether a value's own limits take the map's start points and the
        // other fields' picks, Random's among them taking any.
        private static bool Takes(C3Generator generator, IReadOnlyDictionary<string, string> values, C3SettingChoice value, int players)
        {
            foreach (C3SettingLimit limit in value.Limits)
            {
                if (limit.Field == C3SettingLimit.Players)
                {
                    if (!limit.Allows(players)) return false;
                    continue;
                }
                if (generator.Find(limit.Field) is { } other && values.TryGetValue(other.Id, out string? picked) &&
                    picked != C3SettingField.Random && other.Accepts(picked) && !limit.Allows(other.Number(picked)))
                    return false;
            }
            return true;
        }

        // A field past a picked value's limit, in words: the value that limits it, else the generator.
        private static GeneratorRefusal Limited(C3Generator generator, IReadOnlyDictionary<string, string> values, string field,
            double number, string label) =>
            new("ui.map.limit.field", new Dictionary<string, string>
            {
                ["shape"] = (double.IsNaN(number) ? null : generator.Limiting(values, field, number))?.Label ?? generator.Label,
                ["field"] = label
            });

        private static string Text(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // How many terrain types this install generates; every one when its
        // generator cfg is unreadable, and generating reports why.
        public static int InstalledTerrainTypes(string gameRoot)
        {
            try
            {
                return C3GeneratorFileReader.TerrainTypeCount(gameRoot);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return int.MaxValue;
            }
        }

        [C3ProcessShared("the installed terrain types of each game root")]
        private static readonly ConcurrentDictionary<string, Lazy<Task<int>>> installedTerrainTypes = new();

        internal static Task<int> InstalledTerrainTypesAsync(string gameRoot) => installedTerrainTypes.GetOrAdd(
            Path.GetFullPath(gameRoot), root => new Lazy<Task<int>>(() => Task.Run(() => InstalledTerrainTypes(root)))).Value;

        private static (string GameRoot, C3AddonSet Addons, C3GeneratorRun Run, C3ServerScripts.CatalogGeneration Generation) Prepare(
            C3GameInstallation install, C3MatchRules rules, MapParameters parameters, GeneratorStartLayout? start,
            CancellationToken cancellationToken = default)
        {
            // An addon the match needs and this end cannot load fails the map,
            // naming it, rather than leaving the base game's generator.
            C3AddonSet addons = C3MatchAddons.GeneratorSet(install, rules);
            var (presets, generation) = C3WorldCatalogLoader.PresetsWithGeneration(install, rules, cancellationToken: cancellationToken);
            string gameRoot = install.ResolveGameRoot();
            MapParameters resolved = Resolve(presets, parameters, InstalledTerrainTypes(gameRoot), cancellationToken, forGeneration: true);
            C3Generator generator = presets.GeneratorOf(resolved.Values)!;
            var numbers = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (C3SettingField field in generator.Fields)
                if (resolved.Values.TryGetValue(field.Id, out string? value)) numbers.Add(field.Id, field.Number(value));
            return (gameRoot, addons, new C3GeneratorRun(generator.Id, resolved, resolved.Values, numbers, start), generation);
        }

        private static C3GeneratorFileReader? Unreadable(C3GameInstallation install) => install.UnreadableGeneratorFile == null
            ? null
            : new C3GeneratorFileReader(install.ResolveGameRoot(), unreadable: install.UnreadableGeneratorFile);
    }
}
