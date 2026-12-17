// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using SQLitePCL;

namespace C3Runtime
{
    // SQLite's native library, set up once per OS process before any
    // connection: match files (C3MatchDatabase) and the settings file
    // (C3SqliteSettingsStorage) share it.
    internal static class C3SqliteLibrary
    {
        // One process-wide budget for SQLite's native allocations across all
        // recordings, backups and readers; independent of individual blob limits.
        private const long NativeHeapBudgetBytes = 1L << 30;
        private static readonly object initialization = new();
        [C3ProcessShared("SQLite's native library is set up once per OS process")]
        private static bool initialized;

        internal static void Initialize()
        {
            lock (initialization)
            {
                if (initialized) return;
                raw.SetProvider(new SQLite3Provider_e_sqlite3());
                raw.FreezeProvider();
                raw.sqlite3_hard_heap_limit64(NativeHeapBudgetBytes);
                initialized = true;
            }
        }
    }
}
