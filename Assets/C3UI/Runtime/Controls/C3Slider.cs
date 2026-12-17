// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine.UIElements;

namespace C3UI.Controls
{
    [UxmlElement]
    public partial class C3Slider : Slider
    {
        public C3Slider() : this(string.Empty, 0, 100) { }

        public C3Slider(string label, float minimum, float maximum)
            : base(label, minimum, maximum)
        {
            AddToClassList("c3-slider");
            RegisterCallback<AttachToPanelEvent>(_ => ApplySkin());
        }

        private void ApplySkin()
        {
            VisualElement? tracker = this.Q(
                className: BaseSlider<float>.trackerUssClassName);
            VisualElement? dragger = this.Q(
                className: BaseSlider<float>.draggerUssClassName);
            if (tracker != null)
            {
                C3ControlSkin.ApplyBackground(
                    tracker,
                    "hud-material://slider.line");
            }

            if (dragger != null)
            {
                C3ControlSkin.ApplyBackground(
                    dragger,
                    "hud-material://slider.btn.normal");
            }
        }
    }
}
