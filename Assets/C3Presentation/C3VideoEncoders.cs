// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace C3Presentation
{
    // The H.264 encoders of the GPUs a recording may use, in the order a
    // platform tries them, and the one that works here. The bundled ffmpeg
    // holds no software H.264 encoder (it is LGPL), so a
    // machine whose GPU encodes none of them cannot record, and says so.
    internal static class C3VideoEncoders
    {
        // No GPU encoder works here; Tried names those tried.
        internal sealed class Unavailable : InvalidOperationException
        {
            public Unavailable(string message, string tried) : base(message) => Tried = tried;
            public string Tried { get; }
        }

        internal readonly struct Encoder
        {
            public Encoder(string name, string options, string? inputOptions = null)
            {
                Name = name;
                Options = options;
                InputOptions = inputOptions ?? string.Empty;
            }

            // The ffmpeg encoder, as -encoders lists it.
            public string Name { get; }
            // ffmpeg output options for the video at a high quality.
            public string Options { get; }
            // ffmpeg options before the input, such as a device.
            public string InputOptions { get; }
        }

        private static readonly Encoder Nvenc = new("h264_nvenc",
            "-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq 18 -b:v 0 -profile:v high -g 120");
        private static readonly Encoder Qsv = new("h264_qsv",
            "-c:v h264_qsv -preset slower -global_quality 20 -look_ahead 1 -profile:v high -g 120");
        private static readonly Encoder Amf = new("h264_amf",
            "-c:v h264_amf -quality quality -rc cqp -qp_i 18 -qp_p 20 -qp_b 22 -profile:v high -g 120");
        private static readonly Encoder VideoToolbox = new("h264_videotoolbox",
            // Speed first: at its quality setting alone it falls behind a
            // Retina-sized frame every frame.
            "-c:v h264_videotoolbox -q:v 70 -profile:v high -allow_sw 0 -prio_speed 1 -g 120");
        private static readonly Encoder Vaapi = new("h264_vaapi",
            "-vf format=nv12,hwupload -c:v h264_vaapi -qp 20 -profile:v high -g 120",
            "-vaapi_device /dev/dri/renderD128");

        // In the order this platform tries them.
        internal static IReadOnlyList<Encoder> Candidates(RuntimePlatform platform) => platform switch
        {
            RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor => new[] { Nvenc, Amf, Qsv },
            RuntimePlatform.OSXPlayer or RuntimePlatform.OSXEditor => new[] { VideoToolbox },
            RuntimePlatform.LinuxPlayer or RuntimePlatform.LinuxEditor => new[] { Nvenc, Vaapi, Qsv },
            _ => Array.Empty<Encoder>()
        };

        // The first candidate that encodes a frame here; works: whether one
        // does. Null with why in failure when none does.
        internal static Encoder? Pick(IEnumerable<Encoder> candidates, Func<Encoder, bool> works, out string failure)
        {
            List<string> tried = new();
            foreach (Encoder candidate in candidates)
            {
                if (works(candidate))
                {
                    failure = string.Empty;
                    return candidate;
                }
                tried.Add(candidate.Name);
            }
            failure = tried.Count == 0
                ? "This platform has no GPU video encoder to record with."
                : "No GPU video encoder works on this machine (tried " + string.Join(", ", tried) +
                  "). Recording needs an NVIDIA, AMD or Intel GPU with a video encoder, or a Mac.";
            return null;
        }

        // The ffmpeg a recording runs: the one the player ships in its data
        // folder (C3PlayerBuild), the editor's from the natives fetch, else
        // one on PATH.
        internal static string Ffmpeg()
        {
            (string name, string folder) = Application.platform switch
            {
                RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor => ("ffmpeg.exe", "Windows/x86_64"),
                RuntimePlatform.LinuxPlayer or RuntimePlatform.LinuxEditor => ("ffmpeg", "Linux/x86_64"),
                _ => ("ffmpeg", "macOS")
            };
            string bundled = Application.isEditor
                ? Path.Combine(Application.dataPath, "..", "ThirdParty", "ffmpeg", folder, name)
                : Application.platform == RuntimePlatform.OSXPlayer
                    ? Path.Combine(Application.dataPath, "MacOS", name)
                    : Path.Combine(Application.dataPath, "ffmpeg", name);
            return File.Exists(bundled) ? bundled : name;
        }

        // Encodes a few frames with the encoder, as a recording would.
        internal static bool Works(string ffmpeg, Encoder encoder)
        {
            C3Runtime.C3ChildProcess process;
            try
            {
                process = C3Runtime.C3ChildProcess.Start(ffmpeg,
                    $"-nostdin -hide_banner -loglevel error {encoder.InputOptions} -f lavfi -i color=black:s=256x256:r=60:d=0.1 " +
                    $"{encoder.Options} -f null -", null, redirect: true);
            }
            catch (IOException exception)
            {
                throw new InvalidOperationException("Recording a video needs ffmpeg, which this build is missing.", exception);
            }
            using (process)
            {
                process.Input?.Close();
                StringBuilder errors = new();
                process.BeginOutput(line =>
                {
                    if (line != null) lock (errors) errors.AppendLine(line);
                });
                if (!process.Exited.Wait(15000))
                {
                    process.Kill();
                    UnityEngine.Debug.LogWarning($"C3 video: {encoder.Name} did not answer.");
                    return false;
                }
                int code = process.Exited.Result;
                if (code != 0) UnityEngine.Debug.Log($"C3 video: {encoder.Name} does not work here: {errors.ToString().Trim()}");
                return code == 0;
            }
        }
    }
}
