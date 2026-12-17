// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    [UxmlElement]
    public partial class C3HudStatusStack : VisualElement
    {
        private readonly Button objectives;
        private readonly C3Image objectivesIcon;
        private readonly Button peasants;
        private readonly Button mines;
        public event System.Action? ObjectivesClicked;
        public event System.Action<EventModifiers, int>? IdlePeasantsClicked;
        public event System.Action<EventModifiers, int>? IdleMinesClicked;
        public C3HudStatusStack()
        {
            AddToClassList("c3-hud-status-stack");
            C3Tooltip.Prefer(this, C3TooltipPlacement.Beside);
            // Mission objectives scroll toggle sits at the top of the left rail
            // right below the population house icon, only shown in missions.
            objectives = AddStatus("icons.control.showobjectives", "mission-objectives-toggle");
            objectives.AddToClassList("c3-hud-objectives-toggle");
            objectives.style.display = DisplayStyle.None;
            objectivesIcon = objectives.Q<C3Image>();
            peasants = AddStatus("icons.control.idlepeasants", "idle-peasants");
            mines = AddStatus("icons.control.idlemines", "idle-mines");
            objectives.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) ObjectivesClicked?.Invoke();
            });
            peasants.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) IdlePeasantsClicked?.Invoke(evt.modifiers, evt.clickCount);
            });
            mines.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.button == 0) IdleMinesClicked?.Invoke(evt.modifiers, evt.clickCount);
            });
        }

        public Button ObjectivesButton => objectives;
        public string ObjectivesTooltip { get; private set; } = string.Empty;

        public void SetMissionObjectivesState(bool active, bool hasObjectives, bool visible, string tooltip)
        {
            objectives.style.display = active ? DisplayStyle.Flex : DisplayStyle.None;
            if (!active)
            {
                ObjectivesTooltip = string.Empty;
                return;
            }
            bool showing = hasObjectives && visible;
            objectivesIcon.Source = showing
                ? "hud-material://icons.control.hideobjectives"
                : "hud-material://icons.control.showobjectives";
            objectives.EnableInClassList("c3-hud-objectives-empty", !hasObjectives);
            ObjectivesTooltip = tooltip ?? string.Empty;
        }

        private Button AddStatus(string source, string name)
        {
            var row = new Button { name = name };
            row.AddToClassList(C3UiSounds.SilentClickClass);
            row.AddToClassList("c3-hud-status-row");
            var image = new C3Image { Source = "hud-material://" + source };
            image.AddToClassList("c3-image");
            image.pickingMode = PickingMode.Ignore;
            row.Add(image);
            var count = new Label { name = "count", pickingMode = PickingMode.Ignore };
            count.AddToClassList("c3-hud-status-count");
            row.Add(count);
            Add(row);
            return row;
        }

        public void SetCounts(int idlePeasants, int idleMines)
        {
            peasants.Q<Label>("count").text = idlePeasants > 0 ? idlePeasants.ToString() : string.Empty;
            mines.Q<Label>("count").text = idleMines > 0 ? idleMines.ToString() : string.Empty;
            peasants.EnableInClassList("c3-hud-no-idle-workers", idlePeasants == 0);
            mines.EnableInClassList("c3-hud-no-idle-mines", idleMines == 0);
        }
    }
}
