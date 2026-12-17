// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Rendering;
using C3UI;
using C3UI.Controls.Hud;
using C3UI.Screens.Menu;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The video recorder: a HUD tool window over a replay,
    // opened from the spectator menu. While it is open In and Out are two
    // limiters on the replay window's track, the whole replay at first,
    // and playback that reaches Out stops there. It records that stretch
    // every frame at a fixed rate
    // however fast the machine draws, with the game's sound. Its camera is
    // the watched player's (their recorded camera, fog and view), the
    // viewer's own, or one that follows a unit; Ctrl+1, Ctrl+2 and Ctrl+3
    // switch them, while it records too, and Escape stops it. The video draws
    // at its own size, the interface too, as on a screen that size; the
    // screen shows the video as it is made and a small REC line.
    internal sealed class C3RecorderMode : IDisposable
    {
        // The Record and Cameras windows' width: three native 151px Mini
        // buttons side by side, their gaps, the body's inset and the frame.
        internal const float WindowWidth = 490;

        internal enum CameraMode { Player, Free, Unit }

        private readonly UnitControlView hud;
        private readonly IC3ReplayPlayer replay;
        private readonly C3SpectatorControlsPresenter controls;
        private readonly C3HudReplayWindow? window;
        private readonly C3CheatsDialog dialog;
        private readonly string folder;
        private readonly C3Runtime.C3Settings settings;
        private readonly C3GraphicsSettings graphics;
        private readonly C3ScreenFrame? screen;
        private readonly CancellationToken lifetime;
        // Makes what a recording hands its frames to: path, width, height, frames a second.
        private readonly Func<string, int, int, int, IC3VideoSink> sinks;
        // Finds this machine's encoder once, off the main thread, before the first sink.
        private readonly Func<Task> encoder;
        private CameraMode mode;
        private Entity followed = Entity.Null;
        private Vector3 followedAt;
        private Task? recording;
        private bool stopping;
        private string? lastVideo;
        private bool disposed;

        public C3RecorderMode(UnitControlView hud, IC3ReplayPlayer replay, C3SpectatorControlsPresenter controls,
            C3GraphicsSettings graphics, C3ScreenFrame? screen, string folder, CancellationToken lifetime,
            Func<string, int, int, int, IC3VideoSink> sinks, Func<Task> encoder)
        {
            this.hud = hud;
            this.replay = replay;
            this.controls = controls;
            window = controls.Window;
            this.folder = folder;
            this.graphics = graphics;
            settings = graphics.Settings;
            this.screen = screen;
            this.lifetime = lifetime;
            this.sinks = sinks;
            this.encoder = encoder;
            Page = new C3RecorderPage();
            dialog = new C3CheatsDialog("recorder-dialog", "ui.recorder.title", "Record", Page, WindowWidth);
            dialog.Closed += () => Closed?.Invoke();
            C3Runtime.C3SettingsValues values = settings.Current;
            Page.Show(SizeKey(values.VideoSize), values.VideoWidth, values.VideoHeight, FrameRateOf(values));
            Page.Size.RegisterValueChangedCallback(_ => SaveOutput());
            Page.FrameRate.RegisterValueChangedCallback(_ => SaveOutput());
            Page.CustomWidth.RegisterValueChangedCallback(_ => SaveOutput());
            Page.CustomHeight.RegisterValueChangedCallback(_ => SaveOutput());
            Segments = new C3RecorderSegments(replay, controls, Page, Text,
                line => Page.ShowStatus(line, failure: true));
            Segments.Changed += ShowFirstRange;
            mode = controls.FollowsPlayer ? CameraMode.Player : CameraMode.Free;
            Page.Preview.clicked += () => Preview();
            Page.Record.clicked += () =>
            {
                if (recording is { IsCompleted: false }) Stop();
                else Record();
            };
            replay.SeekStarted += OnSeekStarted;
            if (window != null)
            {
                window.RangeMoved += OnRangeMoved;
                window.KnobMoved += OnKnobMoved;
                window.KnobPressed += OnKnobPressed;
                window.KnobReleased += OnKnobReleased;
            }
            Page.OpenFolder.clicked += () =>
            {
                Directory.CreateDirectory(folder);
                C3FileBrowser.Open(folder, lastVideo);
            };
            hud.ShowWindow(dialog);
            ShowFirstRange();
        }

        internal C3RecorderSegments Segments { get; }

        public UnitControlView Hud => hud;
        public C3RecorderPage Page { get; }
        public event Action? Closed;
        internal CameraMode Mode => mode;
        internal Task? Recording => recording;
        internal string? LastVideo => lastVideo;
        internal (ulong? Start, ulong? End) Range => (Segments.First.Start, Segments.First.End);

        // In and Out of every chosen segment.
        internal void Mark(ulong? from, ulong? to)
        {
            if (from is { } a && to is { } b && b <= a) (from, to) = (to, from);
            Segments.Mark(_ => (from, to));
        }

        // The limiters on the track, put back every frame while the window
        // is open: the replay window rebuilds its track.
        private void ShowLimiters()
        {
            if (disposed) return;
            var (start, end) = EffectiveRange(Segments.First);
            // As the track and its playhead map the replay: from tick 0 to its end.
            double length = Math.Max(1, replay.EndTick);
            window?.ShowRange((float)(start / length), (float)(end / length));
            // While a knob is held its boundary moves alone and the knobs keep
            // their order, so the drag never passes to another.
            if (held is { } drag)
            {
                shownBoundaries[drag.Index] = drag.Now;
                var placed = new List<float>(shownBoundaries.Count);
                foreach (ulong tick in shownBoundaries) placed.Add((float)(tick / length));
                window?.ShowKnobs(placed);
                return;
            }
            // Several chosen: a knob each boundary, one where segments meet.
            boundaries.Clear();
            int chosen = 0;
            foreach (C3RecordingSegment segment in Segments.List.Chosen())
            {
                chosen++;
                foreach (ulong tick in new[] { EffectiveRange(segment).From, EffectiveRange(segment).To })
                    if (!boundaries.Contains(tick)) boundaries.Add(tick);
            }
            boundaries.Sort();
            if (chosen < 2) boundaries.Clear();
            if (Same(boundaries, shownBoundaries)) return;
            shownBoundaries.Clear();
            shownBoundaries.AddRange(boundaries);
            var shares = new List<float>(boundaries.Count);
            foreach (ulong tick in boundaries) shares.Add((float)(tick / length));
            window?.ShowKnobs(boundaries.Count > 0 ? shares : null);
        }

        private readonly List<ulong> boundaries = new(), shownBoundaries = new();

        private static bool Same(List<ulong> a, List<ulong> b)
        {
            if (a.Count != b.Count) return false;
            for (int index = 0; index < a.Count; index++)
                if (a[index] != b[index]) return false;
            return true;
        }

        // A boundary's knob held: the segments whose In and whose Out stood
        // on it as it was pressed, and where the drag has it now.
        private sealed class HeldKnob
        {
            public int Index;
            public ulong Now;
            public readonly List<C3RecordingSegment> Starts = new(), Ends = new();
        }

        private HeldKnob? held;

        private void OnKnobPressed(int index)
        {
            if (index < 0 || index >= shownBoundaries.Count) return;
            ulong at = shownBoundaries[index];
            var knob = new HeldKnob { Index = index, Now = at };
            foreach (C3RecordingSegment segment in Segments.List.Chosen())
            {
                if (EffectiveRange(segment).From == at) knob.Starts.Add(segment);
                if (EffectiveRange(segment).To == at) knob.Ends.Add(segment);
            }
            held = knob;
        }

        private void OnKnobReleased(int index)
        {
            controls.FlushRecorder();
            if (held?.Index != index) return;
            held = null;
            // Boundaries that now coincide share a knob from here on.
            shownBoundaries.Clear();
        }

        // The held boundary dragged: each segment it was pressed on keeps its
        // In before its Out, so the drag stops a tick short of either.
        private void OnKnobMoved(int index, float share)
        {
            if (held is not { } knob || knob.Index != index) return;
            ulong tick = TickAt(share);
            foreach (C3RecordingSegment segment in knob.Starts)
                tick = Math.Min(tick, (segment.End ?? replay.EndTick) - 1);
            foreach (C3RecordingSegment segment in knob.Ends)
                tick = Math.Max(tick, (segment.Start ?? replay.FirstTick) + 1);
            knob.Now = tick;
            Segments.Mark(segment =>
            {
                ulong? start = segment.Start, end = segment.End;
                if (knob.Starts.Contains(segment)) start = tick;
                if (knob.Ends.Contains(segment)) end = tick;
                return (start, end);
            });
        }

        // The first chosen segment's In and Out, on the timeline, and the
        // stretch playback keeps to.
        private void ShowFirstRange()
        {
            C3RecordingSegment first = Segments.First;
            var (start, end) = EffectiveRange(first);
            controls.Bounds = (start, end);
            bool busy = recording is { IsCompleted: false } || previewing is { IsCompleted: false };
            // The playhead follows the end that moved, as an editor's does,
            // so the frame at the new In or Out shows; else it stays where
            // the viewer left it, inside the stretch or not.
            if (!busy)
            {
                if (first == shownFirst && start != shownRange.Start) scrubTo = start;
                else if (first == shownFirst && end != shownRange.End) scrubTo = end;
            }
            shownFirst = first;
            shownRange = (start, end);
            ShowLimiters();
        }

        // The segment and the In and Out last shown, and where the playhead goes next.
        private C3RecordingSegment? shownFirst;
        private (ulong Start, ulong End) shownRange;
        private ulong? scrubTo;

        // Once the replay is free to seek: a drag of a limiter asks often,
        // and only the latest stands.
        private void Scrub()
        {
            if (scrubTo is not { } tick || replay.Rebuilding || controls.Seeking ||
                recording is { IsCompleted: false } || previewing is { IsCompleted: false }) return;
            scrubTo = null;
            if (replay.Tick != tick) SeekOwn(tick);
        }

        // A seek the recorder makes itself, which a preview does not take for the viewer's.
        private void SeekOwn(ulong tick)
        {
            ownSeek = true;
            try { replay.Seek(tick); }
            finally { ownSeek = false; }
        }

        private bool ownSeek;
        // The viewer sought since a segment began to play.
        private bool sought;
        // The tick drawn last frame while playing, null across a seek: where
        // playback came from as it reaches Out.
        private ulong? playedFrom;

        // The viewer's own seek wins over a limiter's scrub still waiting,
        // and leaves where the recorder stopped playback behind.
        private void OnSeekStarted()
        {
            playedFrom = null;
            if (ownSeek) return;
            sought = true;
            scrubTo = null;
            controls.StoppedAt = null;
        }

        private ulong TickAt(float share) =>
            Math.Max(replay.FirstTick, (ulong)Math.Round(Mathf.Clamp01(share) * (double)replay.EndTick));

        private void OnRangeMoved(bool isIn, float share)
        {
            ulong tick = TickAt(share);
            Segments.Mark(segment => isIn
                ? (segment.End is { } to && tick >= to ? to - 1 : tick, segment.End)
                : (segment.Start, segment.Start is { } from && tick <= from ? from + 1 : tick));
        }

        // The camera: the watched player's, the viewer's own, or one on the selected unit.
        internal void Choose(CameraMode chosen)
        {
            followed = Entity.Null;
            switch (chosen)
            {
                case CameraMode.Player:
                    if (replay.Watched.IsValid) controls.WatchCountry(replay.Watched);
                    else controls.FollowPlayer();
                    break;
                case CameraMode.Free:
                    controls.FreeCamera();
                    break;
                case CameraMode.Unit:
                    followed = Selected();
                    if (followed == Entity.Null)
                    {
                        Page.ShowStatus(Text("ui.recorder.no_unit", "Select a unit to follow."), failure: true);
                        return;
                    }
                    controls.FreeCamera();
                    followedAt = Position(followed);
                    break;
            }
            mode = chosen;
        }

        // The first unit the viewer has selected.
        private Entity Selected()
        {
            EntityManager entities = replay.Client.World.EntityManager;
            using EntityQuery selected = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> found = selected.ToEntityArray(Allocator.Temp);
            return found.Length > 0 ? found[0] : Entity.Null;
        }

        private Vector3 Position(Entity entity) =>
            replay.Client.World.EntityManager.GetComponentData<LocalTransform>(entity).Position;

        // The camera moves as the followed unit does, keeping its height and angle.
        private void FollowUnit()
        {
            if (mode != CameraMode.Unit || followed == Entity.Null) return;
            EntityManager entities = replay.Client.World.EntityManager;
            if (!entities.Exists(followed) || !entities.HasComponent<LocalTransform>(followed))
            {
                followed = Entity.Null;
                return;
            }
            Vector3 at = Position(followed);
            Camera.main.transform.position += at - followedAt;
            followedAt = at;
        }

        public void Update()
        {
            if (disposed) return;
            // A player chosen in the players window, or the camera moved by hand.
            CameraMode now = mode == CameraMode.Unit && !controls.FollowsPlayer ? CameraMode.Unit
                : controls.FollowsPlayer ? CameraMode.Player : CameraMode.Free;
            if (now != mode)
            {
                mode = now;
                }
            if (!hud.IsTypingBlocked && Keyboard.current is { } keyboard && keyboard.ctrlKey.isPressed)
            {
                if (keyboard.digit1Key.wasPressedThisFrame) Choose(CameraMode.Player);
                else if (keyboard.digit2Key.wasPressedThisFrame) Choose(CameraMode.Free);
                else if (keyboard.digit3Key.wasPressedThisFrame) Choose(CameraMode.Unit);
            }
            // While the window is open the limiters show, from its range alone,
            // whatever rebuilt the track or the window meanwhile.
            ShowLimiters();
            Scrub();
            // Playback that reaches Out stops there while the window is open;
            // from a seek past Out it plays on.
            bool settled = !replay.Rebuilding && !controls.Seeking;
            if (recording is not { IsCompleted: false } && previewing is not { IsCompleted: false } && settled && !replay.IsPaused &&
                EffectiveRange(Segments.First).To is var stop && playedFrom < stop && replay.Tick >= stop)
            {
                replay.SetPaused(true);
                controls.StoppedAt = replay.Tick;
            }
            playedFrom = settled && !replay.IsPaused ? replay.Tick : null;
            FollowUnit();
        }

        internal Task Record()
        {
            if (previewing is { IsCompleted: false }) return previewing;
            if (recording is { IsCompleted: false }) return recording;
            recording = RecordAsync();
            return recording;
        }

        internal void Stop() => stopping = true;

        // The output settings as the viewer left them, kept for the next video.
        private void SaveOutput()
        {
            C3Runtime.C3SettingsValues values = settings.Current;
            values.VideoSize = SizeOf(Page.Size.value);
            Vector2Int custom = Page.Custom;
            if (custom.x >= MinimumSide && custom.y >= MinimumSide) (values.VideoWidth, values.VideoHeight) = (custom.x, custom.y);
            if (int.TryParse(Page.FrameRate.value, NumberStyles.None, CultureInfo.InvariantCulture, out int fps)) values.VideoFrameRate = fps;
            settings.Save(values);
        }

        private (ulong From, ulong To) EffectiveRange(C3RecordingSegment segment) =>
            segment.EffectiveRange(replay.FirstTick, replay.EndTick);

        private const int MinimumSide = 16;
        // GPU H.264 encoders take no side past this, and their probe's small
        // picture does not show it: a larger window must pick a size.
        private const int MaximumSide = 4096;

        private static int FrameRateOf(C3Runtime.C3SettingsValues values) => values.VideoFrameRate is 30 or 60 ? values.VideoFrameRate : 60;

        private string Text(string key, string fallback) => C3UI.Localization.C3UiText.KeyOf(Page, key, fallback);

        // The output settings' choice for a size, and back.
        private static string SizeKey(C3Runtime.C3VideoSize size) => size switch
        {
            C3Runtime.C3VideoSize.FullHd => "1920x1080",
            C3Runtime.C3VideoSize.Qhd => "2560x1440",
            C3Runtime.C3VideoSize.Uhd => "3840x2160",
            C3Runtime.C3VideoSize.Custom => "custom",
            _ => "window"
        };

        private static C3Runtime.C3VideoSize SizeOf(string key) => key switch
        {
            "1920x1080" => C3Runtime.C3VideoSize.FullHd,
            "2560x1440" => C3Runtime.C3VideoSize.Qhd,
            "3840x2160" => C3Runtime.C3VideoSize.Uhd,
            "custom" => C3Runtime.C3VideoSize.Custom,
            _ => C3Runtime.C3VideoSize.Window
        };

        // The video's size: the window's or the one chosen, as NV12 takes it.
        private Vector2Int VideoSize(C3Runtime.C3SettingsValues values)
        {
            Vector2Int size = values.VideoSize switch
            {
                C3Runtime.C3VideoSize.FullHd => new Vector2Int(1920, 1080),
                C3Runtime.C3VideoSize.Custom => new Vector2Int(values.VideoWidth, values.VideoHeight),
                C3Runtime.C3VideoSize.Qhd => new Vector2Int(2560, 1440),
                C3Runtime.C3VideoSize.Uhd => new Vector2Int(3840, 2160),
                _ => new Vector2Int(Screen.width, Screen.height)
            };
            // NV12 halves the chroma both ways, and the feed packs four pixels a word.
            return new Vector2Int(size.x / 4 * 4, size.y / 2 * 2);
        }

        // The viewer's camera before segments play: the replay's own camera,
        // which segments that take it get back whatever the ones before them
        // did, and the viewer gets back after them.
        private readonly struct Viewer
        {
            public Viewer(CameraMode mode, PlayerSlotId watched, C3CameraPose shot, int? shotHeight, float speed)
            {
                Mode = mode;
                Watched = watched;
                Shot = shot;
                ShotHeight = shotHeight;
                Speed = speed;
            }

            public readonly CameraMode Mode;
            public readonly PlayerSlotId Watched;
            public readonly C3CameraPose Shot;
            // The screen height Shot's projection was figured for.
            public readonly int? ShotHeight;
            public readonly float Speed;
        }

        // The replay and its controls still stand: a closed window gives the
        // viewer back their view, a closed replay has none to give.
        private bool Restorable => !lifetime.IsCancellationRequested && replay.Client.State != WorldSessionState.Disposed &&
            controls.Replay == replay && !replay.Closed;

        private Viewer CaptureViewer()
        {
            shownEnd = null;
            return new Viewer(mode, replay.Watched, C3CameraPose.Of(Camera.main), C3CameraPose.FiguredHeight(Camera.main), replay.Speed);
        }

        // The camera the last segment played ended on, and its Out.
        private (C3SegmentCamera Camera, ulong Tick)? shownEnd;

        private void RestoreViewer(Viewer viewer)
        {
            if (viewer.Watched != replay.Watched)
            {
                if (viewer.Watched.IsValid) controls.WatchCountry(viewer.Watched);
                else controls.Watch(0);
            }
            if (viewer.Mode == CameraMode.Free) viewer.Shot.Apply(Camera.main);
            else viewer.Shot.ApplyFocal(Camera.main);
            Choose(viewer.Mode);
            replay.SetSpeed(viewer.Speed);
        }

        // The first segment starts at the playhead where it has no In, the
        // others at the replay's start; each runs to its Out, or the end.
        private List<(C3RecordingSegment Segment, ulong From, ulong To)> Plan(IEnumerable<C3RecordingSegment> segments)
        {
            var plan = new List<(C3RecordingSegment Segment, ulong From, ulong To)>();
            foreach (C3RecordingSegment segment in segments)
            {
                var (from, to) = segment.EffectiveRange(replay.FirstTick, replay.EndTick,
                    plan.Count == 0 ? replay.Tick : replay.FirstTick);
                if (segment.Start == null && from >= to)
                    (from, to) = segment.EffectiveRange(replay.FirstTick, replay.EndTick, replay.FirstTick);
                if (from < to) plan.Add((segment, from, to));
            }
            return plan;
        }

        // One segment played with its camera from startAt, its start or a
        // tick within it, to its end: ready runs once the replay stands
        // there, before each frame draws, and after it has. With
        // followSeeks a seek by the viewer ends it early: true then.
        private async Task<bool> PlaySegment(C3RecordingSegment segment, ulong from, ulong to, ulong startAt, Viewer viewer,
            Func<Task> ready, Action before, Action after, bool followSeeks = false)
        {
            replay.SetPaused(true);
            // The segment before left the camera on this view, here: it
            // starts from the camera as drawn, which eases between samples.
            bool handoff = shownEnd is { } shown && shown.Camera.Same(segment.StartCamera) && shown.Tick == from &&
                from == startAt && from == replay.Tick;
            shownEnd = null;
            sought = false;
            if (startAt != replay.Tick) SeekOwn(startAt);
            // Until the seek has drawn everything, as the "Seeking…" line waits.
            while (!stopping && (replay.Rebuilding || controls.Seeking)) await Awaitable.NextFrameAsync(lifetime);
            if (stopping || !Restorable) return false;
            bool Sought() => followSeeks && sought;
            if (Sought()) return true;
            // Where a player's view the segment arrives at stands at its end,
            // read for the players who control it at the start.
            Task<C3ReplayPlayback.ViewOf?>? end;
            using (var reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime))
            {
                end = Segments.ReadEnd(segment, from, to, reading.Token);
                try
                {
                    while (!stopping && !Sought() && end is { IsCompleted: false }) await Awaitable.NextFrameAsync(lifetime);
                }
                finally { reading.Cancel(); }
            }
            // Stopped, or the replay gone with its controls: no camera to set.
            if (stopping || !Restorable) return false;
            if (Sought()) return true;
            // The replay's own where both ends are, a player's own view where
            // both are that player's, else posed here every frame.
            bool live = segment.StartCamera is C3SegmentCamera.Live && segment.EndCamera is C3SegmentCamera.Live;
            bool watched = segment.StartCamera is C3SegmentCamera.Player && segment.EndCamera.Same(segment.StartCamera);
            if (live) RestoreViewer(viewer);
            else if (watched) controls.WatchCountry(((C3SegmentCamera.Player)segment.StartCamera).Slot);
            else controls.FreeCamera();
            // The camera as drawn before the video's target takes it; the path
            // pinned once it has, for the height the video draws at. The
            // viewer's own camera too keeps the view they saw.
            C3CameraPose drawn = C3CameraPose.Of(Camera.main);
            int? drawnHeight = C3CameraPose.FiguredHeight(Camera.main);
            await ready();
            int shownHeight = C3RecorderSegments.ShownHeight;
            C3SegmentPath path = Segments.Path(segment, end, drawn.For(drawnHeight, shownHeight), handoff);
            C3CameraPose shot = viewer.Shot.For(viewer.ShotHeight, shownHeight);
            C3CameraPose Pose(float share) => path.At(camera => Segments.Resolve(camera, shot), share);
            replay.SetSpeed(segment.Speed);
            replay.SetPaused(false);
            // Ticks come at the simulation's rate; the camera moves every frame between them.
            double at = startAt;
            while (!stopping)
            {
                before();
                if (live) FollowUnit();
                else if (!watched)
                {
                    Pose((float)((at - from) / Math.Max(1, to - from))).Apply(Camera.main);
                }
                await Awaitable.NextFrameAsync(lifetime);
                // The viewer sought: the playhead stays where they asked.
                if (Sought()) return true;
                if (replay.Tick >= to || replay.Finished || replay.Failure != null) break;
                at = Math.Clamp(at + Time.deltaTime * replay.Speed * replay.TicksPerSecond, replay.Tick, replay.Tick + 1d);
                after();
            }
            replay.SetPaused(true);
            // The last frame drawn fell short of Out: the camera stands at the
            // segment's end, where the next one takes it from.
            if (!stopping && !live && !watched && Restorable) Pose(1).Apply(Camera.main);
            // A fast frame can carry the playback clock past Out before
            // this continuation pauses it. Leave the shown frame at Out.
            if (!stopping && Restorable && replay.Failure == null && replay.Tick > to)
            {
                SeekOwn(to);
                while (!stopping && (replay.Rebuilding || controls.Seeking)) await Awaitable.NextFrameAsync(lifetime);
                if (Sought()) return true;
            }
            // The seek back redraws the view: no camera to hand on from.
            else if (!stopping) shownEnd = (segment.EndCamera, replay.Tick);
            return false;
        }

        // The chosen segments played on screen, in list order, as a video
        // would show them, without recording; Preview again or Escape stops.
        internal Task Preview()
        {
            if (previewing is { IsCompleted: false })
            {
                stopping = true;
                return previewing;
            }
            if (recording is { IsCompleted: false }) return Task.CompletedTask;
            previewing = PreviewAsync();
            return previewing;
        }

        private Task? previewing;

        private async Task PreviewAsync()
        {
            stopping = false;
            Viewer viewer = CaptureViewer();
            IDisposable? escape = C3Layers.Of(Page)?.Push(() =>
            {
                stopping = true;
                return true;
            });
            Page.ShowPreviewing(true);
            bool ended = false;
            try
            {
                var chosen = new HashSet<C3RecordingSegment>(Segments.List.Chosen());
                var plan = Plan(Segments.List.All).FindAll(step => chosen.Contains(step.Segment));
                int index = 0;
                ulong? startAt = null;
                while (index < plan.Count && !stopping)
                {
                    (C3RecordingSegment segment, ulong from, ulong to) = plan[index];
                    bool interrupted = await PlaySegment(segment, from, to, startAt ?? from, viewer,
                        () => Task.CompletedTask, () => { }, () => { }, followSeeks: true);
                    if (replay.Failure != null || stopping || !Restorable) break;
                    if (!interrupted)
                    {
                        (index, startAt) = (index + 1, null);
                        ended = index == plan.Count;
                        continue;
                    }
                    // The viewer sought: once the seek lands, on from where it
                    // went, among the segments chosen then, which a segment's
                    // seek button may have changed.
                    controls.Pause();
                    while (!stopping && (replay.Rebuilding || controls.Seeking)) await Awaitable.NextFrameAsync(lifetime);
                    if (stopping || !Restorable) break;
                    plan = ChosenStretches();
                    (index, startAt) = Resume(plan, replay.Tick);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                Page.ShowStatus(exception.Message, failure: true);
            }
            finally
            {
                escape?.Dispose();
                // Also when the window closed meanwhile: the view goes back as
                // it was before it, and the replay stays paused where the
                // preview stopped, a scrub asked meanwhile dropped.
                if (Restorable)
                {
                    RestoreViewer(viewer);
                    scrubTo = null;
                    controls.Pause();
                    // Continue after the last segment's end plays the stretch again.
                    if (ended) controls.StoppedAt = replay.Tick;
                }
                // Preview and Record answer again once all is back.
                if (!disposed) Page.ShowPreviewing(false);
            }
        }

        // The chosen segments' stretches as the timeline shows them, in list order.
        private List<(C3RecordingSegment Segment, ulong From, ulong To)> ChosenStretches()
        {
            var chosen = new HashSet<C3RecordingSegment>(Segments.List.Chosen());
            var stretches = new List<(C3RecordingSegment Segment, ulong From, ulong To)>();
            foreach (C3RecordingSegment segment in Segments.List.All)
            {
                if (!chosen.Contains(segment)) continue;
                var (from, to) = EffectiveRange(segment);
                if (from < to) stretches.Add((segment, from, to));
            }
            return stretches;
        }

        // Where a preview goes on after the viewer sought to this tick: the
        // segment there, the first chosen one if it is among them, else the one
        // there that starts latest; between segments the next one's start;
        // past them all, nowhere (the count).
        private (int Index, ulong? StartAt) Resume(List<(C3RecordingSegment Segment, ulong From, ulong To)> plan, ulong tick)
        {
            int found = plan.FindIndex(step => step.Segment == Segments.First && step.From <= tick && tick < step.To);
            if (found < 0)
                for (int index = 0; index < plan.Count; index++)
                    if (plan[index].From <= tick && tick < plan[index].To && (found < 0 || plan[index].From > plan[found].From)) found = index;
            if (found >= 0) return (found, tick);
            int next = -1;
            for (int index = 0; index < plan.Count; index++)
                if (plan[index].From > tick && (next < 0 || plan[index].From < plan[next].From)) next = index;
            return next >= 0 ? (next, plan[next].From) : (plan.Count, null);
        }

        private async Task RecordAsync()
        {
            Page.ShowStatus(null);
            C3Runtime.C3SettingsValues output = settings.Current;
            Vector2Int size = VideoSize(output);
            int fps = FrameRateOf(output);
            int largest = Math.Min(SystemInfo.maxTextureSize, MaximumSide);
            if (size.x < MinimumSide || size.y < MinimumSide || size.x > largest || size.y > largest)
            {
                Page.ShowStatus(Text("ui.recorder.bad_size", "The video size is not one this GPU draws.") + $" ({MinimumSide}–{largest})", failure: true);
                return;
            }
            var plan = Plan(Segments.List.All);
            if (plan.Count == 0) return;
            ulong total = 0;
            double seconds = 0;
            foreach ((C3RecordingSegment segment, ulong from, ulong to) in plan)
            {
                total += to - from;
                seconds += (to - from) / (double)replay.TicksPerSecond / Math.Max(.01f, segment.Speed);
            }
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture) + ".mp4");
            IC3VideoSink? sink = null;
            C3VideoTarget? target = null;
            IDisposable? readouts = null;
            IDisposable? escape = null;
            RecordingOverlay? overlay = null;
            bool paused = replay.IsPaused;
            int captureFramerate = Time.captureFramerate;
            Viewer viewer = CaptureViewer();
            bool restoreLive = false;
            stopping = false;
            try
            {
                Page.ShowStatus(Text("ui.recorder.checking_encoder", "Checking the encoder…"));
                await encoder();
                // Closed or stopped meanwhile: nothing starts.
                if (disposed || stopping || lifetime.IsCancellationRequested) return;
                Page.ShowStatus(null);
                sink = sinks(path, size.x, size.y, fps);
                replay.SetPaused(true);
                // Escape ends the video, through the dialog layers as every Escape goes.
                escape = C3Layers.Of(Page)?.Push(() =>
                {
                    Stop();
                    return true;
                });
                controls.ShowAsPlayed(true);
                Page.ShowRecording(true);
                Segments.Panel.ShowRecording(true);
                dialog.style.visibility = Visibility.Hidden;
                target = new C3VideoTarget(size.x, size.y, screen, graphics) { InterfaceDrawn = plan[0].Segment.InterfaceShown };
                target.Start();
                // The frame rate a recording draws at is no reading for its video.
                C3Runtime.C3SettingsValues shown = settings.Current;
                shown.ShowFps = shown.ShowPing = shown.ShowTick = false;
                readouts = settings.OverrideInMemory(shown, notifyChanges: true);
                overlay = new RecordingOverlay(hud, target.Frame, Text("ui.recorder.escape_stops", "Esc stops"));
                target.Show(overlay.Document);
                string length = C3HudReplayWindow.Clock(TimeSpan.FromSeconds(seconds));
                ulong done = 0;
                bool started = false;
                foreach ((C3RecordingSegment segment, ulong from, ulong to) in plan)
                {
                    if (stopping) break;
                    restoreLive = true;
                    await PlaySegment(segment, from, to, from, viewer,
                        async () =>
                        {
                            target.InterfaceDrawn = segment.InterfaceShown;
                            target.Attach();
                            if (started) return;
                            // The frame drawn next is the first frame of the video.
                            await Awaitable.NextFrameAsync(lifetime);
                            // Game time moves one video frame a frame, however long the frame takes.
                            Time.captureFramerate = fps;
                            sink.Start();
                            started = true;
                        },
                        () => target.Attach(),
                        () =>
                        {
                            sink.Capture(target.Frame);
                            overlay.Show(C3HudReplayWindow.Clock(TimeSpan.FromSeconds(sink.Seconds)), length,
                                Mathf.Clamp01((float)(done + replay.Tick - from) / Math.Max(1, total)));
                        });
                    sink.Pause();
                    done += to - from;
                    if (replay.Failure != null) break;
                }
                replay.SetPaused(true);
                if (replay.Failure != null) throw new InvalidOperationException("The replay failed: " + replay.Failure);
                // The screen and the window come back at once; the video is
                // finished off the main thread meanwhile.
                Restore();
                Page.ShowStatus(Text("ui.recorder.saving", "Saving…"));
                lastVideo = await sink.StopAsync();
                Page.ShowStatus(Text("ui.recorder.saved", "Saved %file%").Replace("%file%",
                    Path.Combine(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), Path.GetFileName(lastVideo))));
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (C3VideoEncoders.Unavailable unavailable)
            {
                Debug.LogWarning("C3 video: " + unavailable.Message);
                Page.ShowStatus(Text("ui.recorder.no_encoder",
                    "No GPU video encoder works on this machine (tried %tried%). Recording needs an NVIDIA, AMD or Intel GPU with a video encoder, or a Mac.")
                    .Replace("%tried%", unavailable.Tried), failure: true);
            }
            catch (Exception exception)
            {
                // The cause in full in the log; its message in the window.
                Debug.LogException(exception);
                Page.ShowStatus(exception.InnerException is { } cause ? exception.Message + " " + cause.Message : exception.Message, failure: true);
            }
            finally
            {
                try { Restore(); }
                finally { sink?.Dispose(); }
                if (Restorable)
                {
                    if (restoreLive) RestoreViewer(viewer);
                    replay.SetPaused(paused);
                }
            }

            // Once, when the frames stop or the recording fails.
            void Restore()
            {
                try { readouts?.Dispose(); }
                finally
                {
                    readouts = null;
                    target?.Dispose();
                    target = null;
                }
                escape?.Dispose();
                escape = null;
                Time.captureFramerate = captureFramerate;
                overlay?.Dispose();
                overlay = null;
                // The view comes back whatever closed the window meanwhile.
                controls.ShowAsPlayed(false);
                if (disposed) return;
                Page.ShowRecording(false);
                Segments.Panel.ShowRecording(false);
                dialog.style.visibility = StyleKeyword.Null;
            }
        }

        public void Dispose()
        {
            controls.FlushRecorder();
            if (disposed) return;
            disposed = true;
            stopping = true;
            controls.Bounds = null;
            replay.SeekStarted -= OnSeekStarted;
            if (window != null)
            {
                window.RangeMoved -= OnRangeMoved;
                window.KnobMoved -= OnKnobMoved;
                window.KnobPressed -= OnKnobPressed;
                window.KnobReleased -= OnKnobReleased;
                window.ShowKnobs(null);
                window.ShowRange(null, null);
            }
            Segments.Dispose();
            hud.HideWindow(dialog);
            dialog.RemoveFromHierarchy();
        }

        // While it records, the screen shows the video as it is made and,
        // in a corner, how far it has come; the video shows neither.
        private sealed class RecordingOverlay : IDisposable
        {
            private readonly GameObject root;
            private readonly C3HudRecordingIndicator indicator = new();
            private readonly RenderTexture frame;
            // The video frame holds display values already (its gamma is
            // applied in it); read as sRGB, the screen shows them as they are.
            private readonly RenderTexture preview;

            public RecordingOverlay(UnitControlView hud, RenderTexture frame, string hint)
            {
                this.frame = frame;
                preview = new RenderTexture(frame.width, frame.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                    { name = "C3 recording preview" };
                preview.Create();
                root = new GameObject("C3 recording overlay") { hideFlags = HideFlags.DontSave };
                Document = root.AddComponent<UIDocument>();
                Document.panelSettings = hud.GetComponent<UIDocument>().panelSettings;
                Document.sortingOrder = 1000;
                VisualElement screen = Document.rootVisualElement;
                screen.style.flexGrow = 1;
                screen.pickingMode = PickingMode.Ignore;
                var picture = new Image { image = preview, scaleMode = ScaleMode.ScaleToFit, name = "recorder-overlay-picture" };
                picture.style.position = UnityEngine.UIElements.Position.Absolute;
                picture.style.left = picture.style.right = picture.style.top = picture.style.bottom = 0;
                picture.style.backgroundColor = Color.black;
                screen.Add(picture);
                indicator.Hint.text = hint;
                screen.Add(indicator);
            }

            public UIDocument Document { get; }

            public void Show(string elapsed, string? total, float? share)
            {
                Graphics.CopyTexture(frame, preview);
                indicator.Show(elapsed, total, share);
            }

            public void Dispose()
            {
                UnityEngine.Object.Destroy(root);
                preview.Release();
                UnityEngine.Object.Destroy(preview);
            }
        }
    }
}
