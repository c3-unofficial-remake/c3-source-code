// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.UnitControl
{
    /// <summary>A horizontal 0–1 bar: the portrait's health line, or a command's framed progress.</summary>
    [UxmlElement]
    public partial class C3UnitMeter : VisualElement
    {
        private readonly VisualElement fill;
        private float fraction;

        public C3UnitMeter()
        {
            AddToClassList("c3-unit-meter");
            pickingMode = PickingMode.Ignore;
            (Resources.Load<VisualTreeAsset>("C3UnitMeter")
                ?? throw new InvalidOperationException("C3UnitMeter.uxml is missing.")).CloneTree(this);
            fill = this.Q("fill");
            Value = 1;
            FillColor = Color.green;
        }

        [UxmlAttribute]
        public float Value
        {
            get => fraction;
            set
            {
                fraction = Mathf.Clamp01(value);
                fill.style.width = Length.Percent(fraction * 100);
            }
        }

        [UxmlAttribute]
        public bool Framed
        {
            get => ClassListContains("c3-unit-meter-framed");
            set => EnableInClassList("c3-unit-meter-framed", value);
        }

        [UxmlAttribute] public Color FillColor { get => fill.style.backgroundColor.value; set => fill.style.backgroundColor = value; }
    }
}
