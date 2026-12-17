// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.UnitControl
{
    /// <summary>A characteristic: a 24px icon and its value, 7px apart, in a 60x24 cell.</summary>
    [UxmlElement]
    public partial class C3UnitStat : VisualElement
    {
        private readonly C3Image icon;
        private readonly Label text;

        public C3UnitStat()
        {
            AddToClassList("c3-unit-stat");
            pickingMode = PickingMode.Ignore;
            (Resources.Load<VisualTreeAsset>("C3UnitStat")
                ?? throw new InvalidOperationException("C3UnitStat.uxml is missing.")).CloneTree(this);
            icon = this.Q<C3Image>("icon");
            text = this.Q<Label>("text");
        }

        [UxmlAttribute] public string Source { get => icon.Source; set => icon.Source = value; }
        [UxmlAttribute] public string Text { get => text.text; set => text.text = value; }
        // The text key of its hint; empty for none.
        public string Hint { get; set; } = string.Empty;
        // The original's 0.125 icon blend for an absent value; the value text is hidden.
        [UxmlAttribute]
        public bool Zero
        {
            get => ClassListContains("c3-unit-stat-zero");
            set => EnableInClassList("c3-unit-stat-zero", value);
        }
    }
}
