// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace C3Runtime
{
    public static class C3LoadProfiler
    {
        // A null progress reports to no load.
        public static Scope Measure(C3LoadProgress? progress, string phase)
        {
            return new Scope(progress, phase);
        }

        // Phases that take a noticeable part of a load are logged; a phase may
        // span frames, where a profiler sample cannot.
        public struct Scope : IDisposable
        {
            private const double LoggedMilliseconds = 250d;
            private readonly C3LoadProgress? progress;
            private readonly string phase;
            private readonly long started;
            private readonly C3HangWatchdog.Expected expected;

            internal Scope(C3LoadProgress? progress, string phase)
            {
                this.progress = progress;
                this.phase = phase;
                started = Stopwatch.GetTimestamp();
                expected = C3HangWatchdog.Expect("load " + phase);
            }

            public void Dispose()
            {
                expected.Dispose();
                double milliseconds = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
                progress?.Finish(phase, milliseconds);
                if (milliseconds >= LoggedMilliseconds)
                    UnityEngine.Debug.Log(FormattableString.Invariant($"C3 load {phase}: {milliseconds:F0} ms"));
            }
        }
    }

    // Loading work a session has done, which the start hold watches: every finished load phase, every loading frame
    // that filled its budget, and a beat while a tracked worker task runs.
    // The work's caller passes the progress it reports to, so a shared cache
    // or a worker's parse counts for the load whose call started it.
    public sealed class C3LoadProgress
    {
        // This progress, or the one a quiet view counts for.
        private readonly C3LoadProgress counted;
        private readonly object captureLock = new();
        private Dictionary<string, (double Milliseconds, int Count)>? capture;
        private long steps;

        public C3LoadProgress()
        {
            counted = this;
            Quiet = new C3LoadProgress(this);
        }

        private C3LoadProgress(C3LoadProgress counted)
        {
            this.counted = counted;
            Quiet = this;
        }

        public long Steps => Interlocked.Read(ref counted.steps);

        // For background work no load waits for (the menu's warm-up): its
        // steps count for this progress, its phases finish unreported.
        public C3LoadProgress Quiet { get; }

        // A finished load phase, on the thread that ran it; never one of
        // background work.
        public event Action<string>? PhaseFinished;

        // Times this load's phases until EndCapture.
        public void BeginCapture()
        {
            lock (counted.captureLock) counted.capture = new();
        }

        public string EndCapture()
        {
            lock (counted.captureLock)
            {
                string report = "phase\twork_or_wait_ms\tcount\n" + string.Join("\n", counted.capture!.OrderBy(p => p.Key).Select(p =>
                    string.Format(CultureInfo.InvariantCulture, "{0}\t{1:F3}\t{2}", p.Key, p.Value.Milliseconds, p.Value.Count)));
                counted.capture = null;
                return report;
            }
        }

        internal void Advance() => Interlocked.Increment(ref counted.steps);

        internal void Finish(string phase, double milliseconds)
        {
            lock (counted.captureLock)
            {
                if (counted.capture != null)
                {
                    counted.capture.TryGetValue(phase, out var previous);
                    counted.capture[phase] = (previous.Milliseconds + milliseconds, previous.Count + 1);
                }
            }
            Advance();
            if (counted == this) PhaseFinished?.Invoke(phase);
        }

        // A long step on workers (map generation) reports no phases of its
        // own; it counts as progress while it runs. A null progress reports
        // to no load.
        public static async Task<T> Track<T>(C3LoadProgress? progress, Task<T> work)
        {
            while (!work.IsCompleted)
            {
                progress?.Advance();
                await Task.WhenAny(work, Task.Delay(500));
            }

            return await work;
        }
    }

    // Paces the reports of C3LoadProgress to whoever holds the start.
    public struct C3LoadProgressReport
    {
        private long reported;
        private double next;

        // The progress the last true reported.
        public long Reported => reported;

        // True at most once a second, and only when the load made
        // progress since the last true.
        public bool Due(C3LoadProgress load, double now)
        {
            long steps = load.Steps;
            if (steps == reported || now < next) return false;
            reported = steps;
            next = now + 1;
            return true;
        }
    }

    internal sealed class C3FrameBudget
    {
        private readonly long maximumTicks;
        private long startedAt;

        // Loading work behind a loading screen fills each frame the frame cap
        // allows, less headroom for the screen itself, and never less than a
        // slice the loading screen's frame rate does not need to be smooth
        // for: a 2 ms floor made an uncapped load of 50k replicas wait out
        // thousands of frames.
        public static C3FrameBudget ForLoading(C3LoadProgress? progress) => new(LoadingMilliseconds(
            QualitySettings.vSyncCount, Screen.currentResolution.refreshRateRatio.value, Application.targetFrameRate), progress);

        // A display that reports no refresh rate (0 Hz, or NaN) leaves the
        // cap unknown; loading then takes the minimum slice.
        public static double LoadingMilliseconds(int vSyncCount, double refreshRate, int targetFrameRate)
        {
            const double MinimumMilliseconds = 16d;
            const double HeadroomMilliseconds = 2d;
            double frameMilliseconds = vSyncCount > 0
                ? 1000d * vSyncCount / refreshRate
                : targetFrameRate > 0 ? 1000d / targetFrameRate : 0d;
            double budget = frameMilliseconds - HeadroomMilliseconds;
            return double.IsFinite(budget) && budget > MinimumMilliseconds ? budget : MinimumMilliseconds;
        }

        // Each yield is a step of progress; a null progress reports to no load.
        public C3FrameBudget(double maximumMilliseconds, C3LoadProgress? progress = null)
        {
            Progress = progress;
            if (!double.IsFinite(maximumMilliseconds) || maximumMilliseconds <= 0d)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumMilliseconds));
            }

            Milliseconds = maximumMilliseconds;
            maximumTicks = Math.Max(
                1L,
                (long)Math.Ceiling(
                    maximumMilliseconds * Stopwatch.Frequency / 1000d));
            startedAt = Stopwatch.GetTimestamp();
        }

        public double Milliseconds { get; }

        // The load this budget's work reports to.
        public C3LoadProgress? Progress { get; }

        public async ValueTask YieldIfExceededAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetTimestamp() - startedAt < maximumTicks)
            {
                return;
            }

            await YieldAsync(cancellationToken);
        }

        public async ValueTask YieldAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                // EditMode scenarios advance the editor synchronization context,
                // without the player's Awaitable.NextFrame completion loop.
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
#endif
            {
                await Awaitable.NextFrameAsync(cancellationToken);
            }
            Progress?.Advance();
            startedAt = Stopwatch.GetTimestamp();
        }
    }

    // Wall-clock times of a sequence of steps, for one log line: each Mark
    // ends a step begun at the previous one.
    public sealed class C3StepTimes
    {
        private readonly long startedAt = Stopwatch.GetTimestamp();
        private readonly List<(string Name, double Milliseconds)> steps = new();
        private long markedAt;

        public C3StepTimes() => markedAt = startedAt;

        public void Mark(string step)
        {
            long now = Stopwatch.GetTimestamp();
            lock (steps) steps.Add((step, (now - markedAt) * 1000d / Stopwatch.Frequency));
            markedAt = now;
        }

        public override string ToString()
        {
            double total = (markedAt - startedAt) * 1000d / Stopwatch.Frequency;
            lock (steps)
                return FormattableString.Invariant($"{total:F0} ms (") +
                       string.Join(", ", steps.Select(step => FormattableString.Invariant($"{step.Name} {step.Milliseconds:F0}"))) + ")";
        }
    }
}
