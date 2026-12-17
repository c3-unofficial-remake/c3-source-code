// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;
using Unity.Scripting.LifecycleManagement;

namespace C3World
{
    [NoAutoStaticsCleanup]
    internal sealed class C3MatchExportStream : Stream
    {
        internal const uint Magic = 0x0245584D;
        internal const int MaximumTextBytes = 16 << 20;
        internal const byte End = 0, Row = 1;
        private const int InlineBlobBytes = 4096;
        private const int PageBytes = 8192;
        private const int PageRows = 64;

        // The order is part of the stream, including foreign key dependencies.
        // Blobs larger than a page are always in the last field of their row.
        [C3Runtime.C3ProcessShared("constant export table layout")]
        internal static readonly Table[] Tables =
        {
            new("sids", "kind,idx", "iiss"),
            new("parts", "name", "sib", columns: "name,raw_size", blob: "data"),
            new("snapshots", "tick", "idssis", columns: "@p1,game_seconds,saved_at,@p3,feed_seq,rules"),
            new("snapshot_parts", "tick,name", "isib", columns: "@p1,name,raw_size", blob: "data"),
            new("checkpoints", "name", "si", saveOnly: true),
            new("replay_feed", "seq", "iiib", columns: "seq,first_tick,raw_size", blob: "data"),
            new("replay_checkpoints", "tick", "iiib", columns: "tick,resume_seq,raw_size", blob: "data"),
            new("minimap", "tick,layer", "isib", columns: "tick,layer,raw_size", blob: "data"),
            new("statistics", "tick,slot", "iiib", columns: "@p1,slot,raw_size", blob: "data"),
            new("bot_events", "seq", "iiiss"),
            new("bot_log", "seq", "iiiiss"),
            new("actions", "seq", "iiiiiiiib", columns: "seq,tick,slot,bot,kind,outcome,reason,protocol", blob: "body"),
            new("terrain_chunks", "hash", "biii"),
            new("terrain_packs", "id", "iib", columns: "id,raw_size", blob: "data"),
            new("images", "id", "isiinib", columns: "id,kind,tick,player_slot,snapshot,raw_size", blob: "data")
        };

        internal sealed class Table
        {
            public Table(string name, string key, string fields, bool saveOnly = false, string? blob = null,
                string? columns = null)
            {
                Name = name;
                Fields = fields;
                SaveOnly = saveOnly;
                Blob = blob;
                Keys = key.Split(',');
                Order = key;
                Columns = blob != null
                    ? $"{columns},length({blob}),CASE WHEN length({blob})<={InlineBlobBytes} THEN {blob} END,rowid"
                    : columns ?? "*";
                Insert = $"INSERT INTO {name} VALUES({Parameters(fields.Length, 1)})";
            }

            public string Name { get; }
            public string Fields { get; }
            public bool SaveOnly { get; }
            public string? Blob { get; }
            public string[] Keys { get; }
            public string Order { get; }
            public string Columns { get; }
            public string Insert { get; }
        }

        private readonly string path;
        private readonly Action release;
        private readonly bool replay;
        private readonly long tick, feedEnd, eventsEnd, logEnd, actionsEnd, imagesEnd;
        private readonly C3MatchExportPins pins;
        private readonly Dictionary<long, C3MatchExportPins.Version> versions = new();
        private readonly SortedDictionary<long, bool> snapshots = new();
        private readonly long[] snapshotTicks, statisticsTicks, terrainPacks;
        private readonly HashSet<Guid> terrainChunks = new();
        private readonly MemoryStream page = new(PageBytes);
        private readonly BinaryWriter writer;
        private object[]? lastKey;
        private int tableIndex;
        private int scopeIndex;
        private int blobOffset;
        private int blobLength;
        private long blobRowId;
        private int disposed;

        internal ulong Tick => (ulong)tick;
        internal long EstimatedBytes { get; }

        // Captured on the recorder's worker in the transaction that wrote the
        // snapshot. No later recorder entry can advance any of these bounds.
        internal C3MatchExportStream(string path, C3MatchContainerWriter source, ulong tick, string name, bool replay,
            Action release)
        {
            this.path = path;
            this.tick = checked((long)tick);
            this.replay = replay;
            this.release = release;
            C3MatchDatabase db = source.Database;
            feedEnd = source.FeedLength;
            if (replay && feedEnd == 0) throw new InvalidDataException("The match has no replay feed.");
            eventsEnd = Max(db, "bot_events", "seq");
            logEnd = Max(db, "bot_log", "seq");
            actionsEnd = Max(db, "actions", "seq");
            imagesEnd = Max(db, "images", "id");
            long usedPages = db.ScalarLong("PRAGMA page_count") - db.ScalarLong("PRAGMA freelist_count");
            EstimatedBytes = Math.Clamp(usedPages * db.ScalarLong("PRAGMA page_size"), 1, C3MatchFiles.MaximumTransferBytes);

            C3MatchMeta meta = source.Meta.Clone();
            meta.name = name;
            meta.finished = true;
            writer = new BinaryWriter(page, Encoding.UTF8, leaveOpen: true);
            writer.Write(Magic);
            writer.Write(replay);
            writer.Write(tick);
            WriteBytes(writer, meta.ToJson(), MaximumTextBytes);
            page.Position = 0;

            using var decompressor = C3MatchContainer.NewDecompressor();
            void Terrain(SqliteDataReader row, int index)
            {
                byte[] record = C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(index + 1), row.GetInt64(index));
                foreach (byte[] hash in C3TerrainChunks.Hashes(record)) terrainChunks.Add(new Guid(hash));
            }
            db.Query("SELECT raw_size,data FROM parts WHERE name=@p1", row => Terrain(row, 0), C3MatchWorldCodec.TerrainEntry);
            db.Scan("SELECT s.tick,p.raw_size,p.data FROM snapshots s JOIN snapshot_parts p ON p.tick=s.tick AND p.name=@p1 " +
                "WHERE s.tick<=@p2 ORDER BY s.tick", row =>
            {
                long at = row.GetInt64(0);
                snapshots.Add(at, replay || at != this.tick);
                Terrain(row, 1);
            }, C3MatchContainer.TerrainPart, this.tick);
            if (!replay) snapshots[this.tick] = false;
            snapshotTicks = snapshots.Keys.ToArray();
            var packs = new SortedSet<long>();
            db.Scan("SELECT hash,pack FROM terrain_chunks", row =>
            {
                if (terrainChunks.Contains(new Guid(row.GetFieldValue<byte[]>(0)))) packs.Add(row.GetInt64(1));
            });
            terrainPacks = packs.ToArray();
            var statistics = new List<long>();
            db.Scan("SELECT DISTINCT statistics.tick FROM statistics LEFT JOIN snapshots s ON s.tick=statistics.tick " +
                "WHERE statistics.tick<=@p1 AND (@p2 OR statistics.tick=@p1 OR s.kind='map' OR s.tick IS NULL) ORDER BY statistics.tick",
                row => statistics.Add(row.GetInt64(0)), this.tick, replay);
            statisticsTicks = statistics.ToArray();
            pins = source.ExportPins;
            foreach (long at in snapshotTicks.Concat(statisticsTicks).Distinct())
                versions.Add(at, pins.PinCurrent(at));
        }

        internal IEnumerable<long> RetainedTicks => versions.Keys;

        private static long Max(C3MatchDatabase db, string table, string key) =>
            db.ScalarLong($"SELECT coalesce(max({key}),0) FROM {table}");

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!CanRead) throw new ObjectDisposedException(nameof(C3MatchExportStream));
            int read = 0;
            C3MatchDatabase? db = null;
            try
            {
                while (read < count)
                {
                    read += page.Read(buffer, offset + read, count - read);
                    if (read == count || tableIndex == Tables.Length) break;
                    db ??= OpenPageReader();
                    if (blobOffset < blobLength)
                    {
                        int length = Math.Min(count - read, blobLength - blobOffset);
                        ReadBlob(db, Tables[tableIndex], buffer, offset + read, length);
                        blobOffset += length;
                        read += length;
                    }
                    else FillPage(db);
                }
            }
            finally { db?.Dispose(); }
            return read;
        }

        private C3MatchDatabase OpenPageReader() => new(path, liveReader: true, exportReader: true);

        private void FillPage(C3MatchDatabase db)
        {
            page.SetLength(0);
            page.Position = 0;
            Table table = Tables[tableIndex];
            blobLength = blobOffset = 0;
            bool any = false;
            long[]? scoped = table.Name switch
            {
                "snapshots" or "snapshot_parts" => snapshotTicks,
                "statistics" => statisticsTicks,
                "terrain_packs" => terrainPacks,
                _ => null
            };
            if (table.Name == "checkpoints" && !replay)
            {
                writer.Write(Row);
                WriteBytes(writer, Encoding.UTF8.GetBytes(C3MatchCheckpoint.Save), MaximumTextBytes);
                writer.Write(tick);
            }
            else if ((!replay || !table.SaveOnly) && (scoped == null || scopeIndex < scoped.Length))
            {
                (string filter, object[] values) = scoped == null ? Filter(table.Name) : ScopedFilter(table.Name, scoped[scopeIndex]);
                string seek = scoped == null ? table.Order : table.Keys.Last();
                int skip = scoped == null ? 0 : 1;
                if (lastKey == null || table.Keys.Length > skip)
                {
                    if (lastKey != null)
                    {
                        filter += " AND " + KeyTest(seek, table.Keys.Length - skip, values.Length + 1);
                        values = values.Concat(lastKey.Skip(skip)).ToArray();
                    }
                    db.ReadPage($"SELECT {table.Order},{table.Columns} FROM {table.Name} WHERE {filter} ORDER BY {table.Order} LIMIT {PageRows}", row =>
                    {
                        any = true;
                        lastKey = new object[table.Keys.Length];
                        for (int index = 0; index < lastKey.Length; index++) lastKey[index] = row.GetValue(index);
                        if (Include(table.Name, row)) WriteRow(table, row);
                        return page.Length < PageBytes && blobLength == 0;
                    }, values);
                }
                if (!any && scoped != null)
                {
                    scopeIndex++;
                    lastKey = null;
                    return;
                }
            }
            if (!any)
            {
                writer.Write(End);
                tableIndex++;
                scopeIndex = 0;
                lastKey = null;
            }
            page.Position = 0;
        }

        private (string Filter, object[] Values) Filter(string table) => table switch
        {
            "replay_feed" => ("seq<@p1 AND first_tick<=@p2", new object[] { feedEnd, tick }),
            "replay_checkpoints" => ("tick<=@p1 AND resume_seq<@p2", new object[] { tick, feedEnd }),
            "minimap" => ("tick<=@p1", new object[] { tick }),
            "bot_events" => ("seq<=@p1 AND tick<=@p2", new object[] { eventsEnd, tick }),
            "bot_log" => ("seq<=@p1 AND tick<=@p2", new object[] { logEnd, tick }),
            "actions" => ("seq<=@p1 AND tick<=@p2", new object[] { actionsEnd, tick }),
            "images" => ("id<=@p1 AND tick<=@p2", new object[] { imagesEnd, tick }),
            _ => ("1", Array.Empty<object>())
        };

        private (string, object[]) ScopedFilter(string table, long at)
        {
            const string scope = "tick=CASE WHEN EXISTS (SELECT 1 FROM snapshots WHERE tick=@p2) THEN @p2 ELSE @p1 END";
            return table switch
            {
                "snapshots" => (scope, new object[] { at, versions[at].Previous, snapshots[at] ? C3SnapshotKind.Map : C3SnapshotKind.Save }),
                "snapshot_parts" when snapshots[at] => (scope + " AND name=@p3", new object[] { at, versions[at].Previous, C3MatchContainer.TerrainPart }),
                "terrain_packs" => ("id=@p1", new object[] { at }),
                _ => (scope, new object[] { at, versions[at].Previous })
            };
        }

        private bool Include(string table, SqliteDataReader row) => table switch
        {
            "terrain_chunks" => terrainChunks.Contains(new Guid(row.GetFieldValue<byte[]>(0))),
            "images" => row.IsDBNull(5) || snapshots.ContainsKey(row.GetInt64(5)),
            _ => true
        };

        private void WriteRow(Table table, SqliteDataReader row)
        {
            writer.Write(Row);
            for (int index = 0; index < table.Fields.Length; index++)
            {
                int column = table.Keys.Length + index;
                switch (table.Fields[index])
                {
                    case 'i': writer.Write(row.GetInt64(column)); break;
                    case 'd': writer.Write(row.GetDouble(column)); break;
                    case 's': WriteBytes(writer, Encoding.UTF8.GetBytes(row.GetString(column)), MaximumTextBytes); break;
                    case 'n':
                        bool present = !row.IsDBNull(column);
                        writer.Write(present);
                        if (present) writer.Write(row.GetInt64(column));
                        break;
                    case 'b' when table.Blob != null:
                        long length = row.GetInt64(column);
                        if (length < 0 || length > C3MatchDatabase.MaximumBlobBytes)
                            throw new InvalidDataException("Oversized match export payload.");
                        writer.Write((int)length);
                        if (length <= InlineBlobBytes) writer.Write(row.GetFieldValue<byte[]>(column + 1));
                        else
                        {
                            blobLength = (int)length;
                            blobRowId = row.GetInt64(column + 2);
                        }
                        break;
                    case 'b': WriteBytes(writer, row.GetFieldValue<byte[]>(column), C3MatchDatabase.MaximumBlobBytes); break;
                }
            }
        }

        private void ReadBlob(C3MatchDatabase db, Table table, byte[] buffer, int offset, int count) =>
            db.ReadBlob(table.Name, table.Blob!, blobRowId, blobOffset, buffer, offset, count);

        private static string KeyTest(string key, int count, int first) => count == 1
            ? $"{key}>@p{first}"
            : $"({key})>({Parameters(count, first)})";

        private static string Parameters(int count, int first) =>
            string.Join(",", Enumerable.Range(first, count).Select(number => "@p" + number));

        private static void WriteBytes(BinaryWriter output, byte[] bytes, int maximum)
        {
            if (bytes.Length > maximum) throw new InvalidDataException("Oversized match export field.");
            output.Write(bytes.Length);
            output.Write(bytes);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                writer.Dispose();
                page.Dispose();
                try { pins.Release(versions.Values); }
                finally { release(); }
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => Volatile.Read(ref disposed) == 0;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
