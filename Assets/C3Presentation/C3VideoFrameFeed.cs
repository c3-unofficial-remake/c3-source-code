// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // Feeds a video encoder one frame per call without stalling the frame:
    // the GPU converts the frame to NV12, reads it back asynchronously with a
    // few frames in flight, and a thread writes the frames, in order, to the
    // encoder's input. A full encoder holds the caller, which sets the pace.
    // Frames come top row first in BT.709 limited range (EncoderInput).
    internal sealed class C3VideoFrameFeed : IDisposable
    {
        // Metal returns a readback several frames late: fewer in flight and
        // each frame waits on the oldest, which holds the whole loop.
        private const int InFlight = 8;
        private const int Queued = 12;
        private const string ShaderPath = "C3Presentation/C3VideoNv12";

        private readonly Stream output;
        private readonly int width;
        private readonly int height;
        private ComputeShader? shader;
        private ComputeBuffer? frames;
        private Thread? writer;
        private readonly BlockingCollection<byte[]> encoded = new(Queued);
        private readonly ConcurrentBag<byte[]> spare = new();
        // A readback's data lives only until the frame after it is done, so it
        // is taken in its callback or right after a wait, whichever is first.
        private readonly Queue<(AsyncGPUReadbackRequest Request, int Frame)> readbacks = new();
        private readonly HashSet<int> delivered = new();
        private readonly Dictionary<int, byte[]> arrived = new();
        private int submitted;
        private int queued;
        private Exception? failure;
        private volatile Exception? writerFailure;
        // Set as it is disposed: a frame no longer waits for room.
        private volatile bool stopping;
        // Where a recording's time goes, in stopwatch ticks: between frames
        // on the main thread, converting and asking for the readback, waiting
        // for readbacks, waiting for room in the encoder's queue, and
        // writing to the encoder on the writer's thread.
        private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        private long lastSubmit = -1, frameTicks, submitTicks, readbackTicks, backpressureTicks, writeTicks;
        private readonly int collections = GC.CollectionCount(0);
        private int timedFrames;

        // Frames stop for a while, as between a recording's segments while the
        // replay seeks: the gap is no frame's time.
        public void Pause() => lastSubmit = -1;

        public C3VideoFrameFeed(Stream output, int width, int height)
        {
            this.output = output;
            this.width = width;
            this.height = height;
        }

        // ffmpeg input options for what this feed writes.
        // pipe: by name: the bundled ffmpeg reads "-" through the fd protocol, which it leaves out.
        public static string EncoderInput(int width, int height, int fps) =>
            $"-f rawvideo -pix_fmt nv12 -s {width}x{height} -framerate {fps} {ColourTags} -i pipe:";

        // The output colour tags that match the input.
        public const string ColourTags = "-color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709";

        public int Submitted => submitted;

        // Per frame, in milliseconds: the main thread's frame, the share of
        // it spent converting, waiting for readbacks and for room in the
        // encoder's queue, and the writer's write to the encoder. The rest of
        // a frame is drawing it; a write as long as the frame means the
        // encoder sets the pace.
        public string Timings()
        {
            int frames = Math.Max(1, submitted);
            double Per(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / frames;
            double frame = frameTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / Math.Max(1, timedFrames);
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} frames {1}x{2}: frame {3:0.0} ms (convert {4:0.0}, readback wait {5:0.0}, encoder queue full {6:0.0}, drawing and the rest {7:0.0}); writer {8:0.0} ms a frame into the encoder; {9} garbage collections",
                submitted, width, height, frame, Per(submitTicks), Per(readbackTicks), Per(backpressureTicks),
                Math.Max(0, frame - Per(submitTicks) - Per(readbackTicks) - Per(backpressureTicks)), Per(Interlocked.Read(ref writeTicks)),
                GC.CollectionCount(0) - collections);
        }

        public void Start()
        {
            if (width % 4 != 0 || height % 2 != 0)
                throw new InvalidOperationException("A video frame needs a width divisible by 4 and an even height.");
            shader = Resources.Load<ComputeShader>(ShaderPath) ??
                throw new InvalidOperationException("The video frame conversion shader is missing.");
            frames = new ComputeBuffer(width * height * 3 / 8, 4);
            writer = new Thread(Write) { Name = "C3 video encoder feed", IsBackground = true };
            writer.Start();
        }

        // source: the frame, at the feed's size.
        public void Submit(Texture source)
        {
            long began = clock.ElapsedTicks;
            if (lastSubmit >= 0)
            {
                frameTicks += began - lastSubmit;
                timedFrames++;
            }
            lastSubmit = began;
            ThrowIfFailed();
            if (shader == null || frames == null) throw new InvalidOperationException("The feed has not started.");
            if (source.width != width || source.height != height)
                throw new ArgumentException($"A {source.width}x{source.height} frame for a {width}x{height} feed.", nameof(source));
            foreach (string kernel in new[] { "Luma", "Chroma" })
            {
                int index = shader.FindKernel(kernel);
                shader.SetTexture(index, "Source", source);
                shader.SetBuffer(index, "Target", frames);
            }
            shader.SetInt("Width", width);
            shader.SetInt("Height", height);
            // Unity keeps a render texture's first row at the bottom on every
            // graphics API; the encoder wants the top row first.
            shader.SetInt("FlipRows", 1);
            shader.SetInt("EncodeSrgb", source is RenderTexture { sRGB: true } ? 1 : 0);
            int groupsX = (width / 4 + 7) / 8;
            shader.Dispatch(shader.FindKernel("Luma"), groupsX, (height + 7) / 8, 1);
            shader.Dispatch(shader.FindKernel("Chroma"), groupsX, (height / 2 + 7) / 8, 1);
            int number = submitted++;
            readbacks.Enqueue((AsyncGPUReadback.Request(frames, request => Deliver(number, request)), number));
            submitTicks += clock.ElapsedTicks - began;
            while (readbacks.Count > 0 && delivered.Contains(readbacks.Peek().Frame)) readbacks.Dequeue();
            while (readbacks.Count > InFlight) Collect();
            ThrowIfFailed();
        }

        // As Finish, without holding the main thread: it waits a frame at a
        // time for the readbacks and joins the writer on a worker.
        public async Task FinishAsync()
        {
            while (readbacks.Count > 0)
            {
                (AsyncGPUReadbackRequest request, int number) = readbacks.Peek();
                if (request.done || delivered.Contains(number)) Collect();
                else await Awaitable.NextFrameAsync();
            }
            ThrowIfFailed();
            encoded.CompleteAdding();
            Thread? running = writer;
            writer = null;
            // An encoder that no longer reads never lets the writer finish.
            if (running != null && await Task.WhenAny(Task.Run(running.Join), Task.Delay(StallMilliseconds)) is var _ && running.IsAlive)
                throw new InvalidOperationException("The encoder stopped taking frames.");
            ThrowIfFailed();
            if (queued != submitted)
                throw new InvalidOperationException($"Only {queued} of {submitted} frames reached the encoder.");
        }

        // Waits until every submitted frame is queued; the output stays open.
        public void Finish()
        {
            while (readbacks.Count > 0) Collect();
            ThrowIfFailed();
            encoded.CompleteAdding();
            writer?.Join();
            writer = null;
            ThrowIfFailed();
            if (queued != submitted)
                throw new InvalidOperationException($"Only {queued} of {submitted} frames reached the encoder.");
        }

        // Close or kill what the output writes to first: a writer blocked on
        // it is waited for a moment only.
        public void Dispose()
        {
            stopping = true;
            if (!encoded.IsAddingCompleted) encoded.CompleteAdding();
            if (writer != null && !writer.Join(JoinMilliseconds))
                Debug.LogWarning("C3 video: the encoder feed did not stop; leaving it behind.");
            writer = null;
            frames?.Release();
            frames = null;
            encoded.Dispose();
        }

        private const int JoinMilliseconds = 2000;
        // How long a frame or the finish waits on an encoder that takes nothing.
        private const int StallMilliseconds = 10000;

        private void ThrowIfFailed()
        {
            if (failure != null) throw new InvalidOperationException("Recording a frame failed.", failure);
            if (writerFailure != null) throw new InvalidOperationException("Feeding the encoder failed.", writerFailure);
        }

        // Waits for the oldest readback unless its callback already took it.
        private void Collect()
        {
            (AsyncGPUReadbackRequest request, int number) = readbacks.Dequeue();
            if (delivered.Contains(number)) return;
            long began = clock.ElapsedTicks;
            request.WaitForCompletion();
            readbackTicks += clock.ElapsedTicks - began;
            if (!delivered.Contains(number)) Deliver(number, request);
        }

        // Passes frames to the writer in order, whichever order they arrive in.
        private void Deliver(int number, AsyncGPUReadbackRequest request)
        {
            if (!delivered.Add(number) || failure != null) return;
            try
            {
                if (request.hasError) throw new InvalidOperationException($"The GPU readback of frame {number} failed.");
                if (!spare.TryTake(out byte[]? bytes)) bytes = new byte[width * height * 3 / 2];
                request.GetData<byte>().CopyTo(bytes);
                arrived[number] = bytes;
                while (arrived.Remove(queued, out byte[]? next))
                {
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    bool full = false;
                    while (!encoded.TryAdd(next, full ? 100 : 0))
                    {
                        full = true;
                        if (writerFailure != null) throw new InvalidOperationException("Feeding the encoder failed.", writerFailure);
                        if (stopping) return;
                        if (waited.ElapsedMilliseconds > StallMilliseconds) throw new InvalidOperationException("The encoder stopped taking frames.");
                    }
                    if (full) backpressureTicks += waited.ElapsedTicks;
                    queued++;
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        private void Write()
        {
            try
            {
                foreach (byte[] bytes in encoded.GetConsumingEnumerable())
                {
                    long began = clock.ElapsedTicks;
                    output.Write(bytes, 0, bytes.Length);
                    Interlocked.Add(ref writeTicks, clock.ElapsedTicks - began);
                    spare.Add(bytes);
                }
            }
            catch (Exception exception)
            {
                writerFailure = exception;
                // Frames past a failure are dropped, so adds never block on it.
                foreach (byte[] _ in encoded.GetConsumingEnumerable()) { }
            }
        }
    }
}
