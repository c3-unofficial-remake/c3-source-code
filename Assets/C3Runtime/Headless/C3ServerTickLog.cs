// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Bot;
using C3World;
using Unity.Entities;
using Unity.Profiling;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace C3Runtime
{
    // The rate manager brackets completed ticks, including job waits, without
    // changing which systems run or how the fixed-rate manager admits ticks.
    internal sealed class C3ServerTickLog : IRateManager, IDisposable
    {
        private static readonly ProfilerMarker LogMarker = new("C3.RuntimeProfile.Log");
        private readonly IRateManager inner;
        internal IRateManager Inner => inner;
        private readonly EntityQuery clock;
        private readonly C3NetworkTransportSystem transport;
        private readonly Stopwatch tick = new();
        private readonly Stopwatch window = Stopwatch.StartNew();
        private readonly C3TickHistogram milliseconds = new();
        private readonly C3TickHistogram run = new();
        private readonly string report;
        private C3SystemTimings? systems;
        private bool ticking;
        private readonly World world;
        private readonly EntityQuery matchTime;
        private C3PerformanceLog? performance;
        private C3BotPerformance botBaseline;
        private C3BotPerformance initialBots;
        private bool disposed;

        public C3ServerTickLog(IRateManager inner, World world, bool profileSystems, string report = "")
        {
            this.report = report;
            this.world = world;
            this.inner = inner;
            ProfileSystems = profileSystems;
            clock = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            matchTime = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3MatchTime>());
            transport = world.GetExistingSystemManaged<C3NetworkTransportSystem>();
        }

        internal bool LogToConsole { get; set; }
        internal void StartPerformance()
        {
            performance ??= new C3PerformanceLog("server");
            initialBots = botBaseline = world.GetExistingSystemManaged<C3BotSystem>()?.Performance() ?? default;
        }

        // Per-system timings too (the dev flag profileServerSystems).
        internal bool ProfileSystems { get; }

        public float Timestep
        {
            get => inner.Timestep;
            set => inner.Timestep = value;
        }

        public bool ShouldGroupUpdate(ComponentSystemGroup group)
        {
            if (ticking)
            {
                tick.Stop();
                milliseconds.Add(tick.Elapsed.TotalMilliseconds);
                run.Add(tick.Elapsed.TotalMilliseconds);
                RecordPerformance(tick.Elapsed.TotalMilliseconds);
                ticking = false;
            }
            bool update = inner.ShouldGroupUpdate(group);
            if (update)
            {
                systems ??= new C3SystemTimings(group);
                systems?.BeginTick();
                ticking = true;
                tick.Restart();
            }
            return update;
        }

        internal void Update()
        {
            if (!matchTime.IsEmpty && matchTime.GetSingleton<C3MatchTime>().IsPaused != 0) performance?.Suspend();
            if (window.ElapsedMilliseconds >= 1000) Log();
        }

        private void RecordPerformance(double milliseconds)
        {
            if (performance == null)
            {
                systems?.EndTick(false);
                return;
            }
            double now = Time.realtimeSinceStartupAsDouble;
            int entities = world.EntityManager.UniversalQuery.CalculateEntityCount();
            ulong number = clock.GetSingleton<C3SimulationClock>().Tick;
            systems!.Tick = number;
            bool eligible = matchTime.GetSingleton<C3MatchTime>().IsPaused == 0;
            bool hitch = performance.Record(milliseconds, now, eligible, entities);
            systems!.EndTick(performance.SampleAccepted);
            if (hitch)
                performance.Hitch(milliseconds, now, number, entities, systems!.LastTop(),
                    FormattableString.Invariant($"bot_frame={(world.GetExistingSystemManaged<C3BotSystem>()?.LastFrameSeconds ?? 0) * 1000:F2}ms"));
            if (!performance.ReportDue) return;
            performance.Periodic(now, number, entities, systems!.Top(false, 5));
            systems.ResetWindow();
            if (world.GetExistingSystemManaged<C3BotSystem>() is { } bots)
            {
                C3BotPerformance snapshot = bots.Performance();
                if (snapshot.Count > 0 || snapshot.Main > botBaseline.Main || snapshot.Lua > botBaseline.Lua)
                    Debug.Log($"C3 perf bots: tick={number} window=[{snapshot.Format(botBaseline, bots.WindowLongestFrameSeconds)}] cumulative=[{snapshot.Format(initialBots, snapshot.Longest)}]");
                botBaseline = snapshot;
                bots.ResetPerformanceWindow();
            }
        }

        private void Log()
        {
            using var scope = LogMarker.Auto();
            double rate = milliseconds.Count / window.Elapsed.TotalSeconds;
            int count = milliseconds.Count;
            double mean = milliseconds.Mean;
            double p50 = milliseconds.Percentile(.5);
            double p95 = milliseconds.Percentile(.95);
            double p99 = milliseconds.Percentile(.99);
            double maximum = milliseconds.Maximum;
            ulong tickNumber = clock.GetSingleton<C3SimulationClock>().Tick;
            string top = (systems?.TopAndReset(ProfileSystems ? count : 0) ?? string.Empty).Replace(", ", "\n");
            string readout = FormattableString.Invariant(
                $"Tick {rate:F1}/s\nmean {mean:F2}  p95 {p95:F2} ms\n{top}");
            transport.BroadcastOutOfBand(C3TickStatisticsCodec.Packet(readout));
            if (LogToConsole)
                Debug.Log(FormattableString.Invariant(
                    $"C3 server ticks: tick={tickNumber} count={count} rate={rate:F1}/s mean={mean:F2} p50={p50:F2} p95={p95:F2} p99={p99:F2} max={maximum:F2} ms"));
            if (LogToConsole && ProfileSystems && systems != null)
                Debug.Log($"C3 server systems: tick={tickNumber} count={count} " + top.Replace("\n", ", "));
            milliseconds.Clear();
            window.Restart();
        }

        // The whole run: the ticks, then every system costliest p99 first.
        private void WriteReport()
        {
            try
            {
                string? directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(report));
                if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);
                System.IO.File.WriteAllText(report, systems!.Report(run));
                Debug.Log($"C3 server systems report: {report}");
            }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
            {
                Debug.LogError($"C3 server systems report {report} could not be written: {exception.Message}");
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (performance != null)
            {
                C3BotPerformance bots = world.GetExistingSystemManaged<C3BotSystem>()?.Performance() ?? default;
                performance.Summarize(systems?.Top(true, 10) ?? string.Empty,
                    bots.Count > 0 || bots.Main > initialBots.Main || bots.Lua > initialBots.Lua
                        ? "bots=[" + bots.Format(initialBots, bots.Longest) + "]" : string.Empty);
                performance.Dispose();
            }
            if (report.Length != 0 && systems != null) WriteReport();
            systems?.Dispose();
            clock.Dispose();
            matchTime.Dispose();
        }
    }

    // Initialization still runs when a paused session disables simulation.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderLast = true)]
    internal partial class C3ServerTickLogSystem : SystemBase
    {
        internal C3ServerTickLog Log = null!;
        protected override void OnUpdate() => Log.Update();
    }
}
