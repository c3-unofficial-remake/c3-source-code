// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The recording's segments in the Record window, as two
    // groups: the list the video plays in order, Ctrl and Shift choosing
    // several and a drag moving the chosen ones; and the chosen segments'
    // own In, Out and length, typed as times, cameras, easing and interface,
    // which every chosen segment takes, a field they differ in showing a dash.
    public sealed class C3RecorderSegmentsPanel
    {
        // What a field shows when the chosen segments differ in it.
        public const string Mixed = "mixed";
        private const string Dash = "—";

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Dictionary<string, (string? Key, string Text)> EasingLabels = new()
        {
            ["smooth"] = ("ui.recorder.easing_smooth", "Smooth"),
            ["linear"] = ("ui.recorder.easing_linear", "Linear"),
            [Mixed] = (null, Dash)
        };

        private readonly Dictionary<string, (string? Key, string Text)> cameraLabels = new() { [Mixed] = (null, Dash) };
        private readonly Dictionary<string, Color> flags = new();

        internal C3RecorderSegmentsPanel(C3RecorderPage page)
        {
            C3Flex segments = C3RecorderPage.Group("recorder-segments-group", "ui.recorder.segments", "Segments");
            segments.Add(List);
            AddSegment = MiniButton("recorder-segment-add", "ui.recorder.segment_add", "+ Segment");
            RemoveSegment = MiniButton("recorder-segment-remove", "ui.recorder.segment_remove", "Delete");
            var buttons = new C3Flex { name = "recorder-segment-buttons", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            buttons.Add(AddSegment);
            buttons.Add(RemoveSegment);
            segments.Add(buttons);
            page.AddGroup(segments);

            C3Flex segment = C3RecorderPage.Group("recorder-segment-group", "ui.recorder.segment", "Segment");
            In = TimeField("recorder-in");
            Out = TimeField("recorder-out");
            Length = TimeField("recorder-length");
            InCurrent = CurrentButton("recorder-in-current", "ui.recorder.in_current", "Set start to current time");
            OutCurrent = CurrentButton("recorder-out-current", "ui.recorder.out_current", "Set end to current time");
            segment.Add(C3RecorderPage.Row("ui.recorder.in", "In", In, InCurrent));
            segment.Add(C3RecorderPage.Row("ui.recorder.out", "Out", Out, OutCurrent));
            segment.Add(C3RecorderPage.Row("ui.recorder.length", "Length", Length));
            StartCamera = new C3Select(string.Empty, new List<string>()) { name = "recorder-start-camera", ChoiceLabels = cameraLabels };
            EndCamera = new C3Select(string.Empty, new List<string>()) { name = "recorder-end-camera", ChoiceLabels = cameraLabels };
            StartCamera.ChoiceFlag = EndCamera.ChoiceFlag = key => flags.TryGetValue(key, out Color colour) ? colour : null;
            Easing = new C3Select(string.Empty, new List<string> { "smooth", "linear" }) { name = "recorder-easing", ChoiceLabels = EasingLabels };
            Interface = C3EnvironmentPage.Toggle("recorder-segment-interface");
            segment.Add(C3RecorderPage.Row("ui.recorder.start_camera", "Start camera", StartCamera));
            segment.Add(C3RecorderPage.Row("ui.recorder.end_camera", "End camera", EndCamera));
            segment.Add(C3RecorderPage.Row("ui.recorder.easing", "Easing", Easing));
            Speed = new C3Select(string.Empty, new List<string>(Speeds)) { name = "recorder-speed", ChoiceLabels = SpeedLabels };
            segment.Add(C3RecorderPage.Row("ui.recorder.speed", "Speed", Speed));
            segment.Add(C3RecorderPage.Row("ui.recorder.interface", "Interface in the video", Interface));
            page.AddGroup(segment);
            Groups = new VisualElement[] { segments, segment };
        }

        // Each row ends in a button that takes the playhead to the segment's start.
        public C3DragList List { get; } = new("recorder-segments",
            () => TooltipButton(new C3IconButton("start") { name = "recorder-segment-seek", focusable = false },
                "ui.recorder.segment_seek", "Go to the segment's start"));
        // The chosen segments' In, Out and length as C3TimeText reads them;
        // a dash where they differ.
        public C3Input In { get; private set; } = null!;
        public C3Input Out { get; private set; } = null!;
        public C3Input Length { get; private set; } = null!;
        public Button InCurrent { get; }
        public Button OutCurrent { get; }
        // A time field left or entered: the field and the seconds typed.
        // The segments chosen when typing began, the field, and the seconds
        // typed; null: the field emptied.
        public event Action<object, C3Input, double?>? TimeEntered;
        // The chosen segments, as ShowSegments last named them.
        private object? target;
        private readonly Dictionary<C3Input, (object Target, string Text)> editing = new();
        public C3Button AddSegment { get; }
        public C3Button RemoveSegment { get; }
        // Camera choices, as ShowCameras names them; Mixed where the chosen differ.
        public C3Select StartCamera { get; }
        public C3Select EndCamera { get; }
        // smooth or linear; Mixed where the chosen differ.
        public C3Select Easing { get; }
        public C3Checkbox Interface { get; }
        // One of Speeds; Mixed where the chosen differ.
        public C3Select Speed { get; }
        [C3Runtime.C3ProcessShared("constant table")]
        public static readonly IReadOnlyList<string> Speeds = new[] { "0.25", "0.5", "1", "2", "4", "8" };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Dictionary<string, (string? Key, string Text)> SpeedLabels = new()
        {
            ["0.25"] = (null, "0.25×"), ["0.5"] = (null, "0.5×"), ["1"] = (null, "1×"), ["2"] = (null, "2×"),
            ["4"] = (null, "4×"), ["8"] = (null, "8×"), [Mixed] = (null, Dash)
        };
        public IReadOnlyList<VisualElement> Rows => List.Rows;
        public IReadOnlyList<VisualElement> Groups { get; }

        // The cameras a segment may take: each choice's key and its text.
        // A country's flag colour beside its player's view.
        public void ShowCameras(IReadOnlyList<(string Key, string Text, Color? Flag)> cameras)
        {
            flags.Clear();
            foreach (string key in new List<string>(cameraLabels.Keys))
                if (key != Mixed) cameraLabels.Remove(key);
            var keys = new List<string>(cameras.Count);
            foreach ((string key, string text, Color? flag) in cameras)
            {
                keys.Add(key);
                cameraLabels[key] = (null, text);
                if (flag is { } colour) flags[key] = colour;
            }
            StartCamera.choices = keys;
            EndCamera.choices = new List<string>(keys);
            StartCamera.ChoiceLabels = cameraLabels;
            EndCamera.ChoiceLabels = cameraLabels;
        }

        // Each segment's line and which are chosen; then what the chosen
        // share, Mixed or null where they differ.
        public void ShowSegments(IReadOnlyList<string> lines, IReadOnlyCollection<int> selected, object chosen, string? start, string? end,
            string defaultStart, string defaultEnd, bool hasTimeRange,
            string? length, string startCamera, string endCamera, string easing, string speed, bool? interfaceShown, bool canRemove)
        {
            target = chosen;
            List.Show(lines, selected);
            In.Q<TextField>().textEdition.placeholder = defaultStart;
            Out.Q<TextField>().textEdition.placeholder = defaultEnd;
            InCurrent.SetEnabled(hasTimeRange);
            OutCurrent.SetEnabled(hasTimeRange);
            SetTime(In, start ?? Dash);
            SetTime(Out, end ?? Dash);
            SetTime(Length, length ?? Dash);
            StartCamera.SetValueWithoutNotify(startCamera);
            EndCamera.SetValueWithoutNotify(endCamera);
            Easing.SetValueWithoutNotify(easing);
            Speed.SetValueWithoutNotify(speed);
            if (interfaceShown is { } shown) C3EnvironmentPage.ShowToggle(Interface, shown);
            else
            {
                Interface.SetValueWithoutNotify(false);
                Interface.label = Dash;
                C3UiText.Literal(Interface.labelElement, Dash);
            }
            RemoveSegment.SetEnabled(canRemove);
        }

        // Recording: the list is the video's.
        public void ShowRecording(bool recording)
        {
            foreach (VisualElement group in Groups) group.SetEnabled(!recording);
        }

        // A field typed in keeps its text; one only stepped follows the segments.
        private void SetTime(C3Input field, string text)
        {
            if (field.focusController?.focusedElement is VisualElement focused && field.Contains(focused))
            {
                if (!editing.TryGetValue(field, out (object Target, string Text) edit) || field.value != edit.Text) return;
                editing[field] = (edit.Target, text);
            }
            field.SetValueWithoutNotify(text);
        }

        // Up or Down in a time field: the segments chosen when typing began,
        // the field, the direction, and whether Shift makes it a second.
        public event Action<object, C3Input, int, bool>? TimeStepped;

        private C3Input TimeField(string name)
        {
            var field = new C3Input { name = name };
            field.style.flexGrow = 1;
            // Text changed since typing began goes to the segments chosen then.
            void Enter(bool left)
            {
                if (!editing.TryGetValue(field, out (object Target, string Text) edit)) return;
                if (left) editing.Remove(field);
                else editing[field] = (edit.Target, field.value);
                if (field.value == edit.Text) return;
                if (field.value.Trim().Length == 0) TimeEntered?.Invoke(edit.Target, field, null);
                else if (C3TimeText.Parse(field.value) is { } seconds) TimeEntered?.Invoke(edit.Target, field, seconds);
                else Changed?.Invoke();
            }
            field.RegisterCallback<FocusInEvent>(_ =>
            {
                if (target != null && !editing.ContainsKey(field)) editing[field] = (target, field.value);
            }, TrickleDown.TrickleDown);
            field.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (KeyCode.UpArrow or KeyCode.DownArrow)) return;
                object? stepped = editing.TryGetValue(field, out (object Target, string Text) edit) ? edit.Target : target;
                if (stepped != null) TimeStepped?.Invoke(stepped, field, evt.keyCode == KeyCode.UpArrow ? 1 : -1, evt.shiftKey);
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            field.RegisterCallback<FocusOutEvent>(_ => Enter(left: true), TrickleDown.TrickleDown);
            field.RegisterCallback<NavigationSubmitEvent>(_ => Enter(left: false), TrickleDown.TrickleDown);
            return field;
        }

        // Text that read as no time: the fields show the segments again.
        public event Action? Changed;

        private static Button CurrentButton(string name, string key, string fallback)
        {
            var button = new C3IconButton(Resources.Load<Texture2D>("LoadGame/icon.auto")) { name = name, focusable = false };
            button.AddToClassList("recorder-current-time");
            return TooltipButton(button, key, fallback);
        }

        private static Button TooltipButton(Button button, string key, string fallback)
        {
            void Localize() => button.tooltip = C3UiText.KeyOf(button, key, fallback);
            button.RegisterCallback<AttachToPanelEvent>(_ => Localize());
            button.RegisterCallback<PointerOverEvent>(_ => Localize());
            return button;
        }

        internal static C3Button MiniButton(string name, string key, string fallback)
        {
            // Not focusable: the game keeps the keyboard.
            var button = new C3Button { name = name, Size = C3ButtonSize.Mini, focusable = false };
            button.SetCaptionKey(key, fallback);
            return button;
        }
    }
}
