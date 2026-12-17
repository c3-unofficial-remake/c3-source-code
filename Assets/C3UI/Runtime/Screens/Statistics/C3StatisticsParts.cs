// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3UI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    internal sealed class C3StatisticsPanel
    {
        public C3StatisticsPanel(string title)
        {
            var bar = new C3SkinHeader { Title = title };
            bar.TitleLabel.style.flexGrow = 1;
            Meta = C3StatisticsParts.Field(string.Empty, "c3-statistics-secondary");
            Meta.style.marginRight = (float)C3Space.Gap;
            bar.Add(Meta);
            Root.Add(bar);
            Root.Add(new C3Rule());
            Scroll.style.flexGrow = 1;
            Scroll.style.minHeight = 0;
            Scroll.Add(Body);
            Root.Add(Scroll);
        }

        public C3Metal Root { get; } = new();
        public Label Meta { get; }
        public C3Flex Body { get; } = new();
        public C3ScrollView Scroll { get; } = new()
        {
            Skin = true,
            ShowMetalDivider = true,
            horizontalScrollerVisibility = ScrollerVisibility.Hidden,
            verticalScrollerVisibility = ScrollerVisibility.Auto
        };
    }

    internal static class C3StatisticsParts
    {
        public static C3Button Link(string text, Color? color = null)
        {
            var button = new C3Button { Size = C3ButtonSize.Plain };
            var caption = button.Q<Label>("caption");
            C3UI.Localization.C3UiText.Literal(caption, text);
            if (color is { } tint)
            {
                var swatch = new VisualElement { pickingMode = PickingMode.Ignore };
                swatch.AddToClassList("c3-statistics-legend-swatch");
                swatch.style.backgroundColor = tint;
                button.Insert(button.IndexOf(caption), swatch);
            }
            button.AddToClassList("c3-statistics-link");
            return button;
        }

        // width 0 takes the rest of the row.
        public static Label Text(string text, float width, params string[] classes)
        {
            var label = new Label(text) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-statistics-text");
            foreach (string name in classes) label.AddToClassList(name);
            if (width > 0) label.style.width = width;
            else
            {
                label.style.flexGrow = 1;
                label.style.flexShrink = 1;
                label.style.minWidth = 0;
            }
            return label;
        }

        // A label in a column: its own height, never stretched.
        public static Label Field(string text, params string[] classes)
        {
            Label label = Text(text, 0, classes);
            label.AddToClassList("c3-statistics-field");
            label.style.flexGrow = 0;
            label.style.flexShrink = 0;
            return label;
        }

        public static C3Image Flag(C3StatisticsPlayer player)
        {
            var flag = new C3Image
            {
                Source = "hud-material://customgame.flag.2",
                Tint = player.FlagColor,
                pickingMode = PickingMode.Ignore
            };
            flag.AddToClassList("c3-statistics-flag");
            return flag;
        }

        public static C3Flex Row(params string[] classes)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            foreach (string name in classes) row.AddToClassList(name);
            return row;
        }
    }
}
