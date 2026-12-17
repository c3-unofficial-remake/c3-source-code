// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace C3World
{
    // The recorder's packing of committed rows into value blocks, one block
    // at a time on a task beside the recorder's worker.
    internal sealed class C3ReplayPacking
    {
        private const int BlockSeconds = 60;
        private const int CheckpointsPerBlock = 4;
        private readonly long blockTicks, checkpointTicks;
        private Task<C3ReplayValuePacks.Prepared[]>? active;
        private bool disabled;

        internal C3ReplayPacking(ushort ticksPerSecond, int checkpointSeconds)
        {
            blockTicks = (long)ticksPerSecond * BlockSeconds;
            checkpointTicks = (long)ticksPerSecond * Math.Max(1, checkpointSeconds);
        }

        // True when it dropped stored checkpoints that a live spectator
        // index may still list.
        internal bool Pump(C3MatchContainerWriter writer)
        {
            if (disabled) return false;
            try
            {
                bool thinned = active is { IsCompleted: true } && Complete(writer, publish: true);
                if (active == null) Start(writer, final: false);
                return thinned;
            }
            catch (Exception error)
            {
                Disable(error);
                return false;
            }
        }

        // Closing packs nothing more and drops a block still encoding: the
        // rows still plain read the same, and packing them would hold the
        // match's teardown. Pages packing freed stay for SQLite to reuse,
        // as rewriting the file would hold it too.
        internal void Finish(C3MatchContainerWriter writer, bool publish)
        {
            try
            {
                if (active != null) Complete(writer, publish && active.IsCompleted);
                if (!publish || disabled) return;
                writer.Transaction(file =>
                {
                    Thin(file.Database, long.MaxValue);
                    C3ReplayValuePacks.Prune(file.Database);
                });
            }
            catch (Exception error) { Disable(error); }
        }

        // Packs every row still plain, failing on the first error.
        internal void PackAll(C3MatchContainerWriter writer)
        {
            if (active != null) Complete(writer, publish: true);
            while (Start(writer, final: true)) Complete(writer, publish: true);
            writer.Transaction(file =>
            {
                Thin(file.Database, long.MaxValue);
                C3ReplayValuePacks.Prune(file.Database);
            });
        }

        private bool Complete(C3MatchContainerWriter writer, bool publish)
        {
            Task<C3ReplayValuePacks.Prepared[]> pending = active!;
            active = null;
            if (!publish) return false;
            C3ReplayValuePacks.Prepared[] blocks = pending.GetAwaiter().GetResult();
            bool thinned = false;
            foreach (var block in blocks)
            {
                block.Write(writer);
                // A recording with live spectators stores checkpoints more
                // often than the interval; those before a packed one go now,
                // so their pages serve the rows that follow.
                if (block.Checkpoint) writer.Transaction(file => thinned |= Thin(file.Database, block.LastKey));
            }
            return thinned;
        }

        // Drops the stored checkpoints before `below` that fall between the
        // ones kept at the interval.
        private bool Thin(C3MatchDatabase database, long below)
        {
            var remove = new List<long>();
            long previous = -checkpointTicks;
            database.Scan("SELECT tick FROM replay_checkpoints ORDER BY tick", row =>
            {
                long tick = row.GetInt64(0);
                if (tick - previous >= checkpointTicks) previous = tick;
                else if (tick < below) remove.Add(tick);
            });
            foreach (long tick in remove) database.Execute("DELETE FROM replay_checkpoints WHERE tick=@p1", tick);
            return remove.Count != 0;
        }

        private bool Start(C3MatchContainerWriter writer, bool final)
        {
            var feed = new List<(long Key, long Tick, long Size)>();
            writer.Database.Query("SELECT seq,first_tick,raw_size FROM replay_feed WHERE NOT (" +
                C3ReplayValuePacks.ReferenceRows + ") AND raw_size<=@p1 ORDER BY seq LIMIT 4097",
                row => feed.Add((row.GetInt64(0), row.GetInt64(1), row.GetInt64(2))), C3ReplayValuePacks.MaximumRawBytes);
            var checkpoints = new List<(long Key, long Tick, long Size)>();
            long previous = -checkpointTicks;
            writer.Database.Scan("SELECT tick,raw_size," + C3ReplayValuePacks.ReferenceRows +
                " FROM replay_checkpoints ORDER BY tick", row =>
            {
                long tick = row.GetInt64(0);
                if (tick - previous < checkpointTicks) return;
                previous = tick;
                if (row.GetInt64(2) == 0 && row.GetInt64(1) <= C3ReplayValuePacks.MaximumRawBytes)
                    checkpoints.Add((tick, tick, row.GetInt64(1)));
            });
            long[] feedKeys = Select(feed, 4096, blockTicks, final);
            long[] checkpointKeys = Select(checkpoints, CheckpointsPerBlock, long.MaxValue, final);
            if (feedKeys.Length == 0 && checkpointKeys.Length == 0) return false;
            // The rows are read here, on the recorder's worker: the task only
            // encodes, so nothing but its result outlives a dropped one.
            byte[][] feedRows = Read(writer.Database, feedKeys, checkpoint: false);
            byte[][] checkpointRows = Read(writer.Database, checkpointKeys, checkpoint: true);
            var done = new TaskCompletionSource<C3ReplayValuePacks.Prepared[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Below the simulation's threads: packing may wait for spare time,
            // the match never waits for packing.
            new Thread(() =>
            {
                try
                {
                    var prepared = new List<C3ReplayValuePacks.Prepared>();
                    if (feedKeys.Length != 0)
                        prepared.Add(C3ReplayValuePacks.Prepare(feedKeys, feedRows, C3WireLayouts.Current, checkpoint: false));
                    if (checkpointKeys.Length != 0)
                        prepared.Add(C3ReplayValuePacks.Prepare(checkpointKeys, checkpointRows, C3WireLayouts.Current, checkpoint: true));
                    done.SetResult(prepared.ToArray());
                }
                catch (Exception error) { done.SetException(error); }
            }) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal, Name = "C3 replay packing" }.Start();
            active = done.Task;
            return true;
        }

        private static long[] Select(IReadOnlyList<(long Key, long Tick, long Size)> rows, int maximum,
            long span, bool final)
        {
            if (rows.Count == 0) return Array.Empty<long>();
            long bytes = 0;
            int count = 0;
            for (; count < rows.Count && count < maximum; count++)
            {
                if (rows[count].Tick - rows[0].Tick >= span || bytes + rows[count].Size > C3ReplayValuePacks.MaximumRawBytes) break;
                bytes += rows[count].Size;
            }
            if (count == 0 || !final && count == rows.Count && count < maximum) return Array.Empty<long>();
            return rows.Take(count).Select(row => row.Key).ToArray();
        }

        private static byte[][] Read(C3MatchDatabase database, long[] keys, bool checkpoint)
        {
            var rows = new List<byte[]>(keys.Length);
            using var decompressor = C3MatchContainer.NewDecompressor();
            string table = checkpoint ? "replay_checkpoints" : "replay_feed";
            string column = checkpoint ? "tick" : "seq";
            foreach (long key in keys)
                database.Query($"SELECT raw_size,data FROM {table} WHERE {column}=@p1", row =>
                    rows.Add(C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(1), row.GetInt64(0))), key);
            if (rows.Count != keys.Length) throw new InvalidDataException("A replay row disappeared during packing.");
            return rows.ToArray();
        }

        private void Disable(Exception error)
        {
            disabled = true;
            Debug.LogWarning($"C3 replay keeps its packets without further value packing: {error.Message}");
        }
    }
}
