// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using Unity.Collections;

namespace C3World
{
    [Flags]
    internal enum C3StatisticsParts : byte
    {
        None = 0,
        // A baseline: the whole history, the unit table and the upgrade log.
        Full = 1,
        Finished = 2,
        Units = 4,
        Upgrades = 8
    }

    // One player's statistics as a StatisticsState packet carries them;
    // generated codec (C3WireTypes). A delta carries the latest history
    // point and leaves out the unit table or upgrade log when the receiver
    // already holds them.
    internal partial struct C3StatisticsState
    {
        public const int MaximumUnits = 1 << 16;

        // Every C3ResourceStatistic but None, by C3ResourceKind.
        public const int Resources = (C3PlayerStatistics.ResourceCategoryCount - 1) * C3PlayerStatistics.ResourceKindCount;

        public uint Slot;
        public ushort TicksPerSecond;
        public C3StatisticsParts Parts;
        public ulong SampleInterval;
        [C3WireRows(C3StatisticsHistory.MaximumBytes)]
        public byte[] HistoryBytes;
        [C3Wire(C3WireEncoding.None)]
        private C3StatisticsPoint[]? decodedHistory;
        public uint Revision;
        [C3WireGroup(nameof(Parts), (ulong)C3StatisticsParts.Finished)]
        public ulong FinishedTick;
        [C3WireGroup(nameof(Parts), (ulong)C3StatisticsParts.Finished)]
        public C3PlayerResult Result;
        [C3Wire(C3WireEncoding.Var)] public int Kills;
        [C3Wire(C3WireEncoding.Var)] public int Losses;
        [C3Wire(C3WireEncoding.Var)] public int Score;
        [C3Wire(C3WireEncoding.Var)] public int Population;
        // Refunds after a price change can leave a category below zero.
        [C3Wire(C3WireEncoding.ZigZag), C3WireRows(Resources)]
        public long[] Totals;
        [C3WireGroup(nameof(Parts), (ulong)C3StatisticsParts.Units), C3WireRows(MaximumUnits)]
        public C3StatisticsUnit[] Units;
        [C3WireGroup(nameof(Parts), (ulong)C3StatisticsParts.Upgrades), C3WireRows(C3PlayerStatistics.MaximumUpgrades)]
        public C3StatisticsUpgradeRow[] Upgrades;

        public readonly bool Full => (Parts & C3StatisticsParts.Full) != 0;

        public C3StatisticsPoint[] History
        {
            readonly get => decodedHistory ?? C3StatisticsHistory.Decode(HistoryBytes, Full ? C3PlayerStatistics.MaximumHistory : 1);
            set
            {
                decodedHistory = value;
                HistoryBytes = C3StatisticsHistory.Encode(value);
            }
        }

        partial void Unmarshalled()
        {
            decodedHistory = History;
            Validate();
        }

        // What every statistics state holds, decoded or restored.
        public readonly void Validate()
        {
            const C3StatisticsParts Baseline = C3StatisticsParts.Full | C3StatisticsParts.Units | C3StatisticsParts.Upgrades;
            C3StatisticsPoint[] history = History;
            bool invalid = Slot is < 1 or > C3ControlSet.MaximumSlot || TicksPerSecond == 0 || SampleInterval == 0 ||
                Full && (Parts & Baseline) != Baseline || history.Length > (Full ? C3PlayerStatistics.MaximumHistory : 1) ||
                Totals.Length != Resources || Units.Length > MaximumUnits ||
                Upgrades.Length > C3PlayerStatistics.MaximumUpgrades ||
                (Parts & C3StatisticsParts.Finished) != 0 && Result == C3PlayerResult.Playing;
            for (int index = 1; !invalid && index < history.Length; index++)
                invalid = history[index].Tick <= history[index - 1].Tick;
            for (int index = 1; !invalid && index < Upgrades.Length; index++)
                invalid = Upgrades[index].Tick < Upgrades[index - 1].Tick;
            if (invalid) throw new C3WireFormatException("The statistics state is invalid.");
        }
    }

    [C3SnapshotRow("statistics-unit")]
    internal struct C3StatisticsUnit
    {
        public C3NationUnitIndex Definition;
        [C3Wire(C3WireEncoding.Var)] public int Built;
        [C3Wire(C3WireEncoding.Var)] public int Lost;
        [C3Wire(C3WireEncoding.Var)] public int Killed;
    }

    [C3SnapshotRow("statistics-upgrade")]
    internal struct C3StatisticsUpgradeRow
    {
        public C3ResearchIndex Research;
        public C3NationUnitIndex Host;
        public ulong Tick;
    }

    internal static class C3StatisticsCodec
    {
        public static void Marshal(uint slot, ushort ticksPerSecond, C3PlayerStatistics statistics,
            C3WorldCatalogs catalogs, ref C3WireWriter writer, bool fullHistory = true, bool units = true,
            bool upgrades = true) =>
            State(slot, ticksPerSecond, statistics, catalogs, fullHistory, units, upgrades).Marshal(ref writer);

        public static C3StatisticsState State(uint slot, ushort ticksPerSecond, C3PlayerStatistics statistics,
            C3WorldCatalogs catalogs, bool fullHistory = true, bool units = true, bool upgrades = true)
        {
            units |= fullHistory;
            upgrades |= fullHistory;
            C3StatisticsState state = new()
            {
                Slot = slot,
                TicksPerSecond = ticksPerSecond,
                Parts = (fullHistory ? C3StatisticsParts.Full : 0) |
                    (statistics.FinishedTick.HasValue ? C3StatisticsParts.Finished : 0) |
                    (units ? C3StatisticsParts.Units : 0) | (upgrades ? C3StatisticsParts.Upgrades : 0),
                SampleInterval = statistics.SampleInterval,
                Revision = statistics.Revision,
                FinishedTick = statistics.FinishedTick.GetValueOrDefault(),
                Result = statistics.FinishedTick.HasValue ? statistics.Result : C3PlayerResult.Playing,
                Kills = Math.Max(0, statistics.Kills),
                Losses = Math.Max(0, statistics.Losses),
                Score = Math.Max(0, statistics.Score),
                Population = Math.Max(0, statistics.Population),
                Units = Array.Empty<C3StatisticsUnit>(),
                Upgrades = Array.Empty<C3StatisticsUpgradeRow>()
            };
            int from = fullHistory ? 0 : Math.Max(0, statistics.History.Count - 1);
            state.History = statistics.History.Skip(from).ToArray();
            state.Totals = new long[C3StatisticsState.Resources];
            for (int at = 0; at < state.Totals.Length; at++)
                state.Totals[at] = statistics.Resource((C3ResourceStatistic)(at / C3PlayerStatistics.ResourceKindCount + 1),
                    (C3ResourceKind)(at % C3PlayerStatistics.ResourceKindCount));
            if (units)
            {
                state.Units = new C3StatisticsUnit[statistics.Units.Count];
                int at = 0;
                foreach (var row in statistics.Units)
                {
                    state.Units[at++] = new C3StatisticsUnit
                    {
                        Definition = C3CatalogWire.Index(catalogs, row.Key),
                        Built = Math.Max(0, row.Value.Built),
                        Lost = Math.Max(0, row.Value.Lost),
                        Killed = Math.Max(0, row.Value.Killed)
                    };
                }
            }

            if (upgrades)
            {
                state.Upgrades = new C3StatisticsUpgradeRow[statistics.Upgrades.Count];
                for (int index = 0; index < state.Upgrades.Length; index++)
                {
                    C3StatisticsUpgrade upgrade = statistics.Upgrades[index];
                    state.Upgrades[index] = new C3StatisticsUpgradeRow
                    {
                        Research = C3ResearchIndex.FromPosition(catalogs.Match.ResearchIndex(upgrade.Research)),
                        Host = C3CatalogWire.Index(catalogs, upgrade.Host),
                        Tick = upgrade.Tick
                    };
                }
            }

            return state;
        }

        public static (uint Slot, ushort TicksPerSecond, C3PlayerStatistics Statistics) Unmarshal(
            ref C3WireReader reader, C3WorldCatalogs catalogs, C3PlayerStatistics? previous = null)
        {
            C3StatisticsState state = C3StatisticsState.Unmarshal(ref reader);
            reader.EnsureComplete();
            return Apply(state, catalogs, previous);
        }

        // The statistics a state describes, a delta over previous.
        public static (uint Slot, ushort TicksPerSecond, C3PlayerStatistics Statistics) Apply(
            in C3StatisticsState state, C3WorldCatalogs catalogs, C3PlayerStatistics? previous = null)
        {
            state.Validate();
            C3StatisticsPoint[] history = state.History;
            List<C3StatisticsPoint> points;
            if (state.Full)
            {
                points = new List<C3StatisticsPoint>(history);
            }
            else
            {
                if (previous == null || previous.SampleInterval != state.SampleInterval)
                    throw new C3WireFormatException("Statistics delta has no matching history baseline.");
                points = new List<C3StatisticsPoint>(previous.History);
                foreach (C3StatisticsPoint point in history) Append(points, point);
            }

            if (points.Count > C3PlayerStatistics.MaximumHistory)
                throw new C3WireFormatException("Statistics delta exceeds history capacity.");
            ulong? finished = (state.Parts & C3StatisticsParts.Finished) != 0 ? state.FinishedTick : null;
            if (finished.HasValue && (points.Count == 0 || points[^1].Tick != finished.Value))
                throw new C3WireFormatException("Invalid statistics final point.");
            var totals = new long[C3PlayerStatistics.ResourceCategoryCount, C3PlayerStatistics.ResourceKindCount];
            for (int at = 0; at < state.Totals.Length; at++)
                totals[at / C3PlayerStatistics.ResourceKindCount + 1, at % C3PlayerStatistics.ResourceKindCount] = state.Totals[at];
            IEnumerable<KeyValuePair<C3NationUnitId, C3UnitStatistics>> rows = previous?.Units ??
                new Dictionary<C3NationUnitId, C3UnitStatistics>();
            if ((state.Parts & C3StatisticsParts.Units) != 0)
            {
                if (state.Units.Length != 0 && state.Units.Length > catalogs.NationUnits.Count)
                    throw new C3WireFormatException("Statistics unit collection exceeds the catalog.");
                var read = new Dictionary<C3NationUnitId, C3UnitStatistics>(state.Units.Length);
                foreach (C3StatisticsUnit unit in state.Units)
                {
                    if (!read.TryAdd(C3CatalogWire.Object(catalogs, unit.Definition),
                            new C3UnitStatistics(unit.Built, unit.Lost, unit.Killed)))
                        throw new C3WireFormatException("Duplicate statistics unit.");
                }

                rows = read;
            }

            IEnumerable<C3StatisticsUpgrade> upgrades = previous?.Upgrades ?? Array.Empty<C3StatisticsUpgrade>();
            if ((state.Parts & C3StatisticsParts.Upgrades) != 0)
            {
                var read = new List<C3StatisticsUpgrade>(state.Upgrades.Length);
                foreach (C3StatisticsUpgradeRow upgrade in state.Upgrades)
                {
                    if (!upgrade.Research.IsResolved || upgrade.Research.Value > catalogs.Match.ResearchCount)
                        throw new C3WireFormatException("The research identity is unknown.");
                    C3ResearchId research = catalogs.Match.ResearchOrNone(upgrade.Research);
                    read.Add(new C3StatisticsUpgrade(research, C3CatalogWire.Object(catalogs, upgrade.Host),
                        upgrade.Tick, catalogs.Research.Centuries.Contains(research)));
                }

                upgrades = read;
            }

            var statistics = new C3PlayerStatistics();
            statistics.Restore(state.Revision, finished, finished.HasValue ? state.Result : C3PlayerResult.Playing,
                state.SampleInterval, state.Kills, state.Losses, state.Score, state.Population, totals, rows, points,
                upgrades);
            return (state.Slot, state.TicksPerSecond, statistics);
        }

        // Replay workers merge without loading gameplay catalogs, into a full
        // payload: the latest counters, and the unit table and upgrade log
        // from whichever of the two packets carries them.
        public static byte[] Merge(byte[]? previous, ReadOnlySpan<byte> payload)
        {
            C3WireReader reader = new(payload);
            C3StatisticsState latest = C3StatisticsState.Unmarshal(ref reader);
            reader.EnsureComplete();
            if (latest.Full) return payload.ToArray();
            if (previous == null) throw new C3WireFormatException("Statistics delta has no history baseline.");
            C3WireReader baseline = new(previous);
            C3StatisticsState held = C3StatisticsState.Unmarshal(ref baseline);
            baseline.EnsureComplete();
            if (latest.Slot != held.Slot || latest.TicksPerSecond != held.TicksPerSecond)
                throw new C3WireFormatException("Statistics delta has a different owner or clock.");
            if (held.SampleInterval != latest.SampleInterval)
                throw new C3WireFormatException("Statistics delta has no matching history baseline.");
            List<C3StatisticsPoint> samples = new(held.History);
            foreach (C3StatisticsPoint point in latest.History) Append(samples, point);
            if (samples.Count > C3PlayerStatistics.MaximumHistory)
                throw new C3WireFormatException("Statistics delta exceeds history capacity.");
            C3StatisticsState merged = latest;
            merged.Parts |= C3StatisticsParts.Full | C3StatisticsParts.Units | C3StatisticsParts.Upgrades;
            merged.History = samples.ToArray();
            if ((latest.Parts & C3StatisticsParts.Units) == 0) merged.Units = held.Units;
            if ((latest.Parts & C3StatisticsParts.Upgrades) == 0) merged.Upgrades = held.Upgrades;
            var writer = new C3WireWriter(payload.Length + previous.Length, Allocator.Persistent);
            try
            {
                merged.Marshal(ref writer);
                return writer.AsSpan().ToArray();
            }
            finally { writer.Dispose(); }
        }

        // The owner slot of a statistics payload, read without catalogs.
        public static uint Slot(ReadOnlySpan<byte> payload)
        {
            C3WireReader reader = new(payload);
            return reader.ReadVarUInt32();
        }

        // A delta's point after the held ones: one at the last tick replaces it.
        private static void Append(List<C3StatisticsPoint> points, C3StatisticsPoint point)
        {
            if (points.Count > 0 && point.Tick < points[^1].Tick)
                throw new C3WireFormatException("Statistics delta moves backwards.");
            if (points.Count > 0 && point.Tick == points[^1].Tick) points.RemoveAt(points.Count - 1);
            points.Add(point);
        }
    }

    // Recording and checkpoint workers retain the decoded history between
    // deltas; serializing it is needed only when a consumer writes it.
    internal sealed class C3StatisticsAccumulator
    {
        private C3StatisticsState? state;
        private readonly List<C3StatisticsPoint> history = new();

        public void Apply(ReadOnlySpan<byte> payload)
        {
            C3WireReader reader = new(payload);
            C3StatisticsState latest = C3StatisticsState.Unmarshal(ref reader);
            reader.EnsureComplete();
            if (latest.Full)
            {
                history.Clear();
                history.AddRange(latest.History);
                state = latest;
                return;
            }
            if (state is not { } held)
                throw new C3WireFormatException("Statistics delta has no history baseline.");
            if (latest.Slot != held.Slot || latest.TicksPerSecond != held.TicksPerSecond)
                throw new C3WireFormatException("Statistics delta has a different owner or clock.");
            if (held.SampleInterval != latest.SampleInterval)
                throw new C3WireFormatException("Statistics delta has no matching history baseline.");

            foreach (C3StatisticsPoint point in latest.History)
            {
                if (history.Count != 0 && point.Tick < history[^1].Tick)
                    throw new C3WireFormatException("Statistics delta moves backwards.");
                if (history.Count != 0 && point.Tick == history[^1].Tick)
                {
                    history[^1] = point;
                }
                else
                {
                    if (history.Count == C3PlayerStatistics.MaximumHistory)
                        throw new C3WireFormatException("Statistics delta exceeds history capacity.");
                    history.Add(point);
                }
            }
            if ((latest.Parts & C3StatisticsParts.Units) == 0) latest.Units = held.Units;
            if ((latest.Parts & C3StatisticsParts.Upgrades) == 0) latest.Upgrades = held.Upgrades;
            latest.Parts |= C3StatisticsParts.Full | C3StatisticsParts.Units | C3StatisticsParts.Upgrades;
            state = latest;
        }

        public void Marshal(ref C3WireWriter writer)
        {
            C3StatisticsState merged = state!.Value;
            merged.History = history.ToArray();
            merged.Marshal(ref writer);
        }

        public byte[] Encode()
        {
            var writer = new C3WireWriter(4096, Allocator.Persistent);
            try
            {
                Marshal(ref writer);
                return writer.AsSpan().ToArray();
            }
            finally { writer.Dispose(); }
        }
    }
}
