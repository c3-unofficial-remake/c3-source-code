// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // A column's heading and its share of the width; the rows' cells follow
    // it.
    public class C3TableColumn
    {
        public C3TableColumn(string title, StyleLength width)
            : this(() => new C3LocalizedLabel(title), width) { }

        public C3TableColumn(Func<VisualElement> heading, StyleLength width)
        {
            Heading = heading;
            Width = width;
        }

        public Func<VisualElement> Heading { get; }
        public StyleLength Width { get; }
        public bool Stretch { get; set; } = true;
        // A metal rule between this column and the one before it.
        public bool Divider { get; set; } = true;
        // One skin, in the header and the body, under this column and the
        // one before it.
        public bool JoinsSkin { get; set; }
        public Align Alignment { get; set; } = Align.Stretch;
        // The cells' left and right inset; a column of marks narrower than
        // twice it centres them in its whole width instead.
        public bool Inset { get; set; } = true;
    }

    public sealed class C3TableColumn<T> : C3TableColumn
    {
        public C3TableColumn(string title, StyleLength width, Func<T, string> text)
            : this(() => new C3LocalizedLabel(title), width, row => new C3LocalizedLabel(text(row))) { }

        public C3TableColumn(Func<VisualElement> heading, StyleLength width, Func<T, VisualElement> cell)
            : base(heading, width)
        {
            Cell = cell;
        }

        public Func<T, VisualElement> Cell { get; }
    }

    // The framed table: a header row, a body whose column skins reach its
    // bottom, metal rules where the columns ask for them, and the scrollbar
    // flush right behind its rule. No outer border: its container frames it.
    [UxmlElement]
    public partial class C3Table : VisualElement
    {
        // The header row and the rule under it (C3Table.uss).
        private const float HeadingHeight = 34;
        private const float DividerWidth = 4;
        private readonly VisualElement headerSkins;
        private readonly VisualElement headerColumns;
        private readonly VisualElement headerDividers;
        private readonly VisualElement bodySkins;
        private readonly VisualElement bodyDividers;
        private readonly List<C3TableColumn> columns = new();
        private readonly List<VisualElement> slots = new();
        private readonly List<VisualElement[]> rowCells = new();
        private float rowHeight = C3Size.Row;

        public C3ScrollView Scroll { get; }
        // Every row and heading, in order; a host may add its own.
        public C3SelectableList Rows { get; }
        public int selectedIndex => Rows.selectedIndex;
        public event Action<int>? SelectionChanged;
        public event Action<int>? Activated;

        [UxmlAttribute("show-header")]
        public bool ShowHeader
        {
            get => !ClassListContains("c3-table-without-header");
            set => EnableInClassList("c3-table-without-header", !value);
        }

        // Rows sized by their art, such as a 40px icon.
        public float RowHeight
        {
            get => rowHeight;
            set
            {
                rowHeight = value;
                ApplyRowHeight();
            }
        }

        /// <summary>
        /// Rows that hold controls (combos, flags) are a control plus a tight
        /// gap, like the original's lobby; text rows are one row.
        /// </summary>
        [UxmlAttribute("control-rows")]
        public bool ControlRows
        {
            get => rowHeight != C3Size.Row;
            set
            {
                rowHeight = value ? C3Size.Row + (float)C3Space.Tight : C3Size.Row;
                ApplyRowHeight();
            }
        }

        // One row at its own height, as a group's heading among items.
        public void SetRowHeight(int row, float height)
        {
            if (rowCells[row].Length > 0) rowCells[row][0].parent.style.height = height;
        }

        private void ApplyRowHeight()
        {
            foreach (VisualElement[] cells in rowCells)
                if (cells.Length > 0) cells[0].parent.style.height = rowHeight;
        }

        [UxmlAttribute]
        public bool Selectable
        {
            get => Rows.Selectable;
            set => Rows.Selectable = value;
        }

        public C3Table()
        {
            AddToClassList("c3-table");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Table")
                ?? throw new InvalidOperationException("C3Table.uss is missing."));
            (Resources.Load<VisualTreeAsset>("C3Table")
                ?? throw new InvalidOperationException("C3Table.uxml is missing.")).CloneTree(this);
            headerSkins = this.Q("header-skins");
            headerColumns = this.Q("header-columns");
            headerDividers = this.Q("header-dividers");
            Scroll = this.Q<C3ScrollView>("scroll");
            Scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            Rows = new C3SelectableList { name = "rows" };
            Rows.AddToClassList("c3-table-rows");
            Rows.style.paddingTop = Rows.style.paddingBottom = (float)C3Space.Tight;
            Rows.SelectionChanged += index => SelectionChanged?.Invoke(index);
            Rows.Activated += index => Activated?.Invoke(index);
            Scroll.Add(Rows);
            // UI Toolkit paints in hierarchy order: the scroll view's backdrop
            // stays behind the scrollbar column while the column skins scroll
            // inside the content, then the column rules, then the rows, so a
            // selected row is one band over the rules.
            Scroll.Skin = false;
            Scroll.Backdrop = true;
            bodySkins = Paint("column-skins");
            Scroll.contentContainer.Insert(0, bodySkins);
            bodyDividers = Paint("column-dividers");
            Scroll.contentViewport.hierarchy.Insert(0, bodyDividers);
            RegisterCallback<GeometryChangedEvent>(_ => AlignColumns());
            Scroll.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => AlignColumns());
            headerColumns.RegisterCallback<GeometryChangedEvent>(_ => AlignColumns());
        }

        private static VisualElement Paint(string name)
        {
            var layer = new VisualElement { name = name, pickingMode = PickingMode.Ignore };
            layer.AddToClassList("c3-table-paint");
            return layer;
        }

        // The rows go with the columns they were built for.
        public void SetColumns(params C3TableColumn[] definitions)
        {
            columns.Clear();
            columns.AddRange(definitions);
            slots.Clear();
            headerColumns.Clear();
            headerSkins.Clear();
            headerDividers.Clear();
            bodySkins.Clear();
            bodyDividers.Clear();
            ClearRows();
            for (int i = 0; i < columns.Count; i++)
            {
                C3TableColumn column = columns[i];
                if (i > 0 && column.Divider)
                {
                    headerColumns.Add(Spacer());
                    foreach (VisualElement layer in new[] { headerDividers, bodyDividers })
                    {
                        var rule = new C3Rule { Orientation = C3RuleOrientation.Vertical, pickingMode = PickingMode.Ignore };
                        rule.AddToClassList("c3-table-divider");
                        layer.Add(rule);
                    }
                }
                var slot = new VisualElement { name = "column-header-" + i };
                slot.AddToClassList("c3-table-header-slot");
                Size(slot, column);
                // New columns in a header of the same width move no other geometry.
                slot.RegisterCallback<GeometryChangedEvent>(_ => AlignColumns());
                slot.Add(column.Heading());
                headerColumns.Add(slot);
                slots.Add(slot);
                if (i > 0 && column.JoinsSkin) continue;

                var headerSkin = new VisualElement { name = "header-skin-" + i, pickingMode = PickingMode.Ignore };
                headerSkin.AddToClassList("c3-table-header-skin");
                C3SkinHeader.AddLeather(headerSkin);
                var cap = new C3Image { Source = "hud-material://skin.header.r", BackgroundSize = C3BackgroundSize.Native, pickingMode = PickingMode.Ignore };
                cap.AddToClassList("c3-table-header-cap");
                headerSkin.Add(cap);
                headerSkins.Add(headerSkin);
                var skin = new C3MaterialFrame { name = "column-skin-" + i, Material = "skin", pickingMode = PickingMode.Ignore };
                skin.AddToClassList("c3-table-skin");
                bodySkins.Add(skin);
            }
            AlignColumns();
        }

        public void SetRows<T>(IEnumerable<T> items, params C3TableColumn<T>[] definitions)
        {
            SetColumns(definitions);
            foreach (T item in items)
            {
                var cells = new VisualElement[definitions.Length];
                for (int i = 0; i < definitions.Length; i++) cells[i] = definitions[i].Cell(item);
                VisualElement row = Row(cells);
                row.style.height = rowHeight;
                Rows.AddRow(row);
                rowCells.Add(row.Query(className: "c3-table-cell").ToList().ToArray());
            }
            Scroll.scrollOffset = Vector2.zero;
            SelectionChanged?.Invoke(-1);
        }

        public void ClearRows()
        {
            Rows.Reset();
            rowCells.Clear();
        }

        // One row's cells in the columns' widths, for Rows.AddRow.
        public VisualElement Row(params VisualElement[] contents)
        {
            if (contents.Length != columns.Count)
                throw new ArgumentException($"{contents.Length} cells for {columns.Count} columns.", nameof(contents));
            var row = new VisualElement();
            row.AddToClassList("c3-table-cells");
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0 && columns[i].Divider) row.Add(Spacer());
                var cell = new VisualElement();
                cell.AddToClassList("c3-table-cell");
                Size(cell, columns[i]);
                cell.style.alignItems = columns[i].Alignment;
                if (!columns[i].Inset)
                {
                    cell.style.paddingLeft = 0;
                    cell.style.paddingRight = 0;
                }
                cell.Add(contents[i]);
                row.Add(cell);
            }
            return row;
        }

        // A table sized to its rows: the header, the body's padding and rows.
        public float HeightFor(int rows) => (ShowHeader ? HeadingHeight : 0) + 2 * (float)C3Space.Tight + rows * rowHeight;

        public void SetCell(int row, int column, VisualElement content)
        {
            VisualElement cell = rowCells[row][column];
            cell.Clear();
            cell.Add(content);
        }

        public void SetRowVisible(int row, bool visible) =>
            Rows.ElementAt(row).style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;

        public void Select(int index) => Rows.Select(index);

        private static VisualElement Spacer()
        {
            var spacer = new VisualElement { pickingMode = PickingMode.Ignore };
            spacer.AddToClassList("c3-table-spacer");
            return spacer;
        }

        private static void Size(VisualElement element, C3TableColumn column)
        {
            // An auto width would follow each cell's own content and split
            // the header from the rows: it takes a share of the rest instead.
            bool auto = column.Width.keyword == StyleKeyword.Auto;
            element.style.width = auto ? StyleKeyword.Null : column.Width;
            element.style.flexBasis = auto ? 0 : column.Width;
            element.style.flexGrow = column.Stretch ? 1 : 0;
            element.style.flexShrink = column.Stretch ? 1 : 0;
        }

        // The header's columns lie over the body's, beside the scrollbar; the
        // last header skin runs on over the scrollbar to the table's edge,
        // the last body skin to the scrollbar.
        private void AlignColumns()
        {
            float viewport = Scroll.contentViewport.layout.width;
            float width = layout.width;
            if (!float.IsFinite(viewport) || viewport <= 0 || !float.IsFinite(width)) return;
            headerColumns.style.width = viewport;
            Scroll.contentContainer.style.width = viewport;
            int skin = 0, divider = 0;
            for (int i = 0; i < slots.Count; i++)
            {
                Rect slot = slots[i].layout;
                if (!float.IsFinite(slot.width)) return;
                if (i > 0 && columns[i].Divider)
                {
                    foreach (VisualElement layer in new[] { headerDividers, bodyDividers })
                        layer[divider].style.left = slot.x - DividerWidth;
                    divider++;
                }
                if (i > 0 && columns[i].JoinsSkin) continue;
                int last = i;
                while (last + 1 < slots.Count && columns[last + 1].JoinsSkin) last++;
                bool end = last == slots.Count - 1;
                headerSkins[skin].style.left = bodySkins[skin].style.left = slot.x;
                headerSkins[skin].style.width = (end ? width : slots[last].layout.xMax) - slot.x;
                bodySkins[skin].style.width = (end ? viewport : slots[last].layout.xMax) - slot.x;
                skin++;
            }
        }
    }
}
