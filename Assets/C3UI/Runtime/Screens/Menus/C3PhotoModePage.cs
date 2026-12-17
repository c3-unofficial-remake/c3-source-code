// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using C3UI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // Photo mode's settings: the camera's place, heading, pitch and focal
    // length, the shot's aspect ratio and supersampling, whether the
    // interface shows in it, whether markers (deposit icons, health bars, rings)
    // show and whether the match is paused, then Open folder and Screenshot. Rows are the
    // Environment window's; the presentation drives the camera from them.
    public sealed class C3PhotoModePage : VisualElement
    {
        public static readonly IReadOnlyDictionary<string, (string? Key, string Text)> Aspects =
            new Dictionary<string, (string? Key, string Text)>
            {
                ["screen"] = ("ui.photo.aspect_screen", "Screen"),
                ["21:9"] = (null, "21:9"),
                ["16:9"] = (null, "16:9"),
                ["3:2"] = (null, "3:2"),
                ["4:3"] = (null, "4:3"),
                ["1:1"] = (null, "1:1"),
                ["9:16"] = (null, "9:16")
            };

        public static readonly IReadOnlyDictionary<string, (string? Key, string Text)> Supersamples =
            new Dictionary<string, (string? Key, string Text)>
            {
                ["1"] = (null, "1×"),
                ["2"] = (null, "2×"),
                ["4"] = (null, "4×")
            };

        private readonly Label x = C3EnvironmentPage.Reading("photo-x-value");
        private readonly Label z = C3EnvironmentPage.Reading("photo-z-value");
        private readonly Label height = C3EnvironmentPage.Reading("photo-height-value");
        private readonly Label heading = C3EnvironmentPage.Reading("photo-heading-value");
        private readonly Label pitch = C3EnvironmentPage.Reading("photo-pitch-value");
        private readonly Label focal = C3EnvironmentPage.Reading("photo-focal-value");

        // bounds: the map's x/z extent; maximumHeight and the focal
        // lengths: the sliders' ends.
        internal C3PhotoModePage(Rect bounds, float maximumHeight, float minimumFocal, float maximumFocal)
        {
            name = "photo-mode";
            // The Environment window's rows, a tight step apart.
            var rows = new C3Flex { name = "photo-rows", Gap = C3Space.Tight };
            Add(rows);
            X = new C3Slider(string.Empty, bounds.xMin, bounds.xMax) { name = "photo-x" };
            Z = new C3Slider(string.Empty, bounds.yMin, bounds.yMax) { name = "photo-z" };
            Height = new C3Slider(string.Empty, 0f, maximumHeight) { name = "photo-height" };
            Heading = new C3Slider(string.Empty, 0f, 360f) { name = "photo-heading" };
            Pitch = new C3Slider(string.Empty, -89f, 89f) { name = "photo-pitch" };
            FocalLength = new C3Slider(string.Empty, minimumFocal, maximumFocal) { name = "photo-focal-length" };
            rows.Add(Row("ui.photo.x", "Position X", X, x));
            rows.Add(Row("ui.photo.z", "Position Z", Z, z));
            rows.Add(Row("ui.photo.height", "Height", Height, height));
            rows.Add(Row("ui.photo.heading", "Heading", Heading, heading));
            rows.Add(Row("ui.photo.pitch", "Pitch", Pitch, pitch));
            rows.Add(Row("ui.photo.focal_length", "Focal length", FocalLength, focal));
            foreach (C3Slider slider in new[] { X, Z, Height, Heading, Pitch, FocalLength })
                slider.RegisterValueChangedCallback(_ =>
                {
                    ShowReadings();
                    Changed?.Invoke();
                });
            Aspect = new C3Select(string.Empty, new List<string>(Aspects.Keys)) { name = "photo-aspect", ChoiceLabels = Aspects };
            rows.Add(Row("ui.photo.aspect", "Aspect ratio", Aspect));
            Supersample = new C3Select(string.Empty, new List<string>(Supersamples.Keys))
                { name = "photo-supersample", ChoiceLabels = Supersamples };
            rows.Add(Row("ui.photo.supersample", "Supersampling", Supersample));
            Interface = C3EnvironmentPage.Toggle("photo-interface");
            C3EnvironmentPage.ShowToggle(Interface, false);
            rows.Add(Row("ui.photo.interface", "Interface in the shot", Interface));
            Markers = C3EnvironmentPage.Toggle("photo-markers");
            C3EnvironmentPage.ShowToggle(Markers, true);
            rows.Add(Row("ui.photo.markers", "Markers", Markers));
            Paused = C3EnvironmentPage.Toggle("photo-paused");
            rows.Add(Row("text.pause", "Pause", Paused));
            // Not focusable: Enter takes the shot whatever was clicked last.
            Shoot = new C3Button { name = "photo-shoot", Size = C3ButtonSize.Small, focusable = false };
            Shoot.SetCaptionKey("ui.photo.shoot", "Screenshot");
            OpenFolder = new C3Button { name = "photo-open-folder", Size = C3ButtonSize.Small, focusable = false };
            OpenFolder.SetCaptionKey("ui.folders.open", "Open folder");
            var buttons = new C3Flex
            {
                name = "photo-buttons", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight
            };
            buttons.style.justifyContent = Justify.SpaceBetween;
            buttons.Add(OpenFolder);
            buttons.Add(Shoot);
            Add(buttons);
        }

        public C3Slider X { get; }
        public C3Slider Z { get; }
        public C3Slider Height { get; }
        // Degrees clockwise from north, and below the horizon.
        public C3Slider Heading { get; }
        public C3Slider Pitch { get; }
        public C3Slider FocalLength { get; }
        // One of Aspects' keys, and of Supersamples'.
        public C3Select Aspect { get; }
        public C3Select Supersample { get; }
        public C3Checkbox Interface { get; }
        // Deposit icons, building health bars and unit rings, on screen and in the shot.
        public C3Checkbox Markers { get; }
        // The match's pause, as the Pause key switches it.
        public C3Checkbox Paused { get; }
        public C3Button Shoot { get; }
        public C3Button OpenFolder { get; }
        // A slider moved: the camera follows them.
        public event Action? Changed;

        // The camera as it stands, moved by its keys or the mouse.
        public void ShowCamera(Vector3 position, float headingDegrees, float pitchDegrees, float focalLength)
        {
            X.SetValueWithoutNotify(position.x);
            Z.SetValueWithoutNotify(position.z);
            Height.SetValueWithoutNotify(position.y);
            Heading.SetValueWithoutNotify(Mathf.Repeat(headingDegrees, 360f));
            Pitch.SetValueWithoutNotify(pitchDegrees);
            FocalLength.SetValueWithoutNotify(focalLength);
            ShowReadings();
        }

        private void ShowReadings()
        {
            x.text = Mathf.RoundToInt(X.value).ToString(CultureInfo.InvariantCulture);
            z.text = Mathf.RoundToInt(Z.value).ToString(CultureInfo.InvariantCulture);
            height.text = Mathf.RoundToInt(Height.value).ToString(CultureInfo.InvariantCulture);
            heading.text = $"{Mathf.RoundToInt(Heading.value) % 360}°";
            pitch.text = $"{Mathf.RoundToInt(Pitch.value)}°";
            focal.text = FocalLength.value.ToString("0.#", CultureInfo.InvariantCulture);
        }

        private static C3Flex Row(string key, string fallback, params VisualElement[] editors) =>
            C3EnvironmentPage.Row(new C3UI.Localization.C3LocalizedLabel(key, fallback), editors);
    }
}
