// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3UI.Controls.Hud;
using Unity.Entities;

namespace C3Objects
{
    // The HUD's control groups (C3HudControlGroups): per group its
    // living units by type, counted on the HUD cadence and whenever the
    // groups or the selection change.
    public partial class C3SelectionUiSystem
    {
        private readonly C3HudControlGroup?[] shownGroups = new C3HudControlGroup?[C3HudControlGroups.Count];
        private readonly List<Entity> groupMembers = new();
        private readonly Dictionary<string, (string Icon, int Count, int Selected)> groupTypes = new();
        private readonly List<C3HudControlGroupType> groupTypeList = new();
        private int lastControlGroupsVersion = -1;
        private bool? controlGroupsShown;

        private void UpdateControlGroups(bool refresh, bool shown)
        {
            if (World.GetExistingSystemManaged<C3SelectionSystem>() is not { } selection) return;
            bool changed = shown != controlGroupsShown;
            if (!changed && !refresh && selection.ControlGroupsVersion == lastControlGroupsVersion) return;
            lastControlGroupsVersion = selection.ControlGroupsVersion;
            controlGroupsShown = shown;
            for (int number = 0; number < C3HudControlGroups.Count; number++)
            {
                C3HudControlGroup group = CountControlGroup(selection, number);
                if (group.Equals(shownGroups[number])) continue;
                shownGroups[number] = group;
                changed = true;
            }
            if (changed) UnitControl.ApplyControlGroups((C3HudControlGroup?[])shownGroups.Clone(), shown);
        }

        private C3HudControlGroup CountControlGroup(C3SelectionSystem selection, int number)
        {
            selection.LiveControlGroupMembers(number, groupMembers);
            groupTypes.Clear();
            foreach (Entity entity in groupMembers)
            {
                if (!EntityManager.HasComponent<C3Selectable>(entity)) continue;
                int selected = EntityManager.HasComponent<C3Selected>(entity) &&
                    EntityManager.IsComponentEnabled<C3Selected>(entity) ? 1 : 0;
                string key = selection.ControlGroupType(entity);
                groupTypes[key] = groupTypes.TryGetValue(key, out var type)
                    ? (type.Icon, type.Count + 1, type.Selected + selected)
                    : (Icon(EntityManager.GetComponentData<C3Selectable>(entity)), 1, selected);
            }
            groupTypeList.Clear();
            foreach (var (key, type) in groupTypes)
                groupTypeList.Add(new C3HudControlGroupType(key, type.Icon, type.Count, type.Selected == type.Count));
            return new C3HudControlGroup(groupTypeList);
        }
    }
}
