// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using C3Gameplay;
using C3Rendering;
using C3Replication;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3World
{
    // The editor's replay: a match file of the map's
    // Plays, one line of the world's ticks through every server the editor
    // swaps in.
    internal static class C3EditorReplay
    {
        // The metadata's kind of an editor replay (C3MatchMeta.kind).
        internal const string Kind = "editor";
    }

    // A whole terrain, which takes in another and tells the region they
    // differed in: an editor replay's as its playback shows it.
    internal sealed class C3ReplayTerrain
    {
        private readonly int width, height, navigationWidth, navigationHeight;
        private readonly float[] heights;
        private readonly WorldTerrainCell[] cells;
        private readonly int[] tags;
        private WorldWaterField[] water;
        // What changed since Changes last took it, to write as one region.
        private int2 vertexLow, vertexHigh, cellLow, cellHigh;
        private readonly SortedSet<int> retagged = new();
        private bool waterChanged;

        private C3ReplayTerrain(int width, int height, int navigationWidth, int navigationHeight, float[] heights,
            WorldTerrainCell[] cells, int[] tags, WorldWaterField[] water)
        {
            this.width = width;
            this.height = height;
            this.navigationWidth = navigationWidth;
            this.navigationHeight = navigationHeight;
            this.heights = heights;
            this.cells = cells;
            this.tags = tags;
            this.water = water;
            Forget();
        }

        internal static C3ReplayTerrain From(WorldTerrainBlueprint terrain)
        {
            var heights = new float[(terrain.Width + 1) * (terrain.Height + 1)];
            for (int x = 0; x <= terrain.Width; x++)
                for (int y = 0; y <= terrain.Height; y++)
                    heights[x * (terrain.Height + 1) + y] = terrain.GetHeight(x, y);
            var cells = new WorldTerrainCell[terrain.Width * terrain.Height];
            for (int x = 0; x < terrain.Width; x++)
                for (int y = 0; y < terrain.Height; y++)
                    cells[x * terrain.Height + y] = terrain.GetCell(x, y);
            var tags = new int[terrain.NavigationWidth * terrain.NavigationHeight];
            for (int row = 0; row < terrain.NavigationHeight; row++)
                for (int column = 0; column < terrain.NavigationWidth; column++)
                    tags[row * terrain.NavigationWidth + column] = terrain.GetNavigationTag(column, row);
            return new C3ReplayTerrain(terrain.Width, terrain.Height, terrain.NavigationWidth, terrain.NavigationHeight,
                heights, cells, tags, terrain.WaterFields.ToArray());
        }

        private void Height(int2 vertex, float value)
        {
            int index = vertex.x * (height + 1) + vertex.y;
            if (heights[index] == value) return;
            heights[index] = value;
            vertexLow = math.min(vertexLow, vertex);
            vertexHigh = math.max(vertexHigh, vertex);
        }

        private void Cell(int2 cell, WorldTerrainCell value)
        {
            int index = cell.x * height + cell.y;
            if (Same(cells[index], value)) return;
            cells[index] = value;
            cellLow = math.min(cellLow, cell);
            cellHigh = math.max(cellHigh, cell);
        }

        private void Tag(int cell, int tag)
        {
            if (tags[cell] == tag) return;
            tags[cell] = tag;
            retagged.Add(cell);
        }

        private void Water(WorldWaterField[] fields)
        {
            if (fields.SequenceEqual(water)) return;
            water = fields;
            waterChanged = true;
        }

        // Takes target in; whether it differed, the region of which Changes
        // then gives.
        internal bool Take(WorldTerrainBlueprint target)
        {
            if (target.Width != width || target.Height != height || target.NavigationWidth != navigationWidth ||
                target.NavigationHeight != navigationHeight)
                throw new InvalidOperationException("The terrain is not this map's size.");
            Forget();
            for (int x = 0; x <= width; x++)
                for (int y = 0; y <= height; y++)
                    Height(new int2(x, y), target.GetHeight(x, y));
            for (int x = 0; x < width; x++)
                for (int y = 0; y < height; y++)
                    Cell(new int2(x, y), target.GetCell(x, y));
            for (int row = 0; row < navigationHeight; row++)
                for (int column = 0; column < navigationWidth; column++)
                    Tag(row * navigationWidth + column, target.GetNavigationTag(column, row));
            Water(target.WaterFields.ToArray());
            return Changed;
        }

        private bool Changed => math.all(vertexLow <= vertexHigh) || math.all(cellLow <= cellHigh) || retagged.Count != 0 ||
            waterChanged;

        // What the last Take changed, as one region; null when nothing did.
        internal C3TerrainPatch? Changes()
        {
            if (!Changed) return null;
            bool vertices = math.all(vertexLow <= vertexHigh), painted = math.all(cellLow <= cellHigh);
            int2 size = vertices ? vertexHigh - vertexLow + 1 : int2.zero;
            var regionHeights = new float[size.x * size.y];
            for (int x = 0; x < size.x; x++)
                for (int y = 0; y < size.y; y++)
                    regionHeights[x * size.y + y] = heights[(vertexLow.x + x) * (height + 1) + vertexLow.y + y];
            int2 paintedSize = painted ? cellHigh - cellLow + 1 : int2.zero;
            var materials = new WorldTerrainCell[paintedSize.x * paintedSize.y];
            for (int x = 0; x < paintedSize.x; x++)
                for (int y = 0; y < paintedSize.y; y++)
                    materials[x * paintedSize.y + y] = cells[(cellLow.x + x) * height + cellLow.y + y];
            int[] changedCells = retagged.ToArray();
            int[] changedTags = Array.ConvertAll(changedCells, cell => tags[cell]);
            var patch = new C3TerrainPatch(0, vertices ? vertexLow : int2.zero, size, regionHeights, changedCells, changedTags,
                painted ? cellLow : int2.zero, paintedSize, materials, waterChanged ? water : null);
            Forget();
            return patch;
        }

        // The whole terrain as one patch, to set under replicas that stand on
        // it already.
        internal C3TerrainPatch Whole()
        {
            int2 vertices = new(width + 1, height + 1);
            var cellIndices = new int[tags.Length];
            for (int index = 0; index < cellIndices.Length; index++) cellIndices[index] = index;
            return new C3TerrainPatch(0, int2.zero, vertices, (float[])heights.Clone(), cellIndices, (int[])tags.Clone(),
                int2.zero, new int2(width, height), (WorldTerrainCell[])cells.Clone(), water, shiftsGround: false);
        }

        private void Forget()
        {
            vertexLow = cellLow = int.MaxValue;
            vertexHigh = cellHigh = int.MinValue;
            retagged.Clear();
            waterChanged = false;
        }

        private static bool Same(WorldTerrainCell a, WorldTerrainCell b) =>
            a.Material0 == b.Material0 && a.Material1 == b.Material1 && a.Material2 == b.Material2 &&
            a.Material3 == b.Material3 && a.StoredVariant == b.StoredVariant;
    }

    // Records the editor's replay into a match file of its own: the game's
    // replay of the map, its Plays one after another, never what Edit does.
    // It follows whichever server the editor runs (the editor binds it to
    // each one it swaps in) and joins it as a recorder peer, as a match's
    // recorder does (C3ReplayRecorder), only while Play runs. The feed is
    // one line of the world's ticks with no pause in it: a Play from an
    // earlier moment cuts the replay back to it. What Edit changed shows at
    // once where the next Play begins: the server's whole snapshot to the
    // new peer, after a map snapshot of the terrain. Paused
    // (while the editor watches it), it records nothing. A save of Play
    // goes in as a match's does (Save); autosaves, replay checkpoints and
    // the players' views are the match recordings', and playback rebuilds
    // its own checkpoints.
    internal sealed class C3EditorReplayRecorder : IC3PacketRecorder, IDisposable
    {
        private const int BatchSeconds = 10;
        // How many batch bytes may wait for the worker before the replay
        // stops recording, as a match's ends its replay there
        // (C3ReplayRecording.MaximumQueuedBytes).
        internal long MaximumQueuedBytes { get; set; } = 512L << 20;
        private long queuedBytes;
        private bool reported;
        // The replay ended behind the editor: it records nothing more, and
        // what was queued before is still written.
        private bool capped;

        private readonly ushort ticksPerSecond;
        private readonly C3MatchMeta meta;
        private readonly BlockingCollection<(Action<C3MatchContainerWriter> Write, Action<bool>? After)> work = new();
        private Thread worker;
        private volatile Exception? failure;

        private C3ServerSession? session;
        private C3NetworkTransportSystem? transport;
        private EntityQuery clock;
        private bool clocked;
        // The recorder's peer while a Play runs; 0 in Edit.
        private int peerId;
        // The tick the running Play began on, and whether the whole snapshot
        // the server sends its peer is still coming: the server spreads it
        // over ticks, and the replay keeps it on the one, so a seek there
        // has it all.
        private ulong playStart;
        private bool joining;
        // A joining Play's records and the terrain it began on, which go in
        // only once its snapshot is whole: a Play that ends before leaves
        // nothing half begun.
        private readonly List<(C3ReplayRecordKind Kind, byte[] Payload)> join = new();
        private WorldTerrainBlueprint? joinTerrain;
        private C3MatchRules joinRules;

        // The last tick a record or map snapshot took; a Play's records take
        // its world's tick.
        private ulong lastTick;
        // The ticks the replay can be cut back to (CutBack).
        private readonly SortedSet<ulong> cuts = new();
        // A reopened map can keep history ahead of its main snapshot. A
        // Play passing those moments must leave a boundary for each cut.
        private readonly SortedSet<ulong> historyTicks;
        private bool recorded;
        // Whether the match file this continued already had a complete
        // snapshot in its retained feed; false when opened at a start autosave
        // written before the first EntitySnapshotEnd.
        private bool hasInitialFeed;

        // Hosts whose save the worker wrote, and its answer, to send from
        // the main thread.
        private readonly ConcurrentQueue<(int Requester, C3RecordingFlushed Answer)> saved = new();

        private byte[] bytes = new byte[256 * 1024];
        private int length;
        private bool open;
        private ulong baseTick;
        private ulong batchLast;
        private int batchSequence;

        // world: the editor's map as the replay found it, on the terrain as
        // edited (C3ReplayRecording.AttachEdited).
        internal C3EditorReplayRecorder(string path, C3MatchWorld world, C3ServerSession server, IEnumerable<ulong> historyTicks)
            : this(path, server, Meta(world, server), historyTicks)
        {
            C3MatchMeta initial = meta.Clone();
            byte[] bootstrap = C3ReplicaBootstrap.WithoutTerrain(
                server.World.GetExistingSystemManaged<C3ServerContentStreamingSystem>().Bootstrap);
            C3SidTable sids = C3WorldCatalogAccess.Get(server.World.EntityManager).Match.Table();
            worker = Start(() => new C3MatchContainerWriter(Path, initial, recording: true));
            Enqueue(writer =>
            {
                foreach ((string entry, byte[] part) in C3MatchWorldCodec.Encode(world)) writer.Append(entry, part);
                writer.WriteSids(sids);
                writer.Append(C3ReplayFeed.BootstrapEntry, bootstrap);
            });
        }

        private C3EditorReplayRecorder(string path, C3ServerSession server, C3MatchMeta meta, IEnumerable<ulong> historyTicks)
        {
            Path = path;
            this.historyTicks = new SortedSet<ulong>(historyTicks);
            ticksPerSecond = server.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond;
            this.meta = meta;
            worker = null!;
            Recorder = new C3ReplayRecorderPart(keepWorking: bytes => Enqueue(writer => writer.Append(C3ReplayRecorderPart.Entry, bytes)));
        }

        // A match file's working copy (C3MatchFiles.EditorCopy), cut back
        // to the checkpoint the editor opened the map at, which goes on from
        // there: what the match recorded plays first, and the line is never
        // cut back past it. The working copy's world catalog, sids and
        // bootstrap take the editor's extended content IDs (C3ObjectPalette)
        // so newly placed scenery decodes on Save -> Continue and Watch.
        internal static C3EditorReplayRecorder Continue(string path, ulong from, C3ServerSession server,
            string? source = null, Func<bool>? sourceUnedited = null)
        {
            C3MatchMeta meta;
            byte[]? recorder;
            bool hasFeed;
            using (C3MatchContainerReader copy = C3MatchContainerReader.Open(path))
            {
                meta = copy.Meta.Clone();
                recorder = copy.Contains(C3ReplayRecorderPart.Entry) ? copy.Read(C3ReplayRecorderPart.Entry) : null;
                hasFeed = HasCompleteSnapshot(copy);
            }
            NamedIdCatalog catalog = server.Bootstrap.Catalog;
            IReadOnlyList<WorldParticipant> participants = server.Bootstrap.Blueprint.Participants;
            C3MatchCatalog matchCatalog = C3WorldCatalogAccess.Get(server.World.EntityManager).Match;
            var continued = new C3EditorReplayRecorder(path, server, meta, Array.Empty<ulong>())
            {
                From = from, Continued = true, hasInitialFeed = hasFeed, lastTick = from, recorded = hasFeed
            };
            continued.worker = continued.Start(() => OpenContinued(path, matchCatalog, catalog, participants, clearFeed: !hasFeed));
            continued.Recorder.Data = recorder;
            if (source != null)
                continued.Recorder.BindFile(source, meta, recorder, () => !continued.HasPlayed && sourceUnedited?.Invoke() == true);
            return continued;
        }

        private static bool HasCompleteSnapshot(C3MatchContainerReader archive)
        {
            if (!archive.Meta.Has(C3ReplayFeed.Section)) return false;
            if (archive.Checkpoints.Count > 0) return true;
            var batches = new List<string>();
            foreach (string name in archive.Names)
                if (C3ReplayFeed.IsBatchEntry(name)) batches.Add(name);
            batches.Sort((left, right) => C3ReplayFeed.BatchSequence(left).CompareTo(C3ReplayFeed.BatchSequence(right)));
            foreach (string name in batches)
            {
                C3ReplayFeedCursor records = new(archive.Read(name));
                while (records.MoveNext())
                    if (records.Kind == C3ReplayRecordKind.EntitySnapshotEnd) return true;
            }
            return false;
        }

        private static C3MatchContainerWriter OpenContinued(string path, C3MatchCatalog matchCatalog,
            NamedIdCatalog catalog, IReadOnlyList<WorldParticipant> participants, bool clearFeed)
        {
            C3MatchWorld? world = null;
            byte[]? bootstrap = null;
            using (C3MatchContainerReader copy = C3MatchContainerReader.Open(path, verify: false))
            {
                if (copy.Contains(C3MatchWorldCodec.ManifestEntry))
                {
                    C3MatchWorld existing = C3MatchWorldCodec.DecodeAsync(copy).GetAwaiter().GetResult();
                    if (existing.Catalog.ContentCount != catalog.ContentCount ||
                        existing.Catalog.DefinitionCount != catalog.DefinitionCount ||
                        existing.Blueprint.Participants.Count != participants.Count)
                        world = existing.WithEditorCatalog(catalog, participants);
                }
                if (copy.Contains(C3ReplayFeed.BootstrapEntry))
                    try
                    {
                        bootstrap = C3ReplicaBootstrap.WithEditorCatalog(copy.Read(C3ReplayFeed.BootstrapEntry),
                            matchCatalog, catalog, participants);
                    }
                    catch (C3WireFormatException)
                    {
                        // Synthetic test bootstraps with placeholder bytes stay as written.
                    }
            }
            var writer = new C3MatchContainerWriter(path, resume: true);
            try
            {
                writer.Transaction(continued =>
                {
                    if (clearFeed) continued.ClearReplay();
                    continued.WriteSids(matchCatalog.Table());
                    if (world != null)
                    {
                        continued.Database.Execute("DELETE FROM parts WHERE name LIKE 'world/%' AND name!=@p1",
                            C3MatchWorldCodec.TerrainEntry);
                        foreach ((string entry, byte[] part) in C3MatchWorldCodec.Encode(world))
                            if (entry != C3MatchWorldCodec.TerrainEntry && !C3MatchWorldCodec.TryChunk(entry, out _))
                                continued.Append(entry, part);
                    }
                    if (bootstrap != null) continued.Append(C3ReplayFeed.BootstrapEntry, bootstrap);
                });
                return writer;
            }
            catch
            {
                writer.Abandon();
                throw;
            }
        }

        private Thread Start(Func<C3MatchContainerWriter> open)
        {
            var thread = new Thread(() => Write(open)) { IsBackground = true, Name = "C3 Editor Replay Recorder" };
            thread.Start();
            return thread;
        }

        internal string Path { get; }
        internal C3ReplayRecorderPart Recorder { get; }
        private bool HasPlayed { get; set; }

        // The tick the replay went on from: a match file's checkpoint the
        // map opened at, else 0.
        internal ulong From { get; private set; }

        // It goes on in a match file's copy, whose checkpoints are the match's.
        internal bool Continued { get; private set; }

        // The replay follows the editor's server: not paused.
        internal bool Recording => session != null;

        // A recording that could not write, with why; it records nothing more.
        internal Exception? Failure => failure;

        // Whether no complete Play or retained match feed is in it yet.
        internal bool Empty => !recorded;

        // A Play began and its snapshot is not whole yet.
        internal bool Joining => joining;

        // The replay's last tick so far.
        internal ulong Tick => lastTick;

        // Follows the editor's server again, after a Pause.
        internal void Resume(C3ServerSession server)
        {
            if (session != null) throw new InvalidOperationException("The editor's replay is already recording.");
            Bind(server);
        }

        // Keeps what it recorded, all of it written, and records nothing
        // until Resume.
        internal void Pause()
        {
            if (session == null) return;
            Unbind();
            Flush();
        }

        // The editor swaps its server (C3EditorPlayController): the replay
        // follows the next one.
        internal void Unbind()
        {
            if (session == null) return;
            if (transport != null)
            {
                transport.Polled -= Poll;
                transport.Unhandle(C3Packets.FlushRecording, OnFlushRecording);
            }
            // A server already gone (the editor closed with its match) took
            // its peers and queries with it.
            if (session.State != WorldSessionState.Disposed && session.World is { IsCreated: true })
            {
                EndPlay();
                if (clocked) clock.Dispose();
            }
            clocked = false;
            peerId = 0;
            joining = false;
            join.Clear();
            joinTerrain = null;
            statisticsChunks.Clear();
            session = null;
            transport = null;
        }

        internal void Bind(C3ServerSession server)
        {
            if (session != null) throw new InvalidOperationException("The editor's replay is bound to a server.");
            if (failure != null || capped) return;
            try
            {
                session = server;
                transport = server.World.GetExistingSystemManaged<C3NetworkTransportSystem>();
                clock = server.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
                clocked = true;
                transport.Polled += Poll;
                transport.Handle(C3Packets.FlushRecording, OnFlushRecording);
                if (!server.IsEditorMode) StartPlay();
            }
            catch
            {
                // Half bound, it records nothing until the next Bind.
                Unbind();
                throw;
            }
        }

        // A Play goes on from its world's tick: the replay is one line of
        // the world's ticks with no pause in it. A Play from an earlier
        // moment (after Stop, or an older history entry) cuts the replay
        // back to it first, as continuing an older checkpoint cuts a match
        // file (C3MatchContainer.CutAfter). The recorder joins as a new peer,
        // which the server sends a whole snapshot, after the terrain as Edit
        // left it: what Edit changed shows at once.
        private void StartPlay()
        {
            HasPlayed = true;
            ulong next = ServerTick;
            if (recorded && next < lastTick) CutBack(next);
            playStart = next;
            joining = true;
            join.Clear();
            joinTerrain = C3MapFiles.Edited(session!.World.EntityManager, session.Bootstrap.Blueprint.Terrain);
            joinRules = C3Rules.Live(session.World.EntityManager);
            peerId = transport!.ConnectRecorder(this);
            session.Players.AddObserver(peerId);
            // The world view as Edit left it, as a client joining now is sent.
            join.Add((C3ReplayRecordKind.WorldView,
                C3WorldEditCodec.View(session.Editing.Map.Sky, ServerTick, session.Editing.JoinerFog)));
        }

        // Keep the checkpoint's prefix and restore its terrain before the
        // new join can be interrupted. A later Play may have replaced the
        // map snapshot at this same tick.
        private void CutBack(ulong tick)
        {
            bool kept = cuts.GetViewBetween(0, tick) is { Count: > 0 };
            ulong at = kept ? cuts.GetViewBetween(0, tick).Max : 0;
            // A match file's copy goes back no further than its match: the
            // first Play from where the map opened replaces what followed it.
            if (hasInitialFeed && (!kept || at < From))
            {
                kept = true;
                at = From;
            }
            Flush();
            cuts.RemoveWhere(cut => cut > at || !kept);
            // A Play is left when the line keeps one's start and end; a
            // match file's copy with a retained feed holds its match.
            bool played = hasInitialFeed || cuts.Count >= 2;
            if (!played)
            {
                cuts.Clear();
                batchSequence = 0;
            }
            lastTick = at;
            WriteMap(tick, C3MapFiles.Edited(session!.World.EntityManager, session.Bootstrap.Blueprint.Terrain),
                C3Rules.Live(session.World.EntityManager), writer =>
            {
                if (played) writer.CutAfter(checked((long)at));
                else
                {
                    writer.ClearReplay();
                    C3MatchContainer.DropSnapshots(writer.Database, "kind=@p1", C3SnapshotKind.Map);
                }
            });
            recorded = played;
        }

        // The joining Play's snapshot is whole: it goes in on the Play's
        // first tick, after the terrain it began on, a moment the replay
        // can be cut back to.
        private void Joined()
        {
            joining = false;
            Flush();
            if (joinTerrain != null) WriteMap(playStart, joinTerrain, joinRules);
            joinTerrain = null;
            foreach ((C3ReplayRecordKind kind, byte[] payload) in join) Append(playStart, kind, payload);
            join.Clear();
        }

        private void EndPlay()
        {
            bool played = peerId != 0 && !joining;
            joining = false;
            join.Clear();
            joinTerrain = null;
            if (peerId == 0) return;
            // Where this Play ended, which a Pause goes on from or a history
            // entry may come back to.
            if (played)
            {
                HistoryThrough(ServerTick);
                Flush();
                WriteMap(Math.Max(lastTick, ServerTick),
                    C3MapFiles.Edited(session!.World.EntityManager, session.Bootstrap.Blueprint.Terrain),
                    C3Rules.Live(session.World.EntityManager));
            }
            session!.Players.RemoveObserver(peerId);
            transport!.DisconnectRecorder(peerId);
            peerId = 0;
        }

        private ulong ServerTick => clock.GetSingleton<C3SimulationClock>().Tick;

        private readonly C3StatisticsChunks statisticsChunks = new();

        public void Record(C3NetworkPacketKind kind, ReadOnlySpan<byte> payload)
        {
            if (peerId == 0 || C3ReplayRecords.Of(kind) is not { } record) return;
            if (record == C3ReplayRecordKind.StatisticsState && !statisticsChunks.Accept(payload, out payload)) return;
            // Of a world edit it keeps what that shows, as a match's recorder
            // does; the stocks come as resources.
            if (record == C3ReplayRecordKind.WorldView) payload = C3WorldEditCodec.View(payload);
            if (joining)
            {
                join.Add((record, payload.ToArray()));
                if (record == C3ReplayRecordKind.EntitySnapshotEnd) Joined();
                return;
            }
            Append(Math.Max(ServerTick, lastTick), record, payload);
        }

        // The terrain now goes in as a map snapshot at tick
        // (C3SnapshotKind.Map): where the replay may be cut back to, and its
        // terrain from then on. The file adds only the chunks it changed.
        private void WriteMap(ulong tick, WorldTerrainBlueprint now, C3MatchRules rules,
            Action<C3MatchContainerWriter>? before = null)
        {
            cuts.Add(tick);
            lastTick = Math.Max(lastTick, tick);
            recorded = true;
            C3MatchMeta at = MetaAt(lastTick);
            // The terrain copy waits with the batches: as much as its grids hold.
            long size = 4L * (now.Width + 1) * (now.Height + 1) + 5L * now.Width * now.Height +
                4L * now.NavigationWidth * now.NavigationHeight;
            Queue(size, writer =>
            {
                // A cut and the terrain replacing its map commit together;
                // every autosave stays so a match file's copy keeps its match's.
                before?.Invoke(writer);
                writer.Snapshot(Array.Empty<(string, byte[])>(), tick, at, C3SnapshotKind.Map, rules, keptAutos: 0, terrain: now);
            });
        }

        // The editor's Play saved as a game (C3MatchSave), as a match's
        // recorder saves it: what Play recorded so far and a world snapshot
        // of the save's kind, keyed at the replay's tick, which Save as
        // copies out of the working file. Edit has nothing to save as a game.
        private void OnFlushRecording(int requester, in C3FlushRecording message)
        {
            if (session == null || !session.Players.MaySaveMatch(requester)) return;
            Save(message.Kind, message.Name, answer => saved.Enqueue((requester, answer)));
        }

        internal void Save(C3SaveKind kind, string name, Action<C3RecordingFlushed> answered)
        {
            // The editor's working file lies outside the player's matches:
            // its saves are copies, and it never goes on in another file.
            if (session == null || peerId == 0 || joining || failure != null || capped || kind == C3SaveKind.SaveAs)
            {
                answered(new C3RecordingFlushed(null));
                return;
            }
            C3WorldSnapshot snapshot;
            var savedStatistics = new Dictionary<uint, byte[]>();
            var scores = new Dictionary<uint, int>();
            try
            {
                session.World.GetExistingSystemManaged<C3ServerPausedLoadingSystem>()?.SettleChanges();
                WorldTerrainBlueprint? edited = session.Editing.Map.TerrainModified
                    ? C3MapFiles.Edited(session.World.EntityManager, session.Bootstrap.Blueprint.Terrain)
                    : null;
                snapshot = C3WorldSnapshot.Capture(session.World, session.Players.Roster, edited);
                C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(session.World.EntityManager);
                foreach (C3PlayerEconomyState player in C3PlayerEconomies.Of(session.World.EntityManager).All)
                {
                    if (player.PlayerSlot is < 1 or > C3ControlSet.MaximumSlot ||
                        player.PlayerSlot == C3MercenaryPlayer.Slot.Value) continue;
                    scores[player.PlayerSlot] = player.Score;
                    if (player.Statistics.SampleInterval == 0) continue;
                    var encoded = new C3WireWriter(1024, Unity.Collections.Allocator.Temp);
                    try
                    {
                        C3StatisticsCodec.Marshal(player.PlayerSlot, ticksPerSecond, player.Statistics, catalogs,
                            ref encoded, true, true, true);
                        savedStatistics.Add(player.PlayerSlot, encoded.ToArray());
                    }
                    finally { encoded.Dispose(); }
                }
            }
            catch (Exception exception)
            {
                Debug.LogError($"C3 saves the editor's Play without a world snapshot: {exception}");
                answered(new C3RecordingFlushed(null));
                return;
            }
            Flush();
            // The replay is one line of its world's ticks.
            ulong at = snapshot.Tick;
            lastTick = at;
            if (!meta.Has(C3WorldSnapshot.Section)) meta.AddSection(C3WorldSnapshot.Section);
            if (kind == C3SaveKind.Save && name.Length != 0) meta.name = name;
            C3MatchMeta now = MetaAt(at, scores);
            string snapshotKind = kind switch
            {
                C3SaveKind.Save => C3SnapshotKind.Save,
                C3SaveKind.Auto => C3SnapshotKind.Auto,
                _ => C3SnapshotKind.Copy
            };
            Enqueue(writer =>
            {
                // Every autosave stays: a match file's copy keeps its match's.
                writer.Snapshot(snapshot.Encode(), at, now, snapshotKind, snapshot.Rules, keptAutos: 0,
                    snapshot.BotStates, snapshot.Terrain);
                if (savedStatistics.Count != 0) writer.WriteStatistics(at, savedStatistics);
            }, committed =>
            {
                snapshot.Dispose();
                answered(new C3RecordingFlushed(committed ? at : null));
            });
        }

        // Before the server sends a frame's packets: a Play starts or ends here.
        private void Poll()
        {
            if (session == null) return;
            while (saved.TryDequeue(out var answer))
                transport!.SendOutOfBand(answer.Requester, C3FlushRecordingCodec.Reply(answer.Answer));
            if (failure != null || capped)
            {
                Report();
                Unbind();
                return;
            }
            bool playing = !session.IsEditorMode;
            if (playing && peerId == 0) StartPlay();
            else if (!playing && peerId != 0) EndPlay();
        }

        private void Append(ulong tick, C3ReplayRecordKind kind, ReadOnlySpan<byte> payload)
        {
            HistoryThrough(tick);
            if (open && tick >= baseTick + (ulong)ticksPerSecond * BatchSeconds) Flush();
            if (!open)
            {
                open = true;
                baseTick = batchLast = tick;
                C3ReplayFeed.WriteVarUInt(ref bytes, ref length, tick);
            }
            C3ReplayFeed.WriteRecord(ref bytes, ref length, tick - batchLast, kind, payload);
            batchLast = lastTick = tick;
            recorded = true;
        }

        private void HistoryThrough(ulong tick)
        {
            if (tick <= lastTick) return;
            foreach (ulong at in historyTicks.GetViewBetween(lastTick + 1, tick))
            {
                Flush();
                WriteMap(at, C3MapFiles.Edited(session!.World.EntityManager, session.Bootstrap.Blueprint.Terrain),
                    C3Rules.Live(session.World.EntityManager));
            }
        }

        // The open batch goes to the file, with the replay's length.
        private void Flush()
        {
            if (!open) return;
            byte[] batch = bytes.AsSpan(0, length).ToArray();
            string name = C3ReplayFeed.BatchEntry(baseTick, batchSequence++);
            C3MatchMeta now = MetaAt(lastTick);
            length = 0;
            open = false;
            Queue(batch.Length, writer =>
            {
                writer.Append(name, batch, fast: true);
                writer.WriteMeta(now);
            });
        }

        // Work for the writer of size bytes, unless the writer is
        // MaximumQueuedBytes behind: then the replay ends here.
        private void Queue(long size, Action<C3MatchContainerWriter> write)
        {
            long queued = Interlocked.Read(ref queuedBytes);
            if (capped || queued > 0 && queued + size > MaximumQueuedBytes)
            {
                capped = true;
                Report();
                return;
            }
            Interlocked.Add(ref queuedBytes, size);
            Enqueue(write, _ => Interlocked.Add(ref queuedBytes, -size));
        }

        private void Enqueue(Action<C3MatchContainerWriter> write, Action<bool>? after = null)
        {
            if (failure == null) work.Add((write, after));
            else after?.Invoke(false);
        }

        // Once, when the recording stops with what it wrote.
        private void Report()
        {
            if (reported || failure == null && !capped) return;
            reported = true;
            Debug.LogError(failure != null
                ? $"C3 editor replay {Path} stopped recording, keeping what it wrote: {failure}"
                : $"C3 editor replay {Path} ends here: its worker fell {MaximumQueuedBytes} batch bytes behind the editor. " +
                  "What was queued is still written.");
        }

        private void Write(Func<C3MatchContainerWriter> open)
        {
            C3MatchContainerWriter? writer = null;
            C3MatchFiles.Opened(Path);
            try { writer = open(); }
            catch (Exception exception) { failure = exception; }
            foreach ((Action<C3MatchContainerWriter> write, Action<bool>? after) in work.GetConsumingEnumerable())
            {
                if (failure != null || writer == null)
                {
                    after?.Invoke(false);
                    continue;
                }
                bool committed = false;
                try
                {
                    writer.Transaction(write);
                    committed = true;
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                }
                finally
                {
                    after?.Invoke(committed);
                }
            }
            try
            {
                if (failure == null) writer?.Dispose();
                else writer?.Abandon();
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
            finally
            {
                C3MatchFiles.Closed(Path);
                C3MatchFiles.Refresh(Path);
            }
        }

        // Refreshes the metadata from the live editor session: single-player
        // human count, active participants (including sides and bots added in
        // the editor), results and scores.
        private C3MatchMeta MetaAt(ulong at, IReadOnlyDictionary<uint, int>? scores = null)
        {
            if (session is { State: not WorldSessionState.Disposed } active && active.World is { IsCreated: true })
            {
                meta.humans = active.Players.Roster.Players.Count(player => player.Kind == C3PlayerKind.Human);
                meta.players = Players(active, meta.players, scores);
            }
            else if (scores != null)
            {
                foreach (C3MatchFilePlayer row in meta.players)
                    if (scores.TryGetValue((uint)row.slot, out int score)) row.score = score;
            }
            C3MatchMeta now = meta.Clone();
            now.gameSeconds = (double)at / ticksPerSecond;
            return now;
        }

        private static C3MatchFilePlayer[] Players(C3ServerSession server, C3MatchFilePlayer[]? prior,
            IReadOnlyDictionary<uint, int>? scores)
        {
            CanonicalWorldBlueprint blueprint = server.Bootstrap.Blueprint;
            C3RosterView roster = server.Players.Roster;
            var bySlot = new Dictionary<int, C3MatchFilePlayer>();
            if (prior != null)
                foreach (C3MatchFilePlayer row in prior) bySlot[row.slot] = row;
            var seatedBots = new Dictionary<uint, C3BotType>();
            if (server.World.GetExistingSystemManaged<C3Bot.C3BotSystem>() is { } botSystem)
                foreach (C3Bot.C3LuaBot seated in botSystem.Bots)
                    if (C3BotTypes.Find(seated.Package.Types, seated.Package.Id + "/" + seated.Seat.Type) is { } found)
                        seatedBots[seated.Seat.Slot] = found;
            var liveScores = new Dictionary<uint, int>();
            C3PlayerEconomies? economies = server.World.GetExistingSystemManaged<C3PlayerEconomies>();
            if (scores != null)
                foreach (var pair in scores) liveScores[pair.Key] = pair.Value;
            else if (economies != null)
                foreach (C3PlayerEconomyState player in economies.All)
                    if (player.PlayerSlot is >= 1 and <= C3ControlSet.MaximumSlot &&
                        player.PlayerSlot != C3MercenaryPlayer.Slot.Value)
                        liveScores[player.PlayerSlot] = player.Score;
            IReadOnlyList<C3PlayerResultEntry> results =
                server.World.GetExistingSystemManaged<C3MatchResultSystem>()?.Results ??
                Array.Empty<C3PlayerResultEntry>();

            var entries = new List<C3MatchFilePlayer>();
            foreach (WorldParticipant participant in blueprint.Participants)
            {
                if (C3MatchRoster.IsNeutral(participant)) continue;
                int slot = (int)participant.SlotId.Value;
                bySlot.TryGetValue(slot, out C3MatchFilePlayer? previous);

                string name = previous is { name: { Length: > 0 } kept } ? kept : participant.DisplayName;
                bool controlled = false;
                foreach (C3RosterPlayer controller in roster.ControllersOf(participant.SlotId))
                {
                    name = controller.Name;
                    controlled = true;
                    break;
                }

                C3RosterCountry? rosterBot = null;
                foreach (C3RosterCountry country in roster.Countries)
                    if (!controlled && country.Slot == participant.SlotId && country.Bot != null) rosterBot = country;
                C3BotType? botType = rosterBot?.Bot;
                string nameKey = rosterBot?.NameKey ?? string.Empty;
                if (botType == null && seatedBots.TryGetValue(participant.SlotId.Value, out C3BotType? editorBot))
                    botType = editorBot;
                // The bootstrap needs every editable side. The replay's player
                // list keeps the original countries and sides that joined a Play.
                if (previous == null && !controlled && botType == null &&
                    (economies == null || !economies.TryGet(participant.SlotId.Value, out var economy) || economy.TotalObjects == 0))
                    continue;
                if (nameKey.Length > 0) name = C3Bot.C3BotPlayerNames.English(nameKey);
                else if (botType != null && !controlled && C3Bot.C3BotPlayerNames.IsRecordKey(name)) name = botType.Name;

                entries.Add(new C3MatchFilePlayer
                {
                    slot = slot,
                    name = name,
                    nameKey = nameKey,
                    bot = botType?.Name ?? string.Empty,
                    botKey = botType?.Key ?? string.Empty,
                    botAddon = botType?.Addon ?? string.Empty,
                    country = participant.CountrySid,
                    color = participant.Color,
                    team = participant.Team,
                    result = C3PlayerResults.Of(results, participant.SlotId),
                    score = liveScores.TryGetValue(participant.SlotId.Value, out int score)
                        ? score
                        : previous?.score ?? 0
                });
            }
            return entries.ToArray();
        }

        private static C3MatchMeta Meta(C3MatchWorld world, C3ServerSession server)
        {
            CanonicalWorldBlueprint blueprint = server.Bootstrap.Blueprint;
            ushort ticksPerSecond = blueprint.Timing.SimulationTicksPerSecond;
            return new C3MatchMeta
            {
                sections = new[] { C3ReplayFeed.Section },
                kind = C3EditorReplay.Kind,
                build = C3Runtime.C3Build.Commit,
                date = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                map = new C3MatchMap { name = world.Name, width = blueprint.Terrain.Width, height = blueprint.Terrain.Height },
                players = Players(server, null, null),
                humans = server.Players.Roster.Players.Count(player => player.Kind == C3PlayerKind.Human),
                cheats = true,
                addons = server.Bootstrap.StartRules.Addons.Count == 0
                    ? Array.Empty<C3MatchAddon>()
                    : C3MatchAddons.Requirements(server.Options.Install?.Addons ?? throw new InvalidOperationException(
                            "A server whose match loads addons records them from its installation."),
                        server.Bootstrap.StartRules.Addons),
                ticksPerSecond = ticksPerSecond
            };
        }

        // Returns once the worker wrote everything queued: a reader of the
        // file sees what was recorded until now.
        internal void WaitWritten()
        {
            Flush();
            if (failure != null) return;
            using var written = new ManualResetEventSlim();
            work.Add((_ => { }, _ => written.Set()));
            while (!written.Wait(100) && worker.IsAlive && failure == null) { }
        }

        // Writes what it recorded and closes the file; the worker's last
        // entries are written before this returns.
        public void Dispose()
        {
            Recorder.Dispose();
            if (session != null) Unbind();
            Flush();
            work.CompleteAdding();
            worker.Join();
            work.Dispose();
            Report();
        }
    }
}
