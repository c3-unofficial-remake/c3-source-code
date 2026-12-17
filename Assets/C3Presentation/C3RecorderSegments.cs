// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3UI;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3UI.Screens.Menu;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The recorder's segments: the list in the Record window,
    // the chosen segments' stretches on the timeline, and each segment's
    // camera while a video records it; placed cameras come from the replay's
    // Cameras window (C3CamerasMode).
    internal sealed class C3RecorderSegments : IDisposable
    {
        private (ulong From, ulong To) Range(C3RecordingSegment segment) =>
            segment.EffectiveRange(replay.FirstTick, replay.EndTick);

        private const string LiveKey = "live", SquadKey = "squad", PlayerPrefix = "player:", PlacedPrefix = "placed:";
        // Units of a squad camera a seek rebuilt are looked for again no
        // oftener than this, in frames.
        private const int SquadSearchFrames = 30;

        private readonly IC3ReplayPlayer replay;
        private readonly C3SpectatorControlsPresenter controls;
        private readonly C3HudReplayWindow? window;
        private readonly Func<string, string, string> text;
        private readonly Action<string> fail;
        private readonly C3PlacedCameras placed;
        private readonly Dictionary<WorldEntityId, Entity> squadEntities = new();
        private int nextSquadSearch;

        public C3RecorderSegments(IC3ReplayPlayer replay, C3SpectatorControlsPresenter controls, C3RecorderPage page,
            Func<string, string, string> text, Action<string> fail)
        {
            this.replay = replay;
            this.controls = controls;
            window = controls.Window;
            this.text = text;
            this.fail = fail;
            // The replay's, so closing the Record window keeps them.
            List = controls.RecordingSegments;
            // Under the video's output, over Record.
            Panel = new C3RecorderSegmentsPanel(page);
            // Their texts in the window's language, which it has once shown.
            page.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                ShowCameras();
                Show();
            });
            placed = controls.PlacedCameras;
            placed.Changed += OnCamerasChanged;
            placed.Removed += Forget;
            // Cameras deleted while the window was closed.
            foreach (C3RecordingSegment segment in List.All)
                foreach (C3SegmentCamera camera in new[] { segment.StartCamera, segment.EndCamera })
                    if (camera is C3SegmentCamera.Placed gone && !placed.All.Contains(gone.Camera)) Forget(gone.Camera);
            Panel.List.RowClicked += (index, toggle, run) =>
            {
                List.Select(index, toggle, run);
                Show();
            };
            // The segment chosen alone, the playhead at its start; Preview does not start.
            Panel.List.RowButtonClicked += index =>
            {
                List.Select(index, toggle: false, run: false);
                Show();
                controls.SeekTo(Range(List.All[index]).From);
            };
            Panel.AddSegment.clicked += () => Change(() => List.Add(replay.FirstTick, replay.EndTick));
            Panel.RemoveSegment.clicked += () => Change(List.Remove);
            Panel.List.RowsDropped += before => Change(() => List.MoveTo(before));
            Panel.TimeEntered += EnterTime;
            Panel.TimeStepped += StepTime;
            Panel.InCurrent.clicked += () => SetToPlayhead(Panel.In);
            Panel.OutCurrent.clicked += () => SetToPlayhead(Panel.Out);
            Panel.Changed += Show;
            Panel.StartCamera.RegisterValueChangedCallback(evt => ChooseCamera(evt.newValue, true));
            Panel.EndCamera.RegisterValueChangedCallback(evt => ChooseCamera(evt.newValue, false));
            Panel.Easing.RegisterValueChangedCallback(evt => Change(() =>
            {
                if (evt.newValue == C3RecorderSegmentsPanel.Mixed) return;
                foreach (C3RecordingSegment segment in List.Chosen())
                    segment.Easing = evt.newValue == "linear" ? C3SegmentEasing.Linear : C3SegmentEasing.Smooth;
            }));
            Panel.Speed.RegisterValueChangedCallback(evt => Change(() =>
            {
                if (!float.TryParse(evt.newValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float speed)) return;
                foreach (C3RecordingSegment segment in List.Chosen()) segment.Speed = speed;
            }));
            Panel.Interface.RegisterValueChangedCallback(evt => Change(() =>
            {
                foreach (C3RecordingSegment segment in List.Chosen()) segment.InterfaceShown = evt.newValue;
            }));
            ShowCameras();
            Show();
        }

        public C3RecordingSegments List { get; }
        public C3RecorderSegmentsPanel Panel { get; }

        // The first chosen segment, whose In and Out the window's knobs hold.
        public C3RecordingSegment First
        {
            get
            {
                foreach (C3RecordingSegment segment in List.Chosen()) return segment;
                return List.All[0];
            }
        }

        private void OnCamerasChanged()
        {
            ShowCameras();
            Show();
        }

        // Segments that used a removed camera take the replay's own instead.
        private void Forget(C3PlacedCamera camera)
        {
            foreach (C3RecordingSegment segment in List.All)
            {
                if (segment.StartCamera is C3SegmentCamera.Placed start && start.Camera == camera) segment.StartCamera = new C3SegmentCamera.Live();
                if (segment.EndCamera is C3SegmentCamera.Placed end && end.Camera == camera) segment.EndCamera = new C3SegmentCamera.Live();
            }
        }

        // One of the camera choices, for every chosen segment's start or end.
        public void ChooseCamera(string key, bool start)
        {
            C3SegmentCamera? camera = key == C3RecorderSegmentsPanel.Mixed ? null : CameraOf(key);
            if (camera == null)
            {
                Show();
                return;
            }
            Change(() =>
            {
                foreach (C3RecordingSegment segment in List.Chosen())
                {
                    if (start) segment.StartCamera = camera;
                    else segment.EndCamera = camera;
                }
            });
        }

        // In and Out for every chosen segment; null leaves one as it is.
        public void Mark(Func<C3RecordingSegment, (ulong? Start, ulong? End)> range) => Change(() =>
        {
            foreach (C3RecordingSegment segment in List.Chosen()) (segment.Start, segment.End) = range(segment);
        });

        // How long the video shows the segment, at its speed.
        internal double VideoSeconds(C3RecordingSegment segment)
        {
            var (from, to) = Range(segment);
            return (to - (double)from) / replay.TicksPerSecond / Math.Max(.01f, segment.Speed);
        }

        private void SetToPlayhead(C3Input field)
        {
            ulong first = replay.FirstTick, last = replay.EndTick;
            if (last <= first) return;
            ulong tick = Math.Clamp(replay.Tick, first, last);
            Change(() =>
            {
                foreach (C3RecordingSegment segment in List.Chosen()) SetBoundary(segment, field, tick, first, last);
            });
            controls.FlushRecorder();
        }

        private void SetBoundary(C3RecordingSegment segment, C3Input field, ulong? tick, ulong first, ulong last)
        {
            if (field == Panel.In)
            {
                ulong end = Math.Clamp(segment.End ?? last, first + 1, last);
                if (tick.HasValue && segment.End <= first) segment.End = end;
                segment.Start = tick is { } at ? Math.Min(at, end - 1) : null;
            }
            else
            {
                ulong start = Math.Clamp(segment.Start ?? first, first, last - 1);
                if (tick.HasValue && segment.Start >= last) segment.Start = start;
                segment.End = tick is { } at ? Math.Max(at, start + 1) : null;
            }
        }

        // A time typed into In, Out or Length, for every chosen segment; Length moves Out.
        private void EnterTime(object target, C3UI.Controls.C3Input field, double? seconds) => Change(() =>
        {
            if (target is not IReadOnlyList<C3RecordingSegment> segments) return;
            ulong first = replay.FirstTick, last = Math.Max(replay.EndTick, first + 1);
            // In whole ticks within the replay, in double first so no typed
            // number overflows.
            ulong? tick = seconds is { } typed ? (ulong)Math.Clamp(Math.Round(typed * replay.TicksPerSecond), first, last) : null;
            foreach (C3RecordingSegment segment in segments)
            {
                if (!List.All.Contains(segment)) continue;
                ulong start = Math.Min(segment.Start ?? first, last - 1);
                if (field == Panel.In || field == Panel.Out) SetBoundary(segment, field, tick, first, last);
                else if (seconds is { } length)
                {
                    // The video's length, at the segment's speed.
                    double ticks = Math.Clamp(Math.Round(length * replay.TicksPerSecond * segment.Speed), 1, last - start);
                    segment.End = start + (ulong)ticks;
                }
            }
        });

        // Up or Down in In, Out or Length: a tick, a second with Shift; a
        // length moves Out. Each segment keeps its In before its Out.
        private void StepTime(object target, C3UI.Controls.C3Input field, int direction, bool second) => Change(() =>
        {
            if (target is not IReadOnlyList<C3RecordingSegment> segments) return;
            ulong first = replay.FirstTick, last = Math.Max(replay.EndTick, first + 1);
            long step = direction * (second ? (long)replay.TicksPerSecond : 1);
            foreach (C3RecordingSegment segment in segments)
            {
                if (!List.All.Contains(segment)) continue;
                long start = (long)Math.Min(segment.Start ?? first, last - 1), end = (long)(segment.End ?? last);
                if (field == Panel.In) segment.Start = (ulong)Math.Clamp(start + step, (long)first, end - 1);
                else segment.End = (ulong)Math.Clamp(end + step, start + 1, (long)last);
            }
        });

        private void Change(Action change)
        {
            change();
            Show();
        }

        // The list's lines, the editors from the first chosen, and the
        // chosen stretches on the timeline.
        public void Show()
        {
            var lines = new List<string>(List.All.Count);
            for (int index = 0; index < List.All.Count; index++) lines.Add(Line(index, List.All[index]));
            C3RecordingSegment first = First;
            var chosen = new List<C3RecordingSegment>(List.Chosen());
            // What every chosen segment shares, else null: the field shows a dash.
            T? Shared<T>(Func<C3RecordingSegment, T> field, Func<T, T, bool> same) where T : class
            {
                T value = field(first);
                foreach (C3RecordingSegment segment in chosen)
                    if (!same(field(segment), value)) return null;
                return value;
            }
            // An unset boundary leaves the input empty so it can show its effective time as a placeholder.
            string? start = Shared(segment => segment.Start is not null ? Clock(Range(segment).From) : string.Empty, string.Equals);
            string? end = Shared(segment => segment.End is not null ? Clock(Range(segment).To) : string.Empty, string.Equals);
            // The video's length of it, at its speed.
            string? length = Shared(segment => C3TimeText.Format(VideoSeconds(segment)), string.Equals);
            string speed = Shared(segment => segment.Speed.ToString("0.##", CultureInfo.InvariantCulture), string.Equals) is { } shared &&
                C3RecorderSegmentsPanel.Speeds.Contains(shared) ? shared : C3RecorderSegmentsPanel.Mixed;
            string mixed = C3RecorderSegmentsPanel.Mixed;
            string startCamera = Shared(segment => segment.StartCamera, (a, b) => a.Same(b)) is { } startShared ? KeyOf(startShared) : mixed;
            string endCamera = Shared(segment => segment.EndCamera, (a, b) => a.Same(b)) is { } endShared ? KeyOf(endShared) : mixed;
            string easing = Shared(segment => segment.Easing == C3SegmentEasing.Linear ? "linear" : "smooth", string.Equals) ?? mixed;
            string? interfaceShown = Shared(segment => segment.InterfaceShown ? "on" : "off", string.Equals);
            Panel.ShowSegments(lines, List.Selected, chosen, start, end, Clock(Range(first).From), Clock(Range(first).To),
                replay.EndTick > replay.FirstTick, length, startCamera, endCamera, easing, speed,
                interfaceShown == null ? null : interfaceShown == "on", List.All.Count > 1);
            Changed?.Invoke();
            if (window == null) return;
            var others = new List<(float, float)>();
            foreach (C3RecordingSegment segment in List.Chosen())
                if (segment != first) others.Add((Share(Range(segment).From), Share(Range(segment).To)));
            window.ShowOtherRanges(others);
        }

        // The first chosen segment's In and Out changed: the recorder shows them.
        public event Action? Changed;

        // As the track maps the replay: from tick 0 to its end.
        private float Share(ulong tick) => (float)(tick / (double)Math.Max(1, replay.EndTick));

        private string Line(int index, C3RecordingSegment segment)
        {
            string from = segment.Start is not null ? Clock(Range(segment).From) : text("ui.recorder.start", "Start");
            string to = segment.End is not null ? Clock(Range(segment).To) : text("ui.recorder.end", "End");
            string cameras = segment.StartCamera.Same(segment.EndCamera) ? Name(segment.StartCamera)
                : Name(segment.StartCamera) + " → " + Name(segment.EndCamera);
            string speed = Math.Abs(segment.Speed - 1f) > .001f
                ? "  ·  " + segment.Speed.ToString("0.##", CultureInfo.InvariantCulture) + "×" : string.Empty;
            return $"{index + 1}.  {from} – {to}  ·  {cameras}{speed}";
        }

        private string Clock(ulong tick) =>
            C3TimeText.Format(tick / (double)replay.TicksPerSecond);

        private void ShowCameras()
        {
            var choices = new List<(string, string, Color?)> { (LiveKey, Name(new C3SegmentCamera.Live()), null) };
            foreach (PlayerSlotId slot in controls.Countries)
                choices.Add((PlayerPrefix + slot.Value, Name(new C3SegmentCamera.Player(slot)), controls.CountryLabel(slot).Flag));
            choices.Add((SquadKey, text("ui.recorder.camera_squad", "Follow the selected squad"), null));
            foreach (C3PlacedCamera camera in placed.All) choices.Add((PlacedPrefix + camera.Number, Name(new C3SegmentCamera.Placed(camera)), null));
            Panel.ShowCameras(choices);
        }

        private string Name(C3SegmentCamera camera) => camera switch
        {
            C3SegmentCamera.Player player => text("ui.recorder.camera_of", "%player%'s view").Replace("%player%", controls.CountryLabel(player.Slot).Name),
            C3SegmentCamera.Squad squad => text("ui.recorder.camera_squad_of", "Squad of %count%")
                .Replace("%count%", squad.Units.Count.ToString(CultureInfo.InvariantCulture)),
            C3SegmentCamera.Placed placedCamera => CameraName(placedCamera.Camera, text),
            _ => text("ui.recorder.camera_live", "As the replay shows it")
        };

        private static string KeyOf(C3SegmentCamera camera) => camera switch
        {
            C3SegmentCamera.Player player => PlayerPrefix + player.Slot.Value,
            C3SegmentCamera.Squad => SquadKey,
            C3SegmentCamera.Placed placedCamera => PlacedPrefix + placedCamera.Camera.Number,
            _ => LiveKey
        };

        // A squad camera binds the units selected now, seen from where the camera stands.
        private C3SegmentCamera? CameraOf(string key)
        {
            if (key.StartsWith(PlayerPrefix, StringComparison.Ordinal) &&
                uint.TryParse(key.Substring(PlayerPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out uint slot))
                return new C3SegmentCamera.Player(new PlayerSlotId(slot));
            if (key.StartsWith(PlacedPrefix, StringComparison.Ordinal) &&
                int.TryParse(key.Substring(PlacedPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                placed.All.FirstOrDefault(camera => camera.Number == number) is { } found)
                return new C3SegmentCamera.Placed(found);
            if (key != SquadKey) return new C3SegmentCamera.Live();
            List<WorldEntityId> units = Selected();
            if (units.Count == 0 || Middle(units) is not { } middle)
            {
                fail(text("ui.recorder.no_squad", "Select the units to follow first."));
                return null;
            }
            C3CameraPose pose = C3CameraPose.Of(Camera.main);
            return new C3SegmentCamera.Squad(units, pose.At(pose.Focus - middle));
        }

        // Where a camera stands now; live is the replay's camera as the
        // segment began, which a camera that comes back to it keeps.
        public C3CameraPose Resolve(C3SegmentCamera camera, C3CameraPose live) => camera switch
        {
            C3SegmentCamera.Player player when Recorded(player.Slot) is { } recorded => recorded,
            C3SegmentCamera.Squad squad when SquadMiddle(squad) is { } middle => squad.Offset.At(middle + squad.Offset.Focus),
            C3SegmentCamera.Placed placedCamera => placedCamera.Camera.Pose,
            _ => live
        };

        // Read ahead, once the replay stands at the segment's start: where
        // the player's view a segment arrives at stands at its end. Null
        // where no player's view ends it from another camera.
        public Task<C3ReplayPlayback.ViewOf?>? ReadEnd(C3RecordingSegment segment, ulong from, ulong to, CancellationToken cancel) =>
            segment.EndCamera is C3SegmentCamera.Player player && !segment.EndCamera.Same(segment.StartCamera)
                ? controls.ReadRecordedCamera(player.Slot, from, to, cancel)
                : null;

        // The segment's path once the replay stands at its start and the read
        // ahead is done. shown: the camera as it is drawn now, where the view
        // the segment leaves starts, when the segment before ended on that
        // view here or the view has no camera yet. An end the read found no
        // camera for follows the view as it plays.
        // A read that failed only loses the pin: playback itself reports a
        // broken recording when it gets there.
        public C3SegmentPath Path(C3RecordingSegment segment, Task<C3ReplayPlayback.ViewOf?>? end, C3CameraPose shown, bool handoff)
        {
            C3ReplayPlayback.ViewOf? ahead = end is { IsCompletedSuccessfully: true } ? end.Result : null;
            return new C3SegmentPath(segment,
                slot => !handoff && Recorded(slot) is { } recorded ? recorded : shown,
                _ => ahead is { Camera: { } camera } view ? C3CameraPose.Of(camera, view.ViewportHeight, ShownHeight) : null);
        }

        // A player's recorded camera now, as following them would show it here.
        private C3CameraPose? Recorded(PlayerSlotId slot) => controls.RecordedCamera(slot) is { } camera
            ? C3CameraPose.Of(camera, controls.RecordedViewportHeight(slot), ShownHeight)
            : null;

        // The height the camera draws at: the video's once its target is attached.
        internal static int ShownHeight => Camera.main != null ? Camera.main.pixelHeight : 1;

        // Where the squad stands, or where it was last seen once none is left:
        // the camera holds there rather than cutting away.
        private Vector3? SquadMiddle(C3SegmentCamera.Squad squad)
        {
            if (Middle(squad.Units) is { } middle) lastMiddles[squad] = middle;
            return lastMiddles.TryGetValue(squad, out Vector3 last) ? last : null;
        }

        private readonly Dictionary<C3SegmentCamera.Squad, Vector3> lastMiddles = new();

        private Vector3? Middle(IReadOnlyList<WorldEntityId> units)
        {
            if (Sum(units, out Vector3? middle) || Time.frameCount < nextSquadSearch) return middle;
            nextSquadSearch = Time.frameCount + SquadSearchFrames;
            FindSquad(units);
            Sum(units, out middle);
            return middle;
        }

        // The middle of the units found; true when none is missing.
        private bool Sum(IReadOnlyList<WorldEntityId> units, out Vector3? middle)
        {
            EntityManager entities = replay.Client.World.EntityManager;
            Vector3 sum = default;
            int found = 0;
            foreach (WorldEntityId id in units)
            {
                if (!squadEntities.TryGetValue(id, out Entity entity) || !entities.Exists(entity) ||
                    !entities.HasComponent<WorldEntityIdentity>(entity) || entities.GetComponentData<WorldEntityIdentity>(entity).Id != id ||
                    !entities.HasComponent<LocalTransform>(entity)) continue;
                sum += (Vector3)entities.GetComponentData<LocalTransform>(entity).Position;
                found++;
            }
            middle = found > 0 ? sum / found : null;
            return found == units.Count;
        }

        private void FindSquad(IReadOnlyList<WorldEntityId> units)
        {
            var wanted = new HashSet<WorldEntityId>(units);
            EntityManager entities = replay.Client.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> found = query.ToEntityArray(Allocator.Temp);
            using NativeArray<WorldEntityIdentity> ids = query.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            for (int index = 0; index < found.Length; index++)
                if (wanted.Contains(ids[index].Id)) squadEntities[ids[index].Id] = found[index];
        }

        // The units the viewer has selected.
        private List<WorldEntityId> Selected()
        {
            EntityManager entities = replay.Client.World.EntityManager;
            using EntityQuery selected = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> found = selected.ToEntityArray(Allocator.Temp);
            using NativeArray<WorldEntityIdentity> ids = selected.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            var result = new List<WorldEntityId>(ids.Length);
            for (int index = 0; index < ids.Length; index++)
            {
                result.Add(ids[index].Id);
                squadEntities[ids[index].Id] = found[index];
            }
            return result;
        }

        // A placed camera's name, or Camera and its number.
        internal static string CameraName(C3PlacedCamera camera, Func<string, string, string> text) => camera.Name.Length > 0
            ? camera.Name
            : text("ui.recorder.camera_placed", "Camera %number%").Replace("%number%", camera.Number.ToString(CultureInfo.InvariantCulture));

        public void Dispose()
        {
            placed.Changed -= OnCamerasChanged;
            placed.Removed -= Forget;
            window?.ShowOtherRanges(Array.Empty<(float, float)>());
        }
    }
}
