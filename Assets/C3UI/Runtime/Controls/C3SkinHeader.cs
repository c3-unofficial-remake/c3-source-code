// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>
    /// The 32px leather header bar with its translucent right cap. The slot is
    /// a centered row; <see cref="Title"/> is the common single-label case.
    /// </summary>
    [UxmlElement]
    public partial class C3SkinHeader : VisualElement
    {
        private readonly Label title;

        public C3SkinHeader()
        {
            AddToClassList("c3-skin-header");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Panels")
                ?? throw new InvalidOperationException("C3Panels.uss is missing."));
            AddLeather(this);
            var cap = new C3Image
            {
                name = "cap",
                Source = "hud-material://skin.header.r",
                BackgroundSize = C3BackgroundSize.Native,
                pickingMode = PickingMode.Ignore
            };
            cap.AddToClassList("c3-skin-header-cap");
            hierarchy.Add(cap);
            Slot = new VisualElement { name = "slot" };
            Slot.AddToClassList("c3-slot");
            Slot.AddToClassList("c3-skin-header-slot");
            hierarchy.Add(Slot);
            title = new Label { name = "title", pickingMode = PickingMode.Ignore };
            title.AddToClassList("c3-skin-header-title");
            title.style.display = DisplayStyle.None;
            Slot.Add(title);
        }

        // skin.header.l is one whole 942px bar, not a tile: its left end
        // fades in over the first FlatFrom pixels and its last BarEdge
        // pixels darken into a border. It never stretches: the bar draws
        // once without that edge, a wider header repeats its flat middle
        // after it, and the cap ends it. C3Table's headers draw the same.
        private const int FlatFrom = 150;
        private const int BarEdge = 20;
        private const float BarWidth = 942 - BarEdge;

        internal static void AddLeather(VisualElement header)
        {
            var flat = Leather("background-flat", FlatFrom);
            flat.style.left = BarWidth;
            header.hierarchy.Add(flat);
            var bar = Leather("background", 0);
            bar.style.width = BarWidth;
            bar.style.maxWidth = Length.Percent(100);
            header.hierarchy.Add(bar);
        }

        private static C3Image Leather(string name, int from)
        {
            var leather = new C3Image
            {
                name = name,
                Source = "hud-material://skin.header.l",
                SourceInsets = new Vector4(from, 0, BarEdge, 0),
                HorizontalMode = C3ImageMode.Tile,
                BackgroundSize = C3BackgroundSize.Native,
                pickingMode = PickingMode.Ignore
            };
            leather.style.position = Position.Absolute;
            leather.style.left = 0;
            leather.style.top = 0;
            leather.style.right = 0;
            leather.style.bottom = 0;
            return leather;
        }

        public VisualElement Slot { get; }
        public Label TitleLabel => title;
        public override VisualElement contentContainer => Slot ?? this;

        [UxmlAttribute("title")]
        public string Title
        {
            get => title.text;
            set
            {
                C3UiText.Apply(title, value ?? string.Empty);
                title.style.display = string.IsNullOrEmpty(value) ? DisplayStyle.None : DisplayStyle.Flex;
            }
        }

        public void SetTitleKey(string key, string fallback)
        {
            C3UiText.ApplyKey(title, key, fallback);
            title.style.display = DisplayStyle.Flex;
        }
    }
}
