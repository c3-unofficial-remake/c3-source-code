// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.UnitControl
{
    /// <summary>The portrait column: the 46px icon with its count, the health bar and the hit points, 2px apart.</summary>
    [UxmlElement]
    public partial class C3UnitPortrait : C3Flex
    {
        private readonly C3Image icon;
        private readonly Label count;
        private readonly Label healthText;
        private readonly C3UnitMeter health;
        private int unitCount;
        private int currentHealth;

        public event Action<EventModifiers, int>? Clicked;

        public C3UnitPortrait()
        {
            AddToClassList("c3-unit-portrait");
            pickingMode = PickingMode.Ignore;
            Gap = C3Space.Hairline;
            (Resources.Load<VisualTreeAsset>("C3UnitPortrait")
                ?? throw new InvalidOperationException("C3UnitPortrait.uxml is missing.")).CloneTree(this);
            icon = this.Q<C3Image>("icon");
            count = this.Q<Label>("count");
            healthText = this.Q<Label>("health-text");
            health = this.Q<C3UnitMeter>("health");
            icon.parent.pickingMode = PickingMode.Position;
            icon.parent.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) Clicked?.Invoke(evt.modifiers, evt.clickCount);
            });
            Count = 1;
            CurrentHealth = 0;
        }

        [UxmlAttribute]
        public string Source
        {
            get => icon.Source;
            set
            {
                icon.Source = value;
                icon.parent.style.display = string.IsNullOrEmpty(value) ? DisplayStyle.None : DisplayStyle.Flex;
            }
        }
        [UxmlAttribute]
        public int Count
        {
            get => unitCount;
            set
            {
                if (unitCount == Mathf.Max(1, value)) return;
                unitCount = Mathf.Max(1, value);
                count.text = unitCount.ToString();
            }
        }

        [UxmlAttribute]
        public int CurrentHealth
        {
            get => currentHealth;
            set
            {
                if (currentHealth == Mathf.Max(0, value) && healthText.text.Length != 0) return;
                currentHealth = Mathf.Max(0, value);
                healthText.text = currentHealth.ToString();
            }
        }
        [UxmlAttribute] public float Health { get => health.Value; set => health.Value = value; }
        [UxmlAttribute] public Color HealthColor { get => health.FillColor; set => health.FillColor = value; }
        [UxmlAttribute]
        public bool ShowHealth
        {
            get => !ClassListContains("c3-unit-hide-health");
            set => EnableInClassList("c3-unit-hide-health", !value);
        }
    }
}
