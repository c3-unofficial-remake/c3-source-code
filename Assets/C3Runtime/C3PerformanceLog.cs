// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace C3Runtime
{
    internal sealed class C3HitchGate
    {
        internal const double ThresholdMilliseconds = 150;
        internal const double SevereMilliseconds = 500;
        internal const double CooldownSeconds = 3;
        private double next;
        internal int Suppressed { get; private set; }

        internal bool Admit(double milliseconds, double now)
        {
            if (milliseconds < ThresholdMilliseconds) return false;
            if (now < next)
            {
                Suppressed++;
                return false;
            }
            next = now + CooldownSeconds;
            return true;
        }

        internal int TakeSuppressed()
        {
            int value = Suppressed;
            Suppressed = 0;
            return value;
        }
    }

    internal readonly struct C3GcCounts
    {
        internal readonly int G0, G1, G2;
        internal C3GcCounts(int g0, int g1, int g2) => (G0, G1, G2) = (g0, g1, g2);
        internal static C3GcCounts Read() => new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        public static C3GcCounts operator -(C3GcCounts end, C3GcCounts start) =>
            new(end.G0 - start.G0, end.G1 - start.G1, end.G2 - start.G2);
        public override string ToString() => $"{G0}/{G1}/{G2}";
    }

    // CPU time the calling thread has run, beside the wall time of a frame
    // or tick: a long tick whose main thread barely ran waited on a job, a
    // lock or the OS; one that ran the whole time computed.
    internal static class C3ThreadCpu
    {
        [C3ProcessShared("whether this OS offers a thread CPU clock, the same for every world in the process")]
        private static bool unavailable;

        internal static double? Milliseconds()
        {
            if (unavailable) return null;
            try
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                return GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user)
                    ? (kernel + user) / 10_000d : null;
#else
                return clock_gettime(ThreadClock, out TimeSpec time) == 0
                    ? (long)time.Seconds * 1000d + (long)time.Nanoseconds / 1_000_000d : null;
#endif
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                unavailable = true;
                return null;
            }
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel,
            out long user);
#else
        [StructLayout(LayoutKind.Sequential)]
        private struct TimeSpec
        {
            public IntPtr Seconds;
            public IntPtr Nanoseconds;
        }

#if UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
        private const string LibC = "/usr/lib/libSystem.B.dylib";
        private const int ThreadClock = 16;
#else
        private const string LibC = "libc.so.6";
        private const int ThreadClock = 3;
#endif

        [DllImport(LibC)]
        private static extern int clock_gettime(int clock, out TimeSpec time);
#endif
    }

    internal sealed class C3ProcessMetrics : IDisposable
    {
        private Process? process;
        private double lastWall;
        private double lastCpu;
        private bool cpuReady;
        internal double RssMb { get; private set; }
        internal double HeapMb { get; private set; }
        internal double? CpuPercent { get; private set; }

        internal void Capture(double now)
        {
            HeapMb = GC.GetTotalMemory(false) / (1024d * 1024);
            try
            {
                process ??= Process.GetCurrentProcess();
                process.Refresh();
                long resident = process.WorkingSet64;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                // Mono can return zero for WorkingSet64 on Windows.
                if (resident == 0) resident = C3Platform.ResidentBytes();
#endif
                RssMb = resident / (1024d * 1024);
                double cpu = process.TotalProcessorTime.TotalSeconds;
                CpuPercent = cpuReady && now > lastWall
                    ? Math.Max(0, (cpu - lastCpu) / (now - lastWall) * 100 / Math.Max(1, SystemInfo.processorCount))
                    : null;
                lastWall = now;
                lastCpu = cpu;
                cpuReady = true;
            }
            catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException
                or System.ComponentModel.Win32Exception or System.Security.SecurityException)
            {
                CpuPercent = null;
            }
        }

        internal string Readout => FormattableString.Invariant(
            $"cpu={(CpuPercent is { } cpu ? cpu.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "n/a")}% rss={Memory(RssMb)}MB heap={HeapMb:F1}MB");
        internal static string Memory(double megabytes) => megabytes > 0
            ? megabytes.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "n/a";

        public void Dispose() => process?.Dispose();
    }

    // Samples and histograms stay bounded; strings and process queries happen
    // only at a report, a hitch, or the configured peak sampling interval.
    internal sealed class C3PerformanceLog : IDisposable
    {
        internal const double ReportSeconds = 30;
        internal const double WarmupSeconds = 1;
        internal const double PeakSampleSeconds = 1;
        private readonly string role;
        private readonly Action<string> write;
        private readonly C3HitchGate hitches = new();
        private readonly C3ProcessMetrics process = new();
        private readonly C3TickHistogram window = new();
        private readonly C3TickHistogram run = new();
        private readonly C3GcCounts initialGc = C3GcCounts.Read();
        private C3GcCounts windowGc = C3GcCounts.Read();
        private C3GcCounts previousGc = C3GcCounts.Read();
        private C3GcCounts sampleGc;
        private long previousHeap = GC.GetTotalMemory(false);
        private long sampleHeap;
        private double? previousCpu = C3ThreadCpu.Milliseconds();
        private double? sampleCpu;
        private double previous;
        private double eligibleSince;
        private double windowDuration;
        private double nextPeak;
        private bool wasEligible;
        private bool disposed;
        private bool summarized;
        private int hitchCount, severeCount, peakEntities;
        private double peakRss, peakHeap;
        private double worstHitch;
        internal double Duration { get; private set; }
        internal bool SampleAccepted { get; private set; }

        internal C3PerformanceLog(string role, Action<string>? write = null)
        {
            this.role = role;
            this.write = write ?? (line => Debug.Log(line));
        }

        internal bool Record(double milliseconds, double now, bool eligible, int entities)
        {
            SampleAccepted = false;
            C3GcCounts gc = C3GcCounts.Read();
            sampleGc = gc - previousGc;
            previousGc = gc;
            long heap = GC.GetTotalMemory(false);
            sampleHeap = heap - previousHeap;
            previousHeap = heap;
            double? cpu = C3ThreadCpu.Milliseconds();
            sampleCpu = cpu - previousCpu;
            previousCpu = cpu;
            double elapsed = now - previous;
            previous = now;
            if (!eligible || !wasEligible)
            {
                wasEligible = eligible;
                eligibleSince = now;
                return false;
            }
            // Loading, backgrounding and resuming cannot become match hitches.
            if (now - eligibleSince < WarmupSeconds) return false;
            SampleAccepted = true;
            Duration += elapsed;
            windowDuration += elapsed;
            run.Add(milliseconds);
            window.Add(milliseconds);
            peakEntities = Math.Max(peakEntities, entities);
            if (now >= nextPeak)
            {
                Capture(now);
                nextPeak = now + PeakSampleSeconds;
            }
            if (milliseconds >= C3HitchGate.ThresholdMilliseconds)
            {
                hitchCount++;
                worstHitch = Math.Max(worstHitch, milliseconds);
            }
            if (milliseconds >= C3HitchGate.SevereMilliseconds) severeCount++;
            return hitches.Admit(milliseconds, now);
        }

        private void Capture(double now)
        {
            process.Capture(now);
            peakRss = Math.Max(peakRss, process.RssMb);
            peakHeap = Math.Max(peakHeap, process.HeapMb);
        }

        internal void Hitch(double milliseconds, double now, ulong tick, int entities, string top, string extra = "")
        {
            Capture(now);
            write(FormattableString.Invariant(
                $"C3 hitch [{role}]: duration={milliseconds:F2}ms tick={tick} gc=+{sampleGc} alloc={Allocated(sampleGc, sampleHeap)} main_cpu={MainCpu(sampleCpu)} {process.Readout} entities={entities} suppressed={hitches.TakeSuppressed()} top_systems=[{top}] {C3LogClock.At(now)} {extra}"));
        }

        // Release players have no allocation counter; heap growth is the
        // bytes allocated only when no collection ran in between.
        internal static string Allocated(C3GcCounts collections, long heapGrowth) =>
            collections.G0 + collections.G1 + collections.G2 == 0
                ? FormattableString.Invariant($"{Math.Max(0, heapGrowth) / 1024d:F0}KB") : "n/a";

        // The main thread's CPU time since the sample before, which spans at
        // least the hitch itself.
        internal static string MainCpu(double? milliseconds) => milliseconds is { } value
            ? FormattableString.Invariant($"{value:F1}ms") : "n/a";

        // GPU frame times where the graphics API reports them (FrameTimingManager).
        internal static string Gpu(C3TickHistogram gpu) =>
            "gpu_ms(mean/p50/p90/p95/p99/max)=" + (gpu.Count == 0 ? "n/a" : gpu.Statistics());

        // The longest GPU frame time taken as a measurement. Direct3D 12
        // reports the odd frame as billions of milliseconds, a corrupt GPU
        // timestamp: one such frame swamps a whole run's mean and max. A
        // real frame this long is a device stall, which the hitch line names.
        internal const double MaximumGpuFrameMilliseconds = 1000;

        // Whether a reported GPU frame time is a measurement: zero means the
        // API reported none, and NaN would index outside the histogram.
        internal static bool IsGpuFrameTime(double milliseconds) =>
            milliseconds > 0 && milliseconds <= MaximumGpuFrameMilliseconds;

        internal bool ReportDue => windowDuration >= ReportSeconds;
        internal void Suspend() => wasEligible = false;

        internal void Periodic(double now, ulong tick, int entities, string top, string extra = "")
        {
            Capture(now);
            C3GcCounts gc = C3GcCounts.Read();
            write(FormattableString.Invariant(
                $"C3 perf {role}: tick={tick} count={window.Count} {(role == "client" ? "fps" : "tps")}={window.Count / windowDuration:F1} ms(mean/p50/p90/p95/p99/max)={window.Statistics()} {process.Readout} gc={gc - windowGc} entities={entities} top_systems=[{top}] {extra}"));
            window.Clear();
            windowDuration = 0;
            windowGc = gc;
        }

        internal bool Summarize(string top, string extra = "")
        {
            if (summarized || Duration < 1 || run.Count == 0) return false;
            summarized = true;
            write(FormattableString.Invariant(
                $"C3 perf summary [{role}]: duration={Duration:F1}s count={run.Count} {(role == "client" ? "fps" : "tps")}={run.Count / Duration:F1} ms(mean/p50/p90/p95/p99/max)={run.Statistics()} hitches={hitchCount} severe_hitches={severeCount} worst={worstHitch:F2}ms suppressed={hitches.Suppressed} gc={C3GcCounts.Read() - initialGc} peak_rss={C3ProcessMetrics.Memory(peakRss)}MB peak_heap={peakHeap:F1}MB peak_entities={peakEntities} top_systems=[{top}] {extra}"));
            return true;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            process.Dispose();
        }
    }
}
