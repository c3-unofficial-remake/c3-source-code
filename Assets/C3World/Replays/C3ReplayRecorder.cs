// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Runtime;
using Unity.Entities;
using UnityEngine;
using C3Replication;

namespace C3World
{
    // Where a server records its match. The archive embeds the world the
    // match runs on, so a player rebuilds it without the map file or the
    // generator.
    public sealed class C3ReplayRecording
    {
        public C3ReplayRecording(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("The replay path is empty.", nameof(path));
            }

            this.path = path;
        }

        private volatile string path;

        // The file the match records into; a Save as another name moves it
        // to that file (C3SaveKind.SaveAs), on the recorder's worker.
        public string Path
        {
            get => path;
            internal set => path = value;
        }

        // Saves and checkpoints remain available without a replay feed.
        public bool CaptureReplay { get; set; } = true;

        // The host may move the match to another file (C3SaveKind.SaveAs):
        // only a server in the host's own process or its child, never one
        // that serves a room or a dedicated match.
        public bool SavesAs { get; set; }

        // The source the match runs on; the match runtime sets it.
        internal C3MatchWorld? World { get; private set; }

        // A generated match's setup, for the metadata's match parameters.
        internal Guid? ReportMatchId { get; set; }
        internal string[] Setup { get; private set; } = Array.Empty<string>();
        internal string MapLabels { get; private set; } = string.Empty;
        private string? ImageSource { get; set; }
        internal (C3MatchImage Image, byte[] Bytes)[] Images { get; private set; } = Array.Empty<(C3MatchImage, byte[])>();

        // The world the match runs on, from its opened source.
        // Without a world nothing is recorded: a file that cannot be watched
        // is no recording. A failure here never stops the match.
        internal void Attach(IWorldSource source, WorldBootstrap bootstrap)
        {
            try
            {
                World = C3MatchWorld.Capture(source, bootstrap);
                ImageSource = (source as C3MatchWorldSource)?.ArchivePath;
                // A match continued from its own file goes on in it.
                Resumes = ImageSource != null && string.Equals(System.IO.Path.GetFullPath(ImageSource),
                    System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase);
                Setup = source switch
                {
                    C3GeneratedWorldSource generated => generated.Setup?.ToArguments() ?? Array.Empty<string>(),
                    C3MatchWorldSource continued => continued.Setup,
                    _ => Array.Empty<string>()
                };
                // A continued match keeps the labels its generating server
                // wrote: this one may lack that generator's addons.
                MapLabels = (source as C3MatchWorldSource)?.MapLabels ?? string.Empty;
            }
            catch (Exception exception)
            {
                World = null;
                Debug.LogError($"C3 plays this match without recording it: its world cannot be captured: {exception}");
            }
        }

        // The editor's replay (C3EditorReplayRecorder): its world as
        // edited, on the terrain the brush left and the genesis its server
        // materialized, which a save's snapshot names entities against.
        internal void AttachEdited(IWorldSource source, C3ServerSession server)
        {
            try
            {
                C3MatchWorld world = C3MapFiles.Opened(server, source)
                    .WithTerrain(C3MapFiles.Edited(server.World.EntityManager, server.Bootstrap.Blueprint.Terrain));
                World = new C3MatchWorld(world.Name, world.Catalog, world.Blueprint, server.WorldGenesis, world.Rules,
                    world.StartingGrants, world.Territory, world.StartingResources, world.Elimination, world.Scene,
                    world.StartingResearch);
            }
            catch (Exception exception)
            {
                World = null;
                Debug.LogError($"C3 plays this match without recording it: its world cannot be captured: {exception}");
            }
        }

        // The match file continues: the recorder goes on writing the file the
        // match continued from, at ContinuedTick, instead of a new one.
        internal bool Resumes { get; private set; }

        // Before launch releases its source file: own the images for a new
        // recording, or move a resumed file's feed into this build's layouts.
        internal async Task PrepareAsync(CancellationToken cancellationToken, C3GameInstallation? install = null)
        {
            if (Setup.Length != 0 && MapLabels.Length == 0 && install != null)
            {
                try
                {
                    MapLabels = await C3Lobby.C3MapLabels.WriteAsync(install, C3MatchSetup.FromArguments(Setup), cancellationToken);
                }
                catch (Exception exception) when (exception is FormatException or InvalidOperationException or IOException
                    or InvalidDataException or C3PresetLoadException)
                {
                    Debug.LogWarning($"C3 records the match without its map's labels: {exception.Message}");
                }
            }
            if (ImageSource != null) await Task.Run(PrepareFile, cancellationToken);
        }

        private void PrepareFile()
        {
            try
            {
                if (!Resumes)
                {
                    // A room releases its temporary save after launch. The
                    // recorder must own these bytes before that can happen.
                    using var source = C3MatchContainerReader.Open(ImageSource);
                    Images = source.Images.Select(image => (image, source.Read(image.Entry))).ToArray();
                    return;
                }
                var writer = new C3MatchContainerWriter(Path, migrations: Migrations);
                try
                {
                    using (C3LoadProfiler.Measure(null, "world/recording layouts"))
                        writer.Transaction(file => file.ToCurrentLayouts());
                }
                finally { writer.Abandon(); }
            }
            catch (Exception exception)
            {
                Debug.LogError($"C3 could not prepare the match recording: {exception}");
            }
        }
        internal ulong? ContinuedTick { get; set; }

        // Autosaves the file keeps besides its checkpoints' (-c3-checkpoints-kept);
        // 0 keeps every autosave.
        public int CheckpointsKept { get; set; } = 1;

        // Game seconds between the server's autosaves (autosaveSeconds); 0
        // makes none.
        public int AutosaveSeconds { get; set; }

        // Runs on the worker before each entry is written; tests fail a
        // write with it.
        internal Action<string>? BeforeEntry { get; set; }

        // How many entries the worker may fall behind before the recorder
        // sheds what it can do without: minimap samples, and batch
        // compression time.
        internal int MaximumQueued { get; set; } = 8;

        // How many batch bytes may wait for the worker before the replay
        // ends where it is; saves go on.
        internal long MaximumQueuedBytes { get; set; } = 512L << 20;

        // How often the worker stores a checkpoint; playback seeks from them
        // without rebuilding its own.
        internal int CheckpointSeconds { get; set; } = C3ReplayFeed.CheckpointSeconds;

        // The ladder a continued file climbs, when a test's stands in for
        // this build's (C3MatchDatabase).
        internal IReadOnlyList<string>? Migrations { get; set; }

        // A temporary recording created only to serve external spectators:
        // removed once the server closes it.
        internal bool DeleteOnDispose { get; set; }
    }

    // Thread-safe index of committed replay batches and checkpoints for
    // concurrent external spectator streaming. Updated only after SQLite commits.
    internal sealed class C3SpectatorRecordingView
    {
        private readonly object gate = new();
        private readonly List<(ulong Tick, int ResumeSeq)> checkpoints = new();
        private readonly List<(int Seq, ulong FirstTick, ulong LastTick)> batches = new();
        private bool ready;

        public C3SpectatorRecordingView(string archivePath, byte[] bootstrap, C3MatchMeta initialMeta,
            ushort ticksPerSecond)
        {
            this.archivePath = archivePath;
            Bootstrap = bootstrap;
            InitialMeta = initialMeta.Clone();
            TicksPerSecond = ticksPerSecond;
        }

        private volatile string archivePath;
        public string ArchivePath => archivePath;
        public byte[] Bootstrap { get; }
        public C3MatchMeta InitialMeta { get; }
        public ushort TicksPerSecond { get; }
        public bool IsReady { get { lock (gate) return ready; } }

        internal void MarkReady() { lock (gate) ready = true; }

        // The recording went on in another file, which starts as a copy of
        // this one: what is listed reads the same there.
        internal void MoveTo(string path) => archivePath = path;

        internal void Replace(List<(ulong Tick, int ResumeSeq)> nextCheckpoints,
            List<(int Seq, ulong FirstTick, ulong LastTick)> nextBatches)
        {
            lock (gate)
            {
                checkpoints.Clear();
                checkpoints.AddRange(nextCheckpoints);
                batches.Clear();
                batches.AddRange(nextBatches);
                ready = true;
            }
        }

        internal void Publish(List<(ulong Tick, int ResumeSeq)> addedCheckpoints,
            List<(int Seq, ulong FirstTick, ulong LastTick)> addedBatches)
        {
            lock (gate)
            {
                foreach (var cp in addedCheckpoints)
                {
                    int existing = checkpoints.FindIndex(item => item.Tick == cp.Tick);
                    if (existing >= 0) checkpoints[existing] = cp;
                    else checkpoints.Add(cp);
                }
                if (addedCheckpoints.Count != 0)
                    checkpoints.Sort((a, b) => a.Tick.CompareTo(b.Tick));
                foreach (var batch in addedBatches) batches.Add(batch);
                ready = true;
            }
        }

        public ulong[] CheckpointTicks(ulong maxTick)
        {
            lock (gate)
            {
                List<ulong> ticks = new();
                foreach (var cp in checkpoints)
                    if (cp.Tick <= maxTick) ticks.Add(cp.Tick);
                return ticks.ToArray();
            }
        }

        public (ulong Tick, int ResumeSeq)? FindCheckpointAtOrBefore(ulong targetTick)
        {
            lock (gate)
            {
                for (int index = checkpoints.Count - 1; index >= 0; index--)
                    if (checkpoints[index].Tick <= targetTick) return checkpoints[index];
                return null;
            }
        }

        public bool TryGetBatch(int seq, out ulong firstTick, out ulong lastTick)
        {
            lock (gate)
            {
                if (seq >= 0 && seq < batches.Count && batches[seq].Seq == seq)
                {
                    firstTick = batches[seq].FirstTick;
                    lastTick = batches[seq].LastTick;
                    return true;
                }
                for (int index = 0; index < batches.Count; index++)
                {
                    if (batches[index].Seq != seq) continue;
                    firstTick = batches[index].FirstTick;
                    lastTick = batches[index].LastTick;
                    return true;
                }
                firstTick = lastTick = 0;
                return false;
            }
        }
    }

    // Records the match a server runs: the stream an all-seeing spectator
    // receives, since the simulation is not deterministic. Private command
    // intent is recorded alongside it for inspection, never resubmission. The recorder is a spectator
    // connection without a link; what the server sends it goes into feed
    // batches, which a worker compresses and appends to the replay archive
    // while the match runs. The main thread only copies packet bytes.
    //
    // The worker stores a checkpoint every C3ReplayFeed.CheckpointSeconds;
    // playback builds its own only past the last one, as after a crash.
    //
    // A recording failure never stops the match: recording stops, and the
    // file keeps the entries written before it, as after a crash. A worker
    // that falls behind writes what waits in one transaction and sheds
    // minimap samples and autosaves that would pile up; one that falls
    // MaximumQueuedBytes of batches behind ends the replay there, as after
    // a crash, and saves go on. The host is told either way.
    //
    // A match continued from its own file goes on in it, cut back to the
    // continued checkpoint (C3MatchContainer.CutAfter): a file is one
    // timeline. Load Game asks before it continues a file this way from an
    // older checkpoint. Nothing is written, so nothing is cut, until the
    // continued match plays its first tick or is saved: a load that fails
    // or is abandoned leaves the file as it was.
    //
    // Batch buffers are the recorder's own: a battle's batch is tens of MB,
    // past what the shared pool keeps. Each grows once and is reused.
    internal sealed class C3ReplayRecorder : IC3PacketRecorder, IDisposable
    {
        private const int BatchSeconds = 10;
        private const int SpectatorBatchSeconds = 1;
        private const int SpectatorCheckpointSeconds = 30;
        private const int MaximumGroup = 32;

        private readonly C3ServerSession session;
        // The session forgets its world before it releases this recorder.
        private readonly World world;
        private readonly C3NetworkTransportSystem transport;
        private readonly C3MatchPlayersServer players;
        private readonly C3ReplayRecording recording;
        private EntityQuery clock;
        private ulong batchTicks;
        private int checkpointSeconds;
        private ushort ticksPerSecond;
        private C3SpectatorRecordingView? spectatorView;
        // Staged on the worker during a transaction, published to spectatorView only after commit.
        private readonly List<(ulong Tick, int ResumeSeq)> stagedCheckpoints = new();
        private readonly List<(int Seq, ulong FirstTick, ulong LastTick)> stagedBatches = new();
        private bool syncSpectatorViewAfterCommit;
        private readonly DateTime started = DateTime.UtcNow;
        // Unbounded: a live match never waits for its worker. Batches,
        // the bulk of it, are bounded by MaximumQueuedBytes.
        private readonly BlockingCollection<Entry> work = new();
        // Queued items not finished yet, the ones the worker runs included.
        private int unwritten;
        private long queuedBytes;
        private int autosavesQueued;
        // The replay ended behind the match; saves go on. The worker reads
        // it when it closes the file.
        private volatile bool feedDropped;
        private C3RecordingTrouble? reported;
        private readonly ConcurrentBag<byte[]> spareBatches = new();
        private Thread? worker;
        private readonly Batch batch = new();
        private int batchSequence;
        private int peerId;
        private byte[] strippedBootstrap = Array.Empty<byte>();
        // Only the worker touches the latest recorded scores.
        private byte[]? scores;
        // Each player's merged statistics, written with each metadata update
        // and snapshot, so a crashed recording keeps them too; a slot whose
        // records cannot merge keeps none. Only the worker touches them.
        private readonly Dictionary<uint, C3StatisticsAccumulator> statistics = new();
        private readonly HashSet<uint> statisticsFailed = new();
        private bool stopped;
        // The bots' events since the worker last took them; main thread only.
        private List<(uint Slot, ulong Tick, string Kind, string Fields)> botEvents = new();
        private List<C3BotLogRow> botLog = new();
        private ulong nextBotEventsTick;
        // The players' and bots' actions since the worker last took them,
        // written with the bots' events, replay or not; main thread only.
        private List<(ulong Tick, C3MatchAction Action)> actions = new();
        private bool actionsShed;
        private C3AuthorityCommandReceiverSystem? admission;
        private readonly Dictionary<uint, int> botEventsBuffered = new();
        private volatile Exception? failure;
        // Hosts whose save flush the worker has written, and its answer, to
        // send from the main thread.
        private readonly ConcurrentQueue<(int Requester, C3RecordingFlushed Answer)> flushed = new();
        private readonly HashSet<ulong> retainedCopyTicks = new();
        private readonly List<ulong> exports = new();
        private C3MatchMeta initialMeta = null!;
        private Guid? reportMatchId;
        // A continued match holds its writes until it plays past the
        // continued tick (main thread); the worker cuts the file with the
        // first write it then gets.
        private bool holding;
        private ulong continuedTick;
        // The numbering the match writes in: a continued file's own, with
        // what this export adds appended at the first write.
        private C3MatchCatalog match;
        private ulong? pendingCut;
        private bool startNewReplay;
        // Only the worker touches these: the match's name and start.
        private string matchName = string.Empty;
        private string? startedAt;
        // A continued file's kind, whose clock its playback reads by
        // (C3ReplayPlayback): an editor replay's stays one.
        private string? fileKind;
        private ulong nextMinimapTick;
        // The worker follows the feed it writes into checkpoints; one it
        // cannot make ends them, not the recording. A checkpoint waits for
        // the batch it resumes from, so every stored one has its continuation.
        private C3ReplayCompactor? compactor;
        // The worker's alone.
        private C3ReplayPacking? packing;
        private ulong nextCheckpointTick;
        private (ulong Tick, byte[] Bytes)? pendingCheckpoint;
        // The server autosaves every match it serves, whoever hosts it and
        // whether anyone asks.
        private C3AutosaveClock? autosave;
        // A new file's autosave from the match's start, autosaves on or off,
        // so every match file continues from its first minute.
        private bool startAutosave;
        private Action<ulong?>? checkpointLoad;
        private bool checkpointLoadQueued;
        private readonly ConcurrentQueue<(Action<ulong?> Answer, ulong? Tick)> loadedCheckpoints = new();
        private C3RemoteSaveServer remoteSaves = null!;
        internal C3RemoteSaveServer RemoteSaves => remoteSaves;

        private C3ReplayRecorder(
            C3ServerSession session,
            C3NetworkTransportSystem transport,
            C3MatchPlayersServer players,
            C3ReplayRecording recording)
        {
            this.session = session;
            world = session.World;
            this.transport = transport;
            this.players = players;
            this.recording = recording;
        }

        // Records session's match from here: its writer starts, and the
        // world file and bootstrap go first unless the file continues.
        internal static C3ReplayRecorder Start(
            C3ServerSession session,
            C3NetworkTransportSystem transport,
            C3MatchPlayersServer players,
            C3ReplayRecording recording)
        {
            var recorder = new C3ReplayRecorder(session, transport, players, recording);
            try
            {
                recorder.Begin();
                return recorder;
            }
            catch (Exception exception)
            {
                recorder.failure = exception;
                recorder.Dispose();
                throw;
            }
        }

        private void Begin()
        {
            if (recording.World is not { } matchWorld) throw new InvalidOperationException("A recording needs its world attached.");
            clock = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            queried = true;
            ticksPerSecond = session.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond;
            bool externalSpectators = session.Bootstrap.StartRules.Spectators != C3SpectatorsRule.Off &&
                (session.Bootstrap.StartRules.Spectators != C3SpectatorsRule.AskHost || session.Options.CoordinatorSpectators);
            batchTicks = (ulong)ticksPerSecond * (ulong)(externalSpectators ? SpectatorBatchSeconds : BatchSeconds);
            checkpointSeconds = externalSpectators
                ? Math.Min(recording.CheckpointSeconds, SpectatorCheckpointSeconds)
                : recording.CheckpointSeconds;
            nextCheckpointTick = (ulong)ticksPerSecond * (ulong)checkpointSeconds;
            initialMeta = Meta();
            holding = recording.Resumes;
            continuedTick = recording.ContinuedTick ?? 0;
            reportMatchId = recording.ReportMatchId;
            if (recording.AutosaveSeconds > 0) autosave = new C3AutosaveClock(recording.AutosaveSeconds);
            startAutosave = !recording.Resumes;
            strippedBootstrap = C3ReplicaBootstrap.WithoutTerrain(
                world.GetExistingSystemManaged<C3ServerContentStreamingSystem>().Bootstrap);
            if (recording.CaptureReplay)
                spectatorView = new C3SpectatorRecordingView(recording.Path, strippedBootstrap, initialMeta, ticksPerSecond);
            match = C3WorldCatalogAccess.Get(world.EntityManager).Match;
            // The worker owns the compactor and disposes it when it ends.
            if (recording.CaptureReplay) compactor = new C3ReplayCompactor();
            worker = new Thread(Write) { IsBackground = true, Name = "C3 Replay Recorder" };
            worker.Start();
            // A continued file has its world, bootstrap and images; its replay
            // goes on from the continued snapshot once the match plays.
            if (!recording.Resumes)
            {
                // The world is encoded on the worker; the metadata names it once
                // every entry is written. A failure is the recording's: the match
                // plays on.
                Enqueue(writer =>
                {
                    foreach ((string entry, byte[] bytes) in C3MatchWorldCodec.Encode(matchWorld)) writer.Append(entry, bytes);
                    writer.CopyImagesFrom(recording.Images);
                    WriteMeta(writer, initialMeta.Clone());
                });

                Enqueue(writer =>
                {
                    writer.WriteSids(match.Table());
                    writer.Append(C3ReplayFeed.BootstrapEntry, strippedBootstrap);
                    // The layout table marks a file with a feed.
                    if (recording.CaptureReplay)
                        writer.Append(C3ReplayFeed.LayoutsEntry, C3WireLayoutTable.Write(C3WireLayouts.Current));
                });
            }
            if (recording.CaptureReplay)
            {
                peerId = transport.ConnectRecorder(this);
                players.AddObserver(peerId);
            }
            transport.Handle(C3Packets.FlushRecording, OnFlushRecording);
            transport.Polled += Poll;
            remoteSaves = C3RemoteSaveServer.Start(this, transport, players);
            world.GetExistingSystemManaged<C3ServerPlayerViewSystem>().Reported += RecordPlayerView;
            admission = world.GetExistingSystemManaged<C3AuthorityCommandReceiverSystem>();
            admission.Admitted += RecordAction;
            players.Acted += RecordAction;
            foreach (var track in world.GetExistingSystemManaged<C3ServerPlayerViewSystem>().Tracks)
                foreach (C3PlayerViewSample sample in track.Value.Checkpoint(track.Key)) RecordPlayerView(sample);
            // A world view from the start, as a client joining now is sent:
            // seeking back shows it.
            Record(C3ReplayRecordKind.WorldView,
                C3WorldEditCodec.View(session.Editing.Map.Sky, Tick, session.Editing.JoinerFog));
            begun = true;
        }

        // Begin ran to its end; the clock query exists.
        private bool begun, queried;

        private void RecordPlayerView(C3PlayerViewSample sample) =>
            Record(C3ReplayRecordKind.RecordedPlayerView, C3PlayerViewCodec.Recorded(sample));

        public string Path => recording.Path;
        internal C3SpectatorRecordingView? SpectatorView => spectatorView;

        // The transport hands a recorder only the kinds it records
        // (C3PacketDescriptors). Of a world edit it keeps what that shows;
        // the stocks come as resources.
        private readonly C3StatisticsChunks statisticsChunks = new();

        public void Record(C3NetworkPacketKind kind, ReadOnlySpan<byte> payload)
        {
            C3ReplayRecordKind record = C3ReplayRecords.Of(kind) ??
                throw new ArgumentException($"{kind} is not recorded.", nameof(kind));
            if (record == C3ReplayRecordKind.StatisticsState && !statisticsChunks.Accept(payload, out payload)) return;
            Record(record, record == C3ReplayRecordKind.WorldView ? C3WorldEditCodec.View(payload) : payload);
        }

        private void Record(C3ReplayRecordKind kind, ReadOnlySpan<byte> payload)
        {
            // A producer can still be using the recording peer's connection.
            // Poll disconnects it when the simulation has finished the frame.
            if (!recording.CaptureReplay || stopped || failure != null || feedDropped) return;

            ulong tick = Tick;
            if (batch.Open && tick >= batch.Base + batchTicks)
            {
                Flush(batch);
            }

            if (!feedDropped) batch.Append(tick, kind, payload);
        }

        private ulong Tick => clock.GetSingleton<C3SimulationClock>().Tick;

        // Whether a continued match still holds its writes: it has not
        // played past the continued tick, nor been saved.
        private bool Holding()
        {
            if (holding && Tick > continuedTick) holding = false;
            return holding;
        }

        // For a failure path or a test that cannot await: the archive is
        // finished before this returns.
        public void Dispose() => CloseAsync().GetAwaiter().GetResult();

        // Finishes the archive. What needs the world is taken now, on the
        // main thread; the task completes once the worker wrote it all and
        // let the file go, and needs no main thread to do so, so a quit may
        // block on it.
        internal Task CloseAsync()
        {
            if (closing != null) return closing;
            transport.Unhandle(C3Packets.FlushRecording, OnFlushRecording);
            transport.Polled -= Poll;
            exportShutdown = remoteSaves?.CloseAsync() ?? Task.CompletedTask;
            world.GetExistingSystemManaged<C3ServerPlayerViewSystem>().Reported -= RecordPlayerView;
            if (admission != null) admission.Admitted -= RecordAction;
            players.Acted -= RecordAction;
            // A server that stops before its match is decided, for whatever
            // reason, autosaves where it stopped: the match continues from
            // there, not from its last autosave. A file without a replay
            // keeps its end this way even once decided. A match its mission
            // reloads ends at the checkpoint it goes on from. A recorder
            // whose start failed has recorded nothing to end.
            if (begun && !Holding() && !recording.DeleteOnDispose && !checkpointLoadQueued && (!recording.CaptureReplay ||
                    !world.GetExistingSystemManaged<C3MatchResultSystem>().IsFinished))
                Snapshot(C3SaveKind.Auto, string.Empty, _ => { });
            if (!stopped && (begun || peerId != 0))
            {
                Stop();
            }

            if (begun && failure == null)
            {
                Flush(batch);
                QueueBotEvents();
            }

            work.CompleteAdding();
            if (queried) clock.Dispose();
            // A writer that never started has nothing to finish.
            if (worker is not { IsAlive: true }) written.TrySetResult(true);
            return closing = FinishAsync();
        }

        private Task? closing;
        private Task exportShutdown = Task.CompletedTask;
        private readonly TaskCompletionSource<bool> written = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task FinishAsync()
        {
            await written.Task.ConfigureAwait(false);
            work.Dispose();
            if (begun) Report(notify: false);
            // A new file a failed start began goes with it.
            if (recording.DeleteOnDispose || !begun && !recording.Resumes)
            {
                TryDelete(recording.Path);
                TryDelete(recording.Path + "-wal");
                TryDelete(recording.Path + "-shm");
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        // Logs, and tells the hosts, what the recording lost, once each.
        private void Report(bool notify = true)
        {
            C3RecordingTrouble? trouble = failure != null ? C3RecordingTrouble.Stopped
                : feedDropped ? C3RecordingTrouble.ReplayEnded : null;
            if (trouble is not { } now || now == reported) return;
            reported = now;
            Debug.LogError(now == C3RecordingTrouble.Stopped
                ? $"C3 replay recording to {recording.Path} stopped, keeping what it wrote: {failure}"
                : $"C3 replay recording to {recording.Path} ends its replay: the worker fell " +
                  $"{recording.MaximumQueuedBytes} batch bytes behind the match. Saves go on.");
            if (notify) players.SendToSavers(C3RecordingTroubleCodec.Packet(now));
        }

        // The host saves the match: everything recorded so far is queued
        // with a world snapshot taken now, between ticks, and Poll answers
        // once the worker wrote them. The match never waits for the disk;
        // the host waits a bounded time and copies the recording. A snapshot
        // that cannot be taken or written leaves a save that only replays,
        // and the answer says so.
        private void OnFlushRecording(int requester, in C3FlushRecording message)
        {
            if (!players.MaySaveMatch(requester))
            {
                return;
            }

            Snapshot(message.Kind, message.Name, answer => flushed.Enqueue((requester, answer)));
            Poll();
        }

        // Writes what was recorded so far and a world snapshot as a
        // checkpoint of this kind; a Save names the match unless name is
        // empty. Answered once after the write commits or fails, or
        // immediately when recording has stopped.
        internal void Snapshot(C3SaveKind kind, string name, Action<C3RecordingFlushed> answered)
            => Snapshot(kind, name, answered, reserveCopy: null);

        private void Snapshot(C3SaveKind kind, string name, Action<C3RecordingFlushed> answered, Action<ulong>? reserveCopy,
            Action<C3MatchContainerWriter, ulong>? captureExport = null, CancellationToken cancellationToken = default)
        {
            // The answer is queued once: after the worker's write, or at once
            // when there is nothing to write or the queue is full. A save
            // ends the hold: the continued match is its player's now.
            if (cancellationToken.IsCancellationRequested)
            {
                answered(new C3RecordingFlushed(null));
                return;
            }
            // A SaveAs names the file the match goes on in, beside its own;
            // only the host's own process may ask (SavesAs): each one copies
            // the whole file. A recording made only for spectators goes on
            // in none.
            if (kind == C3SaveKind.SaveAs && (name.Length == 0 || !recording.SavesAs || recording.DeleteOnDispose))
            {
                answered(new C3RecordingFlushed(null));
                return;
            }
            holding = false;
            if (failure == null)
            {
                // The metadata first: nothing can throw between the capture and
                // the queued item that frees it.
                C3WorldSnapshot? snapshot = null;
                C3MatchMeta? meta = null;
                WorldTerrainBlueprint? editedTerrain = null;
                var savedStatistics = new Dictionary<uint, byte[]>();
                try
                {
                    using C3HangWatchdog.Expected saving = C3HangWatchdog.Expect("save snapshot");
                    // A paused world settles before anything is flushed or
                    // captured, so both see the same world.
                    world.GetExistingSystemManaged<C3ServerPausedLoadingSystem>()?.SettleChanges();
                    world.GetExistingSystemManaged<C3ServerPlayerViewSystem>().ConsumeReceived();
                    Flush(batch);
                    // The actions and bot events so far go before the checkpoint, not a batch later.
                    QueueBotEvents();
                    QueueMinimap(Tick, shed: false);
                    meta = MetaAt(Tick);
                    if (session.Editing.Map.TerrainModified)
                        editedTerrain = C3MapFiles.Edited(world.EntityManager, session.Bootstrap.Blueprint.Terrain);
                    snapshot = C3WorldSnapshot.Capture(world, players.Roster, editedTerrain);
                    if (!recording.CaptureReplay)
                    {
                        var catalogs = C3WorldCatalogAccess.Get(world.EntityManager);
                        foreach (var player in C3PlayerEconomies.Of(world.EntityManager).All)
                        {
                            if (player.PlayerSlot is < 1 or > 32 || player.PlayerSlot == C3MercenaryPlayer.Slot.Value) continue;
                            // Statistics before their first sample have no
                            // interval, which no statistics state may carry:
                            // the start's autosave keeps none, and the
                            // slot's later ones still merge.
                            if (player.Statistics.SampleInterval != 0)
                            {
                                var encoded = new C3WireWriter(1024, Unity.Collections.Allocator.Temp);
                                try
                                {
                                    C3StatisticsCodec.Marshal(player.PlayerSlot, ticksPerSecond, player.Statistics, catalogs,
                                        ref encoded, true, true, true);
                                    savedStatistics.Add(player.PlayerSlot, encoded.ToArray());
                                }
                                finally { encoded.Dispose(); }
                            }
                            foreach (var row in meta.players)
                                if (row.slot == player.PlayerSlot) row.score = player.Score;
                        }
                    }
                }
                catch (Exception exception)
                {
                    Debug.LogError($"C3 saves this match without a world snapshot: {exception}");
                }

                ulong? written = null;
                // Its snapshot goes into the new file, and only once the
                // match goes on in it.
                bool switched = kind != C3SaveKind.SaveAs;
                if (kind == C3SaveKind.SaveAs && snapshot != null) EnqueueSwitch(name, () => switched = true);
                if (snapshot != null)
                {
                    if (reserveCopy != null) reserveCopy(snapshot.Tick);
                    else if (kind == C3SaveKind.Copy)
                    {
                        // Save As can read the reply in another process after
                        // an autosave moves the checkpoint off this tick.
                        lock (retainedCopyTicks) retainedCopyTicks.Add(snapshot.Tick);
                    }
                }
                Enqueue(autosave: kind == C3SaveKind.Auto, write: writer =>
                {
                    if (snapshot == null || meta == null || !switched || cancellationToken.IsCancellationRequested) return;
                    IReadOnlyList<(string Entry, byte[] Bytes)> entries;
                    try
                    {
                        entries = snapshot.Encode();
                    }
                    catch (Exception exception)
                    {
                        Debug.LogError($"C3 saves this match without a world snapshot: {exception}");
                        return;
                    }

                    if (cancellationToken.IsCancellationRequested) return;
                    foreach (var row in savedStatistics) MergeStatistics(row.Value);
                    WriteScores(meta);
                    if (kind is C3SaveKind.Save or C3SaveKind.SaveAs && name.Length != 0) matchName = name;
                    Named(meta);
                    string snapshotKind = kind switch
                    {
                        C3SaveKind.Save or C3SaveKind.SaveAs => C3SnapshotKind.Save,
                        C3SaveKind.Auto => C3SnapshotKind.Auto,
                        _ => C3SnapshotKind.Copy
                    };
                    writer.Snapshot(entries, snapshot.Tick, meta, snapshotKind, snapshot.Rules, recording.CheckpointsKept,
                        snapshot.BotStates, snapshot.Terrain, retainTick: IsLocalCopyTick);
                    writer.WriteStatistics(snapshot.Tick, statistics.ToDictionary(row => row.Key, row => row.Value.Encode()));
                    captureExport?.Invoke(writer, snapshot.Tick);
                    written = snapshot.Tick;
                    C3MatchFiles.Refresh(recording.Path);
                }, done: () =>
                {
                    try { snapshot?.Dispose(); }
                    finally
                    {
                        // A SaveAs that moved names its file even when its
                        // snapshot failed: the match records there now.
                        answered(new C3RecordingFlushed(failure == null ? written : null,
                            kind == C3SaveKind.SaveAs && switched ? recording.Path : string.Empty));
                    }
                });
            }
            else
            {
                answered(new C3RecordingFlushed(null));
            }
        }

        internal async Task<ulong> CopyAsync(string destination, string name, C3SaveKind kind = C3SaveKind.Copy,
            bool replayOnly = false, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = new TaskCompletionSource<ulong?>(TaskCreationOptions.RunContinuationsAsynchronously);
            C3MatchFiles.CopyCheckpoint? checkpoint = null;
            try
            {
                Snapshot(kind, name, flushed => snapshot.SetResult(flushed.SnapshotTick),
                    tick => checkpoint = new C3MatchFiles.CopyCheckpoint(Path, tick, IsLocalCopyTick));
                ulong? written = await snapshot.Task.ConfigureAwait(false);
                if (written != null) checkpoint!.Written();
                cancellationToken.ThrowIfCancellationRequested();
                ulong at = written ?? throw new IOException("The match took no snapshot.");
                await Task.Run(() => C3MatchFiles.Save(Path, destination, null, null, at,
                    requireSnapshot: !replayOnly, name: name, replayOnly: replayOnly, cancellationToken: cancellationToken,
                    retainSourceCheckpoint: true),
                    cancellationToken).ConfigureAwait(false);
                checkpoint!.BackedUp();
                return at;
            }
            finally
            {
                await Task.Run(() => C3MatchFiles.ReleaseCopyCheckpoint(checkpoint)).ConfigureAwait(false);
            }
        }

        internal async Task<C3MatchExportStream> ExportAsync(string name, C3SaveKind kind, bool replay,
            CancellationToken cancellationToken)
        {
            var committed = new TaskCompletionSource<ulong?>(TaskCreationOptions.RunContinuationsAsynchronously);
            C3MatchFiles.CopyCheckpoint? checkpoint = null;
            var historicalCopies = new List<C3MatchFiles.CopyCheckpoint>();
            C3MatchExportStream? stream = null;
            Exception? error = null;
            bool handedOff = false;
            try
            {
                Snapshot(kind, name, flushed => committed.SetResult(flushed.SnapshotTick),
                    tick => checkpoint = new C3MatchFiles.CopyCheckpoint(Path, tick, IsLocalCopyTick, liveOnly: true),
                    (writer, tick) =>
                    {
                        if (cancellationToken.IsCancellationRequested) return;
                        lock (exports) exports.Add(tick);
                        void Release()
                        {
                            lock (exports) exports.Remove(tick);
                            foreach (var copy in historicalCopies) C3MatchFiles.ReleaseCopyCheckpoint(copy);
                            C3MatchFiles.ReleaseCopyCheckpoint(checkpoint);
                        }
                        try
                        {
                            stream = new C3MatchExportStream(Path, writer, tick, name, replay, Release);
                            foreach (long at in stream.RetainedTicks)
                                if (at != (long)tick && writer.Database.ScalarLong(
                                        "SELECT EXISTS (SELECT 1 FROM snapshots WHERE tick=@p1 AND kind='copy')", at) != 0)
                                    historicalCopies.Add(new C3MatchFiles.CopyCheckpoint(Path, (ulong)at, IsLocalCopyTick, liveOnly: true));
                        }
                        catch (Exception exception)
                        {
                            if (stream == null) lock (exports) exports.Remove(tick);
                            error = exception;
                        }
                    }, cancellationToken);
                ulong? tick = await committed.Task.ConfigureAwait(false);
                if (tick != null) checkpoint!.Written();
                cancellationToken.ThrowIfCancellationRequested();
                if (error != null) throw new IOException("The recording could not prepare its export.", error);
                if (tick == null || stream == null) throw new IOException("The match took no snapshot.");
                handedOff = true;
                return stream;
            }
            finally
            {
                if (!handedOff)
                {
                    if (stream != null) stream.Dispose();
                    else
                    {
                        foreach (var copy in historicalCopies) C3MatchFiles.ReleaseCopyCheckpoint(copy);
                        C3MatchFiles.ReleaseCopyCheckpoint(checkpoint);
                    }
                }
            }
        }

        private bool IsLocalCopyTick(ulong tick)
        {
            lock (retainedCopyTicks) return retainedCopyTicks.Contains(tick);
        }

        private bool IsExportingHistory(ulong tick)
        {
            lock (exports) return exports.Exists(cut => tick <= cut);
        }

        private bool HasExports()
        {
            lock (exports) return exports.Count != 0;
        }

        internal void RequestAutosave() => startAutosave = true;

        internal void RequestCheckpointLoad(Action<ulong?> answered) => checkpointLoad ??= answered;

        private void Poll()
        {
            if (recording.CaptureReplay && !stopped && failure == null && !Holding() && batch.Open && Tick >= batch.Base + batchTicks)
            {
                Flush(batch);
            }
            if (recording.CaptureReplay && !stopped && failure == null && !Holding() && Tick >= nextMinimapTick)
            {
                QueueMinimap(Tick, shed: true);
                nextMinimapTick = Tick + (ulong)ticksPerSecond * C3MatchMinimap.SampleSeconds;
            }
            if (Tick >= nextBotEventsTick)
            {
                QueueBotEvents();
                nextBotEventsTick = Tick + batchTicks;
            }
            if (!checkpointLoadQueued && startAutosave)
            {
                startAutosave = false;
                Snapshot(C3SaveKind.Auto, string.Empty, _ => { });
            }
            // An autosave still waiting for the worker stands for the next.
            else if (!checkpointLoadQueued && autosave != null && autosave.Due((double)Tick / ticksPerSecond) && Volatile.Read(ref autosavesQueued) == 0)
                Snapshot(C3SaveKind.Auto, string.Empty, _ => { });
            if (checkpointLoad is { } answered && !checkpointLoadQueued)
            {
                checkpointLoadQueued = true;
                Enqueue(autosave: false, write: _ => { }, done: () =>
                {
                    ulong? tick = null;
                    // An unreadable file answers no checkpoint; the recording goes on.
                    try
                    {
                        if (failure == null)
                        {
                            using var reader = C3MatchContainerReader.Open(recording.Path, verify: false);
                            tick = reader.AutoCheckpoint;
                        }
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException)
                    {
                        Debug.LogException(exception);
                    }
                    finally { loadedCheckpoints.Enqueue((answered, tick)); }
                });
            }
            // A checkpoint answered ends this match's writing: its client
            // continues from that checkpoint in a match of its own.
            while (loadedCheckpoints.TryDequeue(out var loaded))
            {
                if (loaded.Tick == null)
                {
                    checkpointLoad = null;
                    checkpointLoadQueued = false;
                }
                loaded.Answer(loaded.Tick);
            }
            if (!stopped && (failure != null || feedDropped)) Stop();
            Report();
            while (flushed.TryDequeue(out var answer))
            {
                transport.SendOutOfBand(answer.Requester, C3FlushRecordingCodec.Reply(answer.Answer));
            }
            remoteSaves.Poll();
        }

        // For a match without a real-time clock, such as an offline scenario
        // ticking back to back, which would otherwise outrun any worker. A
        // live match never waits for its recording.
        internal void WaitUntilWritten()
        {
            while (Volatile.Read(ref unwritten) != 0) Thread.Sleep(1);
        }

        // As WaitUntilWritten, for a match that plays on while the worker
        // writes (a console's run): it waits only while half the queue is
        // taken, so the few writes a tick queues always find room.
        internal void WaitForRoom()
        {
            while (failure == null && Volatile.Read(ref unwritten) >= Math.Max(1, recording.MaximumQueued / 2)) Thread.Sleep(1);
        }

        internal const int MaximumBufferedSlotEvents = 4096;

        // False, adding none, when the slot's events would pass the cap
        // before the worker takes them.
        internal bool RecordBotEvents(uint slot, IReadOnlyCollection<(uint Slot, ulong Tick, string Kind, string Fields)> events)
        {
            if (stopped || failure != null) return true;
            int buffered = botEventsBuffered.GetValueOrDefault(slot);
            if (buffered + events.Count > MaximumBufferedSlotEvents) return false;
            botEventsBuffered[slot] = buffered + events.Count;
            botEvents.AddRange(events);
            return true;
        }

        // A line of a bot's log, written with the bots' events.
        internal void RecordBotLog(in C3BotLogRow line)
        {
            if (!stopped && failure == null) botLog.Add(line);
        }

        // Between two writes; past it, actions wait for the next window and
        // the file says so in the log.
        internal const int MaximumBufferedActions = 1 << 16;

        private void RecordAction(C3MatchAction action)
        {
            if (stopped || failure != null) return;
            if (actions.Count >= MaximumBufferedActions)
            {
                if (!actionsShed)
                    Debug.LogWarning($"C3 replay recording to {recording.Path} leaves out actions past " +
                        $"{MaximumBufferedActions} in one write, from tick {Tick}.");
                actionsShed = true;
                return;
            }
            actions.Add((Tick, action));
        }

        // In batches, as the replay's: the queue holds a few items only.
        private void QueueBotEvents()
        {
            if (botEvents.Count == 0 && botLog.Count == 0 && actions.Count == 0 || failure != null || Holding()) return;
            var events = botEvents;
            var lines = botLog;
            var taken = actions;
            botEvents = new();
            botLog = new();
            actions = new();
            actionsShed = false;
            botEventsBuffered.Clear();
            Enqueue(writer =>
            {
                writer.AppendBotEvents(events);
                writer.AppendBotLog(lines);
                writer.AppendActions(taken);
            });
        }

        // shed: a sample the worker is too far behind for is left out; the
        // timeline's hover card reads the one before.
        private void QueueMinimap(ulong tick, bool shed)
        {
            if (shed && Behind) return;
            try
            {
                var sample = C3MatchMinimap.Capture(world, session.Bootstrap.Blueprint);
                Enqueue(writer =>
                {
                    if (IsExportingHistory(tick)) return;
                    var encoded = C3MatchMinimap.Encode(sample);
                    writer.Append(C3MatchMinimap.Entry(tick, "overlay"), encoded.Overlay);
                    writer.Append(C3MatchMinimap.Entry(tick, "fog"), encoded.Fog);
                });
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        private void Stop()
        {
            stopped = true;
            if (recording.CaptureReplay)
            {
                players.RemoveObserver(peerId);
                transport.DisconnectRecorder(peerId);
            }
        }

        // Hands a batch's bytes to the worker, which returns them to the
        // spares and brings the metadata's length and results up to the batch.
        private void Flush(Batch full)
        {
            // A held batch stays open, and goes when the hold ends.
            if (!full.Open || Holding())
            {
                return;
            }

            string name = C3ReplayFeed.BatchEntry(full.Base, batchSequence++);
            ulong first = full.Base;
            ulong last = full.LastTick;
            C3MatchMeta meta = MetaAt(last);

            (byte[] bytes, int length) = full.Take(spareBatches);
            // A replay with a gap would not play: past the cap it ends here,
            // as after a crash, and the match's saves go on. A worker that
            // keeps up always takes the batch, however large.
            long queued = Interlocked.Read(ref queuedBytes);
            if (queued > 0 && queued + length > recording.MaximumQueuedBytes)
            {
                spareBatches.Add(bytes);
                feedDropped = true;
                return;
            }

            Enqueue(bytes: length, write: writer =>
            {
                recording.BeforeEntry?.Invoke(name);
                if (pendingCheckpoint is { } checkpoint)
                {
                    if (!IsExportingHistory(checkpoint.Tick))
                    {
                        int resumeSeq = (int)writer.FeedLength;
                        writer.Append(C3ReplayFeed.CheckpointEntry(checkpoint.Tick), checkpoint.Bytes);
                        stagedCheckpoints.Add((checkpoint.Tick, resumeSeq));
                    }
                    pendingCheckpoint = null;
                }

                // Live packets commit while their value blocks compress separately.
                int seq = (int)writer.FeedLength;
                writer.Append(name, bytes.AsSpan(0, length), fast: true);
                stagedBatches.Add((seq, first, last));
                C3ReplayFeedCursor records = new(bytes, length);
                ReadOnlySpan<byte> latestScores = default;
                bool hasScores = false;
                while (records.MoveNext())
                {
                    if (records.Kind == C3ReplayRecordKind.StatisticsState) MergeStatistics(records.Payload);
                    if (records.Kind != C3ReplayRecordKind.PlayerScores) continue;
                    latestScores = records.Payload;
                    hasScores = true;
                }
                if (hasScores) scores = latestScores.ToArray();
                WriteMeta(writer, meta);
                if (statistics.Count != 0 && !IsExportingHistory(last))
                    writer.WriteStatistics(last, statistics.ToDictionary(row => row.Key, row => row.Value.Encode()));
                FollowCheckpoints(bytes, length);
            }, done: () => spareBatches.Add(bytes));
        }

        private bool Behind => Volatile.Read(ref unwritten) > recording.MaximumQueued;

        // A slot's records that do not merge cost its statistics, not the
        // recording.
        private void MergeStatistics(ReadOnlySpan<byte> payload)
        {
            uint slot = C3StatisticsCodec.Slot(payload);
            if (statisticsFailed.Contains(slot)) return;
            try
            {
                if (!statistics.TryGetValue(slot, out C3StatisticsAccumulator accumulated))
                    statistics.Add(slot, accumulated = new C3StatisticsAccumulator());
                accumulated.Apply(payload);
            }
            catch (Exception exception) when (exception is InvalidDataException or C3WireFormatException)
            {
                statistics.Remove(slot);
                statisticsFailed.Add(slot);
                Debug.LogWarning($"C3 replay recording to {recording.Path} keeps no statistics for slot {slot}: {exception.Message}");
            }
        }

        private void FollowCheckpoints(byte[] bytes, int length)
        {
            if (compactor == null) return;
            try
            {
                compactor.Add(bytes, length);
                if (compactor.Tick < nextCheckpointTick) return;
                pendingCheckpoint = (compactor.Tick, compactor.Checkpoint().ToArray());
                nextCheckpointTick = compactor.Tick + (ulong)ticksPerSecond * (ulong)checkpointSeconds;
            }
            catch (Exception exception) when (exception is InvalidDataException or C3WireFormatException)
            {
                Debug.LogWarning($"C3 replay recording to {recording.Path} keeps no more checkpoints: {exception.Message}");
                compactor.Dispose();
                compactor = null;
            }
        }

        // Queues a write; `done` runs after it whether or not it ran. The
        // queue takes every write: a live match never waits for its worker.
        private void Enqueue(Action<C3MatchContainerWriter> write, Action? done = null, long bytes = 0,
            bool autosave = false)
        {
            if (failure != null)
            {
                done?.Invoke();
                return;
            }

            Interlocked.Increment(ref unwritten);
            Interlocked.Add(ref queuedBytes, bytes);
            if (autosave) Interlocked.Increment(ref autosavesQueued);
            work.Add(new Entry(write, done, bytes, autosave));
        }

        // Queues the move into the file `name` gives beside this one, between
        // two of the worker's transactions; `switched` runs once the match
        // goes on in it. A move that fails leaves the match in its file.
        private void EnqueueSwitch(string name, Action switched)
        {
            if (failure != null) return;
            Interlocked.Increment(ref unwritten);
            work.Add(new Entry(_ => { }, null, 0, false, writer =>
            {
                C3MatchContainerWriter next = SwitchFile(writer, name);
                switched();
                return next;
            }));
        }

        // The match's file so far becomes the start of the new one, which
        // must not exist yet: the host's process sets aside a file the save
        // replaces, so a server only ever adds files beside its own. The old
        // file closes at its save, without the autosaves after it, which the
        // new file holds; one no save kept, the temporary recording, goes.
        // Nothing writes it again.
        private C3MatchContainerWriter SwitchFile(C3MatchContainerWriter current, string name)
        {
            string from = System.IO.Path.GetFullPath(recording.Path);
            string to = System.IO.Path.GetFullPath(C3MatchFiles.SavedPath(name, System.IO.Path.GetDirectoryName(from)!));
            if (C3MatchFiles.SamePath(from, to)) return current;
            if (HasExports()) throw new IOException("The match file is being sent; it goes on in no other file now.");
            C3MatchFiles.Branch(from, to);
            C3MatchContainerWriter next;
            try
            {
                next = new C3MatchContainerWriter(to, resume: true, migrations: recording.Migrations);
            }
            catch
            {
                C3MatchFiles.Delete(to);
                throw;
            }

            bool saved = true;
            try
            {
                packing?.Finish(current, publish: false);
                // A continued match that never played leaves its file as it was.
                if (pendingCut == null) saved = current.DropAutosavesAfterSave(IsLocalCopyTick);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"C3 left {from} for {to} without finishing it: {exception.Message}");
            }
            finally
            {
                try
                {
                    if (pendingCut != null) current.Abandon();
                    else current.Dispose();
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"C3 could not close {from}: {exception.Message}");
                }
            }
            C3MatchFiles.Closed(from);
            C3MatchFiles.Refresh(from);
            if (!saved)
            {
                try
                {
                    if (C3MatchFiles.DeleteUnsaved(from)) Debug.Log($"C3 deleted the temporary recording {from}.");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Debug.LogWarning($"C3 keeps the temporary recording {from}: {exception.Message}");
                }
            }
            recording.Path = to;
            C3MatchFiles.Opened(to);
            spectatorView?.MoveTo(to);
            SyncSpectatorView(next);
            Debug.Log($"C3 records the match on in {to}; {from} stays at its save.");
            return next;
        }

        // The worker writes what waits in one transaction: one commit and
        // one metadata checkpoint for the lot, however far behind it fell.
        // A failed write rolls back the entries it was written with.
        // Whatever ends the worker, its close completes.
        private void Write()
        {
            try
            {
                WriteAll();
            }
            finally
            {
                written.TrySetResult(true);
            }
        }

        private void WriteAll()
        {
            UnityEngine.Profiling.Profiler.BeginThreadProfiling("C3", "Replay Recorder");
            C3MatchContainerWriter? writer = null;
            packing = recording.CaptureReplay ? new C3ReplayPacking(ticksPerSecond, recording.CheckpointSeconds) : null;
            C3MatchFiles.Opened(recording.Path);
            try
            {
                if (recording.Resumes) writer = Resume();
                else writer = new C3MatchContainerWriter(recording.Path, initialMeta, recording: true);
            }
            catch (Exception exception)
            {
                failure = exception;
                writer?.Abandon();
                writer = null;
            }

            var group = new List<Entry>(MaximumGroup);
            // A move to another file runs alone, between transactions.
            Entry? carried = null;
            while (carried != null || work.TryTake(out carried, Timeout.Infinite))
            {
                Entry first = carried;
                carried = null;
                if (first.Switch != null)
                {
                    try
                    {
                        if (failure == null && writer != null) writer = first.Switch(writer);
                    }
                    catch (Exception exception)
                    {
                        Debug.LogWarning($"C3 records the match on in {recording.Path}: it could not go on in another file: {exception.Message}");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref unwritten);
                    }
                    continue;
                }
                group.Add(first);
                while (group.Count < MaximumGroup && work.TryTake(out Entry next))
                {
                    if (next.Switch != null)
                    {
                        carried = next;
                        break;
                    }
                    group.Add(next);
                }
                try
                {
                    if (failure == null && writer != null)
                    {
                        stagedCheckpoints.Clear();
                        stagedBatches.Clear();
                        syncSpectatorViewAfterCommit = false;
                        writer.Transaction(file =>
                        {
                            CutPending(file);
                            foreach (Entry entry in group) entry.Write(file);
                        });
                        if (spectatorView != null)
                        {
                            if (syncSpectatorViewAfterCommit) SyncSpectatorView(writer);
                            else if (stagedCheckpoints.Count != 0 || stagedBatches.Count != 0)
                                spectatorView.Publish(stagedCheckpoints, stagedBatches);
                            else if (!spectatorView.IsReady)
                                spectatorView.MarkReady();
                        }
                        // Packing replaces payloads in place and thins replay
                        // checkpoints. Published rows stay stable during export.
                        if (!HasExports() && packing?.Pump(writer) == true) SyncSpectatorView(writer);
                    }
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                }
                finally
                {
                    foreach (Entry entry in group)
                    {
                        try { entry.Done?.Invoke(); }
                        catch (Exception exception) { failure ??= exception; }
                        Interlocked.Add(ref queuedBytes, -entry.Bytes);
                        if (entry.Autosave) Interlocked.Decrement(ref autosavesQueued);
                        Interlocked.Decrement(ref unwritten);
                    }
                    group.Clear();
                }
            }

            try
            {
                // Preparation completes as the queue drains. Export cleanup
                // still needs the writer and its WAL after those answers.
                exportShutdown.GetAwaiter().GetResult();
                if (writer != null) packing?.Finish(writer, publish: failure == null && !feedDropped && pendingCut == null);
                // A continued match that never played leaves its file as it
                // was; a replay that ended early reads as after a crash.
                if (pendingCut != null) writer?.Abandon();
                else if (failure == null && !feedDropped)
                {
                    writer?.Dispose();
                }
                else
                {
                    writer?.Abandon();
                }
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
            finally
            {
                compactor?.Dispose();
                UnityEngine.Profiling.Profiler.EndThreadProfiling();
                C3MatchFiles.Closed(recording.Path);
                C3MatchFiles.Refresh(recording.Path);
            }
        }

        private sealed class Entry
        {
            public Entry(Action<C3MatchContainerWriter> write, Action? done, long bytes, bool autosave,
                Func<C3MatchContainerWriter, C3MatchContainerWriter>? @switch = null)
            {
                Write = write;
                Done = done;
                Bytes = bytes;
                Autosave = autosave;
                Switch = @switch;
            }

            // Moves the recording to another file: the writer it goes on with.
            public Func<C3MatchContainerWriter, C3MatchContainerWriter>? Switch { get; }

            public Action<C3MatchContainerWriter> Write { get; }
            public Action? Done { get; }
            public long Bytes { get; }
            public bool Autosave { get; }
        }

        // Opens the file the match continues from. The first write cuts it
        // back to the continued snapshot (CutPending), and its replay goes on
        // from there.
        private C3MatchContainerWriter Resume()
        {
            ulong tick = recording.ContinuedTick ??
                throw new InvalidOperationException("A match file goes on only from a continued snapshot.");
            var writer = new C3MatchContainerWriter(recording.Path, resume: true, migrations: recording.Migrations);
            try
            {
                C3MatchMeta existing = writer.Meta;
                startNewReplay = recording.CaptureReplay && !existing.Has(C3ReplayFeed.Section);
                matchName = existing.name;
                startedAt = existing.date;
                fileKind = existing.kind;
                // The continued match's records merge into the totals it had.
                foreach (byte[] payload in writer.ReadStatistics(tick).Values) MergeStatistics(payload);
                pendingCut = tick;
                if (spectatorView != null) SyncSpectatorView(writer);
                return writer;
            }
            catch
            {
                writer.Abandon();
                throw;
            }
        }

        private void SyncSpectatorView(C3MatchContainerWriter writer)
        {
            if (spectatorView == null) return;
            var checkpoints = new List<(ulong Tick, int ResumeSeq)>();
            var batches = new List<(int Seq, ulong FirstTick, ulong LastTick)>();
            writer.Database.Scan("SELECT tick,resume_seq FROM replay_checkpoints ORDER BY tick", row =>
                checkpoints.Add((checked((ulong)row.GetInt64(0)), checked((int)row.GetInt64(1)))));
            writer.Database.Scan("SELECT seq,first_tick FROM replay_feed ORDER BY seq", row =>
            {
                ulong first = checked((ulong)row.GetInt64(1));
                batches.Add((checked((int)row.GetInt64(0)), first, first));
            });
            spectatorView.Replace(checkpoints, batches);
        }

        // The cut and the metadata of the match as it continues, with no
        // results or totals from the cut-off future, in the transaction of
        // the first write.
        private void CutPending(C3MatchContainerWriter writer)
        {
            if (pendingCut is not { } tick) return;
            writer.CutAfter(checked((long)tick));
            if (startNewReplay)
            {
                writer.ClearReplay();
                writer.Append(C3ReplayFeed.LayoutsEntry, C3WireLayoutTable.Write(C3WireLayouts.Current));
                startNewReplay = false;
            }
            writer.WriteSids(match.Table());
            pendingCut = null;
            syncSpectatorViewAfterCommit = true;
            C3MatchMeta meta = initialMeta.Clone();
            meta.gameSeconds = (double)tick / ticksPerSecond;
            WriteMeta(writer, meta);
        }

        private void Named(C3MatchMeta meta)
        {
            meta.name = matchName;
            if (startedAt != null) meta.date = startedAt;
            if (fileKind != null) meta.kind = fileKind;
        }

        // A feed batch in the making.
        private sealed class Batch
        {
            private const int InitialBytes = 256 * 1024;
            private byte[] bytes = new byte[InitialBytes];
            private int length;

            public bool Open { get; private set; }
            public ulong Base { get; private set; }
            public ulong LastTick { get; private set; }

            public void Append(ulong tick, C3ReplayRecordKind kind, ReadOnlySpan<byte> payload)
            {
                if (!Open)
                {
                    Open = true;
                    Base = LastTick = tick;
                    C3ReplayFeed.WriteVarUInt(ref bytes, ref length, tick);
                }

                C3ReplayFeed.WriteRecord(ref bytes, ref length, tick - LastTick, kind, payload);
                LastTick = tick;
            }

            // The bytes go to their new owner; the batch starts empty, in a
            // spare buffer if one came back.
            public (byte[] Bytes, int Length) Take(ConcurrentBag<byte[]> spares)
            {
                (byte[], int) taken = (bytes, length);
                bytes = spares.TryTake(out byte[] spare) ? spare : new byte[InitialBytes];
                length = 0;
                Open = false;
                return taken;
            }
        }

        // The metadata once the feed reached this tick: its length and the
        // results so far.
        private C3MatchMeta MetaAt(ulong lastTick)
        {
            C3MatchMeta meta = Meta();
            meta.gameSeconds = (double)lastTick / ticksPerSecond;
            IReadOnlyList<C3PlayerResultEntry> results =
                world.GetExistingSystemManaged<C3MatchResultSystem>().Results;
            foreach (C3MatchFilePlayer player in meta.players)
            {
                player.result = C3PlayerResults.Of(results, new PlayerSlotId((uint)player.slot));
            }
            return meta;
        }

        private C3MatchMeta Meta()
        {
            CanonicalWorldBlueprint blueprint = session.Bootstrap.Blueprint;
            C3RosterView roster = players.Roster;
            List<C3MatchFilePlayer> entries = new();
            foreach (WorldParticipant participant in blueprint.Participants)
            {
                if (C3MatchRoster.IsNeutral(participant))
                {
                    continue;
                }

                string name = participant.DisplayName;
                bool controlled = false;
                foreach (C3RosterPlayer controller in roster.ControllersOf(participant.SlotId))
                {
                    name = controller.Name;
                    controlled = true;
                    break;
                }

                C3RosterCountry? bot = null;
                foreach (C3RosterCountry country in roster.Countries)
                    if (!controlled && country.Slot == participant.SlotId && country.Bot != null) bot = country;
                if (bot is { NameKey: { } key }) name = C3Bot.C3BotPlayerNames.English(key);
                else if (bot is { } typed && C3Bot.C3BotPlayerNames.IsRecordKey(name)) name = typed.Bot!.Name;

                entries.Add(new C3MatchFilePlayer
                {
                    slot = (int)participant.SlotId.Value,
                    name = name,
                    nameKey = bot?.NameKey ?? string.Empty,
                    bot = bot?.Bot!.Name ?? string.Empty,
                    botKey = bot?.Bot!.Key ?? string.Empty,
                    botAddon = bot?.Bot!.Addon ?? string.Empty,
                    country = participant.CountrySid,
                    color = participant.Color,
                    team = participant.Team
                });
            }

            C3MatchMeta meta = new()
            {
                reportMatchId = reportMatchId?.ToString("D") ?? string.Empty,
                sections = recording.CaptureReplay ? new[] { C3ReplayFeed.Section } : Array.Empty<string>(),
                build = C3Build.Commit,
               
                date = started.ToString("o", CultureInfo.InvariantCulture),
                map = new C3MatchMap
                {
                    name = recording.World?.Name ?? string.Empty,
                    width = blueprint.Terrain.Width,
                    height = blueprint.Terrain.Height
                },
                players = entries.ToArray(),
                humans = roster.Players.Count(player => player.Kind == C3PlayerKind.Human),
                setup = recording.Setup,
                mapLabels = recording.MapLabels,
                cheats = session.Bootstrap.StartRules.Cheats,
                // An authoring server writes a map (C3MatchImport), no match.
                played = !session.Options.Map.Authoring,
                addons = session.Bootstrap.StartRules.Addons.Count == 0
                    ? Array.Empty<C3MatchAddon>()
                    : C3MatchAddons.Requirements(session.Options.Install?.Addons ?? throw new InvalidOperationException(
                            "A server whose match loads addons records them from its installation."),
                        session.Bootstrap.StartRules.Addons),
                ticksPerSecond = ticksPerSecond
            };
            return meta;
        }

        private void WriteMeta(C3MatchContainerWriter writer, C3MatchMeta meta)
        {
            // The match's metadata is rebuilt with each batch; the file is
            // still dated by its last save.
            meta.savedAt = writer.Meta.savedAt;
            Named(meta);
            WriteScores(meta);
            writer.WriteMeta(meta);
        }

        private void WriteScores(C3MatchMeta meta)
        {
            if (scores == null) return;
            C3WireReader reader = new(scores);
            C3PlayerScores decoded = C3PlayerScoresState.Read(ref reader);
            foreach (C3MatchFilePlayer player in meta.players)
                if (decoded.Values.TryGetValue((uint)player.slot, out int score)) player.score = score;
        }
    }
}
