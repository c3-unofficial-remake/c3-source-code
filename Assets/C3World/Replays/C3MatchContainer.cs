// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using C3Runtime;
using Microsoft.Data.Sqlite;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace C3World
{
    internal readonly struct C3MatchImage
    {
        internal C3MatchImage(string entry, string kind, ulong tick, uint player)
        {
            Entry = entry;
            Kind = kind;
            Tick = tick;
            Player = player;
        }
        internal string Entry { get; }
        internal string Kind { get; }
        internal ulong Tick { get; }
        internal uint Player { get; }
    }

    // A match file's checkpoints: the snapshots its autosave and its Save
    // Game wrote last.
    public static class C3MatchCheckpoint
    {
        public const string Auto = "auto";
        public const string Save = "save";
    }

    // What a snapshot is for, and so when it may go. A pinned one, as a
    // headless match's set minutes, never does; a copy's is Save as's alone.
    internal static class C3SnapshotKind
    {
        public const string Save = "save";
        public const string Auto = "auto";
        public const string Pinned = "pinned";
        public const string Copy = "copy";
        // The terrain alone, from a replay's tick on: an editor replay's
        // terrain as it changed (C3EditorReplayRecorder).
        public const string Map = "map";

        public static string? Checkpoint(string kind) => kind switch
        {
            Save => C3MatchCheckpoint.Save,
            Auto or Pinned => C3MatchCheckpoint.Auto,
            _ => null
        };
    }

    internal sealed class C3MatchSnapshotRow
    {
        internal C3MatchSnapshotRow(ulong tick, double gameSeconds, string savedAt, string kind, long feedSequence,
            C3MatchRules rules)
        {
            Tick = tick;
            GameSeconds = gameSeconds;
            SavedAt = savedAt;
            Kind = kind;
            FeedSequence = feedSequence;
            Rules = rules;
        }

        internal ulong Tick { get; }
        internal double GameSeconds { get; }
        internal string SavedAt { get; }
        internal string Kind { get; }
        // The replay batches before it.
        internal long FeedSequence { get; }
        // The rules in effect when it was written.
        internal C3MatchRules Rules { get; }
    }

    // One line a slot's bot logged, or why one of its thinks failed.
    internal readonly struct C3BotLogRow
    {
        internal C3BotLogRow(uint slot, ulong tick, ulong turn, bool error, string text)
        {
            Slot = slot;
            Tick = tick;
            Turn = turn;
            Error = error;
            Text = text;
        }

        internal uint Slot { get; }
        internal ulong Tick { get; }
        internal ulong Turn { get; }
        internal bool Error { get; }
        internal string Text { get; }
    }

    // What a slot's bot kept at a snapshot, by the bot type that kept it
    // (C3Bot.C3BotSystem).
    internal readonly struct C3BotStateRow
    {
        internal C3BotStateRow(uint slot, string type, byte[] value)
        {
            Slot = slot;
            Type = type;
            Value = value;
        }

        internal uint Slot { get; }
        internal string Type { get; }
        internal byte[] Value { get; }
    }

    internal static class C3MatchContainer
    {
        public const string Extension = ".c3match";
        public const string ScreenshotEntry = "screenshot.png";
        public const string MinimapEntry = "minimap.png";
        // The latest minimap terrain as a small JPEG for a room's preview,
        // a part of the file's own: the image tables take PNGs only.
        public const string PreviewEntry = "preview.jpg";
        // A snapshot's parts beside the world snapshot's.
        internal const string BotPart = "bots/";
        internal const string TerrainPart = "map/terrain";
        internal const string StartsPart = "map/starts";

        // A snapshot's rules, as Snapshot wrote them.
        internal static C3MatchRules ReadRules(string text)
        {
            try
            {
                return C3MatchRules.FromText(text);
            }
            catch (FormatException exception)
            {
                throw new InvalidDataException("A checkpoint's rules are invalid: " + exception.Message, exception);
            }
        }

        internal static void WritePreview(C3MatchDatabase db, byte[] jpeg) =>
            db.Execute("INSERT OR REPLACE INTO parts VALUES(@p1,@p2,@p3)", PreviewEntry, jpeg.Length, Wrap(jpeg));

        // A payload's zstd frame with its checksum, for writes that have no
        // writer's compressor at hand.
        internal static byte[] Wrap(ReadOnlySpan<byte> bytes)
        {
            using var compressor = new Compressor(3);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            byte[] data = compressor.Wrap(bytes).ToArray();
            if (data.Length > C3MatchDatabase.MaximumBlobBytes) throw new InvalidDataException("Oversized compressed match payload.");
            return data;
        }

        // snapshot: the image goes with that snapshot, when the file holds it.
        internal static void AppendImage(C3MatchDatabase db, string kind, long tick, ReadOnlySpan<byte> png, uint playerSlot = 0,
            bool snapshot = false)
        {
            if (png.Length > C3MatchContainerReader.MaximumEntryBytes(kind + ".png"))
                throw new InvalidDataException("Oversized match image.");
            db.Execute("INSERT INTO images(kind,tick,player_slot,snapshot,raw_size,data) VALUES(@p1,@p2,@p3," +
                "(SELECT tick FROM snapshots WHERE tick=@p2 AND @p4),@p5,@p6)", kind, tick, playerSlot, snapshot, png.Length, Wrap(png));
        }

        // A list's view of a file: its metadata, players and sections, so a
        // list knows what the file continues or replays without opening it.
        public static C3MatchMeta ReadMeta(string path, out bool unfinished)
        {
            using var db = new C3MatchDatabase(path, listing: true);
            C3MatchMeta meta = ReadListed(db);
            unfinished = !meta.finished;
            return meta;
        }

        // The list's view with every save and autosave the file holds, the
        // last written first.
        public static C3MatchMeta ReadMeta(string path, out bool unfinished, out List<C3MatchListingCheckpoint> checkpoints)
        {
            using var db = new C3MatchDatabase(path, listing: true);
            C3MatchMeta meta = ReadListed(db);
            var found = new List<C3MatchListingCheckpoint>();
            // A save is what the save checkpoint names, whatever autosave
            // shares its tick.
            db.Query("SELECT s.kind='save' OR c.tick IS NOT NULL,s.tick,s.game_seconds,s.saved_at,s.rules FROM snapshots s " +
                "LEFT JOIN checkpoints c ON c.tick=s.tick AND c.name='save' WHERE s.kind NOT IN ('copy','map') " +
                "ORDER BY s.saved_at DESC,s.tick DESC", row =>
            {
                long tick = row.GetInt64(1);
                double seconds = row.GetDouble(2);
                if (tick < 0 || !(seconds is >= 0 and <= C3MatchMeta.MaximumGameSeconds))
                    throw new InvalidDataException("Invalid match checkpoint.");
                DateTime savedAt = DateTime.TryParse(row.GetString(3), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out DateTime written) ? written.ToLocalTime() : default;
                found.Add(new C3MatchListingCheckpoint(row.GetInt64(0) == 0, (ulong)tick, seconds, savedAt,
                    ReadRules(row.GetString(4))));
            });
            checkpoints = found;
            unfinished = !meta.finished;
            return meta;
        }

        // A list's metadata: with the sections, and the feed's version a
        // strict build judges the file by (C3ReplayFeed.Unopenable).
        private static C3MatchMeta ReadListed(C3MatchDatabase db)
        {
            C3MatchMeta meta = ReadMeta(db);
            ReadSections(db, meta);
            if (meta.Has(C3ReplayFeed.Section))
            {
                meta.replayVersion = C3ReplayFeed.ListedVersion(db);
                meta.replayStart = db.ScalarLong("SELECT coalesce((SELECT first_tick FROM replay_feed ORDER BY seq LIMIT 1),-1)");
            }
            return meta;
        }

        // The sections are the rows the file holds.
        internal static void ReadSections(C3MatchDatabase db, C3MatchMeta meta)
        {
            if (db.ScalarLong("SELECT EXISTS (SELECT 1 FROM parts WHERE name=@p1)", C3MatchWorldCodec.ManifestEntry) != 0)
                meta.AddSection(C3MatchWorldCodec.Section);
            if (db.ScalarLong("SELECT EXISTS (SELECT 1 FROM parts WHERE name=@p1)", C3ReplayFeed.LayoutsEntry) != 0)
                meta.AddSection(C3ReplayFeed.Section);
            if (db.ScalarLong("SELECT EXISTS (SELECT 1 FROM snapshots WHERE kind!=@p1)", C3SnapshotKind.Map) != 0)
                meta.AddSection(C3WorldSnapshot.Section);
            foreach ((string section, string table) in new[]
                     {
                         (C3MatchMinimap.Section, "minimap"),
                         (StatisticsSection, "statistics")
                     })
                if (db.ScalarLong($"SELECT EXISTS (SELECT 1 FROM {table})") != 0) meta.AddSection(section);
        }

        public const string StatisticsSection = "statistics";

        // The metadata's keys. A key the file lacks reads as its default, one
        // this build does not know is left unread: a new field is a new key.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] MetaKeys =
        {
            "build", "started_at", "saved_at", "game_seconds", "ticks_per_second", "humans", "map_name", "map_width",
            "map_height", "setup", "finished", "cheats", "name", "kind", "description", "author", "report_match_id", "map_labels",
            "played"
        };

        internal static C3MatchMeta ReadMeta(C3MatchDatabase db)
        {
            var values = new Dictionary<string, object>(StringComparer.Ordinal);
            long bytes = 0;
            db.Query("SELECT key,value,length(value) FROM meta WHERE key IN (" + string.Join(",", MetaKeys.Select(key => "'" + key + "'")) + ")",
                row =>
                {
                    bytes += row.GetInt64(2);
                    if (bytes > 1 << 20) throw new InvalidDataException("Oversized match metadata.");
                    values[row.GetString(0)] = row.GetValue(1);
                });
            if (values.Count == 0) throw new InvalidDataException("The match file has no metadata.");
            // Another program's file may type its values otherwise.
            string Text(string key) => values.TryGetValue(key, out object? value)
                ? value as string ?? throw new InvalidDataException("Invalid match metadata type.")
                : string.Empty;
            long Integer(string key) => values.TryGetValue(key, out object? value)
                ? value is long number ? number : throw new InvalidDataException("Invalid match metadata type.")
                : 0;
            var meta = new C3MatchMeta
            {
                build = Text("build"), date = Text("started_at"), savedAt = Text("saved_at"),
                gameSeconds = values.TryGetValue("game_seconds", out object? seconds)
                    ? seconds switch
                    {
                        double real => real,
                        long whole => whole,
                        _ => throw new InvalidDataException("Invalid match metadata type.")
                    }
                    : 0,
                ticksPerSecond = checked((int)Integer("ticks_per_second")), humans = checked((int)Integer("humans")),
                finished = Integer("finished") != 0, cheats = Integer("cheats") != 0, played = Integer("played") != 0, name = Text("name"), kind = Text("kind"),
                description = Text("description"), author = Text("author"), reportMatchId = Text("report_match_id")
            };
            meta.map.name = Text("map_name");
            meta.map.width = checked((int)Integer("map_width"));
            meta.map.height = checked((int)Integer("map_height"));
            try
            {
                meta.setup = C3MatchSetup.ReadText(Text("setup"));
                if (meta.setup.Length != 0) C3MatchSetup.FromArguments(meta.setup);
            }
            catch (FormatException exception) { throw new InvalidDataException("Invalid setup.", exception); }
            meta.mapLabels = Text("map_labels");
            try { C3MatchArgument.Read(meta.mapLabels); }
            catch (FormatException exception) { throw new InvalidDataException("Invalid map labels.", exception); }
            var addons = new List<C3MatchAddon>();
            db.Query("SELECT id,version FROM addons WHERE length(id) <= 64 AND length(version) <= 64 ORDER BY position LIMIT 65", row =>
                addons.Add(new C3MatchAddon { id = row.GetString(0), version = row.GetString(1) }));
            if (addons.Count > 64) throw new InvalidDataException("The match metadata names too many addons.");
            meta.addons = addons.ToArray();
            var players = new List<C3MatchFilePlayer>();
            db.Query("SELECT slot,name,country,color,team,result,score,length(name),length(country),name_key,bot,bot_key,bot_addon " +
                "FROM players ORDER BY slot", row =>
            {
                if (players.Count == C3ControlSet.MaximumSlot) throw new InvalidDataException("The match metadata has too many players.");
                // Another program's file may type its columns otherwise.
                foreach (int column in new[] { 1, 2, 9, 10, 11, 12 })
                    if (row.IsDBNull(column) || row.GetFieldType(column) != typeof(string)) throw new InvalidDataException("Invalid player metadata text.");
                foreach (int column in new[] { 0, 3, 4, 5, 6 })
                    if (row.IsDBNull(column) || row.GetFieldType(column) != typeof(long)) throw new InvalidDataException("Invalid player metadata integer.");
                if (row.GetInt64(7) > 1024 || row.GetInt64(8) > 1024) throw new InvalidDataException("Oversized player metadata.");
                long result = row.GetInt64(5);
                if (result is < 0 or > byte.MaxValue || !Enum.IsDefined(typeof(C3PlayerResult), (C3PlayerResult)result))
                    throw new InvalidDataException("The player metadata names an unknown result.");
                string nameKey = row.GetString(9), bot = row.GetString(10), botKey = row.GetString(11), botAddon = row.GetString(12);
                if (nameKey.Length > C3RosterCountry.MaximumNameKeyBytes || bot.Length > C3BotType.MaximumNameBytes ||
                    botKey.Length > C3BotType.MaximumKeyBytes || botAddon.Length > C3BotType.MaximumNameBytes)
                    throw new InvalidDataException("Oversized player metadata.");
                players.Add(new C3MatchFilePlayer
                {
                    slot = row.GetInt32(0), name = row.GetString(1), country = row.GetString(2),
                    color = row.GetInt32(3), team = row.GetInt32(4),
                    result = (C3PlayerResult)result, score = row.GetInt32(6),
                    nameKey = nameKey, bot = bot, botKey = botKey, botAddon = botAddon
                });
            });
            db.Query("SELECT DISTINCT slot FROM statistics", row =>
            {
                long slot = row.GetInt64(0);
                foreach (C3MatchFilePlayer player in players)
                    if (player.slot == slot) player.statistics = true;
            });
            meta.players = players.ToArray();
            meta.schemaVersion = db.FileVersion;
            return meta;
        }

        // The keys in place, and the players by slot.
        internal static void WriteMeta(C3MatchDatabase db, C3MatchMeta meta)
        {
            object[] values =
            {
                meta.build, meta.date, meta.savedAt, meta.gameSeconds, meta.ticksPerSecond, meta.humans,
                meta.map.name, meta.map.width, meta.map.height, C3MatchSetup.WriteText(meta.setup), meta.finished ? 1 : 0,
                meta.cheats ? 1 : 0, meta.name, meta.kind, meta.description, meta.author, meta.reportMatchId, meta.mapLabels,
                meta.played ? 1 : 0
            };
            for (int index = 0; index < MetaKeys.Length; index++)
                db.Execute("INSERT OR REPLACE INTO meta VALUES(@p1,@p2)", MetaKeys[index], values[index]);
            db.Execute("DELETE FROM addons");
            for (int index = 0; index < meta.addons.Length; index++)
                db.Execute("INSERT INTO addons VALUES(@p1,@p2,@p3)", index, meta.addons[index].id, meta.addons[index].version);
            db.Execute("DELETE FROM players WHERE slot NOT IN (" +
                string.Join(",", meta.players.Select(player => player.slot.ToString(CultureInfo.InvariantCulture)).Append("0")) + ")");
            foreach (C3MatchFilePlayer player in meta.players)
                db.Execute("INSERT INTO players VALUES(@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11) ON CONFLICT(slot) DO UPDATE SET " +
                    "name=excluded.name,country=excluded.country,color=excluded.color,team=excluded.team," +
                    "result=excluded.result,score=excluded.score,name_key=excluded.name_key,bot=excluded.bot,bot_key=excluded.bot_key," +
                    "bot_addon=excluded.bot_addon",
                    player.slot, player.name, player.country, player.color, player.team, (int)player.result, player.score,
                    player.nameKey, player.bot, player.botKey, player.botAddon);
        }

        // Drops snapshots, their checkpoints and the client images saved
        // with them.
        internal static void DropSnapshots(C3MatchDatabase db, string where, params object[] values)
        {
            DropSnapshotRows(db, where, values);
            DropChunks(db);
        }

        private static void DropSnapshotRows(C3MatchDatabase db, string where, params object[] values)
        {
            db.Execute("DELETE FROM statistics WHERE tick IN (SELECT tick FROM snapshots WHERE " + where + ")", values);
            db.Execute("DELETE FROM snapshots WHERE " + where, values);
        }

        // A terrain chunk goes with the last terrain that names it, and a
        // pack with its last chunk.
        internal static void DropChunks(C3MatchDatabase db)
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (byte[] record in TerrainRecords(db, "main"))
                foreach (byte[] hash in C3TerrainChunks.Hashes(record))
                    live.Add(Convert.ToBase64String(hash));
            var dead = new List<byte[]>();
            db.Query("SELECT hash FROM terrain_chunks", row =>
            {
                byte[] hash = row.GetFieldValue<byte[]>(0);
                if (!live.Contains(Convert.ToBase64String(hash))) dead.Add(hash);
            });
            foreach (byte[] hash in dead) db.Execute("DELETE FROM terrain_chunks WHERE hash=@p1", hash);
            db.Execute("DELETE FROM terrain_packs WHERE id NOT IN (SELECT pack FROM terrain_chunks)");
        }

        // Every terrain record of a schema's file: the world's and its
        // pinned snapshots', or only those of the ticks named.
        private static List<byte[]> TerrainRecords(C3MatchDatabase db, string schema, string? ticks = null)
        {
            var records = new List<byte[]>();
            using Decompressor decompressor = NewDecompressor();
            void Row(SqliteDataReader row) => records.Add(Inflate(decompressor, row.GetFieldValue<byte[]>(1), row.GetInt64(0)));
            if (ticks == null)
                db.Query($"SELECT raw_size,data FROM {schema}.parts WHERE name=@p1", Row, C3MatchWorldCodec.TerrainEntry);
            db.Query($"SELECT raw_size,data FROM {schema}.snapshot_parts WHERE name=@p1" + (ticks == null ? "" : " AND tick IN " + ticks),
                Row, TerrainPart);
            return records;
        }

        // Puts the pinned snapshots of the file at from, with their parts and
        // the terrain chunks they name, in place of db's own: a file's
        // pinned snapshots move whole into another. Both are
        // this build's files; outside a transaction.
        internal static void CopyPinned(C3MatchDatabase db, string from)
        {
            db.Execute("ATTACH DATABASE @p1 AS pinned", from);
            try
            {
                db.Transaction(() =>
                {
                    DropSnapshots(db, "kind='pinned'");
                    const string pinned = "(SELECT tick FROM pinned.snapshots WHERE kind='pinned')";
                    db.Execute("INSERT INTO snapshots SELECT * FROM pinned.snapshots WHERE kind='pinned'");
                    db.Execute("INSERT INTO snapshot_parts SELECT * FROM pinned.snapshot_parts WHERE tick IN " + pinned);
                    // The chunks their terrains name that this file lacks,
                    // with their packs under ids past its own.
                    var lacking = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    foreach (byte[] record in TerrainRecords(db, "pinned", pinned))
                        foreach (byte[] hash in C3TerrainChunks.Hashes(record))
                            if (db.ScalarLong("SELECT count(*) FROM terrain_chunks WHERE hash=@p1", hash) == 0)
                                lacking[Convert.ToBase64String(hash)] = hash;
                    long past = db.ScalarLong("SELECT coalesce(max(id),0) FROM terrain_packs");
                    foreach (byte[] hash in lacking.Values)
                    {
                        db.Execute("INSERT OR IGNORE INTO terrain_packs SELECT id+@p1,raw_size,data FROM pinned.terrain_packs " +
                            "WHERE id=(SELECT pack FROM pinned.terrain_chunks WHERE hash=@p2)", past, hash);
                        db.Execute("INSERT INTO terrain_chunks SELECT hash,pack+@p1,at,length FROM pinned.terrain_chunks WHERE hash=@p2",
                            past, hash);
                    }
                });
            }
            finally { db.Execute("DETACH DATABASE pinned"); }
        }

        // Retention after a snapshot: the save and the autosaves it replaced
        // go, but the newest keptAutos autosaves and whatever a checkpoint
        // names. Zero keeps every autosave. Pinned snapshots and ticks
        // requested by Save As stay.
        internal static void Retain(C3MatchDatabase db, long written, int keptAutos, Func<ulong, bool>? retainTick)
        {
            const string obsolete = "tick!=@p1 AND tick NOT IN (SELECT tick FROM checkpoints) AND (kind='save' OR " +
                "kind='auto' AND @p2>0 AND tick NOT IN (SELECT tick FROM snapshots WHERE kind='auto' ORDER BY saved_at DESC," +
                "tick DESC LIMIT @p2))";
            if (retainTick == null)
            {
                DropSnapshots(db, obsolete, written, keptAutos);
                return;
            }

            var drop = new List<long>();
            db.Scan("SELECT tick FROM snapshots WHERE " + obsolete, row =>
            {
                long tick = row.GetInt64(0);
                if (!retainTick(checked((ulong)tick))) drop.Add(tick);
            }, written, keptAutos);
            foreach (long tick in drop) DropSnapshotRows(db, "tick=@p1", tick);
            DropChunks(db);
        }

        // Cuts the file back to a snapshot, as continuing it here does: the
        // replay after it goes, with the snapshots, replay checkpoints,
        // minimap samples, bot events, images and statistics that follow.
        // The file stays one timeline. Returns the replay's length.
        internal static long CutAfter(C3MatchDatabase db, long tick)
        {
            long first = db.ScalarLong("SELECT feed_seq FROM snapshots WHERE tick=@p1", tick);
            C3ReplayValuePacks.PrepareCut(db, first, tick);
            DropSnapshots(db, "tick>@p1", tick);
            db.Execute("DELETE FROM replay_feed WHERE seq>=@p1", first);
            db.Execute("DELETE FROM replay_checkpoints WHERE resume_seq>=@p1 OR tick>@p2", first, tick);
            C3ReplayValuePacks.Prune(db);
            db.Execute("DELETE FROM minimap WHERE tick>@p1", tick);
            db.Execute("DELETE FROM bot_events WHERE tick>@p1", tick);
            db.Execute("DELETE FROM bot_log WHERE tick>@p1", tick);
            db.Execute("DELETE FROM actions WHERE tick>@p1", tick);
            db.Execute("DELETE FROM images WHERE tick>@p1", tick);
            db.Execute("DELETE FROM statistics WHERE tick>@p1", tick);
            return first;
        }

        // A world or snapshot part's row name: its codec entry without the
        // .bin every codec entry ends in.
        internal static string PartName(string name) => name.EndsWith(".bin", StringComparison.Ordinal)
            ? name[..^4]
            : throw new InvalidDataException("Unknown match payload: " + name);

        internal static string CodecName(string name) => name + ".bin";

        // A payload's zstd frame, which must carry its checksum, inflated to
        // exactly raw bytes.
        internal static byte[] Inflate(Decompressor decompressor, byte[] compressed, long raw)
        {
            if (raw is < 0 or > C3MatchDatabase.MaximumBlobBytes)
                throw new InvalidDataException("The match payload declares an oversized raw_size.");
            if (compressed.Length < 6 || compressed[0] != 0x28 || compressed[1] != 0xb5 || compressed[2] != 0x2f ||
                compressed[3] != 0xfd || (compressed[4] & 4) == 0)
                throw new InvalidDataException("The zstd frame has no content checksum.");
            byte[] decoded = new byte[raw];
            try
            {
                if (decompressor.Unwrap(compressed, decoded) != raw)
                    throw new InvalidDataException("The zstd payload does not match raw_size.");
            }
            catch (ZstdException error) { throw new InvalidDataException("The zstd payload checksum or frame is corrupt.", error); }
            return decoded;
        }

        internal static Decompressor NewDecompressor()
        {
            var decompressor = new Decompressor();
            decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, 28);
            return decompressor;
        }
    }

    internal sealed class C3MatchContainerWriter : IDisposable
    {
        internal C3MatchDatabase Database { get; }
        private readonly Compressor compressor = new(3);
        private readonly C3MinimapDeltas minimapDeltas = new();
        private C3MatchMeta meta;
        private bool transaction;
        private bool closed;
        private bool checkpointMetadata;
        private long nextSequence;
        private readonly Dictionary<string, (byte[] Hash, byte[] Bytes)> pendingChunks = new(StringComparer.Ordinal);

        public C3MatchContainerWriter(string path, C3MatchMeta meta, bool recording = false,
            Action<C3MatchContainerWriter>? import = null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                Database = new C3MatchDatabase(path, create: true, recording: recording);
                this.meta = meta.Clone();
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
                // A file with a feed holds its version and layouts from the start.
                Transaction(writer =>
                {
                    C3MatchContainer.WriteMeta(Database, this.meta);
                    if (import != null) import(writer);
                    else if (this.meta.Has(C3ReplayFeed.Section))
                        writer.Append(C3ReplayFeed.LayoutsEntry, C3WireLayoutTable.Write(C3WireLayouts.Current));
                });
                Database.Checkpoint();
            }
            catch
            {
                compressor.Dispose();
                Database?.Dispose();
                throw;
            }
        }

        // An existing file; resume: a recorder goes on writing it live.
        // migrations: a test's ladder (C3MatchDatabase).
        internal C3MatchContainerWriter(string path, bool resume = false, IReadOnlyList<string>? migrations = null)
        {
            try
            {
                Database = new C3MatchDatabase(path, writable: true, recording: resume, resume: resume,
                    migrations: migrations);
                meta = C3MatchContainer.ReadMeta(Database);
                C3MatchContainer.ReadSections(Database, meta);
                nextSequence = Database.ScalarLong("SELECT coalesce(max(seq)+1,0) FROM replay_feed");
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            }
            catch
            {
                compressor.Dispose();
                Database?.Dispose();
                throw;
            }
        }

        private C3MatchExportPins? exportPins;
        internal C3MatchExportPins ExportPins => exportPins ??= new C3MatchExportPins(Database);

        internal C3MatchMeta Meta => meta;

        // The file's replay batches written so far.
        internal long FeedLength
        {
            get => nextSequence;
            set => nextSequence = value;
        }

        public void Transaction(Action<C3MatchContainerWriter> write)
        {
            if (transaction)
            {
                write(this);
                return;
            }
            C3MatchMeta previous = meta.Clone();
            long sequence = nextSequence;
            try
            {
                Database.Transaction(() =>
                {
                    transaction = true;
                    try { write(this); }
                    finally { transaction = false; }
                });
            }
            catch
            {
                checkpointMetadata = false;
                minimapDeltas.Clear();
                meta = previous;
                nextSequence = sequence;
                throw;
            }
            bool checkpoint = checkpointMetadata;
            checkpointMetadata = false;
            if (checkpoint) Database.Checkpoint(truncate: false);
        }

        // A match moving on to another file leaves this one at its save:
        // the autosaves after it go, except a tick a copy still reads, and
        // the file lists at the save's time again. Returns whether the file
        // holds a save.
        internal bool DropAutosavesAfterSave(Func<ulong, bool> retainTick)
        {
            bool held = false;
            Transaction(_ =>
            {
                long? save = null;
                string savedAt = string.Empty;
                Database.Query("SELECT s.tick,s.saved_at FROM snapshots s JOIN checkpoints c ON c.tick=s.tick AND c.name='save'",
                    row =>
                    {
                        save = row.GetInt64(0);
                        savedAt = row.GetString(1);
                    });
                if (save is not { } tick) return;
                held = true;
                var later = new List<long>();
                Database.Scan("SELECT tick FROM snapshots WHERE kind='auto' AND tick>@p1", row =>
                {
                    long at = row.GetInt64(0);
                    if (!retainTick(checked((ulong)at))) later.Add(at);
                }, tick);
                if (later.Count != 0)
                    C3MatchContainer.DropSnapshots(Database, $"tick IN ({string.Join(",", later)})");
                C3MatchMeta next = meta.Clone();
                next.savedAt = savedAt;
                WriteMeta(next);
            });
            return held;
        }

        public void WriteMeta(C3MatchMeta updated)
        {
            void Write()
            {
                meta = updated.Clone();
                C3MatchContainer.WriteMeta(Database, meta);
                checkpointMetadata = true;
            }
            if (transaction) Write();
            else Transaction(_ => Write());
        }

        // Each player's statistics at a tick: a snapshot's, or the end of a
        // recording. Rows of a tick no snapshot holds are an older end's.
        internal void WriteStatistics(ulong tick, IReadOnlyDictionary<uint, byte[]> payloads) => Transaction(_ =>
        {
            Database.Execute("DELETE FROM statistics WHERE tick NOT IN (SELECT tick FROM snapshots)");
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, 3);
            foreach ((uint slot, byte[] bytes) in payloads)
                Database.Execute("INSERT OR REPLACE INTO statistics VALUES(@p1,@p2,@p3,@p4)", checked((long)tick), slot,
                    bytes.Length, compressor.Wrap(bytes).ToArray());
        });

        // The statistics written at a tick, in the file's wire layouts.
        internal Dictionary<uint, byte[]> ReadStatistics(ulong tick)
        {
            var payloads = new Dictionary<uint, byte[]>();
            using Decompressor decompressor = C3MatchContainer.NewDecompressor();
            Database.Query("SELECT slot,raw_size,data FROM statistics WHERE tick=@p1", row =>
                payloads[checked((uint)row.GetInt64(0))] =
                    C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(2), row.GetInt64(1)), checked((long)tick));
            return payloads;
        }

        // fast: a recorder behind its match compresses quickly.
        public void Append(string name, ReadOnlySpan<byte> bytes, bool fast = false)
        {
            if (name.Length > 1024 || bytes.Length > C3MatchContainerReader.MaximumEntryBytes(name)) throw new InvalidDataException("Oversized match payload.");
            if (C3MatchMinimap.TryEntry(name, out ulong minimapTick, out string minimapLayer))
            {
                byte[] raw = bytes.ToArray();
                void Write(C3MatchContainerWriter file)
                {
                    byte[] data = minimapDeltas.Encode(Database, compressor, checked((long)minimapTick), minimapLayer, raw);
                    Database.Execute("INSERT OR REPLACE INTO minimap VALUES(@p1,@p2,@p3,@p4)", checked((long)minimapTick), minimapLayer, raw.Length, data);
                }
                if (transaction) Write(this); else Transaction(Write);
                return;
            }
            // The world's terrain comes as its chunks, then the record that
            // names them (C3MatchWorldCodec.Encode).
            if (C3MatchWorldCodec.TryChunk(name, out byte[] hash))
            {
                if (!C3TerrainChunks.Names(hash, bytes)) throw new InvalidDataException("A terrain chunk is not what its name says.");
                pendingChunks[Convert.ToBase64String(hash)] = (hash, bytes.ToArray());
                return;
            }
            if (name == C3MatchWorldCodec.TerrainEntry)
            {
                byte[] record = bytes.ToArray();
                var chunks = new List<(byte[] Hash, byte[] Bytes)>();
                foreach (byte[] named in C3TerrainChunks.Hashes(record))
                    if (pendingChunks.TryGetValue(Convert.ToBase64String(named), out var chunk)) chunks.Add(chunk);
                pendingChunks.Clear();
                if (transaction) PutTerrain(null, record, chunks);
                else Transaction(_ => PutTerrain(null, record, chunks));
                return;
            }
            // Every payload is its own checksummed zstd frame.
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, fast ? 1 : C3ReplayFeed.IsBatchEntry(name) ? 9 : 3);
            byte[] data;
            // Into a pooled buffer: a save's garbage collections pause
            // the tick however far off it the save is written.
            byte[] bound = System.Buffers.ArrayPool<byte>.Shared.Rent(Compressor.GetCompressBound(bytes.Length));
            try { data = bound.AsSpan(0, compressor.Wrap(bytes, bound)).ToArray(); }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(bound); }
            if (data.Length > C3MatchDatabase.MaximumBlobBytes) throw new InvalidDataException("Oversized compressed match payload.");
            int rawSize = bytes.Length;
            if (transaction) Put(name, rawSize, data);
            else Transaction(_ => Put(name, rawSize, data));
        }

        private void Put(string name, int size, byte[] data)
        {
            if (name is C3MatchContainer.ScreenshotEntry or C3MatchContainer.MinimapEntry)
            {
                Database.Execute("INSERT INTO images(kind,tick,player_slot,raw_size,data) VALUES(@p1,@p2,0,@p3,@p4)", name[..^4],
                    (long)(meta.gameSeconds * meta.ticksPerSecond), size, data);
            }
            else if (C3MatchMinimap.TryEntry(name, out ulong minimapTick, out string layer))
            {
                Database.Execute("INSERT OR REPLACE INTO minimap VALUES(@p1,@p2,@p3,@p4)", checked((long)minimapTick), layer, size, data);
            }
            else if (name.StartsWith(C3MatchWorldCodec.Prefix, StringComparison.Ordinal) ||
                     name is C3ReplayFeed.BootstrapEntry or C3ReplayFeed.LayoutsEntry or C3MatchContainer.PreviewEntry or C3ReplayRecorderPart.Entry
                         or C3ReplayRecorderPart.WorkingEntry)
            {
                Database.Execute("INSERT OR REPLACE INTO parts VALUES(@p1,@p2,@p3)", name, size, data);
            }
            else if (C3ReplayFeed.TryBatchTick(name, out ulong firstTick))
            {
                // The writer numbers batches: a recorder's go on in the file it continues.
                Database.Execute("INSERT INTO replay_feed VALUES(@p1,@p2,@p3,@p4)", nextSequence++, checked((long)firstTick), size, data);
            }
            else if (C3ReplayFeed.TryCheckpointTick(name, out ulong tick))
            {
                Database.Execute("INSERT OR REPLACE INTO replay_checkpoints VALUES(@p1,@p2,@p3,@p4)", checked((long)tick), nextSequence, size, data);
            }
            else if (C3WorldSnapshot.IsSnapshotEntry(name))
            {
                // Snapshot writes the row first; parts appended on their own
                // (tests, the crash probe) list as a save under the default rules.
                long at = checked((long)C3WorldSnapshot.TickOf(name));
                string part = C3MatchContainer.PartName(name[C3WorldSnapshot.Prefix((ulong)at).Length..]);
                Database.Execute("INSERT OR IGNORE INTO snapshots VALUES(@p1,@p2,@p3,'save',@p4,@p5)", at,
                    meta.ticksPerSecond == 0 ? 0d : (double)at / meta.ticksPerSecond, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    nextSequence, C3MatchRules.Default.ToText());
                Database.Execute("INSERT OR REPLACE INTO snapshot_parts VALUES(@p1,@p2,@p3,@p4)", at, part, size, data);
            }
            else throw new InvalidDataException("Unknown match payload: " + name);
        }

        // A world snapshot of this kind (C3SnapshotKind), and the checkpoint
        // it moves; Retain drops what it replaced. Without metadata only the
        // save time changes.
        // The slots' bot states go with it, replacing what the tick held.
        // rules: the rules in effect at the tick.
        internal void Snapshot(IReadOnlyList<(string Entry, byte[] Bytes)> parts, ulong tick, C3MatchMeta? updated,
            string kind, C3MatchRules rules, int keptAutos = 1, IReadOnlyList<C3BotStateRow>? botStates = null,
            WorldTerrainBlueprint? terrain = null, Func<ulong, bool>? retainTick = null)
        {
            long at = checked((long)tick);
            (byte[] Record, IReadOnlyList<(byte[] Hash, byte[] Bytes)> Chunks)? encodedTerrain =
                terrain != null ? C3TerrainChunks.Encode(terrain) : null;
            Transaction(writer =>
            {
                string saved = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                double seconds = updated?.gameSeconds ?? (meta.ticksPerSecond == 0 ? 0d : (double)at / meta.ticksPerSecond);
                // Replaced in place: a checkpoint naming the tick stays, a
                // copy's snapshot never takes over a checkpoint's, a pinned
                // one stays pinned, and a map terrain write never clobbers a
                // world snapshot row or its parts.
                if (kind == C3SnapshotKind.Map)
                {
                    Database.Execute("INSERT INTO snapshots VALUES(@p1,@p2,@p3,@p4,@p5,@p6) ON CONFLICT(tick) DO UPDATE SET " +
                        "game_seconds=excluded.game_seconds,saved_at=excluded.saved_at,feed_seq=excluded.feed_seq,rules=excluded.rules " +
                        "WHERE snapshots.kind='map'",
                        at, seconds, saved, kind, nextSequence, rules.ToText());
                }
                else
                {
                    exportPins?.Preserve(at, inheritTerrain: encodedTerrain == null);
                    if (encodedTerrain == null)
                        Database.Execute("DELETE FROM snapshot_parts WHERE tick=@p1 AND name!=@p2", at, C3MatchContainer.TerrainPart);
                    else
                        Database.Execute("DELETE FROM snapshot_parts WHERE tick=@p1", at);
                    Database.Execute("INSERT INTO snapshots VALUES(@p1,@p2,@p3,@p4,@p5,@p6) ON CONFLICT(tick) DO UPDATE SET " +
                        "game_seconds=excluded.game_seconds,saved_at=excluded.saved_at,feed_seq=excluded.feed_seq,rules=excluded.rules," +
                        "kind=CASE WHEN snapshots.kind='pinned' OR excluded.kind='copy' THEN snapshots.kind ELSE excluded.kind END",
                        at, seconds, saved, kind, nextSequence, rules.ToText());
                }
                foreach (var part in parts) writer.Append(part.Entry, part.Bytes);
                foreach (C3BotStateRow row in botStates ?? Array.Empty<C3BotStateRow>()) PutBotState(at, row);
                if (encodedTerrain is { } kept) PutTerrain(at, kept.Record, kept.Chunks);
                if (C3SnapshotKind.Checkpoint(kind) is { } checkpoint)
                    Database.Execute("INSERT OR REPLACE INTO checkpoints VALUES(@p1,@p2)", checkpoint, at);
                if (kind != C3SnapshotKind.Copy && kind != C3SnapshotKind.Map)
                    C3MatchContainer.Retain(Database, at, keptAutos, exportPins == null ? retainTick :
                        tick => exportPins.Retains(tick) || retainTick?.Invoke(tick) == true);
                C3MatchMeta next = updated ?? meta.Clone();
                // A copy's snapshot is another file's save: this file lists
                // the time of its own.
                next.savedAt = kind == C3SnapshotKind.Copy ? meta.savedAt : saved;
                writer.WriteMeta(next);
            });
        }

        // A pinned snapshot under its own key, which no checkpoint names and
        // no retention drops, as the editor's history keeps them.
        // gameSeconds: its world's own time, which the key does not tell.
        internal void Pin(IReadOnlyList<(string Entry, byte[] Bytes)> parts, ulong key, double gameSeconds, C3MatchRules rules,
            IReadOnlyList<C3BotStateRow> botStates)
        {
            long at = checked((long)key);
            Transaction(writer =>
            {
                C3MatchContainer.DropSnapshots(Database, "tick=@p1", at);
                Database.Execute("INSERT INTO snapshots VALUES(@p1,@p2,@p3,@p4,@p5,@p6)", at, gameSeconds,
                    DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), C3SnapshotKind.Pinned, nextSequence, rules.ToText());
                foreach (var part in parts) writer.Append(part.Entry, part.Bytes);
                foreach (C3BotStateRow row in botStates) PutBotState(at, row);
            });
        }

        // A pinned snapshot under another key, its parts and the manifest
        // naming it (C3WorldSnapshot.Rekeyed) moved over.
        internal void Rekey(ulong from, ulong to, (string Entry, byte[] Bytes) manifest)
        {
            long at = checked((long)from), next = checked((long)to);
            Transaction(writer =>
            {
                Database.Execute("INSERT INTO snapshots SELECT @p2,game_seconds,saved_at,kind,feed_seq,rules FROM snapshots WHERE tick=@p1",
                    at, next);
                Database.Execute("UPDATE snapshot_parts SET tick=@p2 WHERE tick=@p1", at, next);
                Database.Execute("DELETE FROM snapshots WHERE tick=@p1", at);
                writer.Append(manifest.Entry, manifest.Bytes);
            });
        }

        // A pinned snapshot's terrain, starts and Starting sets (C3SnapshotMap).
        internal void Attach(ulong key, C3SnapshotMap map)
        {
            long at = checked((long)key);
            (byte[] record, IReadOnlyList<(byte[] Hash, byte[] Bytes)> chunks) = C3TerrainChunks.Encode(map.Terrain);
            byte[] starts = map.EncodeStarts();
            Transaction(_ =>
            {
                PutTerrain(at, record, chunks);
                PutSnapshotPart(at, C3MatchContainer.StartsPart, starts);
            });
        }

        // A slot's bot state under its slot and type (C3MatchContainer.BotPart).
        private void PutBotState(long tick, C3BotStateRow row)
        {
            if (row.Type.Length == 0 || row.Type.Length > C3BotType.MaximumIdBytes) throw new InvalidDataException("A bot type's name is malformed.");
            PutSnapshotPart(tick, C3MatchContainer.BotPart + row.Slot.ToString(CultureInfo.InvariantCulture) + "/" + row.Type, row.Value);
        }

        private void PutSnapshotPart(long tick, string name, byte[] bytes)
        {
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, 3);
            Database.Execute("INSERT OR REPLACE INTO snapshot_parts VALUES(@p1,@p2,@p3,@p4)", tick, name, bytes.Length,
                compressor.Wrap(bytes).ToArray());
        }

        // A terrain (C3TerrainChunks), in place of the one it replaces: the
        // world's, or a pinned snapshot's. The chunks the file lacks go into
        // one new pack.
        private void PutTerrain(long? snapshot, byte[] record, IReadOnlyList<(byte[] Hash, byte[] Bytes)> chunks)
        {
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, 3);
            var fresh = new List<(byte[] Hash, byte[] Bytes)>();
            foreach ((byte[] hash, byte[] bytes) chunk in chunks)
                if (Database.ScalarLong("SELECT count(*) FROM terrain_chunks WHERE hash=@p1", chunk.hash) == 0) fresh.Add(chunk);
            foreach (byte[] hash in C3TerrainChunks.Hashes(record))
                if (Database.ScalarLong("SELECT count(*) FROM terrain_chunks WHERE hash=@p1", hash) == 0 &&
                    !fresh.Exists(chunk => chunk.Hash.AsSpan().SequenceEqual(hash)))
                    throw new InvalidDataException("A terrain names a chunk neither the file nor the write holds.");
            if (fresh.Count > 0)
            {
                using var pack = new MemoryStream();
                foreach ((_, byte[] bytes) in fresh) pack.Write(bytes, 0, bytes.Length);
                byte[] data = compressor.Wrap(pack.GetBuffer().AsSpan(0, (int)pack.Length)).ToArray();
                if (data.Length > C3MatchDatabase.MaximumBlobBytes) throw new InvalidDataException("Oversized terrain pack.");
                Database.Execute("INSERT INTO terrain_packs(raw_size,data) VALUES(@p1,@p2)", pack.Length, data);
                long id = Database.ScalarLong("SELECT last_insert_rowid()");
                long at = 0;
                foreach ((byte[] hash, byte[] bytes) in fresh)
                {
                    Database.Execute("INSERT INTO terrain_chunks VALUES(@p1,@p2,@p3,@p4)", hash, id, at, bytes.Length);
                    at += bytes.Length;
                }
            }

            if (snapshot is { } tick) PutSnapshotPart(tick, C3MatchContainer.TerrainPart, record);
            else
                Database.Execute("INSERT OR REPLACE INTO parts VALUES(@p1,@p2,@p3)", C3MatchWorldCodec.TerrainEntry, record.Length,
                    compressor.Wrap(record).ToArray());
            C3MatchContainer.DropChunks(Database);
        }

        // The match catalog the file's numbers are in: written whole into a
        // new file, appended to one a match goes on in.
        internal void WriteSids(C3SidTable sids)
        {
            if (transaction) C3SidTables.Write(Database, sids);
            else Transaction(_ => C3SidTables.Write(Database, sids));
        }

        internal void AppendBotEvents(IReadOnlyList<(uint Slot, ulong Tick, string Kind, string Fields)> events)
        {
            foreach (var row in events)
                Database.Execute("INSERT INTO bot_events(slot,tick,kind,fields) VALUES(@p1,@p2,@p3,@p4)", row.Slot,
                    checked((long)row.Tick), row.Kind, row.Fields);
        }

        internal void AppendActions(IReadOnlyList<(ulong Tick, C3MatchAction Action)> rows)
        {
            foreach ((ulong tick, C3MatchAction action) in rows)
                Database.Execute("INSERT INTO actions(tick,slot,bot,kind,outcome,reason,protocol,body) VALUES(@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8)",
                    checked((long)tick), action.Slot, action.Bot ? 1 : 0, (int)action.Kind, (int)action.Outcome,
                    (int)action.Reason, C3NetworkProtocol.Version, action.Body);
        }

        internal void AppendBotLog(IReadOnlyList<C3BotLogRow> lines)
        {
            foreach (C3BotLogRow row in lines)
                Database.Execute("INSERT INTO bot_log(slot,tick,turn,level,text) VALUES(@p1,@p2,@p3,@p4,@p5)", row.Slot,
                    checked((long)row.Tick), checked((long)row.Turn), row.Error ? "error" : "log", row.Text);
        }

        // A save-only match starts a new feed when capture is enabled again.
        internal void ClearReplay()
        {
            Database.Execute("DELETE FROM replay_feed");
            Database.Execute("DELETE FROM replay_checkpoints");
            C3ReplayValuePacks.Prune(Database);
            Database.Execute("UPDATE snapshots SET feed_seq=0");
            FeedLength = 0;
        }

        // Cuts the file back to a snapshot (C3MatchContainer.CutAfter) and
        // moves the replay it keeps into this build's wire layouts, so the
        // batches a match going on in it adds join one feed.
        internal void CutAfter(long tick)
        {
            minimapDeltas.Clear();
            FeedLength = C3MatchContainer.CutAfter(Database, tick);
            ToCurrentLayouts();
        }

        // Rewrites the feed batches and replay checkpoints of other wire
        // layouts in this build's, and the layout table with them.
        internal void ToCurrentLayouts()
        {
            if (C3ReplayFeed.ListedLayouts(Database) is not { } table ||
                C3WireOlderLayouts.For(C3WireLayoutTable.Read(table)) is not { } older)
                return;
            C3ReplayValuePacks.UnpackAll(Database);
            var valuePacks = new C3ReplayValuePacks();
            using Decompressor decompressor = C3MatchContainer.NewDecompressor();
            void Convert(string rows, string key, int level)
            {
                var keys = new List<long>();
                Database.Scan($"SELECT {key} FROM {rows}", row => keys.Add(row.GetInt64(0)));
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, level);
                foreach (long at in keys)
                {
                    byte[] decoded = Array.Empty<byte>();
                    if (rows == "replay_checkpoints") decoded = valuePacks.ReadCheckpoint(Database, decompressor, at);
                    else Database.Query($"SELECT raw_size,data FROM {rows} WHERE {key}=@p1", row =>
                        decoded = C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(1), row.GetInt64(0)), at);
                    byte[] current = C3ReplayFeed.Current(decoded, older);
                    if (current.AsSpan().SequenceEqual(decoded)) continue;
                    Database.Execute($"UPDATE {rows} SET raw_size=@p1,data=@p2 WHERE {key}=@p3", current.Length,
                        compressor.Wrap(current).ToArray(), at);
                }
            }

            Convert("replay_feed", "seq", 9);
            Convert("replay_checkpoints", "tick", 3);
            // Statistics rows are feed payloads too.
            var rows = new List<(long Tick, long Slot, byte[] Data, long Raw)>();
            Database.Query("SELECT tick,slot,data,raw_size FROM statistics", row =>
                rows.Add((row.GetInt64(0), row.GetInt64(1), row.GetFieldValue<byte[]>(2), row.GetInt64(3))));
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, 3);
            foreach (var row in rows)
            {
                byte[] current = C3ReplayFeed.Current(C3ReplayRecordKind.StatisticsState,
                    C3MatchContainer.Inflate(decompressor, row.Data, row.Raw), older);
                Database.Execute("UPDATE statistics SET raw_size=@p1,data=@p2 WHERE tick=@p3 AND slot=@p4", current.Length,
                    compressor.Wrap(current).ToArray(), row.Tick, row.Slot);
            }
            Append(C3ReplayFeed.LayoutsEntry, C3WireLayoutTable.Write(C3WireLayouts.Current));
        }
        internal void CopyImagesFrom(IReadOnlyList<(C3MatchImage Image, byte[] Bytes)> images)
        {
            Transaction(_ =>
            {
                foreach ((C3MatchImage image, byte[] bytes) in images)
                    C3MatchContainer.AppendImage(Database, image.Kind, checked((long)image.Tick), bytes, image.Player);
            });
        }
        internal void CompactAfterDeletion(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long pages = Database.ScalarLong("PRAGMA page_count");
            long freed = Database.ScalarLong("PRAGMA freelist_count");
            if (freed > pages / 4) Database.Vacuum(cancellationToken);
        }

        public void Abandon() => Close(finished: false);
        public void Dispose() => Close(finished: true);
        private void Close(bool finished)
        {
            if (closed) return;
            closed = true;
            try
            {
                Database.FinishWrites();
                if (finished)
                {
                    meta.finished = true;
                    WriteMeta(meta);
                }
            }
            finally
            {
                compressor.Dispose();
                Database.Dispose();
            }
        }
    }

    internal sealed class C3MatchContainerReader : IDisposable
    {
        // Payloads one file indexes: its minimap, feed batches and replay
        // checkpoints grow with game time (a 4-hour match indexes about 45k).
        // Bounds what a hostile file makes a reader hold.
        internal const int MaximumPayloads = 1 << 20;
        private readonly C3MatchDatabase db;
        private readonly Dictionary<string, Payload> payloads = new(StringComparer.Ordinal);
        private readonly List<string> names = new();
        private readonly List<C3MatchImage> images = new();
        private readonly List<C3MatchSnapshotRow> snapshots = new();
        private readonly List<ulong> terrainTicks = new();
        private readonly object snapshotGate = new();
        private ulong? indexedSnapshot;
        private Dictionary<string, Payload> snapshotPayloads = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<Decompressor> decompressors = new();
        private readonly C3ReplayValuePacks valuePacks = new();
        private readonly byte[]? recorderPart;
        internal readonly List<(ulong Tick, string Name, int ResumeSequence)> Checkpoints = new();
        internal readonly List<ulong> MinimapTicks = new();
        internal readonly List<ulong> StatisticsTicks = new();
        private readonly struct Payload
        {
            public Payload(string sql, object[] parameters, long rawSize, long compressedSize, bool chunk = false)
            {
                Sql = sql; Parameters = parameters; RawSize = rawSize; CompressedSize = compressedSize; Chunk = chunk;
            }
            public string Sql { get; }
            public object[] Parameters { get; }
            public long RawSize { get; }
            public long CompressedSize { get; }
            // A terrain chunk, its hash the one parameter: its pack's slice.
            public bool Chunk { get; }
        }

        private C3MatchContainerReader(string path, bool verify, IReadOnlyList<string>? migrations, C3BuildKind? buildKind)
        {
            Path = path;
            db = new C3MatchDatabase(path, verify: verify, migrations: migrations, buildKind: buildKind);
            try
            {
                Meta = C3MatchContainer.ReadMeta(db);
                C3MatchContainer.ReadSections(db, Meta);
                Sids = C3SidTables.Read(db);
                db.Query("SELECT id,kind,tick,raw_size,player_slot,length(data) FROM images ORDER BY id", row =>
                {
                    long id = row.GetInt64(0);
                    string kind = row.GetString(1);
                    if (id < 1 || row.GetInt64(2) < 0 || row.GetInt64(2) > C3MatchMeta.MaximumGameSeconds * ushort.MaxValue ||
                        row.GetInt64(4) < 0 || row.GetInt64(4) > uint.MaxValue)
                        throw new InvalidDataException("Invalid match image identity, tick or player slot.");
                    string name = $"images/{id.ToString(CultureInfo.InvariantCulture)}/{kind}.png";
                    Add(name, new Payload("SELECT data FROM images WHERE id=@p1", new object[] { id }, row.GetInt64(3), row.GetInt64(5)));
                    images.Add(new C3MatchImage(name, kind, (ulong)row.GetInt64(2), (uint)row.GetInt64(4)));
                    if (kind == "screenshot") Meta.screenshot = name;
                    else
                    {
                        Meta.minimap = name;
                        MinimapPlayer = checked((uint)row.GetInt64(4));
                    }
                });
                // Convenient latest-image names; history retains its own identities.
                if (Meta.screenshot.Length != 0) Add(C3MatchContainer.ScreenshotEntry, payloads[Meta.screenshot]);
                if (Meta.minimap.Length != 0) Add(C3MatchContainer.MinimapEntry, payloads[Meta.minimap]);
                db.Scan("SELECT tick,layer,raw_size,length(data) FROM minimap ORDER BY tick,layer", row =>
                {
                    long tick = row.GetInt64(0);
                    if (tick < 0 || tick > C3MatchMeta.MaximumGameSeconds * ushort.MaxValue)
                        throw new InvalidDataException("Invalid minimap tick.");
                    string layer = row.GetString(1);
                    Add(C3MatchMinimap.Entry((ulong)tick, layer), new Payload(
                        "SELECT data FROM minimap WHERE tick=@p1 AND layer=@p2", new object[] { tick, layer }, row.GetInt64(2), row.GetInt64(3)));
                    LatestMinimap = (ulong)tick;
                    if (layer == "overlay") MinimapTicks.Add((ulong)tick);
                });
                db.Query("SELECT DISTINCT tick FROM statistics WHERE tick NOT BETWEEN @p1 AND @p2 ORDER BY tick", row =>
                {
                    long tick = row.GetInt64(0);
                    if (tick < 0) throw new InvalidDataException("Negative statistics tick.");
                    StatisticsTicks.Add((ulong)tick);
                }, C3MatchExportPins.FirstArchiveTick, C3MatchExportPins.LastArchiveTick);
                Payload? terrain = null;
                db.Query("SELECT name,raw_size,length(data) FROM parts", row =>
                {
                    string part = row.GetString(0);
                    var payload = new Payload("SELECT data FROM parts WHERE name=@p1", new object[] { part }, row.GetInt64(1), row.GetInt64(2));
                    if (part == C3MatchWorldCodec.TerrainEntry) terrain = payload;
                    else Add(part, payload);
                });
                if (terrain is { } record)
                {
                    Add(C3MatchWorldCodec.TerrainEntry, record);
                    names.Remove(C3MatchWorldCodec.TerrainEntry);
                    foreach (byte[] hash in C3TerrainChunks.Hashes(Read(C3MatchWorldCodec.TerrainEntry)))
                        db.Query("SELECT length FROM terrain_chunks WHERE hash=@p1", row => Add(C3MatchWorldCodec.ChunkEntry(hash),
                            new Payload("", new object[] { hash }, row.GetInt64(0), 0, chunk: true)), hash);
                    names.Add(C3MatchWorldCodec.TerrainEntry);
                }
                long expected = 0;
                long previousTick = -1;
                db.Scan("SELECT seq,first_tick,raw_size,length(data) FROM replay_feed ORDER BY seq", row =>
                {
                    long seq = row.GetInt64(0);
                    long tick = row.GetInt64(1);
                    if (seq != expected++ || tick < 0 || tick < previousTick || tick > C3MatchMeta.MaximumGameSeconds * ushort.MaxValue) throw new InvalidDataException("Invalid replay feed sequence or first_tick.");
                    previousTick = tick;
                    if (seq == 0) Meta.replayStart = tick;
                    Add(C3ReplayFeed.BatchEntry((ulong)tick, checked((int)seq)), new Payload("SELECT data FROM replay_feed WHERE seq=@p1", new object[] { seq }, row.GetInt64(2), row.GetInt64(3)));
                });
                db.Scan("SELECT tick,resume_seq,raw_size,length(data) FROM replay_checkpoints ORDER BY tick", row =>
                {
                    long tick = row.GetInt64(0);
                    long resume = row.GetInt64(1);
                    if (tick < 0 || resume < 0 || resume >= expected) throw new InvalidDataException("A replay checkpoint has no resume_seq batch.");
                    string name = C3ReplayFeed.CheckpointEntry((ulong)tick);
                    Add(name, new Payload("SELECT data FROM replay_checkpoints WHERE tick=@p1", new object[] { tick }, row.GetInt64(2), row.GetInt64(3)));
                    Checkpoints.Add(((ulong)tick, name, checked((int)resume)));
                });
                long snapshotTick = -1;
                int snapshotParts = 0;
                db.Scan("SELECT tick,name,raw_size,length(data) FROM snapshot_parts WHERE tick NOT BETWEEN @p1 AND @p2 ORDER BY tick,name", row =>
                {
                    long tick = row.GetInt64(0);
                    string part = row.GetString(1);
                    if (tick < 0) throw new InvalidDataException("Negative snapshot tick.");
                    if (tick != snapshotTick)
                    {
                        snapshotTick = tick;
                        snapshotParts = 0;
                    }
                    if (++snapshotParts > C3MatchDatabase.MaximumRows)
                        throw new InvalidDataException("The world snapshot has too many parts.");
                    if (part == C3MatchContainer.TerrainPart) terrainTicks.Add((ulong)tick);
                    ValidatePayload(C3WorldSnapshot.Prefix((ulong)tick) + C3MatchContainer.CodecName(part), row.GetInt64(2), row.GetInt64(3));
                }, C3MatchExportPins.FirstArchiveTick, C3MatchExportPins.LastArchiveTick);
                db.Query("SELECT tick,game_seconds,saved_at,kind,feed_seq,rules FROM snapshots WHERE tick NOT BETWEEN @p1 AND @p2 ORDER BY tick", row =>
                {
                    long tick = row.GetInt64(0);
                    if (tick < 0) throw new InvalidDataException("Negative snapshot tick.");
                    snapshots.Add(new C3MatchSnapshotRow((ulong)tick, row.GetDouble(1), row.GetString(2), row.GetString(3),
                        row.GetInt64(4), C3MatchContainer.ReadRules(row.GetString(5))));
                }, C3MatchExportPins.FirstArchiveTick, C3MatchExportPins.LastArchiveTick);
                var named = new HashSet<ulong>();
                db.Query("SELECT name,tick FROM checkpoints", row =>
                {
                    ulong tick = (ulong)row.GetInt64(1);
                    named.Add(tick);
                    if (row.GetString(0) == C3MatchCheckpoint.Auto) AutoCheckpoint = tick;
                    else SaveCheckpoint = tick;
                });
                // The latest is the checkpoint saved last. Without
                // checkpoints, the last snapshot.
                C3MatchSnapshotRow? latest = null;
                foreach (C3MatchSnapshotRow snapshot in snapshots)
                    if (named.Contains(snapshot.Tick) && (latest == null || string.CompareOrdinal(snapshot.SavedAt, latest.SavedAt) >= 0))
                        latest = snapshot;
                LatestSnapshot = latest?.Tick ?? snapshots.LastOrDefault(snapshot => snapshot.Kind != C3SnapshotKind.Map)?.Tick;
                if (Contains(C3ReplayFeed.LayoutsEntry))
                    Meta.replayVersion = C3WireLayoutTable.Version(Read(C3ReplayFeed.LayoutsEntry));
                if (Contains(C3ReplayRecorderPart.Entry)) recorderPart = Read(C3ReplayRecorderPart.Entry);
                db.ReleaseClosedRead();
            }
            catch { db.Dispose(); throw; }
        }

        public C3MatchMeta Meta { get; }
        // The numbering every stored number of the file is in.
        internal C3SidTable Sids { get; }
        internal string Path { get; }
        internal IReadOnlyList<C3MatchImage> Images => images;
        internal ulong? LatestSnapshot { get; }
        // Every world snapshot, by tick, and the ones the file's own
        // checkpoints name.
        internal IReadOnlyList<C3MatchSnapshotRow> Snapshots => snapshots;
        // Every snapshot tick carrying a terrain record, in tick order.
        internal IReadOnlyList<ulong> TerrainTicks => terrainTicks;
        // Whether tick holds world snapshot parts beyond any terrain record.
        internal bool HasWorldSnapshotParts(ulong tick) =>
            db.ScalarLong("SELECT EXISTS (SELECT 1 FROM snapshot_parts WHERE tick=@p1 AND name!=@p2)",
                checked((long)tick), C3MatchContainer.TerrainPart) != 0;
        internal ulong? AutoCheckpoint { get; private set; }
        internal ulong? SaveCheckpoint { get; private set; }
        internal ulong? LatestMinimap { get; private set; }
        internal uint MinimapPlayer { get; private set; }
        public bool Unfinished => !Meta.finished;
        internal bool HasReplayPayloads => names.Any(name => name.StartsWith("replay/", StringComparison.Ordinal));
        public IEnumerable<string> Names
        {
            get
            {
                var all = new List<string>(names);
                db.Scan("SELECT tick,name FROM snapshot_parts WHERE tick NOT BETWEEN @p1 AND @p2 ORDER BY tick,name", row =>
                    all.Add(C3WorldSnapshot.Prefix((ulong)row.GetInt64(0)) + C3MatchContainer.CodecName(row.GetString(1))),
                    C3MatchExportPins.FirstArchiveTick, C3MatchExportPins.LastArchiveTick);
                return all;
            }
        }
        // verify: false for a copy of a file this process just read.
        // migrations: a test's ladder (C3MatchDatabase).
        // buildKind: a test's, for C3Build.Kind (C3MatchDatabase).
        public static C3MatchContainerReader Open(string path, bool verify = true,
            IReadOnlyList<string>? migrations = null, C3BuildKind? buildKind = null) => new(path, verify, migrations, buildKind);
        public bool Contains(string name) => Payloads(name).ContainsKey(name);

        public long Size(string name) => Payloads(name)[name].RawSize;
        public long CompressedSize(string name) => Payloads(name)[name].CompressedSize;
        public static long MaximumEntryBytes(string name) => name.EndsWith(".png", StringComparison.Ordinal) ? 64L << 20 : 256L << 20;

        private void Add(string name, Payload payload)
        {
            ValidatePayload(name, payload.RawSize, payload.CompressedSize);
            if (names.Count == MaximumPayloads) throw new InvalidDataException("The match has too many indexed payloads.");
            if (!payloads.TryAdd(name, payload)) throw new InvalidDataException("Duplicate match payload.");
            names.Add(name);
        }

        private static void ValidatePayload(string name, long rawSize, long compressedSize)
        {
            if (name.Length > 1024) throw new InvalidDataException("The match payload name is too long.");
            if (rawSize < 0 || rawSize > MaximumEntryBytes(name) ||
                compressedSize < 0 || compressedSize > C3MatchDatabase.MaximumBlobBytes)
            {
                throw new InvalidDataException("The match payload declares an oversized raw_size or compressed size.");
            }
        }

        private Dictionary<string, Payload> Payloads(string name) => C3WorldSnapshot.IsSnapshotEntry(name)
            ? SnapshotPayloads(C3WorldSnapshot.TickOf(name)) : payloads;

        // Retaining every autosave must not retain an index of every column
        // in memory. Validate the history on open, but index one snapshot.
        private Dictionary<string, Payload> SnapshotPayloads(ulong tick)
        {
            lock (snapshotGate)
            {
                if (indexedSnapshot == tick) return snapshotPayloads;
                var entries = new Dictionary<string, Payload>(StringComparer.Ordinal);
                string prefix = C3WorldSnapshot.Prefix(tick);
                db.Query("SELECT name,raw_size,length(data) FROM snapshot_parts WHERE tick=@p1 ORDER BY name", row =>
                {
                    string part = row.GetString(0);
                    entries.Add(prefix + C3MatchContainer.CodecName(part), new Payload(
                        "SELECT data FROM snapshot_parts WHERE tick=@p1 AND name=@p2", new object[] { checked((long)tick), part },
                        row.GetInt64(1), row.GetInt64(2)));
                }, checked((long)tick));
                snapshotPayloads = entries;
                indexedSnapshot = tick;
                return entries;
            }
        }

        // The terrain, starts and Starting sets pinned with the snapshot at a
        // tick (C3SnapshotMap), or null: a snapshot without them.
        internal C3SnapshotMap? SnapshotMap(ulong tick)
        {
            byte[]? starts = SnapshotPart(tick, C3MatchContainer.StartsPart);
            if (starts == null || Terrain(tick) is not { } terrain) return null;
            return C3SnapshotMap.Decode(terrain, starts);
        }

        // A terrain the file keeps (C3TerrainChunks): the world's, or the
        // one pinned with the snapshot at a tick; null when there is none.
        internal WorldTerrainBlueprint? Terrain(ulong? snapshot) =>
            TerrainRecord(snapshot) is { } record ? C3TerrainChunks.Decode(record, Chunks()) : null;

        private byte[]? TerrainRecord(ulong? snapshot)
        {
            if (snapshot is { } tick) return SnapshotPart(tick, C3MatchContainer.TerrainPart);
            byte[]? record = null;
            db.Query("SELECT raw_size,data FROM parts WHERE name=@p1", row =>
                record = Inflated(row.GetInt64(0), row.GetFieldValue<byte[]>(1)), C3MatchWorldCodec.TerrainEntry);
            return record;
        }

        private byte[]? SnapshotPart(ulong tick, string name)
        {
            byte[]? bytes = null;
            db.Query("SELECT raw_size,data FROM snapshot_parts WHERE tick=@p1 AND name=@p2", row =>
                bytes = Inflated(row.GetInt64(0), row.GetFieldValue<byte[]>(1)), checked((long)tick), name);
            return bytes;
        }

        // Chunks by hash, each pack inflated once.
        private Func<byte[], byte[]> Chunks()
        {
            var packs = new Dictionary<long, byte[]>();
            return hash =>
            {
                long pack = 0, at = -1, length = -1;
                db.Query("SELECT pack,at,length FROM terrain_chunks WHERE hash=@p1", row =>
                {
                    pack = row.GetInt64(0);
                    at = row.GetInt64(1);
                    length = row.GetInt64(2);
                }, hash);
                if (length < 0) throw new InvalidDataException("A terrain names a chunk the file lacks.");
                if (!packs.TryGetValue(pack, out byte[]? bytes))
                {
                    db.Query("SELECT raw_size,data FROM terrain_packs WHERE id=@p1", row =>
                        bytes = Inflated(row.GetInt64(0), row.GetFieldValue<byte[]>(1)), pack);
                    bytes = packs[pack] = bytes ?? throw new InvalidDataException("A terrain chunk names a pack the file lacks.");
                }
                if (at < 0 || length > C3TerrainChunks.MaximumChunkBytes || at + length > bytes.Length)
                    throw new InvalidDataException("A terrain chunk lies outside its pack.");
                return bytes.AsSpan((int)at, (int)length).ToArray();
            };
        }

        // The terrain chunks the file holds, and their packs' compressed bytes.
        internal (long Count, long Bytes) TerrainChunks() =>
            (db.ScalarLong("SELECT count(*) FROM terrain_chunks"),
                db.ScalarLong("SELECT coalesce(sum(length(data)),0) FROM terrain_packs"));

        private byte[] Inflated(long raw, byte[] compressed)
        {
            if (compressed.LongLength > C3MatchDatabase.MaximumBlobBytes || raw > C3MatchContainerReader.MaximumEntryBytes(""))
                throw new InvalidDataException("A terrain or its starts are too large.");
            if (!decompressors.TryTake(out var decompressor)) decompressor = C3MatchContainer.NewDecompressor();
            try { return C3MatchContainer.Inflate(decompressor, compressed, raw); }
            finally { decompressors.Add(decompressor); }
        }

        // The slots' bot states saved with the snapshot at a tick, one a slot.
        internal IReadOnlyList<C3BotStateRow> BotStates(ulong tick)
        {
            var states = new List<C3BotStateRow>();
            db.Query("SELECT name,raw_size,data FROM snapshot_parts WHERE tick=@p1 AND substr(name,1,@p2)=@p3", row =>
            {
                string name = row.GetString(0)[C3MatchContainer.BotPart.Length..];
                int slash = name.IndexOf('/');
                if (row.GetInt64(1) > C3Bot.C3LuaBot.MaximumStateBytes || slash < 1 || name.Length - slash - 1 > C3BotType.MaximumIdBytes ||
                    !uint.TryParse(name[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out uint slot) ||
                    slot is < 1 or > C3ControlSet.MaximumSlot)
                    throw new InvalidDataException("A bot state is malformed.");
                states.Add(new C3BotStateRow(slot, name[(slash + 1)..], Inflated(row.GetInt64(1), row.GetFieldValue<byte[]>(2))));
            }, checked((long)tick), C3MatchContainer.BotPart.Length, C3MatchContainer.BotPart);
            states.Sort((left, right) => left.Slot.CompareTo(right.Slot));
            return states;
        }

        internal void ValidateDecodeBudget(IEnumerable<string> entries, long additionalBytes = 0)
        {
            long bytes = additionalBytes;
            if (bytes > 512L << 20) throw new InvalidDataException("The match decode exceeds its aggregate budget.");
            foreach (string name in entries)
            {
                bytes += Size(name);
                if (bytes > 512L << 20) throw new InvalidDataException("The match decode exceeds its aggregate budget.");
            }
        }

        // Each player's statistics written at a tick, in the file's wire layouts.
        internal Dictionary<uint, byte[]> ReadStatistics(ulong tick)
        {
            var read = new Dictionary<uint, byte[]>();
            if (!decompressors.TryTake(out var decompressor)) decompressor = C3MatchContainer.NewDecompressor();
            try
            {
                db.Query("SELECT slot,raw_size,data FROM statistics WHERE tick=@p1", row =>
                {
                    if (read.Count == 32) throw new InvalidDataException("The match statistics are oversized.");
                    read[checked((uint)row.GetInt64(0))] =
                        C3MatchContainer.Inflate(decompressor, row.GetFieldValue<byte[]>(2), row.GetInt64(1));
                }, checked((long)tick));
            }
            finally { decompressors.Add(decompressor); }
            return read;
        }

        internal List<byte[]> ReadBatches(IReadOnlyList<string> names)
        {
            long[] sequences = names.Select(name => (long)C3ReplayFeed.BatchSequence(name)).ToArray();
            List<byte[]> batches = Decompressing(decompressor => valuePacks.ReadMany(db, decompressor, sequences));
            for (int index = 0; index < batches.Count; index++) CheckBatch(names[index], batches[index], payloads[names[index]].RawSize);
            return batches;
        }

        // Each named payload, as Read gives it, the terrain packs inflated
        // once for all of them rather than once a chunk.
        internal IEnumerable<(string Name, byte[] Bytes)> ReadEach(IEnumerable<string> names)
        {
            Func<byte[], byte[]> chunks = Chunks();
            foreach (string name in names)
                yield return (name, Payloads(name).TryGetValue(name, out Payload payload) && payload.Chunk
                    ? chunks((byte[])payload.Parameters[0])
                    : Read(name));
        }

        public byte[] Read(string name)
        {
            if (name == C3ReplayRecorderPart.Entry && recorderPart != null) return recorderPart;
            if (!Payloads(name).TryGetValue(name, out Payload payload)) throw new InvalidDataException("The match has no " + name);
            if (payload.Chunk) return Chunks()((byte[])payload.Parameters[0]);
            if (C3MatchMinimap.TryEntry(name, out ulong minimapTick, out string layer))
                return Decompressing(decompressor => C3MinimapDeltas.Read(db, decompressor, checked((long)minimapTick), layer));
            if (C3ReplayFeed.TryCheckpointTick(name, out ulong checkpointTick))
                return Decompressing(decompressor => valuePacks.ReadCheckpoint(db, decompressor, checked((long)checkpointTick)));
            if (C3ReplayFeed.IsBatchEntry(name))
            {
                byte[] batch = Decompressing(decompressor => valuePacks.Read(db, decompressor, C3ReplayFeed.BatchSequence(name))) ??
                    throw new InvalidDataException("The replay batch disappeared during reading.");
                CheckBatch(name, batch, payload.RawSize);
                return batch;
            }
            byte[]? compressed = null;
            db.Query(payload.Sql, row =>
            {
                if (row.GetBytes(0, 0, null, 0, 0) != payload.CompressedSize) throw new InvalidDataException("The match payload changed during reading.");
                compressed = row.GetFieldValue<byte[]>(0);
            }, payload.Parameters);
            if (compressed == null || compressed.LongLength != payload.CompressedSize) throw new InvalidDataException("The match payload changed during reading.");
            return Decompressing(decompressor => C3MatchContainer.Inflate(decompressor, compressed, payload.RawSize));
        }

        private T Decompressing<T>(Func<Decompressor, T> read)
        {
            if (!decompressors.TryTake(out var decompressor)) decompressor = C3MatchContainer.NewDecompressor();
            try { return read(decompressor); }
            finally { decompressors.Add(decompressor); }
        }

        private static void CheckBatch(string name, byte[] batch, long rawSize)
        {
            var records = new C3ReplayFeedCursor(batch);
            if (!C3ReplayFeed.TryBatchTick(name, out ulong first) || records.Tick != first)
                throw new InvalidDataException("The replay feed base tick disagrees with first_tick.");
            if (batch.LongLength != rawSize) throw new InvalidDataException("The replay batch metadata changed during reading.");
            while (records.MoveNext()) { }
        }

        public void Dispose()
        {
            valuePacks.Clear();
            while (decompressors.TryTake(out var decompressor)) decompressor.Dispose();
            db.Dispose();
        }
    }
}
