// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using C3MapGenerator;

namespace C3World
{
    // A generated map's settings as text, separate
    // from the rules used while playing: the seed, the start point count,
    // the generator, and its fields by their ids. Which fields a generator
    // has and what they take is the schemas' to say (C3Generator), so
    // reading checks only the engine's own keys; the lobby refuses the rest
    // (C3MapGeneration.Refusal).
    public static class C3MapSettings
    {
        // The generator that makes the map: always picked, never drawn.
        public const string Generator = C3Generator.Key;
        public const string Seed = "seed";
        public const string SpawnCount = "spawn-count";

        // A key no generator's field may take: the engine's, the lobby's
        // placement settings and every match rule's, which share a table
        // with the map settings in a room.
        public static bool Reserved(string key)
        {
            if (key is Seed or SpawnCount or "start-points" or "start-positions" or "assignment-seed" or
                "fixed-start-points" or "map-preview") return true;
            return C3MatchRules.IsRule(key);
        }

        public static Dictionary<string, string> ToMap(MapParameters map)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            values.Add(Seed, map.Seed.ToString(CultureInfo.InvariantCulture));
            foreach ((string key, string value) in map.Values) values.Add(key, value);
            values.Add(SpawnCount, map.Players.ToString(CultureInfo.InvariantCulture));
            return values;
        }

        // players: the start points of settings that name no count.
        public static MapParameters FromMap(IReadOnlyDictionary<string, string> values, int players = 2)
        {
            ulong seed = MapParameters.DefaultSeed;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string key, string text) in values)
            {
                if (text == null) throw new FormatException($"Invalid value for map setting '{key}'.");
                switch (key)
                {
                    case Seed:
                        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
                            throw new FormatException("Invalid map seed.");
                        break;
                    case SpawnCount:
                        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count > 8)
                            throw new FormatException($"Invalid value for map setting '{key}'.");
                        if (count != 0) players = count;
                        break;
                    default:
                        if (Reserved(key)) throw new FormatException($"Unknown map setting '{key}'.");
                        fields.Add(key, text);
                        break;
                }
            }

            try
            {
                return new MapParameters(seed, players, fields);
            }
            catch (ArgumentException exception) { throw new FormatException("Invalid map settings.", exception); }
        }

        public static string ToText(MapParameters map) => C3MatchArgument.Write(ToMap(map));

        public static MapParameters FromText(string text, int players = 2) =>
            FromMap(C3MatchArgument.Read(text), players);
    }
}
