// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    public readonly struct C3HudPlanShortfall
    {
        public C3HudPlanShortfall(string icon, int amount)
        {
            Icon = icon;
            Amount = amount;
        }

        public string Icon { get; }
        public int Amount { get; }
    }

    // One plan queue item as the HUD draws it.
    public sealed class C3HudPlanItem
    {
        public C3HudPlanItem(string icon, string title, string count, bool pinned, float? progress,
            IReadOnlyList<C3HudPlanShortfall> missing, C3TooltipContent? tooltip = null, bool available = true,
            string badge = "", bool ready = false)
        {
            Ready = ready;
            Badge = badge;
            Tooltip = tooltip;
            Available = available;
            Icon = icon;
            Title = title;
            Count = count;
            Pinned = pinned;
            Progress = progress;
            Missing = missing;
        }

        public string Icon { get; }
        public string Title { get; }
        public string Count { get; }
        public bool Pinned { get; }
        // How far the one being made is, while one is.
        public float? Progress { get; }
        // What the rest still lacks, in the game's resource order.
        public IReadOnlyList<C3HudPlanShortfall> Missing { get; }
        // The unit control cell's tooltip for it.
        public C3TooltipContent? Tooltip { get; }
        // False while a requirement, a locked era or the lack of anything
        // to make it with keeps the player from making it: the cell darkens
        // as the unit control's does. Lacking resources leaves it available.
        public bool Available { get; }
        // The portrait of the unit an upgrade is for, in the cell's
        // bottom-right badge; empty for anything else.
        public string Badge { get; }
        // A click would make it now; otherwise the click is silent, as on a
        // unit control cell that cannot be used.
        public bool Ready { get; }
    }

    // The plan queue down the right edge under the build line: a toggle,
    // then one command cell per item with what it still lacks beside it,
    // straight on the world.
    public sealed class C3HudPlanQueue : VisualElement
    {
        // Two lacks a column; the next column sits further from the cell.
        private const int PerColumn = 2;
        private readonly C3CommandSlot toggle;
        private readonly VisualElement list = new() { name = "hud-plans-list", pickingMode = PickingMode.Ignore };
        // The scrollbar's arrows, shown while rows wait above or below.
        private readonly C3Image moreAbove = new() { name = "hud-plans-more-above", pickingMode = PickingMode.Ignore,
            Source = "hud-material://scroller.btn.up", BackgroundSize = C3BackgroundSize.Stretch };
        private readonly C3Image moreBelow = new() { name = "hud-plans-more-below", pickingMode = PickingMode.Ignore,
            Source = "hud-material://scroller.btn.down", BackgroundSize = C3BackgroundSize.Stretch };
        private readonly List<Row> rows = new();
        private IReadOnlyList<C3HudPlanItem> items = Array.Empty<C3HudPlanItem>();
        private bool expanded = true;
        // A row's cell and the gap under it; the toggle takes one too.
        private const float RowPitch = 50;
        private float maximumHeight = float.PositiveInfinity;
        // The first item shown: rows past the room above the minimap wait
        // under the wheel.
        private int first;

        public C3HudPlanQueue()
        {
            name = "hud-plans";
            pickingMode = PickingMode.Ignore;
            toggle = new C3CommandSlot { name = "hud-plans-toggle", focusable = false };
            toggle.PrimaryClicked += (_, _) => Expanded = !Expanded;
            Add(toggle);
            Add(moreAbove);
            Add(list);
            Add(moreBelow);
            // The wheel over an item counts it, so the rest of a long queue
            // comes under the wheel over the toggle.
            toggle.RegisterCallback<WheelEvent>(evt =>
            {
                if (evt.delta.y == 0) return;
                Scroll(evt.delta.y > 0 ? 1 : -1);
                evt.StopPropagation();
            });
            // At the right edge: the full tooltips open to the left. The
            // toggle's keeps its top at the toggle's, clear of the bars above.
            C3Tooltip.Prefer(list, C3TooltipPlacement.Left);
            C3Tooltip.Prefer(toggle, C3TooltipPlacement.LeftTop);
            Expanded = true;
            Show(items);
        }

        // A click on an item: its index, the mouse button and the modifiers.
        public event Action<int, int, EventModifiers>? Clicked;
        // The wheel over an item: its index, +1 a notch up or -1 down, and
        // the modifiers.
        public event Action<int, int, EventModifiers>? Wheeled;

        public bool Expanded
        {
            get => expanded;
            set
            {
                expanded = value;
                // The formations toggle's arrows.
                toggle.Source = expanded ? "hud-material://icons.control.hideobjectives" : "hud-material://icons.control.showobjectives";
                list.style.display = expanded ? DisplayStyle.Flex : DisplayStyle.None;
                ShowWindow();
            }
        }

        public IReadOnlyList<C3HudPlanItem> Items => items;

        // The fold toggle, whose wheel scrolls the queue.
        public C3CommandSlot Toggle => toggle;

        // Whether rows wait above or below the ones shown.
        public bool MoreAbove => moreAbove.style.display == DisplayStyle.Flex;
        public bool MoreBelow => moreBelow.style.display == DisplayStyle.Flex;

        // The height the queue may take, from its top to above the minimap;
        // the rows that fit show, whole.
        public float MaximumHeight
        {
            get => maximumHeight;
            set
            {
                if (maximumHeight == value) return;
                maximumHeight = value;
                ShowWindow();
            }
        }

        // How many rows fit under the toggle.
        public int VisibleRows => float.IsPositiveInfinity(maximumHeight) ? 1000
            : Math.Max(1, (int)((maximumHeight - RowPitch) / RowPitch));

        // The first item shown.
        public int First => first;

        // By whole rows, within the queue.
        public void Scroll(int rows)
        {
            first += rows;
            ShowWindow();
        }

        // The cell of the item at an index, while it shows.
        public C3CommandSlot? Cell(int index) => index >= 0 && index < items.Count ? rows[index].Slot : null;

        // Every cell made so far, by index, and each one made later.
        public IEnumerable<C3CommandSlot> Cells
        {
            get { foreach (Row row in rows) yield return row.Slot; }
        }
        public event Action<int, C3CommandSlot>? CellAdded;

        public void Show(IReadOnlyList<C3HudPlanItem> next)
        {
            items = next;
            style.display = next.Count == 0 ? DisplayStyle.None : DisplayStyle.Flex;
            for (int index = 0; index < next.Count; index++) RowAt(index).Show(next[index]);
            ShowWindow();
        }

        private void ShowWindow()
        {
            first = Math.Clamp(first, 0, Math.Max(0, items.Count - VisibleRows));
            for (int index = 0; index < rows.Count; index++)
                rows[index].Element.style.display = index >= first && index < Math.Min(items.Count, first + VisibleRows)
                    ? DisplayStyle.Flex : DisplayStyle.None;
            moreAbove.style.display = expanded && first > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            moreBelow.style.display = expanded && first + VisibleRows < items.Count ? DisplayStyle.Flex : DisplayStyle.None;
        }

        // Rows are kept and hidden, so an item leaving never re-creates the
        // ones after it.
        private Row RowAt(int index)
        {
            while (rows.Count <= index)
            {
                int key = rows.Count;
                var row = new Row(key);
                // Each click of a double click acts once more, as a unit
                // control cell takes it.
                row.Slot.PrimaryClicked += (modifiers, _) => Click(key, 0, modifiers);
                row.Slot.SecondaryClicked += (modifiers, _) => Click(key, 1, modifiers);
                row.Slot.MiddleClicked += modifiers => Click(key, 2, modifiers);
                row.Slot.RegisterCallback<WheelEvent>(evt =>
                {
                    if (evt.delta.y == 0) return;
                    Wheel(key, evt.delta.y < 0 ? 1 : -1, evt.modifiers);
                    evt.StopPropagation();
                });
                rows.Add(row);
                list.Add(row.Element);
                CellAdded?.Invoke(key, row.Slot);
            }
            return rows[index];
        }

        private void Click(int index, int button, EventModifiers modifiers)
        {
            if (index < items.Count) Clicked?.Invoke(index, button, modifiers);
        }

        // A notch of the wheel over an item, as the wheel makes it; a test
        // outside a panel turns it through here.
        internal void Wheel(int index, int notches, EventModifiers modifiers)
        {
            if (index < items.Count) Wheeled?.Invoke(index, notches, modifiers);
        }

        private sealed class Row
        {
            private readonly List<VisualElement> columns = new();

            public Row(int key)
            {
                Element = new VisualElement { name = "hud-plan-" + key, pickingMode = PickingMode.Ignore };
                Element.AddToClassList("c3-hud-plan");
                Slot = new C3CommandSlot { name = "hud-plan-cell-" + key, focusable = false };
                Element.Add(Slot);
            }

            public VisualElement Element { get; }
            public C3CommandSlot Slot { get; }

            public void Show(C3HudPlanItem item)
            {
                Slot.Source = item.Icon;
                Slot.ResourceSource = item.Badge;
                Slot.Queue = item.Count;
                Slot.MaskOpacity = item.Available ? 0 : C3CommandSlot.UnavailableMaskOpacity;
                Slot.EnableInClassList(C3UiSounds.SilentClickClass, !item.Ready);
                Slot.ShowProgress = item.Progress.HasValue;
                Slot.Progress = item.Progress ?? 0;
                int needed = (item.Missing.Count + PerColumn - 1) / PerColumn;
                while (columns.Count < needed)
                {
                    var column = new VisualElement { pickingMode = PickingMode.Ignore };
                    column.AddToClassList("c3-hud-plan-column");
                    columns.Add(column);
                    Element.Add(column);
                }
                for (int index = 0; index < columns.Count; index++)
                {
                    VisualElement column = columns[index];
                    column.style.display = index < needed ? DisplayStyle.Flex : DisplayStyle.None;
                    int first = index * PerColumn;
                    int shown = Math.Max(0, Math.Min(PerColumn, item.Missing.Count - first));
                    while (column.childCount < shown) column.Add(Shortfall());
                    for (int line = 0; line < column.childCount; line++)
                    {
                        VisualElement entry = column[line];
                        entry.style.display = line < shown ? DisplayStyle.Flex : DisplayStyle.None;
                        if (line >= shown) continue;
                        C3HudPlanShortfall shortfall = item.Missing[first + line];
                        ((C3Image)entry[0]).Source = shortfall.Icon;
                        ((Label)entry[1]).text = shortfall.Amount.ToString();
                    }
                }
            }

            private static VisualElement Shortfall()
            {
                var entry = new VisualElement { pickingMode = PickingMode.Ignore };
                entry.AddToClassList("c3-hud-plan-shortfall");
                var icon = new C3Image { pickingMode = PickingMode.Ignore, BackgroundSize = C3BackgroundSize.Stretch };
                icon.AddToClassList("c3-hud-plan-resource");
                var amount = new Label { pickingMode = PickingMode.Ignore };
                amount.AddToClassList("c3-hud-plan-amount");
                entry.Add(icon);
                entry.Add(amount);
                return entry;
            }
        }
    }
}
