// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    // The subject's resource flows and where each gathered resource went.
    // A picked table row stands out in the chart: its share in the subject's
    // bars, or every player's bars for it.
    internal sealed class C3StatisticsEconomyPage : C3StatisticsPage
    {
        private const float TitleWidth = 330;
        private readonly C3StatisticsPlayerList players;
        private readonly C3Table resources;
        private readonly C3Metal frame;
        private readonly C3Flex spending;

        // Spending as "Where it went" stacks it, in its order and colours.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (C3ResourceStatistic Category, string Key, string Fallback, Color Color)[] Segments =
        {
            (C3ResourceStatistic.Upgrades, "ui.statistics.segment.upgrades", "Upgrades", new Color(0.24f, 0.36f, 0.62f)),
            (C3ResourceStatistic.MineUpgrades, "ui.statistics.segment.mines", "Mines", new Color(0.47f, 0.47f, 0.22f)),
            (C3ResourceStatistic.Units, "ui.statistics.segment.units", "Units", new Color(0.66f, 0.22f, 0.16f)),
            (C3ResourceStatistic.Buildings, "ui.statistics.segment.buildings", "Buildings", new Color(0.45f, 0.33f, 0.20f)),
            (C3ResourceStatistic.Upkeep, "ui.statistics.segment.upkeep", "Upkeep", new Color(0.83f, 0.62f, 0.18f)),
            (C3ResourceStatistic.Sold, "ui.statistics.segment.sold", "Sold", new Color(0.28f, 0.55f, 0.26f))
        };

        public C3StatisticsEconomyPage(C3StatisticsScreen screen) : base(screen)
        {
            Root.Direction = C3FlexDirection.Column;
            Root.Gap = C3Space.Gap;
            players = new C3StatisticsPlayerList(screen, screen.Selection.Resources, offersAll: true);
            Header.Add(players.Root);
            // The table takes under a third of the height: the chart is the point.
            frame = new C3Metal();
            frame.AddToClassList("c3-statistics-panel");
            frame.style.flexGrow = 3;
            frame.style.flexBasis = 0;
            resources = new C3Table { name = "economy-resources", Selectable = false };
            resources.style.flexGrow = 1;
            frame.Add(resources);
            Root.Add(frame);
            var paper = new C3Paper();
            paper.style.flexGrow = 7;
            paper.style.flexBasis = 0;
            paper.style.minHeight = 0;
            spending = new C3Flex { Gap = C3Space.Tight, Padding = new C3Insets(C3Space.Panel, C3Space.Panel), Grow = 1 };
            paper.Add(spending);
            Root.Add(paper);
        }

        // Gathered sums gathering, mining and fishing.
        private static long Amount(C3StatisticsPlayer player, C3ResourceStatistic row, C3ResourceKind kind) =>
            row == C3ResourceStatistic.Gathered ? player.Statistics.Gathered(kind) : player.Statistics.Resource(row, kind);

        public override void Show(C3StatisticsReport report)
        {
            players.Show(report);
            bool all = Screen.Selection.Resources.All;
            IReadOnlyList<C3StatisticsPlayer> subject = players.Players(report);
            long Total(C3ResourceStatistic row, C3ResourceKind kind) => subject.Sum(player => Amount(player, row, kind));

            string subjectTitle = Screen.Text.Key("ui.statistics.resources", "Resources") + " · " + players.Name(report);
            var columns = new List<C3TableColumn> { new(() => C3StatisticsParts.Text(subjectTitle, 0), TitleWidth) { Stretch = false } };
            foreach (C3ResourceKind kind in C3StatisticsReport.ResourceOrder(Screen.Text))
                columns.Add(new C3TableColumn(() =>
                {
                    C3Flex cell = C3StatisticsParts.Row();
                    cell.Gap = C3Space.Tight;
                    var icon = new C3Image { Source = C3StatisticsReport.ResourceIcon(Screen.Text, kind), BackgroundSize = C3BackgroundSize.Contain };
                    icon.AddToClassList("c3-statistics-resource-icon");
                    cell.Add(icon);
                    cell.Add(C3StatisticsParts.Text(C3StatisticsReport.ResourceName(Screen.Text, kind), 0));
                    return cell;
                }, 0));
            resources.SetColumns(columns.ToArray());
            var rows = new List<(string Title, C3ResourceStatistic Row)>
            {
                (Screen.Text.Key("ui.statistics.gathered", "Gathered"), C3ResourceStatistic.Gathered),
                (Screen.Text.Key("ui.statistics.spent_upgrades", "Spent on upgrades"), C3ResourceStatistic.Upgrades),
                (Screen.Text.Key("ui.statistics.spent_mines", "Spent on mine upgrades"), C3ResourceStatistic.MineUpgrades),
                (Screen.Text.Key("ui.statistics.spent_units", "Spent on units"), C3ResourceStatistic.Units),
                (Screen.Text.Key("ui.statistics.spent_buildings", "Spent on buildings"), C3ResourceStatistic.Buildings),
                (Screen.Text.Key("ui.statistics.upkeep", "Army upkeep"), C3ResourceStatistic.Upkeep),
                (Screen.Text.Key("ui.statistics.bought", "Bought at market"), C3ResourceStatistic.Bought),
                (Screen.Text.Key("ui.statistics.sold", "Sold at market"), C3ResourceStatistic.Sold)
            };
            bool transfers = report.Players.Any(player => C3StatisticsReport.ResourceOrder(Screen.Text).Any(kind =>
                player.Statistics.Resource(C3ResourceStatistic.Sent, kind) != 0 ||
                player.Statistics.Resource(C3ResourceStatistic.Received, kind) != 0));
            if (transfers)
            {
                rows.Add((Screen.Text.Key("ui.statistics.sent", "Sent to allies"), C3ResourceStatistic.Sent));
                rows.Add((Screen.Text.Key("ui.statistics.received", "Received from allies"), C3ResourceStatistic.Received));
            }
            // Every row in view with no scrollbar: the rows, the rule under
            // Gathered and the frame's own padding.
            frame.style.minHeight = resources.HeightFor(rows.Count) + C3Rule.Thickness + (float)C3Space.Tight;
            C3StatisticsSelection selection = Screen.Selection;
            if (rows.All(row => row.Row != selection.EconomyRow)) selection.EconomyRow = C3ResourceStatistic.None;
            foreach ((string title, C3ResourceStatistic category) in rows)
            {
                bool accent = category == C3ResourceStatistic.Gathered;
                var cells = new List<VisualElement> { C3StatisticsParts.Text(title, 0) };
                foreach (C3ResourceKind kind in C3StatisticsReport.ResourceOrder(Screen.Text))
                {
                    long amount = Total(category, kind);
                    cells.Add(C3StatisticsParts.Text(amount == 0 ? "—" : C3StatisticsReport.Number(amount), 0));
                }
                VisualElement row = resources.Row(cells.ToArray());
                row.AddToClassList("c3-statistics-economy-row");
                row.EnableInClassList("c3-statistics-economy-row-accent", accent);
                row.EnableInClassList("c3-statistics-economy-row-selected", category == selection.EconomyRow);
                row.pickingMode = PickingMode.Position;
                row.RegisterCallback<PointerDownEvent>(_ =>
                {
                    selection.EconomyRow = selection.EconomyRow == category ? C3ResourceStatistic.None : category;
                    Screen.Invalidate();
                });
                resources.Rows.Add(row);
                if (accent) resources.Rows.Add(new C3Rule());
            }

            spending.Clear();
            C3Flex titleRow = C3StatisticsParts.Row();
            titleRow.Gap = C3Space.Section;
            titleRow.Add(Ink(Screen.Text.Key("ui.statistics.where_it_went", "Where it went"), "c3-statistics-ink-title"));
            string everyPlayer = Screen.Text.Key("ui.statistics.by_player", "every player");
            string? pickedTitle = rows.FirstOrDefault(row => row.Row == selection.EconomyRow).Title;
            titleRow.Add(Ink(!all
                ? Screen.Text.Key("ui.statistics.where_it_went_subtitle", "share of each gathered resource")
                : pickedTitle == null ? everyPlayer : pickedTitle + " · " + everyPlayer));
            spending.Add(titleRow);
            // The legend stands beside the chart, so the columns keep the height.
            var body = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Panel, Grow = 1 };
            body.style.minHeight = 0;
            spending.Add(body);
            // One subject: where its resources went; everyone: their bars side by side.
            if (!all) ShowShares(body, Total, selection.EconomyRow);
            else if (pickedTitle == null) ShowPlayers(body, report, null, string.Empty);
            else ShowPlayers(body, report, selection.EconomyRow, pickedTitle);
        }

        // A column per resource: the subject's spending stacked up against
        // what it gathered; a picked spending row dims the other parts.
        private void ShowShares(C3Flex body, Func<C3ResourceStatistic, C3ResourceKind, long> total, C3ResourceStatistic picked)
        {
            bool dims = Segments.Any(segment => segment.Category == picked);
            var chart = new C3Flex { Direction = C3FlexDirection.Row, Justify = C3FlexJustify.Center, Gap = C3Space.Section, Grow = 1 };
            chart.style.minHeight = 0;
            foreach (C3ResourceKind kind in C3StatisticsReport.ResourceOrder(Screen.Text))
            {
                long income = total(C3ResourceStatistic.Gathered, kind);
                long spent = Segments.Sum(segment => Math.Max(0, total(segment.Category, kind)));
                var column = new C3Flex { Gap = C3Space.Tight, Grow = 1, Align = C3FlexAlign.Stretch };
                column.style.flexBasis = 0;
                column.style.minWidth = 0;
                column.style.maxWidth = 90;
                var track = new VisualElement();
                track.AddToClassList("c3-statistics-share-track");
                // Spending above income (starting stock, market buys) fills the track.
                if (income > 0 && spent > 0)
                {
                    VisualElement bar = InkBar(100f * spent / Math.Max(income, spent));
                    foreach ((C3ResourceStatistic category, string key, string fallback, Color color) in Segments)
                    {
                        long amount = total(category, kind);
                        if (amount <= 0) continue;
                        VisualElement part = Part(color, amount);
                        part.EnableInClassList("c3-statistics-segment-dim", dims && category != picked);
                        C3ResourceKind resource = kind;
                        string partName = Screen.Text.Key(key, fallback);
                        Screen.Tooltip.Bind(part, () => new C3TooltipContent(
                            new C3TooltipName(C3StatisticsReport.ResourceName(Screen.Text, resource) + " → ", partName),
                            costs: new[] { new C3TooltipCost(C3StatisticsReport.ResourceName(Screen.Text, resource), C3StatisticsReport.Number(amount)) },
                            description: Screen.Text.Key("ui.statistics.share_of_gathered", "%percent%% of all gathered %resource%.")
                                .Replace("%percent%", Math.Round(100.0 * amount / income).ToString())
                                .Replace("%resource%", C3StatisticsReport.ResourceName(Screen.Text, resource).ToLowerInvariant())));
                        bar.Insert(bar.childCount - 1, part);
                    }
                    track.Add(bar);
                }
                column.Add(track);
                C3Image icon = ResourceIcon(kind);
                icon.style.flexGrow = 0;
                icon.style.flexBasis = StyleKeyword.Auto;
                icon.style.width = 26;
                icon.style.alignSelf = Align.Center;
                column.Add(icon);
                Label percent = Ink(income == 0 ? "—" : Screen.Text.Key("ui.statistics.spent_percent", "%percent%% spent")
                    .Replace("%percent%", Math.Round(100.0 * spent / income).ToString()));
                percent.style.unityTextAlign = TextAnchor.MiddleCenter;
                column.Add(percent);
                chart.Add(column);
            }
            body.Add(chart);
            body.Add(Legend(Segments.Select(segment => (Screen.Text.Key(segment.Key, segment.Fallback), segment.Color,
                !dims || segment.Category == picked))));
        }

        // Bars by resource colour: what each resource looks like on the HUD.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly IReadOnlyDictionary<C3ResourceKind, Color> ResourceColors = new Dictionary<C3ResourceKind, Color>
        {
            [C3ResourceKind.Wood] = new(0.55f, 0.36f, 0.18f), [C3ResourceKind.Food] = new(0.80f, 0.68f, 0.24f),
            [C3ResourceKind.Stone] = new(0.55f, 0.55f, 0.52f), [C3ResourceKind.Gold] = new(0.93f, 0.76f, 0.20f),
            [C3ResourceKind.Iron] = new(0.42f, 0.50f, 0.60f), [C3ResourceKind.Coal] = new(0.18f, 0.16f, 0.15f)
        };

        // Players along the bottom, each with a column per resource over its
        // icon, all on one scale: the picked row's amount, or, with no row
        // picked, the resource's spending stacked as in the share columns.
        private void ShowPlayers(C3Flex body, C3StatisticsReport report, C3ResourceStatistic? row, string rowTitle)
        {
            IReadOnlyList<C3StatisticsPlayer> everyone = report.Players;
            long Height(C3StatisticsPlayer player, C3ResourceKind kind) => row is { } picked
                ? Math.Max(0, Amount(player, picked, kind))
                : Segments.Sum(segment => Math.Max(0, player.Statistics.Resource(segment.Category, kind)));
            long largest = Math.Max(1, C3StatisticsReport.ResourceOrder(Screen.Text)
                .SelectMany(kind => everyone.Select(player => Height(player, kind))).DefaultIfEmpty(0).Max());
            var chart = new C3Flex
            {
                Direction = C3FlexDirection.Row,
                Gap = everyone.Count > 8 ? C3Space.Tight : C3Space.Panel,
                Grow = 1
            };
            chart.style.minHeight = 0;
            chart.style.paddingLeft = 60;
            Label top = Ink(C3StatisticsReport.Number(largest), "c3-statistics-chart-tick");
            top.AddToClassList("c3-statistics-player-chart-top");
            chart.Add(top);
            foreach (C3StatisticsPlayer player in everyone)
            {
                var column = new C3Flex { Gap = C3Space.Tight, Grow = 1, Align = C3FlexAlign.Stretch };
                column.style.flexBasis = 0;
                column.style.minWidth = 0;
                var bars = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.End, Gap = C3Space.Tight, Grow = 1 };
                bars.AddToClassList("c3-statistics-player-bars");
                var icons = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Tight };
                foreach (C3ResourceKind kind in C3StatisticsReport.ResourceOrder(Screen.Text))
                {
                    C3ResourceKind resource = kind;
                    VisualElement bar = InkBar(100f * Height(player, kind) / largest);
                    if (row is { } picked)
                    {
                        long amount = Amount(player, picked, kind);
                        bar.Insert(0, Part(ResourceColors[kind], 1));
                        Screen.Tooltip.Bind(bar, () => new C3TooltipContent(new C3TooltipName(player.Name),
                            costs: new[] { new C3TooltipCost(C3StatisticsReport.ResourceName(Screen.Text, resource), C3StatisticsReport.Number(amount)) },
                            description: rowTitle));
                    }
                    else
                        foreach ((C3ResourceStatistic category, string key, string fallback, Color color) in Segments)
                        {
                            long amount = player.Statistics.Resource(category, kind);
                            if (amount <= 0) continue;
                            VisualElement part = Part(color, amount);
                            string partName = Screen.Text.Key(key, fallback);
                            Screen.Tooltip.Bind(part, () => new C3TooltipContent(
                                new C3TooltipName(player.Name, " · " + C3StatisticsReport.ResourceName(Screen.Text, resource) + " → " + partName),
                                costs: new[] { new C3TooltipCost(C3StatisticsReport.ResourceName(Screen.Text, resource), C3StatisticsReport.Number(amount)) }));
                            bar.Insert(bar.childCount - 1, part);
                        }
                    bars.Add(bar);
                    icons.Add(ResourceIcon(kind));
                }
                column.Add(bars);
                column.Add(icons);
                // Flag and name, centred under the player's columns.
                var caption = new C3Flex
                {
                    Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Justify = C3FlexJustify.Center, Gap = C3Space.Tight
                };
                caption.style.minWidth = 0;
                caption.Add(C3StatisticsParts.Flag(player));
                Label name = Ink(player.Name, "c3-statistics-player-chart-name");
                name.style.color = Color.Lerp(player.LineColor, Color.black, 0.5f);
                caption.Add(name);
                column.Add(caption);
                chart.Add(column);
            }
            body.Add(chart);
            if (row == null)
                body.Add(Legend(Segments.Select(segment => (Screen.Text.Key(segment.Key, segment.Fallback), segment.Color, true))));
        }

        // An inked column of the given height; its parts stack bottom up
        // under the grain, which stays the last child.
        private static VisualElement InkBar(float percent)
        {
            var bar = new VisualElement();
            bar.style.flexDirection = FlexDirection.ColumnReverse;
            bar.AddToClassList("c3-statistics-ink-bar");
            bar.style.height = Length.Percent(percent);
            var grain = new VisualElement { pickingMode = PickingMode.Ignore };
            grain.AddToClassList("c3-statistics-ink-grain");
            grain.style.backgroundImage = Grain();
            bar.Add(grain);
            return bar;
        }

        // One coloured part of a column, sized by its share of the column.
        private static VisualElement Part(Color color, long amount)
        {
            var part = new VisualElement { pickingMode = PickingMode.Position };
            part.AddToClassList("c3-statistics-ink-part");
            part.style.backgroundColor = color;
            part.style.flexGrow = amount;
            return part;
        }

        private C3Image ResourceIcon(C3ResourceKind kind)
        {
            var icon = new C3Image { Source = C3StatisticsReport.ResourceIcon(Screen.Text, kind), BackgroundSize = C3BackgroundSize.Contain };
            icon.AddToClassList("c3-statistics-player-chart-icon");
            return icon;
        }

        // Paper grain and vertical brush streaks over the columns, so they
        // read as ink on the page rather than flat fills.
        [C3Runtime.C3ProcessShared("a fixed-seed procedural texture, the same for every game")]
        private static Texture2D? grainTexture;

        private static Texture2D Grain()
        {
            if (grainTexture != null) return grainTexture;
            const int size = 64;
            var random = new System.Random(7);
            var streaks = new float[size];
            for (int x = 0; x < size; x++) streaks[x] = (float)random.NextDouble();
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float alpha = 0.03f + 0.09f * (float)random.NextDouble() + 0.10f * streaks[x];
                    pixels[y * size + x] = new Color(0.12f, 0.08f, 0.04f, alpha);
                }
            grainTexture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave
            };
            grainTexture.SetPixels32(pixels);
            grainTexture.Apply();
            return grainTexture;
        }

        private static VisualElement Legend(IEnumerable<(string Name, Color Color, bool Shown)> items)
        {
            var legend = new C3Flex { Gap = C3Space.Inset, Justify = C3FlexJustify.Center };
            legend.style.flexShrink = 0;
            foreach ((string name, Color color, bool shown) in items)
            {
                C3Flex item = C3StatisticsParts.Row();
                item.Gap = C3Space.Tight;
                item.EnableInClassList("c3-statistics-segment-dim", !shown);
                var swatch = new VisualElement();
                swatch.AddToClassList("c3-statistics-legend-swatch");
                swatch.style.backgroundColor = color;
                item.Add(swatch);
                item.Add(Ink(name));
                legend.Add(item);
            }
            return legend;
        }

        private static Label Ink(string text, string? extra = null)
        {
            var label = new Label(text) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-statistics-ink");
            if (extra != null) label.AddToClassList(extra);
            return label;
        }
    }
}
