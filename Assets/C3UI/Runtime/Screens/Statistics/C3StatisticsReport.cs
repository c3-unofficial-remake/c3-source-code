// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3UI.Localization;
using C3World;
using UnityEngine;

namespace C3UI.Screens.Statistics
{
    // The Army tab's groups, in their order. The original lists units, fleet,
    // artillery and buildings; infantry, cavalry and mercenaries split its units.
    public enum C3UnitGroup { Infantry, Cavalry, Artillery, Fleet, Mercenaries, Buildings }

    public sealed class C3StatisticsPlayer
    {
        public C3StatisticsPlayer(C3Runtime.C3Process process, uint slot, string name, string countrySid, int color,
            int team, bool local, C3PlayerResult result, C3PlayerStatistics statistics, string? tooltip = null,
            string? bot = null)
        {
            Slot = slot;
            Name = name;
            Bot = bot;
            Tooltip = tooltip;
            CountrySid = countrySid;
            Color = color;
            LineColor = C3PlayerColors.Of(process, color);
            FlagColor = C3PlayerColors.FlagOf(process, color);
            Team = team;
            Local = local;
            Result = result;
            Statistics = statistics;
        }

        public uint Slot { get; }
        public string Name { get; }
        // The bot that plays the country (C3UiText.BotLabel), or none.
        public string? Bot { get; }
        // A named bot's name and type (C3UiText.PlayerTooltip), over its row.
        public string? Tooltip { get; }
        public string CountrySid { get; }
        // The participant colour index.
        public int Color { get; }
        public int Team { get; }
        public bool Local { get; }
        public C3PlayerResult Result { get; }
        public C3PlayerStatistics Statistics { get; }
        public Color LineColor { get; }
        public Color FlagColor { get; }

        // Readable on the black tooltip: the key colour lightened.
        public Color TextColor => Color32Lerp(LineColor, UnityEngine.Color.white, 0.35f);

        private static Color Color32Lerp(Color from, Color to, float amount) =>
            new(Mathf.Lerp(Mathf.Clamp01(from.r), to.r, amount), Mathf.Lerp(Mathf.Clamp01(from.g), to.g, amount),
                Mathf.Lerp(Mathf.Clamp01(from.b), to.b, amount));
    }

    // Everything the statistics screen shows about one match: the players
    // listed (never the mercenaries or spectators), their statistics and
    // the catalogs that name and group what they made.
    public sealed class C3StatisticsReport
    {
        public C3StatisticsReport(C3UiText text, IReadOnlyList<C3StatisticsPlayer> players, C3WorldCatalogs catalogs,
            ushort ticksPerSecond, DateTime? date, C3PlayerResult outcome, bool viewer, uint revision)
        {
            Text = text;
            Catalogs = catalogs;
            TicksPerSecond = ticksPerSecond == 0 ? (ushort)32 : ticksPerSecond;
            Date = date;
            Outcome = outcome;
            Viewer = viewer;
            Revision = revision;
            Teams = players.Any(player => player.Team != 0) &&
                players.GroupBy(player => player.Team).Any(team => team.Key != 0 && team.Count() > 1);
            Players = players.OrderBy(player => Teams ? (player.Team == 0 ? int.MaxValue : player.Team) : 0)
                .ThenByDescending(player => player.Statistics.Score).ThenBy(player => player.Slot).ToArray();
            ulong end = 0;
            foreach (C3StatisticsPlayer player in Players)
                if (player.Statistics.History.Count > 0) end = Math.Max(end, player.Statistics.History[^1].Tick);
            EndSeconds = Math.Max(1, (double)end / TicksPerSecond);
        }

        internal C3UiText Text { get; }
        public IReadOnlyList<C3StatisticsPlayer> Players { get; }
        public C3WorldCatalogs Catalogs { get; }
        public ushort TicksPerSecond { get; }
        public DateTime? Date { get; }
        // The local player's result; Playing for a spectator or a replay viewer.
        public C3PlayerResult Outcome { get; }
        // A spectator, a replay or a saved file: nobody is "you".
        public bool Viewer { get; }
        public uint Revision { get; }
        // Players play in teams of more than one.
        public bool Teams { get; }
        public double EndSeconds { get; }

        public double Seconds(ulong tick) => (double)tick / TicksPerSecond;

        public string Mode
        {
            get
            {
                if (!Teams) return Players.Count > 2 ? Text.Key("ui.statistics.ffa", "FFA") : "1 vs 1";
                IEnumerable<int> sizes = Players.Where(player => player.Team != 0).GroupBy(player => player.Team)
                    .OrderBy(team => team.Key).Select(team => team.Count())
                    .Concat(Players.Where(player => player.Team == 0).Select(_ => 1));
                return string.Join(" vs ", sizes);
            }
        }

        public IEnumerable<IGrouping<int, C3StatisticsPlayer>> TeamGroups() =>
            Players.GroupBy(player => player.Team);

        public string Nation(string countrySid) => Text.Country(countrySid);

        public C3UnitGroup Group(C3NationUnitId id)
        {
            if (!Catalogs.NationUnits.TryGet(id, out C3NationUnit? definition)) return C3UnitGroup.Infantry;
            if (definition.Definition.Building) return C3UnitGroup.Buildings;
            if (definition.Definition.Medium == C3ObjectMedium.Water) return C3UnitGroup.Fleet;
            if (definition.Definition.Artillery) return C3UnitGroup.Artillery;
            if (Catalogs.Economy.Get(id).Mercenary) return C3UnitGroup.Mercenaries;
            return definition.Definition.FastUnit || definition.Definition.Usage == C3ObjectUsage.FastHorse
                ? C3UnitGroup.Cavalry : C3UnitGroup.Infantry;
        }

        public bool Building(C3NationUnitId id) =>
            Catalogs.NationUnits.TryGet(id, out C3NationUnit? definition) && definition.Definition.Building;

        public bool Peasant(C3NationUnitId id) =>
            Catalogs.NationUnits.TryGet(id, out C3NationUnit? definition) &&
            C3PlayerStatistics.IsPeasant(definition);

        public IReadOnlyList<C3ResourceCost> Cost(C3NationUnitId id) =>
            Catalogs.NationUnits.TryGet(id, out C3NationUnit? definition)
                ? definition.Definition.Costs : Array.Empty<C3ResourceCost>();

        // The original's key upgrades: up to level 2, never the damage and
        // protection chains.
        public bool KeyUpgrade(C3ResearchId id) =>
            Catalogs.Research.TryGet(id, out C3Research? research) && research.Level <= 2 &&
            research.EffectType is not (C3UpgradeEffectType.Damage or C3UpgradeEffectType.DamagePercent or C3UpgradeEffectType.Protection);

        // The original's done research: individual upgrades are never done,
        // and completing one undoes what it links to, so a repeat (a repair)
        // never stays done.
        public IReadOnlyList<C3StatisticsUpgrade> Upgrades(C3StatisticsPlayer player,
            C3StatisticsUpgradeFilter filter = C3StatisticsUpgradeFilter.Key)
        {
            if (filter == C3StatisticsUpgradeFilter.All) return player.Statistics.Upgrades;
            var done = new Dictionary<C3ResearchId, C3StatisticsUpgrade>();
            if ((filter & C3StatisticsUpgradeFilter.Key) != 0)
            {
                foreach (C3StatisticsUpgrade upgrade in player.Statistics.Upgrades)
                {
                    if (Catalogs.Research.TryGet(upgrade.Research, out C3Research? research) &&
                        research.Scope == C3ResearchScope.PlayerCountry)
                        done[upgrade.Research] = upgrade;
                    foreach (C3ResearchId next in Catalogs.Research.ActivatedBy(upgrade.Research)) done.Remove(next);
                }
            }
            return player.Statistics.Upgrades.Where(upgrade =>
                upgrade.Century && (filter & C3StatisticsUpgradeFilter.Key) != 0 ||
                done.TryGetValue(upgrade.Research, out var latest) && latest.Tick == upgrade.Tick &&
                    KeyUpgrade(upgrade.Research) ||
                (Detail(upgrade) & filter) != 0).ToArray();
        }

        private C3StatisticsUpgradeFilter Detail(C3StatisticsUpgrade upgrade)
        {
            if (!Catalogs.Research.TryGet(upgrade.Research, out C3Research? research)) return 0;
            if (research.Scope == C3ResearchScope.Host && (research.Effect is C3ResearchEffect.MineCapacity ||
                Catalogs.Construction.TryGetDefinition(upgrade.Host, out C3ConstructionDefinition? host) && host.Mine != null))
                return C3StatisticsUpgradeFilter.Mines;
            return research.EffectType is C3UpgradeEffectType.Damage or C3UpgradeEffectType.DamagePercent or
                C3UpgradeEffectType.Protection ? C3StatisticsUpgradeFilter.Units : 0;
        }

        public int ProducedUnits(C3StatisticsPlayer player, bool peasants = true) =>
            player.Statistics.Units.Where(row => !Building(row.Key) && (peasants || !Peasant(row.Key)))
                .Sum(row => row.Value.Built);

        public int LostUnits(C3StatisticsPlayer player, bool peasants = true) =>
            player.Statistics.Units.Where(row => !Building(row.Key) && (peasants || !Peasant(row.Key)))
                .Sum(row => row.Value.Lost);

        public int BuildingsBuilt(C3StatisticsPlayer player) =>
            player.Statistics.Units.Where(row => Building(row.Key)).Sum(row => row.Value.Built);

        public string PlayerName(C3StatisticsPlayer player) =>
            player.Local && !Viewer ? player.Name + " " + Text.Key("ui.statistics.you", "(you)") : player.Name;

        // "Left at 31:20" or "Defeated at", for the chart's end marker and the
        // scoreboard's result.
        public double? LeftSeconds(C3StatisticsPlayer player) =>
            player.Statistics.Result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered &&
            player.Statistics.FinishedTick is { } tick ? Seconds(tick) : null;

        // Thousands grouped with a thin space: 18 450.
        public static string Number(long value)
        {
            var format = (NumberFormatInfo)CultureInfo.InvariantCulture.NumberFormat.Clone();
            format.NumberGroupSeparator = " ";
            return value.ToString("#,0", format);
        }

        public static string Clock(double seconds)
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
            return time.TotalHours >= 1
                ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
                : $"{time.Minutes}:{time.Seconds:00}";
        }

        public static string Duration(double seconds)
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
            return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
        }

        public static string ResourceName(C3UiText text, C3ResourceKind kind) => UnitControl.UnitControlTooltips.ResourceLabel(text, kind);

        // The resource panel's order (C3InterfaceLooks.Resources).
        public static IReadOnlyList<C3ResourceKind> ResourceOrder(C3UiText text) =>
            text.Looks.Resources.Select(resource => resource.Resource).ToArray();

        public static string ResourceIcon(C3UiText text, C3ResourceKind kind) => text.Looks.Resource(kind).Icon;

        public static string Colored(string text, Color color) =>
            "<color=#" + ColorUtility.ToHtmlStringRGB(color) + ">" + Controls.C3Tooltip.Escape(text) + "</color>";
    }
}

namespace C3UI.Screens.Statistics
{
    public static class C3StatisticsReports
    {
        // A running or watched match: every participant whose statistics this
        // viewer holds, never the mercenaries.
        public static C3StatisticsReport? FromMatch(C3Runtime.C3Process process, C3UiText text, C3MatchStatistics? statistics,
            IReadOnlyList<WorldParticipant> participants, Func<WorldParticipant, string> name,
            Func<WorldParticipant, string?> tooltip,
            IReadOnlyList<C3PlayerResultEntry> results, PlayerSlotId local, bool viewer, C3WorldCatalogs catalogs,
            DateTime? date, Func<WorldParticipant, string?>? bot = null)
        {
            if (statistics == null) return null;
            var players = new List<C3StatisticsPlayer>();
            foreach (WorldParticipant participant in participants)
            {
                uint slot = participant.SlotId.Value;
                if (slot == C3MercenaryPlayer.Slot.Value || C3MatchRoster.IsNeutral(participant) ||
                    !statistics.Players.TryGetValue(slot, out C3PlayerStatistics? held)) continue;
                C3PlayerResult result = C3PlayerResults.Of(results, participant.SlotId);
                if (result == C3PlayerResult.Playing) result = held.Result;
                players.Add(new C3StatisticsPlayer(process, slot, name(participant), participant.CountrySid, participant.Color,
                    participant.Team, participant.SlotId == local, result, held, tooltip(participant), bot?.Invoke(participant)));
            }
            C3PlayerResult outcome = viewer || !local.IsValid ? C3PlayerResult.Playing : C3PlayerResults.Of(results, local);
            return new C3StatisticsReport(text, players, catalogs, statistics.TicksPerSecond, date, outcome, viewer,
                statistics.Revision);
        }

        // A saved match file: its player rows and the statistics it holds.
        internal static C3StatisticsReport FromFile(C3Runtime.C3Process process, C3UiText text, C3MatchMeta meta, IReadOnlyList<byte[]> payloads,
            C3WorldCatalogs catalogs, C3Runtime.C3SettingsValues settings)
        {
            var held = new Dictionary<uint, C3PlayerStatistics>();
            ushort ticksPerSecond = (ushort)Math.Clamp(meta.ticksPerSecond, 1, ushort.MaxValue);
            foreach (byte[] payload in payloads)
            {
                var reader = new C3WireReader(payload);
                var decoded = C3StatisticsCodec.Unmarshal(ref reader, catalogs);
                held[decoded.Slot] = decoded.Statistics;
                ticksPerSecond = decoded.TicksPerSecond;
            }
            var players = new List<C3StatisticsPlayer>();
            foreach (C3MatchFilePlayer player in meta.players)
            {
                if (!held.TryGetValue((uint)player.slot, out C3PlayerStatistics? statistics)) continue;
                C3PlayerResult result = player.result == C3PlayerResult.Playing ? statistics.Result : player.result;
                players.Add(new C3StatisticsPlayer(process, (uint)player.slot, text.FilePlayerName(player, settings), player.country,
                    player.color, player.team, false, result, statistics, text.FilePlayerTooltip(player, settings),
                    text.FileBotLabel(player)));
            }
            DateTime? date = DateTime.TryParse(meta.date, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out DateTime started) ? started : null;
            return new C3StatisticsReport(text, players, catalogs, ticksPerSecond, date,
                C3PlayerResult.Playing, true, 0);
        }
    }
}
