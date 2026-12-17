// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Runtime;
using C3UI.Controls;
using C3UI.Controls.UnitControl;
using C3UI.Localization;
using C3World;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The editor's Terrain window: the brush's mode, radius and strength.
    // Rows are the Environment window's. Paint adds the heights and slopes
    // it lands on and the season's tiles by family (the name without its
    // digits), laid out as the scenery palette: a click picks a tile,
    // Ctrl, Command or Shift+click adds or drops one, a family's heading picks it whole.
    // A slider at its end leaves that side open.
    public sealed class C3TerrainPage : VisualElement
    {
        private static readonly IReadOnlyDictionary<string, (string? Key, string Text)> Modes =
            new Dictionary<string, (string? Key, string Text)>
        {
            [nameof(C3TerrainBrushMode.Raise)] = ("ui.cheats.terrain_raise", "Raise"),
            [nameof(C3TerrainBrushMode.Lower)] = ("ui.cheats.terrain_lower", "Lower"),
            [nameof(C3TerrainBrushMode.Flatten)] = ("ui.cheats.terrain_flatten", "Flatten"),
            [nameof(C3TerrainBrushMode.Smooth)] = ("ui.cheats.terrain_smooth", "Smooth"),
            [nameof(C3TerrainBrushMode.Paint)] = ("ui.cheats.terrain_paint", "Paint"),
            [nameof(C3TerrainBrushMode.Block)] = ("ui.cheats.terrain_block", "Block"),
            [nameof(C3TerrainBrushMode.Unblock)] = ("ui.cheats.terrain_unblock", "Unblock"),
            [nameof(C3TerrainBrushMode.Reset)] = ("ui.cheats.terrain_reset", "Reset passability"),
            [nameof(C3TerrainBrushMode.Water)] = ("ui.cheats.terrain_water", "Water"),
            [nameof(C3TerrainBrushMode.Dry)] = ("ui.cheats.terrain_dry", "Dry land"),
            [nameof(C3TerrainBrushMode.Season)] = ("ui.cheats.terrain_season", "Season")
        };
        // The seasons the Season brush paints.
        private static readonly IReadOnlyDictionary<string, (string? Key, string Text)> Seasons =
            new Dictionary<string, (string? Key, string Text)>
        {
            [nameof(C3CellSeason.Summer)] = ("ui.map.season_summer", "Summer"),
            [nameof(C3CellSeason.Autumn)] = ("ui.map.season_autumn", "Autumn"),
            [nameof(C3CellSeason.Winter)] = ("ui.map.season_winter", "Winter"),
            [nameof(C3CellSeason.Spring)] = ("ui.map.season_spring", "Spring"),
            [nameof(C3CellSeason.Desert)] = ("ui.map.season_desert", "Desert")
        };
        private const float Lowest = -10f, Highest = 60f, Steepest = 90f;

        public static string ModeName(Localization.C3UiText uiText, C3TerrainBrushMode mode) =>
            Modes[mode.ToString()] is var (key, text) ? uiText.Key(key!, text) : mode.ToString();

        private readonly Label radius = C3EnvironmentPage.Reading("terrain-radius-value");
        private readonly Label strength = C3EnvironmentPage.Reading("terrain-strength-value");
        private readonly VisualElement strengthRow, water, seasonRow;
        private readonly Label depth = C3EnvironmentPage.Reading("terrain-depth-value");
        private readonly C3Flex paint = new() { name = "terrain-paint", Gap = C3Space.Tight };
        private readonly List<(C3CommandSlot Cell, int Index)> tiles = new();
        private uint4 picked;
        private readonly C3Tooltip tooltip = new();
        private readonly C3Slider[] filters = new C3Slider[4];
        private readonly Label[] filterReadings = new Label[4];
        private readonly C3UiText text;

        internal C3TerrainPage(C3UiText uiText, C3TerrainBrushMode mode, float brushRadius, float brushStrength,
            IReadOnlyList<(int Index, string Name)>? materials = null, Func<int, Texture?>? preview = null, uint4 material = default,
            float2? heights = null, float2? slopes = null, float waterDepth = 1f, bool depthAbsolute = false,
            bool paintsShore = true, C3CellSeason season = C3CellSeason.Winter)
        {
            this.text = uiText;
            name = "cheats-terrain";
            var column = new C3Flex { name = "terrain-column", Gap = C3Space.Tight, Grow = 1 };
            Add(column);
            Mode = new C3Select(string.Empty, new List<string>(Modes.Keys)) { name = "terrain-mode", ChoiceLabels = Modes };
            Mode.SetValueWithoutNotify(mode.ToString());
            Mode.RegisterValueChangedCallback(evt =>
            {
                ShowPaint();
                ModeChanged?.Invoke(Enum.Parse<C3TerrainBrushMode>(evt.newValue));
            });
            column.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_mode", "Brush"), Mode));
            Radius = new C3Slider(string.Empty, 1f, C3TerrainBrush.MaximumRadius) { name = "terrain-radius" };
            Radius.SetValueWithoutNotify(brushRadius);
            Radius.RegisterValueChangedCallback(evt =>
            {
                ShowReadings();
                RadiusChanged?.Invoke(evt.newValue);
            });
            column.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_radius", "Radius"), Radius, radius));
            Strength = new C3Slider(string.Empty, 0.05f, 1f) { name = "terrain-strength" };
            Strength.SetValueWithoutNotify(brushStrength);
            Strength.RegisterValueChangedCallback(evt =>
            {
                ShowReadings();
                StrengthChanged?.Invoke(evt.newValue);
            });
            strengthRow = C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_strength", "Strength"), Strength, strength);
            column.Add(strengthRow);
            water = new C3Flex { name = "terrain-water", Gap = C3Space.Tight };
            column.Add(water);
            Depth = new C3Slider(string.Empty, 0.25f, 8f) { name = "terrain-depth" };
            Depth.SetValueWithoutNotify(waterDepth);
            Depth.RegisterValueChangedCallback(evt =>
            {
                ShowReadings();
                WaterChanged?.Invoke(Depth.value, Absolute.value, Shore.value);
            });
            water.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_depth", "Depth"), Depth, depth));
            Absolute = C3EnvironmentPage.Toggle("terrain-depth-absolute");
            C3EnvironmentPage.ShowToggle(Absolute, depthAbsolute);
            Absolute.RegisterValueChangedCallback(_ => WaterChanged?.Invoke(Depth.value, Absolute.value, Shore.value));
            water.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_depth_absolute", "Under the waterline"), Absolute));
            Shore = C3EnvironmentPage.Toggle("terrain-shore");
            C3EnvironmentPage.ShowToggle(Shore, paintsShore);
            Shore.RegisterValueChangedCallback(_ => WaterChanged?.Invoke(Depth.value, Absolute.value, Shore.value));
            water.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_shore", "Paint shore"), Shore));
            Season = new C3Select(string.Empty, new List<string>(Seasons.Keys)) { name = "terrain-season", ChoiceLabels = Seasons };
            Season.SetValueWithoutNotify(season.ToString());
            Season.RegisterValueChangedCallback(evt => SeasonChanged?.Invoke(Enum.Parse<C3CellSeason>(evt.newValue)));
            seasonRow = C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_season_paint", "Paints"), Season);
            column.Add(seasonRow);
            column.Add(paint);
            (string Key, string Text, float Low, float High, float Value)[] rows =
            {
                ("ui.cheats.terrain_height_min", "Lowest", Lowest, Highest, heights?.x ?? Lowest),
                ("ui.cheats.terrain_height_max", "Highest", Lowest, Highest, heights?.y ?? Highest),
                ("ui.cheats.terrain_slope_min", "Least slope", 0f, Steepest, slopes?.x ?? 0f),
                ("ui.cheats.terrain_slope_max", "Most slope", 0f, Steepest, slopes?.y ?? Steepest)
            };
            for (int index = 0; index < rows.Length; index++)
            {
                (string key, string text, float low, float high, float value) = rows[index];
                filters[index] = new C3Slider(string.Empty, low, high) { name = "terrain-filter-" + index };
                filters[index].SetValueWithoutNotify(math.clamp(value, low, high));
                filterReadings[index] = C3EnvironmentPage.Reading("terrain-filter-value-" + index);
                filters[index].RegisterValueChangedCallback(_ =>
                {
                    ShowReadings();
                    FiltersChanged?.Invoke(Heights, Slopes);
                });
                paint.Add(C3EnvironmentPage.Row(new C3LocalizedLabel(key, text), filters[index], filterReadings[index]));
            }
            picked = material;
            // Outside the rows' flex, whose gaps would set the rules' margins.
            var families = new VisualElement { name = "terrain-tiles" };
            paint.Add(families);
            foreach (var family in (materials ?? Array.Empty<(int, string)>())
                         .GroupBy(tile => new string(tile.Name.TakeWhile(letter => !char.IsDigit(letter)).ToArray())))
            {
                // A family's heading, or its id capitalized where no text names it.
                // The key is built, so the static key check, which wants text for
                // every literal key, skips it: a family without text has the fallback.
                string fallback = family.Key.Length == 0 ? family.Key
                    : char.ToUpperInvariant(family.Key[0]) + family.Key[1..].Replace('_', ' ');
                var title = new Label(this.text.Key($"ui.cheats.tiles_{family.Key}", fallback)) { name = "terrain-family-" + family.Key };
                title.AddToClassList("c3-custom-game-rule-heading");
                title.AddToClassList("c3-section-title");
                if (tiles.Count != 0) title.AddToClassList("c3-custom-game-rule-group");
                title.AddManipulator(new Clickable(() => Choose(family.Aggregate(default(uint4), (set, tile) => set | Pick(tile.Index)))));
                families.Add(title);
                families.Add(new C3Rule());
                var group = new VisualElement();
                group.AddToClassList("c3-palette-group");
                foreach ((int index, string tileName) in family)
                {
                    var cell = new C3CommandSlot { name = "terrain-tile-" + index, focusable = false };
                    if (preview != null) cell.Preview = preview(index);
                    tooltip.Bind(cell, () => new C3TooltipContent(new C3TooltipName(tileName, string.Empty)));
                    // Ctrl, Command or Shift+click adds or drops a tile, keeping at least
                    // one. Not the slot's clicked: a Button's click ignores a press with
                    // any modifier held. The keyboard too, for a key the event missed.
                    cell.PrimaryClicked += (modifiers, _) => Choose(!Adding(modifiers) ? Pick(index)
                        : (picked ^ Pick(index)).Equals(default(uint4)) ? picked : picked ^ Pick(index));
                    tiles.Add((cell, index));
                    group.Add(cell);
                }
                families.Add(group);
            }
            ShowPicked();
            ShowReadings();
            ShowPaint();
        }

        // The picked tiles, a bit per palette index (C3TerrainBrush.Painted).
        public event Action<uint4>? MaterialsChanged;

        public static uint4 Pick(int index)
        {
            uint4 bits = default;
            bits[index / 32] = 1u << index % 32;
            return bits;
        }

        private bool Adding(EventModifiers modifiers) =>
            (modifiers & (EventModifiers.Control | EventModifiers.Command | EventModifiers.Shift)) != 0 ||
            Keyboard.current is { } keyboard && (C3ControlKey.CellControlPressed(keyboard,
                C3ControlsRoot.ProcessOf(this)?.Hotkeys.MacOS ?? C3ControlKey.MacOS) || keyboard.shiftKey.isPressed);

        private void Choose(uint4 materials)
        {
            picked = materials;
            ShowPicked();
            MaterialsChanged?.Invoke(materials);
        }

        private void ShowPicked()
        {
            foreach ((C3CommandSlot cell, int index) in tiles) cell.Selected = !(picked & Pick(index)).Equals(default(uint4));
        }
        // The heights and slopes Paint lands on, open where a slider is at its end.
        public event Action<float2, float2>? FiltersChanged;
        public float2 Heights => new(filters[0].value <= Lowest ? float.NegativeInfinity : filters[0].value,
            filters[1].value >= Highest ? float.PositiveInfinity : filters[1].value);
        public float2 Slopes => new(filters[2].value, filters[3].value);

        // Only the rows the mode uses: passability has no strength.
        private void ShowPaint()
        {
            var mode = Enum.Parse<C3TerrainBrushMode>(Mode.value);
            paint.style.display = mode == C3TerrainBrushMode.Paint ? DisplayStyle.Flex : DisplayStyle.None;
            strengthRow.style.display = mode >= C3TerrainBrushMode.Block ? DisplayStyle.None : DisplayStyle.Flex;
            water.style.display = mode is C3TerrainBrushMode.Water or C3TerrainBrushMode.Dry ? DisplayStyle.Flex : DisplayStyle.None;
            seasonRow.style.display = mode == C3TerrainBrushMode.Season ? DisplayStyle.Flex : DisplayStyle.None;
        }

        public C3Select Mode { get; }
        public C3Select Season { get; }
        public event Action<C3CellSeason>? SeasonChanged;
        public C3Slider Radius { get; }
        public C3Slider Strength { get; }
        public C3Slider Depth { get; }
        public C3Checkbox Absolute { get; }
        public C3Checkbox Shore { get; }
        // Water's depth, whether it is under the waterline rather than the ground, and Paint shore.
        public event Action<float, bool, bool>? WaterChanged;
        public event Action<C3TerrainBrushMode>? ModeChanged;
        public event Action<float>? RadiusChanged;
        public event Action<float>? StrengthChanged;

        private void ShowReadings()
        {
            radius.text = Mathf.RoundToInt(Radius.value).ToString(CultureInfo.InvariantCulture);
            strength.text = Mathf.RoundToInt(Strength.value * 100f).ToString(CultureInfo.InvariantCulture) + "%";
            if (Depth != null) depth.text = Depth.value.ToString("0.0", CultureInfo.InvariantCulture);
            for (int index = 0; index < filters.Length; index++)
                if (filters[index] != null)
                    filterReadings[index].text = index < 2 && float.IsInfinity(index == 0 ? Heights.x : Heights.y)
                        ? text.Key("ui.cheats.terrain_any", "any")
                        : Mathf.RoundToInt(filters[index].value).ToString(CultureInfo.InvariantCulture) + (index < 2 ? "" : "°");
        }
    }
}
