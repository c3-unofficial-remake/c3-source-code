// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace C3World
{
    // Each player's latest statistics in a match file: the merged
    // StatisticsState payload the recording received, so Load Game opens
    // them without reading the feed (C3MatchContainerWriter.WriteStatistics).
    // Feed payloads, they are in the feed's wire layouts.
    internal static class C3MatchStatisticsEntries
    {
        // Bounds one player's merged statistics: hours of samples with every
        // object type and upgrade fit well below it.
        private const int MaximumBytes = 16 << 20;

        // The file's metadata and statistics alone, from an immutable
        // listing connection: what Load Game's Statistics needs, without a
        // full open of the feed and snapshots.
        // Sids: the numbering the payloads are in; the payloads are in this
        // build's wire layouts.
        public static (C3MatchMeta Meta, IReadOnlyList<byte[]> Payloads, C3SidTable Sids, C3MatchRules Rules) ReadFile(string path)
        {
            using var db = new C3MatchDatabase(path, listing: true);
            C3MatchMeta meta = C3MatchContainer.ReadMeta(db);
            C3SidTable sids = C3SidTables.Read(db);
            C3MatchRules? rules = null;
            db.Query("SELECT rules FROM snapshots ORDER BY saved_at DESC,tick DESC LIMIT 1",
                row => rules = C3MatchContainer.ReadRules(row.GetString(0)));
            try
            {
                rules ??= meta.setup.Length == 0 ? C3MatchRules.Default : C3MatchSetup.FromArguments(meta.setup).Rules;
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new InvalidDataException("The match setup is invalid: " + exception.Message, exception);
            }
            C3WireOlderLayouts? older = C3ReplayFeed.ListedLayouts(db) is { } table
                ? C3WireOlderLayouts.For(C3WireLayoutTable.Read(table))
                : null;
            var payloads = new List<byte[]>();
            using Decompressor decompressor = C3MatchContainer.NewDecompressor();
            db.Query("SELECT raw_size,data FROM statistics WHERE tick=(SELECT max(tick) FROM statistics) ORDER BY slot", row =>
            {
                long raw = row.GetInt64(0);
                if (payloads.Count == 32 || raw > MaximumBytes || row.GetBytes(1, 0, null, 0, 0) > MaximumBytes)
                    throw new InvalidDataException("The match statistics are oversized.");
                byte[] decoded = C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(1), raw);
                payloads.Add(C3ReplayFeed.Current(C3ReplayRecordKind.StatisticsState, decoded, older));
            });
            return (meta, payloads, sids, rules.Value);
        }
    }
}
