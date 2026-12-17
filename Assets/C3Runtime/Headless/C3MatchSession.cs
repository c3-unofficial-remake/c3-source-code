// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3World;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ZstdSharp;

namespace C3Runtime
{
    // One row of a view: its keys in order, each with a JSON value.
    internal sealed class C3MatchRow : List<(string Name, object? Value)>
    {
        public C3MatchRow Add(string name, object? value)
        {
            Add((name, value));
            return this;
        }
    }

    // A match file opened once for `C3 match`: read-only
    // and immutable, as Load Game's list opens it, and decodes each part
    // once. The views are its commands' rows; they never write to the file.
    internal sealed class C3MatchSession : IDisposable
    {
        // The timeline's series, in the order their keys go out.
        internal static readonly IReadOnlyList<string> AllSeries = new[]
        {
            "score", "army", "units", "kills", "resources", "upgrades"
        };

        private readonly C3MatchDatabase db;
        private IReadOnlyList<C3StatisticsState>? statistics;
        private C3SidTable? sids;
        private List<Event>? events;
        private long otherProtocol, unread;
        private SortedSet<long> otherProtocols = new();

        private C3MatchSession(string path, C3MatchDatabase db, C3MatchMeta meta)
        {
            Path = path;
            this.db = db;
            Meta = meta;
        }

        public string Path { get; }
        public C3MatchMeta Meta { get; }
        public int TicksPerSecond => Meta.ticksPerSecond;

        public static C3MatchSession Open(string path)
        {
            path = System.IO.Path.GetFullPath(path);
            var db = new C3MatchDatabase(path, listing: true);
            try
            {
                return new C3MatchSession(path, db, C3MatchContainer.ReadMeta(db));
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        public void Dispose() => db.Dispose();

        public object? Time(long tick) => TicksPerSecond > 0 ? Math.Round((double)tick / TicksPerSecond, 2) : null;

        // The slots the --player filters name, by slot or by name; every
        // player's for none.
        public HashSet<int> Players(C3MatchFilters filters)
        {
            if (filters.Players.Count == 0) return Meta.players.Select(player => player.slot).ToHashSet();
            var slots = new HashSet<int>();
            foreach (string name in filters.Players)
            {
                C3MatchFilePlayer? player = int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int slot)
                    ? Meta.players.FirstOrDefault(item => item.slot == slot)
                    : Meta.players.FirstOrDefault(item => string.Equals(item.name, name, StringComparison.OrdinalIgnoreCase));
                if (player == null) throw new C3MatchUsageException($"The match has no player {name}.");
                slots.Add(player.slot);
            }
            return slots;
        }

        private (long From, long To) Range(C3MatchFilters filters) =>
            (filters.Start?.Ticks(TicksPerSecond) ?? 0, filters.End?.Ticks(TicksPerSecond) ?? long.MaxValue);

        public C3MatchRow Info()
        {
            Dictionary<uint, C3StatisticsState> states = Statistics().ToDictionary(state => state.Slot);
            var rules = new JObject();
            for (int index = 0; index + 1 < Meta.setup.Length; index += 2) rules[Meta.setup[index]] = Meta.setup[index + 1];
            return new C3MatchRow()
                .Add("file", Path)
                .Add("name", Meta.name)
                .Add("kind", Meta.kind.Length == 0 ? "match" : Meta.kind)
                .Add("build", Meta.build)
                .Add("started_at", Meta.date)
                .Add("saved_at", Meta.savedAt)
                .Add("map", new C3MatchRow().Add("name", Meta.map.name).Add("width", Meta.map.width).Add("height", Meta.map.height))
                .Add("rules", rules)
                .Add("addons", Meta.addons.Select(addon => new C3MatchRow().Add("id", addon.id).Add("version", addon.version)).ToArray())
                .Add("duration", Meta.gameSeconds)
                .Add("ticks_per_second", TicksPerSecond)
                .Add("players", Meta.players.Select(player =>
                {
                    bool counted = states.TryGetValue((uint)player.slot, out C3StatisticsState state);
                    return new C3MatchRow()
                        .Add("slot", player.slot)
                        .Add("name", player.name)
                        .Add("nation", player.country)
                        .Add("team", player.team)
                        .Add("colour", player.color)
                        .Add("bot", player.bot.Length == 0 ? null : player.bot)
                        .Add("result", C3MatchActions.Name(player.result))
                        .Add("out_at", counted && (state.Parts & C3StatisticsParts.Finished) != 0 ? Time((long)state.FinishedTick) : null)
                        .Add("score", player.score);
                }).ToArray())
                .Add("result", new C3MatchRow()
                    .Add("finished", Meta.finished)
                    .Add("winners", Meta.players.Where(player => player.result == C3PlayerResult.Victorious)
                        .Select(player => player.slot).ToArray()))
                .Add("cheats", Meta.cheats)
                .Add("has_replay", db.ScalarLong("SELECT count(*) FROM replay_feed") != 0)
                .Add("has_statistics", Statistics().Count != 0);
        }

        // Everything with a time, in time order; at one tick, actions and
        // chat come first in their order, then upgrades, results, bots'
        // events, bots' log lines and images.
        public IEnumerable<C3MatchRow> Events(C3MatchFilters filters, out string? note)
        {
            events ??= ReadEvents();
            note = otherProtocol == 0 && unread == 0
                ? null
                : string.Join(" ", new[]
                {
                    otherProtocol == 0 ? null : $"{otherProtocol} actions come from protocol {string.Join(", ", otherProtocols)}, " +
                        $"and this build reads only {C3NetworkProtocol.Version}: their fields are left out.",
                    unread == 0 ? null : $"{unread} action bodies do not read: their fields are left out."
                }.Where(text => text != null));
            HashSet<int> players = Players(filters);
            (long from, long to) = Range(filters);
            var kinds = filters.Kinds.ToHashSet();
            return events.Where(item => item.Tick >= from && item.Tick <= to &&
                    (filters.Players.Count == 0 || players.Contains(item.Player)) &&
                    (kinds.Count == 0 || kinds.Contains(item.Kind) || item.Action != null && kinds.Contains("action:" + item.Action)))
                .Select(item =>
                {
                    var row = new C3MatchRow().Add("tick", item.Tick).Add("time", Time(item.Tick)).Add("player", item.Player)
                        .Add("kind", item.Kind);
                    row.AddRange(item.Fields);
                    return row;
                });
        }

        // Every player's samples at each multiple of the interval in range,
        // each the latest the statistics recorded by then.
        public IEnumerable<C3MatchRow> Timeline(C3MatchFilters filters)
        {
            long every = (filters.Interval ?? C3MatchInstant.Parse("1m")).Ticks(TicksPerSecond);
            if (every <= 0) throw new C3MatchUsageException("--every must be longer than a tick.");
            List<string> series = filters.SeriesNames ?? AllSeries.ToList();
            foreach (string name in series)
                if (!AllSeries.Contains(name))
                    throw new C3MatchUsageException($"{name} is not a series: use {string.Join(", ", AllSeries)}.");
            HashSet<int> players = Players(filters);
            (long from, long to) = Range(filters);
            foreach (C3StatisticsState state in Statistics().Where(state => players.Contains((int)state.Slot)))
            {
                C3StatisticsPoint[] history = state.History;
                if (history.Length == 0) continue;
                long last = Math.Min(to, (long)history[^1].Tick);
                int at = -1;
                for (long tick = (from + every - 1) / every * every; tick <= last; tick += every)
                {
                    while (at + 1 < history.Length && (long)history[at + 1].Tick <= tick) at++;
                    if (at < 0) continue;
                    var row = new C3MatchRow().Add("tick", tick).Add("time", Time(tick)).Add("player", (int)state.Slot);
                    Values(row, state, history[at], tick, series);
                    yield return row;
                }
            }
        }

        // Each player's totals at the end, or at the latest sample by --to.
        public IEnumerable<C3MatchRow> Stats(C3MatchFilters filters)
        {
            HashSet<int> players = Players(filters);
            long? to = filters.End?.Ticks(TicksPerSecond);
            Dictionary<uint, C3StatisticsState> states = Statistics().ToDictionary(state => state.Slot);
            C3SidTable table = Sids();
            foreach (C3MatchFilePlayer player in Meta.players.Where(player => players.Contains(player.slot)))
            {
                var row = new C3MatchRow().Add("player", player.slot).Add("name", player.name).Add("nation", player.country)
                    .Add("team", player.team).Add("result", C3MatchActions.Name(player.result));
                if (!states.TryGetValue((uint)player.slot, out C3StatisticsState state) || state.History.Length == 0)
                {
                    row.Add("out_at", null).Add("tick", null).Add("time", null);
                    foreach (string name in new[] { "score", "army", "population", "peasants", "buildings", "kills", "losses",
                                 "stock", "gathered", "upgrades", "resources", "units" })
                        row.Add(name, null);
                    yield return row;
                    continue;
                }
                bool finished = (state.Parts & C3StatisticsParts.Finished) != 0;
                C3StatisticsPoint[] history = state.History;
                C3StatisticsPoint point = to is { } end ? history.LastOrDefault(item => (long)item.Tick <= end) : history[^1];
                bool before = to is { } limit && history.All(item => (long)item.Tick > limit);
                long tick = before ? 0 : (long)point.Tick;
                row.Add("out_at", finished ? Time((long)state.FinishedTick) : null).Add("tick", before ? null : tick)
                    .Add("time", before ? null : Time(tick));
                Values(row, state, before ? default : point, before ? -1 : tick, AllSeries);
                bool atEnd = to == null;
                row.Add("resources", atEnd ? Totals(state) : null);
                row.Add("units", atEnd
                    ? state.Units.Select(unit => new C3MatchRow().Add("unit", Definition(table, unit.Definition))
                        .Add("built", unit.Built).Add("lost", unit.Lost).Add("killed", unit.Killed)).ToArray()
                    : null);
                yield return row;
            }
        }

        // The file's screenshots and minimap backgrounds, each written into
        // the folder as <id>-<kind>.png.
        public IEnumerable<C3MatchRow> Images(C3MatchFilters filters, string folder)
        {
            HashSet<int> players = Players(filters);
            (long from, long to) = Range(filters);
            var rows = new List<C3MatchRow>();
            using Decompressor decompressor = C3MatchContainer.NewDecompressor();
            db.Scan("SELECT id,kind,tick,player_slot,raw_size,data FROM images ORDER BY tick,id", row =>
            {
                long id = row.GetInt64(0), tick = row.GetInt64(2), slot = row.GetInt64(3);
                if (tick < from || tick > to || filters.Players.Count != 0 && !players.Contains((int)slot)) return;
                string kind = row.GetString(1);
                string path = System.IO.Path.Combine(folder, $"{id.ToString(CultureInfo.InvariantCulture)}-{kind}.png");
                File.WriteAllBytes(path, C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(5), row.GetInt64(4)));
                rows.Add(new C3MatchRow().Add("tick", tick).Add("time", Time(tick)).Add("player", slot).Add("id", id)
                    .Add("image", kind).Add("bytes", row.GetInt64(4)).Add("path", path));
            });
            return rows;
        }

        private void Values(C3MatchRow row, C3StatisticsState state, C3StatisticsPoint point, long tick,
            IReadOnlyList<string> series)
        {
            bool none = tick < 0;
            foreach (string name in AllSeries.Where(series.Contains))
            {
                switch (name)
                {
                    case "score":
                        row.Add("score", none ? null : point.Score);
                        break;
                    case "army":
                        row.Add("army", none ? null : point.Army);
                        break;
                    case "units":
                        row.Add("population", none ? null : point.Population).Add("peasants", none ? null : point.Gauges.Peasants)
                            .Add("buildings", none ? null : point.Gauges.Buildings);
                        break;
                    case "kills":
                        row.Add("kills", none ? null : point.Kills).Add("losses", none ? null : point.Losses);
                        break;
                    case "resources":
                        row.Add("stock", none ? null : Resources(point.Gauges.Stock))
                            .Add("gathered", none ? null : Resources(point.Counters.Gathered));
                        break;
                    case "upgrades":
                        row.Add("upgrades", none ? null : state.Upgrades.Count(upgrade => (long)upgrade.Tick <= tick));
                        break;
                }
            }
        }

        private static C3MatchRow Resources(C3StatisticsResources resources)
        {
            var row = new C3MatchRow();
            for (int kind = 0; kind < C3PlayerStatistics.ResourceKindCount; kind++)
                row.Add(C3MatchActions.Name((C3ResourceKind)kind), resources[(C3ResourceKind)kind]);
            return row;
        }

        private static C3MatchRow Totals(C3StatisticsState state)
        {
            var row = new C3MatchRow();
            for (int category = 1; category < C3PlayerStatistics.ResourceCategoryCount; category++)
            {
                var kinds = new C3MatchRow();
                for (int kind = 0; kind < C3PlayerStatistics.ResourceKindCount; kind++)
                    kinds.Add(C3MatchActions.Name((C3ResourceKind)kind),
                        state.Totals[(category - 1) * C3PlayerStatistics.ResourceKindCount + kind]);
                row.Add(C3MatchActions.Name((C3ResourceStatistic)category), kinds);
            }
            return row;
        }

        // Each player's latest statistics, in slot order.
        private IReadOnlyList<C3StatisticsState> Statistics()
        {
            if (statistics != null) return statistics;
            var (_, payloads, table, _) = C3MatchStatisticsEntries.ReadFile(Path);
            sids = table;
            var states = new List<C3StatisticsState>(payloads.Count);
            foreach (byte[] payload in payloads)
            {
                var reader = new C3WireReader(payload);
                C3StatisticsState state = C3StatisticsState.Unmarshal(ref reader);
                reader.EnsureComplete();
                if (!state.Full) throw new InvalidDataException("The match statistics hold no full history.");
                states.Add(state);
            }
            return statistics = states.OrderBy(state => state.Slot).ToList();
        }

        private C3SidTable Sids()
        {
            Statistics();
            return sids ??= C3SidTables.Read(db);
        }

        private static string Definition(C3SidTable sids, C3NationUnitIndex index) =>
            index.IsResolved && index.Value <= sids.Definitions.Count
                ? sids.Definitions[index.BlobArrayIndex - 1].ToString()
                : throw new InvalidDataException("The statistics name a unit the file does not number.");

        private List<Event> ReadEvents()
        {
            var list = new List<Event>();
            var catalogs = new C3WorldCatalogs(C3SidTables.Read(db));
            db.Scan("SELECT tick,slot,bot,kind,outcome,reason,protocol,body FROM actions ORDER BY seq", row =>
            {
                long tick = row.GetInt64(0), kind = row.GetInt64(3), protocol = row.GetInt64(6);
                byte[] body = row.GetFieldValue<byte[]>(7);
                IReadOnlyList<(string Name, object Value)>? fields = null;
                bool known = kind is >= 0 and <= byte.MaxValue && Enum.IsDefined(typeof(C3ActionKind), (byte)kind);
                if (protocol != C3NetworkProtocol.Version)
                {
                    otherProtocol++;
                    otherProtocols.Add(protocol);
                }
                else if (known)
                {
                    try { fields = C3MatchActions.Read((C3ActionKind)kind, body, catalogs); }
                    catch (C3WireFormatException) { unread++; }
                }
                object? Field(string name) => fields?.FirstOrDefault(field => field.Name == name).Value;
                object? Code<T>(long value) where T : struct, Enum =>
                    value is >= 0 and <= byte.MaxValue && Enum.IsDefined(typeof(T), (byte)value)
                        ? C3MatchActions.Name((T)(object)(byte)value)
                        : value;
                object? reason = row.GetInt64(5) == 0 ? null : Code<C3ActionReason>(row.GetInt64(5));
                var item = new Event(tick, (int)row.GetInt64(1));
                if (known && (C3ActionKind)kind == C3ActionKind.Chat)
                {
                    item.Kind = "chat";
                    item.Fields.Add("bot", row.GetInt64(2) != 0).Add("allies", Field("allies"))
                        .Add("outcome", Code<C3ActionOutcome>(row.GetInt64(4))).Add("reason", reason).Add("text", Field("text"));
                }
                else
                {
                    item.Kind = "action";
                    item.Action = known ? C3MatchActions.Name((C3ActionKind)kind) : kind.ToString(CultureInfo.InvariantCulture);
                    item.Fields.Add("action", item.Action).Add("bot", row.GetInt64(2) != 0)
                        .Add("outcome", Code<C3ActionOutcome>(row.GetInt64(4))).Add("reason", reason).Add("fields", fields);
                }
                list.Add(item);
            });

            IReadOnlyList<C3StatisticsState> states = Statistics();
            C3SidTable table = Sids();
            foreach (C3StatisticsState state in states)
            foreach (C3StatisticsUpgradeRow upgrade in state.Upgrades)
            {
                if (upgrade.Research.Position >= table.Research.Count)
                    throw new InvalidDataException("The statistics name research the file does not number.");
                var item = new Event((long)upgrade.Tick, (int)state.Slot) { Kind = "upgrade" };
                item.Fields.Add("research", table.Research[(int)upgrade.Research.Position].ToString())
                    .Add("host", Definition(table, upgrade.Host));
                list.Add(item);
            }
            foreach (C3StatisticsState state in states.Where(state => (state.Parts & C3StatisticsParts.Finished) != 0))
            {
                var item = new Event((long)state.FinishedTick, (int)state.Slot) { Kind = "result" };
                item.Fields.Add("result", C3MatchActions.Name(state.Result));
                list.Add(item);
            }

            db.Scan("SELECT tick,slot,kind,fields FROM bot_events ORDER BY seq", row =>
            {
                string fields = row.GetString(3);
                JToken parsed;
                try { parsed = JToken.Parse(fields); }
                catch (JsonReaderException) { parsed = new JValue(fields); }
                var item = new Event(row.GetInt64(0), (int)row.GetInt64(1)) { Kind = "bot" };
                item.Fields.Add("event", row.GetString(2)).Add("fields", parsed);
                list.Add(item);
            });
            db.Scan("SELECT tick,slot,turn,level,text FROM bot_log ORDER BY seq", row =>
            {
                var item = new Event(row.GetInt64(0), (int)row.GetInt64(1)) { Kind = "bot_log" };
                item.Fields.Add("turn", row.GetInt64(2)).Add("level", row.GetString(3)).Add("text", row.GetString(4));
                list.Add(item);
            });
            db.Scan("SELECT id,kind,tick,player_slot,raw_size FROM images ORDER BY id", row =>
            {
                var item = new Event(row.GetInt64(2), (int)row.GetInt64(3)) { Kind = "image" };
                item.Fields.Add("id", row.GetInt64(0)).Add("image", row.GetString(1)).Add("bytes", row.GetInt64(4));
                list.Add(item);
            });
            // A stable sort: at one tick the sources keep the order above.
            return list.OrderBy(item => item.Tick).ToList();
        }

        private sealed class Event
        {
            public Event(long tick, int player)
            {
                Tick = tick;
                Player = player;
            }

            public long Tick { get; }
            public int Player { get; }
            public string Kind { get; set; } = string.Empty;
            public string? Action { get; set; }
            public C3MatchRow Fields { get; } = new();
        }
    }
}
