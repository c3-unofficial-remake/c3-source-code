// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // A list of variable-height rows in the original's list states; C3Table's body.
    // Headings between the rows are not selectable; indices count every child.
    public sealed class C3SelectableList : C3Flex
    {
        private const string HeadingClass = "c3-selectable-list-heading";
        private VisualElement? selectedRow;
        private readonly C3DoubleClickGesture doubleClick;
        private readonly System.Collections.Generic.Dictionary<VisualElement, VisualElement> rows = new();

        public C3SelectableList()
        {
            doubleClick = new C3DoubleClickGesture(this);
            focusable = true;
            styleSheets.Add(Resources.Load<StyleSheet>("C3Table")
                ?? throw new InvalidOperationException("C3Table.uss is missing."));
            RegisterCallback<NavigationMoveEvent>(evt =>
            {
                if (evt.target != this || !Selectable || childCount == 0) return;
                int delta = evt.direction switch
                {
                    NavigationMoveEvent.Direction.Up => -1,
                    NavigationMoveEvent.Direction.Down => 1,
                    _ => 0
                };
                if (delta == 0) return;
                // Either arrow starts at the first row.
                int next = selectedIndex;
                if (next < 0)
                {
                    next = -1;
                    delta = 1;
                }
                do next += delta;
                while (next >= 0 && next < childCount && IsHeading(next));
                if (next >= 0 && next < childCount)
                {
                    Select(next);
                    ScrollToSelected();
                }
                evt.StopPropagation();
            });
            RegisterCallback<GeometryChangedEvent>(_ =>
            {
                foreach (VisualElement row in rows.Values) SpanPadding(row.Q("row-mark"));
            });
            RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (KeyCode.Return or KeyCode.KeypadEnter) || selectedIndex < 0 ||
                    Activated == null) return;
                Activated(selectedIndex);
                evt.StopPropagation();
            });
        }

        // A static list shows no hover and takes no clicks or arrows; Select
        // still marks a row.
        public bool Selectable
        {
            get => !ClassListContains("c3-table-static");
            set
            {
                EnableInClassList("c3-table-static", !value);
                focusable = value;
            }
        }

        public int selectedIndex => selectedRow?.parent == this ? IndexOf(selectedRow) : -1;
        public event Action<int>? SelectionChanged;
        // Enter on the selected row, or a double click on a row.
        public event Action<int>? Activated;

        public void AddHeading(VisualElement content)
        {
            content.AddToClassList(HeadingClass);
            Add(content);
        }

        // A content added again (a filter run) gets its row back instead of
        // a new wrapper and its two images.
        public void AddRow(VisualElement content)
        {
            if (rows.TryGetValue(content, out VisualElement? existing))
            {
                existing.Q("row-mark").RemoveFromClassList("c3-table-row-hovered");
                Add(existing);
                return;
            }

            var row = new VisualElement();
            rows.Add(content, row);
            row.style.flexShrink = 0;
            var mark = new VisualElement { name = "row-mark", pickingMode = PickingMode.Ignore };
            mark.AddToClassList("c3-table-row-mark");
            mark.style.top = 0;
            mark.style.bottom = 0;
            SpanPadding(mark);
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
            row.Add(content);
            row.RegisterCallback<PointerEnterEvent>(_ => mark.AddToClassList("c3-table-row-hovered"));
            row.RegisterCallback<PointerLeaveEvent>(_ => mark.RemoveFromClassList("c3-table-row-hovered"));
            row.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || !Selectable || IsInteractive(evt.target, row)) return;
                Select(IndexOf(row));
                Focus();
                if (doubleClick.Click(row, evt)) Activated?.Invoke(IndexOf(row));
            });
            Add(row);
        }

        // Evict a row permanently, releasing its cached content and selection.
        public void RemoveRowAt(int index)
        {
            VisualElement row = ElementAt(index);
            if (row == selectedRow) Select(-1);
            rows.Remove(row.ElementAt(1));
            row.RemoveFromHierarchy();
        }

        // Every row gone, the ones kept for a later filter run too.
        public void Reset()
        {
            Select(-1);
            doubleClick.Reset();
            rows.Clear();
            Clear();
        }

        public void Select(int index)
        {
            if (index < -1 || index >= childCount) throw new ArgumentOutOfRangeException(nameof(index));
            if (index >= 0 && IsHeading(index)) throw new ArgumentException("A heading is not selectable.", nameof(index));
            VisualElement? next = index >= 0 ? ElementAt(index) : null;
            if (next == selectedRow) return;
            selectedRow?.Q("row-mark").RemoveFromClassList("c3-table-row-selected");
            selectedRow = next;
            selectedRow?.Q("row-mark").AddToClassList("c3-table-row-selected");
            SelectionChanged?.Invoke(index);
        }

        // The heading over a group's first row stays in view with it.
        private void ScrollToSelected()
        {
            if (GetFirstAncestorOfType<C3ScrollView>() is not { } scroll || selectedRow == null) return;
            scroll.ScrollToSmoothly(selectedRow);
            int index = IndexOf(selectedRow);
            if (index > 0 && IsHeading(index - 1)) scroll.ScrollToSmoothly(ElementAt(index - 1));
        }

        // A row's hover and selection fill the list's full width, over its
        // side padding.
        private void SpanPadding(VisualElement mark)
        {
            mark.style.left = -resolvedStyle.paddingLeft;
            mark.style.right = -resolvedStyle.paddingRight;
        }

        // A click on a control in a row is the control's.
        private static bool IsInteractive(IEventHandler? target, VisualElement row)
        {
            for (var element = target as VisualElement; element != null && element != row; element = element.parent)
                if (element is Button or C3Input or C3Select or TextField || element.focusable) return true;
            return false;
        }

        private bool IsHeading(int index) => ElementAt(index).ClassListContains(HeadingClass);
    }
}
