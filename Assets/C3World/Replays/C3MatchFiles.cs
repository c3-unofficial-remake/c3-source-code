// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Net;
using UnityEngine;

namespace C3World
{
    // A save or autosave a list shows: its tick, game time, when it was
    // written and the rules in effect then.
    public readonly struct C3MatchListingCheckpoint
    {
        internal C3MatchListingCheckpoint(bool auto, ulong tick, double gameSeconds, DateTime savedAt = default,
            C3MatchRules? rules = null)
        {
            Auto = auto;
            Tick = tick;
            GameSeconds = gameSeconds;
            SavedAt = savedAt;
            Rules = rules ?? C3MatchRules.Default;
        }

        public C3MatchRules Rules { get; }

        public bool Auto { get; }
        // When it was written, local time.
        public DateTime SavedAt { get; }
        public ulong Tick { get; }
        public double GameSeconds { get; }
    }

    // A match archive a list shows: its file and its metadata's metadata. A
    // file that cannot be read, or whose metadata is out of range, stays
    // listed with its problem so it can be deleted. Everything here is read
    // when the list is made, off the main thread.
    public sealed class C3MatchListing
    {
        // remote: a file on another machine (a hosted room's), named by path
        // there; nothing about it is read here.
        internal C3MatchListing(string path, C3MatchMeta meta, bool unfinished,
            string? problem = null, bool detailsLoaded = true, IReadOnlyList<C3MatchListingCheckpoint>? checkpoints = null,
            bool remote = false)
        {
            Path = path;
            Meta = meta;
            Unfinished = unfinished;
            Problem = problem ?? meta.Problem();
            DetailsLoaded = detailsLoaded;
            Checkpoints = checkpoints ?? Array.Empty<C3MatchListingCheckpoint>();
            Date = DateTime.TryParse(meta.savedAt.Length != 0 ? meta.savedAt : meta.date, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out DateTime date)
                ? date.ToLocalTime()
                : remote ? DateTime.MinValue : File.GetLastWriteTime(path);
        }

        // Why the file cannot be used, or null.
        public string? Problem { get; }

        public string Path { get; }
        internal C3MatchMeta Meta { get; private set; }
        internal bool DetailsLoaded { get; private set; }
        internal void ApplyDetails(C3MatchMeta meta)
        {
            Meta = meta;
            DetailsLoaded = true;
        }

        // Its server crashed, or it is still recording.
        public bool Unfinished { get; }

        // Unfinished and still held open by its server, in this process or
        // another: it can be neither watched, continued nor deleted until
        // the server lets go. Probed on every list, never cached.
        public bool InProgress { get; internal set; }

        // Every save and autosave the file holds, the last written first.
        public IReadOnlyList<C3MatchListingCheckpoint> Checkpoints { get; }
        public C3MatchListingCheckpoint? Save => Checkpoints.Where(each => !each.Auto).Cast<C3MatchListingCheckpoint?>().FirstOrDefault();
        public C3MatchListingCheckpoint? Auto => Checkpoints.Where(each => each.Auto).Cast<C3MatchListingCheckpoint?>().FirstOrDefault();
        // What Continue takes unless the player picks.
        public C3MatchListingCheckpoint? Latest => Checkpoints.Count == 0 ? null : Checkpoints[0];

        public bool Cheats => Meta.cheats;
        // The name Save Game gave it, else its file's.
        public string Name => Meta.name.Length != 0 ? Meta.name : System.IO.Path.GetFileNameWithoutExtension(Path);
        public IReadOnlyList<string> Players => Array.ConvertAll(Meta.players, player => player.name);
        public TimeSpan Duration => Problem == null ? TimeSpan.FromSeconds(Meta.gameSeconds) : TimeSpan.Zero;
        public bool CanWatch => Problem == null && Meta.Has(C3ReplayFeed.Section);
        public bool CanContinue => Meta.humans <= 1 && HasWorldSnapshot &&
            (Meta.players.Length == 0 || Meta.players.Any(player => player.result == C3PlayerResult.Playing));

        // A Custom Game or a room may continue it, whatever humans it seated.
        public bool HasWorldSnapshot => Problem == null &&
            Meta.Has(C3WorldSnapshot.Section);

        // The decision its load makes (C3ReplayFeed.Unopenable, and the
        // container's schema version): Development and Nightly open an
        // incompatible file anyway, with a warning.
        public bool Compatible => C3ReplayFeed.Unopenable(Meta) == null && (Meta.schemaVersion < 0 ||
            C3ReplayFeed.Problem(Meta.schemaVersion, C3MatchDatabase.OldestSchemaVersion, C3MatchDatabase.SchemaVersion) == null);

        public DateTime Date { get; }
    }

    // Match files live in the per-user data folder, one per match: the
    // server records a match into its file from the first tick, and saves
    // add checkpoints to it.
    public static class C3MatchFiles
    {
        // Lists, the list cache and orphan cleanup take maps (C3MapFiles) too.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Extensions = { C3MatchContainer.Extension, C3MapFiles.Extension };

        // A process's working files (C3UserData.Working) are outside Matches
        // so Load Game never lists them: original maps imported for a pick
        // (C3MatchImport), the saves a room receives (SaveReceiver) and a
        // joined saved match's world while it loads. They live for one pick
        // or room (DeleteTemporaryAsync); what a process left goes at a later
        // start once it is stale (DeleteLeftoversAsync). A folder per
        // process, named by its id and a random part (C3UserData.Working), so
        // players on one machine, and servers that share a data folder, never
        // remove each other's.

        // The largest file a peer takes on the save lane, a save or a packed
        // addon: what one player may make another's machine or a hosted
        // room store. A match file opens at any size.
        internal const long MaximumTransferBytes = 2L << 30;

        // Takes a save into the working folder (C3Transfer).
        internal static C3TransferReceiver SaveReceiver(string working, int asks, Func<byte[], int, bool> reply) =>
            new(C3TransferKind.Save, C3MatchFiles.MaximumTransferBytes, asks, reply, working,
                C3MatchContainer.Extension);

        // Whether path is one of this process's working files.
        public static bool IsTemporary(C3Runtime.C3UserData userData, string path) => Path.GetFullPath(path).StartsWith(
            Path.GetFullPath(userData.Working).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

        // Removes this process's working files: the match they were for has
        // started from a file of its own, or the pick or room they were for
        // is gone. Off the main thread once the path is read on it.
        public static Task DeleteTemporaryAsync(C3Runtime.C3UserData userData)
        {
            string directory = userData.Working;
            return Task.Run(() => DeleteTree(directory));
        }

        // Working files live for minutes: a folder nothing was written to for
        // this long belongs to no running process. Asking the OS whether a
        // folder's process runs aborts IL2CPP players on Linux and macOS
        // (Process.HasExited is a stub there).
        internal static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(1);

        // The one startup cleanup, before any pick, off the main thread:
        // what crashed processes left in the cache folders. Every other
        // process's working folder that is stale, the spectator recordings
        // no server holds and the editor's map histories no editor holds;
        // never a match file of the user's, and a save a crashed Save as
        // set aside goes back under its name.
        public static Task DeleteLeftoversAsync(C3Runtime.C3UserData userData)
        {
            string root = userData.WorkingRoot;
            string spectatorCache = userData.SpectatorCache;
            string editorReplays = userData.EditorReplays;
            string editorHistory = userData.EditorHistory;
            string matches = userData.Matches;
            return Task.Run(() =>
            {
                DateTime now = DateTime.UtcNow;
                DeleteLeftovers(root, now);
                DeleteLeftoverFiles(spectatorCache, "spectator-*");
                // An editor that crashed left its replay.
                DeleteLeftoverFiles(editorReplays, "editor-*");
                DeleteHistoryLeftovers(editorHistory);
                RestoreSetAside(matches, DateTimeOffset.UtcNow);
            });
        }

        // A new editor replay's path, which lives while its map is open.
        internal static string NewEditorReplay(C3Runtime.C3UserData userData)
        {
            System.IO.Directory.CreateDirectory(userData.EditorReplays);
            return Path.Combine(userData.EditorReplays, "editor-" + Guid.NewGuid().ToString("N") + C3MatchContainer.Extension);
        }

        // The match files of a pattern a crash left in a directory (including
        // unfinished .tmp staging files and their sidecars), unless a process
        // still holds one open.
        internal static void DeleteLeftoverFiles(string directory, string pattern)
        {
            if (!System.IO.Directory.Exists(directory)) return;
            foreach (string suffix in new[] { C3MatchContainer.Extension, C3MatchContainer.Extension + ".tmp" })
            {
                foreach (string file in System.IO.Directory.GetFiles(directory, pattern + suffix))
                {
                    try
                    {
                        if (IsOpen(file) || C3MatchDatabase.HeldOpen(file)) continue;
                        File.Delete(file);
                        DeleteSidecars(file);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        internal static void DeleteLeftovers(string root, DateTime now)
        {
            if (!System.IO.Directory.Exists(root)) return;
            foreach (string folder in System.IO.Directory.GetDirectories(root))
                if (Stale(folder, now)) DeleteTree(folder);
        }

        // Whether nothing in folder, the folder included, was modified for
        // LeftoverAge.
        internal static bool Stale(string folder, DateTime now)
        {
            DateTime cutoff = now - LeftoverAge;
            var root = new DirectoryInfo(folder);
            return root.LastWriteTimeUtc < cutoff && root
                .EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                .All(entry => entry.LastWriteTimeUtc < cutoff);
        }


        // A map history is live while its editor holds the history's lock:
        // a database beside it with a connection open in WAL mode, which the
        // OS keeps locked until the connection closes or the process dies,
        // so another process's probe (HeldOpen) sees it however long the
        // editor sits idle. This process's own probe cannot see it on Linux
        // and macOS, so the history is listed as open here too.
        internal static IDisposable HoldHistory(string history) => new HistoryLock(history);

        private static string LockOf(string history) => history + ".lock";

        private sealed class HistoryLock : IDisposable
        {
            private readonly string history;
            private C3MatchDatabase? database;

            public HistoryLock(string history)
            {
                this.history = history;
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(history))!);
                Delete(LockOf(history));
                database = new C3MatchDatabase(LockOf(history), create: true, recording: true);
                Opened(history);
            }

            public void Dispose()
            {
                if (database == null) return;
                database.Dispose();
                database = null;
                try { Delete(LockOf(history)); }
                finally { Closed(history); }
            }
        }

        // A history whose editor is gone: its lock is missing or nobody
        // holds it. One this process holds stays.
        internal static void DeleteHistoryLeftovers(string directory)
        {
            if (!System.IO.Directory.Exists(directory)) return;
            foreach (string file in System.IO.Directory.GetFiles(directory, "*" + C3MapFiles.Extension))
            {
                try
                {
                    string held = LockOf(file);
                    if (IsOpen(file) || File.Exists(held) && HeldOpen(held)) continue;
                    Delete(file);
                    if (File.Exists(held)) Delete(held);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Debug.Log($"C3 keeps the map history {file} until the next start: {exception.Message}");
                }
            }
        }

        // A file still open keeps its folder until the next start.
        private static void DeleteTree(string directory)
        {
            try
            {
                if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.Log($"C3 keeps working files in {directory} until the next start: {exception.Message}");
            }
        }

        // Files this OS process records into, resumes or keeps a history
        // in; Prune, the temporary recording's replacement and the startup
        // cleanup never touch them. Liveness belongs to the OS process, not
        // to one C3Process: several share an OS process (rooms in process,
        // tests), and on Linux and macOS a SQLite lock probe (HeldOpen) never
        // sees a lock its own process holds, so a set per C3Process would let
        // one root's prune delete another's open file.
        [C3Runtime.C3ProcessShared("the OS process's open match files: one root's prune spares another's")]
        private static readonly HashSet<string> Open = new(StringComparer.OrdinalIgnoreCase);
        [C3Runtime.C3ProcessShared("copy readers can belong to different game roots in the same process")]
        private static readonly Dictionary<string, Dictionary<ulong, CopyReaders>> CopyCheckpoints = new(StringComparer.OrdinalIgnoreCase);
        [C3Runtime.C3ProcessShared("publishes save copies to the filesystem")]
        private static readonly object CopyPublication = new();

        internal static void Opened(string path)
        {
            lock (Open) Open.Add(Path.GetFullPath(path));
        }

        internal static void Closed(string path)
        {
            lock (Open) Open.Remove(Path.GetFullPath(path));
        }

        private static bool IsOpen(string path)
        {
            lock (Open) return Open.Contains(Path.GetFullPath(path));
        }

        // A name for the next match file the game records into the user's
        // match files. It deletes nothing: the file joins the folder's
        // unsaved ones, and the match that records into it replaces the
        // others once it has started (Started), so a start that fails or is
        // cancelled leaves the temporary recording as it was. Null when the
        // folder cannot be prepared: the match then plays without recording.
        public static string? NewMatchFile(C3Runtime.C3UserData userData)
        {
            string directory = userData.Matches;
            if (!Prepare(directory)) return null;
            string path = NewName(directory);
            try
            {
                List<string> unsaved = Unsaved(directory);
                unsaved.Add(Path.GetFileName(path));
                WriteUnsaved(directory, unsaved);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not listed, the file stays until the player deletes it.
                Debug.LogWarning($"C3 keeps this match's file until it is deleted: {exception.Message}");
            }
            return path;
        }

        // A path for a new match file in a server's own folder, or file when
        // the server names its own. A server's folder keeps its newest `kept`
        // finished files, the new one among them, every one at 0; the files
        // named in keep (a continued match's) and the open ones stay. Pruned
        // before it returns; off the main thread. Null when the folder cannot
        // be prepared: the match then plays without recording.
        public static string? ServerMatchFile(string directory, int kept, string? file = null, params string[] keep)
        {
            if (!Prepare(directory)) return null;
            string path = file ?? NewName(directory);
            if (kept > 0) Prune(directory, kept - 1, keep.Append(path).ToArray());
            return path;
        }

        private static bool Prepare(string directory)
        {
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 plays this match without recording it: {exception.Message}");
                return false;
            }
        }

        // The folder's match files no explicit save has kept, by name, one a
        // line: the temporary recording and the files of starts that never
        // became it.
        private const string TemporaryMarker = "temporary";

        private static List<string> Unsaved(string directory)
        {
            string marker = Path.Combine(directory, TemporaryMarker);
            return File.Exists(marker)
                ? File.ReadAllLines(marker).Select(line => line.Trim()).Where(line => line.Length != 0).ToList()
                : new List<string>();
        }

        private static List<string> UnsavedOrNone(string directory)
        {
            try
            {
                return Unsaved(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        private static void WriteUnsaved(string directory, List<string> unsaved)
        {
            string marker = Path.Combine(directory, TemporaryMarker);
            if (unsaved.Count == 0) File.Delete(marker);
            else File.WriteAllLines(marker, unsaved.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        // A match recording into path has started: it is the only unsaved
        // file of its folder now, the temporary recording, and every other
        // listed file goes. One a process still has open, or one holding a
        // save (a Keep another process lost to a race), is no longer listed
        // and never deleted. A path NewMatchFile never gave (a save the
        // match goes on in, a server's file) changes nothing. Never throws:
        // the match has started whatever happens to the files before it.
        public static void Started(string path)
        {
            try
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
                string name = Path.GetFileName(path);
                List<string> unsaved = Unsaved(directory);
                if (!unsaved.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
                foreach (string other in unsaved)
                {
                    if (string.Equals(other, name, StringComparison.OrdinalIgnoreCase)) continue;
                    string previous = Path.Combine(directory, other);
                    if (File.Exists(previous) && !IsOpen(previous) && !HeldOpen(previous) && !HoldsSave(previous))
                        Delete(previous);
                }
                WriteUnsaved(directory, new List<string> { name });
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"C3 keeps the previous temporary match file: {exception}");
            }
        }

        // Whether an explicit save wrote a checkpoint into the file; one that
        // cannot be read holds none the game could continue.
        private static bool HoldsSave(string path)
        {
            try
            {
                C3MatchContainer.ReadMeta(path, out _, out List<C3MatchListingCheckpoint> checkpoints);
                return checkpoints.Any(checkpoint => !checkpoint.Auto);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // The temporary recording a match left for a file of its own:
        // nothing kept it, so it goes, unless a process still has it open,
        // a copy still reads it or a save holds it, as Started spares one.
        // Returns whether it went.
        internal static bool DeleteUnsaved(string path)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            List<string> unsaved = Unsaved(directory);
            if (unsaved.RemoveAll(name => string.Equals(name, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) == 0)
                return false;
            bool copying;
            lock (CopyCheckpoints) copying = CopyCheckpoints.TryGetValue(Path.GetFullPath(path), out var ticks) && ticks.Count != 0;
            if (copying || IsOpen(path) || HeldOpen(path) || HoldsSave(path)) return false;
            Delete(path);
            WriteUnsaved(directory, unsaved);
            return true;
        }

        // An explicit save keeps the match file: it is no longer temporary.
        internal static void Keep(string path)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            try
            {
                List<string> unsaved = Unsaved(directory);
                if (unsaved.RemoveAll(name => string.Equals(name, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) != 0)
                    WriteUnsaved(directory, unsaved);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not mark {path} as kept: {exception.Message}");
            }
        }

        // Two matches can start in the same second; the writer never
        // replaces a file either way.
        private static string NewName(string directory)
        {
            string name = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
            string unique = Path.Combine(directory, name + C3MatchContainer.Extension);
            // A listed name whose start never wrote its file is taken too:
            // the next start would delete what reused it.
            HashSet<string> listed = new(UnsavedOrNone(directory), StringComparer.OrdinalIgnoreCase);
            for (int suffix = 2; File.Exists(unique) || listed.Contains(Path.GetFileName(unique)); suffix++)
            {
                unique = Path.Combine(directory, $"{name} {suffix}{C3MatchContainer.Extension}");
            }

            return unique;
        }

        // The newest `kept` finished files stay. A file still being written,
        // one its server left unfinished, one this process has open and the
        // ones named (a match about to resume one) are never pruned.
        internal static void Prune(string directory, int kept, params string[] keep)
        {
            var skipped = new HashSet<string>(keep.Select(path => Path.GetFullPath(path)), StringComparer.OrdinalIgnoreCase);
            List<FileInfo> finished = new();
            try
            {
                foreach (string path in System.IO.Directory.EnumerateFiles(directory, "*" + C3MatchContainer.Extension))
                {
                    string full = Path.GetFullPath(path);
                    if (IsOpen(full) || skipped.Contains(full)) continue;
                    try
                    {
                        C3MatchContainer.ReadMeta(path, out bool unfinished);
                        if (!unfinished) finished.Add(new FileInfo(path));
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or
                        UnauthorizedAccessException)
                    {
                        // Not a match file this build reads: the hoster's to remove.
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 cannot prune the match files in {directory}: {exception.Message}");
                return;
            }

            finished.Sort((left, right) => right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc));
            for (int index = kept; index < finished.Count; index++)
            {
                try
                {
                    Delete(finished[index].FullName);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Debug.LogWarning($"C3 keeps the old match file {finished[index].FullName}: {exception.Message}");
                }
            }
        }

        // Match files, newest first. An unreadable file is listed with its
        // problem, logged unless quiet (a list that leaves such files out).
        // Only meta, players and checkpoints are read, and with `cached` only
        // from the files the folder's C3MatchListCache does not hold as they
        // are; call it off the main thread.
        public static List<C3MatchListing> List(string saved, bool quiet = false, bool cached = false)
        {
            DeleteOrphanCopies(saved);
            List<C3MatchListing> listings = new();
            Add(listings, saved, quiet, cached);
            listings.Sort((left, right) => right.Date.CompareTo(left.Date));
            return listings;
        }

        // The images shown are the ones saved with a checkpoint (the one
        // Continue takes by default), else the latest.
        internal static (C3MatchMeta Meta, byte[]? Screenshot, byte[]? Minimap,
            C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog? Fog, uint Player) ReadDetails(C3MatchListing listing,
            ulong? checkpointTick = null)
        {
            checkpointTick ??= listing.Latest?.Tick;
            using var file = C3MatchContainerReader.Open(listing.Path);
            string? Image(string kind, string latest)
            {
                if (checkpointTick is { } checkpoint)
                    foreach (C3MatchImage image in file.Images.Reverse())
                        if (image.Kind == kind && image.Tick == checkpoint) return image.Entry;
                return file.Contains(latest) ? latest : null;
            }
            string? screenshot = Image("screenshot", C3MatchContainer.ScreenshotEntry);
            string? background = Image("minimap", C3MatchContainer.MinimapEntry);
            C3MatchMinimap.Marker[] markers = Array.Empty<C3MatchMinimap.Marker>();
            C3MatchMinimap.Fog? fog = null;
            if (file.LatestMinimap is ulong tick)
            {
                if (file.Meta.map.width <= 0 || file.Meta.map.height <= 0)
                    throw new InvalidDataException("Invalid minimap map dimensions.");
                foreach (C3MatchFilePlayer player in file.Meta.players)
                    if (player.color < 0) throw new InvalidDataException("Invalid minimap player color.");
                string overlay = C3MatchMinimap.Entry(tick, "overlay");
                string mask = C3MatchMinimap.Entry(tick, "fog");
                if (!file.Contains(overlay) || !file.Contains(mask)) throw new InvalidDataException("Incomplete minimap sample.");
                file.ValidateDecodeBudget(new[] { overlay, mask });
                markers = C3MatchMinimap.ReadOverlay(file.Read(overlay));
                fog = C3MatchMinimap.ReadFog(file.Read(mask));
                // Fine sight is reconstructed once on this worker, never on the UI thread.
                fog.Pixels(file.MinimapPlayer);
            }
            return (file.Meta, screenshot != null ? file.Read(screenshot) : null, background != null ? file.Read(background) : null,
                markers, fog, file.MinimapPlayer);
        }

        // Where Save as puts a match file of this name in directory
        // (C3UserData.Matches, or C3UserData.Maps for a map).
        public static string SavedPath(string name, string directory)
        {
            string file = name.Trim();
            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                file = file.Replace(invalid, '_');
            }

            if (file.Length == 0)
            {
                throw new ArgumentException("A saved match needs a name.", nameof(name));
            }

            return Path.Combine(directory, file + C3MatchContainer.Extension);
        }

        // Appends the client's screenshot and minimap to a match file, live
        // or finished, at a snapshot's tick, else the latest minimap
        // sample's. Off the main thread.
        public static void AppendImages(string path, byte[]? screenshot, byte[]? minimap, ulong? snapshotTick,
            uint minimapPlayer = 0, byte[]? preview = null)
        {
            if (screenshot == null && minimap == null) return;
            using var file = new C3MatchDatabase(path, writable: true, recording: true);
            long tick = snapshotTick is ulong at ? checked((long)at) :
                file.ScalarLong("SELECT coalesce(max(tick),0) FROM minimap");
            file.Transaction(() =>
            {
                bool saved = snapshotTick != null;
                if (screenshot != null) C3MatchContainer.AppendImage(file, "screenshot", tick, screenshot, snapshot: saved);
                if (minimap != null) C3MatchContainer.AppendImage(file, "minimap", tick, minimap, minimapPlayer, saved);
                if (preview != null) C3MatchContainer.WritePreview(file, preview);
            });
        }

        // Save as: copies a match file, finished or still being written, to
        // another one with the screenshot and minimap. The copy keeps the
        // snapshot this save wrote (`snapshotTick`) alone, as its save
        // checkpoint. Without it the copy only replays: it never continues from an older tick. A copy
        // that must continue (`requireSnapshot`) fails instead, keeping the
        // file it would replace. The match file keeps neither the copy's
        // snapshot nor its images. A replayOnly copy keeps no snapshot at
        // all. Off the main thread.
        public static void Save(string match, string destination, byte[]? screenshot, byte[]? minimap,
            ulong? snapshotTick, uint minimapPlayer = 0, bool requireSnapshot = false, string? name = null,
            byte[]? preview = null, bool replayOnly = false, CancellationToken cancellationToken = default,
            bool retainSourceCheckpoint = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((replayOnly || snapshotTick == null) && requireSnapshot)
                throw new InvalidDataException("The server wrote no world snapshot; the previous save is kept.");
            string directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
            System.IO.Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + Path.GetExtension(destination) + ".tmp");
            using CopyCheckpoint? checkpoint = !retainSourceCheckpoint && snapshotTick is { } tickToCopy
                ? new CopyCheckpoint(match, tickToCopy) : null;
            try
            {
                // Full validation precedes export; the backup copies committed WAL pages.
                using (C3MatchContainerReader source = C3MatchContainerReader.Open(match))
                {
                    C3ReplayFeed.RequireReplay(source.Meta);
                }
                cancellationToken.ThrowIfCancellationRequested();
                AppendImages(match, screenshot, minimap, snapshotTick, minimapPlayer, preview);
                // Read only: the source is never upgraded or folded by its copy.
                using (var source = new C3MatchDatabase(match, verify: false))
                    source.Backup(temporary, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                checkpoint?.BackedUp();
                checkpoint?.Dispose();
                C3MatchSnapshotRow? kept;
                C3MatchMeta meta;
                using (var copied = C3MatchContainerReader.Open(temporary, verify: false))
                {
                    // A recording still being written lasts to its last record.
                    meta = C3ReplayFeed.ReadMeta(copied, out _);
                    kept = replayOnly || snapshotTick is not { } wanted ? null :
                        copied.Snapshots.FirstOrDefault(snapshot => snapshot.Tick == wanted &&
                            (snapshot.Kind != C3SnapshotKind.Map || copied.HasWorldSnapshotParts(wanted)));
                }
                bool hasSnapshot = kept != null;
                if (!hasSnapshot && requireSnapshot)
                    throw new InvalidDataException("The server wrote no world snapshot; the previous save is kept.");
                using (var writer = new C3MatchContainerWriter(temporary))
                {
                    writer.Transaction(copy =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // A live source can still be serving an older capture
                        // at the same tick. Its private rows belong to the transfer.
                        writer.Database.Execute("DELETE FROM statistics WHERE tick BETWEEN @p1 AND @p2",
                            C3MatchExportPins.FirstArchiveTick, C3MatchExportPins.LastArchiveTick);
                        writer.Database.Execute("DELETE FROM snapshots WHERE tick BETWEEN @p1 AND @p2",
                            C3MatchExportPins.FirstArchiveTick, C3MatchExportPins.LastArchiveTick);
                        if (!hasSnapshot)
                        {
                            // A copy that only replays keeps its statistics,
                            // which its scores read, even those written with
                            // a snapshot it drops, as a server's stop does,
                            // and keeps map terrain snapshots for Watch.
                            writer.Database.Execute(
                                "DELETE FROM snapshot_parts WHERE name!=@p1 AND tick IN (SELECT tick FROM snapshots WHERE kind!=@p2)",
                                C3MatchContainer.TerrainPart, C3SnapshotKind.Map);
                            writer.Database.Execute(
                                "DELETE FROM checkpoints WHERE tick IN (SELECT tick FROM snapshots WHERE kind!=@p1)",
                                C3SnapshotKind.Map);
                            writer.Database.Execute(
                                "UPDATE snapshots SET kind=@p1 WHERE kind!=@p1 AND tick IN (SELECT tick FROM snapshot_parts WHERE name=@p2)",
                                C3SnapshotKind.Map, C3MatchContainer.TerrainPart);
                            writer.Database.Execute("DELETE FROM snapshots WHERE kind!=@p1", C3SnapshotKind.Map);
                            C3MatchContainer.DropChunks(writer.Database);
                        }
                        else
                        {
                            long tick = checked((long)snapshotTick!.Value);
                            // Earlier world checkpoints carrying edited terrain
                            // become terrain-only map snapshots so Watch keeps
                            // terrain history without keeping older world state.
                            const string earlierTerrain =
                                "tick<@p1 AND kind!=@p2 AND tick IN (SELECT tick FROM snapshot_parts WHERE name=@p3)";
                            writer.Database.Execute(
                                "DELETE FROM snapshot_parts WHERE name!=@p3 AND tick IN (SELECT tick FROM snapshots WHERE " + earlierTerrain + ")",
                                tick, C3SnapshotKind.Map, C3MatchContainer.TerrainPart);
                            writer.Database.Execute(
                                "DELETE FROM checkpoints WHERE tick IN (SELECT tick FROM snapshots WHERE " + earlierTerrain + ")",
                                tick, C3SnapshotKind.Map, C3MatchContainer.TerrainPart);
                            writer.Database.Execute(
                                "DELETE FROM statistics WHERE tick IN (SELECT tick FROM snapshots WHERE " + earlierTerrain + ")",
                                tick, C3SnapshotKind.Map, C3MatchContainer.TerrainPart);
                            writer.Database.Execute(
                                "UPDATE snapshots SET kind=@p2 WHERE " + earlierTerrain,
                                tick, C3SnapshotKind.Map, C3MatchContainer.TerrainPart);
                            cancellationToken.ThrowIfCancellationRequested();
                            C3MatchContainer.DropSnapshots(writer.Database, "tick!=@p1 AND NOT (kind=@p2 AND tick<=@p1)", tick, C3SnapshotKind.Map);
                            writer.Database.Execute("UPDATE snapshots SET kind=@p1 WHERE tick=@p2", C3SnapshotKind.Save, tick);
                            writer.Database.Execute("INSERT OR REPLACE INTO checkpoints VALUES(@p1,@p2)", C3MatchCheckpoint.Save, tick);
                            // The copy ends at its snapshot: what the file wrote
                            // after it would stand as the copy's.
                            foreach (string rows in new[] { "minimap", "statistics", "images" })
                                writer.Database.Execute($"DELETE FROM {rows} WHERE tick>@p1", tick);
                        }
                        meta.name = name ?? Path.GetFileNameWithoutExtension(destination);
                        // Lists as saved when its snapshot was taken.
                        if (kept != null) meta.savedAt = kept.SavedAt;
                        meta.finished = true;
                        copy.WriteMeta(meta);
                    });
                    writer.CompactAfterDeletion(cancellationToken);
                }

                PublishCopy(temporary, destination, cancellationToken);
                // A save under a name the folder lists as unsaved is kept.
                Keep(destination);
                Refresh(destination);
            }
            catch
            {
                Delete(temporary);
                throw;
            }
        }

        internal static void PublishCopy(string temporary, string destination, CancellationToken cancellationToken, Action? afterStaging = null)
        {
            lock (CopyPublication)
            {
                // A cancellation before the rename must leave the former
                // save's sidecars usable with its original database.
                var previousSidecars = new List<(string Original, string Staged)>();
                try
                {
                    foreach (string suffix in SidecarSuffixes)
                    {
                        string original = destination + suffix;
                        if (!File.Exists(original)) continue;
                        string staged = temporary + ".previous" + suffix;
                        cancellationToken.ThrowIfCancellationRequested();
                        File.Move(original, staged);
                        previousSidecars.Add((original, staged));
                    }

                    bool replacing = File.Exists(destination);
                    afterStaging?.Invoke();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (replacing) File.Replace(temporary, destination, null);
                    else File.Move(temporary, destination);
                }
                catch
                {
                    foreach ((string original, string staged) in previousSidecars)
                    {
                        try { File.Move(staged, original); }
                        catch (Exception exception) { Debug.LogException(exception); }
                    }
                    throw;
                }
                foreach ((_, string staged) in previousSidecars) File.Delete(staged);
            }
        }

        // Reservations include copies whose snapshots are still queued on
        // the recorder. Each holds the row until its backup has read it.
        internal sealed class CopyCheckpoint : IDisposable
        {
            private readonly string match;
            private readonly ulong tick;
            private readonly CopyReaders readers;
            private readonly bool liveOnly;
            private bool released;

            public CopyCheckpoint(string match, ulong tick, Func<ulong, bool>? isRetained = null, bool liveOnly = false)
            {
                this.match = Path.GetFullPath(match);
                this.tick = tick;
                this.liveOnly = liveOnly;
                lock (CopyCheckpoints)
                {
                    if (!CopyCheckpoints.TryGetValue(this.match, out var ticks))
                        CopyCheckpoints[this.match] = ticks = new();
                    if (!ticks.TryGetValue(tick, out readers))
                        ticks[tick] = readers = new();
                    readers.Count++;
                    readers.IsRetained ??= isRetained;
                }
            }

            public void Written()
            {
                lock (CopyCheckpoints) readers.Written = true;
            }

            public void BackedUp()
            {
                lock (CopyCheckpoints) readers.Copied = true;
            }

            public void Dispose()
            {
                lock (CopyCheckpoints)
                {
                    if (released) return;
                    released = true;
                    if (--readers.Count != 0 || readers.Cleaning) return;
                    if (!readers.Written && !readers.Copied)
                    {
                        Forget();
                        return;
                    }
                    readers.Cleaning = true;
                }

                try
                {
                    if (readers.IsRetained?.Invoke(tick) == true)
                    {
                        Retire();
                        return;
                    }
                    using var source = new C3MatchDatabase(match, writable: true, recording: true);
                    if (liveOnly && source.ScalarText("PRAGMA journal_mode") != "wal")
                    {
                        Retire();
                        return;
                    }
                    source.Transaction(() =>
                    {
                        // The SQLite write lock orders this deletion before
                        // snapshots enqueued after the last-reader check.
                        if (Retire() && readers.IsRetained?.Invoke(tick) != true)
                            DropCopySnapshot(source, tick, readers.Copied);
                    });
                }
                catch
                {
                    Retire();
                    throw;
                }
            }

            private bool Retire()
            {
                lock (CopyCheckpoints)
                {
                    if (!readers.Cleaning) return false;
                    readers.Cleaning = false;
                    if (readers.Count != 0) return false;
                    Forget();
                    return true;
                }
            }

            private void Forget()
            {
                var ticks = CopyCheckpoints[match];
                ticks.Remove(tick);
                if (ticks.Count == 0) CopyCheckpoints.Remove(match);
            }
        }

        private sealed class CopyReaders
        {
            public int Count;
            public bool Written;
            public bool Copied;
            public bool Cleaning;
            public Func<ulong, bool>? IsRetained;
        }

        internal static void ReleaseCopyCheckpoint(CopyCheckpoint? checkpoint)
        {
            try { checkpoint?.Dispose(); }
            catch (FileNotFoundException) { }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private static void DropCopySnapshot(C3MatchDatabase source, ulong tick, bool copied)
        {
            long droppedAt = checked((long)tick);
            C3MatchContainer.DropSnapshots(source, "tick=@p1 AND kind='copy'", droppedAt);
            if (!copied) return;
            source.Execute(
                "DELETE FROM snapshot_parts WHERE tick=@p1 AND name!=@p2 AND tick IN " +
                "(SELECT tick FROM snapshots WHERE tick=@p1 AND kind=@p3)",
                droppedAt, C3MatchContainer.TerrainPart, C3SnapshotKind.Map);
        }

        // A save made on the match server and received here becomes the
        // saved match at destination, replacing one there, with the client's
        // screenshot and minimap at its checkpoint. Off the main thread.
        public static void KeepReceived(string received, string destination, byte[]? screenshot, byte[]? minimap,
            ulong? snapshotTick, uint minimapPlayer, CancellationToken cancellationToken = default)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + C3MatchContainer.Extension + ".tmp");
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                System.IO.Directory.CreateDirectory(directory);
                File.Move(received, temporary);
                // From another machine: checked before anything writes it.
                using (C3MatchContainerReader.Open(temporary)) { }
                AppendImages(temporary, screenshot, minimap, snapshotTick, minimapPlayer);
                PublishCopy(temporary, destination, cancellationToken);
                // A save under a name the folder lists as unsaved is kept.
                Keep(destination);
                Refresh(destination);
            }
            finally
            {
                Delete(temporary);
                Delete(received);
            }
        }

        internal static void AssembleReceived(string received, string destination, ulong tick, bool replay,
            CancellationToken cancellationToken = default, byte[]? screenshot = null, byte[]? minimap = null,
            uint minimapPlayer = 0)
        {
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                C3MatchImportStream.Assemble(received, temporary, tick, replay, cancellationToken);
                AppendImages(temporary, screenshot, minimap, replay ? null : tick, minimapPlayer);
                PublishCopy(temporary, destination, cancellationToken);
                Keep(destination);
                Refresh(destination);
            }
            finally
            {
                Delete(temporary);
                Delete(received);
            }
        }

        // Continue as new match: a new match file beside this one, cut back
        // to a checkpoint (C3MatchContainer.CutAfter), which the match then
        // goes on in; this file stays as it is. Off the main thread.
        // directory: where the new file goes, beside this one unless named.
        // Returns the new file. migrations: a test's ladder (C3MatchDatabase).
        public static string Fork(string match, ulong tick, string? directory = null,
            IReadOnlyList<string>? migrations = null)
        {
            directory ??= Path.GetDirectoryName(Path.GetFullPath(match))!;
            System.IO.Directory.CreateDirectory(directory);
            return Cut(match, tick, NewName(directory), migrations: migrations);
        }

        // The editor's replay of a match file opened at a checkpoint: a
        // working copy (NewEditorReplay) cut back to it, which the editor's
        // recorder goes on in (C3EditorReplayRecorder.Continue); the file
        // stays as it is. Off the main thread.
        internal static string EditorCopy(string match, ulong tick, C3Runtime.C3UserData userData) =>
            Cut(match, tick, NewEditorReplay(userData), editor: true);

        private static string Cut(string match, ulong tick, string destination, bool editor = false,
            IReadOnlyList<string>? migrations = null)
        {
            string temporary = destination + ".tmp";
            Delete(temporary);
            try
            {
                // Read only: the copy's writer climbs the ladder, never the source.
                using (var source = new C3MatchDatabase(match, verify: false, migrations: migrations))
                    source.Backup(temporary);
                using (var writer = new C3MatchContainerWriter(temporary, migrations: migrations))
                {
                    C3MatchMeta meta = writer.Meta.Clone();
                    writer.Transaction(copy =>
                    {
                        long at = checked((long)tick);
                        meta.gameSeconds = copy.Database.ScalarLong("SELECT count(*) FROM snapshots WHERE tick=@p1", at) == 0
                            ? throw new InvalidDataException($"The match file has no checkpoint at tick {tick}.")
                            : (double)at / Math.Max(1, meta.ticksPerSecond);
                        copy.CutAfter(at);
                        // No results or scores from the cut-off future.
                        foreach (C3MatchFilePlayer player in meta.players)
                        {
                            player.result = C3PlayerResult.Playing;
                            player.score = 0;
                        }
                        meta.finished = true;
                        if (editor) meta.kind = C3EditorReplay.Kind;
                        copy.WriteMeta(meta);
                    });
                    writer.CompactAfterDeletion();
                }

                File.Move(temporary, destination);
                Refresh(destination);
                return destination;
            }
            catch
            {
                Delete(temporary);
                throw;
            }
        }

        // The file a server's continued match records into, so it keeps the
        // replay from the match's start, and the checkpoint it continues:
        // by tick, by game minute or else the last saved. One of directory's
        // own files goes on in itself from its last checkpoint; anything
        // else goes on in a cut copy (Fork) in directory, which no one is
        // asked about there, so an earlier checkpoint drops nothing.
        // The lobby names the original save even when the copy gets a new
        // filename. Off the main thread.
        public static (string Path, ulong Tick, string Title) Continuing(string save, ulong? tick, int? minute, string directory)
        {
            ulong at;
            bool last;
            string title;
            using (C3MatchContainerReader archive = C3MatchContainerReader.Open(save))
            {
                title = C3SavedGame.NameOf(archive, save);
                at = C3WorldSnapshot.Checkpoint(archive, tick, minute);
                last = archive.Snapshots.Where(snapshot => snapshot.Kind != C3SnapshotKind.Map).All(snapshot => snapshot.Tick <= at);
            }
            bool own = string.Equals(Path.GetDirectoryName(Path.GetFullPath(save)),
                Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
            return (own && last ? save : Fork(save, at, directory), at, title);
        }

        // A working file a match goes on in (a save handed over with its
        // room), copied whole into directory under a new name, since the
        // working file goes once the match started. Off the main thread.
        // Returns the new file.
        public static string Adopt(string match, string directory)
        {
            System.IO.Directory.CreateDirectory(directory);
            string destination = NewName(directory);
            File.Copy(match, destination);
            return destination;
        }

        public static void Delete(string path)
        {
            File.Delete(path);
            DeleteSidecars(path);
            Refresh(path);
        }

        // A recording goes on in destination from its file as it stands
        // (C3SaveKind.SaveAs): the file so far, read as a live copy reads it,
        // becomes destination, which must not exist yet. Off the main thread.
        internal static void Branch(string match, string destination)
        {
            if (File.Exists(destination)) throw new IOException($"{Path.GetFileName(destination)} already exists.");
            string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!,
                Guid.NewGuid().ToString("N") + Path.GetExtension(destination) + ".tmp");
            try
            {
                using (var source = new C3MatchDatabase(match, verify: false))
                    source.Backup(temporary, CancellationToken.None);
                lock (CopyPublication) File.Move(temporary, destination);
            }
            catch
            {
                Delete(temporary);
                throw;
            }
            Refresh(destination);
        }

        // Moves a save that a Save as replaces out of its name until the
        // match goes on in a new file there (Branch, which never replaces
        // one); null when there is none. A file a process has open stays.
        // The staged name ends in AsideSuffix, which no sweep of temporary
        // copies takes, and says what it replaced and when, so a start after
        // a crash puts it back (RestoreSetAside). The file moves first, then
        // its sidecars; a move that fails puts back what moved.
        internal static string? SetAside(string path)
        {
            if (!File.Exists(path)) return null;
            if (IsOpen(path) || HeldOpen(path)) throw new IOException($"{Path.GetFileName(path)} is in use.");
            string staged = path + "." + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) +
                "-" + Guid.NewGuid().ToString("N")[..8] + AsideSuffix;
            lock (CopyPublication)
            {
                File.Move(path, staged);
                var moved = new List<string>();
                try
                {
                    foreach (string suffix in SidecarSuffixes)
                    {
                        if (!File.Exists(path + suffix)) continue;
                        File.Move(path + suffix, staged + suffix);
                        moved.Add(suffix);
                    }
                }
                catch
                {
                    foreach (string suffix in moved)
                    {
                        try { File.Move(staged + suffix, path + suffix); }
                        catch (Exception exception) { Debug.LogException(exception); }
                    }
                    File.Move(staged, path);
                    throw;
                }
            }
            Refresh(path);
            return staged;
        }

        internal const string AsideSuffix = ".aside";

        // The save set aside goes back under its name, unless a file took
        // it. True when it went back; false when another file holds the name
        // (the one a Save as moved the match to) and the set-aside save is
        // deleted.
        internal static bool PutBack(string? staged, string path)
        {
            if (staged == null) return false;
            lock (CopyPublication)
            {
                if (File.Exists(path))
                {
                    Delete(staged);
                    return false;
                }
                File.Move(staged, path);
                foreach (string suffix in SidecarSuffixes)
                    if (File.Exists(staged + suffix)) File.Move(staged + suffix, path + suffix);
            }
            Refresh(path);
            return true;
        }

        // How long a set-aside save may be a Save as's in flight before a
        // start takes it for one a crash left.
        internal static readonly TimeSpan AsideAge = TimeSpan.FromMinutes(10);

        // Saves a crashed Save as left set aside in directory: each goes back
        // under its name unless a file took it, when it is deleted. Never
        // throws.
        internal static void RestoreSetAside(string directory, DateTimeOffset now)
        {
            try
            {
                if (!System.IO.Directory.Exists(directory)) return;
                foreach (string staged in System.IO.Directory.GetFiles(directory, "*" + AsideSuffix))
                {
                    string stem = staged[..^AsideSuffix.Length];
                    int stamp = stem.LastIndexOf('.');
                    if (stamp < 0) continue;
                    string original = stem[..stamp];
                    string mark = stem[(stamp + 1)..];
                    int dash = mark.IndexOf('-');
                    if (dash <= 0 || !long.TryParse(mark[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) ||
                        now - DateTimeOffset.FromUnixTimeSeconds(seconds) < AsideAge) continue;
                    try { PutBack(staged, original); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        Debug.LogWarning($"C3 could not restore the set-aside save {staged}: {exception.Message}");
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not look for set-aside saves in {directory}: {exception.Message}");
            }
        }

        // Whether two paths name one file: as written, or, on a file system
        // that ignores case, apart from case. A file that does not exist is
        // only its own path.
        public static bool SamePath(string left, string right)
        {
            string a = Path.GetFullPath(left), b = Path.GetFullPath(right);
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;
            if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || !File.Exists(a)) return false;
            string name = Path.GetFileName(a);
            string flipped = new(name.Select(letter => char.IsUpper(letter) ? char.ToLowerInvariant(letter) : char.ToUpperInvariant(letter)).ToArray());
            return !string.Equals(flipped, name, StringComparison.Ordinal) &&
                File.Exists(Path.Combine(Path.GetDirectoryName(a)!, flipped));
        }

        // A match file was written, closed or deleted: its entry in its
        // folder's list cache, once a list made one. Never throws.
        internal static void Refresh(string path)
        {
            if (!Extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))) return;
            try
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
                if (!C3MatchListCache.Exists(directory)) return;
                C3MatchListCache cache = C3MatchListCache.Load(directory);
                var file = new FileInfo(path);
                cache.Remove(file.Name);
                if (file.Exists)
                {
                    C3MatchListing listing = Read(path, out bool cacheable, out _);
                    if (cacheable) cache.Set(file, listing);
                }
                cache.Save();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The next list reads the file itself.
            }
        }

        // Whether a server still has the match file open
        // (C3MatchDatabase.HeldOpen). Never blocks; off the main thread.
        public static bool HeldOpen(string path) => C3MatchDatabase.HeldOpen(path);

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] SidecarSuffixes = { "-wal", "-shm", "-journal" };

        internal static void DeleteSidecars(string path)
        {
            foreach (string suffix in SidecarSuffixes) File.Delete(path + suffix);
        }

        // A save's copy left behind by a process killed mid-copy.
        private static void DeleteOrphanCopies(string saved)
        {
            try
            {
                if (!System.IO.Directory.Exists(saved)) return;
                foreach (string path in Extensions.SelectMany(extension => System.IO.Directory.GetFiles(saved, "*" + extension + ".tmp")))
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(1)) Delete(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 could not clean old match copies: {exception.Message}");
            }
        }

        private static void Add(List<C3MatchListing> listings, string directory, bool quiet, bool cached)
        {
            string[] paths;
            try
            {
                if (!System.IO.Directory.Exists(directory)) return;
                paths = Extensions.SelectMany(extension => System.IO.Directory.GetFiles(directory, "*" + extension)).ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 cannot list the matches in {directory}: {exception.Message}");
                return;
            }

            C3MatchListCache? cache = cached ? C3MatchListCache.Load(directory) : null;
            // A folder of files an older build wrote fails each the same way:
            // one line per problem and per unknown rule, naming the files.
            var unreadable = new List<C3MatchListing>();
            Dictionary<string, int>? outer = C3MatchRules.BeginCountingUnknownKeys();
            Dictionary<string, int> unknownRules;
            try
            {
                foreach (string path in paths)
                {
                    var file = new FileInfo(path);
                    if (cache != null && cache.TryGet(file, out C3MatchListing known))
                    {
                        known.InProgress = known.Unfinished && HeldOpen(path);
                        listings.Add(known);
                        continue;
                    }

                    C3MatchListing listing = Read(path, out bool cacheable, out bool failed);
                    listing.InProgress = listing.Unfinished && HeldOpen(path);
                    listings.Add(listing);
                    if (failed) unreadable.Add(listing);
                    if (cacheable) cache?.Set(file, listing);
                    else cache?.Remove(file.Name);
                }
            }
            finally
            {
                unknownRules = C3MatchRules.EndCountingUnknownKeys(outer);
            }

            foreach ((string rule, int count) in unknownRules)
                Debug.LogWarning($"C3 ignores the unknown match rule '{rule}' in {count} match file{(count == 1 ? "" : "s")} in {directory}.");
            if (!quiet)
                foreach (IGrouping<string, C3MatchListing> problem in unreadable.GroupBy(listing => listing.Problem!))
                    Debug.LogWarning(problem.Count() == 1
                        ? $"C3 cannot read the match file {problem.First().Path}: {problem.Key}"
                        : $"C3 cannot read {problem.Count()} match files in {directory}: {problem.Key} " +
                          $"({string.Join(", ", problem.Select(listing => Path.GetFileName(listing.Path)))})");

            if (cache == null) return;
            cache.Keep(paths.Select(Path.GetFileName));
            cache.Save();
        }

        // A file that cannot be opened now is not cacheable: it may open on
        // the next list without changing.
        private static C3MatchListing Read(string path, out bool cacheable, out bool failed)
        {
            cacheable = true;
            failed = false;
            try
            {
                C3MatchMeta meta = C3MatchContainer.ReadMeta(path, out bool unfinished,
                    out List<C3MatchListingCheckpoint> checkpoints);
                return new C3MatchListing(path, meta, unfinished, detailsLoaded: false, checkpoints: checkpoints);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                UnauthorizedAccessException)
            {
                cacheable = exception is InvalidDataException;
                failed = true;
                return new C3MatchListing(path, new C3MatchMeta(), false, exception.Message);
            }
        }
    }
}
