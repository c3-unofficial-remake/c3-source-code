// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // A short list of one-line rows marked as the game's lists mark them,
    // whose rows a drag moves, a line showing where they land, and a double
    // click activates: the recorder's segments and the placed cameras. A
    // row may end in a button of its own.
    public sealed class C3DragList : VisualElement
    {
        // A press moves a row only past this many pixels; less is a click.
        private const float DragThreshold = 4f;

        private readonly VisualElement dropLine = new() { name = "drag-list-drop", pickingMode = PickingMode.Ignore };
        private readonly List<VisualElement> rows = new();
        private readonly HashSet<int> chosen = new();
        private int? dragFrom;
        private Vector2 pressedAt;
        private bool dragging;
        private int dropAt = -1;
        private readonly C3DoubleClickGesture doubleClick;
        private readonly Func<Button>? rowButton;

        internal C3DragList(string name, Func<Button>? rowButton = null)
        {
            this.name = name;
            this.rowButton = rowButton;
            doubleClick = new C3DoubleClickGesture(this);
            AddToClassList("c3-drag-list");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Table")
                ?? throw new InvalidOperationException("C3Table.uss is missing."));
            dropLine.AddToClassList("c3-drag-list-drop");
            dropLine.style.display = DisplayStyle.None;
            Add(dropLine);
            RegisterCallback<PointerMoveEvent>(OnDrag);
            RegisterCallback<PointerUpEvent>(OnDrop);
            RegisterCallback<PointerCaptureOutEvent>(_ => EndDrag());
        }

        public IReadOnlyList<VisualElement> Rows => rows;
        public VisualElement DropLine => dropLine;

        // A row pressed: its index, with Ctrl (add or drop it) or Shift (a run).
        public event Action<int, bool, bool>? RowClicked;
        // The chosen rows dragged to stand before this row (the count: after the last).
        public event Action<int>? RowsDropped;
        // A row double-clicked.
        public event Action<int>? RowActivated;
        // A row's own button clicked.
        public event Action<int>? RowButtonClicked;

        // Each row's line, and which are chosen.
        public void Show(IReadOnlyList<string> lines, IReadOnlyCollection<int> selected)
        {
            while (rows.Count > lines.Count)
            {
                rows[^1].RemoveFromHierarchy();
                rows.RemoveAt(rows.Count - 1);
            }
            while (rows.Count < lines.Count) rows.Add(Row(rows.Count));
            chosen.Clear();
            chosen.UnionWith(selected);
            for (int index = 0; index < lines.Count; index++)
            {
                rows[index].Q<Label>().text = lines[index];
                rows[index].Q("row-mark").EnableInClassList("c3-table-row-selected", chosen.Contains(index));
            }
        }

        private VisualElement Row(int index)
        {
            var row = new VisualElement { name = "drag-list-row" };
            row.AddToClassList("c3-drag-list-row");
            row.AddToClassList("c3-cursor-default");
            var mark = new VisualElement { name = "row-mark", pickingMode = PickingMode.Ignore };
            mark.AddToClassList("c3-table-row-mark");
            mark.style.top = 0;
            mark.style.bottom = 0;
            foreach (string state in new[] { "hover", "selected" })
            {
                var background = new C3Image
                {
                    Source = "hud-material://combobox.list." + state,
                    HorizontalMode = C3ImageMode.Tile,
                    VerticalMode = C3ImageMode.Tile,
                    BackgroundSize = C3BackgroundSize.Native,
                    pickingMode = PickingMode.Ignore
                };
                background.AddToClassList("c3-fill");
                background.AddToClassList("c3-table-row-" + state + "-background");
                mark.Add(background);
            }
            row.Add(mark);
            var line = new Label { pickingMode = PickingMode.Ignore };
            line.AddToClassList("c3-drag-list-line");
            row.Add(line);
            if (rowButton?.Invoke() is { } button)
            {
                row.AddToClassList("c3-drag-list-row-with-button");
                button.AddToClassList("c3-drag-list-row-button");
                // The press is the button's alone: it neither chooses nor drags the row.
                button.RegisterCallback<PointerDownEvent>(evt => evt.StopPropagation());
                button.clicked += () => RowButtonClicked?.Invoke(index);
                row.Add(button);
            }
            row.RegisterCallback<PointerEnterEvent>(_ => mark.AddToClassList("c3-table-row-hovered"));
            row.RegisterCallback<PointerLeaveEvent>(_ => mark.RemoveFromClassList("c3-table-row-hovered"));
            row.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                bool toggle = evt.ctrlKey || evt.commandKey;
                // A press on a chosen row may start dragging them all; it
                // chooses that row alone only once let go without a drag.
                if (toggle || evt.shiftKey || !chosen.Contains(index)) RowClicked?.Invoke(index, toggle, evt.shiftKey);
                dragFrom = toggle || evt.shiftKey ? null : index;
                pressedAt = evt.position;
                dragging = false;
                if (dragFrom != null) this.CapturePointer(evt.pointerId);
                if (doubleClick.Click(row, evt)) RowActivated?.Invoke(index);
                evt.StopPropagation();
            });
            Insert(IndexOf(dropLine), row);
            return row;
        }

        private void OnDrag(PointerMoveEvent evt)
        {
            if (dragFrom == null || !this.HasPointerCapture(evt.pointerId) || rows.Count == 0) return;
            dragging |= Vector2.Distance(evt.position, pressedAt) > DragThreshold;
            if (!dragging) return;
            float y = this.WorldToLocal(evt.position).y;
            dropAt = rows.Count;
            for (int index = 0; index < rows.Count; index++)
            {
                if (y < rows[index].layout.center.y)
                {
                    dropAt = index;
                    break;
                }
            }
            float lineAt = dropAt < rows.Count ? rows[dropAt].layout.yMin : rows[^1].layout.yMax;
            dropLine.style.top = lineAt - 1;
            dropLine.style.display = DisplayStyle.Flex;
        }

        private void OnDrop(PointerUpEvent evt)
        {
            if (dragFrom is not { } from || !this.HasPointerCapture(evt.pointerId)) return;
            this.ReleasePointer(evt.pointerId);
            int at = dropAt;
            bool moved = dragging;
            EndDrag();
            if (moved && at >= 0) RowsDropped?.Invoke(at);
            else if (!moved) RowClicked?.Invoke(from, false, false);
        }

        private void EndDrag()
        {
            dragFrom = null;
            dragging = false;
            dropAt = -1;
            dropLine.style.display = DisplayStyle.None;
        }
    }
}
