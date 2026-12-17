// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using C3World;

namespace C3Presentation
{
    // The editor's map history: one line of edit
    // states and the pauses of Play in the order they came, as undo keeps
    // edits, and which entry the editor has open. Its snapshots are pinned
    // in a working file of the session's own, which Save copies into the
    // map and which an opened map's seed; the main snapshot is never one of
    // them.
    internal sealed class C3EditorHistory : IDisposable
    {
        // A key names one snapshot of the history in a file, above every
        // tick a world reaches, so states of one tick stay apart: the
        // entry's place in the line, then its flags.
        private const ulong Base = 1UL << 62;
        private const int FlagBits = 3;
        private const ulong PauseFlag = 1, PlayedFlag = 2, PinnedFlag = 4;

        // The pauses kept past this many go, oldest first, unless pinned.
        internal const int KeptPauses = 10;

        // An edit state or a pause, with its world's time.
        internal sealed class Entry
        {
            internal Entry(ulong key, double seconds)
            {
                Key = key;
                Seconds = seconds;
            }

            internal ulong Key { get; }
            internal bool Pause => (Key & PauseFlag) != 0;
            // Its world has run: a Play from it adds no Starting sets.
            internal bool Played => (Key & PlayedFlag) != 0;
            internal bool Pinned => (Key & PinnedFlag) != 0;
            internal double Seconds { get; }
        }

        private readonly string path;
        private readonly List<Entry> entries = new();
        private Task last = Task.CompletedTask;
        // Held while the history lives: no startup cleanup, of this process
        // or another, takes its file (C3MatchFiles.HoldHistory).
        private IDisposable? held;

        private C3EditorHistory(string path) => this.path = path;

        // The working file, with the pinned snapshots of the map at mapPath
        // when it has a history. sids: the editing match's numbering. Its
        // continuation needs no thread: a caller on the main thread may wait.
        // directory: where working files go (C3UserData.EditorHistory).
        internal static async Task<C3EditorHistory> CreateAsync(string? mapPath, C3SidTable sids, string directory)
        {
            var history = new C3EditorHistory(Path.Combine(directory, Guid.NewGuid().ToString("N") + C3MapFiles.Extension));
            List<C3MatchSnapshotRow> rows = await Task.Run(() =>
            {
                history.held = C3MatchFiles.HoldHistory(history.path);
                try
                {
                    return Create(history, mapPath, sids);
                }
                catch
                {
                    history.held.Dispose();
                    history.held = null;
                    C3MatchFiles.Delete(history.path);
                    throw;
                }
            }).ConfigureAwait(false);
            history.entries.AddRange(rows.OrderBy(row => row.Tick).Select(row => new Entry(row.Tick, row.GameSeconds)));
            return history;
        }

        private static List<C3MatchSnapshotRow> Create(C3EditorHistory history, string? mapPath, C3SidTable sids)
        {
                var meta = new C3MatchMeta { kind = C3MapFiles.Kind, name = "history", build = C3Runtime.C3Build.Commit, finished = true };
                meta.AddSection(C3WorldSnapshot.Section);
                using (var writer = new C3MatchContainerWriter(history.path, meta))
                {
                    writer.WriteSids(sids);
                    if (mapPath != null && File.Exists(mapPath))
                    {
                        C3MatchContainer.CopyPinned(writer.Database, mapPath);
                        // The map's working entry stays in the map, never in its history.
                        writer.Database.Transaction(() => C3MatchContainer.DropSnapshots(writer.Database, "tick=@p1",
                            checked((long)C3MapFiles.WorkingKey)));
                    }
                }

                using C3MatchContainerReader reader = C3MatchContainerReader.Open(history.path);
                return reader.Snapshots.Where(row => row.Kind == C3SnapshotKind.Pinned && row.Tick >= Base).ToList();
        }

        internal string FilePath => path;
        internal IReadOnlyList<Entry> Entries => entries;

        // The entry the editor has open, or -1 for the head: the world as
        // edited past the line's end.
        internal int Open { get; private set; } = -1;
        internal bool AtHead => Open < 0;
        internal ulong? OpenKey => AtHead ? null : entries[Open].Key;

        // The entries after the open one, which an edit or a Play from it drops.
        internal IReadOnlyList<Entry> Later => AtHead ? Array.Empty<Entry>() : entries.Skip(Open + 1).ToList();

        // The entries after the open one go, from the file too: the line
        // ends at it, as undo's redo goes with a new edit.
        internal Task DropLaterAsync()
        {
            List<ulong> dropped = Later.Select(entry => entry.Key).ToList();
            if (!AtHead) entries.RemoveRange(Open + 1, entries.Count - Open - 1);
            return DropAsync(dropped);
        }

        // Edited, the world is past the line's end, which ends at the open entry.
        internal void Leave()
        {
            if (Open != entries.Count - 1)
                throw new InvalidOperationException("Only the line's last entry is edited past.");
            Open = -1;
        }

        internal void OpenEntry(ulong key)
        {
            int index = entries.FindIndex(entry => entry.Key == key);
            Open = index >= 0 ? index : throw new ArgumentException($"The map history has no snapshot {key}.", nameof(key));
        }

        // A snapshot at the line's end, which it opens: the head as an edit
        // state, or Play's world at a pause, after which the oldest unpinned
        // pauses past KeptPauses go. map: its terrain, starts and Starting
        // sets, the terrain in chunks the file shares. The snapshot must
        // outlive the task.
        internal async Task<ulong> PinAsync(C3WorldSnapshot snapshot, C3SnapshotMap map, bool pause, bool played, C3SidTable sids,
            int ticksPerSecond)
        {
            if (disposed) throw new ObjectDisposedException(nameof(C3EditorHistory));
            if (Later.Count != 0) throw new InvalidOperationException("The history grows at the line's end.");
            ulong place = entries.Count == 0 ? 0 : (entries[^1].Key - Base >> FlagBits) + 1;
            ulong key = Base + (place << FlagBits) + (pause ? PauseFlag : 0) + (played ? PlayedFlag : 0);
            double seconds = ticksPerSecond <= 0 ? 0 : (double)snapshot.Tick / ticksPerSecond;
            await Serial(() =>
            {
                IReadOnlyList<(string Entry, byte[] Bytes)> parts = snapshot.EncodeAs(key);
                using var writer = new C3MatchContainerWriter(path);
                writer.WriteSids(sids);
                writer.Pin(parts, key, seconds, snapshot.Rules, snapshot.BotStates);
                writer.Attach(key, map);
                return key;
            });
            if (disposed) throw new ObjectDisposedException(nameof(C3EditorHistory));
            entries.Add(new Entry(key, seconds));
            Open = entries.Count - 1;
            _ = DropOldPausesAsync();
            return key;
        }

        // ★: a pinned entry never goes for the pause limit. Its rows move to
        // the key with the flag; the entry keeps its place in the line.
        internal Task TogglePinAsync(ulong key)
        {
            if (disposed) throw new ObjectDisposedException(nameof(C3EditorHistory));
            int index = entries.FindIndex(entry => entry.Key == key);
            if (index < 0) throw new ArgumentException($"The map history has no snapshot {key}.", nameof(key));
            ulong next = PinToggled(key);
            entries[index] = new Entry(next, entries[index].Seconds);
            Task moved = Serial(() =>
            {
                (string Entry, byte[] Bytes) manifest;
                using (C3MatchContainerReader reader = C3MatchContainerReader.Open(path))
                    manifest = C3WorldSnapshot.Rekeyed(reader, key, next);
                using var writer = new C3MatchContainerWriter(path);
                writer.Rekey(key, next, manifest);
                return 0;
            });
            _ = DropOldPausesAsync();
            return moved;
        }

        internal static ulong PinToggled(ulong key) => key ^ PinnedFlag;

        // An entry's world snapshot and its map: terrain, starts, Starting sets.
        internal Task<(C3WorldSnapshot Snapshot, C3SnapshotMap? Map)> LoadAsync(ulong key) => Serial(() =>
        {
            using C3MatchContainerReader reader = C3MatchContainerReader.Open(path);
            C3WorldSnapshot snapshot = C3WorldSnapshot.DecodeAsync(reader, C3WorldSnapshot.Prefix(key)).GetAwaiter().GetResult();
            try { return (snapshot, reader.SnapshotMap(key)); }
            catch
            {
                snapshot.Dispose();
                throw;
            }
        });

        // Clear play history: every pause goes, pinned ones too. An open
        // one gives way to the edit state before it, which the caller opens
        // again.
        internal Task ClearPausesAsync()
        {
            if (disposed) throw new ObjectDisposedException(nameof(C3EditorHistory));
            ulong? open = OpenKey;
            ulong? before = open is { } key && (key & PauseFlag) != 0
                ? entries.Where(entry => !entry.Pause && entry.Key < key).Select(entry => (ulong?)entry.Key).LastOrDefault()
                : open;
            List<ulong> dropped = entries.Where(entry => entry.Pause).Select(entry => entry.Key).ToList();
            entries.RemoveAll(entry => entry.Pause);
            Open = before is { } kept ? entries.FindIndex(entry => entry.Key == kept) : -1;
            return DropAsync(dropped);
        }

        // Once every operation called so far has ended: a Save copies the file.
        internal Task FlushAsync() => Serial(() => 0);

        // work reads the working file at its path, between the operations
        // before and after it: the autosave copies it (C3MapFiles.Autosave).
        internal Task ReadAsync(Action<string> work) => Serial(() =>
        {
            work(path);
            return 0;
        });

        // The oldest unpinned pauses past KeptPauses; the open one stays.
        private Task DropOldPausesAsync()
        {
            ulong? open = OpenKey;
            List<Entry> unpinned = entries.Where(entry => entry.Pause && !entry.Pinned).ToList();
            var dropped = unpinned.Take(Math.Max(0, unpinned.Count - KeptPauses))
                .Where(entry => entry.Key != open).Select(entry => entry.Key).ToHashSet();
            entries.RemoveAll(entry => dropped.Contains(entry.Key));
            Open = open is { } key ? entries.FindIndex(entry => entry.Key == key) : -1;
            return DropAsync(dropped.ToList());
        }

        private Task DropAsync(IReadOnlyList<ulong> keys)
        {
            if (keys.Count == 0) return Task.CompletedTask;
            return Serial(() =>
            {
                using var writer = new C3MatchContainerWriter(path);
                writer.Database.Transaction(() =>
                {
                    foreach (ulong key in keys) C3MatchContainer.DropSnapshots(writer.Database, "tick=@p1", checked((long)key));
                });
                return 0;
            });
        }

        private bool disposed;

        // The working file takes one operation at a time, in call order,
        // off the main thread. One that failed already failed its own
        // caller's task; the next still runs.
        private Task<T> Serial<T>(Func<T> work)
        {
            if (disposed) throw new ObjectDisposedException(nameof(C3EditorHistory));
            Task before = last;
            Task<T> next = Task.Run(async () =>
            {
                try { await before; }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    UnityEngine.Debug.Log($"C3 map history: the operation before this one failed ({exception.Message}).");
                }
                return work();
            });
            last = next;
            return next;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            // A failed operation failed its own caller's task already.
            try { last.Wait(); }
            catch (AggregateException) { }
            try { C3MatchFiles.Delete(path); }
            finally { held?.Dispose(); }
        }
    }
}
