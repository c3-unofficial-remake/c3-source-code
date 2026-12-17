// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;
using C3UI.Localization;

namespace C3UI.Controls
{
    // Plain: no art and no size of its own, for a control drawn by its owner.
    public enum C3ButtonSize { Large, Medium, Small, Mini, Plain }

    [UxmlElement]
    public partial class C3Button : Button
    {
        private readonly Label caption;
        private C3ButtonSize size = C3ButtonSize.Medium;
        private bool isChecked;

        public C3Button() : this(string.Empty) { }

        public C3Button(string text)
        {
            AddToClassList("c3-button");
            Template.CloneTree(this);
            caption = this.Q<Label>("caption");
            Caption = text;
            Size = size;
        }

        [UxmlAttribute]
        public string Caption
        {
            get => caption.text;
            set => C3UiText.Apply(caption, value);
        }

        [UxmlAttribute]
        public C3ButtonSize Size
        {
            get => size;
            set
            {
                RemoveFromClassList("c3-button-size-" + size.ToString().ToLowerInvariant());
                size = value;
                string materialSize = size.ToString().ToLowerInvariant();
                AddToClassList("c3-button-size-" + materialSize);
                foreach (string state in new[] { "normal", "hover", "pressed", "checked", "disabled" })
                {
                    this.Q<C3Image>("background-" + state).Source =
                        size == C3ButtonSize.Plain ? string.Empty : $"hud-material://btn.{materialSize}.{state}";
                }
            }
        }

        /// <summary>Shows the authored checked artwork without adding layout space.</summary>
        [UxmlAttribute("checked")]
        public bool Checked
        {
            get => isChecked;
            set
            {
                isChecked = value;
                EnableInClassList("c3-button-checked-state", value);
            }
        }

        public void SetCaptionKey(string key, string fallback) =>
            C3UiText.ApplyKey(caption, key, fallback);

        private static VisualTreeAsset Template => Resources.Load<VisualTreeAsset>("C3Button")
            ?? throw new InvalidOperationException("C3Button.uxml is missing.");
    }
}
