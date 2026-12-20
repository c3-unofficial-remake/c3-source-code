// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using UnityEngine;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace C3World
{
    // Recorder authoring is independent of the feed. A playback writes its
    // standalone file; the editor also keeps its working copy up to date.
    internal sealed class C3ReplayRecorderPart : IDisposable
    {
        internal const string Entry = "replay/recorder.bin";
        // A saved map's recorder edits the editor holds unsaved, beside the
        // authoring Save wrote.
        internal const string WorkingEntry = "replay/recorder-working.bin";
        private const int ClosingBusyMilliseconds = 200;
        private Action<byte[], bool>? write;
        private readonly Action<byte[]>? keepWorking;
        private byte[]? pending;
        private bool disposed;
        private int attempts;

        internal C3ReplayRecorderPart(byte[]? data = null, Action<byte[], bool>? write = null, Action<byte[]>? keepWorking = null)
        {
            Data = data;
            this.write = write;
            this.keepWorking = keepWorking;
        }

        internal byte[]? Data { get; set; }
        internal bool HasPendingFileWrite => pending != null;
        internal event Action<bool>? FlushRequested;
        internal void Flush(bool final = false)
        {
            int before = attempts;
            FlushRequested?.Invoke(final);
            // A document may have tried while handling the request. The
            // closing wait applies once, also after that document is gone.
            if (pending != null && attempts == before) WritePending(final);
        }

        // writing: a test's look at each write's connection as it opens.
        internal static C3ReplayRecorderPart Open(string path, C3MatchMeta opened, byte[]? data,
            System.Collections.Generic.IReadOnlyList<string>? migrations = null, Action<C3MatchDatabase>? writing = null)
        {
            var part = new C3ReplayRecorderPart(data);
            part.BindFile(path, opened, data, migrations: migrations, writing: writing);
            return part;
        }

        internal void BindFile(string path, C3MatchMeta opened, byte[]? data, Func<bool>? writable = null,
            System.Collections.Generic.IReadOnlyList<string>? migrations = null, Action<C3MatchDatabase>? writing = null)
        {
            UnbindFile();
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) return;
                var identity = Identity(opened);
                byte[]? expected = data;
                write = (bytes, final) =>
                {
                    if (writable?.Invoke() == false) return;
                    using var database = new C3MatchDatabase(path, writable: true, standalone: true, migrations: migrations,
                        standaloneBusyMilliseconds: final ? ClosingBusyMilliseconds : 0);
                    writing?.Invoke(database);
                    byte[] compressed = Compress(bytes);
                    database.Transaction(() =>
                    {
                        if (database.ScalarText("PRAGMA journal_mode") != "delete")
                            throw new IOException("The match file cannot be written as a standalone file.");
                        if (Identity(C3MatchContainer.ReadMeta(database)) != identity)
                            throw new IOException("Another match replaced the file opened for viewing.");
                        byte[]? current = null;
                        using var decompressor = C3MatchContainer.NewDecompressor();
                        database.Query("SELECT raw_size,data FROM parts WHERE name=@p1", row =>
                            current = C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(1), row.GetInt64(0)), Entry);
                        if ((current == null) != (expected == null) || !current.AsSpan().SequenceEqual(expected))
                            throw new IOException("Another viewing changed the stored recorder authoring.");
                        database.Execute("INSERT OR REPLACE INTO parts VALUES(@p1,@p2,@p3)", Entry, bytes.Length, compressed);
                    });
                    expected = bytes;
                };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
            }
        }

        // A saved map in the editor: edits wait in the map's working part
        // until Save, which writes saved; back at saved, the part goes.
        // enabled: the editor's autosave, off keeping edits in memory.
        internal void BindWorking(string path, byte[] saved, Func<bool> enabled)
        {
            UnbindFile();
            write = (bytes, final) =>
            {
                if (!enabled()) return;
                using var database = new C3MatchDatabase(path, writable: true, standalone: true,
                    standaloneBusyMilliseconds: final ? ClosingBusyMilliseconds : 0);
                if (bytes.AsSpan().SequenceEqual(saved)) database.Execute("DELETE FROM parts WHERE name=@p1", WorkingEntry);
                else database.Execute("INSERT OR REPLACE INTO parts VALUES(@p1,@p2,@p3)", WorkingEntry, bytes.Length, Compress(bytes));
            };
        }

        private static byte[] Compress(byte[] bytes)
        {
            using var compressor = new Compressor(3);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            return compressor.Wrap(bytes).ToArray();
        }

        internal void UnbindFile()
        {
            write = null;
            pending = null;
        }

        private static (string Date, string SavedAt, string Build, string Map, int Width, int Height, string Match) Identity(C3MatchMeta meta) =>
            (meta.date, meta.savedAt, meta.build, meta.map.name, meta.map.width, meta.map.height, meta.reportMatchId);

        internal bool Save(byte[] bytes, bool final = false)
        {
            if (disposed) return true;
            if (keepWorking != null && !bytes.AsSpan().SequenceEqual(Data)) keepWorking(bytes);
            Data = pending = bytes;
            return WritePending(final);
        }

        private bool WritePending(bool final)
        {
            if (disposed || write == null || pending == null)
            {
                pending = null;
                return true;
            }
            try
            {
                attempts++;
                write(pending, final);
                pending = null;
                return true;
            }
            catch (Exception exception) when (C3MatchDatabase.IsBusy(exception))
            {
                return false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                write = null;
                pending = null;
                Debug.LogWarning($"C3 keeps recorder changes for this viewing only: {exception.Message}");
                return true;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            Flush(final: true);
            disposed = true;
            if (pending != null) Debug.LogWarning("C3 could not save recorder changes: another write still holds the match file.");
        }
    }
}
