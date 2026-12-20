// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;

namespace C3World
{
    // The save a dedicated match goes on from: a checkpoint by tick or
    // minute (the latest when neither), under these rules.
    internal sealed class C3DedicatedContinue
    {
        public C3DedicatedContinue(string path, ulong? tick, int? minute, IReadOnlyDictionary<string, string>? rules)
        {
            Path = path;
            Tick = tick;
            Minute = minute;
            Rules = rules;
        }

        public string Path { get; }
        public ulong? Tick { get; }
        public int? Minute { get; }
        public IReadOnlyDictionary<string, string>? Rules { get; }
    }

    // What a dedicated server's match plays and records, the headless
    // host's and the hosted room's alike: the file it records into, a
    // continued save's copy among the server's matches, the folder's
    // retention and the world a continued match's joiners load.
    internal sealed class C3DedicatedMatchPlan
    {
        private C3DedicatedMatchPlan(IWorldSource source, C3WorldSnapshot? continued, Task<byte[]>? startingWorld,
            string replay)
        {
            Source = source;
            Continued = continued;
            StartingWorld = startingWorld;
            Replay = replay;
        }

        public IWorldSource Source { get; }
        public C3WorldSnapshot? Continued { get; }
        // A continued match's world as its joiners load it, read before the
        // save may go.
        public Task<byte[]>? StartingWorld { get; }
        // Empty when the match records nothing.
        public string Replay { get; }

        // folder: the server's own match folder, which keeps its newest
        // MatchFilesKept; null where the game names the file (replay) and
        // keeps its own. A continued match without a named file goes on in
        // a copy among the folder's matches that keeps its replay from the
        // match's start. open: the world a new match plays.
        public static async Task<C3DedicatedMatchPlan> PrepareAsync(string gameRoot, C3GameInstallation install,
            string working, string? folder, C3ServerConfig config, string replay, C3DedicatedContinue? continuing,
            Func<Task<IWorldSource>> open, CancellationToken cancellationToken)
        {
            string? path = continuing?.Path;
            ulong? tick = continuing?.Tick;
            int? minute = continuing?.Minute;
            string? saveTitle = null;
            if (continuing != null && replay.Length == 0 && folder != null)
            {
                var copy = await Task.Run(() => C3MatchFiles.Continuing(continuing.Path,
                    continuing.Tick, continuing.Minute, folder), cancellationToken);
                saveTitle = copy.Title;
                (replay, path, tick, minute) = (copy.Path, copy.Path, copy.Tick, null);
            }

            // Retention first: a start cancelled at the open leaves nothing
            // opened behind it.
            int kept = config.MatchFilesKept;
            if (folder != null)
            {
                string? named = replay.Length != 0 ? replay : null;
                string[] keep = continuing != null ? new[] { continuing.Path } : Array.Empty<string>();
                replay = await Task.Run(() => C3MatchFiles.ServerMatchFile(folder, kept, named, keep), cancellationToken)
                    ?? string.Empty;
            }

            if (continuing == null) return new C3DedicatedMatchPlan(await open(), null, null, replay);
            string opened = path!;
            Task<byte[]> startingWorld = Task.Run(() => C3SavedGame.WorldCopy(opened, working), cancellationToken);
            try
            {
                (C3MatchWorldSource saved, C3WorldSnapshot snapshot) = await C3WorldSnapshot.OpenAsync(gameRoot,
                    install, opened, cancellationToken, tick, minute, continuing.Rules);
                if (saveTitle != null) saved.SaveTitle = saveTitle;
                return new C3DedicatedMatchPlan(saved, snapshot, startingWorld, replay);
            }
            catch
            {
                // The save open's error decides why the match did not start.
                try { await startingWorld; }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception exception)
                {
                    Debug.LogWarning($"C3 server: could not copy the starting world: {exception.Message}");
                }
                throw;
            }
        }

        // savesAs: a player's child server, whose host may move the match
        // to another file.
        public C3ReplayRecording? Recording(C3ServerConfig config, bool savesAs = false) => Replay.Length == 0
            ? null
            : new C3ReplayRecording(Replay)
            {
                CheckpointsKept = config.CheckpointsKept,
                CaptureReplay = config.CaptureReplay,
                AutosaveSeconds = config.AutosaveSeconds,
                SavesAs = savesAs
            };

        // The folder a server prunes: its own matches, or the one its named
        // file sits in; none for a child of the game, which keeps its own.
        public static string? Folder(string matches, string replay, bool childOfGame) =>
            childOfGame ? null : replay.Length != 0 ? Path.GetDirectoryName(Path.GetFullPath(replay)) : matches;
    }

    // A dedicated server's one way out: its match ends with the reason and
    // unloads, so its file, replay and statistics are written, then its
    // match report goes out with whatever release lets go (a room's close),
    // the two waited for at most `timeout`. False when the unload failed.
    internal static class C3DedicatedMatchEnd
    {
        public static async Task<bool> RunAsync(C3MatchRuntime runtime, string reason, Func<Task> release,
            TimeSpan timeout)
        {
            IC3ServerMatchReport? reporting = null;
            if (runtime.Current is DedicatedServerMatch served)
            {
                served.Server.Control.EndMatch(reason);
                reporting = served.Server.Reporting;
            }

            bool unloaded = true;
            try
            {
                await runtime.UnloadAsync();
            }
            catch (Exception exception)
            {
                unloaded = false;
                Debug.LogException(exception);
            }

            // Read after the unload: closing the match file sends its hash.
            Task? report = reporting?.Pending;
            Task released = ObserveAsync(release);
            Task reported = report == null ? Task.CompletedTask : ObserveAsync(() => report);
            await Task.WhenAny(Task.WhenAll(released, reported), Task.Delay(timeout));
            if (report is { IsCompleted: false })
                Debug.LogWarning("C3 match report was still pending when the server quit.");
            return unloaded;
        }

        // Even after the shutdown deadline, a late completion can still fault.
        private static async Task ObserveAsync(Func<Task> finish)
        {
            try
            {
                await finish().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }
    }
}
