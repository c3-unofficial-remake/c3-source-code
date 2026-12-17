// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace C3World
{
    // One open replay owns this disposable cache. Only its worker follows
    // the feed, from the file's last stored checkpoint (or its start) on:
    // the stretch a crashed recording or a mid-match copy holds no stored
    // checkpoints for. Compressed checkpoints live on disk, outside the
    // match file.
    internal sealed class C3ReplayCheckpointCache : IDisposable
    {
        private readonly C3MatchContainerReader archive;
        private readonly IReadOnlyList<string> batches;
        private readonly C3WireOlderLayouts? older;
        // Where checkpoints spill: the process's working files (C3UserData.Working).
        private readonly string working;
        private readonly (string Name, ulong Tick, int NextBatch)? seed;
        private readonly ulong interval;
        private readonly object gate = new();
        private readonly object disk = new();
        private readonly CancellationTokenSource cancellation = new();
        private readonly List<Checkpoint> checkpoints = new();
        private TaskCompletionSource<bool> progress = NewProgress();
        // The feed's ticks are not all its servers' (C3ReplayCompactor.ServerClock).
        private readonly bool serverClock;
        private FileStream? file;
        private ulong followedTick;
        private bool finished;

        private C3ReplayCheckpointCache(C3MatchContainerReader archive, IReadOnlyList<string> batches,
            ushort ticksPerSecond, int checkpointSeconds, (string Name, ulong Tick, int NextBatch)? seed,
            string working, C3WireOlderLayouts? older = null, bool serverClock = false)
        {
            this.serverClock = serverClock;
            this.working = working;
            this.archive = archive;
            this.batches = batches;
            this.older = older;
            this.seed = seed;
            followedTick = seed?.Tick ?? 0;
            interval = (ulong)ticksPerSecond * (ulong)Math.Max(1, checkpointSeconds);
        }

        // Rebuilds the recording's checkpoints from here, on a worker.
        internal static C3ReplayCheckpointCache Start(C3MatchContainerReader archive, IReadOnlyList<string> batches, ushort ticksPerSecond, int checkpointSeconds, (string Name, ulong Tick, int NextBatch)? seed, string working, C3WireOlderLayouts? older = null,
            bool serverClock = false)
        {
            var started = new C3ReplayCheckpointCache(archive, batches, ticksPerSecond, checkpointSeconds, seed, working, older,
                serverClock);
            try
            {
                started.Begin();
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        private void Begin()
        {
            Completion = Task.Run(Rebuild);
        }

        internal Task Completion { get; private set; } = Task.CompletedTask;
        internal ulong FollowedTick
        {
            get { lock (gate) return followedTick; }
        }
        internal IReadOnlyList<ulong> Ticks
        {
            get { lock (gate) return checkpoints.Select(checkpoint => checkpoint.Tick).ToArray(); }
        }

        // The latest checkpoint at or before target that Read would return
        // without waiting, if the rebuild has followed the feed that far.
        internal ulong? Ready(ulong target)
        {
            lock (gate)
            {
                if (finished ? !Completion.IsCompletedSuccessfully : followedTick < target) return null;
                return checkpoints.LastOrDefault(checkpoint => checkpoint.Tick <= target)?.Tick;
            }
        }

        private static TaskCompletionSource<bool> NewProgress() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private void Rebuild()
        {
            try
            {
                using C3ReplayCompactor compactor = new() { ServerClock = serverClock };
                using Compressor compressor = new(3);
                compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
                ulong next = interval;
                int first = 0;
                if (seed is { } stored)
                {
                    byte[] checkpoint = C3ReplayFeed.Current(archive.Read(stored.Name), older);
                    compactor.Add(checkpoint, checkpoint.Length, cancellation.Token);
                    next = stored.Tick + interval;
                    first = stored.NextBatch;
                }
                for (int index = first; index < batches.Count; index++)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    byte[] batch = C3ReplayFeed.Current(archive.Read(batches[index]), older);
                    compactor.Add(batch, batch.Length, cancellation.Token);
                    // A checkpoint needs a real continuation, just as a stored
                    // one does. Equal-tick batches keep their exact sequence.
                    if (compactor.Tick >= next && index + 1 < batches.Count)
                    {
                        ReadOnlySpan<byte> raw = compactor.Checkpoint();
                        if (raw.Length > C3MatchDatabase.MaximumBlobBytes)
                            throw new InvalidDataException("The rebuilt replay checkpoint exceeds its size limit.");
                        byte[] compressed = compressor.Wrap(raw).ToArray();
                        Checkpoint checkpoint;
                        lock (disk)
                        {
                            // In this process's working folder, which the next start
                            // sweeps if a crash leaves the file behind.
                            if (file == null)
                            {
                                Directory.CreateDirectory(working);
                                file = new FileStream(Path.Combine(working,
                                        "replay-checkpoints-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew,
                                    FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
                            }
                            file.Position = file.Length;
                            checkpoint = new Checkpoint(compactor.Tick, index + 1, file.Position, compressed.Length, raw.Length);
                            file.Write(compressed, 0, compressed.Length);
                        }
                        lock (gate)
                        {
                            checkpoints.Add(checkpoint);
                        }
                        while (next <= compactor.Tick) next += interval;
                    }
                    lock (gate)
                    {
                        followedTick = compactor.Tick;
                        progress.TrySetResult(true);
                        progress = NewProgress();
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    finished = true;
                    progress.TrySetResult(true);
                }
            }
        }

        // Called by a seek's worker. No polling, decompression, compaction or
        // waiting runs on Unity's thread. A failed rebuild fails the seek
        // before it can touch the displayed replica.
        internal async Task<(byte[]? Bytes, int NextBatch)> Read(ulong target)
        {
            Checkpoint? selected;
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                Task wait;
                lock (gate)
                {
                    if (followedTick >= target || finished)
                    {
                        selected = checkpoints.LastOrDefault(checkpoint => checkpoint.Tick <= target);
                        break;
                    }
                    wait = progress.Task;
                }
                await wait.ConfigureAwait(false);
            }
            // The final progress notification precedes Task's fault state.
            // Await completion if we consumed the whole feed.
            bool atEnd;
            lock (gate) atEnd = finished;
            if (atEnd) await Completion.ConfigureAwait(false);
            if (selected == null) return (null, 0);
            byte[] compressed = new byte[selected.CompressedSize];
            lock (disk)
            {
                file!.Position = selected.Offset;
                int read = 0;
                while (read < compressed.Length)
                {
                    int count = file.Read(compressed, read, compressed.Length - read);
                    if (count == 0) throw new EndOfStreamException("The replay checkpoint cache is truncated.");
                    read += count;
                }
            }
            using Decompressor decompressor = C3MatchContainer.NewDecompressor();
            return (C3MatchContainer.Inflate(decompressor, compressed, selected.RawSize), selected.NextBatch);
        }

        internal void Cancel()
        {
            cancellation.Cancel();
            lock (gate) progress.TrySetResult(true);
        }

        // The playback disposes this only after rebuild and seek tasks end.
        public void Dispose()
        {
            file?.Dispose();
            cancellation.Dispose();
        }

        private sealed class Checkpoint
        {
            internal Checkpoint(ulong tick, int nextBatch, long offset, int compressedSize, int rawSize)
            {
                Tick = tick;
                NextBatch = nextBatch;
                Offset = offset;
                CompressedSize = compressedSize;
                RawSize = rawSize;
            }
            internal ulong Tick { get; }
            internal int NextBatch { get; }
            internal long Offset { get; }
            internal int CompressedSize { get; }
            internal int RawSize { get; }
        }
    }
}
