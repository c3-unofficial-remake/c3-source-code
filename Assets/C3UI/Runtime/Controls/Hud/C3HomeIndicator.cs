// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    [UxmlElement]
    public partial class C3HomeIndicator : VisualElement
    {
        private readonly C3Image icon;
        private readonly Label text;
        private IVisualElementScheduledItem? blink;
        private double fadeStarted;

        public C3HomeIndicator()
        {
            AddToClassList("c3-home-indicator");
            C3Tooltip.Prefer(this, C3TooltipPlacement.Beside);
            icon = new C3Image { Source = "hud-material://icons.nofarm", pickingMode = PickingMode.Position };
            icon.AddToClassList("c3-home-icon");
            Add(icon);
            text = new Label();
            text.AddToClassList("c3-home-text");
            Add(text);
        }

        public VisualElement Icon => icon;

        public string Count{ get => text.text; set => text.text = value; }

        public bool Exhausted
        {
            get => blink != null;
            set
            {
                if (value == Exhausted) return;
                if (value)
                {
                    fadeStarted = Time.realtimeSinceStartupAsDouble;
                    icon.style.opacity = 0;
                    blink = schedule.Execute(UpdateFade).Every(16);
                }
                else
                {
                    blink?.Pause();
                    blink = null;
                    icon.style.opacity = StyleKeyword.Null;
                }
            }
        }

        private void UpdateFade()
        {
            // The original's script-local fading time, in seconds, with no
            // hold.
            float elapsed = (float)(Time.realtimeSinceStartupAsDouble - fadeStarted);
            icon.style.opacity = Mathf.PingPong(elapsed / (85f / 100), 1);
        }
    }
}
