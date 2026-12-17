// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Globalization;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The video recorder's window, in groups under the game's
    // section titles: the video's size and frame rate, which the whole
    // recording shares; the segments (C3RecorderSegmentsPanel); then Record,
    // which is Stop while a video records, beside Open folder, and a line
    // under them: where the video went, or why it could not record. Rows are
    // the Environment window's: titles on the left, controls in one column
    // on the right.
    public sealed class C3RecorderPage : VisualElement
    {
        public static readonly IReadOnlyDictionary<string, (string? Key, string Text)> Sizes =
            new Dictionary<string, (string? Key, string Text)>
            {
                ["window"] = ("ui.recorder.size_window", "Window"),
                ["1920x1080"] = (null, "1080p"),
                ["2560x1440"] = (null, "1440p"),
                ["3840x2160"] = (null, "4K"),
                ["custom"] = ("ui.recorder.size_custom", "Custom")
            };

        public static readonly IReadOnlyDictionary<string, (string? Key, string Text)> FrameRates =
            new Dictionary<string, (string? Key, string Text)>
            {
                ["30"] = (null, "30"),
                ["60"] = (null, "60")
            };

        private readonly C3Flex output;
        private readonly C3Flex customRow;
        private readonly Label status = new() { name = "recorder-status", enableRichText = false };

        internal C3RecorderPage()
        {
            name = "recorder";
            AddToClassList("recorder-page");
            output = Group("recorder-output", "ui.recorder.group_output", "Output");
            Add(output);
            Size = new C3Select(string.Empty, new List<string>(Sizes.Keys)) { name = "recorder-size", ChoiceLabels = Sizes };
            output.Add(Row("ui.recorder.size", "Video size", Size));
            CustomWidth = new C3Input { name = "recorder-width" };
            CustomHeight = new C3Input { name = "recorder-height" };
            foreach (C3Input size in new[] { CustomWidth, CustomHeight })
            {
                size.style.width = 72;
                size.style.flexGrow = 0;
                size.style.flexShrink = 0;
            }
            customRow = Row("ui.recorder.custom_size", "Width × height", CustomWidth, CustomHeight);
            output.Add(customRow);
            Size.RegisterValueChangedCallback(evt => ShowCustom(evt.newValue));
            FrameRate = new C3Select(string.Empty, new List<string>(FrameRates.Keys)) { name = "recorder-frame-rate", ChoiceLabels = FrameRates };
            output.Add(Row("ui.recorder.frame_rate", "Frames a second", FrameRate));
            Record = SmallButton("recorder-record", "ui.recorder.record", "Record", C3ButtonSize.Mini);
            OpenFolder = SmallButton("recorder-open-folder", "ui.folders.open", "Open folder", C3ButtonSize.Mini);
            Preview = SmallButton("recorder-preview", "ui.recorder.preview", "Preview", C3ButtonSize.Mini);
            var buttons = new C3Flex { name = "recorder-buttons", Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight };
            buttons.Add(OpenFolder);
            buttons.Add(Preview);
            buttons.Add(Record);
            Add(buttons);
            status.style.whiteSpace = WhiteSpace.Normal;
            status.style.marginTop = 6;
            Add(status);
            ShowStatus(null);
        }

        // A group under the game's section title over its rule.
        internal static C3Flex Group(string name, string key, string fallback)
        {
            var group = new C3Flex { name = name, Gap = C3Space.Tight, Align = C3FlexAlign.Stretch };
            group.AddToClassList("recorder-group");
            var title = new C3LocalizedLabel(key, fallback);
            title.AddToClassList("c3-section-title");
            group.Add(title);
            group.Add(new C3Rule());
            return group;
        }

        // The groups between the output and Record.
        internal void AddGroup(VisualElement group) => Insert(IndexOf(Record.parent), group);

        // One of Sizes' keys.
        public C3Select Size { get; }
        public C3Input CustomWidth { get; }
        public C3Input CustomHeight { get; }
        // One of FrameRates' keys.
        public C3Select FrameRate { get; }
        public C3Button Record { get; }
        // Plays the chosen segments on screen; Stop while they play.
        public C3Button Preview { get; }
        // The videos folder, the last video picked in it.
        public C3Button OpenFolder { get; }
        public Label Status => status;

        // The custom size, as typed; zero where it is no number.
        public Vector2Int Custom => new(Number(CustomWidth.value), Number(CustomHeight.value));

        // The settings as last left.
        public void Show(string size, int width, int height, int frameRate)
        {
            Size.SetValueWithoutNotify(Sizes.ContainsKey(size) ? size : "window");
            ShowCustom(Size.value);
            CustomWidth.SetValueWithoutNotify(width.ToString(CultureInfo.InvariantCulture));
            CustomHeight.SetValueWithoutNotify(height.ToString(CultureInfo.InvariantCulture));
            FrameRate.SetValueWithoutNotify(frameRate.ToString(CultureInfo.InvariantCulture));
        }

        // Previewing: Preview is Stop, and Record waits.
        public void ShowPreviewing(bool previewing)
        {
            Record.SetEnabled(!previewing);
            if (previewing) Preview.SetCaptionKey("ui.recorder.stop", "Stop");
            else Preview.SetCaptionKey("ui.recorder.preview", "Preview");
        }

        // Recording: the settings are its, Record is Stop.
        public void ShowRecording(bool recording)
        {
            output.SetEnabled(!recording);
            if (recording) Record.SetCaptionKey("ui.recorder.stop", "Stop");
            else Record.SetCaptionKey("ui.recorder.record", "Record");
        }

        // A line under Record: where the video went, or why it could not
        // record; null clears it.
        public void ShowStatus(string? text, bool failure = false)
        {
            status.text = text ?? string.Empty;
            status.style.display = string.IsNullOrEmpty(text) ? DisplayStyle.None : DisplayStyle.Flex;
            status.EnableInClassList("recorder-status-failure", failure);
        }

        private void ShowCustom(string size) =>
            customRow.style.display = size == "custom" ? DisplayStyle.Flex : DisplayStyle.None;

        private static int Number(string text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;

        private static C3Button SmallButton(string name, string key, string fallback, C3ButtonSize size = C3ButtonSize.Small)
        {
            // Not focusable: the game keeps the keyboard.
            var button = new C3Button { name = name, Size = size, focusable = false };
            button.SetCaptionKey(key, fallback);
            return button;
        }

        internal static C3Flex Row(string key, string fallback, params VisualElement[] editors) =>
            C3EnvironmentPage.Row(new C3LocalizedLabel(key, fallback), editors);
    }
}
