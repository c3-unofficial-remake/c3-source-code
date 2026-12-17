// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Runtime;
using C3MapGenerator;

namespace C3World
{
    // A nation by its id in the gameplay data (C3NationDefinition.Id): the
    // nations a match may be played as are the data's playable ones
    // (C3PlayableNations), so an addon may add one.
    public readonly struct C3Nation : IEquatable<C3Nation>
    {
        // An id is what a match argument and the lobby's wire carry.
        public const int MaximumIdLength = 16;

        public C3Nation(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > MaximumIdLength ||
                !id.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9'))
                throw new FormatException($"'{id}' is no nation id.");
            Id = id;
        }

        public string Id { get; }
        public bool Equals(C3Nation other) => Id == other.Id;
        public override bool Equals(object? other) => other is C3Nation nation && Equals(nation);
        public override int GetHashCode() => Id?.GetHashCode() ?? 0;
        public static bool operator ==(C3Nation left, C3Nation right) => left.Equals(right);
        public static bool operator !=(C3Nation left, C3Nation right) => !left.Equals(right);
        public override string ToString() => Id;
    }

    // The nations a match under these rules may be played as: the playable
    // ones of the gameplay data its addons build, in the data's order.
    public static class C3PlayableNations
    {
        // A room may name an addon this install lacks: it offers the base
        // game's nations, and the room says which addon is missing.
        public static IReadOnlyList<C3Nation> Of(C3GameInstallation install, C3MatchRules rules)
        {
            C3AddonSet roots;
            try { roots = C3MatchAddons.Set(install.KnownAddons, rules); }
            catch (InvalidDataException) { roots = C3AddonSet.Empty; }
            try
            {
                var loading = C3WorldCatalogLoader.ObserveData(install.ResolveGameRoot(), roots);
                if (loading.IsFaulted) throw loading.Exception!.GetBaseException();
                return loading.IsCompletedSuccessfully
                    ? loading.Result.Nations.Where(nation => nation.Playable).Select(nation => new C3Nation(nation.Id)).ToArray()
                    : Array.Empty<C3Nation>();
            }
            catch (Exception exception) when (exception is C3GameplayDataException or InvalidDataException or IOException)
            {
                UnityEngine.Debug.LogWarning($"C3 playable nations are unavailable: {exception.Message}");
                return Array.Empty<C3Nation>();
            }
        }
    }

    // One playing country of a generated match: a Custom Game or LAN room row.
    public readonly struct C3MatchCountry
    {
        public C3MatchCountry(int slot, C3Nation nation, int team, int color, C3BotType? bot = null,
            string? nameKey = null, bool randomNation = false)
        {
            if (nameKey != null && (bot == null || !C3RosterCountry.IsValidNameKey(nameKey)))
                throw new ArgumentException("Only a bot country has a name key, a short one.", nameof(nameKey));
            if (slot is < 0 or > 15) throw new ArgumentOutOfRangeException(nameof(slot));
            if (nation.Id == null) throw new ArgumentOutOfRangeException(nameof(nation));
            if (team is < 0 or > 8) throw new ArgumentOutOfRangeException(nameof(team));
            if (color is < 0 or > 15) throw new ArgumentOutOfRangeException(nameof(color));
            Slot = slot;
            Nation = nation;
            Team = team;
            Color = color;
            Bot = bot;
            NameKey = nameKey;
            RandomNation = randomNation;
        }

        // Custom Game row, zero-based. Rows are also the original's player indices.
        public int Slot { get; }
        public C3Nation Nation { get; }
        // Zero means no team.
        public int Team { get; }
        public int Color { get; }
        // Null: players control this country.
        public C3BotType? Bot { get; }
        // C3RosterCountry.NameKey.
        public string? NameKey { get; }
        // The nation was drawn at Start: what shows a save of the match
        // outside it says Random (C3SavedCountry.Nation).
        public bool RandomNation { get; }
        public string CountrySid => Nation.Id;
    }

    // Everything a new generated world needs, built by Custom Game or a LAN
    // room and consumed unchanged by authority genesis. Countries are the
    // active rows in slot order; the generator's player index is the position
    // in this list, and player index k plays world slot k + 1. The setup holds
    // no secrets: the players and their credentials are the match roster.
    public sealed class C3MatchSetup
    {
        public C3MatchSetup(MapParameters map, IReadOnlyList<C3MatchCountry> countries, C3MatchRules rules,
            IReadOnlyList<int>? spawnPoints = null, C3MapPreview preview = C3MapPreview.Full)
        {
            Map = map ?? throw new ArgumentNullException(nameof(map));
            if (countries == null || countries.Count == 0 || spawnPoints == null && countries.Count > map.Players)
                throw new ArgumentException("Every country needs a generated spawn point.", nameof(countries));
            for (int index = 1; index < countries.Count; index++)
            {
                if (countries[index].Slot <= countries[index - 1].Slot)
                    throw new ArgumentException("Countries must be in increasing slot order.", nameof(countries));
            }

            Countries = countries;
            Rules = rules;
            Preview = preview;
            if (spawnPoints != null)
            {
                if (spawnPoints.Count != countries.Count) throw new ArgumentException("Every country needs an assignment.", nameof(spawnPoints));
                // Only the members of one team share a point.
                Dictionary<int, int> teamAt = new();
                for (int index = 0; index < spawnPoints.Count; index++)
                {
                    int point = spawnPoints[index], team = countries[index].Team;
                    if (point < 0 || point >= map.Players ||
                        teamAt.TryGetValue(point, out int holder) && (team == 0 || holder != team))
                        throw new ArgumentException("A spawn point is unknown or taken twice.", nameof(spawnPoints));
                    teamAt[point] = team;
                }
                SpawnPoints = new List<int>(spawnPoints).AsReadOnly();
            }
        }

        public MapParameters Map { get; }
        public IReadOnlyList<C3MatchCountry> Countries { get; }
        public C3MatchRules Rules { get; }
        public IReadOnlyList<int>? SpawnPoints { get; }
        // What the room's preview showed of the starts.
        public C3MapPreview Preview { get; }
        public int SpawnPoint(int country) => SpawnPoints?[country] ?? country;

        // Which of its point's seats a country takes: the countries that
        // share a point take its seats in country order.
        public int Seat(int country)
        {
            int seat = 0;
            for (int index = 0; index < country; index++)
                if (SpawnPoint(index) == SpawnPoint(country)) seat++;
            return seat;
        }

        // Whether teammates share a start point.
        public bool SharesPoints => Seated().Any(count => count > 1);

        // How many countries start on each start point.
        public int[] Seated()
        {
            int[] seated = new int[Map.Players];
            for (int index = 0; index < Countries.Count; index++) seated[SpawnPoint(index)]++;
            return seated;
        }

        // The map table's key the room's preview goes by.
        public const string PreviewKey = "map-preview";

        public static PlayerSlotId SlotOf(int countryIndex) => new(checked((uint)countryIndex + 1));

        // Public command-line tokens, also stored as the setup list in match
        // metadata and remembered matches. Player items never belong here.
        public string[] ToArguments()
        {
            Dictionary<string, string> map = C3MapSettings.ToMap(Map);
            if (Preview != C3MapPreview.Full) map.Add(PreviewKey, C3MatchArgument.EnumName(Preview));
            var arguments = new List<string> { "-c3-map", C3MatchArgument.Write(map), "-c3-rules", Rules.ToText() };
            for (int index = 0; index < Countries.Count; index++)
            {
                C3MatchCountry country = Countries[index];
                arguments.Add("-c3-slot");
                arguments.Add(new C3MatchSlot(SlotOf(index).Value, country.Nation, country.Team, country.Color, country.Bot,
                    SpawnPoints?[index] ?? -1, country.NameKey, country.RandomNation).ToText());
            }
            return arguments.ToArray();
        }

        // A setup list as match metadata stores it, in the rules' grammar
        // (C3MatchArgument): map=<map>&rules=<rules>&slot0=<slot>&slot1=...,
        // each value the argument's own text. Empty for no setup.
        internal static string WriteText(IReadOnlyList<string> arguments)
        {
            if (arguments.Count % 2 != 0) throw new FormatException("A setup list contains argument/value pairs.");
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            int slots = 0;
            for (int index = 0; index < arguments.Count; index += 2)
            {
                string key = arguments[index] switch
                {
                    "-c3-map" => "map",
                    "-c3-rules" => "rules",
                    "-c3-slot" => "slot" + slots++,
                    _ => throw new FormatException("Unknown public match argument.")
                };
                if (!values.TryAdd(key, arguments[index + 1])) throw new FormatException($"The setup repeats {key}.");
            }

            return C3MatchArgument.Write(values);
        }

        internal static string[] ReadText(string text)
        {
            Dictionary<string, string> values = C3MatchArgument.Read(text);
            var arguments = new List<string>();
            if (values.Remove("map", out string map)) arguments.AddRange(new[] { "-c3-map", map });
            if (values.Remove("rules", out string rules)) arguments.AddRange(new[] { "-c3-rules", rules });
            for (int slot = 0; values.Remove("slot" + slot, out string value); slot++)
                arguments.AddRange(new[] { "-c3-slot", value });
            if (values.Count != 0) throw new FormatException("The setup holds an unknown key.");
            return arguments.ToArray();
        }

        // The world slots whose nation was drawn at Start.
        public HashSet<uint> RandomNationSlots()
        {
            var slots = new HashSet<uint>();
            for (int index = 0; index < Countries.Count; index++)
                if (Countries[index].RandomNation) slots.Add(SlotOf(index).Value);
            return slots;
        }

        public static C3MatchSetup FromArguments(IReadOnlyList<string> arguments)
        {
            var tokens = new List<string> { "C3" };
            if (arguments.Count % 2 != 0) throw new FormatException("A setup list contains argument/value pairs.");
            for (int index = 0; index < arguments.Count; index += 2)
            {
                if (arguments[index] is not ("-c3-map" or "-c3-rules" or "-c3-slot"))
                    throw new FormatException("Unknown public match argument.");
                tokens.Add(arguments[index]);
                tokens.Add(arguments[index + 1]);
            }
            return FromCommandLine(C3CommandLine.Parse(tokens));
        }

        public static C3MatchSetup FromCommandLine(C3CommandLine commandLine)
        {
            C3MatchInput input;
            try
            {
                input = C3Config.Bind<C3MatchInput>(C3ConfigSources.CommandLineOnly(commandLine));
            }
            catch (C3CommandLineException exception)
            {
                throw new FormatException(exception.Message, exception);
            }

            return FromInput(input);
        }

        public static C3MatchSetup FromInput(C3MatchInput input)
        {
            try
            {
                IReadOnlyList<C3MatchSlot> slots = C3MatchSlot.ReadAll(input.Slots, input.Players);
                var ordered = new List<C3MatchSlot>(slots);
                ordered.Sort((left, right) => left.Slot.CompareTo(right.Slot));
                var countries = new C3MatchCountry[ordered.Count];
                var spawnPoints = new int[ordered.Count];
                for (int index = 0; index < ordered.Count; index++)
                {
                    C3MatchSlot slot = ordered[index];
                    if (slot.Slot != SlotOf(index).Value || slot.Nation is not { } nation)
                        throw new FormatException("Generated slots must be consecutive from 1 and name their nations.");
                    countries[index] = new C3MatchCountry(index, nation, slot.Team, slot.Color, slot.Bot, slot.NameKey,
                        slot.RandomNation);
                    spawnPoints[index] = slot.SpawnPoint;
                }
                var map = new Dictionary<string, string>(input.Map ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                C3MapPreview preview = map.Remove(PreviewKey, out string shown)
                    ? C3MatchArgument.ParseEnum<C3MapPreview>(shown) : C3MapPreview.Full;
                return new C3MatchSetup(
                    C3MapSettings.FromMap(map, countries.Length), countries,
                    C3MatchRules.FromMap(input.Rules ?? new Dictionary<string, string>()),
                    Array.TrueForAll(spawnPoints, point => point == -1) ? null : spawnPoints, preview);
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException)
            {
                throw new FormatException("Invalid match setup.", exception);
            }
        }
    }
}
