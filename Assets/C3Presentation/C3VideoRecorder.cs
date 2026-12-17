// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Unity.Collections;
using UnityEngine;
using C3Runtime;

namespace C3Presentation
{
    // Records the game to a video file at a constant frame rate, faster or
    // slower than real time: game time advances 1/fps a frame however long
    // the frame takes (Time.captureFramerate), each frame is captured, and
    // the sound of that frame comes from AudioRenderer. The video goes to
    // ffmpeg as it is made (C3VideoFrameFeed); the sound waits in a WAV file
    // and joins it when the recording stops.
    // What a recording hands its frames to: the video file (C3VideoRecorder),
    // or a test's record of them.
    internal interface IC3VideoSink : IDisposable
    {
        int Frames { get; }
        double Seconds { get; }
        void Start();
        void Capture(Texture frame, bool keep = true);
        Task<string> StopAsync();
        // Frames stop for a while, as the replay seeks to the next segment.
        void Pause() { }
    }

    internal sealed class C3VideoRecorder : IC3VideoSink
    {
        private readonly string path;
        private readonly int width;
        private readonly int height;
        private readonly int fps;
        private readonly string ffmpegPath;
        private readonly string encoder;
        private readonly string inputOptions;
        private readonly StringBuilder errors = new();
        private C3ChildProcess? ffmpeg;
        private C3VideoFrameFeed? feed;
        private BinaryWriter? audio;
        private int channels;
        private long samples;
        private bool finished;

        // path: the video, .mp4 (AAC sound) or .mkv (the sound as recorded).
        // ffmpeg: the program (C3VideoEncoders.Ffmpeg); encoder: its video
        // output options, and inputOptions those before the input.
        public C3VideoRecorder(string path, int width, int height, int fps, string ffmpeg, string encoder,
            string inputOptions = "")
        {
            this.path = path;
            this.width = width;
            this.height = height;
            this.fps = fps;
            ffmpegPath = ffmpeg;
            this.encoder = encoder;
            this.inputOptions = inputOptions;
        }

        public int Frames => feed?.Submitted ?? 0;
        public double Seconds => Frames / (double)fps;
        private string VideoPath => path + ".video.mkv";
        private string AudioPath => path + ".wav";

        public void Start()
        {
            if (fps <= 0) throw new InvalidOperationException("A recording needs a positive frame rate.");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            ffmpeg = Ffmpeg(ffmpegPath, $"{inputOptions} {C3VideoFrameFeed.EncoderInput(width, height, fps)} {encoder} " +
                $"{C3VideoFrameFeed.ColourTags} \"{VideoPath}\"", errors, input: true);
            feed = new C3VideoFrameFeed(ffmpeg.Input!.BaseStream, width, height);
            feed.Start();
            channels = AudioSettings.speakerMode == AudioSpeakerMode.Mono ? 1 : 2;
            audio = new BinaryWriter(File.Create(AudioPath));
            WriteWaveHeader(audio, channels, AudioSettings.outputSampleRate);
            Time.captureFramerate = fps;
            C3AudioCapture.Start();
        }

        // Once a frame, after it has drawn: the frame and its sound. Off,
        // the frame's sound is dropped and its picture not taken, as while
        // the next replay loads.
        public void Capture(Texture frame, bool keep = true)
        {
            if (feed == null || audio == null) throw new InvalidOperationException("The recording has not started.");
            using NativeArray<float> sound = new(C3AudioCapture.SamplesPerChannel * channels, Allocator.Temp);
            C3AudioCapture.Render(sound);
            if (!keep) return;
            try
            {
                feed.Submit(frame);
            }
            catch (InvalidOperationException exception)
            {
                // ffmpeg's last words come as it exits: a moment for them.
                ffmpeg?.Exited.Wait(CaptureExitWaitMilliseconds);
                throw EncoderFailed(exception);
            }
            for (int index = 0; index < sound.Length; index++) audio.Write(sound[index]);
            samples += sound.Length;
        }

        public void Pause() => feed?.Pause();

        // Ends the recording and joins its sound; returns the video's path.
        public async Task<string> StopAsync()
        {
            if (feed == null || audio == null || ffmpeg == null) throw new InvalidOperationException("The recording has not started.");
            Release();
            try
            {
                await feed.FinishAsync();
                // Once a recording: where its time went (C3VideoFrameFeed.Timings).
                Debug.Log("C3 video timings: " + feed.Timings());
            }
            catch (InvalidOperationException exception)
            {
                // A stalled ffmpeg is stopped; its last words come as it exits.
                if (!ffmpeg.Exited.IsCompleted && await Task.WhenAny(ffmpeg.Exited, Task.Delay(ExitWaitMilliseconds)) != ffmpeg.Exited)
                    ffmpeg.Kill();
                await Task.WhenAny(ffmpeg.Exited, Task.Delay(ExitWaitMilliseconds));
                throw EncoderFailed(exception);
            }
            ffmpeg.Input!.Close();
            if (await Exit(ffmpeg, EncodeExitMilliseconds) != 0) throw new InvalidOperationException("ffmpeg failed to encode the video: " + errors);
            string sound = path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "-c:a aac -b:a 320k -movflags +faststart" : "-c:a copy";
            StringBuilder muxErrors = new();
            using (C3ChildProcess mux = Ffmpeg(ffmpegPath, $"-i \"{VideoPath}\" -ignore_length 1 -i \"{AudioPath}\" -map 0:v -map 1:a -c:v copy " +
                       $"-tag:v {(encoder.Contains("hevc") || encoder.Contains("265") ? "hvc1" : "avc1")} {sound} -shortest \"{path}\"", muxErrors, input: false))
            {
                // Its sound is encoded anew: a while for a long video, never forever.
                if (await Exit(mux, MuxExitMilliseconds + (int)Math.Min(int.MaxValue / 2, Seconds * 250)) != 0)
                    throw new InvalidOperationException("ffmpeg failed to add the sound: " + muxErrors);
            }
            File.Delete(VideoPath);
            File.Delete(AudioPath);
            finished = true;
            return path;
        }

        public void Dispose()
        {
            Release();
            // ffmpeg first: a feed blocked writing to it ends once it is gone.
            ffmpeg?.Kill();
            feed?.Dispose();
            feed = null;
            if (ffmpeg != null)
            {
                ffmpeg.Dispose();
                ffmpeg = null;
            }
            if (finished) return;
            // An unfinished recording leaves nothing half made.
            File.Delete(VideoPath);
            File.Delete(AudioPath);
        }

        private const int ExitWaitMilliseconds = 5000;
        // How long ffmpeg may take to end once it has every frame, and to add the sound.
        private const int EncodeExitMilliseconds = 60000, MuxExitMilliseconds = 60000;

        // Its exit code; one that does not exit in time is killed, and that fails the video.
        private static async Task<int> Exit(C3ChildProcess process, int milliseconds)
        {
            if (await Task.WhenAny(process.Exited, Task.Delay(milliseconds)) == process.Exited) return await process.Exited;
            process.Kill();
            throw new InvalidOperationException($"ffmpeg did not finish within {milliseconds / 1000} s.");
        }
        private const int CaptureExitWaitMilliseconds = 1000;

        // The feed's failure, with what ffmpeg said about it.
        private InvalidOperationException EncoderFailed(Exception cause)
        {
            string said;
            lock (errors) said = errors.ToString().Trim();
            return new InvalidOperationException(said.Length > 0 ? $"{cause.Message} ffmpeg: {said}" : cause.Message, cause);
        }

        private void Release()
        {
            if (audio == null) return;
            C3AudioCapture.Stop();
            Time.captureFramerate = 0;
            long bytes = samples * 4;
            audio.Seek(4, SeekOrigin.Begin);
            audio.Write((uint)Math.Min(uint.MaxValue, 36 + bytes));
            audio.Seek(40, SeekOrigin.Begin);
            audio.Write((uint)Math.Min(uint.MaxValue, bytes));
            audio.Close();
            audio = null;
        }

        // 32-bit float PCM; the sizes are written when the recording ends.
        // A sound past 4 GiB keeps the largest size, and ffmpeg reads it to
        // its end (-ignore_length).
        private static void WriteWaveHeader(BinaryWriter writer, int channels, int sampleRate)
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(0);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)3);
            writer.Write((short)channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * channels * 4);
            writer.Write((short)(channels * 4));
            writer.Write((short)32);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(0);
        }

        // Through C3ChildProcess, as every backend starts one: IL2CPP has no
        // Process.Start. input: its stdin takes the frames; otherwise it
        // reads none (-nostdin), and only its errors come back.
        private static C3ChildProcess Ffmpeg(string program, string arguments, StringBuilder errors, bool input)
        {
            arguments = (input ? "" : "-nostdin ") + "-hide_banner -loglevel error -y " + arguments;
            C3ChildProcess process;
            try
            {
                process = C3ChildProcess.Start(program, arguments, null, redirect: true);
            }
            catch (IOException exception)
            {
                throw new InvalidOperationException("Recording a video needs ffmpeg, which this build is missing: " + program, exception);
            }
            if (!input) process.Input?.Close();
            process.BeginOutput(line =>
            {
                if (line == null) return;
                lock (errors) errors.AppendLine(line);
                // As it says it: ffmpeg logs errors only, and one that dies takes them along.
                Debug.LogWarning("C3 video: ffmpeg: " + line);
            });
            Debug.Log("C3 video: ffmpeg " + arguments);
            return process;
        }
    }
}
