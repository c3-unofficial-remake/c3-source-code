// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Presentation;
using C3Runtime;
using C3World;
using UnityEngine;

namespace C3Scripting
{
    // A scenario filmed shot by shot: the script opens
    // each shot with scenario.shot, naming it and its length, and ends it
    // with scenario.cut; a shot keeps exactly its frames. The size and frame
    // rate are the recorder's, the same for every film. The recorder alone
    // chooses where the videos go, so a script cannot choose a write path.
    internal sealed class C3ScenarioFilm
    {
        public C3ScenarioFilm(string script, int width, int height, int fps)
        {
            Script = script;
            Width = width;
            Height = height;
            Fps = fps;
        }

        public string Script { get; }
        public int Width { get; }
        public int Height { get; }
        public int Fps { get; }
        public string Name => Path.GetFileNameWithoutExtension(Script);

        // A shot as filmed: its video and the frames it kept.
        internal readonly struct Filmed
        {
            public Filmed(string name, string video, int frames, string? timings, IReadOnlyDictionary<string, string> settings)
            {
                Settings = settings;
                Name = name;
                Video = video;
                Frames = frames;
                Timings = timings;
            }

            public string Name { get; }
            public string Video { get; }
            public int Frames { get; }
            public string? Timings { get; }
            // The settings it was drawn with that differ from the defaults.
            public IReadOnlyDictionary<string, string> Settings { get; }
        }

        // The films a path names, and the path it named: a script, or every
        // script of a folder in the order of their file names, which a number
        // prefix sets. A path is the working folder's, else the user's
        // scripts folder's, else the game's examples', as a scenario's name is
        // (C3ScenarioPlayer.Find).
        public static (string Path, IReadOnlyList<string> Films) Scripts(string path, string scripts)
        {
            string examples = Path.Combine(C3GameInstallation.Builtin, "examples");
            foreach (string full in new[] { path, Path.Combine(scripts, path), Path.Combine(examples, path) }.Select(Path.GetFullPath))
            {
                if (Directory.Exists(full))
                {
                    string[] films = Directory.GetFiles(full, "*.luau")
                        .OrderBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase).ToArray();
                    return films.Length > 0 ? (full, films) : throw new ArgumentException($"No film scripts (.luau) in {full}.");
                }
                string file = full.EndsWith(".luau", StringComparison.OrdinalIgnoreCase) ? full : full + ".luau";
                if (File.Exists(file)) return (file, new[] { file });
            }
            throw new ArgumentException($"No film script (.luau) or folder of them at {path}, here, in {scripts} or in the game's examples.");
        }

        // The longest shot, in seconds.
        public const double LongestShot = 3600;

        // A film's shots as the script opens and cuts them: each opens only
        // once the one before is cut, under a name of its own, and a script
        // ends with its last shot cut.
        internal sealed class Ledger
        {
            private readonly int fps;
            private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);

            public Ledger(int fps) => this.fps = fps;

            // The shot open, nil between shots.
            public string? Open { get; private set; }
            public int Cut { get; private set; }

            // Opens the shot; answers its frames at the film's rate.
            public int Opens(C3ScriptShot shot)
            {
                if (Open != null) throw new InvalidOperationException($"Shot {shot.Name} opens before {Open} is cut.");
                int frames = Frames(shot, fps, names);
                Open = shot.Name;
                return frames;
            }

            public void Cuts()
            {
                if (Open == null) throw new InvalidOperationException("No shot to cut.");
                Open = null;
                Cut++;
            }

            // Throws unless the script cut every shot it opened, and one at least.
            public void Ends()
            {
                if (Open != null) throw new InvalidOperationException($"The script ended with shot {Open} not cut.");
                if (Cut == 0) throw new InvalidOperationException("The script filmed no shot.");
            }
        }

        // The frames the shot runs at fps; throws when its name is not a
        // file name's part or repeats one of names, its length is not a
        // whole number of frames or a time up to LongestShot, or an
        // enhancement is not live.
        public static int Frames(C3ScriptShot shot, int fps, ISet<string> names)
        {
            if (string.IsNullOrEmpty(shot.Name) || shot.Name.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_') || !names.Add(shot.Name))
                throw new ArgumentException($"Expected a unique shot name of letters, digits, - and _: {shot.Name}.");
            if (shot.Frames.HasValue == shot.Seconds.HasValue)
                throw new ArgumentException($"Shot {shot.Name}: expected its frames or its seconds.");
            double seconds = shot.Seconds ?? shot.Frames!.Value / fps;
            if (!(seconds > 0 && seconds <= LongestShot) || shot.Frames is { } whole && whole != Math.Floor(whole))
                throw new ArgumentException($"Shot {shot.Name}: expected a whole number of frames or seconds above 0, up to {LongestShot}.");
            int frames = (int)(shot.Frames ?? Math.Round(seconds * fps));
            if (frames <= 0) throw new ArgumentException($"Shot {shot.Name}: expected at least one frame.");
            foreach (string key in shot.Effects?.Keys ?? Enumerable.Empty<string>())
                if (!C3Enhancements.All.Any(effect => effect.Key == key && !effect.RequiresRestart))
                    throw new ArgumentException($"Shot {shot.Name}: no live enhancement {key}.");
            return frames;
        }

        // Plays the script and records each shot into the sink made for it
        // (its name, width, height and frame rate), at the High graphics
        // preset, native render scale and no music unless the script's or
        // the command line's settings say otherwise, handing filmed each shot
        // once saved, so a film that fails later keeps them; done once the
        // script ended with its last shot cut.
        public async Task Play(C3UIHost host, Func<string, int, int, int, IC3VideoSink> sinks, Action<Filmed> filmed,
            CancellationToken cancellationToken)
        {
            if (Width is < 64 or > 8192 || Height is < 64 or > 8192 || Width % 4 != 0 || Height % 2 != 0 || Fps is < 1 or > 240)
                throw new ArgumentException("Expected a size from 64 to 8192 (the width divisible by 4, the height even) and 1 to 240 frames a second.");
            C3Process process = host.Session.Process;
            C3Settings settings = process.Settings;
            // A film's own look, under the command line's settings; the
            // script's (scenario.play's) go over it.
            using IDisposable filmLook = settings.OverrideForRun(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [nameof(C3SettingsValues.GraphicsPreset)] = nameof(C3GraphicsPreset.High),
                [nameof(C3SettingsValues.RenderScalePercent)] = "100",
                [nameof(C3SettingsValues.MusicVolume)] = "0"
            });
            IReadOnlyDictionary<string, string> drawnWith = new Dictionary<string, string>();
            var ledger = new Ledger(Fps);
            C3ScenarioPlayer? playing = null;
            C3Recording? take = null;
            int length = 0;
            Task? frames = null;
            bool cut = false;
            C3ReplayPlaybackSystem? playback = null;
            bool ended = false;
            string? failure = null;
            try
            {
                host.PlayScenario(Script, _ => ended = true, why => failure = why);
                if (host.Scenario == null) throw new InvalidOperationException(failure ?? "No script running.");
                playing = host.Scenario;
                playing.OnShot = Shot;
                playing.OnCut = Cut;
                while (!ended && failure == null)
                {
                    if (frames is { IsFaulted: true }) await frames;
                    if (host.Scenario != playing) throw new OperationCanceledException("The scenario stopped before its last cut.");
                    await Awaitable.NextFrameAsync(cancellationToken);
                }
                if (failure != null) throw new InvalidOperationException(failure);
                ledger.Ends();
            }
            finally
            {
                cut = true;
                // A shot left recording ends with the failure that ended the
                // film; what ended its frames too goes to the log.
                if (frames != null)
                    try { await frames; }
                    catch (Exception exception) { Debug.LogException(exception); }
                if (playback?.World is { IsCreated: true }) playback.RecordAt(0);
                take?.Dispose();
                playing?.Settings.Shot(null);
                host.StopScenario();
            }

            async Task Cut(CancellationToken token)
            {
                Debug.Log("C3 film: cut " + ledger.Open);
                string shooting = ledger.Open ?? throw new InvalidOperationException("No shot to cut.");
                if (take == null || frames == null) throw new InvalidOperationException("No shot to cut.");
                cut = true;
                // As the shot ended: the script may change settings while it films.
                drawnWith = settings.Differences();
                await frames;
                frames = null;
                if (take.Sink.Frames != length)
                    throw new InvalidOperationException($"{shooting} ended after {take.Sink.Frames} of {length} frames.");
                if (playback?.World is { IsCreated: true }) playback.RecordAt(0);
                playback = null;
                string video = await take.StopAsync();
                string? timings = (take.Sink as C3VideoRecorder)?.Timings;
                take.Dispose();
                take = null;
                ledger.Cuts();
                filmed(new Filmed(shooting, video, length, timings, drawnWith));
                playing?.Settings.Shot(null);
            }

            async Task<int> Shot(C3ScriptShot shot, CancellationToken token)
            {
                Debug.Log("C3 film: shot " + shot.Name);
                length = ledger.Opens(shot);
                // As the script's settings leave them, now and when it changes them during the shot.
                playing!.Settings.Shot(values =>
                {
                    foreach (var pair in shot.Effects ?? new Dictionary<string, bool>())
                        values.SetEnhancement(C3Enhancements.All.Single(effect => effect.Key == pair.Key), pair.Value);
                    return values;
                });
                drawnWith = settings.Differences();
                take = new C3Recording(sinks(shot.Name, Width, Height, Fps),
                    new C3VideoTarget(Width, Height, process.ScreenFrame, process.Graphics, process.UiScale) { InterfaceDrawn = shot.Panels ?? false },
                    Fps, settings, frameLimit: length, revealFog: shot.RevealFog ?? false);
                take.Begin();
                // Let the new settings reach the camera before its first kept frame.
                for (int i = 0; i < 6; i++)
                {
                    take.Before();
                    await Awaitable.NextFrameAsync(token);
                }
                // The main menu films as it shows, with no match.
                var client = host.Session.Match.Current switch
                {
                    null => null,
                    OfflineMatch local => local.Client,
                    ReplayMatch watched when !watched.IsLiveSpectator => watched.Client,
                    _ => throw new InvalidOperationException("Film a local match, a recorded replay or the main menu.")
                };
                playback = client?.World.GetExistingSystemManaged<C3ReplayPlaybackSystem>();
                playback?.RecordAt(Fps);
                cut = false;
                C3Recording current = take;
                frames = current.RecordUntil(() => cut, cancellationToken);
                return length;
            }
        }
    }
}
