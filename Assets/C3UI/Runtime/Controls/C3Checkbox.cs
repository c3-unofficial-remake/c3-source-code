// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    public enum C3LabelPosition { Right, Left }

    [UxmlElement]
    public partial class C3Checkbox : Toggle
    {
        private readonly VisualElement disabledArt = new() { pickingMode = PickingMode.Ignore };
        private readonly VisualElement mixedArt = new() { pickingMode = PickingMode.Ignore };
        private C3LabelPosition labelPosition = C3LabelPosition.Right;
        private C3Image? art;

        public C3Checkbox() : this(string.Empty) { }

        public C3Checkbox(string label) : base(label)
        {
            AddToClassList("c3-checkbox");
            if (string.IsNullOrEmpty(label)) labelElement.RemoveFromHierarchy();
            // USS shows it over the box while disabled and unchecked.
            disabledArt.AddToClassList("c3-checkbox-disabled-art");
            this.Q(className: checkmarkUssClassName)?.Add(disabledArt);
            mixedArt.AddToClassList("c3-checkbox-mixed-art");
            this.Q(className: checkmarkUssClassName)?.Add(mixedArt);
            RegisterCallback<AttachToPanelEvent>(_ => ApplySkin());
            RegisterCallback<ChangeEvent<bool>>(_ => ApplySkin());
        }

        /// <summary>Which side of the box the label sits on.</summary>
        [UxmlAttribute("label-position")]
        public C3LabelPosition LabelPosition
        {
            get => labelPosition;
            set
            {
                labelPosition = value;
                EnableInClassList("c3-checkbox-label-left", value == C3LabelPosition.Left);
            }
        }

        /// <summary>
        /// Draws the original's art over the box while checked, in place of the
        /// check mark; unchecked shows the empty box.
        /// </summary>
        public void ShowArt(string source, Vector4 insets)
        {
            if (art == null)
            {
                art = new C3Image { pickingMode = PickingMode.Ignore };
                art.AddToClassList("c3-fill");
                this.Q(className: checkmarkUssClassName)?.Insert(0, art);
            }
            art.Source = source;
            art.SourceInsets = insets;
            ApplySkin();
        }

        /// <summary>
        /// Some, not all, of what it stands for holds: an inset dash in the
        /// empty box.
        /// </summary>
        public bool Mixed
        {
            get => ClassListContains("c3-checkbox-mixed");
            set
            {
                EnableInClassList("c3-checkbox-mixed", value);
                ApplySkin();
            }
        }

        public override void SetValueWithoutNotify(bool newValue)
        {
            base.SetValueWithoutNotify(newValue);
            ApplySkin();
        }

        private void ApplySkin()
        {
            VisualElement? checkmark = this.Q(className: Toggle.checkmarkUssClassName);
            if (checkmark == null)
            {
                return;
            }

            if (art != null) art.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
            C3ControlSkin.ApplyBackground(
                checkmark,
                value && art == null
                    ? "hud-material://checkbox.checked"
                    : "hud-material://checkbox.normal");
            C3ControlSkin.ApplyBackground(disabledArt, "hud-material://checkbox.disabled");
        }
    }
}
