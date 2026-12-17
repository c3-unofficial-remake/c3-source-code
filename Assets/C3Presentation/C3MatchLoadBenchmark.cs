// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#if UNITY_INCLUDE_INSTRUMENTATION
using System;
using System.IO;
using System.Collections.Generic;
using System.Text;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Runtime;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // Identical loading workload in an editor and a graphics-enabled player.
    public sealed class C3MatchLoadBenchmark
    {
        private C3MatchLoadBenchmark()
        {
        }

        // running, then "done <output>" or "failed <why>".
        public string Status { get; private set; } = "running";

        internal static void StartPlayer(C3Process process)
        {
            if (Application.isEditor || process.Settings.StartupFailed ||
                process.Config.Dev.ProfileMatch.Length == 0) return;
            Start(process, Path.GetFullPath(process.Config.Dev.ProfileMatch), process.Config.Dev.ProfilePlayers,
                quit: true);
        }

        // The run, whose Status says when it is over.
        public static C3MatchLoadBenchmark Start(C3Process process, string output, int players = 2, bool quit = false)
        {
            var benchmark = new C3MatchLoadBenchmark();
            _ = benchmark.RunAsync(process, output, players, quit);
            return benchmark;
        }

        // The menu's frames while work runs behind it: it has to stay responsive.
        private static async Task<string> FramesAsync(Task work)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var frames = new List<double>();
            while (!work.IsCompleted)
            {
                await Awaitable.NextFrameAsync();
                frames.Add(Time.unscaledDeltaTime * 1000d);
            }

            await work;
            frames.Sort();
            return frames.Count == 0 ? "seconds=0\n" : FormattableString.Invariant(
                $"seconds={clock.Elapsed.TotalSeconds:F3} frames={frames.Count} p50_ms={frames[frames.Count / 2]:F1} p99_ms={frames[frames.Count * 99 / 100]:F1} max_ms={frames[^1]:F1}\n");
        }

        private async Task RunAsync(C3Process process, string output, int players, bool quit)
        {
            // Its matches load in a game of their own, beside the menu.
            using var session = C3Session.Create(process);
            try
            {
                Directory.CreateDirectory(output);
                Application.runInBackground = true;
                UnityEngine.Profiling.Profiler.enabled = false;
                process.Settings.InitializeAssets();
                string root = process.Install.ResolveGameRoot();
                // The menu loads the catalogs and holds the sounds before any match.
                using var menuAudio = process.Audio.Acquire(root, session.Load);
                await menuAudio.WaitForPreloadAsync(CancellationToken.None);
                await C3WorldCatalogLoader.LoadAsync(root, CancellationToken.None);
                C3Nation[] nations = new[]
                    {
                        C3VanillaNations.England, C3VanillaNations.Turkey, C3VanillaNations.Austria, C3VanillaNations.Hungary,
                        C3VanillaNations.Ukraine, C3VanillaNations.Russia, C3VanillaNations.France, C3VanillaNations.Poland
                    }
                    .Select(id => new C3Nation(id)).ToArray();
                // A Custom Game on a normal map, as Start Game launches it.
                var countries = Enumerable.Range(0, players).Select(i => new C3MatchCountry(i, nations[i], 0, i)).ToArray();
                var setup = new C3MatchSetup(new MapParameters(MapParameters.DefaultSeed, players), countries, C3MatchRules.Default);
                var generation = System.Diagnostics.Stopwatch.StartNew();
                var generated = await C3GeneratedWorldSource.GenerateAsync(root, process.Install, setup, CancellationToken.None);
                File.WriteAllText(Path.Combine(output, "generation.txt"),
                    FormattableString.Invariant($"map_generation_seconds={generation.Elapsed.TotalSeconds:F3}\n"));
                var source = new C3GeneratedWorldSource(root, process.Install, generated, setup);
                for (int repeat = 0; repeat < 2; repeat++)
                {
                    await session.Match.UnloadAsync();
                    await Awaitable.NextFrameAsync();
                    // The Custom Game screen starts its child server, draws the map's preview...
                    var screen = System.Diagnostics.Stopwatch.StartNew();
                    process.Standby.Ensure(process, root);
                    Task<Texture2D> previewing = C3GeneratedMapPreview.CreateAsync(process, root, generated, CancellationToken.None);
                    File.WriteAllText(Path.Combine(output, "preview-" + repeat + ".txt"), "preview " + await FramesAsync(previewing));
                    UnityEngine.Object.Destroy(previewing.Result);
                    // ...and warms the chosen countries' objects while the player looks at it.
                    File.WriteAllText(Path.Combine(output, "warmup-" + repeat + ".txt"), "warmup " + await FramesAsync(
                        C3MatchAssetWarmup.WarmAsync(process, root, countries, generated.Snowy ? 2 : 0, setup.Rules.Cheats,
                            session.Load.Quiet, CancellationToken.None)));
                    // ...and the player picks for 10 s before Start Game.
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, 10 - screen.Elapsed.TotalSeconds)));
                    var before = Resources.FindObjectsOfTypeAll<UnityEngine.Object>().Select(o => o.GetEntityId()).ToHashSet();
                    long allocated = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
                    var handles = new List<ProfilerRecorderHandle>();
                    ProfilerRecorderHandle.GetAvailable(handles);
                    var names = new HashSet<string>
                    {
                        "Mesh.UploadMeshData", "Gfx.UploadTextureData", "Gfx.UploadTexture",
                        "AsyncUploadManager.AsyncResourceUploadBlocking", "Texture.WaitForAsyncUpload",
                        "Shader.CompileGPUProgram", "Shader.CreateGPUProgram", "Shader.EditorCompileVariant"
                    };
                    var counters = new Dictionary<string, ProfilerRecorder>();
                    foreach (var handle in handles)
                    {
                        var description = ProfilerRecorderHandle.GetDescription(handle);
                        if (!names.Contains(description.Name) || counters.ContainsKey(description.Name)) continue;
                        counters.Add(description.Name, ProfilerRecorder.StartNew(description.Category,
                            description.Name, 1048576, ProfilerRecorderOptions.StartImmediately |
                            ProfilerRecorderOptions.WrapAroundWhenCapacityReached |
                            ProfilerRecorderOptions.CollectOnlyOnCurrentThread | ProfilerRecorderOptions.SumAllSamplesInFrame));
                    }
                    double firstFrameSeconds = 0;
                    session.Load.BeginCapture();
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        await C3MatchFlow.LaunchGameAsync(session, root, setup, source, C3MatchFlow.ChildServer(process),
                            CancellationToken.None);
                        double launchSeconds = clock.Elapsed.TotalSeconds;
                        File.WriteAllText(Path.Combine(output, "phases-" + repeat + ".tsv"), session.Load.EndCapture());
                        // Include the first presented frame in engine upload/compile counters.
                        // Batch mode renders no frame end; the frame after next has presented one.
                        await Awaitable.NextFrameAsync();
                        await Awaitable.NextFrameAsync();
                        clock.Stop();
                        firstFrameSeconds = clock.Elapsed.TotalSeconds - launchSeconds;
                        var engine = new StringBuilder("marker\ttotal_main_ms\tpeak_frame_ms\tcalls\n");
                        foreach (var counter in counters)
                        {
                            var recorder = counter.Value;
                            recorder.Stop();
                            if (recorder.Count >= recorder.Capacity)
                                throw new InvalidOperationException("The load exceeded the profiler capture capacity for " + counter.Key);
                            var samples = new List<ProfilerRecorderSample>();
                            for (int sample = 0; sample < recorder.Count; sample++) samples.Add(recorder.GetSample(sample));
                            if (samples.Any(v => v.Count < 0 || v.Value < 0))
                                throw new InvalidOperationException("Unity returned invalid main-thread profiler samples for " + counter.Key);
                            engine.AppendLine(FormattableString.Invariant($"{counter.Key}\t{samples.Sum(v => (double)v.Value) / 1000000:F3}\t{(samples.Count == 0 ? 0 : samples.Max(v => v.Value)) / 1000000d:F3}\t{samples.Sum(v => v.Count)}"));
                        }
                        File.WriteAllText(Path.Combine(output, "engine-main-thread-" + repeat + ".tsv"), engine.ToString());
                    }
                    finally
                    {
                        foreach (var counter in counters.Values) counter.Dispose();
                    }
                    var added = Resources.FindObjectsOfTypeAll<UnityEngine.Object>().Where(o => !before.Contains(o.GetEntityId())).ToArray();
                    long visualBytes = added.Sum(UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong);
                    File.WriteAllText(Path.Combine(output, "load-" + repeat + ".txt"),
                        FormattableString.Invariant($"players={players} editor={Application.isEditor} load_seconds={clock.Elapsed.TotalSeconds - firstFrameSeconds:F3} first_frame_seconds={firstFrameSeconds:F3} new_unity_object_bytes={visualBytes} allocated_delta={UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() - allocated} meshes={added.OfType<Mesh>().Count()} materials={added.OfType<Material>().Count()} textures={added.OfType<Texture2D>().Count()} audio={added.OfType<AudioClip>().Sum(UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong)}\n"));
                }
                await session.Match.UnloadAsync();
                Status = "done " + output;
                if (quit) Application.Quit(0);
            }
            catch (Exception error)
            {
                Status = "failed " + error;
                Debug.LogException(error);
                if (quit) Application.Quit(1);
            }
        }
    }
}
#endif
