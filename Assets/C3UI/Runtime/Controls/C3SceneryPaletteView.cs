// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using C3UI.Controls.UnitControl;
using C3UI.Localization;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // The editor's scenery palette: an object a tile (with its variants),
    // under its group's heading, as the unit palette lays them out. A tile
    // shows the object's picture once preview has rendered it. Above them,
    // the brush (C3WorldEditingClient.Scattering) in the Terrain window's rows.
    public sealed class C3SceneryPaletteView : VisualElement
    {
        private const long PreviewPollMs = 250;
        private static readonly IReadOnlyDictionary<string, (string? Key, string Text)> Modes =
            new Dictionary<string, (string? Key, string Text)>
        {
            [nameof(C3SceneryBrushMode.Place)] = ("ui.cheats.scenery_place", "Place"),
            [nameof(C3SceneryBrushMode.Scatter)] = ("ui.cheats.scenery_scatter", "Scatter"),
            [nameof(C3SceneryBrushMode.Fill)] = ("ui.cheats.scenery_fill", "Fill"),
            [nameof(C3SceneryBrushMode.Erase)] = ("ui.cheats.scenery_erase", "Erase")
        };

        private readonly Func<string, Texture?> preview;
        private readonly List<(C3CommandSlot Cell, string[] Variants)> cells = new();
        private readonly C3Tooltip tooltip = new();
        internal VisualElement Grid { get; } = new() { name = "palette-grid" };
        public C3Checkbox Random { get; } = new("Random") { name = "scenery-random" };
        public C3Select Mode { get; } = new(string.Empty, new List<string>(Modes.Keys)) { name = "scenery-mode", ChoiceLabels = Modes };
        public C3Slider Radius { get; } = new(string.Empty, 1f, C3TerrainBrush.MaximumRadius) { name = "scenery-radius" };
        public C3Slider Density { get; } = new(string.Empty, 0.05f, 1f) { name = "scenery-density" };
        public C3Flex Brush { get; } = new() { Gap = C3Space.Tight, Grow = 1 };
        private readonly Label radius = C3EnvironmentPage.Reading("scenery-radius-value");
        private readonly Label density = C3EnvironmentPage.Reading("scenery-density-value");

        public C3SceneryPaletteView(IReadOnlyList<(string Heading, IReadOnlyList<(string Name, string[] Variants)> Objects)> groups,
            Func<string, Texture?> preview)
        {
            this.preview = preview;
            name = "object-palette";
            C3UiText.ApplyKey(Random.labelElement, "ui.cheats.scenery_random", "Random");
            Brush.Add(Random);
            Brush.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_mode", "Brush"), Mode));
            Brush.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.terrain_radius", "Radius"), Radius, radius));
            Brush.Add(C3EnvironmentPage.Row(new C3LocalizedLabel("ui.cheats.scenery_density", "Density"), Density, density));
            Radius.RegisterValueChangedCallback(_ => ShowReadings());
            Density.RegisterValueChangedCallback(_ => ShowReadings());
            Add(Brush);
            var grid = Grid;
            Add(grid);
            foreach ((string heading, IReadOnlyList<(string Name, string[] Variants)> objects) in groups)
            {
                if (objects.Count == 0) continue;
                // The Custom Game rules' heading over its rule line.
                var title = new Label(heading) { pickingMode = PickingMode.Ignore };
                title.AddToClassList("c3-custom-game-rule-heading");
                title.AddToClassList("c3-section-title");
                if (grid.childCount > 0) title.AddToClassList("c3-custom-game-rule-group");
                grid.Add(title);
                grid.Add(new C3Rule());
                var group = new VisualElement();
                group.AddToClassList("c3-palette-group");
                foreach ((string objectName, string[] variants) in objects)
                {
                    var cell = new C3CommandSlot { name = "scenery-" + objectName, focusable = false };
                    tooltip.Bind(cell, () => new C3TooltipContent(new C3TooltipName(objectName, string.Empty)));
                    cell.clicked += () => Chosen?.Invoke(variants);
                    cells.Add((cell, variants));
                    group.Add(cell);
                }
                grid.Add(group);
            }
            // Pictures come as the models load.
            IVisualElementScheduledItem? polling = null;
            polling = schedule.Execute(() =>
            {
                if (ShowPreviews()) polling!.Pause();
            }).Every(PreviewPollMs);
        }

        // An object's variants, to place one at random.
        public event Action<string[]>? Chosen;
        public string[]? SelectedVariants { get; private set; }

        // The tile of the object the variant belongs to.
        public void SetSelected(string? variant)
        {
            SelectedVariants = null;
            foreach ((C3CommandSlot cell, string[] variants) in cells)
            {
                cell.Selected = variant != null && Array.IndexOf(variants, variant) >= 0;
                if (cell.Selected) SelectedVariants = variants;
            }
        }

        public void ShowReadings()
        {
            radius.text = Mathf.RoundToInt(Radius.value).ToString(CultureInfo.InvariantCulture);
            density.text = Mathf.RoundToInt(Density.value * 100f).ToString(CultureInfo.InvariantCulture) + "%";
        }

        // True once every tile has its picture.
        private bool ShowPreviews()
        {
            bool done = true;
            foreach ((C3CommandSlot cell, string[] variants) in cells)
            {
                if (cell.Preview != null) continue;
                cell.Preview = preview(variants[0]);
                done &= cell.Preview != null;
            }
            return done;
        }
    }
}
