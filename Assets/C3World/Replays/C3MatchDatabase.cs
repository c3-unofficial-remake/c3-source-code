// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using C3Runtime;
using SQLitePCL;
using Microsoft.Data.Sqlite;

namespace C3World
{
    // SQLite owns durability; the world, feed and snapshot codecs own payloads.
    internal sealed class C3MatchDatabase : IDisposable
    {
        internal const int ApplicationId = 0x43334D41;
        internal const int MaximumBlobBytes = 256 << 20;
        internal const int MaximumRows = ushort.MaxValue;
        private const int BackupPagesPerStep = 256;
        [C3Runtime.C3ProcessShared("counts the OS process's connections, for tests that count file opens")]
        private static int opened;
        private readonly SqliteConnection connection;
        // The ladder this connection climbs (Migrations, or a test's).
        private readonly IReadOnlyList<string> migrations;
        private readonly C3BuildKind buildKind;
        private readonly bool listing;
        private readonly bool finishWrites;
        private readonly bool writable;
        private double queryBudgetSeconds = 10;
        private CancellationToken queryCancellation;
        private SqliteTransaction transaction;
        private readonly Stopwatch queryClock = new();
        private readonly object gate = new();

        // Connections this process opened, for tests that count file opens.
        internal static int Opened => Volatile.Read(ref opened);

        // How long a statement waits out another connection's lock before it
        // fails busy: SQLite's busy timeout, or the provider's retries in
        // whole seconds when it makes them (none below zero, endless at zero).
        internal long LockWaitMilliseconds => Math.Max(ScalarLong("PRAGMA busy_timeout"),
            connection.DefaultTimeout switch { < 0 => 0, 0 => long.MaxValue, var seconds => seconds * 1000L });

        // The schema of a new file, at SchemaVersion.
        // Blobs and replay value references keep their own layout. A table
        // without payloads and keyed otherwise than by an integer can store
        // its key once. Exported payloads use rowids for incremental reads.
        internal static readonly IReadOnlyList<string> Schema = new[]
        {
            // The file's metadata (C3MatchMeta) by key.
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value ANY NOT NULL) STRICT, WITHOUT ROWID",
            // The common addons the file needs (C3MatchAddon), in load order.
            "CREATE TABLE addons (position INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, version TEXT NOT NULL) STRICT",
            // result: a C3PlayerResult, Playing until the player's match ends.
            "CREATE TABLE players (slot INTEGER PRIMARY KEY CHECK (slot BETWEEN 1 AND 32), name TEXT NOT NULL, country TEXT NOT NULL, color INTEGER NOT NULL, team INTEGER NOT NULL, result INTEGER NOT NULL, score INTEGER NOT NULL, name_key TEXT NOT NULL, bot TEXT NOT NULL, bot_key TEXT NOT NULL, bot_addon TEXT NOT NULL) STRICT",
            // The match catalog's numbering (C3SidTable): every number the
            // file stores names its (kind, idx) row.
            "CREATE TABLE sids (kind INTEGER NOT NULL, idx INTEGER NOT NULL, country TEXT NOT NULL, name TEXT NOT NULL, PRIMARY KEY (kind, idx)) STRICT, WITHOUT ROWID",
            // The file's own payloads by entry name: the world file, its
            // terrain's record, the replay's bootstrap and layouts, the preview.
            "CREATE TABLE parts (name TEXT PRIMARY KEY NOT NULL, raw_size INTEGER NOT NULL, data BLOB NOT NULL) STRICT",
            "CREATE TABLE snapshots (tick INTEGER PRIMARY KEY, game_seconds REAL NOT NULL, saved_at TEXT NOT NULL, kind TEXT NOT NULL CHECK (kind IN ('save', 'auto', 'pinned', 'copy', 'map')), feed_seq INTEGER NOT NULL CHECK (feed_seq >= 0), rules TEXT NOT NULL) STRICT",
            // A snapshot's payloads by name: the world snapshot's, each
            // slot's bot state, a pinned one's terrain and starts.
            "CREATE TABLE snapshot_parts (tick INTEGER NOT NULL REFERENCES snapshots(tick) ON DELETE CASCADE, name TEXT NOT NULL, raw_size INTEGER NOT NULL, data BLOB NOT NULL, PRIMARY KEY (tick, name)) STRICT",
            "CREATE TABLE checkpoints (name TEXT PRIMARY KEY CHECK (name IN ('save', 'auto')), tick INTEGER NOT NULL REFERENCES snapshots(tick) ON DELETE CASCADE) STRICT, WITHOUT ROWID",
            "CREATE TABLE replay_feed (seq INTEGER PRIMARY KEY, first_tick INTEGER NOT NULL, raw_size INTEGER NOT NULL, data BLOB NOT NULL) STRICT",
            "CREATE TABLE replay_checkpoints (tick INTEGER PRIMARY KEY, resume_seq INTEGER NOT NULL, raw_size INTEGER NOT NULL, data BLOB NOT NULL) STRICT",
            "CREATE TABLE minimap (tick INTEGER NOT NULL CHECK (tick >= 0), layer TEXT NOT NULL CHECK (layer IN ('overlay', 'fog')), raw_size INTEGER NOT NULL, data BLOB NOT NULL, PRIMARY KEY (tick, layer)) STRICT",
            // snapshot: the snapshot an image was saved with, which takes it along.
            "CREATE TABLE images (id INTEGER PRIMARY KEY, kind TEXT NOT NULL CHECK (kind IN ('screenshot', 'minimap')), tick INTEGER NOT NULL CHECK (tick >= 0), player_slot INTEGER NOT NULL CHECK (player_slot >= 0), snapshot INTEGER REFERENCES snapshots(tick) ON DELETE CASCADE, raw_size INTEGER NOT NULL, data BLOB NOT NULL) STRICT",
            // Each player's merged StatisticsState at a snapshot's tick, and
            // at the recording's end; the latest tick's rows are the file's.
            "CREATE TABLE statistics (tick INTEGER NOT NULL CHECK (tick >= 0), slot INTEGER NOT NULL CHECK (slot BETWEEN 1 AND 32), raw_size INTEGER NOT NULL, data BLOB NOT NULL, PRIMARY KEY (tick, slot)) STRICT",
            // What a slot's bot reported (c3.report); fields is a JSON object.
            "CREATE TABLE bot_events (seq INTEGER PRIMARY KEY, tick INTEGER NOT NULL CHECK (tick >= 0), slot INTEGER NOT NULL CHECK (slot BETWEEN 1 AND 32), kind TEXT NOT NULL, fields TEXT NOT NULL) STRICT",
            // What a slot's bot logged, and why its thinks failed.
            "CREATE TABLE bot_log (seq INTEGER PRIMARY KEY, tick INTEGER NOT NULL CHECK (tick >= 0), slot INTEGER NOT NULL CHECK (slot BETWEEN 1 AND 32), turn INTEGER NOT NULL CHECK (turn >= 0), level TEXT NOT NULL CHECK (level IN ('log', 'error')), text TEXT NOT NULL) STRICT",
            // What each player and bot asked the authority for and what
            // admission made of it (C3MatchActions), in arrival order, so in
            // tick order; body is the kind's packet in the protocol version
            // of the build that wrote the row. Kind, outcome and reason are
            // the numbers of C3ActionKind, C3ActionOutcome and C3ActionReason.
            "CREATE TABLE actions (seq INTEGER PRIMARY KEY, tick INTEGER NOT NULL CHECK (tick >= 0), slot INTEGER NOT NULL CHECK (slot BETWEEN 0 AND 32), bot INTEGER NOT NULL CHECK (bot IN (0, 1)), kind INTEGER NOT NULL CHECK (kind > 0), outcome INTEGER NOT NULL CHECK (outcome > 0), reason INTEGER NOT NULL CHECK (reason >= 0), protocol INTEGER NOT NULL CHECK (protocol > 0), body BLOB NOT NULL) STRICT",
            // Terrain chunks (C3TerrainChunks) by their content's hash, each
            // at its place in a pack; a terrain's record names them.
            "CREATE TABLE terrain_chunks (hash BLOB PRIMARY KEY, pack INTEGER NOT NULL, at INTEGER NOT NULL, length INTEGER NOT NULL) STRICT, WITHOUT ROWID",
            "CREATE TABLE terrain_packs (id INTEGER PRIMARY KEY, raw_size INTEGER NOT NULL, data BLOB NOT NULL) STRICT"
        };

        // The migration ladder: step n takes a file of version
        // OldestSchemaVersion + n one up. Empty until the format is locked;
        // after it, a changed Schema comes with its step. A writable open climbs
        // it; a read-only one reads an older file as it is, so a step keeps
        // what this build's queries read.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Migrations = { };

        // Nothing older is read.
        internal const int OldestSchemaVersion = 5;

        internal static int SchemaVersion => OldestSchemaVersion + Migrations.Length;

        private int Version => OldestSchemaVersion + migrations.Count;

        // The file's user_version as opened; -1 for a file this open created.
        internal long FileVersion { get; private set; } = -1;

        // recording: a live recording's connection, in WAL until it finishes;
        // with writable, an existing file the recorder goes on writing.
        // liveReader: a read-only WAL reader that sees each committed transaction
        // without holding a snapshot open (external spectator streaming).
        // verify: a full read checks every page of the file first. Writes
        // go to files this process made or a read already checked.
        // migrations: the ladder, when a test's stands in for Migrations.
        // standalone: a short write whose commit must be in the main file.
        // buildKind: whose rule judges the file's schema version, when a
        // test's stands in for C3Build.Kind (C3ReplayFeed.Refuses).
        internal C3MatchDatabase(string path, bool create = false, bool writable = false, bool listing = false, bool recording = false,
            bool resume = false, bool verify = true, IReadOnlyList<string>? migrations = null, bool liveReader = false,
            bool standalone = false, int standaloneBusyMilliseconds = 0, bool exportReader = false, C3BuildKind? buildKind = null)
        {
            Interlocked.Increment(ref opened);
            this.migrations = migrations ?? Migrations;
            this.buildKind = buildKind ?? C3Build.Kind;
            this.listing = listing;
            this.writable = create || writable;
            finishWrites = (create || writable) && !recording && !standalone;
            Initialize();
            if (create)
            {
                if (File.Exists(path)) throw new IOException("The match file already exists.");
                C3MatchFiles.DeleteSidecars(path);
            }
            if (!create)
            {
                if (!File.Exists(path)) throw new FileNotFoundException("The match file is missing.", path);
            }
            string filename = listing ? new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1" : path;
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = filename,
                Mode = create ? SqliteOpenMode.ReadWriteCreate : writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
            // The provider treats zero as infinite and retries in whole
            // seconds. One provider attempt lets SQLite own the millisecond
            // wait for a standalone write, including its commit.
            if (standalone) connection.DefaultTimeout = -1;
            try
            {
                connection.Open();
                var db = connection.Handle;
                if (standalone)
                {
                    Check(raw.sqlite3_busy_timeout(db, standaloneBusyMilliseconds));
                    // Rejecting a WAL replacement must not checkpoint it on close.
                    Check(raw.sqlite3_db_config(db, 1006, 1, out _)); // NO_CKPT_ON_CLOSE
                }
                Check(raw.sqlite3_db_config(db, 1010, 1, out _)); // DEFENSIVE
                Check(raw.sqlite3_db_config(db, 1017, 0, out _)); // TRUSTED_SCHEMA
                Check(raw.sqlite3_db_config(db, 1005, 0, out _)); // ENABLE_LOAD_EXTENSION
                Check(raw.sqlite3_db_config(db, 1003, 0, out _)); // ENABLE_TRIGGER
                Check(raw.sqlite3_db_config(db, 1015, 0, out _)); // ENABLE_VIEW
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_LENGTH, MaximumBlobBytes + 4096);
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_SQL_LENGTH, 8192);
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_ATTACHED, writable || create ? 1 : 0);
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_COLUMN, 32);
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_EXPR_DEPTH, 20);
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_COMPOUND_SELECT, 3);
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_VDBE_OP, 25000);
                raw.sqlite3_limit(db, raw.SQLITE_LIMIT_VARIABLE_NUMBER, 24);
                raw.sqlite3_progress_handler(db, 1000,
                    _ => queryCancellation.IsCancellationRequested || queryClock.Elapsed.TotalSeconds > queryBudgetSeconds ? 1 : 0, null);
                Execute("PRAGMA trusted_schema=OFF; PRAGMA mmap_size=0; PRAGMA foreign_keys=ON;");
                Execute(exportReader ? "PRAGMA cache_size=-64; PRAGMA temp_store=MEMORY;" : "PRAGMA cache_size=-8192;");
                if (create)
                {
                    Execute(recording
                        ? "PRAGMA auto_vacuum=NONE; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=0;"
                        : "PRAGMA auto_vacuum=NONE; PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL;");
                    Execute($"PRAGMA application_id={ApplicationId}; PRAGMA user_version={Version};");
                    Transaction(() => { foreach (string sql in Schema) Execute(sql); });
                }
                else if (listing || liveReader)
                {
                    ValidateVersion();
                }
                else
                {
                    // Validation and indexing share one committed state. A
                    // container reader releases it once a closed file is indexed.
                    if (!writable) transaction = connection.BeginTransaction(deferred: true);
                    long version = ValidateVersion();
                    if (standalone && ScalarText("PRAGMA journal_mode") != "delete")
                        throw new IOException("The match file cannot be written as a standalone file.");
                    // A lenient build opens a schema outside the ladder as it is.
                    if (writable && version >= OldestSchemaVersion && version < Version)
                    {
                        Migrate(version);
                        FileVersion = Version;
                    }
                    if (!writable && verify)
                    {
                        if (ScalarText("PRAGMA integrity_check") != "ok") throw new InvalidDataException("The match database has corrupt pages.");
                        if (ScalarLong("SELECT count(*) FROM pragma_foreign_key_check") != 0) throw new InvalidDataException("The match database has invalid snapshot references.");
                    }
                }
                if (writable && !create) Execute("PRAGMA synchronous=FULL;");
                if (resume)
                {
                    if (ScalarText("PRAGMA journal_mode=WAL") != "wal") throw new IOException("The match file cannot be written while it is open elsewhere.");
                    Execute("PRAGMA wal_autocheckpoint=0;");
                }
                if (!writable && !create) Execute("PRAGMA query_only=ON;");
            }
            catch (SqliteException error)
            {
                connection.Dispose();
                throw DatabaseError(error);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        // At a player's start (C3ProcessEntry), and before any connection.
        internal static void Initialize() => C3Runtime.C3SqliteLibrary.Initialize();

        // A closed file's game payloads stay unchanged while recorder
        // authoring replaces its own part. Its reader must not lock those
        // short writes out. A live WAL recording still needs its snapshot.
        internal void ReleaseClosedRead()
        {
            if (ScalarText("PRAGMA journal_mode") != "delete") return;
            transaction?.Dispose();
            transaction = null;
        }

        internal static bool IsBusy(Exception exception) =>
            exception.InnerException is SqliteException sqlite && sqlite.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED;

        // Whether another connection, in this process or any other, has the
        // file open. A recording's WAL connection holds a shared lock on the
        // file for as long as it is open, even between transactions, so
        // BEGIN IMMEDIATE would miss it; a connection in exclusive locking
        // mode needs the file's exclusive lock just to read a WAL file, and
        // gets SQLITE_BUSY at once (no busy timeout). Read and write, since
        // a read-only descriptor cannot take a POSIX write lock; nothing is
        // written: query_only, and no checkpoint on close. A file in
        // rollback mode only locks during a write, which no open recording
        // leaves it in. True when the probe cannot tell.
        internal static bool HeldOpen(string path)
        {
            Initialize();
            int code = raw.sqlite3_open_v2(path, out sqlite3 db, raw.SQLITE_OPEN_READWRITE, null);
            try
            {
                if (code != raw.SQLITE_OK) return true;
                if (raw.sqlite3_db_config(db, 1006, 1, out _) != raw.SQLITE_OK) return true; // NO_CKPT_ON_CLOSE
                code = raw.sqlite3_exec(db,
                    "PRAGMA query_only=ON; PRAGMA locking_mode=EXCLUSIVE; SELECT count(*) FROM sqlite_schema;",
                    null, null, out _);
                return code != raw.SQLITE_OK && code != raw.SQLITE_NOTADB && code != raw.SQLITE_CORRUPT;
            }
            finally { db.Dispose(); }
        }

        private long ValidateVersion()
        {
            if (ScalarLong("PRAGMA application_id") != ApplicationId) throw new InvalidDataException("The file has the wrong application_id.");
            long version = ScalarLong("PRAGMA user_version");
            FileVersion = version;
            // A list marks such a file incompatible rather than warning
            // (C3MatchListing.Compatible).
            if (C3ReplayFeed.Problem(version, OldestSchemaVersion, Version) is { } problem &&
                (listing ? buildKind == C3BuildKind.Production : C3ReplayFeed.Refuses(buildKind, problem)))
                throw new InvalidDataException(problem);
            return version;
        }

        private void Migrate(long version)
        {
            // SQLite ignores foreign_keys inside a transaction: a step that
            // rebuilds a table must not cascade into or fail on its children.
            Execute("PRAGMA foreign_keys=OFF;");
            try
            {
                Transaction(() =>
                {
                    for (int step = (int)version; step < Version; step++) Execute(migrations[step - OldestSchemaVersion]);
                    Execute($"PRAGMA user_version={Version};");
                });
            }
            finally { Execute("PRAGMA foreign_keys=ON;"); }
        }

        private static void Check(int code)
        {
            if (code == raw.SQLITE_NOMEM) throw new OutOfMemoryException("SQLite ran out of native memory.");
            if (code != raw.SQLITE_OK) throw new InvalidDataException($"SQLite hardening failed: {code}.");
        }

        private SqliteCommand Command(string sql, object[] values)
        {
            queryBudgetSeconds = sql == "VACUUM" || sql == "PRAGMA integrity_check" ? double.PositiveInfinity : 10;
            queryClock.Restart();
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (int index = 0; index < values.Length; index++)
                command.Parameters.AddWithValue("@p" + (index + 1), values[index]);
            return command;
        }

        internal void Execute(string sql, params object[] values)
        {
            lock (gate)
            {
                try
                {
                    using var command = Command(sql, values);
                    command.ExecuteNonQuery();
                }
                catch (SqliteException error) { throw DatabaseError(error); }
            }
        }

        internal void Query(string sql, Action<SqliteDataReader> row, params object[] values)
        {
            int count = 0;
            Scan(sql, reader =>
            {
                if (++count > MaximumRows) throw new InvalidDataException("The match query has too many rows.");
                row(reader);
            }, values);
        }

        // For tables that grow with game time: the caller bounds what it keeps.
        internal void Scan(string sql, Action<SqliteDataReader> row, params object[] values) =>
            ReadPage(sql, reader => { row(reader); return true; }, values);

        internal void ReadPage(string sql, Func<SqliteDataReader, bool> row, params object[] values)
        {
            lock (gate)
            {
                try
                {
                    using var command = Command(sql, values);
                    using var reader = command.ExecuteReader();
                    while (reader.Read() && row(reader)) { }
                }
                catch (SqliteException error) { throw DatabaseError(error); }
                catch (InvalidCastException error) { throw new InvalidDataException("Invalid match field type.", error); }
                catch (OverflowException error) { throw new InvalidDataException("Match integer is out of range.", error); }
            }
        }

        internal long ScalarLong(string sql, params object[] values)
        {
            long? value = null;
            Query(sql, row => value = row.GetInt64(0), values);
            return value ?? throw new InvalidDataException("The match query returned no row.");
        }

        internal string ScalarText(string sql, params object[] values)
        {
            string value = null;
            Query(sql, row => value = row.GetString(0), values);
            return value ?? throw new InvalidDataException("The match query returned no row.");
        }

        internal void ReadBlob(string table, string column, long rowid, int offset, byte[] buffer, int start, int count)
        {
            lock (gate)
            {
                try
                {
                    using var blob = new SqliteBlob(connection, table, column, rowid, readOnly: true);
                    blob.Position = offset;
                    if (blob.Read(buffer, start, count) != count)
                        throw new InvalidDataException("A match payload changed during export.");
                }
                catch (SqliteException error) { throw DatabaseError(error); }
            }
        }

        internal void Transaction(Action write)
        {
            lock (gate)
            {
                try
                {
                    using var pending = connection.BeginTransaction();
                    transaction = pending;
                    try
                    {
                        write();
                        pending.Commit();
                    }
                    finally { transaction = null; }
                }
                catch (SqliteException error) { throw DatabaseError(error); }
            }
        }

        internal bool Checkpoint(bool truncate = true)
        {
            bool complete = false;
            Query(truncate ? "PRAGMA wal_checkpoint(TRUNCATE)" : "PRAGMA wal_checkpoint(PASSIVE)",
                row => complete = row.GetInt32(0) == 0);
            return complete;
        }

        internal void FinishWrites()
        {
            if (ScalarText("PRAGMA journal_mode") != "wal") return;
            var waiting = Stopwatch.StartNew();
            do
            {
                try
                {
                    if (Checkpoint() && ScalarText("PRAGMA journal_mode=DELETE") == "delete") return;
                }
                catch (InvalidDataException error) when (error.InnerException is SqliteException sqlite &&
                    sqlite.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
                {
                    // A reader is still finishing its snapshot. Retry on this worker.
                }
                Thread.Sleep(50);
            } while (waiting.Elapsed.TotalSeconds < 30);
            throw new IOException("Readers did not release the match file before close; the recording remains unfinished.");
        }

        private static Exception DatabaseError(SqliteException error) => error.SqliteErrorCode == raw.SQLITE_NOMEM
            ? new OutOfMemoryException("SQLite ran out of native memory.", error)
            : new InvalidDataException("Invalid SQLite match database.", error);

        internal void Backup(string path, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A read-only source copies its committed WAL pages as they
                // are: folding them in would write the source.
                if (writable) Checkpoint(truncate: false);
                using var destination = new C3MatchDatabase(path, create: true);
                try
                {
                    if (!cancellationToken.CanBeCanceled)
                    {
                        connection.BackupDatabase(destination.connection);
                        return;
                    }

                    sqlite3 target = destination.connection.Handle;
                    using sqlite3_backup backup = raw.sqlite3_backup_init(target, "main", connection.Handle, "main");
                    if (backup.IsInvalid) SqliteException.ThrowExceptionForRC(raw.sqlite3_errcode(target), target);
                    int result;
                    do
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        result = raw.sqlite3_backup_step(backup, BackupPagesPerStep);
                    } while (result == raw.SQLITE_OK);
                    SqliteException.ThrowExceptionForRC(result, target);
                }
                catch (SqliteException error) { throw DatabaseError(error); }
            }
        }

        internal void Vacuum(CancellationToken cancellationToken)
        {
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                queryCancellation = cancellationToken;
                try { Execute("VACUUM"); }
                catch (InvalidDataException error) when (error.InnerException is SqliteException { SqliteErrorCode: raw.SQLITE_INTERRUPT })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }
                finally { queryCancellation = default; }
            }
        }

        public void Dispose()
        {
            try
            {
                transaction?.Dispose();
                if (finishWrites) FinishWrites();
            }
            finally { connection.Dispose(); }
        }
    }
}
