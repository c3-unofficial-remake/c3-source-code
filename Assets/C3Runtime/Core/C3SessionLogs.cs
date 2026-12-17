// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace C3Runtime
{
    // A player's session logs, one file per start, in a Logs folder where
    // Unity keeps the player's own log. The launcher,
    // which shares this source, names each session's log and prunes the rest.
    public static class C3SessionLogs
    {
        public const int SessionLogsKept = 10;
        public const string FolderName = "Logs";
        private const string Prefix = "Player-";

        // Makes the folder and deletes all but the newest logs, leaving room
        // for this session's, whose path it returns. A log another running
        // session still writes stays, and is named in failures.
        public static string Start(string folder, DateTime start, int kept, List<string> failures)
        {
            Directory.CreateDirectory(folder);
            // The names start with the session's time, so they sort by it.
            foreach (string old in Directory.GetFiles(folder, Prefix + "*.log")
                         .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(Math.Max(kept - 1, 0)))
            {
                try
                {
                    File.Delete(old);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add($"{old}: {exception.Message}");
                }
            }
            return Path.Combine(folder,
                Prefix + start.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + ".log");
        }
    }
}
