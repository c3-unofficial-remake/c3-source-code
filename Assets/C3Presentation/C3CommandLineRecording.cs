// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Scripting;
using C3World;
using Newtonsoft.Json;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace C3Presentation
{
    // -c3-record: the game records a replay from a
    // player's view, or films a scenario, into a folder at a size and frame
    // rate of its own, writes recording.json beside the videos and quits:
    // 0 once every video is saved, 1 otherwise.
    internal static class C3CommandLineRecording
    {
        // What the game was started to record, once its menu opens; false
        // when it was started to record nothing.
        internal static bool LaunchOnStart(C3Process process, C3UIHost menu)
        {
            C3DevFlags dev = process.Config.Dev;
            if (dev.Record.Length == 0) return false;
#if !UNITY_EDITOR
            _ = RecordThenQuit(menu, dev);
#endif
            return true;
        }

        // The replay the game was started to watch, without recording it,
        // as the menu opens it; false when it was started with none.
        internal static bool WatchOnStart(C3Process process, C3UIHost menu)
        {
            C3DevFlags dev = process.Config.Dev;
            if (dev.Replay.Length == 0) return false;
#if !UNITY_EDITOR
            _ = menu.WatchReplayAsync(dev.Replay);
#endif
            return true;
        }

        private static async Task RecordThenQuit(C3UIHost menu, C3DevFlags dev)
        {
            int code = 1;
            try
            {
                await Record(menu, dev, Application.exitCancellationToken);
                code = 0;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            Application.Quit(code);
        }

        // Records what dev names into its folder; throws when anything is
        // amiss, with what was saved by then in recording.json.
        internal static async Task Record(C3UIHost menu, C3DevFlags dev, CancellationToken cancellationToken)
        {
            string folder = Path.GetFullPath(dev.Record);
            Directory.CreateDirectory(folder);
            var report = new Report { Window = $"{Screen.width}x{Screen.height}" };
            var clock = Stopwatch.StartNew();
            try
            {
                Func<string, int, int, int, IC3VideoSink> sinks = await Sinks(dev, folder);
                if (dev.Scenario.Length > 0)
                {
                    (int width, int height) = Size(dev.RecordSize);
                    (string path, IReadOnlyList<string> scripts) = C3ScenarioFilm.Scripts(dev.Scenario, menu.Session.Process.UserData.Scripts);
                    report.Scenario = path;
                    foreach (string script in scripts)
                    {
                        var film = new C3ScenarioFilm(script, width, height, dev.RecordFps);
                        // Films of one folder may name their shots alike.
                        try
                        {
                            await film.Play(menu, (name, w, h, fps) => sinks(film.Name + "/" + name, w, h, fps),
                                shot => report.Videos.Add(new Video(film.Name + "/" + shot.Name, shot.Video, width, height,
                                    dev.RecordFps, shot.Frames, shot.Timings, shot.Settings)), cancellationToken);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            throw new InvalidOperationException($"{film.Name}: {exception.Message}", exception);
                        }
                    }
                }
                else if (dev.Replay.Length > 0)
                {
                    report.Replay = Path.GetFullPath(dev.Replay);
                    report.Videos.Add(await RecordReplay(menu, dev, sinks, report, cancellationToken));
                }
                else throw new C3CommandLineException("-c3-record", "-c3-record needs -c3-replay, or -c3-scenario with a film script or a folder of them.");
            }
            catch (Exception exception)
            {
                report.Failure = exception.Message;
                throw;
            }
            finally
            {
                report.WallSeconds = clock.Elapsed.TotalSeconds;
                File.WriteAllText(Path.Combine(folder, "recording.json"), JsonConvert.SerializeObject(report, Formatting.Indented));
            }
        }

        // Each video is <name>.mp4 in the folder, a film's in a folder of
        // its own, encoded by this machine's GPU encoder, or by the command
        // line's.
        private static async Task<Func<string, int, int, int, IC3VideoSink>> Sinks(C3DevFlags dev, string folder)
        {
            string ffmpeg = dev.RecordFfmpeg.Length > 0 ? dev.RecordFfmpeg : C3VideoEncoders.Ffmpeg();
            string options, input = string.Empty;
            if (dev.RecordEncoder.Length > 0) options = dev.RecordEncoder;
            else
            {
                IReadOnlyList<C3VideoEncoders.Encoder> candidates = C3VideoEncoders.Candidates(Application.platform);
                (C3VideoEncoders.Encoder? picked, string failure) = await Task.Run(() =>
                {
                    C3VideoEncoders.Encoder? found = C3VideoEncoders.Pick(candidates, each => C3VideoEncoders.Works(ffmpeg, each), out string why);
                    return (found, why);
                });
                if (picked is not { } encoder)
                    throw new C3VideoEncoders.Unavailable(failure, string.Join(", ", candidates.Select(each => each.Name)));
                Debug.Log("C3 record: encoding with " + encoder.Name);
                options = encoder.Options;
                input = encoder.InputOptions;
            }
            return (name, width, height, fps) =>
            {
                string video = Path.Combine(folder, name + ".mp4");
                Directory.CreateDirectory(Path.GetDirectoryName(video)!);
                return new C3VideoRecorder(video, width, height, fps, ffmpeg, options, input);
            };
        }

        private static async Task<Video> RecordReplay(C3UIHost menu, C3DevFlags dev, Func<string, int, int, int, IC3VideoSink> sinks,
            Report report, CancellationToken cancellationToken)
        {
            (int width, int height) = Size(dev.RecordSize);
            if (!(dev.RecordSpeed > 0 && dev.RecordSpeed <= 64))
                throw new C3CommandLineException("-c3-record-speed", "-c3-record-speed is above 0 and at most 64.");
            foreach ((double? seconds, string flag) in new[] { (dev.RecordFrom, "-c3-record-from"), (dev.RecordTo, "-c3-record-to") })
                if (seconds is { } value && !(value >= 0 && value < 1e7))
                    throw new C3CommandLineException(flag, $"{flag} is game seconds from the replay's start.");
            await menu.WatchReplayAsync(dev.Replay);
            // The launch says why it failed in the log and on the menu it returns to.
            if (menu.Session.Match.Current is not ReplayMatch watched)
                throw new InvalidOperationException("The replay did not open: " + dev.Replay);
            // The replay closed under the recording (its window, a failure): it ends.
            void ThrowIfClosed()
            {
                if (menu.Session.Match.Current != watched) throw new InvalidOperationException("The replay closed: " + dev.Replay);
            }
            C3SpectatorControlsPresenter controls;
            IC3ReplayPlayer replay;
            while (true)
            {
                ThrowIfClosed();
                if (menu.SpectatorControls is { Replay: { } shown } presenter && !menu.Session.Flow.Transitioning &&
                    !shown.Rebuilding && !presenter.Seeking)
                {
                    controls = presenter;
                    replay = shown;
                    break;
                }
                await Awaitable.NextFrameAsync(cancellationToken);
            }
            if (replay.IsLiveSpectator) throw new C3CommandLineException("-c3-replay", "-c3-replay records a finished replay, not a live one.");
            ulong first = replay.FirstTick, end = replay.EndTick;
            ulong Tick(double? seconds, ulong otherwise) =>
                seconds is { } value ? first + (ulong)Math.Round(value * replay.TicksPerSecond) : otherwise;
            ulong from = Math.Min(Tick(dev.RecordFrom, first), end), to = Math.Min(Tick(dev.RecordTo, end), end);
            if (to <= from) throw new C3CommandLineException("-c3-record-to", "-c3-record-to is after -c3-record-from, within the replay.");
            PlayerSlotId country = dev.RecordPlayer is { } slot ? new PlayerSlotId((uint)slot)
                : controls.Countries.FirstOrDefault(each => controls.RecordedCamera(each) != null) is { IsValid: true } viewed ? viewed
                : controls.Countries.Count > 0 ? controls.Countries[0]
                : throw new InvalidOperationException("The replay has no country to watch.");
            if (!controls.Countries.Contains(country))
                throw new C3CommandLineException("-c3-record-player", $"No country plays in slot {country.Value}.");

            replay.SetPaused(true);
            if (replay.Tick != from) controls.SeekTo(from);
            while (replay.Rebuilding || controls.Seeking)
            {
                ThrowIfClosed();
                await Awaitable.NextFrameAsync(cancellationToken);
            }
            if (replay.Failure != null) throw new InvalidOperationException("The replay failed: " + replay.Failure);
            report.Player = (int)country.Value;
            report.FromTick = replay.Tick;
            report.TicksPerSecond = replay.TicksPerSecond;
            report.Speed = dev.RecordSpeed;

            string name = Path.GetFileNameWithoutExtension(dev.Replay);
            C3Process process = menu.Session.Process;
            using var take = new C3Recording(sinks(name, width, height, dev.RecordFps),
                new C3VideoTarget(width, height, process.ScreenFrame, process.Graphics, process.UiScale) { InterfaceDrawn = dev.RecordInterface },
                dev.RecordFps, process.Settings, new C3RecordedPlayerCamera(controls, country));
            C3ReplayPlaybackSystem? playback = replay.Client.World.GetExistingSystemManaged<C3ReplayPlaybackSystem>();
            controls.ShowAsPlayed(true);
            try
            {
                take.Begin();
                IReadOnlyDictionary<string, string> drawnWith = process.Settings.Differences();
                // Its own seek settles before the first frame: the follow
                // jumps to the player's camera rather than easing there.
                for (int frame = 0; frame < 4; frame++)
                {
                    take.Before();
                    await Awaitable.NextFrameAsync(cancellationToken);
                }
                replay.SetSpeed((float)dev.RecordSpeed);
                // The playhead advances exactly one video frame's ticks a frame.
                playback?.RecordAt(dev.RecordFps);
                replay.SetPaused(false);
                int logged = 0;
                // The stretch's frames and two seconds more: a playhead that
                // stops short (a stream that never comes) ends the recording.
                long most = (long)Math.Ceiling((to - from) / (double)replay.TicksPerSecond / dev.RecordSpeed * dev.RecordFps) + 2L * dev.RecordFps;
                await take.RecordUntil(() => replay.Tick >= to || replay.Finished || replay.Failure != null, cancellationToken, () =>
                {
                    ThrowIfClosed();
                    if (take.Sink.Frames > most)
                        throw new InvalidOperationException($"The replay stopped at tick {replay.Tick}, short of {to}, after {take.Sink.Frames} frames.");
                    if (take.Sink.Frames < logged + dev.RecordFps * 10) return;
                    logged = take.Sink.Frames;
                    Debug.Log($"C3 record: {logged} frames, tick {replay.Tick} of {to}");
                });
                replay.SetPaused(true);
                if (replay.Failure != null) throw new InvalidOperationException("The replay failed: " + replay.Failure);
                report.ToTick = replay.Tick;
                string video = await take.StopAsync();
                Debug.Log($"C3 record: saved {take.Sink.Frames} frames, {video}");
                return new Video(name, video, width, height, dev.RecordFps, take.Sink.Frames, (take.Sink as C3VideoRecorder)?.Timings,
                    drawnWith);
            }
            finally
            {
                if (playback?.World is { IsCreated: true }) playback.RecordAt(0);
                controls.ShowAsPlayed(false);
            }
        }

        // WIDTHxHEIGHT, as the encoder takes it: a width divisible by 4 and
        // an even height, within what this GPU draws.
        internal static (int Width, int Height) Size(string text)
        {
            string[] parts = text.Split('x', 'X');
            int largest = Math.Min(SystemInfo.maxTextureSize, 8192);
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height) ||
                width % 4 != 0 || height % 2 != 0 || width < 64 || height < 64 || width > largest || height > largest)
                throw new C3CommandLineException("-c3-record-size",
                    $"-c3-record-size is WIDTHxHEIGHT, the width divisible by 4, the height even, 64 to {largest}.");
            return (width, height);
        }

        private sealed class Report
        {
            public string Window = "";
            public string? Replay;
            public string? Scenario;
            public int? Player;
            public ulong? FromTick;
            public ulong? ToTick;
            public int? TicksPerSecond;
            public double? Speed;
            public List<Video> Videos = new();
            public double WallSeconds;
            public string? Failure;
        }

        private sealed class Video
        {
            public Video(string name, string path, int width, int height, int fps, int frames, string? timings,
                IReadOnlyDictionary<string, string> settings)
            {
                Settings = settings;
                Name = name;
                Path = path;
                Width = width;
                Height = height;
                Fps = fps;
                Frames = frames;
                Seconds = frames / (double)fps;
                Timings = timings;
            }

            public string Name;
            public string Path;
            public int Width;
            public int Height;
            public int Fps;
            public int Frames;
            public double Seconds;
            public string? Timings;
            // The settings it was drawn with that differ from the defaults.
            public IReadOnlyDictionary<string, string> Settings;
        }
    }
}
