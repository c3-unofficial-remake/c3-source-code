// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.ComponentModel;
using Newtonsoft.Json;

namespace C3Runtime
{
    // What a match server plays. Map, rules, slot and
    // player fields are the keyed tables the match setup and roster read.
    [Description("Match input: a dedicated server's match")]
    public sealed class C3MatchInput
    {
        [JsonProperty("map"), JsonConverter(typeof(C3KeyedValuesConverter)),
         Description("Generated map of a new match; missing keys take their defaults.")]
        public Dictionary<string, string>? Map { get; set; }

        [JsonProperty("rules"), JsonConverter(typeof(C3KeyedValuesConverter)),
         Description("Rules of a new match, missing keys taking their defaults; a continued match takes only those it may change.")]
        public Dictionary<string, string>? Rules { get; set; }

        [JsonProperty("slots", ItemConverterType = typeof(C3KeyedValuesConverter)),
         Description("Slots of a new match, one item each, numbered from 1.")]
        public List<Dictionary<string, string>> Slots { get; set; } = new();

        [JsonProperty("players", ItemConverterType = typeof(C3KeyedValuesConverter)), C3Secret,
         Description("Players who may join, one item each with its credential.")]
        public List<Dictionary<string, string>> Players { get; set; } = new();

        [JsonProperty("credential"), C3Secret, C3CommandLineOnly,
         Description("Credential of the one player of a local or continued match.")]
        public string Credential { get; set; } = string.Empty;

        [JsonProperty("playerName"), C3CommandLineOnly, Description("Name of the one player of a local or continued match.")]
        public string PlayerName { get; set; } = string.Empty;

        [JsonProperty("match"), Description("Match file to record or continue.")]
        public string MatchFile { get; set; } = string.Empty;

        [JsonProperty("continue"), Description("Continue the match file instead of starting a new match.")]
        public bool Continue { get; set; }

        [JsonProperty("continueTick"), Description("Tick of the checkpoint continue starts from; empty takes the last saved.")]
        public long? ContinueTick { get; set; }

        [JsonProperty("continueMinute"), Description("Game minute whose last checkpoint continue starts from; empty takes the last saved.")]
        public int? ContinueMinute { get; set; }

        [JsonProperty("mapFile"), Description("An original .map file the server loads instead of a generated map.")]
        public string MapFile { get; set; } = string.Empty;

        [JsonProperty("missionDifficulty"), Description("Campaign mission difficulty (0..4); empty uses the map's default.")]
        public int? MissionDifficulty { get; set; }

        [JsonProperty("hosted"), C3CommandLineOnly, Description("The match belongs to a hosted room; its parent sets this.")]
        public bool Hosted { get; set; }

        [JsonProperty("spectatorPassword"), C3Secret, C3CommandLineOnly,
         Description("Room password required from external spectators; empty allows anyone.")]
        public string SpectatorPassword { get; set; } = string.Empty;

        [JsonIgnore]
        public bool HasSetup => Map != null || Slots.Count != 0;
    }
}
