// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Entities;
using Unity.Profiling;

namespace C3Runtime
{
    // Compiles into the pinned Entities assembly through the adjacent asmref:
    // its tracing hooks surround updates without replacing the update loop.
    public sealed class C3SystemTimings : IDisposable
    {
        private static readonly ProfilerMarker BeforeMarker = new("C3.RuntimeProfile.Before");
        private static readonly ProfilerMarker AfterMarker = new("C3.RuntimeProfile.After");
        [C3ProcessShared("native tracing callbacks resolve their owner by world; Dispose removes it")]
        private static readonly Dictionary<ulong, C3SystemTimings> owners = new();
        private static readonly ComponentSystemGroup.SystemWrapperDelegate Before = BeforeUpdate;
        private static readonly ComponentSystemGroup.SystemWrapperDelegate After = AfterUpdate;
        private static readonly FunctionPointer<ComponentSystemGroup.SystemWrapperDelegate> BeforePointer =
            new(Marshal.GetFunctionPointerForDelegate(Before));
        private static readonly FunctionPointer<ComponentSystemGroup.SystemWrapperDelegate> AfterPointer =
            new(Marshal.GetFunctionPointerForDelegate(After));
        private readonly ulong world;
        private readonly List<ComponentSystemGroup> groups = new();
        private readonly Dictionary<SystemTypeIndex, Timing> timings = new();
        private bool collecting;
        private bool disposed;

        public C3SystemTimings(ComponentSystemGroup simulation, params ComponentSystemGroup[] additional)
        {
            world = simulation.World.SequenceNumber;
            owners.Add(world, this);
            try
            {
                Attach(simulation);
                foreach (ComponentSystemGroup group in additional)
                {
                    if (group.World.SequenceNumber != world) throw new ArgumentException("Timing groups must share a world.");
                    Attach(group);
                }
            }
            catch { Dispose(); throw; }
        }

        private void Attach(ComponentSystemGroup group)
        {
            if (groups.Contains(group)) return;
            if (group.OnUpdateBefore.IsCreated || group.OnUpdateAfter.IsCreated)
                throw new InvalidOperationException("Runtime profiling cannot replace existing Entities tracing hooks.");
            groups.Add(group);
            group.OnUpdateBefore = BeforePointer;
            group.OnUpdateAfter = AfterPointer;
            using (var systems = group.GetAllSystems())
                foreach (SystemHandle handle in systems) Find(group.World.Unmanaged.GetSystemTypeIndex(handle));
            foreach (ComponentSystemBase system in group.ManagedSystems)
                if (system is ComponentSystemGroup child) Attach(child);
        }

        private Timing Find(SystemTypeIndex type)
        {
            if (timings.TryGetValue(type, out Timing? timing)) return timing;
            Type system = TypeManager.GetSystemType(type);
            timing = new Timing(system.Name, typeof(ComponentSystemGroup).IsAssignableFrom(system));
            timings.Add(type, timing);
            return timing;
        }

        public void BeginTick() => collecting = true;

        public void EndTick(bool includeTelemetry = true)
        {
            collecting = false;
            foreach (Timing timing in timings.Values)
            {
                timing.Last = 0;
                if (!timing.Ran) continue;
                timing.Last = (double)timing.Tick * 1000d / Stopwatch.Frequency;
                timing.Record(timing.Last, includeTelemetry);
                timing.Tick = 0;
                timing.Ran = false;
            }
        }

        [AOT.MonoPInvokeCallback(typeof(ComponentSystemGroup.SystemWrapperDelegate))]
        private static void BeforeUpdate(SystemTypeIndex type, ref SystemState state)
        {
            using var scope = BeforeMarker.Auto();
            if (!owners.TryGetValue(state.WorldUnmanaged.SequenceNumber, out var active) || !active.collecting) return;
            Timing timing = active.Find(type);
            timing.Measuring = state.Enabled;
            if (!timing.Measuring) return;
            timing.Started = Stopwatch.GetTimestamp();
        }

        [AOT.MonoPInvokeCallback(typeof(ComponentSystemGroup.SystemWrapperDelegate))]
        private static void AfterUpdate(SystemTypeIndex type, ref SystemState state)
        {
            long ended = Stopwatch.GetTimestamp();
            using var scope = AfterMarker.Auto();
            if (!owners.TryGetValue(state.WorldUnmanaged.SequenceNumber, out var active) || !active.collecting) return;
            Timing timing = active.timings[type];
            if (!timing.Measuring) return;
            timing.Measuring = false;
            timing.Tick += ended - timing.Started;
            timing.Ran = true;
        }

        // The window's costliest systems by their p99 tick, as
        // "name=p50/p99" in ms; starts the next window.
        public string TopAndReset(int ticks)
        {
            string top = ticks == 0 ? string.Empty : string.Join(", ", timings.Values
                .Where(timing => !timing.Group && timing.Window.Count != 0)
                .Select(timing => (timing.Name, P50: timing.Window.Percentile(.5),
                    P99: timing.Window.Percentile(.99)))
                .OrderByDescending(timing => timing.P99)
                .Take(5)
                .Select(timing => FormattableString.Invariant($"{timing.Name}={timing.P50:F3}/{timing.P99:F3}")));
            foreach (Timing timing in timings.Values) timing.Window.Clear();
            return top;
        }

        public string LastTop(int count = 5) => string.Join(", ", timings.Values
            .Where(timing => !timing.Group && timing.Last > 0).OrderByDescending(timing => timing.Last)
            .Take(count).Select(timing => FormattableString.Invariant($"{timing.Name}={timing.Last:F3}")));

        public string Top(bool wholeMatch, int count) => string.Join(", ", timings.Values
            .Where(timing => !timing.Group && (wholeMatch ? timing.Match : timing.Telemetry).Count > 0)
            .OrderByDescending(timing => (wholeMatch ? timing.Match : timing.Telemetry).Percentile(.99))
            .Take(count).Select(timing => timing.Name + "=" + (wholeMatch ? timing.Match : timing.Telemetry).Statistics()));

        public void ResetWindow()
        {
            foreach (Timing timing in timings.Values) timing.Telemetry.Clear();
        }

        // The whole run's ticks, then every system costliest p99 first: ticks
        // it ran in, mean, p50, p90, p99 and max ms per tick.
        public string Report(C3TickHistogram ticks)
        {
            var report = new System.Text.StringBuilder("system\tticks\tmean_ms\tp50_ms\tp90_ms\tp99_ms\tmax_ms\n");
            report.Append("(tick)\t").Append(ticks.Row()).Append('\n');
            foreach (Timing timing in timings.Values.Where(timing => !timing.Group && timing.Run.Count != 0)
                         .OrderByDescending(timing => timing.Run.Percentile(.99)))
                report.Append(timing.Name).Append('\t').Append(timing.Run.Row()).Append('\n');
            return report.ToString();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            owners.Remove(world);
            foreach (ComponentSystemGroup group in groups)
            {
                if (group.OnUpdateBefore.Value == BeforePointer.Value) group.OnUpdateBefore = default;
                if (group.OnUpdateAfter.Value == AfterPointer.Value) group.OnUpdateAfter = default;
            }
            groups.Clear();
        }

        // C3Runtime.C3ProcessSharedAttribute, which this assembly cannot see;
        // C3StaticStateTests matches it by name.
        [AttributeUsage(AttributeTargets.Field)]
        private sealed class C3ProcessSharedAttribute : Attribute
        {
            public C3ProcessSharedAttribute(string reason) => Reason = reason;

            public string Reason { get; }
        }

        private sealed class Timing
        {
            public readonly string Name;
            public readonly bool Group;
            public readonly C3TickHistogram Window = new();
            public readonly C3TickHistogram Telemetry = new();
            public readonly C3TickHistogram Run = new();
            public readonly C3TickHistogram Match = new();
            public long Started;
            public long Tick;
            public bool Ran;
            public bool Measuring;
            public double Last;

            public Timing(string name, bool group) => (Name, Group) = (name, group);

            public void Record(double milliseconds, bool includeTelemetry)
            {
                int bucket = C3TickHistogram.Bucket(milliseconds);
                Window.Add(milliseconds, bucket);
                Run.Add(milliseconds, bucket);
                if (!includeTelemetry) return;
                Telemetry.Add(milliseconds, bucket);
                Match.Add(milliseconds, bucket);
            }
        }
    }

    public static class C3TickPercentiles
    {
        // Sorts the values in place.
        public static double Of(List<double> values, double fraction)
        {
            if (values.Count == 0) return 0;
            values.Sort();
            return values[Math.Min(values.Count - 1, (int)Math.Ceiling(values.Count * fraction) - 1)];
        }
    }

    // A whole run's tick times in buckets 5% apart from 1 us, so a long
    // match keeps percentiles without keeping every tick.
    public sealed class C3TickHistogram
    {
        private const double Smallest = 0.001;
        private const double Step = 1.05;
        private const int BucketCount = 512;
        private readonly int[] buckets = new int[BucketCount];
        private double sum;
        private double maximum;

        public int Count { get; private set; }
        public double Mean => Count == 0 ? 0 : sum / Count;
        public double Maximum => maximum;

        public void Clear()
        {
            Array.Clear(buckets, 0, buckets.Length);
            Count = 0;
            sum = maximum = 0;
        }

        public string Statistics() => FormattableString.Invariant(
            $"{Mean:F3}/{Percentile(.5):F3}/{Percentile(.9):F3}/{Percentile(.95):F3}/{Percentile(.99):F3}/{maximum:F3}");

        public void Add(double milliseconds)
        {
            Add(milliseconds, Bucket(milliseconds));
        }

        internal static int Bucket(double milliseconds) => milliseconds <= Smallest ? 0
            : Math.Min(BucketCount - 1, (int)Math.Ceiling(Math.Log(milliseconds / Smallest, Step)));

        internal void Add(double milliseconds, int bucket)
        {
            buckets[bucket]++;
            Count++;
            sum += milliseconds;
            maximum = Math.Max(maximum, milliseconds);
        }

        // A bucket's upper bound: within 5% of the true value.
        public double Percentile(double fraction)
        {
            if (Count == 0) return 0;
            int wanted = Math.Max(1, (int)Math.Ceiling(Count * fraction));
            int seen = 0;
            for (int bucket = 0; bucket < buckets.Length; bucket++)
            {
                seen += buckets[bucket];
                if (seen >= wanted) return Math.Min(maximum, Smallest * Math.Pow(Step, bucket));
            }
            return maximum;
        }

        public string Row() => FormattableString.Invariant(
            $"{Count}\t{Mean:F3}\t{Percentile(.5):F3}\t{Percentile(.9):F3}\t{Percentile(.99):F3}\t{maximum:F3}");
    }
}
