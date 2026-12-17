// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using C3MapGenerator;
using C3World;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace C3Lobby
{
    [JsonConverter(typeof(StringEnumConverter))]
    internal enum C3MatchReportKind
    {
        [EnumMember(Value = "started")] Started,
        [EnumMember(Value = "ended")] Ended,
        [EnumMember(Value = "left")] Left,
        // The server's live state while external spectators may watch.
        [EnumMember(Value = "score")] Score,
        // The server closed the match file.
        [EnumMember(Value = "recorded")] Recorded,
    }

    [JsonConverter(typeof(StringEnumConverter))]
    internal enum C3MatchReportReporterType
    {
        [EnumMember(Value = "server")] Server,
        [EnumMember(Value = "client")] Client,
    }

    [JsonConverter(typeof(StringEnumConverter))]
    internal enum C3MatchReportOutcome
    {
        [EnumMember(Value = "won")] Won,
        [EnumMember(Value = "lost")] Lost,
        [EnumMember(Value = "out")] Out,
    }

    [JsonConverter(typeof(StringEnumConverter))]
    internal enum C3MatchReportEndReason
    {
        [EnumMember(Value = "won")] Won,
        [EnumMember(Value = "lost")] Lost,
        [EnumMember(Value = "left")] Left,
        [EnumMember(Value = "lost_connection")] LostConnection,
        [EnumMember(Value = "host_gone")] HostGone,
        [EnumMember(Value = "decided")] Decided,
        [EnumMember(Value = "stopped")] Stopped,
    }

    internal sealed class C3MatchReportEvent
    {
        // Chosen once per report and kept across its tries (C3MatchReportDestination.Send).
        [JsonProperty("report_id", NullValueHandling = NullValueHandling.Ignore)]
        public Guid? ReportId { get; set; }

        [JsonProperty("room_id", Required = Required.Always)]
        public string RoomId { get; set; } = string.Empty;

        [JsonProperty("kind", Required = Required.Always)]
        public C3MatchReportKind Kind { get; set; }

        [JsonProperty("reporter", Required = Required.Always)]
        public C3MatchReportReporter Reporter { get; set; } = null!;

        [JsonProperty("previous_match_id", NullValueHandling = NullValueHandling.Ignore)]
        public Guid? PreviousMatchId { get; set; }

        [JsonProperty("map", NullValueHandling = NullValueHandling.Ignore)]
        public C3MatchReportMap? Map { get; set; }

        [JsonProperty("settings", NullValueHandling = NullValueHandling.Ignore)]
        public C3MatchReportSettings? Settings { get; set; }

        [JsonProperty("rules", NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(C3MatchReportRulesConverter))]
        public C3MatchRules? Rules { get; set; }

        [JsonProperty("players", Required = Required.Always)]
        public C3MatchReportPlayer[] Players { get; set; } = Array.Empty<C3MatchReportPlayer>();

        [JsonProperty("tick", Required = Required.Always)]
        public ulong Tick { get; set; }

        [JsonProperty("duration_seconds", Required = Required.Always)]
        public double DurationSeconds { get; set; }

        [JsonProperty("end_reason", NullValueHandling = NullValueHandling.Ignore)]
        public C3MatchReportEndReason? EndReason { get; set; }

        // Ended only: the match's enemy kills.
        [JsonProperty("enemy_kills", NullValueHandling = NullValueHandling.Ignore)]
        public int? EnemyKills { get; set; }

        // Recorded only: the match file's SHA-256 in lowercase hex.
        [JsonProperty("match_file_sha256", NullValueHandling = NullValueHandling.Ignore)]
        public string? MatchFileSha256 { get; set; }
    }

    internal sealed class C3MatchReportReporter
    {
        [JsonProperty("type", Required = Required.Always)]
        public C3MatchReportReporterType Type { get; set; }

        [JsonProperty("slot", NullValueHandling = NullValueHandling.Ignore)]
        public uint? Slot { get; set; }
    }

    internal sealed class C3MatchReportMap
    {
        [JsonProperty("name", Required = Required.Always)]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("label", NullValueHandling = NullValueHandling.Ignore)]
        public string? Label { get; set; }

        [JsonProperty("width", NullValueHandling = NullValueHandling.Ignore)]
        public int? Width { get; set; }

        [JsonProperty("height", NullValueHandling = NullValueHandling.Ignore)]
        public int? Height { get; set; }
    }

    internal sealed class C3MatchReportPlayer
    {
        [JsonProperty("slot", Required = Required.Always)]
        public uint Slot { get; set; }

        [JsonProperty("spectator", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Spectator { get; set; }

        [JsonProperty("room_member_id", NullValueHandling = NullValueHandling.Ignore)]
        public string? RoomMemberId { get; set; }

        [JsonProperty("account_id", NullValueHandling = NullValueHandling.Ignore)]
        public string? AccountId { get; set; }

        [JsonProperty("nickname", Required = Required.Always)]
        public string Nickname { get; set; } = string.Empty;

        [JsonProperty("nation", NullValueHandling = NullValueHandling.Ignore)]
        public string? Nation { get; set; }

        // The nation as the base game's English text names it (C3SeatLabels).
        [JsonProperty("nation_name", NullValueHandling = NullValueHandling.Ignore)]
        public string? NationName { get; set; }

        // The lobby picked the nation rather than drawing it: only then the
        // coordinator shows it while the match runs.
        [JsonProperty("nation_chosen", NullValueHandling = NullValueHandling.Ignore)]
        public bool? NationChosen { get; set; }

        [JsonProperty("bot", Required = Required.Always)]
        public bool Bot { get; set; }

        // An AI seat's bot type id split at its slash.
        [JsonProperty("bot_type", NullValueHandling = NullValueHandling.Ignore)]
        public string? BotType { get; set; }

        [JsonProperty("difficulty", NullValueHandling = NullValueHandling.Ignore)]
        public string? Difficulty { get; set; }

        [JsonProperty("color", NullValueHandling = NullValueHandling.Ignore)]
        public byte? Color { get; set; }

        // The player colour as hex RGB (C3SeatLabels).
        [JsonProperty("color_rgb", NullValueHandling = NullValueHandling.Ignore)]
        public string? ColorRgb { get; set; }

        [JsonProperty("team", Required = Required.Always)]
        public byte Team { get; set; }

        // The score, end and recorded reports carry the player's standing.
        [JsonProperty("score", NullValueHandling = NullValueHandling.Ignore)]
        public int? Score { get; set; }

        [JsonProperty("population", NullValueHandling = NullValueHandling.Ignore)]
        public int? Population { get; set; }

        [JsonProperty("army", NullValueHandling = NullValueHandling.Ignore)]
        public int? Army { get; set; }

        [JsonProperty("result", NullValueHandling = NullValueHandling.Ignore)]
        public C3MatchReportOutcome? Result { get; set; }

        [JsonProperty("out_minute", NullValueHandling = NullValueHandling.Ignore)]
        public double? OutMinute { get; set; }
    }

    [JsonConverter(typeof(C3MatchReportSettingsConverter))]
    internal sealed class C3MatchReportSettings
    {
        internal C3MatchReportSettings(MapParameters? map) => Map = map;

        internal MapParameters? Map { get; }
    }

    internal sealed class C3MatchReportSettingsConverter : JsonConverter<C3MatchReportSettings>
    {
        public override void WriteJson(JsonWriter writer, C3MatchReportSettings? value, JsonSerializer serializer) =>
            serializer.Serialize(writer, value?.Map is { } map ? C3MapSettings.ToMap(map) : new Dictionary<string, string>());

        public override C3MatchReportSettings ReadJson(JsonReader reader, Type objectType, C3MatchReportSettings? existingValue,
            bool hasExistingValue, JsonSerializer serializer)
        {
            Dictionary<string, string>? fields = serializer.Deserialize<Dictionary<string, string>>(reader);
            return new C3MatchReportSettings(fields is { Count: > 0 } ? C3MapSettings.FromMap(fields) : null);
        }
    }

    internal sealed class C3MatchReportRulesConverter : JsonConverter<C3MatchRules?>
    {
        public override void WriteJson(JsonWriter writer, C3MatchRules? value, JsonSerializer serializer) =>
            serializer.Serialize(writer, value?.ToMap());

        public override C3MatchRules? ReadJson(JsonReader reader, Type objectType, C3MatchRules? existingValue,
            bool hasExistingValue, JsonSerializer serializer)
        {
            Dictionary<string, string>? fields = serializer.Deserialize<Dictionary<string, string>>(reader);
            return fields != null ? C3MatchRules.Received(fields) : null;
        }
    }
}
