// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace C3Net
{
    // What a transfer carries; a receiver takes one kind.
    internal enum C3TransferKind : byte
    {
        ReplicaBootstrap = 1,
        MatchWorld = 2,
        Save = 3,
        RoomPreview = 4,
        // A room's common addon, its folder packed (C3AddonNeeds.Pack).
        Addon = 5,
        // One delayed spectator stream chunk (bootstrap, checkpoint or batch).
        SpectatorChunk = 6,
        MatchExport = 7
    }

    public delegate void C3TransferHandler(int peerId, ReadOnlySpan<byte> message);

    // A transport's bulk lane, by peer: the match connection's transfer lane.
    public interface IC3TransferLane
    {
        // Hands a transfer message to the peer; a paced one waits, false,
        // while the connection's pacer has no room for it.
        bool SendTransfer(int peerId, byte[] message, int length, bool paced);

        event C3TransferHandler? TransferReceived;
    }

    // One blob sent whole on a bulk lane: its start
    // (kind and size), then reliable parts the link orders and retransmits,
    // and the receiver's done once it has them all. A lane is reliable and
    // ordered between two ends of one build, so no hash checks the copy.
    // Every message carries the transfer id, so what is left of an earlier
    // transfer is ignored.
    internal static class C3Transfer
    {
        public const int ChunkBytes = 16 * 1024;
        public const byte Start = 1;
        public const byte Part = 2;
        public const byte Done = 3;
        public const byte Finish = 4;
        public const byte Abort = 5;
        public const long UnknownSize = -1;
        // Message kind and transfer id.
        public const int HeaderBytes = 1 + sizeof(uint);
        public const int StartBytes = HeaderBytes + 1 + sizeof(long);

        public static byte[] StartMessage(uint transfer, C3TransferKind kind, long size)
        {
            byte[] message = new byte[StartBytes];
            WriteHeader(message, Start, transfer);
            message[HeaderBytes] = (byte)kind;
            BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(HeaderBytes + 1), size);
            return message;
        }

        public static void WriteHeader(byte[] message, byte kind, uint transfer)
        {
            message[0] = kind;
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(1), transfer);
        }

        public static bool TryReadHeader(ReadOnlySpan<byte> message, out byte kind, out uint transfer)
        {
            kind = 0;
            transfer = 0;
            if (message.Length < HeaderBytes) return false;
            kind = message[0];
            transfer = BinaryPrimitives.ReadUInt32LittleEndian(message[1..]);
            return true;
        }
    }

    // Sends one blob whole: as much as `send` takes now, the rest on later
    // updates. The stream is the owner's.
    //
    // A chunk goes only while the lane's pacer has room for it, so the blob
    // never waits in the link ahead of anything else. A lobby connection has
    // no pacer of its own: OnLink paces it while the blob is on its way and
    // gives it back its default bounds once the receiver says it is done, or
    // the owner stops it (Stop).
    internal sealed class C3TransferSender
    {
        // A read can traverse a SQLite overflow chain. Amortize that work
        // across paced chunks, with the database closed between bursts.
        private const int StreamBurstBytes = 448 * 1024;
        private readonly uint transfer;
        private readonly C3TransferKind kind;
        private readonly Stream stream;
        private readonly long size;
        private readonly Func<byte[], int, bool> send;
        private readonly C3SendPacer? ownPacer;
        private readonly long streamLimit;
        private readonly byte[] buffer = new byte[C3Transfer.HeaderBytes + C3Transfer.ChunkBytes];
        private readonly byte[]? streamBuffer;
        private Task<int>? reading;
        private int streamOffset;
        private int streamCount;
        private int pending;
        private bool started;
        private bool stopped;
        private Task releasing = Task.CompletedTask;
        // For the log lines.
        private long startedAt;
        private long doneAt;
        private int chunks;

        public C3TransferSender(uint transfer, C3TransferKind kind, Stream stream, long size,
            Func<byte[], int, bool> send) : this(transfer, kind, stream, size, send, null)
        {
        }

        private C3TransferSender(uint transfer, C3TransferKind kind, Stream stream, long size,
            Func<byte[], int, bool> send, C3SendPacer? ownPacer, long streamLimit = 0)
        {
            this.transfer = transfer;
            this.kind = kind;
            this.stream = stream;
            this.size = size;
            this.send = send;
            this.ownPacer = ownPacer;
            this.streamLimit = streamLimit;
            if (size == C3Transfer.UnknownSize) streamBuffer = new byte[StreamBurstBytes];
        }

        // Owns the stream. A read runs only when the previous chunk fits on
        // the lane, and never holds up the thread pumping the connection.
        public static C3TransferSender Streaming(uint transfer, C3TransferKind kind, Stream stream, long maximumBytes,
            Func<byte[], int, bool> send) =>
            new(transfer, kind, stream, C3Transfer.UnknownSize, send, null, maximumBytes);

        // On a link connection's lane, paced by a pacer of its own.
        public static C3TransferSender OnLink(IC3NetworkLink link, uint connection, int lane, uint transfer,
            C3TransferKind kind, Stream stream, long size)
        {
            C3SendPacer pacer = new(link, connection);
            return new C3TransferSender(transfer, kind, stream, size, (message, length) =>
            {
                if (!pacer.TryReserve(length) || !link.Send(connection, lane, true, message, length)) return false;
                pacer.Sent(length);
                return true;
            }, pacer);
        }

        // A receiver that never says done (lost, or it gave up) leaves the
        // connection its own rate after this. Tests shorten it.
        internal TimeSpan DoneTimeout { get; set; } = TimeSpan.FromSeconds(30);

        public long Sent { get; private set; }

        // A lower bound on acknowledged payload: subtract the whole link's
        // outstanding reliable bytes, including other lanes and headers.
        // Never count bytes merely handed to the link as delivered.
        public long Confirmed { get; private set; }

        // Every message is handed to the lane.
        public bool Done { get; private set; }

        // The receiver took the whole blob (Acknowledge).
        public bool Delivered { get; private set; }

        public void Update()
        {
            if (stopped) return;
            if (startedAt == 0) startedAt = Stopwatch.GetTimestamp();
            // Its own pacer goes on following the link until the receiver
            // is done.
            ownPacer?.Update();
            if (ownPacer?.OutstandingReliableBytes is { } outstanding)
                Confirmed = Math.Max(Confirmed, Sent - outstanding);
            if (Done)
            {
                if (Stopwatch.GetTimestamp() - doneAt > DoneTimeout.TotalSeconds * Stopwatch.Frequency) Stop();
                return;
            }

            if (!started)
            {
                byte[] start = C3Transfer.StartMessage(transfer, kind, size);
                if (!send(start, start.Length)) return;
                started = true;
            }

            if (size == C3Transfer.UnknownSize)
            {
                SendStreamChunk();
                return;
            }

            while (Sent < size)
            {
                if (pending == 0)
                {
                    int count = (int)Math.Min(C3Transfer.ChunkBytes, size - Sent);
                    stream.Seek(Sent, SeekOrigin.Begin);
                    int read = 0;
                    while (read < count)
                    {
                        int got = stream.Read(buffer, C3Transfer.HeaderBytes + read, count - read);
                        if (got == 0) throw new IOException("The file is shorter than its size.");
                        read += got;
                    }

                    C3Transfer.WriteHeader(buffer, C3Transfer.Part, transfer);
                    pending = C3Transfer.HeaderBytes + count;
                }

                if (!send(buffer, pending)) return;
                Sent += pending - C3Transfer.HeaderBytes;
                chunks++;
                pending = 0;
            }

            Done = true;
            doneAt = Stopwatch.GetTimestamp();
        }

        private void SendStreamChunk()
        {
            if (streamOffset == streamCount && pending == 0)
            {
                if (reading == null)
                {
                    ReadStreamBurst();
                    return;
                }
                if (!reading.IsCompleted) return;
                streamCount = reading.GetAwaiter().GetResult();
                streamOffset = 0;
                reading = null;
                if (streamCount > streamLimit - Sent) throw new IOException("The transfer exceeds its size limit.");
                if (streamCount == 0)
                {
                    C3Transfer.WriteHeader(buffer, C3Transfer.Finish, transfer);
                    pending = C3Transfer.HeaderBytes;
                }
            }

            if (pending == C3Transfer.HeaderBytes)
            {
                if (send(buffer, pending))
                {
                    Done = true;
                    doneAt = Stopwatch.GetTimestamp();
                    pending = 0;
                }
                return;
            }

            while (streamOffset < streamCount)
            {
                int count = Math.Min(C3Transfer.ChunkBytes, streamCount - streamOffset);
                C3Transfer.WriteHeader(buffer, C3Transfer.Part, transfer);
                Buffer.BlockCopy(streamBuffer!, streamOffset, buffer, C3Transfer.HeaderBytes, count);
                if (!send(buffer, C3Transfer.HeaderBytes + count)) return;
                streamOffset += count;
                Sent += count;
                chunks++;
            }
            ReadStreamBurst();
        }

        private void ReadStreamBurst() =>
            reading = Task.Run(() => stream.Read(streamBuffer!, 0, streamBuffer!.Length));

        // A message from the receiver: its done ends the transfer.
        public void Acknowledge(ReadOnlySpan<byte> message)
        {
            if (Delivered || !C3Transfer.TryReadHeader(message, out byte type, out uint id) ||
                type != C3Transfer.Done || id != transfer || !Done)
                return;
            Delivered = true;
            Confirmed = Sent;
            double milliseconds = (Stopwatch.GetTimestamp() - startedAt) * 1000.0 / Stopwatch.Frequency;
            UnityEngine.Debug.Log(FormattableString.Invariant(
                $"C3 transfer {transfer} ({kind}): delivered {Sent / 1e6:0.00} MB in {chunks} chunks over {milliseconds:0} ms ({Sent / 1e3 / Math.Max(milliseconds, 1):0.00} MB/s)."));
            Stop();
        }

        // The owner is done with it: whatever is still on its way goes at
        // the connection's own rate.
        public void Stop()
        {
            if (stopped) return;
            stopped = true;
            ownPacer?.Release();
            if (size == C3Transfer.UnknownSize) releasing = DisposeStream();
        }

        internal Task StopAsync()
        {
            Stop();
            return releasing;
        }

        private async Task DisposeStream()
        {
            try
            {
                if (reading != null) await reading.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The owner reports read errors while the transfer is active.
            }
            finally
            {
                await Task.Run(stream.Dispose).ConfigureAwait(false);
            }
        }
    }

    // What arrived whole: its bytes or the path of its file.
    internal readonly struct C3TransferArrival
    {
        public C3TransferArrival(byte[]? bytes, string? path)
        {
            Bytes = bytes;
            Path = path;
        }

        public byte[]? Bytes { get; }
        public string? Path { get; }
    }

    // Takes one blob of its kind at a time, into memory or, given a
    // directory, a working file there, renamed to `extension` once whole.
    // Its size is checked against the bound, and against what was asked
    // for, before anything is allocated. Asked for (Want with an ask), it
    // names a fresh transfer id; a malformed copy, or nothing arriving for
    // StallTimeout (Update), asks again, up to `asks` asks in
    // all; then it fails. Unasked, it takes the first offer of its kind, fails
    // once that stalls, and fails on another offer after it arrived.
    internal sealed class C3TransferReceiver : IDisposable
    {
        // Tests shorten it.
        internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

        // Transfer ids are unique in the process: a receiver made for a new
        // pick never takes an earlier one's messages.
        [C3Runtime.C3ProcessShared("a process-unique id source, on purpose")]
        private static int lastTransfer;

        private readonly C3TransferKind kind;
        private readonly long maximumBytes;
        private readonly int asks;
        private readonly Func<byte[], int, bool> reply;
        private readonly string? directory;
        private readonly string extension;
        private readonly bool streaming;
        private bool wanting;
        private Action<uint>? ask;
        private long wantedSize;
        private int asked;
        private bool started;
        // Unasked, its offer arrived.
        private bool took;
        private long movedAt;
        private byte[]? memory;
        private FileStream? part;
        private string? partPath;
        // For the log line once it arrived: when it was wanted or last asked
        // for, when it started, and the main thread's time storing it.
        private long askedAt;
        private long firstAt;
        private long storing;
        private int chunks;

        // reply: a message back to the sender, on the lane the blob comes on.
        public C3TransferReceiver(C3TransferKind kind, long maximumBytes, int asks, Func<byte[], int, bool> reply,
            string? directory = null, string extension = ".part", bool streaming = false)
        {
            if (streaming && directory == null) throw new ArgumentException("A streaming transfer needs a file.");
            this.kind = kind;
            this.maximumBytes = maximumBytes;
            this.asks = asks;
            this.reply = reply;
            this.directory = directory;
            this.extension = extension;
            this.streaming = streaming;
        }

        public long Received { get; private set; }

        // The announced size; 0 until the blob starts.
        public long Size { get; private set; }

        // The transfer id of the current ask, or of the offer taken.
        public uint Transfer { get; private set; }

        // Why the blob did not arrive, once it gave up; null otherwise.
        public string? Failure { get; private set; }

        // Wants a blob: asked for with `ask` (the transfer id it must carry),
        // or, without, the first offered. A size given must match.
        public void Want(Action<uint>? asking, long size = -1)
        {
            Cancel();
            wanting = true;
            ask = asking;
            wantedSize = size;
            took = false;
            asked = 0;
            askedAt = Stopwatch.GetTimestamp();
            if (ask != null) Ask();
        }

        // Stops wanting the blob; what arrived of it goes.
        public void Cancel()
        {
            wanting = false;
            Failure = null;
            DropPart();
        }

        // Asks again for a blob that stopped coming.
        public void Update()
        {
            if (!wanting || Failure != null || (ask == null && !started)) return;
            if (Stopwatch.GetTimestamp() - movedAt > StallTimeout.TotalSeconds * Stopwatch.Frequency)
                Retry("nothing arrived for a while");
        }

        // The blob once it arrived whole; null meanwhile.
        // Messages of other transfers are ignored.
        public C3TransferArrival? Receive(ReadOnlySpan<byte> message)
        {
            if (Failure != null || !C3Transfer.TryReadHeader(message, out byte type, out uint id)) return null;
            // An offer of another kind is another receiver's.
            bool offer = type == C3Transfer.Start && message.Length == C3Transfer.StartBytes &&
                message[C3Transfer.HeaderBytes] == (byte)kind;
            if (!wanting)
            {
                if (took && offer) Failure = $"The {kind} transfer was offered again.";
                return null;
            }

            if (ask == null && type == C3Transfer.Start)
            {
                if (!offer) return null;
                if (!started) Transfer = id;
            }

            if (id != Transfer) return null;
            movedAt = Stopwatch.GetTimestamp();
            ReadOnlySpan<byte> payload = message[C3Transfer.HeaderBytes..];
            switch (type)
            {
                case C3Transfer.Start:
                    if (started || message.Length != C3Transfer.StartBytes || payload[0] != (byte)kind)
                    {
                        Retry("its start is malformed");
                        return null;
                    }

                    long size = BinaryPrimitives.ReadInt64LittleEndian(payload[1..]);
                    if (streaming ? size != C3Transfer.UnknownSize :
                        size <= 0 || size > maximumBytes || (wantedSize >= 0 && size != wantedSize))
                    {
                        Retry("it is not what was asked for or too large");
                        return null;
                    }

                    started = true;
                    Size = streaming ? 0 : size;
                    firstAt = movedAt;
                    storing = 0;
                    chunks = 0;
                    if (directory == null)
                    {
                        memory = new byte[size];
                        return null;
                    }

                    Directory.CreateDirectory(directory);
                    partPath = System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
                    part = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    return null;
                case C3Transfer.Part:
                    if (!started || (streaming && (payload.Length == 0 || payload.Length > C3Transfer.ChunkBytes)) ||
                        payload.Length > (streaming ? maximumBytes : Size) - Received)
                    {
                        Retry("it is larger than announced");
                        return null;
                    }

                    long storeAt = Stopwatch.GetTimestamp();
                    if (memory != null) payload.CopyTo(memory.AsSpan((int)Received));
                    else part!.Write(payload);
                    Received += payload.Length;
                    chunks++;
                    storing += Stopwatch.GetTimestamp() - storeAt;
                    return !streaming && Received == Size ? Complete() : null;
                case C3Transfer.Finish when streaming:
                    if (!started || Received == 0 || payload.Length != 0)
                    {
                        Retry("its end is malformed");
                        return null;
                    }
                    return Complete();
                case C3Transfer.Abort when streaming:
                    Retry("the server stopped sending it");
                    return null;
                default:
                    return null;
            }
        }

        public void Dispose() => Cancel();

        private C3TransferArrival? Complete()
        {
            long endAt = Stopwatch.GetTimestamp();
            part?.Dispose();
            part = null;
            byte[]? bytes = memory;
            long arrivedSize = Received;
            string? path = null;
            try
            {
                if (partPath != null)
                {
                    path = System.IO.Path.ChangeExtension(partPath, extension);
                    File.Move(partPath, path);
                    partPath = null;
                }
            }
            finally
            {
                // Moved, the part is gone; otherwise it goes now.
                Cancel();
                took = ask == null;
            }

            byte[] done = new byte[C3Transfer.HeaderBytes];
            C3Transfer.WriteHeader(done, C3Transfer.Done, Transfer);
            reply(done, done.Length);
            static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
            double transferring = Milliseconds(endAt - firstAt);
            UnityEngine.Debug.Log(FormattableString.Invariant(
                $"C3 transfer {Transfer} ({kind}): received {arrivedSize / 1e6:0.00} MB in {chunks} chunks: started {Milliseconds(firstAt - askedAt):0} ms after it was asked for, then {transferring:0} ms ({arrivedSize / 1e3 / Math.Max(transferring, 1):0.00} MB/s); store {Milliseconds(storing):0} ms, finish {Milliseconds(Stopwatch.GetTimestamp() - endAt):0} ms on this thread."));
            return new C3TransferArrival(bytes, path);
        }

        private void Ask()
        {
            asked++;
            Transfer = (uint)System.Threading.Interlocked.Increment(ref lastTransfer);
            movedAt = Stopwatch.GetTimestamp();
            askedAt = movedAt;
            ask!(Transfer);
        }

        private void Retry(string why)
        {
            DropPart();
            if (ask != null && asked < asks)
            {
                UnityEngine.Debug.LogWarning($"C3 transfer ({kind}) did not arrive ({why}); asking again.");
                Ask();
                return;
            }

            Failure = $"The {kind} transfer did not arrive: {why}.";
            UnityEngine.Debug.LogWarning($"C3 {Failure}");
        }

        private void DropPart()
        {
            started = false;
            memory = null;
            part?.Dispose();
            part = null;
            Received = 0;
            Size = 0;
            if (partPath == null) return;
            try
            {
                File.Delete(partPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                UnityEngine.Debug.LogWarning($"C3 cannot delete a partly received transfer: {exception.Message}");
            }
            finally
            {
                partPath = null;
            }
        }
    }
}
