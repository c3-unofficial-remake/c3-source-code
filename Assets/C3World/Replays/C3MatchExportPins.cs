// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    // The recorder's transaction orders a replacement against a reader's
    // lookup. An export can read either location without a read transaction
    // spanning two pages. Moving a part leaves its SQLite rowid intact.
    internal sealed class C3MatchExportPins
    {
        // Archive keys sit above match ticks and below the editor's working
        // snapshot and map history keys.
        internal const long FirstArchiveTick = 1L << 61;
        internal const long LastArchiveTick = (long)C3MapFiles.WorkingKey - 1;
        private readonly C3MatchDatabase db;
        private readonly Dictionary<long, Version> current = new();
        private long next = FirstArchiveTick;

        internal C3MatchExportPins(C3MatchDatabase db) => this.db = db;

        internal sealed class Version
        {
            internal Version(long tick, long previous)
            {
                Tick = tick;
                Previous = previous;
            }

            internal long Tick { get; }
            internal long Previous { get; }
            internal int Readers;
        }

        private Version Pin(long tick)
        {
            if (!current.TryGetValue(tick, out Version? version))
            {
                if (next > LastArchiveTick) throw new InvalidOperationException("No snapshot export keys remain.");
                current.Add(tick, version = new Version(tick, next++));
            }
            version.Readers++;
            return version;
        }

        internal bool Retains(ulong tick) => current.ContainsKey(checked((long)tick));

        internal void Preserve(long tick, bool inheritTerrain)
        {
            if (!current.TryGetValue(tick, out Version? version)) return;
            // A rolled-back write leaves the current version at its old key.
            if (db.ScalarLong("SELECT EXISTS (SELECT 1 FROM snapshots WHERE tick=@p1)", version.Previous) != 0)
            {
                current.Remove(tick);
                return;
            }
            db.Execute("INSERT INTO snapshots SELECT @p1,game_seconds,saved_at,'copy',feed_seq,rules FROM snapshots WHERE tick=@p2",
                version.Previous, tick);
            db.Execute("UPDATE snapshot_parts SET tick=@p1 WHERE tick=@p2", version.Previous, tick);
            if (inheritTerrain)
                db.Execute("INSERT INTO snapshot_parts SELECT @p1,name,raw_size,data FROM snapshot_parts WHERE tick=@p2 AND name=@p3",
                    tick, version.Previous, C3MatchContainer.TerrainPart);
            db.Execute("UPDATE statistics SET tick=@p1 WHERE tick=@p2", version.Previous, tick);
        }

        // Called before pinning the newest version, within the writer's
        // transaction. The previous pin stays usable even if a write fails.
        internal Version PinCurrent(long tick)
        {
            if (current.TryGetValue(tick, out Version? version) &&
                db.ScalarLong("SELECT EXISTS (SELECT 1 FROM snapshots WHERE tick=@p1)", version.Previous) != 0)
                current.Remove(tick);
            return Pin(tick);
        }

        internal void Release(IEnumerable<Version> versions)
        {
            db.Transaction(() =>
            {
                bool dropped = false;
                foreach (Version version in versions)
                {
                    if (--version.Readers != 0) continue;
                    if (current.TryGetValue(version.Tick, out Version? active) && active == version)
                        current.Remove(version.Tick);
                    if (db.ScalarLong("SELECT EXISTS (SELECT 1 FROM snapshots WHERE tick=@p1)", version.Previous) == 0) continue;
                    db.Execute("DELETE FROM statistics WHERE tick=@p1", version.Previous);
                    db.Execute("DELETE FROM snapshots WHERE tick=@p1", version.Previous);
                    dropped = true;
                }
                if (dropped) C3MatchContainer.DropChunks(db);
            });
        }
    }
}
