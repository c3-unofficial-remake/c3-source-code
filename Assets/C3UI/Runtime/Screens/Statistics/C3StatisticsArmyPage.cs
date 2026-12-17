// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    // A tab's country or team pick; Resources also offers every player at
    // once. Each tab keeps its own subject.
    // A choice is keyed by its player or team, never its place: a refresh
    // can reorder the list while it is open.
    internal sealed class C3StatisticsPlayerList
    {
        private const string AllKey = "all";
        private readonly C3StatisticsScreen screen;
        private readonly C3StatisticsSubject subject;
        private readonly bool offersAll;
        private readonly C3Select picker = new() { name = "statistics-subject", TranslateChoices = false };
        private readonly Dictionary<string, (uint Player, int? Team, bool All)> picks = new();
        public C3Flex Root { get; } = C3StatisticsParts.Row("c3-statistics-subject");

        public C3StatisticsPlayerList(C3StatisticsScreen screen, C3StatisticsSubject subject, bool offersAll = false)
        {
            this.screen = screen;
            this.subject = subject;
            this.offersAll = offersAll;
            picker.RegisterValueChangedCallback(evt =>
            {
                if (!picks.TryGetValue(evt.newValue, out var pick)) return;
                subject.All = pick.All;
                if (!pick.All)
                {
                    subject.Team = pick.Team;
                    if (pick.Team == null) subject.Player = pick.Player;
                }
                screen.Invalidate();
            });
            Root.Add(picker);
        }

        private static string PlayerKey(uint slot) => "player:" + slot;
        private static string TeamKey(int team) => "team:" + team;

        public void Show(C3StatisticsReport report)
        {
            picks.Clear();
            var labels = new Dictionary<string, (string?, string)>();
            if (offersAll)
            {
                labels.Add(AllKey, (null, screen.Text.Key("ui.statistics.all", "All")));
                picks.Add(AllKey, (0, null, true));
            }
            foreach (var team in report.TeamGroups().OrderBy(team => team.Key == 0))
            {
                if (report.Teams && team.Key != 0)
                {
                    labels.Add(TeamKey(team.Key), (null, C3StatisticsGraph.TeamName(screen.Text, team.Key)));
                    picks.Add(TeamKey(team.Key), (0, team.Key, false));
                }
                foreach (C3StatisticsPlayer player in team)
                {
                    labels.Add(PlayerKey(player.Slot), (null, report.PlayerName(player)));
                    picks.Add(PlayerKey(player.Slot), (player.Slot, null, false));
                }
            }
            picker.choices = labels.Keys.ToList();
            string chosen = offersAll && subject.All ? AllKey
                : subject.Team is { } picked ? TeamKey(picked) : PlayerKey(subject.Player);
            picker.SetValueWithoutNotify(picks.ContainsKey(chosen) ? chosen : string.Empty);
            picker.ChoiceLabels = labels;
        }

        // The players the tab sums.
        public IReadOnlyList<C3StatisticsPlayer> Players(C3StatisticsReport report) =>
            offersAll && subject.All ? report.Players
            : subject.Team is { } team
                ? report.Players.Where(player => player.Team == team).ToList()
                : report.Players.Where(player => player.Slot == subject.Player).ToList();

        public string Name(C3StatisticsReport report) =>
            offersAll && subject.All ? screen.Text.Key("ui.statistics.all", "All")
            : subject.Team is { } team
                ? C3StatisticsGraph.TeamName(report.Text, team)
                : report.Players.FirstOrDefault(player => player.Slot == subject.Player)?.Name ?? string.Empty;
    }

    // What the subject produced and lost, by group.
    internal sealed class C3StatisticsArmyPage : C3StatisticsPage
    {
        private readonly C3StatisticsPlayerList players;
        private readonly C3StatisticsPanel produced;
        private readonly C3StatisticsPanel lost;
        private readonly C3Checkbox peasants;

        public C3StatisticsArmyPage(C3StatisticsScreen screen) : base(screen)
        {
            Root.Direction = C3FlexDirection.Column;
            players = new C3StatisticsPlayerList(screen, screen.Selection.Army);
            peasants = new C3Checkbox(screen.Text.Key("ui.statistics.include_peasants", "Include peasants"));
            peasants.RegisterValueChangedCallback(evt =>
            {
                screen.Selection.IncludePeasants = evt.newValue;
                screen.Invalidate();
            });
            players.Root.Add(peasants);
            Header.Add(players.Root);
            produced = new C3StatisticsPanel(screen.Text.Key("ui.statistics.produced", "Produced"));
            lost = new C3StatisticsPanel(screen.Text.Key("ui.statistics.lost", "Lost"));
            // Shrinks to the page so each list scrolls instead of growing past it.
            var columns = new C3Flex { Direction = C3FlexDirection.Row, Grow = 1, Shrink = 1, Gap = C3Space.Block };
            columns.style.flexBasis = 0;
            columns.style.minHeight = 0;
            Root.Add(columns);
            foreach (C3StatisticsPanel panel in new[] { produced, lost })
            {
                panel.Root.style.flexGrow = 1;
                panel.Root.style.flexBasis = 0;
                panel.Body.Padding = new C3Insets(C3Space.Tight, C3Space.Gap);
                panel.Body.Gap = C3Space.Tight;
                columns.Add(panel.Root);
            }
        }

        public override void Show(C3StatisticsReport report)
        {
            peasants.SetValueWithoutNotify(Screen.Selection.IncludePeasants);
            players.Show(report);
            IReadOnlyList<C3StatisticsPlayer> subject = players.Players(report);
            var totals = new Dictionary<C3NationUnitId, C3UnitStatistics>();
            foreach (C3StatisticsPlayer player in subject)
                foreach (var row in player.Statistics.Units)
                {
                    if (!Screen.Selection.IncludePeasants && report.Peasant(row.Key)) continue;
                    C3UnitStatistics sum = totals.GetValueOrDefault(row.Key);
                    totals[row.Key] = new C3UnitStatistics(sum.Built + row.Value.Built, sum.Lost + row.Value.Lost,
                        sum.Killed + row.Value.Killed);
                }
            string country = subject.Count == 1 ? subject[0].CountrySid : string.Empty;
            C3UiAssetCatalog? icons = Screen.GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider?.Catalog;
            Fill(report, produced, totals, row => row.Built, "c3-statistics-bar-produced", country, icons);
            Fill(report, lost, totals, row => row.Lost, "c3-statistics-bar-lost", country, icons);
        }

        private void Fill(C3StatisticsReport report, C3StatisticsPanel panel,
            Dictionary<C3NationUnitId, C3UnitStatistics> totals, Func<C3UnitStatistics, int> count,
            string barClass, string country, C3UiAssetCatalog? icons)
        {
            float scroll = panel.Scroll.scrollOffset.y;
            panel.Body.Clear();
            var shown = totals.Where(row => count(row.Value) > 0).ToList();
            int units = shown.Where(row => !report.Building(row.Key)).Sum(row => count(row.Value));
            panel.Meta.text = report.Text.Key("ui.statistics.units_count", "%count% units")
                .Replace("%count%", C3StatisticsReport.Number(units));
            int largest = shown.Select(row => count(row.Value)).DefaultIfEmpty(1).Max();
            foreach (IGrouping<C3UnitGroup, KeyValuePair<C3NationUnitId, C3UnitStatistics>> group in
                     shown.GroupBy(row => report.Group(row.Key)).OrderBy(group => group.Key))
            {
                var title = new Label(GroupName(report.Text, group.Key)) { enableRichText = false, pickingMode = PickingMode.Ignore };
                title.AddToClassList("c3-statistics-group");
                title.AddToClassList("c3-section-title");
                panel.Body.Add(title);
                foreach (var row in group.OrderByDescending(row => count(row.Value)))
                    panel.Body.Add(UnitRow(report, row.Key, row.Value, count(row.Value), largest, barClass, country, icons));
            }
            panel.Scroll.schedule.Execute(() => panel.Scroll.scrollOffset = new Vector2(0, scroll));
        }

        private VisualElement UnitRow(C3StatisticsReport report, C3NationUnitId id, C3UnitStatistics totals,
            int value, int largest, string barClass, string country, C3UiAssetCatalog? icons)
        {
            C3Flex row = C3StatisticsParts.Row("c3-statistics-unit-row");
            row.Gap = C3Space.Gap;
            row.Align = C3FlexAlign.Stretch;
            row.pickingMode = PickingMode.Position;
            string sid = id.ObjectSid.ToString();
            bool building = report.Building(id);
            var icon = new C3Image
            {
                Source = icons?.ResolveObjectIcon(sid, building) ?? string.Empty,
                BackgroundSize = C3BackgroundSize.Contain,
                pickingMode = PickingMode.Ignore
            };
            icon.AddToClassList("c3-statistics-unit-icon");
            row.Add(icon);
            // Name and count with the bar right under them, centred on the icon.
            var body = new C3Flex { Justify = C3FlexJustify.Center, Gap = C3Space.Tight };
            body.AddToClassList("c3-statistics-unit-body");
            C3Flex line = C3StatisticsParts.Row();
            string nation = id.NationSid.ToString();
            string title = report.Text.UnitName(sid);
            if (country.Length > 0 && nation != country) title += " · " + report.Nation(nation);
            line.Add(C3StatisticsParts.Text(title, 0, "c3-statistics-unit-text"));
            Label number = C3StatisticsParts.Text(C3StatisticsReport.Number(value), 60, "c3-statistics-unit-text");
            number.style.unityTextAlign = TextAnchor.MiddleRight;
            line.Add(number);
            body.Add(line);
            var bar = new VisualElement { pickingMode = PickingMode.Ignore };
            bar.AddToClassList("c3-statistics-bar");
            bar.AddToClassList(barClass);
            bar.style.width = Length.Percent(100f * value / Math.Max(1, largest));
            body.Add(bar);
            row.Add(body);
            Screen.Tooltip.Bind(row, () => Tooltip(report, id, totals, nation));
            return row;
        }

        private static C3TooltipContent Tooltip(C3StatisticsReport report, C3NationUnitId id,
            C3UnitStatistics totals, string nation)
        {
            var costs = report.Cost(id).Select(cost =>
                new C3TooltipCost(C3StatisticsReport.ResourceName(report.Text, cost.Kind), C3StatisticsReport.Number(cost.Amount))).ToList();
            string description = report.Text.Key("ui.statistics.produced_lost", "Produced %produced%, lost %lost%.")
                .Replace("%produced%", C3StatisticsReport.Number(totals.Built))
                .Replace("%lost%", C3StatisticsReport.Number(totals.Lost));
            if (totals.Killed > 0)
                description += "\n" + report.Text.Key("ui.statistics.killed_enemies", "Killed %count% enemies.")
                    .Replace("%count%", C3StatisticsReport.Number(totals.Killed));
            return new C3TooltipContent(new C3TooltipName(report.Text.UnitName(id.ObjectSid.ToString()),
                " (" + report.Nation(nation) + ")"), costs: costs, description: description);
        }

        internal static string GroupName(C3UiText text, C3UnitGroup group) => group switch
        {
            C3UnitGroup.Infantry => text.Key("ui.statistics.infantry", "Infantry"),
            C3UnitGroup.Cavalry => text.Key("ui.statistics.cavalry", "Cavalry"),
            C3UnitGroup.Artillery => text.Key("endgamestatistics.listartillery", "Artillery"),
            C3UnitGroup.Fleet => text.Key("endgamestatistics.listships", "Fleet"),
            C3UnitGroup.Mercenaries => text.Key("ui.statistics.mercenaries", "Mercenaries"),
            C3UnitGroup.Buildings => text.Key("endgamestatistics.listbuildings", "Buildings"),
            _ => throw new ArgumentOutOfRangeException(nameof(group))
        };
    }
}
