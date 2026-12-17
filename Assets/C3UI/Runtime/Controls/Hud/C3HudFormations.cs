// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    public readonly struct C3HudFormation : IEquatable<C3HudFormation>
    {
        public C3HudFormation(ulong id, string icon, int count, int number, bool selected)
        {
            Id = id;
            Icon = icon;
            Count = count;
            Number = number;
            Selected = selected;
        }

        public ulong Id { get; }
        public string Icon { get; }
        // Soldiers only: the officer and the drummer are not counted.
        public int Count { get; }
        // The formation's roster number, as its unit panel badge shows it.
        public int Number { get; }
        public bool Selected { get; }

        public bool Equals(C3HudFormation other) => Id == other.Id && Icon == other.Icon && Count == other.Count &&
            Number == other.Number && Selected == other.Selected;
    }

    // The player's formations under the idle buttons: a tab, then one cell
    // per formation in roster order. The tab shares a row with the control
    // groups'; C3HudLayout puts it there.
    public sealed class C3HudFormations : VisualElement
    {
        // Five cells a row, six rows; more scroll.
        private const int Columns = 5;
        private const int Rows = 6;
        // The metal's 4px sides; scrolling adds the 4px rail rule and the
        // 22px scroller.
        private const float FrameSides = 2 * 4;
        private const float ScrollerWidth = 4 + 22;
        // A framed list: metal, then the scrolling grid on its skin.
        private readonly C3Metal frame = new() { name = "hud-formations-frame" };
        private readonly C3ScrollView scroll = new() { name = "hud-formations-scroll" };
        private readonly VisualElement list = new() { name = "hud-formations-list", pickingMode = PickingMode.Ignore };
        private readonly List<C3CommandSlot> slots = new();
        private IReadOnlyList<C3HudFormation> formations = Array.Empty<C3HudFormation>();
        private int hovered = -1;
        private int visibleRows = Rows;
        private readonly C3Image tabState;
        private bool expanded;

        public C3HudFormations()
        {
            name = "hud-formations";
            pickingMode = PickingMode.Ignore;
            Toggle = new C3CommandSlot
                { name = "hud-formations-toggle", focusable = false };
            Toggle.PrimaryClicked += (_, _) => Expanded = !Expanded;
            Toggle.Source = "hud-material://icons.control.squareformation";
            tabState = C3HudControlGroups.TabState(Toggle);
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            scroll.style.maxHeight = Rows * C3UnitControl.CellSize;
            scroll.VerticalRail.Add(new C3Rule { Orientation = C3RuleOrientation.Vertical, style = { width = 4 } });
            scroll.Add(list);
            frame.Add(scroll);
            Add(frame);
            Expanded = false;
            Show(formations);
        }

        public event Action<ulong, EventModifiers, int>? Clicked;
        private ulong lastClicked;

        public C3CommandSlot Toggle { get; }

        // The Show squads setting: off hides the tab and the list, and an
        // expanded list folds (Withdrawn).
        public bool Available
        {
            get => available;
            set
            {
                if (value == available) return;
                available = value;
                bool wasExpanded = expanded;
                if (!value) Expanded = false;
                ApplyDisplay();
                if (wasExpanded && !value) Withdrawn?.Invoke();
            }
        }

        public event Action? Withdrawn;
        private bool available = true;

        public event Action<bool>? ExpandedChanged;

        public bool Expanded
        {
            get => expanded;
            set
            {
                bool changed = value != expanded;
                expanded = value;
                C3HudControlGroups.ShowTabState(tabState, expanded);
                ApplyDisplay();
                if (changed) ExpandedChanged?.Invoke(value);
            }
        }

        private void ApplyDisplay()
        {
            Toggle.style.display = formations.Count == 0 || !available ? DisplayStyle.None : DisplayStyle.Flex;
            style.display = formations.Count == 0 || !expanded || !available ? DisplayStyle.None : DisplayStyle.Flex;
        }

        // The formation under the pointer, or 0.
        public ulong Hovered => expanded && hovered >= 0 && hovered < formations.Count ? formations[hovered].Id : 0;

        public IReadOnlyList<C3HudFormation> Formations => formations;

        public void Show(IReadOnlyList<C3HudFormation> next)
        {
            IReadOnlyList<C3HudFormation> shown = formations;
            formations = next;
            // A slot hidden under the pointer never gets its PointerLeave.
            if (hovered >= next.Count) hovered = -1;
            ApplyDisplay();
            Toggle.Count = next.Count == 0 ? string.Empty : next.Count.ToString();
            // The scroller and its rail only while there is more than fits.
            bool scrolls = next.Count > Columns * visibleRows;
            scroll.verticalScrollerVisibility = scrolls ? ScrollerVisibility.AlwaysVisible : ScrollerVisibility.Hidden;
            scroll.VerticalRail.style.display = scrolls ? DisplayStyle.Flex : DisplayStyle.None;
            // As wide as its cells, so a few formations leave no empty skin.
            float width = Math.Min(next.Count, Columns) * C3UnitControl.CellSize;
            list.style.width = width;
            frame.style.width = width + FrameSides + (scrolls ? ScrollerWidth : 0);
            for (int index = 0; index < next.Count; index++)
            {
                C3HudFormation formation = next[index];
                // A cell showing this formation already keeps its texts.
                if (index < shown.Count && shown[index].Equals(formation)) continue;
                C3CommandSlot slot = Slot(index);
                slot.style.display = DisplayStyle.Flex;
                slot.Source = formation.Icon;
                slot.Count = formation.Count.ToString();
                slot.Badge = formation.Number.ToString();
                slot.Selected = formation.Selected;
            }
            for (int index = next.Count; index < slots.Count; index++) slots[index].style.display = DisplayStyle.None;
        }

        // The height left above the unit control: as many rows as fit, at
        // most six, at least one; the rest scroll.
        public void FitHeight(float height)
        {
            int fitting = float.IsNaN(height) ? Rows : (int)Math.Floor((height - FrameSides) / C3UnitControl.CellSize);
            fitting = Math.Clamp(fitting, 1, Rows);
            if (fitting == visibleRows) return;
            visibleRows = fitting;
            scroll.style.maxHeight = visibleRows * C3UnitControl.CellSize;
            IReadOnlyList<C3HudFormation> shown = formations;
            formations = Array.Empty<C3HudFormation>();
            Show(shown);
        }

        // Cells are kept and hidden, so a formation leaving never re-creates
        // the ones after it.
        private C3CommandSlot Slot(int index)
        {
            while (slots.Count <= index)
            {
                int key = slots.Count;
                var slot = new C3CommandSlot { name = "hud-formation-" + key, focusable = false };
                slot.PrimaryClicked += (modifiers, clickCount) =>
                {
                    if (key >= formations.Count) return;
                    ulong id = formations[key].Id;
                    // The pointer counts clicks wherever they land: a quick
                    // click on another formation is a first click, not a
                    // double click on this one.
                    if (id != lastClicked) clickCount = 1;
                    lastClicked = id;
                    Clicked?.Invoke(id, modifiers, clickCount);
                };
                slot.RegisterCallback<PointerEnterEvent>(_ => hovered = key);
                slot.RegisterCallback<PointerLeaveEvent>(_ =>
                {
                    if (hovered == key) hovered = -1;
                });
                slots.Add(slot);
                list.Add(slot);
            }
            return slots[index];
        }
    }
}
