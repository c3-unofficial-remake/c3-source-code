// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEngine;
using UnityEngine.LowLevel;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace C3Runtime
{
    // Logs once when the main thread stands still past the threshold, with
    // what each world was updating, and once when it moves again. The main thread only writes counters: a frame
    // count once a frame, and whatever progress counter the caller hands in.
    // The watchdog's own thread wakes once a poll and reads them, so a hang
    // that never returns to managed code still gets its line.
    public sealed class C3HangWatchdog : IDisposable
    {
        public const int DefaultStallSeconds = 15;
        // A poll this many times later than asked means the whole process
        // stood still (system sleep, a debugger stopping every thread): no
        // stall of the main thread alone.
        private const int SuspendedPolls = 5;

        [C3ProcessShared("the main thread's frame count, which the running watchdog reads")]
        private static long frame;
        [C3ProcessShared("main-thread work that may stand still on purpose, which a stall line names")]
        private static int expectedDepth;
        [C3ProcessShared("the latest main-thread work that may stand still on purpose")]
        private static volatile string? expected;
        [C3ProcessShared("the editor's pause, which the running watchdog reads")]
        private static volatile bool editorPaused;
        [C3ProcessShared("a player whose loop stops in the background, which the running watchdog reads")]
        private static volatile bool unfocused;
        [C3ProcessShared("the thread Expect counts work on")]
        private static int mainThread;

        private readonly TimeSpan stall;
        private readonly TimeSpan poll;
        private readonly Func<long> progress;
        private readonly Func<string> worlds;
        private readonly Action<string> write;
        private readonly bool hooksFrames;
        private readonly double startedAt;
        private readonly long startedStamp;
        private readonly ManualResetEventSlim stop = new();
        private readonly Thread thread;

        // progress: a count the main thread raises as it works besides frames;
        // worlds: what each world is updating, read off the main thread while
        // it stands still.
        public C3HangWatchdog(TimeSpan stall, Func<long> progress, Func<string> worlds, Action<string>? write = null,
            TimeSpan? poll = null, bool hookFrames = true)
        {
            this.stall = stall;
            this.poll = poll ?? TimeSpan.FromSeconds(1);
            this.progress = progress;
            this.worlds = worlds;
            this.write = write ?? (line => UnityEngine.Debug.LogWarning(line));
            hooksFrames = hookFrames;
            mainThread = Thread.CurrentThread.ManagedThreadId;
            startedAt = Time.realtimeSinceStartupAsDouble;
            startedStamp = Stopwatch.GetTimestamp();
            if (hooksFrames)
            {
                HookFrames(true);
                Application.focusChanged += Focused;
#if UNITY_EDITOR
                EditorApplication.pauseStateChanged += EditorPaused;
                editorPaused = EditorApplication.isPaused;
#endif
            }
            thread = new Thread(Watch) { IsBackground = true, Name = "C3 hang watchdog" };
            thread.Start();
        }

        // Marks main-thread work that may stand still on purpose (a load
        // phase, a save): a stall inside it says so. Elsewhere it does nothing.
        public static Expected Expect(string what)
        {
            if (Thread.CurrentThread.ManagedThreadId != mainThread) return default;
            Interlocked.Increment(ref expectedDepth);
            expected = what;
            return new Expected(true);
        }

        public readonly struct Expected : IDisposable
        {
            private readonly bool counted;

            internal Expected(bool counted) => this.counted = counted;

            public void Dispose()
            {
                if (counted && Interlocked.Decrement(ref expectedDepth) == 0) expected = null;
            }
        }

        private static void Beat() => frame = Time.frameCount;

        private static void Focused(bool focused) => unfocused = !focused && !Application.runInBackground;

#if UNITY_EDITOR
        private static void EditorPaused(PauseState state) => editorPaused = state == PauseState.Paused;
#endif

        private static void HookFrames(bool hooked)
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            for (int index = 0; index < loop.subSystemList.Length; index++)
            {
                if (loop.subSystemList[index].type != typeof(UnityEngine.PlayerLoop.Initialization)) continue;
                var systems = new List<PlayerLoopSystem>(loop.subSystemList[index].subSystemList ?? Array.Empty<PlayerLoopSystem>());
                systems.RemoveAll(system => system.type == typeof(C3HangWatchdog));
                if (hooked) systems.Insert(0, new PlayerLoopSystem { type = typeof(C3HangWatchdog), updateDelegate = Beat });
                loop.subSystemList[index].subSystemList = systems.ToArray();
            }
            PlayerLoop.SetPlayerLoop(loop);
        }

        private double Seconds(long stamp) => (stamp - startedStamp) / (double)Stopwatch.Frequency;

        private void Watch()
        {
            long seen = Read();
            long movedAt = Stopwatch.GetTimestamp();
            long polledAt = movedAt;
            bool reported = false;
            while (!stop.Wait(poll))
            {
                long now = Stopwatch.GetTimestamp();
                bool suspended = Seconds(now) - Seconds(polledAt) > poll.TotalSeconds * SuspendedPolls;
                polledAt = now;
                long current = Read();
                double still = Seconds(now) - Seconds(movedAt);
                if (current != seen)
                {
                    if (reported)
                        Write(FormattableString.Invariant(
                            $"C3 stall: main thread moved again after {still:F1}s frame={Volatile.Read(ref frame)} {C3LogClock.At(startedAt + Seconds(now))}"));
                    seen = current;
                    movedAt = now;
                    reported = false;
                    continue;
                }
                if (suspended || editorPaused || unfocused || Debugger.IsAttached)
                {
                    movedAt = now;
                    continue;
                }
                if (reported || still < stall.TotalSeconds) continue;
                reported = true;
                string? during = expected;
                Write(FormattableString.Invariant(
                    $"C3 stall: main thread stood still for {still:F1}s frame={Volatile.Read(ref frame)} {C3LogClock.At(startedAt + Seconds(now))} during={(during == null ? "-" : during + " (a long load or save can stand still this long)")} worlds=[{Worlds()}]"));
            }
        }

        private long Read() => Volatile.Read(ref frame) + progress();

        private string Worlds()
        {
            try
            {
                return worlds();
            }
            catch (Exception exception)
            {
                return "unreadable: " + exception.Message;
            }
        }

        private void Write(string line)
        {
            try
            {
                write(line);
            }
            catch
            {
                // A log that throws must not end the watchdog.
            }
        }

        public void Dispose()
        {
            if (stop.IsSet) return;
            stop.Set();
            thread.Join(poll + poll);
            if (!hooksFrames) return;
            editorPaused = unfocused = false;
            HookFrames(false);
            Application.focusChanged -= Focused;
#if UNITY_EDITOR
            EditorApplication.pauseStateChanged -= EditorPaused;
#endif
        }
    }
}
