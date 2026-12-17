// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Localization;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // The editor's Landscape templates window: whether a placement takes a
    // template's terrain too (C3WorldEditingClient.PatternTerrain) and a
    // search by name, metal under them, then the map generator's patterns on
    // the window's own skin (C3CheatsPanel), a group's heading over its
    // templates. A template is named for its group and its place in it. A
    // click picks one template, Ctrl+click adds or drops one, Shift+click
    // picks the run from the last one clicked, a heading picks its group's
    // shown templates (Ctrl adds them); a placement takes one of the picked
    // at random (C3WorldEditingClient.BeginPatterns).
    public sealed class C3PatternPaletteView : VisualElement
    {
        // Checked: a placement sets the template's heights, tiles and mask too.
        public C3Checkbox Terrain { get; } = new("Terrain") { name = "pattern-terrain" };
        public C3Input Search { get; } = new(string.Empty) { name = "pattern-search" };
        internal C3SelectableList List { get; } = new() { name = "patterns" };
        // Each of the list's children: its pattern (null for a heading), its
        // group's heading and its text.
        private readonly List<(string? Pattern, int Heading, string Text)> rows = new();
        private readonly SortedSet<int> picked = new();
        private int anchor = -1;

        public C3PatternPaletteView(C3UiText uiText, IReadOnlyList<(string Group, string[] Patterns)> groups)
        {
            name = "pattern-palette";
            C3UiText.ApplyKey(Terrain.labelElement, "ui.cheats.pattern_terrain", "Terrain (heights, tiles, mask)", uiText);
            Search.Q<TextField>().textEdition.placeholder = uiText.Key("ui.cheats.template_search", "Search templates…");
            Search.RegisterValueChangedCallback(_ => Filter());
            var top = new C3Flex { Gap = C3Space.Tight, Padding = new C3Insets(C3Space.Tight, C3Space.Inset) };
            top.Add(Terrain);
            top.Add(Search);
            // On its own skin: the list's scrolls under the rule.
            var topSkin = new C3Skin();
            topSkin.Add(top);
            Add(topSkin);
            Add(new C3Rule());
            foreach ((string group, string[] patterns) in groups)
            {
                string title = GroupName(uiText, group);
                int heading = rows.Count;
                var label = new Label(title);
                label.AddToClassList("c3-custom-game-rule-heading");
                label.AddToClassList("c3-section-title");
                List.AddHeading(label);
                rows.Add((null, heading, title));
                for (int index = 0; index < patterns.Length; index++)
                {
                    string text = title + " " + (index + 1);
                    var row = new Label(text) { name = "pattern-" + patterns[index] };
                    row.AddToClassList("c3-pattern-row");
                    List.AddRow(row);
                    rows.Add((patterns[index], heading, text));
                }
            }
            // After the list's own handling of the press, which this selection replaces.
            List.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || evt.target is not VisualElement target) return;
                while (target.parent != null && target.parent != List) target = target.parent;
                if (target.parent != List) return;
                Press(List.IndexOf(target), evt.ctrlKey || evt.commandKey, evt.shiftKey);
            });
        }

        // The patterns picked, at each change by a click.
        public event Action<IReadOnlyList<string>>? Chosen;
        public IReadOnlyList<string> Selection => picked.Select(index => rows[index].Pattern!).Distinct().ToList();

        // A generator group's name; the original names none.
        public static string GroupName(C3UiText text, string group) => text.Key($"ui.cheats.template_group.{group}", group);

        // A press on the list's child at this index.
        internal void Press(int index, bool toggle, bool range)
        {
            bool Shown(int row) => List[row].style.display != DisplayStyle.None;
            if (rows[index].Pattern == null)
            {
                if (!toggle) picked.Clear();
                for (int row = index + 1; row < rows.Count && rows[row].Heading == index; row++)
                    if (Shown(row)) picked.Add(row);
            }
            else if (range && anchor >= 0)
            {
                if (!toggle) picked.Clear();
                for (int row = Math.Min(anchor, index); row <= Math.Max(anchor, index); row++)
                    if (rows[row].Pattern != null && Shown(row)) picked.Add(row);
            }
            else if (toggle)
            {
                if (!picked.Remove(index)) picked.Add(index);
                anchor = index;
            }
            else
            {
                picked.Clear();
                picked.Add(index);
                anchor = index;
            }
            Paint();
            if (picked.Count != 0) Chosen?.Invoke(Selection);
        }

        // The rows of the pattern placed: kept while it is among the picked.
        public void SetSelected(string? pattern)
        {
            if (pattern == null) picked.Clear();
            else if (!picked.Any(index => rows[index].Pattern == pattern))
            {
                picked.Clear();
                int index = rows.FindIndex(row => row.Pattern == pattern);
                if (index >= 0) picked.Add(index);
            }
            Paint();
        }

        // The picked rows in the list's selected look.
        private void Paint()
        {
            List.Select(-1);
            for (int index = 0; index < rows.Count; index++)
                if (rows[index].Pattern != null)
                    List[index].Q("row-mark")?.EnableInClassList("c3-table-row-selected", picked.Contains(index));
        }

        // The rows whose name holds the search; a group without one hides.
        private void Filter()
        {
            string query = Search.value.Trim();
            var shown = new HashSet<int>();
            for (int index = 0; index < rows.Count; index++)
            {
                if (rows[index].Pattern == null) continue;
                bool match = query.Length == 0 || rows[index].Text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
                List[index].style.display = match ? DisplayStyle.Flex : DisplayStyle.None;
                if (match) shown.Add(rows[index].Heading);
            }
            for (int index = 0; index < rows.Count; index++)
                if (rows[index].Pattern == null) List[index].style.display = shown.Contains(index) ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
