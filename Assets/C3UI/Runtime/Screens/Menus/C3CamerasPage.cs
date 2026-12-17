// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The Cameras window over a replay: the cameras placed in
    // the world, in a list a drag reorders and a double click goes to, with
    // + Camera, which keeps the camera as it stands; then the chosen one's
    // name, position, heading, tilt and focal length, Go to, which moves the
    // view there, and Delete. Groups and rows are the Record window's.
    public sealed class C3CamerasPage : VisualElement
    {
        private readonly C3Flex chosen;

        internal C3CamerasPage()
        {
            name = "cameras";
            AddToClassList("recorder-page");
            C3Flex placed = C3RecorderPage.Group("cameras-placed", "ui.cameras.placed", "Placed cameras");
            placed.Add(List);
            Place = C3RecorderSegmentsPanel.MiniButton("cameras-place", "ui.recorder.camera_place", "+ Camera");
            var buttons = new C3Flex { name = "cameras-list-buttons", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            buttons.Add(Place);
            placed.Add(buttons);
            Add(placed);
            chosen = C3RecorderPage.Group("cameras-chosen", "ui.cameras.camera", "Camera");
            Name = new C3Input { name = "cameras-name" };
            Name.style.flexGrow = 1;
            Track(Name);
            // Typed into the camera chosen when typing began, whichever is chosen now.
            Name.RegisterValueChangedCallback(evt =>
            {
                if (editing.TryGetValue(Name, out (object Target, string Text) edit)) NameTyped?.Invoke(edit.Target, evt.newValue);
            });
            Name.RegisterCallback<FocusOutEvent>(_ =>
            {
                if (editing.Remove(Name, out (object Target, string Text) edit)) NameLeft?.Invoke(edit.Target);
            }, TrickleDown.TrickleDown);
            chosen.Add(C3RecorderPage.Row("ui.cameras.name", "Name", Name));
            // A row a field, in the window's one right column.
            X = Number("cameras-x");
            Y = Number("cameras-y");
            Z = Number("cameras-z");
            Yaw = Number("cameras-yaw");
            Pitch = Number("cameras-pitch");
            Focal = Number("cameras-focal");
            chosen.Add(C3RecorderPage.Row("ui.cameras.x", "X", X));
            chosen.Add(C3RecorderPage.Row("ui.cameras.height", "Height", Y));
            chosen.Add(C3RecorderPage.Row("ui.cameras.z", "Z", Z));
            chosen.Add(C3RecorderPage.Row("ui.cameras.heading", "Heading", Yaw));
            chosen.Add(C3RecorderPage.Row("ui.cameras.tilt", "Tilt", Pitch));
            chosen.Add(C3RecorderPage.Row("ui.cameras.focal", "Focal length", Focal));
            GoTo = C3RecorderSegmentsPanel.MiniButton("cameras-go-to", "ui.cameras.go_to", "Go to");
            Duplicate = C3RecorderSegmentsPanel.MiniButton("cameras-duplicate", "ui.cameras.duplicate", "Duplicate");
            SetToView = C3RecorderSegmentsPanel.MiniButton("cameras-set-to-view", "ui.cameras.set_to_view", "Set to view");
            Remove = C3RecorderSegmentsPanel.MiniButton("cameras-remove", "ui.recorder.segment_remove", "Delete");
            var actions = new C3Flex { name = "cameras-buttons", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            // Two rows of the window's Mini buttons: the view and the camera, then the list.
            actions.Add(GoTo);
            actions.Add(SetToView);
            chosen.Add(actions);
            var more = new C3Flex { name = "cameras-more-buttons", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            more.Add(Duplicate);
            more.Add(Remove);
            chosen.Add(more);
            Add(chosen);
            var hint = new C3LocalizedLabel("ui.cameras.keys_hint", "WASD move the view, Q and E down and up, arrows turn it, Shift faster");
            hint.name = "cameras-keys-hint";
            hint.AddToClassList("c3-field-label");
            hint.style.whiteSpace = WhiteSpace.Normal;
            hint.style.marginTop = 8;
            Add(hint);
        }

        public C3DragList List { get; } = new("cameras-list");
        public C3Button Place { get; }
        public C3Input Name { get; }
        public C3Input X { get; }
        public C3Input Y { get; }
        public C3Input Z { get; }
        // Degrees.
        public C3Input Yaw { get; }
        public C3Input Pitch { get; }
        public C3Input Focal { get; }
        public C3Button GoTo { get; }
        public C3Button Duplicate { get; }
        // The chosen camera takes the view as it stands.
        public C3Button SetToView { get; }
        public C3Button Remove { get; }

        // A number field left or entered with new text: the camera chosen when
        // typing began, and the field.
        public event Action<object, C3Input>? NumberEntered;
        // The name typed for a camera, and the name field left.
        public event Action<object, string>? NameTyped;
        public event Action<object>? NameLeft;

        // The camera the fields show, as Show last named it.
        private object? target;
        // Each field being typed in: the camera then chosen and its text then.
        private readonly Dictionary<C3Input, (object Target, string Text)> editing = new();

        // The cameras' names in order, the chosen one's index (-1: none) and
        // the chosen camera itself, its name and its settings. A field being
        // typed in keeps its text.
        public void Show(IReadOnlyList<string> names, int chosenIndex, object? chosenCamera, string name,
            (float X, float Y, float Z, float Yaw, float Pitch, float Focal)? settings)
        {
            target = chosenCamera;
            List.Show(names, chosenIndex >= 0 ? new[] { chosenIndex } : Array.Empty<int>());
            chosen.SetEnabled(chosenIndex >= 0);
            Set(Name, name);
            // No camera chosen: the fields stand empty.
            Set(X, settings is { } shown ? Text(shown.X) : string.Empty);
            Set(Y, settings is { } height ? Text(height.Y) : string.Empty);
            Set(Z, settings is { } depth ? Text(depth.Z) : string.Empty);
            Set(Yaw, settings is { } heading ? Text(heading.Yaw) : string.Empty);
            Set(Pitch, settings is { } tilt ? Text(tilt.Pitch) : string.Empty);
            Set(Focal, settings is { } focal ? Text(focal.Focal) : string.Empty);
        }

        // A finite number as typed, or null.
        public static float? Read(C3Input field) =>
            float.TryParse(field.value.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
            float.IsFinite(value) ? value : null;

        // A field remembers the camera and its text as typing begins.
        private void Track(C3Input field) => field.RegisterCallback<FocusInEvent>(_ =>
        {
            if (target != null && !editing.ContainsKey(field)) editing[field] = (target, field.value);
        }, TrickleDown.TrickleDown);

        // Text changed since typing began goes to the camera it began on.
        private void Commit(C3Input field, bool left)
        {
            if (!editing.TryGetValue(field, out (object Target, string Text) edit)) return;
            if (left) editing.Remove(field);
            else editing[field] = (edit.Target, field.value);
            if (field.value != edit.Text) NumberEntered?.Invoke(edit.Target, field);
        }

        private static string Text(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

        // A field typed in keeps its text; one only stepped follows the camera.
        private void Set(C3Input field, string text)
        {
            if (field.focusController?.focusedElement is VisualElement focused && field.Contains(focused))
            {
                if (!editing.TryGetValue(field, out (object Target, string Text) edit) || field.value != edit.Text) return;
                editing[field] = (edit.Target, text);
            }
            field.SetValueWithoutNotify(text);
        }

        private C3Input Number(string fieldName)
        {
            var field = new C3Input { name = fieldName };
            field.style.flexGrow = 1;
            Track(field);
            field.RegisterCallback<FocusOutEvent>(_ => Commit(field, left: true), TrickleDown.TrickleDown);
            field.RegisterCallback<NavigationSubmitEvent>(_ => Commit(field, left: false), TrickleDown.TrickleDown);
            // Up and Down step it by 1, by 10 with Shift, at once.
            field.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (KeyCode.UpArrow or KeyCode.DownArrow)) return;
                float step = (evt.keyCode == KeyCode.UpArrow ? 1 : -1) * (evt.shiftKey ? 10 : 1);
                field.SetValueWithoutNotify(Text((Read(field) ?? 0) + step));
                Commit(field, left: false);
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            return field;
        }
    }
}
