// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using Unity.Entities;

namespace C3World
{
    // Gathered, Mined and Fished together make the screen's Gathered row.
    public enum C3ResourceStatistic : byte
    {
        None, Gathered, Mined, Fished, Bought, Sold, Units, Buildings, MineUpgrades,
        Upgrades, Upkeep, Sent, Received
    }

    public enum C3StatisticsSeries : byte { Population, Score, Army, Gathered, Stock, Kills, Losses, Peasants, Buildings }

    public readonly struct C3StatisticsResources
    {
        public C3StatisticsResources(long food, long wood, long stone, long gold, long iron, long coal)
        {
            Food = food;
            Wood = wood;
            Stone = stone;
            Gold = gold;
            Iron = iron;
            Coal = coal;
        }

        private readonly long Food, Wood, Stone, Gold, Iron, Coal;
        public long Total => Food + Wood + Stone + Gold + Iron + Coal;
        public long this[C3ResourceKind kind] => kind switch
        {
            C3ResourceKind.Food => Food,
            C3ResourceKind.Wood => Wood,
            C3ResourceKind.Stone => Stone,
            C3ResourceKind.Gold => Gold,
            C3ResourceKind.Iron => Iron,
            C3ResourceKind.Coal => Coal,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    public readonly struct C3StatisticsCounters
    {
        public C3StatisticsCounters(C3StatisticsResources gathered, int kills, int losses)
        {
            Gathered = gathered;
            Kills = kills;
            Losses = losses;
        }

        public C3StatisticsResources Gathered { get; }
        public int Kills { get; }
        public int Losses { get; }
    }

    public readonly struct C3StatisticsGauges
    {
        public C3StatisticsGauges(int population, int army, int peasants, C3StatisticsResources stock, int score,
            int buildings)
        {
            Population = population;
            Army = army;
            Peasants = peasants;
            Stock = stock;
            Score = score;
            Buildings = buildings;
        }

        public int Population { get; }
        public int Army { get; }
        public int Peasants { get; }
        public C3StatisticsResources Stock { get; }
        public int Score { get; }
        public int Buildings { get; }
    }

    public enum C3StatisticsEventKind : byte { Upgrade, Century, Defeated, Surrendered, Victorious }

    public readonly struct C3StatisticsEvent
    {
        internal C3StatisticsEvent(ulong tick, C3StatisticsEventKind kind, C3StatisticsUpgrade? upgrade = null)
        {
            Tick = tick;
            Kind = kind;
            Upgrade = upgrade;
        }

        public ulong Tick { get; }
        public C3StatisticsEventKind Kind { get; }
        public C3StatisticsUpgrade? Upgrade { get; }
    }

    public readonly struct C3UnitStatistics
    {
        public C3UnitStatistics(int built, int lost, int killed = 0)
        {
            Built = built;
            Lost = lost;
            Killed = killed;
        }
        public int Built { get; }
        public int Lost { get; }
        // Enemy objects killed by units of this type.
        public int Killed { get; }
    }

    public readonly struct C3StatisticsPoint
    {
        public ulong Tick { get; }
        public C3StatisticsCounters Counters { get; }
        public C3StatisticsGauges Gauges { get; }

        public C3StatisticsPoint(ulong tick, int population, int score, int army = 0, int gathered = 0,
            int stock = 0, int kills = 0, int losses = 0) : this(tick,
            new C3StatisticsCounters(new C3StatisticsResources(gathered, 0, 0, 0, 0, 0), kills, losses),
            new C3StatisticsGauges(population, army, 0, new C3StatisticsResources(stock, 0, 0, 0, 0, 0), score, 0))
        {
        }

        public C3StatisticsPoint(ulong tick, C3StatisticsCounters counters, C3StatisticsGauges gauges)
        {
            Tick = tick;
            Counters = counters;
            Gauges = gauges;
        }

        public int Population => Gauges.Population;
        public int Score => Gauges.Score;
        public int Army => Gauges.Army;
        public long Gathered => Counters.Gathered.Total;
        public int Stock => (int)Math.Min(int.MaxValue, Gauges.Stock.Total);
        public int Kills => Counters.Kills;
        public int Losses => Counters.Losses;

        public int this[C3StatisticsSeries series] => series switch
        {
            C3StatisticsSeries.Population => Population,
            C3StatisticsSeries.Score => Score,
            C3StatisticsSeries.Army => Army,
            C3StatisticsSeries.Gathered => (int)Math.Min(int.MaxValue, Gathered),
            C3StatisticsSeries.Stock => Stock,
            C3StatisticsSeries.Kills => Kills,
            C3StatisticsSeries.Losses => Losses,
            C3StatisticsSeries.Peasants => Gauges.Peasants,
            C3StatisticsSeries.Buildings => Gauges.Buildings,
            _ => throw new ArgumentOutOfRangeException(nameof(series))
        };
    }

    public readonly struct C3StatisticsUpgrade
    {
        public C3StatisticsUpgrade(C3ResearchId research, C3NationUnitId host, ulong tick, bool century = false)
        {
            Research = research;
            Host = host;
            Tick = tick;
            Century = century;
        }
        public C3ResearchId Research { get; }
        // The building type it was researched in.
        public C3NationUnitId Host { get; }
        public ulong Tick { get; }
        public bool Century { get; }
    }

    // Mutable match state, owned by the authority. No entity scan is needed:
    // payments and lifecycle transitions update it, sampling reads player totals.
    public sealed class C3PlayerStatistics
    {
        public const int SampleSeconds = 5;
        // Five-second samples cover more than eleven hours before history
        // starts halving; memory and wire size stay bounded beyond that.
        public const int MaximumHistory = 8192;
        public const int MaximumUpgrades = 4096;
        internal const int ResourceCategoryCount = 13;
        internal const int ResourceKindCount = 6;
        private readonly long[,] resources = new long[ResourceCategoryCount, ResourceKindCount];
        private readonly Dictionary<C3NationUnitId, C3UnitStatistics> units = new();
        private readonly List<C3StatisticsPoint> history = new();
        private readonly List<C3StatisticsUpgrade> upgrades = new();
        public uint Revision { get; private set; }
        // Bumped by every unit table change, so a delta can leave the table out.
        public uint UnitsRevision { get; private set; }
        public ulong? FinishedTick { get; private set; }
        public C3PlayerResult Result { get; private set; }
        public ulong SampleInterval { get; private set; }
        public int Kills { get; private set; }
        public int Losses { get; private set; }
        public int Score { get; private set; }
        public int Population { get; private set; }
        public IReadOnlyDictionary<C3NationUnitId, C3UnitStatistics> Units => units;
        public IReadOnlyList<C3StatisticsPoint> History => history;
        public IReadOnlyList<C3StatisticsUpgrade> Upgrades => upgrades;
        public IEnumerable<C3StatisticsEvent> Events
        {
            get
            {
                foreach (C3StatisticsUpgrade upgrade in upgrades)
                    yield return new C3StatisticsEvent(upgrade.Tick,
                        upgrade.Century ? C3StatisticsEventKind.Century : C3StatisticsEventKind.Upgrade, upgrade);
                if (FinishedTick is { } tick)
                    yield return new C3StatisticsEvent(tick, Result switch
                    {
                        C3PlayerResult.Defeated => C3StatisticsEventKind.Defeated,
                        C3PlayerResult.Surrendered => C3StatisticsEventKind.Surrendered,
                        _ => C3StatisticsEventKind.Victorious
                    });
            }
        }
        public long Resource(C3ResourceStatistic category, C3ResourceKind kind) => resources[(int)category, (int)kind];

        public long Gathered(C3ResourceKind kind) =>
            Resource(C3ResourceStatistic.Gathered, kind) + Resource(C3ResourceStatistic.Mined, kind) +
            Resource(C3ResourceStatistic.Fished, kind);

        public long GatheredTotal()
        {
            long total = 0;
            for (int kind = 0; kind < ResourceKindCount; kind++) total += Gathered((C3ResourceKind)kind);
            return total;
        }

        public double GatheringRate(double tick, ulong windowTicks, ushort ticksPerSecond, C3ResourceKind? kind = null)
        {
            if (history.Count < 2 || windowTicks == 0) return 0;
            double end = Math.Min(tick, history[^1].Tick);
            ulong genesis = history[0].Tick;
            if (end < genesis) return 0;
            // At the first sample the trailing interval is empty. Its right-hand
            // limit is the slope of the first cumulative segment.
            if (end == genesis)
                return (Value(history[1]) - Value(history[0])) * (60d * ticksPerSecond / (history[1].Tick - genesis));
            double start = Math.Max(genesis, end - windowTicks);
            (long wholeStart, double fractionStart) = GatheredAt(start);
            (long wholeEnd, double fractionEnd) = GatheredAt(end);
            return (wholeEnd - wholeStart + fractionEnd - fractionStart) * (60d * ticksPerSecond / (end - start));

            long Value(C3StatisticsPoint point) =>
                kind is { } resource ? point.Counters.Gathered[resource] : point.Counters.Gathered.Total;

            (long Base, double Interpolation) GatheredAt(double at)
            {
                int low = 0, high = history.Count - 1;
                while (low + 1 < high)
                {
                    int middle = (low + high) / 2;
                    if (history[middle].Tick < at) low = middle;
                    else high = middle;
                }
                C3StatisticsPoint before = history[low], after = history[high];
                long first = Value(before);
                return (first, (Value(after) - first) * ((at - before.Tick) / (after.Tick - before.Tick)));
            }
        }

        public void ChangeResource(C3ResourceStatistic category, C3ResourceKind kind, long amount)
        {
            if (category == C3ResourceStatistic.None) throw new ArgumentException("A statistics resource source is required.", nameof(category));
            if (FinishedTick.HasValue || amount == 0) return;
            resources[(int)category, (int)kind] = checked(resources[(int)category, (int)kind] + amount);
            Revision = checked(Revision + 1);
        }

        public void RecordBuilt(C3NationUnitId id, int count = 1)
        {
            if (FinishedTick.HasValue) return;
            C3UnitStatistics previous = units.GetValueOrDefault(id);
            units[id] = new C3UnitStatistics(checked(previous.Built + count), previous.Lost, previous.Killed);
            UnitsRevision = checked(UnitsRevision + 1);
            Revision = checked(Revision + 1);
        }

        public void RecordLost(C3NationUnitId id)
        {
            if (FinishedTick.HasValue) return;
            C3UnitStatistics previous = units.GetValueOrDefault(id);
            units[id] = new C3UnitStatistics(previous.Built, checked(previous.Lost + 1), previous.Killed);
            UnitsRevision = checked(UnitsRevision + 1);
            Revision = checked(Revision + 1);
        }

        public void RecordKilled(C3NationUnitId killer)
        {
            if (FinishedTick.HasValue) return;
            C3UnitStatistics previous = units.GetValueOrDefault(killer);
            units[killer] = new C3UnitStatistics(previous.Built, previous.Lost, checked(previous.Killed + 1));
            UnitsRevision = checked(UnitsRevision + 1);
            Revision = checked(Revision + 1);
        }

        public void RecordUpgrade(C3ResearchId research, C3NationUnitId host, ulong tick, bool century = false)
        {
            if (FinishedTick.HasValue || upgrades.Count == MaximumUpgrades) return;
            upgrades.Add(new C3StatisticsUpgrade(research, host, tick, century));
            Revision = checked(Revision + 1);
        }

        // Whether Sample would add a history point; army and stock are only
        // read then.
        public bool Due(ulong tick, C3PlayerResult result) => !FinishedTick.HasValue &&
            (result != C3PlayerResult.Playing || history.Count == 0 || tick - history[^1].Tick >= SampleInterval);

        internal void Sample(ulong tick, ushort ticksPerSecond, C3PlayerEconomyState player, int army, long stock,
            C3PlayerResult result) =>
            Sample(tick, ticksPerSecond, player, new C3StatisticsGauges(player.Population, army,
                Math.Max(0, player.Population - army), new C3StatisticsResources(stock, 0, 0, 0, 0, 0), player.Score, 0), result);

        public void Sample(ulong tick, ushort ticksPerSecond, C3PlayerEconomyState player, C3StatisticsGauges gauges,
            C3PlayerResult result)
        {
            if (FinishedTick.HasValue) return;
            if (SampleInterval == 0) SampleInterval = (ulong)ticksPerSecond * SampleSeconds;
            bool finish = result != C3PlayerResult.Playing;
            bool summaryChanged = Kills != player.Kills || Losses != player.Losses ||
                Score != player.Score || Population != player.Population;
            Kills = player.Kills;
            Losses = player.Losses;
            Score = player.Score;
            Population = player.Population;
            if (summaryChanged) Revision = checked(Revision + 1);
            if (!finish && history.Count > 0 && tick - history[^1].Tick < SampleInterval) return;
            if (history.Count > 0 && history[^1].Tick == tick) history.RemoveAt(history.Count - 1);
            if (history.Count == MaximumHistory)
            {
                // Keep the genesis point, then halve old samples.
                int write = 1;
                C3StatisticsPoint newest = history[^1];
                for (int read = 2; read < history.Count; read += 2) history[write++] = history[read];
                history.RemoveRange(write, history.Count - write);
                history.Add(newest);
                SampleInterval = checked(SampleInterval * 2);
            }
            history.Add(new C3StatisticsPoint(tick, new C3StatisticsCounters(new C3StatisticsResources(
                Gathered(C3ResourceKind.Food), Gathered(C3ResourceKind.Wood), Gathered(C3ResourceKind.Stone),
                Gathered(C3ResourceKind.Gold), Gathered(C3ResourceKind.Iron), Gathered(C3ResourceKind.Coal)), Kills, Losses), gauges));
            if (finish)
            {
                FinishedTick = tick;
                Result = result;
            }
            Revision = checked(Revision + 1);
        }

        // A continued match's statistics, as its world snapshot saved them.
        internal void Restore(C3PlayerStatistics saved) =>
            Restore(saved.Revision, saved.FinishedTick, saved.Result, saved.SampleInterval, saved.Kills, saved.Losses,
                saved.Score, saved.Population, saved.resources, saved.units, saved.history, saved.upgrades);

        public static C3StatisticsGauges Gauges(C3PlayerEconomyState player, C3NationUnitCatalog definitions,
            in C3PlayerResourceLedger ledger)
        {
            int peasants = 0, buildings = 0;
            foreach (var count in player.ObjectCounts)
            {
                if (!definitions.TryGet(count.Key, out C3NationUnit? definition)) continue;
                if (definition.Definition.Building) buildings += count.Value.Completed;
                else if (IsPeasant(definition)) peasants += count.Value.Completed;
            }
            return new C3StatisticsGauges(player.Population, Math.Max(0, player.Population - peasants), peasants,
                new C3StatisticsResources(ledger.Food, ledger.Wood, ledger.Stone, ledger.Gold, ledger.Iron, ledger.Coal),
                player.Score, buildings);
        }

        public static int Army(C3PlayerEconomyState player, C3NationUnitCatalog definitions) =>
            Gauges(player, definitions, default).Army;

        public static bool IsPeasant(C3NationUnit definition) =>
            !definition.Definition.Building && definition.Definition.Gathering != null && definition.Definition.Medium == C3ObjectMedium.Land;

        internal void ClearFinished()
        {
            FinishedTick = null;
            Result = C3PlayerResult.Playing;
        }

        internal void Restore(uint revision, ulong? finished, C3PlayerResult result, ulong interval, int kills,
            int losses, int score, int population, long[,] resourceTotals,
            IEnumerable<KeyValuePair<C3NationUnitId, C3UnitStatistics>> rows,
            IEnumerable<C3StatisticsPoint> points, IEnumerable<C3StatisticsUpgrade> researched)
        {
            Revision = revision;
            FinishedTick = finished;
            Result = result;
            SampleInterval = interval;
            Kills = kills;
            Losses = losses;
            Score = score;
            Population = population;
            Array.Copy(resourceTotals, resources, resources.Length);
            units.Clear();
            foreach (var row in rows) units.Add(row.Key, row.Value);
            history.Clear();
            history.AddRange(points);
            upgrades.Clear();
            upgrades.AddRange(researched);
        }
    }

    public sealed class C3MatchStatistics
    {
        public readonly Dictionary<uint, C3PlayerStatistics> Players = new();
        public ushort TicksPerSecond;
        public uint Revision;
    }
}
