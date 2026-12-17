// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // All a recording shows on screen besides its video: a
    // pulsing dot, the video's length so far and the whole of it, and a bar
    // to Out. It draws on the screen only, never in the video.
    // A plain box, drawn with no HUD art: it sits on a panel of its own,
    // outside the HUD, where the HUD's materials are not set up.
    public sealed class C3HudRecordingIndicator : VisualElement
    {
        // How often the dot pulses.
        public const long PulseMilliseconds = 600;

        private readonly VisualElement dot = new() { name = "recording-dot", pickingMode = PickingMode.Ignore };
        private readonly Label clock = new() { name = "recording-clock", pickingMode = PickingMode.Ignore };
        private readonly Label hint = new() { name = "recording-hint", pickingMode = PickingMode.Ignore };
        private readonly VisualElement bar = new() { name = "recording-bar", pickingMode = PickingMode.Ignore };
        private readonly VisualElement fill = new() { name = "recording-fill", pickingMode = PickingMode.Ignore };

        public C3HudRecordingIndicator()
        {
            name = "recording-indicator";
            pickingMode = PickingMode.Ignore;
            styleSheets.Add(Resources.Load<StyleSheet>("C3HudLayout"));
            var row = new VisualElement { name = "recording-row", pickingMode = PickingMode.Ignore };
            row.Add(dot);
            row.Add(clock);
            row.Add(hint);
            Add(row);
            bar.Add(fill);
            Add(bar);
            schedule.Execute(() => dot.ToggleInClassList("recording-dot-dim")).Every(PulseMilliseconds);
        }

        public Label Clock => clock;
        // What stops it, in the HUD's language: it stands outside the HUD.
        public Label Hint => hint;

        // elapsed and total as clocks; share: how far to Out, null when it records until stopped.
        public void Show(string elapsed, string? total, float? share)
        {
            clock.text = total == null ? elapsed : elapsed + " / " + total;
            bar.style.display = share == null ? DisplayStyle.None : DisplayStyle.Flex;
            fill.style.width = Length.Percent(100 * Mathf.Clamp01(share ?? 0));
        }
    }
}
