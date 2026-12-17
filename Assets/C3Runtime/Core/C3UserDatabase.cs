// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace C3Runtime
{
    // The player's database: one SQLite file in the
    // per-user data folder that what the player keeps across sessions
    // stores its own tables in, each through a small repository of its own
    // (C3SqliteSettingsStorage). It knows none of them: it opens the file,
    // climbs its schema ladder (C3UserDatabaseSchema), sets a corrupt file
    // aside, uses a newer build's as it is, and runs each read and write on a
    // connection of its own, a write in one transaction: the last write
    // wins. A file that cannot be used is logged once, and the session runs
    // without it. The game and the launcher share this source; SQLite's
    // native library is set up by each before the first use.
    internal sealed class C3UserDatabase
    {
        internal const int ApplicationId = 0x43335544;

        // The file's name in the per-user data folder. Nightly and
        // development builds keep their own beside Production's, so trying
        // one never touches Production's settings.
        internal static string FileName(bool production) => production ? "user.sqlite" : "user-nightly.sqlite";

        private readonly string path;
        private readonly Action<string> log;
        private readonly IReadOnlyList<string> steps;
        private bool ready;
        private bool unusable;

        // log: where errors go. readOnly: the editor's, which reads the
        // player's file and never writes it. steps: the ladder, when a
        // test's stands in for C3UserDatabaseSchema.Steps.
        internal C3UserDatabase(string path, Action<string> log, bool readOnly = false, IReadOnlyList<string>? steps = null)
        {
            this.path = path;
            this.log = log;
            ReadOnly = readOnly;
            this.steps = steps ?? C3UserDatabaseSchema.Steps;
        }

        internal bool ReadOnly { get; }

        // The schema version a file climbs to: the number of steps.
        internal int Version => steps.Count;

        // The query's answer, or fallback when there is no file yet or it
        // cannot be read.
        internal T Read<T>(Func<SqliteConnection, T> query, T fallback)
        {
            if (!Usable(create: false) || !File.Exists(path)) return fallback;
            try
            {
                using SqliteConnection connection = Open();
                return query(connection);
            }
            catch (SqliteException exception)
            {
                log($"C3 user database: {path} could not be read: {exception.Message}");
                return fallback;
            }
        }

        // Runs change in one transaction, made on the first write, and
        // commits it when change returns true. False when nothing was
        // written: a read-only database, a file that cannot be used, a
        // change that declined or failed.
        internal bool Write(Func<SqliteTransaction, bool> change)
        {
            if (ReadOnly || !Usable(create: true)) return false;
            try
            {
                using SqliteConnection connection = Open();
                using SqliteTransaction transaction = connection.BeginTransaction();
                if (!change(transaction)) return false;
                transaction.Commit();
                return true;
            }
            catch (SqliteException exception)
            {
                log($"C3 user database: {path} could not be written: {exception.Message}");
                return false;
            }
        }

        internal static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
        {
            SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
            return command;
        }

        internal static SqliteCommand Command(SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
        {
            SqliteCommand command = Command(transaction.Connection!, sql, parameters);
            command.Transaction = transaction;
            return command;
        }

        // Checks the file once. It is made on the first write; one at an
        // older version, or never finished, climbs the ladder; a corrupt one
        // is set aside for a new one.
        private bool Usable(bool create)
        {
            if (unusable) return false;
            if (ready) return true;
            try
            {
                if (!File.Exists(path))
                {
                    if (ReadOnly || !create) return true;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    RestrictToOwner();
                    Climb();
                }
                else if (ReadOnly)
                {
                    using SqliteConnection connection = Open();
                    Validate(connection);
                }
                else
                {
                    try
                    {
                        RestrictToOwner();
                        Climb();
                    }
                    catch (Exception exception) when (exception is InvalidDataException ||
                                                      exception is SqliteException { SqliteErrorCode: 11 or 26 }) // CORRUPT, NOTADB
                    {
                        string aside = SetAside();
                        log($"C3 user database: {path} is unreadable ({exception.Message}); it is kept as {aside}, and a new one starts empty.");
                        RestrictToOwner();
                        Climb();
                    }
                }
                ready = true;
                return true;
            }
            catch (Exception exception) when (exception is SqliteException or IOException or
                                                  UnauthorizedAccessException or InvalidDataException)
            {
                unusable = true;
                log($"C3 user database: {path} cannot be used ({exception.Message}); this session runs on defaults and saves nothing.");
                return false;
            }
        }

        // The file holds the profile's secrets, its account sessions,
        // guest keys and join credential (C3Profile), so it and its
        // journals are its user's alone. A new file is made empty and
        // restricted before SQLite opens it, so the journals SQLite makes
        // beside it take its permissions; an older one's are restricted as
        // they are.
        private void RestrictToOwner()
        {
            if (!File.Exists(path)) File.Create(path).Dispose();
            foreach (string file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            {
                if (File.Exists(file) && C3Platform.OwnerOnly(file) is var error and not 0)
                    throw new IOException($"Cannot restrict {file} to its owner (errno {error}).");
            }
        }

        // Takes the file to Version: step n takes version n to n + 1, and a
        // new file is version 0.
        private void Climb()
        {
            using SqliteConnection connection = Open(create: true);
            long version = Validate(connection);
            // A newer build's file keeps its version and its steps: none
            // runs backwards, and no older one runs again.
            if (version >= Version) return;
            if (version == 0) Execute(connection, "PRAGMA journal_mode=WAL");
            using SqliteTransaction transaction = connection.BeginTransaction();
            Execute(connection, $"PRAGMA application_id={ApplicationId}", transaction);
            for (long step = version; step < Version; step++) Execute(connection, steps[(int)step], transaction);
            Execute(connection, $"PRAGMA user_version={Version}", transaction);
            transaction.Commit();
        }

        // The file's version. A file that is no database of ours, or has
        // corrupt pages, is InvalidDataException.
        private long Validate(SqliteConnection connection)
        {
            try
            {
                long id = Scalar(connection, "PRAGMA application_id");
                long version = Scalar(connection, "PRAGMA user_version");
                if (version == 0 && id is 0 or ApplicationId &&
                    Scalar(connection, "SELECT count(*) FROM sqlite_schema") == 0) return 0;
                if (id != ApplicationId) throw new InvalidDataException("the file has the wrong application_id");
                using SqliteCommand check = Command(connection, "PRAGMA quick_check");
                if (check.ExecuteScalar() as string != "ok") throw new InvalidDataException("the file has corrupt pages");
                return version;
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is 11 or 26) // CORRUPT, NOTADB
            {
                throw new InvalidDataException(exception.Message, exception);
            }
        }

        // Moves the file and its WAL files beside it, under one free name.
        private string SetAside()
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string aside = $"{path}.corrupt-{stamp}";
            for (int index = 2; File.Exists(aside); index++) aside = $"{path}.corrupt-{stamp}-{index}";
            foreach (string suffix in new[] { "-wal", "-shm" })
            {
                if (File.Exists(path + suffix)) File.Move(path + suffix, aside + suffix);
            }
            File.Move(path, aside);
            return aside;
        }

        private SqliteConnection Open(bool create = false)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            try
            {
                connection.Open();
                Execute(connection, ReadOnly
                    ? "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;"
                    : "PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;");
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
        {
            using SqliteCommand command = Command(connection, sql);
            command.Transaction = transaction;
            command.ExecuteNonQuery();
        }

        private static long Scalar(SqliteConnection connection, string sql)
        {
            using SqliteCommand command = Command(connection, sql);
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }
}
