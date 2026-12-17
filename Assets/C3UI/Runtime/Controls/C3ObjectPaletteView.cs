// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3UI.Assets;
using C3UI.Controls.UnitControl;
using C3UI.Localization;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    public sealed class C3ObjectPaletteView : VisualElement
    {
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly C3EditorPaletteCategory[] Groups =
            (C3EditorPaletteCategory[])Enum.GetValues(typeof(C3EditorPaletteCategory));

        private readonly C3EditorPaletteEntry[] entries;
        private readonly C3UiAssetCatalog icons;
        private readonly C3UnitControlLocalization text;
        private readonly C3UiText uiText;
        private readonly IReadOnlyDictionary<C3NationUnitId, C3World.C3ResourceKind> mines;
        private readonly (C3NationUnitId Id, string Icon)? balloon;
        private readonly VisualElement grid = new() { name = "palette-grid" };
        private readonly C3Tooltip tooltip = new();
        private readonly List<IDisposable> tooltipBindings = new();
        private readonly Dictionary<C3NationUnitId, C3CommandSlot> cells = new();
        private C3NationUnitId? selected;
        public C3NationUnitId? Selected => selected;
        private UnityEngine.Color teamColor = UnityEngine.Color.clear;

        // mines names the resource of each mine variant: the original calls
        // them all Mine and shows the same icon.
        internal C3ObjectPaletteView(C3UiText uiText, IEnumerable<C3EditorPaletteEntry> entries,
            C3UiAssetCatalog icons, C3UnitControlLocalization text,
            IReadOnlyDictionary<C3NationUnitId, C3World.C3ResourceKind> mines, (C3NationUnitId, string)? balloon)
        {
            this.uiText = uiText;
            this.mines = mines;
            this.balloon = balloon;
            name = "object-palette";
            this.entries = entries.ToArray();
            this.icons = icons;
            this.text = text;
            Nations = this.entries.Select(item => item.Unit.Id.NationSid.ToString()).Distinct().OrderBy(uiText.Country).ToArray();
            Nation = new C3Select
            {
                name = "cheats-nation",
                TranslateChoices = false,
                choices = Nations.Select(uiText.Country).ToList()
            };
            Nation.RegisterValueChangedCallback(_ =>
            {
                if (Nation.index >= 0) ShowNation(Nations[Nation.index]);
            });
            Add(Nation);
            Add(grid);
            if (Nations.Count > 0)
            {
                Nation.index = 0;
                ShowNation(Nations[0]);
            }
        }

        public IReadOnlyList<string> Nations { get; }
        internal VisualElement Grid => grid;
        public C3Select Nation { get; }
        public event Action<C3NationUnitId>? Chosen;

        // The tiles' border, the placing side's colour as in the original's palette.
        public UnityEngine.Color TeamColor
        {
            get => teamColor;
            set
            {
                teamColor = value;
                foreach (C3CommandSlot cell in cells.Values) Border(cell);
            }
        }

        private void Border(C3CommandSlot cell)
        {
            cell.style.borderTopColor = teamColor;
            cell.style.borderRightColor = teamColor;
            cell.style.borderBottomColor = teamColor;
            cell.style.borderLeftColor = teamColor;
        }

        public void ShowNation(string nation)
        {
            ClearCells();
            grid.Clear();
            C3EditorPaletteEntry[] nationEntries = entries
                .Where(item => item.Unit.Id.NationSid.ToString() == nation)
                .ToArray();
            foreach (C3EditorPaletteCategory heading in Groups)
                AddGroup(heading, nationEntries.Where(item => item.Category == heading).Select(item => item.Unit));
        }

        public void SetSelected(C3NationUnitId? value)
        {
            selected = value;
            foreach ((C3NationUnitId id, C3CommandSlot cell) in cells)
                cell.Selected = value.HasValue && id.Equals(value.Value);
        }

        private void AddGroup(C3EditorPaletteCategory heading, IEnumerable<C3NationUnit> definitions)
        {
            var group = new VisualElement();
            group.AddToClassList("c3-palette-group");
            foreach (C3NationUnit definition in definitions)
            {
                var id = definition.Id;
                string objectSid = id.ObjectSid.ToString();
                AddCell(group, id, icons.ResolveObjectIcon(objectSid, definition.Definition.Building),
                    () => new C3TooltipContent(new C3TooltipName(text.UnitName(objectSid),
                    mines.TryGetValue(id, out var resource) ? " (" + UnitControlTooltips.ResourceLabel(uiText, resource) + ")" : ""),
                    description: text.TooltipDescription(objectSid)));
            }
            if (heading == C3EditorPaletteCategory.Misc && balloon is { } placed)
                AddCell(group, placed.Id, placed.Icon, () => C3TooltipContent.Text(uiText.Key("ui.cheats.palette_balloon", "Hot-air balloon")));
            if (group.childCount == 0) return;
            // The Custom Game rules' heading over its rule line.
            string caption = heading switch
            {
                C3EditorPaletteCategory.Infantry => C3StatisticsArmyPage.GroupName(uiText, C3UnitGroup.Infantry),
                C3EditorPaletteCategory.Cavalry => C3StatisticsArmyPage.GroupName(uiText, C3UnitGroup.Cavalry),
                C3EditorPaletteCategory.Artillery => C3StatisticsArmyPage.GroupName(uiText, C3UnitGroup.Artillery),
                C3EditorPaletteCategory.Ships => C3StatisticsArmyPage.GroupName(uiText, C3UnitGroup.Fleet),
                C3EditorPaletteCategory.Buildings => C3StatisticsArmyPage.GroupName(uiText, C3UnitGroup.Buildings),
                C3EditorPaletteCategory.Diplomacy => uiText.Key("ui.cheats.palette_diplomacy", "Diplomacy"),
                C3EditorPaletteCategory.Misc => uiText.Key("ui.cheats.palette_misc", "Miscellaneous"),
                _ => throw new ArgumentOutOfRangeException(nameof(heading))
            };
            var title = new Label(caption) { pickingMode = PickingMode.Ignore };
            title.AddToClassList("c3-custom-game-rule-heading");
            title.AddToClassList("c3-section-title");
            if (grid.childCount > 0) title.AddToClassList("c3-custom-game-rule-group");
            grid.Add(title);
            grid.Add(new C3Rule());
            grid.Add(group);
        }

        private void AddCell(VisualElement group, C3NationUnitId id, string icon, Func<C3TooltipContent> tip)
        {
            var cell = new C3CommandSlot
            {
                name = "palette-" + id.NationSid + "-" + id.ObjectSid,
                focusable = false,
                Source = icon,
                Selected = selected.HasValue && id.Equals(selected.Value)
            };
            Border(cell);
            tooltipBindings.Add(tooltip.Bind(cell, () => tip()));
            cell.clicked += () => Chosen?.Invoke(id);
            cells[id] = cell;
            group.Add(cell);
        }

        private void ClearCells()
        {
            tooltip.Hide();
            foreach (IDisposable binding in tooltipBindings) binding.Dispose();
            tooltipBindings.Clear();
            cells.Clear();
        }
    }
}
