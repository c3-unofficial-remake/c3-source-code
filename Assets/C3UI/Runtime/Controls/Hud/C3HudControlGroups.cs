// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Controls.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    public readonly struct C3HudControlGroupType : IEquatable<C3HudControlGroupType>
    {
        public C3HudControlGroupType(string key, string icon, int count, bool selected)
        {
            Key = key;
            Icon = icon;
            Count = count;
            Selected = selected;
        }

        public string Key { get; }
        public string Icon { get; }
        public int Count { get; }
        // Every unit of this type in the group is selected.
        public bool Selected { get; }

        public bool Equals(C3HudControlGroupType other) => Key == other.Key && Icon == other.Icon && Count == other.Count &&
            Selected == other.Selected;
    }

    public sealed class C3HudControlGroup : IEquatable<C3HudControlGroup>
    {
        public static readonly C3HudControlGroup Empty = new(Array.Empty<C3HudControlGroupType>());

        // The types in row order: the most numerous first, ties by key.
        public C3HudControlGroup(IEnumerable<C3HudControlGroupType> types)
        {
            Types = types.OrderByDescending(type => type.Count)
                .ThenBy(type => type.Key, StringComparer.Ordinal).ToArray();
            Total = Types.Sum(type => type.Count);
        }

        public IReadOnlyList<C3HudControlGroupType> Types { get; }
        public int Total { get; }

        public bool Equals(C3HudControlGroup? other) => other != null && Types.SequenceEqual(other.Types);
    }

    // The control groups under their tab beside the squads': two columns of
    // five rows, keys 1 to 5 then 6 to 0; where five rows do not fit above
    // the unit control, fewer rows a column in more columns, so every group
    // keeps its full cells. A row is the group's label with
    // its unit types running right from it, peeking out behind one another,
    // and opens to full cells while the pointer is over it.
    public sealed class C3HudControlGroups : VisualElement
    {
        public const int Count = 10;
        public const int Rows = 5;
        public const float LabelWidth = 30;
        // Rows a command cell high, 2px apart; the columns as Figma spaces them.
        public const float RowPitch = C3UnitControl.CellSize + 2;
        public const float ColumnPitch = 134;
        private const float CellGap = 2;
        // How far each next type of a closed row peeks out behind the last.
        private const float Peek = 8;
        private const int OpenMilliseconds = 120;
        private const int CloseMilliseconds = 80;
        // A closed row's front cell and peeks stop short of the next column;
        // the rest show on hover.
        private const int ClosedTypes = 1 + (int)((ColumnPitch - LabelWidth - 2 * CellGap - C3UnitControl.CellSize) / Peek);
        private readonly List<VisualElement> columns = new();
        private readonly Row[] rows = new Row[Count];
        private int rowsPerColumn;
        private int openColumn = -1;
        private bool expanded;
        private bool available = true;
        private readonly C3Image tabState;

        public C3HudControlGroups()
        {
            name = "hud-control-groups";
            pickingMode = PickingMode.Ignore;
            // The standard's number names the groups, so the tab needs no text.
            Toggle = new C3CommandSlot
                { name = "hud-control-groups-toggle", focusable = false, Source = "hud-material://icons.control.controlgroups" };
            Toggle.PrimaryClicked += (_, _) => Expanded = !Expanded;
            tabState = TabState(Toggle);
            for (int index = 0; index < Count; index++) rows[index] = new Row(this, NumberAt(index));
            Flow(Rows);
            // Folded, so a match opens without ten empty tiles under the chat.
            Expanded = false;
        }

        // The tab beside the squads': it unfolds the groups and folds the
        // squads. C3HudLayout puts it in the tab row.
        public C3CommandSlot Toggle { get; }

        public event Action<bool>? ExpandedChanged;

        public bool Expanded
        {
            get => expanded;
            set
            {
                bool changed = value != expanded;
                expanded = value;
                ShowTabState(tabState, expanded);
                Apply();
                if (changed) ExpandedChanged?.Invoke(value);
            }
        }

        // A tab's state, small in its corner: the objectives' scroll arrow
        // pointing to open while folded, to close while expanded. A frame
        // would read as a selected cell.
        internal static C3Image TabState(C3CommandSlot tab)
        {
            var state = new C3Image { pickingMode = PickingMode.Ignore };
            state.AddToClassList("c3-hud-unit-list-tab-state");
            tab.Add(state);
            return state;
        }

        internal static void ShowTabState(C3Image state, bool expanded) =>
            state.Source = expanded ? "hud-material://icons.control.hideobjectives" : "hud-material://icons.control.showobjectives";

        // The Show control groups setting and the editor's Edit mode: off
        // hides the tab and the groups.
        public bool Available
        {
            get => available;
            set
            {
                available = value;
                Apply();
            }
        }

        private void Apply()
        {
            Toggle.style.display = available ? DisplayStyle.Flex : DisplayStyle.None;
            style.display = available && expanded ? DisplayStyle.Flex : DisplayStyle.None;
        }

        // Plain, Shift, Ctrl and Ctrl+Shift act as on the group's number key.
        public event Action<int, EventModifiers>? GroupClicked;
        // One type of an open row: only those units of the group.
        public event Action<int, string, EventModifiers>? TypeClicked;

        // The group number of a row: keys 1 to 9, then 0.
        public static int NumberAt(int index) => (index + 1) % Count;

        private Row RowOf(int number) => rows[(number + Count - 1) % Count];

        // The height left above the unit control: as many rows a column as
        // fit, at most five, at least one.
        public void FitHeight(float height)
        {
            int fitting = float.IsNaN(height) ? Rows : (int)Math.Floor((height + CellGap) / RowPitch);
            Flow(Math.Clamp(fitting, 1, Rows));
        }

        public int RowsPerColumn => rowsPerColumn;

        private void Flow(int perColumn)
        {
            if (perColumn == rowsPerColumn) return;
            rowsPerColumn = perColumn;
            int used = (Count + perColumn - 1) / perColumn;
            while (columns.Count < used)
            {
                var column = new VisualElement { name = "hud-control-groups-column-" + columns.Count, pickingMode = PickingMode.Ignore };
                column.AddToClassList("c3-hud-control-groups-column");
                column.style.left = columns.Count * ColumnPitch;
                columns.Add(column);
                Add(column);
            }
            for (int column = 0; column < columns.Count; column++)
                columns[column].style.display = column < used ? DisplayStyle.Flex : DisplayStyle.None;
            for (int index = 0; index < Count; index++)
            {
                rows[index].Column = index / perColumn;
                rows[index].style.top = index % perColumn * RowPitch;
                columns[index / perColumn].Add(rows[index]);
            }
            style.height = perColumn * RowPitch - CellGap;
            Resize();
        }

        // As wide as the closed rows reach, so the HUD keeps the chat and the
        // notices clear of them.
        private void Resize()
        {
            int used = (Count + rowsPerColumn - 1) / rowsPerColumn;
            float width = (used - 1) * ColumnPitch + LabelWidth;
            foreach (Row row in rows)
                if (row.Group.Types.Count > 0)
                    width = Math.Max(width, row.Column * ColumnPitch + LabelWidth + CellGap + C3UnitControl.CellSize +
                        (Math.Min(row.Group.Types.Count, ClosedTypes) - 1) * Peek);
            style.width = width;
        }

        // Groups by number; a missing or null group shows empty.
        public void Show(IReadOnlyList<C3HudControlGroup?> groups)
        {
            for (int index = 0; index < Count; index++)
            {
                int number = NumberAt(index);
                rows[index].Show(number < groups.Count ? groups[number] ?? C3HudControlGroup.Empty : C3HudControlGroup.Empty);
            }
            Resize();
        }

        // The cells of a group's row, the one by the label first.
        public IReadOnlyList<C3CommandSlot> Cells(int number) => RowOf(number).Cells;

        public VisualElement Label(int number) => RowOf(number).Label;

        // The "+N" a closed row ends with when it hides types, else empty.
        public string More(int number) => RowOf(number).MoreText;

        public bool IsOpen(int number) => RowOf(number).Open;

        public void SetOpen(int number, bool open) => RowOf(number).SetOpen(open);

        public VisualElement Column(int number) => columns[RowOf(number).Column];

        // The open row's column draws over the other one, which fades.
        private void Opened(int column, bool open)
        {
            if (open)
            {
                openColumn = column;
                columns[column].BringToFront();
            }
            else if (openColumn == column && rows.All(row => !row.Open))
            {
                openColumn = -1;
                // Each column over the one before, so a closed row never
                // covers the next column's tiles.
                foreach (VisualElement each in columns) each.BringToFront();
            }
            for (int index = 0; index < columns.Count; index++)
                columns[index].EnableInClassList("c3-hud-control-groups-faded", openColumn >= 0 && index != openColumn);
        }

        private sealed class Row : VisualElement
        {
            private readonly C3HudControlGroups owner;
            private readonly int number;
            private readonly VisualElement cellsBox = new() { name = "hud-control-group-cells", pickingMode = PickingMode.Ignore };
            private readonly List<C3CommandSlot> cells = new();
            private readonly Label total = new() { name = "hud-control-group-total", pickingMode = PickingMode.Ignore };
            private readonly Label more = new() { name = "hud-control-group-more", pickingMode = PickingMode.Ignore };
            private bool labelPressed;

            public Row(C3HudControlGroups owner, int number)
            {
                this.owner = owner;
                this.number = number;
                name = "hud-control-group-" + number;
                AddToClassList("c3-hud-control-group");
                Add(cellsBox);
                cellsBox.Add(more);
                Label = new C3Skin { name = "hud-control-group-label" };
                Label.Add(new Label(number.ToString()) { name = "hud-control-group-key", pickingMode = PickingMode.Ignore });
                Label.Add(total);
                // Only a press that began on the label clicks it, as on a
                // command cell.
                Label.RegisterCallback<PointerDownEvent>(evt => labelPressed = evt.button == 0);
                Label.RegisterCallback<PointerUpEvent>(evt =>
                {
                    if (!labelPressed || evt.button != 0) return;
                    labelPressed = false;
                    owner.GroupClicked?.Invoke(number, evt.modifiers);
                });
                Label.RegisterCallback<PointerLeaveEvent>(_ => labelPressed = false);
                Add(Label);
                RegisterCallback<PointerEnterEvent>(_ => SetOpen(true));
                RegisterCallback<PointerLeaveEvent>(_ => SetOpen(false));
                Show(C3HudControlGroup.Empty);
            }

            public C3HudControlGroup Group { get; private set; } = C3HudControlGroup.Empty;
            public int Column { get; set; }
            public C3Skin Label { get; }
            public IReadOnlyList<C3CommandSlot> Cells => cells.GetRange(0, Group.Types.Count);
            public bool Open { get; private set; }
            public string MoreText => more.text;

            public void Show(C3HudControlGroup group)
            {
                if (group.Equals(Group) && cells.Count > 0) return;
                Group = group;
                bool empty = group.Types.Count == 0;
                EnableInClassList("c3-hud-control-group-empty", empty);
                total.text = empty ? string.Empty : group.Total.ToString();
                while (cells.Count < group.Types.Count)
                {
                    var cell = new C3CommandSlot { focusable = false };
                    cell.SelectionSource = "hud-material://icons.control.frame.active.1";
                    int at = cells.Count;
                    cell.PrimaryClicked += (modifiers, _) =>
                    {
                        if (at < Group.Types.Count) owner.TypeClicked?.Invoke(number, Group.Types[at].Key, modifiers);
                    };
                    // The cell by the label is in front: each next one goes behind.
                    cellsBox.Insert(0, cell);
                    cells.Add(cell);
                }
                for (int index = 0; index < cells.Count; index++)
                {
                    C3CommandSlot cell = cells[index];
                    bool shown = index < group.Types.Count;
                    cell.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
                    if (!shown) continue;
                    C3HudControlGroupType type = group.Types[index];
                    cell.Source = type.Icon;
                    cell.Count = type.Count.ToString();
                    cell.Selected = type.Selected;
                    cell.EnableInClassList("c3-hud-control-group-behind", index > 0);
                }
                if (empty) SetOpen(false);
                else Place(animate: false);
                Truncate();
            }

            public void SetOpen(bool open)
            {
                open &= Group.Types.Count > 0;
                if (open == Open) return;
                Open = open;
                EnableInClassList("c3-hud-control-group-open", open);
                if (open) BringToFront();
                Place(animate: true);
                Truncate();
                owner.Opened(Column, open);
            }

            // Closed, the types past those that fit hide, the last shown fades
            // and the row ends in how many more there are.
            private void Truncate()
            {
                int types = Group.Types.Count;
                bool truncated = !Open && types > ClosedTypes;
                for (int index = 0; index < cells.Count; index++)
                {
                    cells[index].style.display = index < types && (Open || index < ClosedTypes) ? DisplayStyle.Flex : DisplayStyle.None;
                    cells[index].EnableInClassList("c3-hud-control-group-fading", truncated && index == ClosedTypes - 1);
                }
                more.text = truncated ? "+" + (types - ClosedTypes) : string.Empty;
                more.style.display = truncated ? DisplayStyle.Flex : DisplayStyle.None;
            }

            private void Place(bool animate)
            {
                float step = Open ? C3UnitControl.CellSize : Peek;
                var duration = new List<TimeValue> { new(animate ? Open ? OpenMilliseconds : CloseMilliseconds : 0, TimeUnit.Millisecond) };
                for (int index = 0; index < cells.Count; index++)
                {
                    C3CommandSlot cell = cells[index];
                    cell.style.transitionDuration = duration;
                    cell.style.translate = new Translate(index * step, 0);
                }
            }
        }
    }
}
