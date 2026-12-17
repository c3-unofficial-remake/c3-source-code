// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // A camera as a recording segment holds it: the ground point it looks
    // at, its heading and tilt in degrees, how far it stands from that
    // point, and its focal length in the terrain camera's projection (0:
    // the camera's own, untouched).
    internal readonly struct C3CameraPose
    {
        // A view that never meets the ground looks at a point this far ahead.
        private const float SkyDistance = 50f;

        public readonly Vector3 Focus;
        public readonly float Yaw, Pitch, Distance, Focal;

        public C3CameraPose(Vector3 focus, float yaw, float pitch, float distance, float focal = 0)
        {
            Focus = focus;
            Yaw = yaw;
            Pitch = pitch;
            Distance = distance;
            Focal = focal;
        }

        // The point is where the view meets the level of the map's sea.
        public static C3CameraPose Of(Vector3 position, Quaternion rotation, float focal = 0)
        {
            Vector3 forward = rotation * Vector3.forward;
            float distance = forward.y < -0.01f ? Mathf.Max(1f, position.y / -forward.y) : SkyDistance;
            Vector3 angles = rotation.eulerAngles;
            return new C3CameraPose(position + forward * distance, angles.y, Mathf.DeltaAngle(0, angles.x), distance, focal);
        }

        // A player's recorded camera, its focal length too where it had one,
        // shown on a screen shownHeight pixels high. Following the player
        // figures their projection for their own screen's height (viewport);
        // the focal length scaled by the two heights draws the same view on
        // this one, so a glide meets the followed view without a zoom.
        public static C3CameraPose Of(C3PlayerCamera camera, int? viewport, int shownHeight) =>
            Of(camera.Position, camera.Rotation, FocalFor(camera.FocalLength, viewport, shownHeight));

        // A focal length figured for a screen figuredHeight pixels high (null:
        // the one it shows on), as the one showing the same view on a screen
        // shownHeight pixels high.
        public static float FocalFor(float focal, int? figuredHeight, int shownHeight) =>
            figuredHeight is > 0 and var height ? focal * Mathf.Max(shownHeight, 1) / height : focal;

        // The screen height the camera's projection is figured for: a
        // followed player's, else its own. Null without a controller.
        public static int? FiguredHeight(Camera camera) =>
            camera.TryGetComponent(out C3Terrain.C3TerrainCameraController controller)
                ? controller.ProjectionHeight ?? camera.pixelHeight
                : null;

        // The pose with its focal length, figured for a screen figuredHeight
        // pixels high, as one drawing the same view shownHeight pixels high.
        public C3CameraPose For(int? figuredHeight, int shownHeight) =>
            new(Focus, Yaw, Pitch, Distance, FocalFor(Focal, figuredHeight, shownHeight));

        // The camera as it stands, its focal length too where its controller sets one.
        public static C3CameraPose Of(Camera camera) => Of(camera.transform.position, camera.transform.rotation,
            camera.TryGetComponent(out C3Terrain.C3TerrainCameraController controller) && controller.FocalProjectionEnabled
                ? controller.ProjectionFocalLength : 0);

        // A camera standing at a point, its focus kept the same distance ahead.
        public static C3CameraPose Standing(Vector3 position, float yaw, float pitch, float distance, float focal)
        {
            Quaternion rotation = Quaternion.Euler(pitch, yaw, 0);
            return new C3CameraPose(position + rotation * Vector3.forward * distance, yaw, pitch, distance, focal);
        }

        public Quaternion Rotation => Quaternion.Euler(Pitch, Yaw, 0);
        public Vector3 Position => Focus - Rotation * Vector3.forward * Distance;

        public C3CameraPose At(Vector3 focus) => new(focus, Yaw, Pitch, Distance, Focal);

        // The camera put there, its focal length too when the pose has one.
        public void Apply(Camera camera)
        {
            camera.transform.SetPositionAndRotation(Position, Rotation);
            ApplyFocal(camera);
        }

        // Its focal length alone, when it has one.
        public void ApplyFocal(Camera camera)
        {
            if (Focal > 0 && camera.TryGetComponent(out C3Terrain.C3TerrainCameraController controller) && controller.FocalProjectionEnabled)
                controller.SetFocalProjection(Focal, controller.ProjectionDepthOfView);
        }

        // From one pose to another: the focus along the line, the heading
        // the short way round, and the distance and focal length by their
        // logarithms, so a zoom keeps one pace from near to far.
        public static C3CameraPose Blend(C3CameraPose from, C3CameraPose to, float share) => new(
            Vector3.LerpUnclamped(from.Focus, to.Focus, share),
            from.Yaw + Mathf.DeltaAngle(from.Yaw, to.Yaw) * share,
            Mathf.LerpUnclamped(from.Pitch, to.Pitch, share),
            LogLerp(from.Distance, to.Distance, share),
            from.Focal > 0 && to.Focal > 0 ? LogLerp(from.Focal, to.Focal, share) : Mathf.Max(from.Focal, to.Focal));

        private static float LogLerp(float from, float to, float share) =>
            Mathf.Exp(Mathf.LerpUnclamped(Mathf.Log(Mathf.Max(from, .01f)), Mathf.Log(Mathf.Max(to, .01f)), share));
    }

    // A camera a viewer placed in the world: its number, the name the viewer
    // gave it (empty: it goes by its number) and its pose.
    internal sealed class C3PlacedCamera
    {
        public C3PlacedCamera(int number, C3CameraPose pose)
        {
            Number = number;
            Pose = pose;
        }

        public int Number { get; }
        private string name = string.Empty;
        private C3CameraPose pose;
        internal event Action? Changed;
        public string Name { get => name; set { name = value; Changed?.Invoke(); } }
        public C3CameraPose Pose { get => pose; set { pose = value; Changed?.Invoke(); } }
    }

    // The cameras placed over a replay, in the order the Cameras window
    // lists them.
    internal sealed class C3PlacedCameras
    {
        private readonly List<C3PlacedCamera> cameras = new();
        private int next = 1;

        internal int NextNumber => next;

        internal void Restore(IEnumerable<C3PlacedCamera> saved, int nextNumber)
        {
            foreach (C3PlacedCamera camera in cameras) camera.Changed -= OnChanged;
            cameras.Clear();
            cameras.AddRange(saved);
            foreach (C3PlacedCamera camera in cameras) camera.Changed += OnChanged;
            next = nextNumber;
            Changed?.Invoke();
        }

        public IReadOnlyList<C3PlacedCamera> All => cameras;
        // A camera added, removed, renamed or moved.
        public event Action? Changed;
        // A camera removed: segments that used it let it go.
        public event Action<C3PlacedCamera>? Removed;

        private void OnChanged() => Changed?.Invoke();

        public C3PlacedCamera Add(C3CameraPose pose)
        {
            var camera = new C3PlacedCamera(next++, pose);
            cameras.Add(camera);
            camera.Changed += OnChanged;
            Changed?.Invoke();
            return camera;
        }

        public void Remove(C3PlacedCamera camera)
        {
            if (!cameras.Remove(camera)) return;
            camera.Changed -= OnChanged;
            Removed?.Invoke(camera);
            Changed?.Invoke();
        }

        // A camera moved, turned or given another focal length.
        public void Repose(C3PlacedCamera camera, C3CameraPose pose)
        {
            camera.Pose = pose;
        }

        public void Rename(C3PlacedCamera camera, string name)
        {
            camera.Name = name;
        }

        // To stand before the camera now at this place (the count: after the last).
        public void Move(C3PlacedCamera camera, int before)
        {
            int from = cameras.IndexOf(camera);
            if (from < 0) return;
            cameras.RemoveAt(from);
            cameras.Insert(Math.Clamp(from < before ? before - 1 : before, 0, cameras.Count), camera);
            Changed?.Invoke();
        }
    }

    // Where a segment's camera stands: the replay's own camera as the
    // recorder's Camera row runs it, a player's recorded camera, a squad
    // tracked from the angle it was bound at, or a placed camera.
    internal abstract class C3SegmentCamera
    {
        public sealed class Live : C3SegmentCamera { }

        public sealed class Player : C3SegmentCamera
        {
            public Player(PlayerSlotId slot) => Slot = slot;
            public PlayerSlotId Slot { get; }
        }

        // Offset: the bound pose; its focus is relative to the squad's middle.
        public sealed class Squad : C3SegmentCamera
        {
            public Squad(IReadOnlyList<WorldEntityId> units, C3CameraPose offset)
            {
                Units = units;
                Offset = offset;
            }

            public IReadOnlyList<WorldEntityId> Units { get; }
            public C3CameraPose Offset { get; }
        }

        public sealed class Placed : C3SegmentCamera
        {
            public Placed(C3PlacedCamera camera) => Camera = camera;
            public C3PlacedCamera Camera { get; }
        }

        // The same camera: one live, one player's, one bound squad, one placed camera.
        public bool Same(C3SegmentCamera other) => (this, other) switch
        {
            (Live, Live) => true,
            (Player a, Player b) => a.Slot == b.Slot,
            (Placed a, Placed b) => a.Camera == b.Camera,
            _ => ReferenceEquals(this, other)
        };
    }

    internal enum C3SegmentEasing { Smooth, Linear }

    // A segment's camera as it plays. A player's view the segment leaves or
    // arrives at, from or for another camera, is pinned where it stands at
    // that end: as the segment starts, once, or as it ends, read ahead. The
    // camera glides straight between the two, eased as the segment is, its
    // focal length too, and meets the player's view exactly at the cut.
    // Blending toward the view as it moves instead chases each pan late and
    // jumps with every jump of the view; a curve through the view midway
    // swings out to wherever the player looked in passing. An end whose
    // pose is not known follows its camera as it plays.
    internal readonly struct C3SegmentPath
    {
        private readonly C3RecordingSegment segment;
        private readonly C3CameraPose? start, end;

        // atStart: where a player's view the segment leaves stands as it
        // starts; atEnd: where one it arrives at stands as it ends, if known.
        public C3SegmentPath(C3RecordingSegment segment, Func<PlayerSlotId, C3CameraPose> atStart,
            Func<PlayerSlotId, C3CameraPose?> atEnd)
        {
            this.segment = segment;
            bool one = segment.StartCamera.Same(segment.EndCamera);
            start = !one && segment.StartCamera is C3SegmentCamera.Player first ? atStart(first.Slot) : null;
            end = !one && segment.EndCamera is C3SegmentCamera.Player last ? atEnd(last.Slot) : null;
        }

        // resolve: where a camera stands now.
        public C3CameraPose At(Func<C3SegmentCamera, C3CameraPose> resolve, float share) =>
            segment.Evaluate(start ?? resolve(segment.StartCamera), end ?? resolve(segment.EndCamera), share);
    }

    // One stretch of the replay a video shows: from Start to End, or from
    // the playhead and until the replay ends where unset, its camera going
    // from StartCamera to EndCamera.
    internal sealed class C3RecordingSegment
    {
        internal event Action? Changed;
        private ulong? start, end;
        private C3SegmentCamera startCamera = new C3SegmentCamera.Live(), endCamera = new C3SegmentCamera.Live();
        private C3SegmentEasing easing;
        private bool interfaceShown = true;
        private float speed = 1f;

        public ulong? Start { get => start; set { start = value; Changed?.Invoke(); } }
        public ulong? End { get => end; set { end = value; Changed?.Invoke(); } }
        public C3SegmentCamera StartCamera { get => startCamera; set { startCamera = value; Changed?.Invoke(); } }
        public C3SegmentCamera EndCamera { get => endCamera; set { endCamera = value; Changed?.Invoke(); } }
        public C3SegmentEasing Easing { get => easing; set { easing = value; Changed?.Invoke(); } }
        public bool InterfaceShown { get => interfaceShown; set { interfaceShown = value; Changed?.Invoke(); } }
        public float Speed { get => speed; set { speed = value; Changed?.Invoke(); } }

        internal (ulong From, ulong To) EffectiveRange(ulong first, ulong end, ulong? playhead = null)
        {
            end = Math.Max(first, end);
            ulong from = Math.Clamp(Start ?? playhead ?? first, first, end);
            return (from, Math.Clamp(End ?? end, from, end));
        }

        // The camera at this share of the segment, from its two ends' poses.
        public C3CameraPose Evaluate(C3CameraPose from, C3CameraPose to, float share) =>
            C3CameraPose.Blend(from, to, Ease(Easing, share));

        // Smooth eases out of the start and into the end: the spline through
        // two still ends.
        public static float Ease(C3SegmentEasing easing, float share)
        {
            share = Mathf.Clamp01(share);
            return easing == C3SegmentEasing.Linear ? share : share * share * (3 - 2 * share);
        }

        public C3RecordingSegment Copy() => new()
        {
            Start = Start, End = End, StartCamera = StartCamera, EndCamera = EndCamera, Easing = Easing,
            InterfaceShown = InterfaceShown, Speed = Speed
        };
    }

    // The recording's segments in the order the video shows them, and which
    // ones the viewer works with.
    internal sealed class C3RecordingSegments
    {
        private readonly List<C3RecordingSegment> segments = new();
        private readonly SortedSet<int> selected = new();

        public C3RecordingSegments(bool interfaceShown)
        {
            segments.Add(new C3RecordingSegment { InterfaceShown = interfaceShown });
            segments[0].Changed += OnChanged;
            selected.Add(0);
        }

        public IReadOnlyList<C3RecordingSegment> All => segments;
        public IReadOnlyCollection<int> Selected => selected;
        public event Action? Changed;
        private void OnChanged() => Changed?.Invoke();

        internal void Restore(IEnumerable<C3RecordingSegment> saved)
        {
            foreach (C3RecordingSegment segment in segments) segment.Changed -= OnChanged;
            segments.Clear();
            segments.AddRange(saved);
            if (segments.Count == 0) segments.Add(new C3RecordingSegment());
            foreach (C3RecordingSegment segment in segments) segment.Changed += OnChanged;
            selected.Clear();
            selected.Add(0);
            Changed?.Invoke();
        }

        public IEnumerable<C3RecordingSegment> Chosen()
        {
            foreach (int index in selected) yield return segments[index];
        }

        // A click chooses one; with Ctrl it adds or drops one, with Shift
        // the run from the last chosen.
        public void Select(int index, bool toggle, bool run)
        {
            if (index < 0 || index >= segments.Count) return;
            if (run && selected.Count > 0)
            {
                int from = selected.Max;
                selected.Clear();
                for (int each = Math.Min(from, index); each <= Math.Max(from, index); each++) selected.Add(each);
            }
            else if (toggle)
            {
                if (!selected.Remove(index)) selected.Add(index);
                if (selected.Count == 0) selected.Add(index);
            }
            else
            {
                selected.Clear();
                selected.Add(index);
            }
        }

        // A new segment right after the last chosen, like it, starting where
        // it ends, or where it starts when it runs to the replay's end, and
        // running to the replay's end.
        public void Add(ulong firstTick, ulong endTick)
        {
            int at = selected.Max;
            C3RecordingSegment previous = segments[at];
            C3RecordingSegment added = previous.Copy();
            ulong end = previous.End ?? endTick;
            added.Start = end < endTick ? end : previous.Start ?? firstTick;
            added.End = null;
            segments.Insert(at + 1, added);
            added.Changed += OnChanged;
            selected.Clear();
            selected.Add(at + 1);
            Changed?.Invoke();
        }

        // The chosen ones go; one segment always stays.
        public void Remove()
        {
            if (segments.Count - selected.Count < 1) return;
            int first = selected.Min;
            foreach (int index in selected.Reverse())
            {
                segments[index].Changed -= OnChanged;
                segments.RemoveAt(index);
            }
            selected.Clear();
            selected.Add(Math.Min(first, segments.Count - 1));
            Changed?.Invoke();
        }

        // The chosen ones, in their order, to stand before the segment now
        // at this place (the count: after the last); they stay chosen.
        public void MoveTo(int before)
        {
            var moved = new List<C3RecordingSegment>();
            foreach (int index in selected) moved.Add(segments[index]);
            int place = before;
            foreach (int index in selected)
                if (index < before) place--;
            foreach (C3RecordingSegment segment in moved) segments.Remove(segment);
            segments.InsertRange(place, moved);
            selected.Clear();
            for (int index = 0; index < moved.Count; index++) selected.Add(place + index);
            Changed?.Invoke();
        }
    }
}
