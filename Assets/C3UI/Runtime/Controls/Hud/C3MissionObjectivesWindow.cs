// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // Translucent dark HUD overlay listing the active mission's visible
    // objectives beside the left-rail scroll toggle button.
    public sealed class C3MissionObjectivesWindow : VisualElement
    {
        private readonly VisualElement list = new() { name = "mission-objectives-list", pickingMode = PickingMode.Ignore };
        private bool collapsed;

        public C3MissionObjectivesWindow()
        {
            name = "mission-objectives";
            AddToClassList("c3-mission-objectives");
            pickingMode = PickingMode.Ignore;
            style.display = DisplayStyle.None;
            Add(list);
        }

        public bool Collapsed
        {
            get => collapsed;
            set
            {
                if (collapsed == value) return;
                collapsed = value;
                UpdateVisibility();
            }
        }

        public int ObjectiveCount { get; private set; }

        public void SetObjectives(IReadOnlyList<(string Text, bool Done)> objectives)
        {
            list.Clear();
            ObjectiveCount = objectives.Count;
            for (int i = 0; i < objectives.Count; i++)
            {
                (string text, bool done) = objectives[i];
                if (string.IsNullOrWhiteSpace(text)) continue;

                Label row = new("\u2022 " + text) { pickingMode = PickingMode.Ignore };
                row.AddToClassList("c3-mission-objective-row");
                if (done) row.AddToClassList("c3-mission-objective-done");
                if (i == objectives.Count - 1) row.AddToClassList("c3-mission-objective-last");
                list.Add(row);
            }
            UpdateVisibility();
        }

        private void UpdateVisibility()
        {
            style.display = ObjectiveCount > 0 && !collapsed ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
