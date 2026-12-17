// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // Replay playback controls in a floating window: time on a
    // timeline that seeks where it is let go, the speed, the camera,
    // pause, and steps of 30 s back and forward. Its
    // header drags it, its corner grip resizes it, and it
    // collapses to its header. Its width picks one of three arrangements.
    public sealed class C3HudReplayWindow : VisualElement
    {
        // Each leaves room for three native 151px Mini buttons: small under
        // the timeline alone, medium beside the stacked choices, large in
        // one row with them.
        public const float SmallWidth = 520;
        public const float MediumWidth = 780;
        public const float LargeWidth = 940;
        public const float CollapsedWidth = 420;
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Arrangements = { "replay-small", "replay-medium", "replay-large" };

        private readonly C3Metal frame = new() { name = "replay-frame" };
        private readonly C3SkinHeader header = new() { name = "replay-header" };
        private readonly VisualElement grip = new() { name = "replay-grip" };
        private readonly Label title = new() { name = "replay-title" };
        private readonly C3ArtButton collapse = new() { name = "replay-collapse", Art = "unexpand" };
        private readonly C3CloseButton close = new() { name = "replay-close" };
        private readonly C3Rule divider = new() { name = "replay-divider" };
        private readonly C3Skin body = new() { name = "replay-body" };
        private readonly Label played = new() { name = "replay-played" };
        private readonly Label length = new() { name = "replay-length" };
        private readonly VisualElement playedFill = new() { name = "replay-played-fill", pickingMode = PickingMode.Ignore };
        private readonly VisualElement speedGroup = new() { name = "replay-speed-group" };
        private readonly Label speedLabel = GroupLabel("@CFG.PROFILE.GAMESPEED");
        private readonly VisualElement buttons = new() { name = "replay-buttons" };
        private readonly VisualElement controls = new() { name = "replay-controls-row" };
        private readonly VisualElement choices = new() { name = "replay-choices" };
        private readonly VisualElement resize = new() { name = "replay-resize" };
        private readonly List<float> speeds = new();
        private int arrangement = -1;
        // The width each arrangement was seen to need, by its overflow: the
        // speed label's length follows the language. Never lowered, so a
        // shorter language may keep a narrower arrangement, which still fits.
        private readonly float[] needed = new float[3];
        // Laid out since it last rearranged: until then the controls hold
        // the old arrangement's places, which measure nothing about the new one.
        private bool settled = true;
        private string clock = string.Empty;
        private string rate = string.Empty;
        private string pauseKey = string.Empty;
        // What Show last drew: whole seconds, pause, speed and the end.
        private (long Time, long Total, bool Paused, float Speed, bool Ended, bool Live)? shown;
        private float shownFill = -1;
        private VisualElement? canvas;
        private C3Runtime.C3Settings? settings;
        private bool placed;
        // The timeline is held: the playback does not move it meanwhile.
        private bool seeking;
        private StyleLength expandedWidth;
        // The map, its rule and the players column beside it, in the metal frame.
        public const float PreviewWidth = 4 + 239 + 4 + 180 + 4;
        public const float PreviewHeight = 280;
        public const string PreviewLoadingClass = "replay-hover-loading";
        private readonly C3Metal preview = new() { name = "replay-hover" };
        // The map's terrain, under the sampled image, so the card is never blank.
        private readonly VisualElement previewMap = new() { name = "replay-hover-map" };
        private readonly VisualElement previewImage = new() { name = "replay-hover-image" };
        // Each player's score at the hovered time, as the in-match list shows it.
        private readonly C3Skin previewPlayers = new() { name = "replay-hover-players" };
        private readonly Label previewTime = new() { name = "replay-hover-time" };
        private readonly Label previewLength = new() { name = "replay-hover-length" };
        private double totalSeconds;
        public float? PreviewFraction { get; private set; }
        // A recording without minimap samples (a watched match's stream) has
        // nothing to show in the card.
        public bool Previews { get; set; } = true;

        public C3HudReplayWindow()
        {
            name = "replay-window";
            focusable = true;
            C3Layers.Register(this, () => { HidePreview(); Closed?.Invoke(); return true; });
            C3Layers.RegisterWindow(this);
            RegisterCallback<PointerDownEvent>(_ => PlacePreview(), TrickleDown.TrickleDown);
            RegisterCallback<FocusInEvent>(_ => PlacePreview(), TrickleDown.TrickleDown);
            AddToClassList("c3-hud-replay-window");
            Add(frame);

            header.Add(grip);
            header.Add(title);
            header.Add(new VisualElement { name = "replay-header-space", pickingMode = PickingMode.Ignore });
            header.Add(collapse);
            header.Add(close);
            frame.Add(header);
            frame.Add(divider);
            frame.Add(body);
            C3Flex previewClock = new() { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight, Padding = new C3Insets(C3Space.None, C3Space.None, C3Space.None, C3Space.Inset) };
            previewClock.Add(previewTime);
            previewClock.Add(new Label("/") { name = "replay-hover-separator" });
            previewClock.Add(previewLength);
            C3SkinHeader previewHeader = new() { name = "replay-hover-header" };
            previewHeader.Add(previewClock);
            preview.Add(previewHeader);
            preview.Add(new C3Rule());
            previewMap.Add(previewImage);
            VisualElement previewBody = new() { name = "replay-hover-body" };
            previewBody.Add(previewMap);
            previewBody.Add(new C3Rule { Orientation = C3RuleOrientation.Vertical });
            previewBody.Add(previewPlayers);
            preview.Add(previewBody);
            preview.Query<VisualElement>().ForEach(element => element.pickingMode = PickingMode.Ignore);

            VisualElement content = new() { name = "replay-content" };
            VisualElement timeRow = new() { name = "replay-time-row" };
            timeRow.Add(played);
            timeRow.Add(Timeline);
            timeRow.Add(length);
            content.Add(timeRow);
            content.Add(controls);
            body.Add(content);
            // The played stretch lies on the track, under the knob.
            Timeline.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                VisualElement? tracker = Timeline.Q(className: BaseSlider<float>.trackerUssClassName);
                tracker?.Add(playedFill);
                // The video recorder's stretch: the HUD art's orange, with
                // the select's arrow pointing at each end.
                tracker?.Add(rangeFill);
                AttachMarkers();
            });
            markerLayer.Add(inMarker);
            markerLayer.Add(outMarker);
            C3ControlSkin.ApplyBackground(rangeFill, "hud-material://misc.color.orange");
            // The art resolves through the panel's controls root, which a new
            // window has none of yet: it is applied again once on a panel.
            rangeFill.RegisterCallback<AttachToPanelEvent>(_ => C3ControlSkin.Refresh(rangeFill));
            rangeFill.style.display = DisplayStyle.None;
            DragMarker(inMarker, true);
            DragMarker(outMarker, false);
            Timeline.focusable = false;
            Timeline.lowValue = 0;
            Timeline.highValue = 1;
            // A limiter's press reaches the timeline first, on its way down,
            // and is no seek: one let go would seek back to where it began.
            Timeline.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button == 0 && !(evt.target is VisualElement pressed && markerLayer.Contains(pressed))) seeking = true;
            }, TrickleDown.TrickleDown);
            Timeline.RegisterValueChangedCallback(evt =>
            {
                playedFill.style.width = Length.Percent(100 * evt.newValue);
                if (seeking) PreviewAt(evt.newValue);
            });
            Timeline.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (seeking) { PreviewAt(Timeline.value); return; }
                VisualElement? track = Timeline.Q(className: BaseSlider<float>.trackerUssClassName);
                if (track == null || track.contentRect.width <= 0) return;
                PreviewAt(Mathf.Clamp01(track.WorldToLocal(evt.position).x / track.contentRect.width));
            });
            Timeline.RegisterCallback<PointerLeaveEvent>(_ => { if (!seeking) HidePreview(); });
            Timeline.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (seeking)
                {
                    seeking = false;
                    // Redrawn by the next Show, wherever the seek ends.
                    shownFill = -1;
                    SeekRequested?.Invoke(Timeline.value);
                }
                if (!Timeline.worldBound.Contains(evt.position)) HidePreview();
            });
            Timeline.RegisterCallback<PointerCaptureOutEvent>(_ =>
            {
                if (!seeking) return;
                seeking = false;
                // Redrawn by the next Show, wherever the seek ends.
                shownFill = -1;
                SeekRequested?.Invoke(Timeline.value);
            });

            speedGroup.Add(speedLabel);
            speedGroup.Add(Speed);
            Pause.Size = C3ButtonSize.Mini;
            Back.Size = C3ButtonSize.Mini;
            Forward.Size = C3ButtonSize.Mini;
            Back.SetCaptionKey("ui.replay.back", "« 30 s");
            Forward.SetCaptionKey("ui.replay.forward", "30 s »");
            buttons.Add(Back);
            buttons.Add(Pause);
            buttons.Add(Forward);
            Back.clicked += () => StepRequested?.Invoke(-StepSeconds);
            Forward.clicked += () => StepRequested?.Invoke(StepSeconds);
            frame.Add(resize);
            // The game's cursor set draws these over the interface.
            header.AddToClassList("c3-cursor-move");
            collapse.AddToClassList("c3-cursor-default");
            close.AddToClassList("c3-cursor-default");
            resize.AddToClassList("c3-cursor-resize-nwse");

            Pause.clicked += () => PauseToggled?.Invoke();
            Speed.RegisterValueChangedCallback(_ =>
            {
                if (Speed.index >= 0 && Speed.index < speeds.Count) SpeedChosen?.Invoke(speeds[Speed.index]);
            });
            CameraMode.choices = new List<string> { "@ui.replay.follow", "@ui.replay.free_camera" };
            CameraMode.SetValueWithoutNotify(CameraMode.choices[1]);
            CameraMode.RegisterValueChangedCallback(_ => FollowChosen?.Invoke(CameraMode.index == 0));
            collapse.clicked += () => Collapsed = !Collapsed;
            close.clicked += () => { HidePreview(); Closed?.Invoke(); };
            // Collapse and close keep their clicks.
            C3PointerDrag.Register(header, this, () => new Vector2(resolvedStyle.left, resolvedStyle.top),
                (start, delta) => MoveTo(start + delta),
                evt => evt.target is not VisualElement target || target == header ||
                    !(collapse == target || collapse.Contains(target) || close == target || close.Contains(target)));
            C3PointerDrag.Register(resize, this, () => new Vector2(resolvedStyle.width, resolvedStyle.height),
                (start, delta) => ResizeTo(start.x + delta.x));
            RegisterCallback<GeometryChangedEvent>(_ =>
            {
                Arrange();
                PlaceOnce();
                KeepInside();
            });
            // Another language moves them without resizing the window.
            Forward.RegisterCallback<GeometryChangedEvent>(_ => Arrange());
            // A new resolution or interface scale resizes the canvas under it.
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                canvas = parent;
                canvas?.RegisterCallback<GeometryChangedEvent>(OnParentResized);
                settings = C3ControlsRoot.ProcessOf(this)?.Settings;
                if (settings != null) settings.Changed += ShowTitle;
                // In its session's text, before it is drawn.
                ShowTitle();
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                seeking = false;
                HidePreview();
                canvas?.UnregisterCallback<GeometryChangedEvent>(OnParentResized);
                canvas = null;
                if (settings != null) settings.Changed -= ShowTitle;
                settings = null;
            });
            style.width = LargeWidth;
            Arrange(LargeWidth);
            ShowTitle();
        }

        public C3Slider Timeline { get; } = new() { name = "replay-timeline" };
        public C3Select Speed { get; } = new() { name = "replay-speed", TranslateChoices = false };
        // Following the chosen player's camera, or the viewer's own.
        public C3Select CameraMode { get; } = new() { name = "replay-camera" };
        public C3Button Pause { get; } = new() { name = "replay-pause" };
        public C3Button Back { get; } = new() { name = "replay-back" };
        public C3Button Forward { get; } = new() { name = "replay-forward" };
        private readonly VisualElement rangeFill = new() { name = "replay-record-range", pickingMode = PickingMode.Ignore };
        // The markers' own layer over the slider, as wide as the track and
        // after its knob: the knob never covers them, nor the track's ends cut them.
        private readonly VisualElement markerLayer = new() { name = "replay-record-markers", pickingMode = PickingMode.Ignore };
        private readonly VisualElement inMarker = Marker("replay-record-in");
        private readonly VisualElement outMarker = Marker("replay-record-out");

        // In (true) or Out dragged along the track, to this share of the replay.
        public event Action<bool, float>? RangeMoved;

        public VisualElement InMarker => inMarker;
        public VisualElement OutMarker => outMarker;

        // The video recorder's In and Out as shares of the replay; null: unset.
        // Called every frame the range is shown: it also puts the parts back
        // on the track whenever the track was rebuilt or detached meanwhile.
        public void ShowRange(float? start, float? end)
        {
            bool any = start != null || end != null;
            if (any && Timeline.Q(className: BaseSlider<float>.trackerUssClassName) is { } tracker && rangeFill.parent != tracker)
                tracker.Add(rangeFill);
            if (any) AttachMarkers();
            PlaceOtherRanges();
            rangeFill.style.display = any ? DisplayStyle.Flex : DisplayStyle.None;
            float from = Mathf.Clamp01(start ?? 0), to = Mathf.Clamp01(end ?? 1);
            rangeFill.style.left = Length.Percent(100 * from);
            rangeFill.style.width = Length.Percent(100 * Mathf.Max(0, to - from));
            inMarker.style.display = start != null ? DisplayStyle.Flex : DisplayStyle.None;
            outMarker.style.display = end != null ? DisplayStyle.Flex : DisplayStyle.None;
            inMarker.style.left = Length.Percent(100 * from);
            outMarker.style.left = Length.Percent(100 * to);
            PlaceKnobs();
        }

        private readonly List<VisualElement> knobs = new();
        private IReadOnlyList<float>? knobShares;

        // A knob a boundary, in place of In and Out, while several of the
        // recorder's stretches are chosen: segments that meet share one.
        // Shares of the replay; null: In and Out alone.
        public void ShowKnobs(IReadOnlyList<float>? shares)
        {
            knobShares = shares;
            int count = shares?.Count ?? 0;
            while (knobs.Count > count)
            {
                knobs[^1].RemoveFromHierarchy();
                knobs.RemoveAt(knobs.Count - 1);
            }
            while (knobs.Count < count)
            {
                VisualElement knob = Marker("replay-record-knob");
                int index = knobs.Count;
                DragKnob(knob, index);
                knobs.Add(knob);
            }
            PlaceKnobs();
        }

        // A boundary's knob pressed, dragged to this share of the replay, and let go.
        public event Action<int>? KnobPressed;
        public event Action<int, float>? KnobMoved;
        public event Action<int>? KnobReleased;

        private void PlaceKnobs()
        {
            if (knobShares == null) return;
            inMarker.style.display = DisplayStyle.None;
            outMarker.style.display = DisplayStyle.None;
            for (int index = 0; index < knobs.Count; index++)
            {
                VisualElement knob = knobs[index];
                if (knob.parent != markerLayer) markerLayer.Add(knob);
                knob.style.display = DisplayStyle.Flex;
                knob.style.left = Length.Percent(100 * Mathf.Clamp01(knobShares[index]));
            }
        }

        private void DragKnob(VisualElement knob, int index)
        {
            knob.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                knob.CapturePointer(evt.pointerId);
                KnobPressed?.Invoke(index);
                evt.StopImmediatePropagation();
            }, TrickleDown.TrickleDown);
            knob.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!knob.HasPointerCapture(evt.pointerId) || knob.parent is not { } track || track.contentRect.width <= 0) return;
                KnobMoved?.Invoke(index, Mathf.Clamp01(track.WorldToLocal(evt.position).x / track.contentRect.width));
                evt.StopImmediatePropagation();
            });
            knob.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!knob.HasPointerCapture(evt.pointerId)) return;
                knob.ReleasePointer(evt.pointerId);
                evt.StopImmediatePropagation();
            });
            knob.RegisterCallback<PointerCaptureOutEvent>(_ => KnobReleased?.Invoke(index));
        }

        private readonly List<VisualElement> otherRanges = new();
        private IReadOnlyList<(float Start, float End)> otherShares = Array.Empty<(float, float)>();

        // More stretches the recorder works on at once, drawn as the In to
        // Out one is, without its knobs; shares of the replay. ShowRange puts
        // them back with it whenever the track was rebuilt.
        public void ShowOtherRanges(IReadOnlyList<(float Start, float End)> ranges)
        {
            otherShares = ranges;
            while (otherRanges.Count > ranges.Count)
            {
                otherRanges[^1].RemoveFromHierarchy();
                otherRanges.RemoveAt(otherRanges.Count - 1);
            }
            while (otherRanges.Count < ranges.Count)
            {
                var fill = new VisualElement { name = "replay-record-range", pickingMode = PickingMode.Ignore };
                fill.AddToClassList("replay-record-range-other");
                C3ControlSkin.ApplyBackground(fill, "hud-material://misc.color.orange");
                fill.RegisterCallback<AttachToPanelEvent>(_ => C3ControlSkin.Refresh(fill));
                otherRanges.Add(fill);
            }
            PlaceOtherRanges();
        }

        private void PlaceOtherRanges()
        {
            VisualElement? tracker = rangeFill.parent;
            for (int index = 0; index < otherRanges.Count; index++)
            {
                VisualElement fill = otherRanges[index];
                if (tracker != null && fill.parent != tracker) tracker.Insert(tracker.IndexOf(rangeFill), fill);
                float from = Mathf.Clamp01(otherShares[index].Start), to = Mathf.Clamp01(otherShares[index].End);
                fill.style.left = Length.Percent(100 * from);
                fill.style.width = Length.Percent(100 * Mathf.Max(0, to - from));
            }
        }

        // The select's arrow over the line, pointing down at its moment: not
        // the playhead's knob, so the two never read as one.
        private static VisualElement Marker(string name)
        {
            var marker = new VisualElement { name = name };
            marker.AddToClassList("replay-record-marker");
            marker.AddToClassList("c3-cursor-default");
            C3ControlSkin.ApplyBackground(marker, "hud-material://combobox.btn.normal");
            // As the range's fill: the art resolves once the marker is on a panel.
            marker.RegisterCallback<AttachToPanelEvent>(_ => C3ControlSkin.Refresh(marker));
            marker.RegisterCallback<PointerEnterEvent>(_ => C3ControlSkin.ApplyBackground(marker, "hud-material://combobox.btn.hover"));
            marker.RegisterCallback<PointerLeaveEvent>(_ => C3ControlSkin.ApplyBackground(marker, "hud-material://combobox.btn.normal"));
            marker.style.display = DisplayStyle.None;
            return marker;
        }

        // The layer last in the slider's drag container, over its knob.
        private void AttachMarkers()
        {
            VisualElement? container = Timeline.Q(className: BaseSlider<float>.dragContainerUssClassName);
            if (container == null) return;
            if (markerLayer.parent != container) container.Add(markerLayer);
            else if (container.IndexOf(markerLayer) != container.childCount - 1) markerLayer.BringToFront();
        }

        // A marker drags along the track; the timeline under it does not seek.
        private void DragMarker(VisualElement marker, bool isIn)
        {
            marker.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                marker.CapturePointer(evt.pointerId);
                evt.StopImmediatePropagation();
            }, TrickleDown.TrickleDown);
            marker.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!marker.HasPointerCapture(evt.pointerId) || marker.parent is not { } track || track.contentRect.width <= 0) return;
                RangeMoved?.Invoke(isIn, Mathf.Clamp01(track.WorldToLocal(evt.position).x / track.contentRect.width));
                evt.StopImmediatePropagation();
            });
            marker.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!marker.HasPointerCapture(evt.pointerId)) return;
                marker.ReleasePointer(evt.pointerId);
                evt.StopImmediatePropagation();
            });
        }

        public const int StepSeconds = 30;

        public bool Collapsed
        {
            get => ClassListContains("replay-collapsed");
            set
            {
                if (value == Collapsed) return;
                seeking = false;
                HidePreview();
                if (value) expandedWidth = style.width;
                style.width = value ? CollapsedWidth : expandedWidth;
                EnableInClassList("replay-collapsed", value);
                collapse.Art = value ? "expand" : "unexpand";
                shown = null;
                ShowTitle();
                KeepInside();
            }
        }

        public event Action? PauseToggled;
        public event Action<float>? SpeedChosen;
        // True for following the chosen player.
        public event Action<bool>? FollowChosen;
        public event Action? Closed;

        // From 0, the start, to 1, the end.
        public event Action<float>? SeekRequested;
        public event Action<float>? PreviewRequested;
        public event Action? PreviewHidden;

        public void SetPreviewTerrain(Texture? terrain) => previewMap.style.backgroundImage = Image(terrain);

        // Null shows the terrain alone.
        public void SetPreview(Texture? image)
        {
            previewImage.style.backgroundImage = Image(image);
            previewMap.RemoveFromClassList(PreviewLoadingClass);
        }

        private static StyleBackground Image(Texture? image) => image is RenderTexture target
            ? Background.FromRenderTexture(target) : image is Texture2D texture
                ? Background.FromTexture2D(texture) : StyleKeyword.None;

        public void SetPreviewPlayers(IReadOnlyList<C3MinimapPlayer> players)
        {
            previewPlayers.Clear();
            foreach (C3MinimapPlayer player in players) previewPlayers.Add(C3MinimapControl.PlayerRow(player));
        }

        // The shown map stays, dimmed, until the next one arrives.
        public void MarkPreviewLoading() => previewMap.AddToClassList(PreviewLoadingClass);

        private void PreviewAt(float fraction)
        {
            if (Collapsed || canvas == null || !Previews) return;
            if (preview.parent == null) canvas.Add(preview);
            previewTime.text = Clock(TimeSpan.FromSeconds(fraction * totalSeconds));
            previewLength.text = Clock(TimeSpan.FromSeconds(totalSeconds));
            bool changed = PreviewFraction != fraction;
            PreviewFraction = fraction;
            PlacePreview();
            if (changed) PreviewRequested?.Invoke(fraction);
        }

        private void PlacePreview()
        {
            if (PreviewFraction is not { } fraction || canvas == null) return;
            VisualElement? track = Timeline.Q(className: BaseSlider<float>.trackerUssClassName);
            if (track == null) return;
            Rect area = canvas.contentRect;
            Vector2 point = canvas.WorldToLocal(track.LocalToWorld(new Vector2(track.contentRect.width * fraction, 0)));
            preview.style.left = Mathf.Clamp(point.x - PreviewWidth / 2, 0, Mathf.Max(0, area.width - PreviewWidth));
            float top = point.y >= PreviewHeight + 8 ? point.y - PreviewHeight - 8 : point.y + Timeline.layout.height + 8;
            preview.style.top = Mathf.Clamp(top, 0, Mathf.Max(0, area.height - PreviewHeight));
            preview.BringToFront();
        }

        public void HidePreview()
        {
            preview.RemoveFromHierarchy();
            if (!PreviewFraction.HasValue) return;
            PreviewFraction = null;
            SetPreview(null);
            PreviewHidden?.Invoke();
        }

        // Seconds to move by.
        public event Action<int>? StepRequested;

        public void SetSpeeds(IReadOnlyList<float> choices)
        {
            speeds.Clear();
            speeds.AddRange(choices);
            List<string> labels = new();
            foreach (float speed in choices) labels.Add(Rate(speed));
            Speed.choices = labels;
        }

        // Called every frame: draws only what changed, the clock by the
        // second and the timeline by the pixel. live: a live watch at the
        // stream's edge, whose knob stays at the end and whose length reads Live.
        public void Show(TimeSpan time, TimeSpan total, bool paused, float speed, bool ended, bool live = false)
        {
            totalSeconds = total.TotalSeconds;
            if (resolvedStyle.display == DisplayStyle.None) HidePreview();
            else PlacePreview();
            float fraction = ended || live ? 1 : total.Ticks == 0 ? 0 : Mathf.Clamp01((float)(time.TotalSeconds / total.TotalSeconds));
            float track = Timeline.layout.width;
            float fill = float.IsNaN(track) ? fraction : Mathf.Round(fraction * track);
            if (!seeking && (fill != shownFill || fraction is 0 or 1 && Timeline.value != fraction))
            {
                shownFill = fill;
                Timeline.SetValueWithoutNotify(fraction);
                playedFill.style.width = Length.Percent(100 * fraction);
            }

            var state = ((long)time.TotalSeconds, (long)total.TotalSeconds, paused, speed, ended, live);
            if (shown == state) return;
            shown = state;
            rate = Rate(speed);
            played.text = Clock(time);
            length.text = live ? C3UiText.KeyOf(this, "ui.match.spectator_live", "Live") : Clock(total);
            clock = $"{played.text} / {length.text}";
            string key = ended ? "ui.replay.ended" : paused ? "menu.btn.continue" : "text.pause";
            if (key != pauseKey)
            {
                pauseKey = key;
                Pause.SetCaptionKey(key, ended ? "Ended" : paused ? "Continue" : "Pause");
                Pause.SetEnabled(!ended);
            }

            int index = speeds.IndexOf(speed);
            if (index >= 0 && index < Speed.choices.Count) Speed.SetValueWithoutNotify(Speed.choices[index]);
            ShowTitle();
        }

        // Following needs a chosen player to follow.
        public void ShowFollow(bool following, bool canFollow)
        {
            int index = following ? 0 : 1;
            if (CameraMode.index != index) CameraMode.SetValueWithoutNotify(CameraMode.choices[index]);
            if (CameraMode.enabledSelf != canFollow) CameraMode.SetEnabled(canFollow);
        }

        // Places the window at a point of its parent, kept inside it.
        public void MoveTo(Vector2 position)
        {
            Rect area = parent?.contentRect ?? Rect.zero;
            float width = resolvedStyle.width;
            float height = resolvedStyle.height;
            style.left = Mathf.Clamp(position.x, 0, Mathf.Max(0, area.width - width));
            style.top = Mathf.Clamp(position.y, 0, Mathf.Max(0, area.height - height));
        }

        // Centred above the unit panel, until the viewer moves it.
        private void PlaceOnce()
        {
            Rect area = parent?.contentRect ?? Rect.zero;
            if (placed || area.width <= 0 || float.IsNaN(resolvedStyle.width)) return;
            placed = true;
            MoveTo(new Vector2((area.width - resolvedStyle.width) / 2, area.height - 440));
        }

        private void ResizeTo(float width)
        {
            Rect area = parent?.contentRect ?? Rect.zero;
            float widest = Mathf.Max(SmallWidth, area.width - resolvedStyle.left);
            style.width = Mathf.Clamp(width, SmallWidth, widest);
            KeepInside();
        }

        // The canvas may have had no size when the window first laid out.
        private void OnParentResized(GeometryChangedEvent evt)
        {
            PlaceOnce();
            KeepInside();
        }

        // Back inside its parent, its grip in reach, wherever a change of
        // size left it.
        private void KeepInside()
        {
            // From the inline position: the resolved one lags a placement made
            // in the same layout pass.
            if (placed) MoveTo(new Vector2(style.left.value.value, style.top.value.value));
        }

        private void ShowTitle()
        {
            string caption = C3UiText.KeyOf(this, "ui.replay.title", "Replay");
            title.text = Collapsed ? $"{caption}  ·  {clock}  ·  {rate}" : caption;
        }

        private void Arrange()
        {
            if (Collapsed) return;
            FitCameraChoices();
            float width = resolvedStyle.width;
            // In a one-row arrangement: the buttons past the row's end, or
            // the speed, at its narrowest, past its group's.
            float overflow = Mathf.Max(
                controls.WorldToLocal(Forward.worldBound.max).x - controls.layout.width,
                speedGroup.WorldToLocal(Speed.worldBound.max).x - speedGroup.layout.width);
            if (settled && arrangement > 0 && overflow > 0.5f) needed[arrangement] = width + overflow;
            Arrange(width);
        }

        // Its value as wide as the longest choice, whichever is shown.
        private void FitCameraChoices()
        {
            Label value = CameraMode.Q<Label>("value");
            float longest = 0;
            foreach (string choice in CameraMode.choices)
            {
                string text = C3UiText.TranslateOf(this, choice);
                longest = Mathf.Max(longest, value.MeasureTextSize(text, 0, MeasureMode.Undefined, 0, MeasureMode.Undefined).x);
            }
            longest = Mathf.Ceil(longest);
            if (value.style.minWidth != longest) value.style.minWidth = longest;
        }

        // Midway between the designed widths, narrower while it does not fit.
        private void Arrange(float width)
        {
            int next = width >= (MediumWidth + LargeWidth) / 2 ? 2 : width >= (SmallWidth + MediumWidth) / 2 ? 1 : 0;
            while (next > 0 && width < needed[next]) next--;
            if (next == arrangement) return;
            arrangement = next;
            foreach (string each in Arrangements) RemoveFromClassList(each);
            AddToClassList(Arrangements[next]);
            controls.Clear();
            choices.Clear();
            switch (next)
            {
                case 2:
                    controls.Add(speedGroup);
                    controls.Add(CameraMode);
                    controls.Add(Space());
                    controls.Add(buttons);
                    break;
                case 1:
                    choices.Add(speedGroup);
                    choices.Add(CameraMode);
                    controls.Add(choices);
                    controls.Add(Space());
                    controls.Add(buttons);
                    break;
                default:
                    controls.Add(buttons);
                    choices.Add(speedGroup);
                    choices.Add(CameraMode);
                    controls.Add(choices);
                    break;
            }
            // Laid out only with the new arrangement: its first layout is the
            // first that measures it.
            settled = false;
            VisualElement marker = new() { pickingMode = PickingMode.Ignore, style = { position = Position.Absolute } };
            marker.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                if (marker.parent != controls) return;
                marker.RemoveFromHierarchy();
                settled = true;
                Arrange();
            });
            controls.Add(marker);
        }

        private static Label GroupLabel(string source)
        {
            Label label = new() { pickingMode = PickingMode.Ignore };
            label.AddToClassList("replay-group-label");
            C3UiText.Apply(label, source);
            return label;
        }

        private static VisualElement Space()
        {
            VisualElement space = new() { pickingMode = PickingMode.Ignore };
            space.AddToClassList("replay-space");
            return space;
        }

        private static string Rate(float speed) => $"x{speed:0.##}";

        public static string Clock(TimeSpan value) => $"{(int)value.TotalMinutes:00}:{value.Seconds:00}";
    }
}
