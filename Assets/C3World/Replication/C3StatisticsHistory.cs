// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;

namespace C3World
{
    [C3SnapshotRow("statistics-sample-byte")]
    internal struct C3StatisticsSampleByte
    {
        public byte Value;
    }

    internal static class C3StatisticsHistory
    {
        private const int Counters = C3PlayerStatistics.ResourceKindCount + 2;
        private const int Columns = Counters + 5 + C3PlayerStatistics.ResourceKindCount;
        public const int MaximumBytes = 2 + C3PlayerStatistics.MaximumHistory * (1 + Columns) * 10;

        public static byte[] Encode(IReadOnlyList<C3StatisticsPoint> history)
        {
            if (history.Count == 0) return Array.Empty<byte>();
            var writer = new C3WireWriter(256, Allocator.Persistent);
            try
            {
                writer.WriteVarUInt32((uint)history.Count);
                ulong previousTick = 0;
                foreach (C3StatisticsPoint point in history)
                {
                    writer.WriteVarUInt64(point.Tick - previousTick);
                    previousTick = point.Tick;
                }
                for (int column = 0; column < Columns; column++)
                {
                    long previous = 0;
                    foreach (C3StatisticsPoint point in history)
                    {
                        long value = Column(point, column);
                        if (column < Counters) writer.WriteVarUInt64(checked((ulong)(value - previous)));
                        else writer.WriteVarInt64(value - previous);
                        previous = value;
                    }
                }
                return writer.AsSpan().ToArray();
            }
            finally { writer.Dispose(); }
        }

        public static C3StatisticsPoint[] Decode(ReadOnlySpan<byte> bytes, int limit)
        {
            if (bytes.IsEmpty) return Array.Empty<C3StatisticsPoint>();
            var reader = new C3WireReader(bytes);
            uint count = reader.ReadVarUInt32();
            if (count == 0 || count > limit || count * (Columns + 1) > reader.RemainingBytes)
                throw new C3WireFormatException("The statistics history length is invalid.");
            var ticks = new ulong[count];
            ulong tick = 0;
            for (int sample = 0; sample < ticks.Length; sample++)
            {
                ulong delta = reader.ReadVarUInt64();
                if (delta > ulong.MaxValue - tick || sample > 0 && delta == 0)
                    throw new C3WireFormatException("The statistics history ticks are invalid.");
                ticks[sample] = tick += delta;
            }
            var values = new long[ticks.Length * Columns];
            try
            {
                for (int column = 0; column < Columns; column++)
                {
                    long value = 0;
                    for (int sample = 0; sample < ticks.Length; sample++)
                    {
                        long delta = column < Counters ? checked((long)reader.ReadVarUInt64()) : reader.ReadVarInt64();
                        value = checked(value + delta);
                        if (value < 0 || column >= C3PlayerStatistics.ResourceKindCount && column < Counters + 5 && value > int.MaxValue)
                            throw new C3WireFormatException("A statistics sample is out of range.");
                        values[sample * Columns + column] = value;
                    }
                }
                reader.EnsureComplete();
                var history = new C3StatisticsPoint[count];
                for (int sample = 0; sample < history.Length; sample++)
                {
                    ReadOnlySpan<long> row = values.AsSpan(sample * Columns, Columns);
                    var counters = new C3StatisticsCounters(Resources(row), (int)row[6], (int)row[7]);
                    var gauges = new C3StatisticsGauges((int)row[8], (int)row[9], (int)row[10],
                        Resources(row.Slice(13)), (int)row[11], (int)row[12]);
                    history[sample] = new C3StatisticsPoint(ticks[sample], counters, gauges);
                }
                return history;
            }
            catch (OverflowException)
            {
                throw new C3WireFormatException("A statistics sample overflows its column.");
            }
        }

        private static C3StatisticsResources Resources(ReadOnlySpan<long> row)
        {
            _ = checked(row[0] + row[1] + row[2] + row[3] + row[4] + row[5]);
            return new C3StatisticsResources(row[0], row[1], row[2], row[3], row[4], row[5]);
        }

        private static long Column(C3StatisticsPoint point, int column) => column switch
        {
            < 6 => point.Counters.Gathered[(C3ResourceKind)column],
            6 => point.Counters.Kills,
            7 => point.Counters.Losses,
            8 => point.Gauges.Population,
            9 => point.Gauges.Army,
            10 => point.Gauges.Peasants,
            11 => point.Gauges.Score,
            12 => point.Gauges.Buildings,
            _ => point.Gauges.Stock[(C3ResourceKind)(column - 13)]
        };
    }
}
