// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Bot;
using C3Replication;
using C3World;
using Unity.Entities;
using UnityEngine;

namespace C3Presentation
{
    internal enum C3EditorPlayMode { Edit, Play, Pausing, Stopping, Opening, Watching, Failed, Disposed }

    // The editor's mode state machine: Edit, Play,
    // Pause, Stop and history opens with one transactional failure rule.
    internal sealed class C3EditorPlayController : IDisposable
    {
        private const double RestoreWaitSeconds = 60;

        private sealed class Run : IDisposable
        {
            internal Run(C3WorldSnapshot before, C3SnapshotMap beforeMap, C3ObjectEditAuthority.History authored, bool played,
                ulong? baseKey) => (Before, BeforeMap, Authored, Played, BaseKey) = (before, beforeMap, authored, played, baseKey);

            internal C3WorldSnapshot Before { get; }
            internal C3SnapshotMap BeforeMap { get; }
            internal C3ObjectEditAuthority.History Authored { get; }
            internal bool Played { get; }
            internal ulong? BaseKey { get; set; }
            internal C3WorldSnapshot? Pending { get; private set; }
            internal C3SnapshotMap? PendingMap { get; private set; }
            internal bool PendingPlayed { get; private set; }

            internal void Pend(C3WorldSnapshot? pending, C3SnapshotMap? map, bool played)
            {
                Unpend();
                (Pending, PendingMap, PendingPlayed) = (pending, map, played);
            }

            internal void Unpend()
            {
                if (Pending != null && Pending != Before) Pending.Dispose();
                Pending = null;
            }

            public void Dispose() { Unpend(); Before.Dispose(); }
        }

        private readonly OfflineMatch match;
        private readonly CancellationTokenSource lifetime;
        private readonly CancellationToken cancellationToken;
        private readonly C3Runtime.C3GameInstallation install;
        private readonly string gameRoot;
        private readonly C3MapState map;
        private Run? run;
        private bool played, swapping;

        private C3EditorPlayController(C3Runtime.C3GameInstallation install, string gameRoot, OfflineMatch match,
            C3EditorHistory history, C3MapState map, CancellationTokenSource lifetime)
        {
            (this.install, this.gameRoot, this.match, this.map, History, this.lifetime) =
                (install, gameRoot, match, map, history, lifetime);
            cancellationToken = lifetime.Token;
        }

        // The editor in Edit on match, owning history from here on.
        internal static C3EditorPlayController Start(C3Runtime.C3GameInstallation install, string gameRoot,
            OfflineMatch match, C3EditorHistory history, C3MapState map, CancellationToken cancellationToken)
        {
            var play = new C3EditorPlayController(install, gameRoot, match, history, map,
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));
            bool editing = false;
            try
            {
                map.Edited += play.OnEdited;
                match.SetEditing(true);
                editing = true;
                C3FreeCamera.Set(match.Client, Camera.main, true);
                return play;
            }
            catch
            {
                if (editing) match.SetEditing(false);
                play.Dispose();
                throw;
            }
        }

        internal C3EditorPlayMode Mode { get; private set; } = C3EditorPlayMode.Edit;
        internal bool Transitioning => Mode is C3EditorPlayMode.Pausing or C3EditorPlayMode.Stopping or C3EditorPlayMode.Opening;
        internal bool IsFailed => Mode == C3EditorPlayMode.Failed;
        internal bool IsDisposed => Mode == C3EditorPlayMode.Disposed;
        internal C3WorldSnapshot? Snapshot => run?.Before;
        internal bool Paused => Mode == C3EditorPlayMode.Edit && run != null;
        internal C3EditorHistory History { get; }
        internal event Action? Changed;
        internal event Action? Forked;

        // The game's replay of the map (C3EditorReplay), which the editor
        // writes by itself from the map's opening: its Plays one after
        // another, nothing of Edit.
        internal C3EditorReplayRecorder? Replay { get; private set; }
        private string? replayRecoveryFolder;
        internal bool Recording => Replay?.Recording == true;
        // The replay Watch plays, and what Edit comes back to after it.
        internal C3InPlaceReplay? Watched { get; private set; }
        private (C3WorldSnapshot World, C3SnapshotMap Map, C3ObjectEditAuthority.History Authored)? beforeWatch;
        // The ticks of the watched file's world snapshots: a match file's
        // checkpoints up to where the editor went on from it.
        private ulong[] watchedCheckpoints = Array.Empty<ulong>();

        // The watched file's checkpoint at or before the playhead, which the
        // map may open at in Edit; null when it has none there.
        internal ulong? Checkpoint
        {
            get
            {
                if (Watched == null) return null;
                ulong? found = null;
                foreach (ulong tick in watchedCheckpoints)
                    if (tick <= Watched.Tick) found = tick;
                return found;
            }
        }

        // The replay starts, into a working file of its own that goes when
        // the editor closes the map: a new one, or continued, a match file's
        // copy (C3MatchFiles.EditorCopy) cut back to the checkpoint the map
        // opened at. A world that cannot be recorded edits on without one.
        internal void StartReplay(IWorldSource source, C3Runtime.C3UserData userData,
            (string Copy, ulong From)? continued = null, string? matchFile = null, Func<bool>? sourceUnedited = null)
        {
            if (Replay != null) return;
            replayRecoveryFolder = userData.Matches;
            string? path = continued?.Copy;
            C3EditorReplayRecorder? started = null;
            try
            {
                if (continued is { } copy)
                    started = C3EditorReplayRecorder.Continue(copy.Copy, copy.From, match.Server, matchFile, sourceUnedited);
                else
                {
                    path = C3MatchFiles.NewEditorReplay(userData);
                    var recording = new C3ReplayRecording(path);
                    recording.AttachEdited(source, match.Server);
                    started = new C3EditorReplayRecorder(path, recording.World ??
                        throw new InvalidOperationException("The editor's world cannot be captured."), match.Server,
                        History.Entries.Select(entry => checked((ulong)Math.Round(entry.Seconds * TicksPerSecond))));
                }
                started.Resume(match.Server);
                Replay = started;
            }
            // Whatever stops the replay, the map opens without one.
            catch (Exception exception)
            {
                Debug.LogError($"C3 editor edits without a replay: {exception}");
                started?.Dispose();
                if (path != null) DeleteReplayFile(path);
            }
            Changed?.Invoke();
        }

        private static void DeleteReplayFile(string path)
        {
            try { C3MatchFiles.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The next start removes it (C3MatchFiles.DeleteLeftoversAsync).
                Debug.LogWarning($"C3 keeps the editor replay {path} until the next start: {exception.Message}");
            }
        }

        private void DropReplay()
        {
            if (Replay == null) return;
            string path = Replay.Path;
            Replay.Dispose();
            bool recover = Replay.Recorder.HasPendingFileWrite;
            Replay = null;
            if (!recover) DeleteReplayFile(path);
            else RecoverReplay(path, replayRecoveryFolder!);
        }

        private static void RecoverReplay(string path, string folder)
        {
            string name = "Recovered " + Path.GetFileName(path);
            string destination = Path.Combine(folder, name);
            try
            {
                Directory.CreateDirectory(folder);
                File.Move(path, destination);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Keep it outside the startup cleanup pattern even when the matches folder is unavailable.
                destination = Path.Combine(Path.GetDirectoryName(path)!, name);
                try { File.Move(path, destination); }
                catch (Exception fallback) when (fallback is IOException or UnauthorizedAccessException)
                {
                    destination = path;
                }
            }
            Debug.LogWarning($"C3 kept the editor replay at {destination} with the recorder changes the busy file could not save.");
        }

        // Watch: the editor's client plays the replay in place of the
        // editor's world, which Edit gets back as it was (EndWatchAsync).
        // Recording pauses meanwhile.
        internal Task WatchAsync(string working)
        {
            if (Mode != C3EditorPlayMode.Edit) throw new InvalidOperationException("The editor watches from Edit.");
            if (Replay == null || Replay.Empty) throw new InvalidOperationException("The editor has no replay to watch.");
            C3EditorReplayRecorder replay = Replay;
            return TransitAsync(C3EditorPlayMode.Opening, async () =>
            {
                replay.Pause();
                C3WorldSnapshot? world = null;
                C3SnapshotMap before;
                C3ObjectEditAuthority.History authored;
                C3ReplayPlayback? playback = null;
                try
                {
                    replay.WaitWritten();
                    playback = C3InPlaceReplay.Open(replay.Path, working, replay.Recorder);
                    watchedCheckpoints = Array.Empty<ulong>();
                    // Playback has just checked the file.
                    if (replay.Continued)
                        using (C3MatchContainerReader file = C3MatchContainerReader.Open(replay.Path, verify: false))
                            watchedCheckpoints = file.Snapshots
                                .Where(row => row.Kind != C3SnapshotKind.Map && row.Tick <= replay.From)
                                .Select(row => row.Tick)
                                .Append(replay.From)
                                .Distinct()
                                .OrderBy(tick => tick)
                                .ToArray();
                    world = C3WorldSnapshot.Capture(match.Server.World, match.Server.Players.Roster);
                    before = Map();
                    authored = match.Server.Editing.CaptureHistory();
                }
                catch
                {
                    // Nothing changed yet: Edit goes on, and so does the replay.
                    world?.Dispose();
                    playback?.Dispose();
                    replay.Resume(match.Server);
                    throw;
                }
                match.Presentation?.ResetGameplayControls();
                match.Client.Editing.CancelPlacement();
                match.Client.Editing.Tools = false;
                // The client leaves its server for the replay here: a failure
                // that cannot bring the editor's world back leaves it Failed.
                swapping = true;
                try
                {
                    Watched = new C3InPlaceReplay(playback!, match.Server, match.Client, before.Terrain,
                        match.Client.PrimarySlot);
                }
                catch
                {
                    // The editor comes back on its world as Watch's end brings
                    // it back, and records on.
                    using (world) await RestoreToEditAsync(world, authored, before, resume: replay);
                    throw;
                }
                beforeWatch = (world, before, authored);
                // A match file's copy plays from the checkpoint the map opened at.
                if (replay.From > Watched.FirstTick) Watched.Seek(replay.From);
                match.Presentation?.SetEditorReplayPlayers(Watched.Players);
                Mode = C3EditorPlayMode.Watching;
                Changed?.Invoke();
            });
        }

        // Back to Edit from Watch, on the world, terrain and undo from before it.
        internal Task EndWatchAsync()
        {
            if (Mode != C3EditorPlayMode.Watching || Watched == null || beforeWatch is not { } before)
                throw new InvalidOperationException("The editor is not watching.");
            return TransitAsync(C3EditorPlayMode.Opening, async () =>
            {
                // Past here the client no longer shows the replay: a failure
                // leaves the editor Failed, never back in Watch, unless the
                // swap comes back to the editor's own server, and so to Edit.
                swapping = true;
                match.Presentation?.ResetGameplayControls();
                Watched.Close(before.Map.Terrain);
                Watched.Dispose();
                Watched = null;
                match.Presentation?.SetEditorReplayPlayers(null);
                beforeWatch = null;
                swapping = false;
                using (before.World) await RestoreToEditAsync(before.World, before.Authored, before.Map, resume: Replay);
            });
        }

        private void OnEdited(bool state)
        {
            if (state && Mode == C3EditorPlayMode.Edit && !History.AtHead) Forked?.Invoke();
        }

        internal void BeginPlay(IReadOnlyDictionary<PlayerSlotId, string> bots)
        {
            if (Mode != C3EditorPlayMode.Edit) throw new InvalidOperationException("The editor is not in Edit.");
            if (History.Later.Count != 0) throw new InvalidOperationException("Play starts from the line's last entry.");
            cancellationToken.ThrowIfCancellationRequested();
            var seats = match.Server.World.GetExistingSystemManaged<C3BotSystem>();
            void UnseatAll() { foreach (C3LuaBot bot in new List<C3LuaBot>(seats.Bots)) seats.Unseat(bot.Slot); }
            UnseatAll();
            C3WorldSnapshot? resumed = null, createdBefore = null;
            try
            {
                IReadOnlyList<C3BotAddon>? packages = null;
                foreach ((PlayerSlotId side, string type) in bots)
                {
                    if (type == C3BotTypes.Idle.Id) continue;
                    packages ??= C3BotAddon.Configured(install.Addons);
                    seats.Seat(side.Value, C3BotAddon.Playing(packages, type)
                        ?? throw new InvalidOperationException($"No bot addon plays {type}."), type);
                }
                if (History.AtHead) resumed = C3WorldSnapshot.Capture(match.Server.World, match.Server.Players.Roster);
                C3SnapshotMap currentMap = Map();
                C3ObjectEditAuthority.History? authored = null;
                if (run == null)
                {
                    createdBefore = resumed ?? C3WorldSnapshot.Capture(match.Server.World, match.Server.Players.Roster);
                    authored = match.Server.Editing.CaptureHistory();
                }
                if (!played)
                {
                    EntityManager entities = match.Server.World.EntityManager;
                    C3StartingSet.Add(entities, match.Server.Bootstrap, C3Rules.Live(entities), gameRoot, install,
                        match.Server.Editing.TerritoryStarts);
                    match.Server.Editing.BroadcastState();
                }
                run ??= new Run(createdBefore!, currentMap, authored!, played, History.OpenKey);
                run.Pend(resumed, resumed != null ? currentMap : null, played);
            }
            catch
            {
                if (createdBefore != null && createdBefore != resumed) createdBefore.Dispose();
                resumed?.Dispose();
                UnseatAll();
                throw;
            }
            if (!match.Client.Editing.PlacingBalloon) match.Client.Editing.CancelPlacement();
            match.Client.Editing.Tools = false;
            match.SetEditing(false);
            // Play saves as a game through the editor's replay (C3EditorReplayRecorder.Save).
            match.ReplayPath = Replay?.Failure == null ? Replay?.Path : null;
            Mode = C3EditorPlayMode.Play;
            Changed?.Invoke();
        }

        internal Task PauseAsync()
        {
            if (Mode != C3EditorPlayMode.Play || run == null) throw new InvalidOperationException("The editor is not in Play.");
            Run current = run;
            return TransitAsync(C3EditorPlayMode.Pausing, async () =>
            {
                match.Presentation?.ResetGameplayControls();
                match.SetEditing(true);
                try { await PauseRunAsync(current); }
                catch (Exception exception) when (!swapping && Mode != C3EditorPlayMode.Disposed &&
                    exception is not OperationCanceledException)
                {
                    match.SetEditing(false);
                    throw;
                }
            });
        }

        private async Task PauseRunAsync(Run current)
        {
            await Awaitable.NextFrameAsync(cancellationToken);
            // A failure before the swap returns to Play (TransitAsync).
            using C3WorldSnapshot result = C3WorldSnapshot.Capture(match.Server.World, match.Server.Players.Roster);
            if (current.Pending is { } from)
            {
                await History.PinAsync(from, current.PendingMap!, pause: false, current.PendingPlayed, Sids(), TicksPerSecond);
                cancellationToken.ThrowIfCancellationRequested();
                current.Unpend();
                current.BaseKey ??= History.OpenKey;
            }
            await History.PinAsync(result, Map(), pause: true, played: true, Sids(), TicksPerSecond);
            cancellationToken.ThrowIfCancellationRequested();
            await RestoreToEditAsync(result, null, null, () => played = true);
        }

        internal Task StopAsync()
        {
            if (run == null || Mode is not (C3EditorPlayMode.Play or C3EditorPlayMode.Edit))
                throw new InvalidOperationException("The editor has no run to stop.");
            Run ended = run;
            return TransitAsync(C3EditorPlayMode.Stopping, () => EndRunAsync(ended));
        }

        private async Task EndRunAsync(Run ended)
        {
            cancellationToken.ThrowIfCancellationRequested();
            run = null;
            bool committed = false;
            try
            {
                await RestoreToEditAsync(ended.Before, ended.Authored, ended.BeforeMap, () =>
                {
                    committed = true;
                    ended.Unpend();
                    played = ended.Played;
                    if (ended.BaseKey is { } key) History.OpenEntry(key);
                });
            }
            catch
            {
                if (!committed && Mode != C3EditorPlayMode.Disposed) run = ended;
                throw;
            }
            finally { if (run != ended) ended.Dispose(); }
        }

        internal Task OpenAsync(ulong key)
        {
            if (Mode != C3EditorPlayMode.Edit) throw new InvalidOperationException("The editor is not in Edit.");
            return TransitAsync(C3EditorPlayMode.Opening, async () =>
            {
                if (History.AtHead)
                {
                    using C3WorldSnapshot head = C3WorldSnapshot.Capture(match.Server.World, match.Server.Players.Roster);
                    await History.PinAsync(head, Map(), pause: false, played, Sids(), TicksPerSecond);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                (C3WorldSnapshot opened, C3SnapshotMap? openedMap) = await History.LoadAsync(key);
                using (opened)
                {
                    await RestoreToEditAsync(opened, null, openedMap, () =>
                    {
                        if (run is { } paused) { run = null; paused.Dispose(); }
                        History.OpenEntry(key);
                        played = History.Entries[History.Open].Played;
                    });
                }
            });
        }

        internal async Task RestoreWorkingAsync(C3WorldSnapshot working, C3SnapshotMap workingMap)
        {
            using (working)
            {
                if (Mode != C3EditorPlayMode.Edit || run != null) throw new InvalidOperationException("The editor is not in Edit.");
                await TransitAsync(C3EditorPlayMode.Opening, () => RestoreToEditAsync(working, null, workingMap));
            }
        }

        // One failure rule: before swap returns to previous mode; past swap
        // leaves the controller Failed so the UI closes the editor.
        private async Task TransitAsync(C3EditorPlayMode during, Func<Task> move)
        {
            C3EditorPlayMode previous = Mode;
            Mode = during;
            swapping = false;
            Changed?.Invoke();
            try { await move(); }
            catch when (Mode != C3EditorPlayMode.Disposed)
            {
                // A move that came back into Edit stays there; Watch with
                // nothing left to watch is no mode to go back to.
                Mode = Mode == C3EditorPlayMode.Edit ? C3EditorPlayMode.Edit
                    : swapping || previous == C3EditorPlayMode.Watching && Watched == null ? C3EditorPlayMode.Failed
                    : previous;
                Changed?.Invoke();
                throw;
            }
        }

        private async Task RestoreToEditAsync(C3WorldSnapshot restored, C3ObjectEditAuthority.History? authored,
            C3SnapshotMap? entry, Action? swapped = null, C3EditorReplayRecorder? resume = null)
        {
            C3MatchRules rules = restored.Rules;
            PlayerSlotId? side = match.Client.Players.ControlledSide;
            match.Presentation?.ResetGameplayControls();
            // The replay goes on on the next server. A replace that fails
            // with the client on the previous server again leaves the
            // recording on that one; out of Watch, Edit goes on there.
            // resume: a paused replay that records again on the next server.
            C3EditorReplayRecorder? recording = resume ?? (Replay is { Recording: true } bound ? bound : null);
            recording?.Unbind();
            try { await match.ReplaceServerAsync(restored, cancellationToken, left => swapping = left); }
            catch when (!swapping && Mode != C3EditorPlayMode.Disposed &&
                match.Server.State != WorldSessionState.Disposed)
            {
                // Out of Watch, the server the client came back to is the
                // editor's own, which Watch never changed: Edit goes on there.
                if (resume != null) await BackInEditAsync(side, resume);
                else recording?.Bind(match.Server);
                throw;
            }
            if (entry != null) map.Restore(entry.Starts, entry.StartingSets);
            swapped?.Invoke();
            match.SetEditing(true);
            var receiver = match.Client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            await Waiting(() => receiver.IsReady, "the client's snapshot of the restored world");
            if (entry != null) match.Client.Editing.RestoreTerrain(entry.Terrain);
            if (authored != null) match.Client.Editing.RestoreHistory(authored);
            C3Rules.Change(match.Server.World.EntityManager, rules);
            if (side is { } chosen && !match.Client.Editing.RestoreSide(chosen))
                throw new InvalidOperationException("The editor could not restore its controlled side.");
            cancellationToken.ThrowIfCancellationRequested();
            // Once the map's terrain, starts and rules are the restored ones.
            recording?.Bind(match.Server);
            match.Client.Editing.Tools = true;
            swapping = false;
            Mode = C3EditorPlayMode.Edit;
            Changed?.Invoke();
        }

        // Edit on the server the client is joined to, as it stands.
        private async Task BackInEditAsync(PlayerSlotId? side, C3EditorReplayRecorder replay)
        {
            // The replica Watch reset joins the editor's server anew, which
            // the replay kept silent until now.
            C3WorldFactory.RejoinOwn(match.Server, match.Client);
            match.Server.World.GetExistingSystemManaged<C3ServerPausedLoadingSystem>()?.SettleChanges();
            match.SetEditing(true);
            var receiver = match.Client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            await Waiting(() => receiver.IsReady, "the client's snapshot of the editor's world");
            if (side is { } chosen && !match.Client.Editing.RestoreSide(chosen))
                throw new InvalidOperationException("The editor could not restore its controlled side.");
            replay.Resume(match.Server);
            match.Client.Editing.Tools = true;
            Mode = C3EditorPlayMode.Edit;
            Changed?.Invoke();
        }

        private async Task Waiting(Func<bool> done, string what)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            double next = 10;
            while (!done())
            {
                if (waited.Elapsed.TotalSeconds >= RestoreWaitSeconds)
                    throw new TimeoutException($"The editor gave up waiting for {what} after {RestoreWaitSeconds:F0} s.");
                if (waited.Elapsed.TotalSeconds >= next)
                {
                    Debug.LogWarning($"C3 editor: still waiting for {what} after {next:F0} s {C3Runtime.C3LogClock.Now}");
                    next += 10;
                }
                await Awaitable.NextFrameAsync(cancellationToken);
            }
        }

        internal Task TogglePinAsync(ulong key)
        {
            Task moved = History.TogglePinAsync(key);
            if (run is { } current && current.BaseKey == key) current.BaseKey = C3EditorHistory.PinToggled(key);
            return moved;
        }

        internal C3SnapshotMap Map() => new(
            C3MapFiles.Edited(match.Server.World.EntityManager, match.Server.Bootstrap.Blueprint.Terrain),
            new Dictionary<PlayerSlotId, Unity.Mathematics.float2>(map.Starts),
            new Dictionary<PlayerSlotId, C3StartingSetMode>(map.StartingSets));

        private C3SidTable Sids() => C3WorldCatalogAccess.Get(match.Server.World.EntityManager).Match.Table();
        private int TicksPerSecond => match.Server.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond;

        public void Dispose()
        {
            if (Mode == C3EditorPlayMode.Disposed) return;
            Mode = C3EditorPlayMode.Disposed;
            map.Edited -= OnEdited;
            lifetime.Cancel();
            lifetime.Dispose();
            // History finishes queued snapshot encodes before run frees its snapshots.
            History.Dispose();
            run?.Dispose();
            run = null;
            // A client that outlives the map (the map opened again at a
            // checkpoint) stops playing the replay first.
            if (Watched is { } watched && beforeWatch is { } before &&
                watched.Client.State != WorldSessionState.Disposed && watched.Client.World is { IsCreated: true })
                watched.Close(before.Map.Terrain);
            if (Watched != null)
            {
                Watched.Dispose();
                Watched = null;
                match.Presentation?.SetEditorReplayPlayers(null);
            }
            beforeWatch?.World.Dispose();
            beforeWatch = null;
            // The replay lives while the map is open.
            DropReplay();
        }
    }
}
