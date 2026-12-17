// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    internal sealed class C3StatisticsScoreboardPage : C3StatisticsPage
    {
        private readonly C3Table board;
        private readonly List<Label> headers = new();

        private sealed class Column
        {
            public Column(string id, string title, float width, Func<C3StatisticsReport, C3StatisticsPlayer, long>? value)
            {
                Id = id;
                Title = title;
                Width = width;
                Value = value;
            }

            public string Id { get; }
            public string Title { get; }
            public float Width { get; }
            // Numeric columns sort and add up into team totals.
            public Func<C3StatisticsReport, C3StatisticsPlayer, long>? Value { get; }
        }

        private readonly Column[] columns;

        public C3StatisticsScoreboardPage(C3StatisticsScreen screen) : base(screen)
        {
            Root.Direction = C3FlexDirection.Column;
            Root.Gap = C3Space.Tight;
            columns = new[]
            {
                new Column("player", Screen.Text.Key("endgamestatistics.player", "Player"), 218, null),
                new Column("nation", Screen.Text.Key("ui.statistics.nation", "Nation"), 130, null),
                new Column("team", Screen.Text.Key("customgame.text.team", "Team"), 66, null),
                new Column("result", Screen.Text.Key("ui.statistics.result", "Result"), 110, null),
                new Column("score", Screen.Text.Key("ui.statistics.score", "Score"), 110, (_, player) => player.Statistics.Score),
                new Column("produced", Screen.Text.Key("ui.statistics.produced", "Produced"), 110,
                    (report, player) => report.ProducedUnits(player)),
                new Column("killed", Screen.Text.Key("ui.statistics.killed", "Killed"), 100, (_, player) => player.Statistics.Kills),
                new Column("lost", Screen.Text.Key("ui.statistics.lost", "Lost"), 100, (report, player) => report.LostUnits(player)),
                new Column("buildings", Screen.Text.Key("ui.statistics.buildings", "Buildings"), 100,
                    (report, player) => report.BuildingsBuilt(player)),
                new Column("upgrades", Screen.Text.Key("endgamestatistics.upgrades", "Upgrades"), 148,
                    (report, player) => report.Upgrades(player).Count),
                new Column("gathered", Screen.Text.Key("ui.statistics.gathered", "Gathered"), 115,
                    (_, player) => player.Statistics.GatheredTotal())
            };

            // Nothing to pick: the local player's row is marked, not selected.
            board = new C3Table { name = "scoreboard", Selectable = false };
            board.AddToClassList("c3-statistics-scoreboard");
            board.style.flexGrow = 1;
            board.SetColumns(columns.Select(column => new C3TableColumn(() => Heading(column), column.Width)).ToArray());
            var frame = new C3Metal();
            frame.style.flexGrow = 1;
            frame.Add(board);
            Root.Add(frame);
        }

        private Label Heading(Column column)
        {
            Label header = C3StatisticsParts.Text(column.Title, 0, "c3-statistics-header-cell");
            if (column.Value != null)
            {
                header.pickingMode = PickingMode.Position;
                header.RegisterCallback<PointerDownEvent>(_ =>
                {
                    Screen.Selection.SortColumn = column.Id == "score" ? null : column.Id;
                    Screen.Invalidate();
                });
            }
            headers.Add(header);
            return header;
        }

        public override void Show(C3StatisticsReport report)
        {
            string? sort = Screen.Selection.SortColumn;
            for (int index = 0; index < columns.Length; index++)
                headers[index].EnableInClassList("c3-statistics-sorted", columns[index].Id == (sort ?? "score"));
            float scroll = board.Scroll.scrollOffset.y;
            board.ClearRows();
            C3SelectableList rows = board.Rows;

            Column? sorted = sort == null ? null : columns.FirstOrDefault(column => column.Id == sort);
            IEnumerable<C3StatisticsPlayer> Ordered(IEnumerable<C3StatisticsPlayer> players) => sorted?.Value is { } value
                ? players.OrderByDescending(player => value(report, player))
                : players.OrderByDescending(player => player.Statistics.Score);
            if (report.Teams && sorted == null)
            {
                foreach (IGrouping<int, C3StatisticsPlayer> team in report.TeamGroups().OrderBy(team => team.Key == 0))
                {
                    if (team.Key != 0) rows.AddRow(TeamRow(report, team.Key, team.ToList()));
                    foreach (C3StatisticsPlayer player in Ordered(team)) rows.AddRow(PlayerRow(report, player));
                }
            }
            else
            {
                IEnumerable<C3StatisticsPlayer> players = sorted == null && report.Teams
                    ? report.Players
                    : Ordered(report.Players);
                foreach (C3StatisticsPlayer player in players) rows.AddRow(PlayerRow(report, player));
            }
            board.Scroll.schedule.Execute(() => board.Scroll.scrollOffset = new Vector2(0, scroll));
        }

        private VisualElement PlayerRow(C3StatisticsReport report, C3StatisticsPlayer player)
        {
            var name = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            name.Add(C3StatisticsParts.Flag(player));
            name.Add(C3StatisticsParts.Text(report.PlayerName(player), 0));
            if (player.Bot != null) name.Add(C3StatisticsParts.Text(player.Bot, 0, "c3-statistics-secondary"));
            var cells = new List<VisualElement>
            {
                name,
                C3StatisticsParts.Text(report.Nation(player.CountrySid), 0),
                C3StatisticsParts.Text(player.Team == 0 ? "—" : player.Team.ToString(), 0),
                Result(report, player)
            };
            for (int index = 4; index < columns.Length; index++)
            {
                long value = columns[index].Value!(report, player);
                cells.Add(C3StatisticsParts.Text(index == 4 ? C3HudScore.Format((int)value) : C3StatisticsReport.Number(value), 0));
            }
            VisualElement row = board.Row(cells.ToArray());
            row.AddToClassList("c3-statistics-row");
            if (player.Local && !report.Viewer)
            {
                row.AddToClassList("c3-statistics-local-row");
                var mark = new VisualElement { pickingMode = PickingMode.Ignore };
                mark.AddToClassList("c3-statistics-local-mark");
                row.Add(mark);
            }
            row.tooltip = player.Tooltip ?? string.Empty;
            return row;
        }

        private Label Result(C3StatisticsReport report, C3StatisticsPlayer player)
        {
            Label label = C3StatisticsParts.Text(string.Empty, 0);
            switch (player.Result)
            {
                case C3PlayerResult.Victorious:
                    label.text = Screen.Text.Key("ui.match.victory", "Victory");
                    label.AddToClassList("c3-statistics-good");
                    break;
                case C3PlayerResult.Defeated:
                    label.text = Screen.Text.Key("ui.match.defeat", "Defeat");
                    label.AddToClassList("c3-statistics-bad");
                    break;
                case C3PlayerResult.Surrendered:
                    label.text = Screen.Text.Key("ui.statistics.left_at", "Left at %time%")
                        .Replace("%time%", C3StatisticsReport.Clock(report.LeftSeconds(player) ?? 0));
                    break;
                default:
                    label.text = Screen.Text.Key("ui.statistics.playing", "Playing");
                    label.AddToClassList("c3-statistics-secondary");
                    break;
            }
            return label;
        }

        // "Team 1 · 8 players · Victory", then every number column's sum.
        private VisualElement TeamRow(C3StatisticsReport report, int team, List<C3StatisticsPlayer> members)
        {
            C3PlayerResult result = members.Any(member => member.Result == C3PlayerResult.Victorious)
                ? C3PlayerResult.Victorious
                : members.All(member => member.Result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered)
                    ? C3PlayerResult.Defeated : C3PlayerResult.Playing;
            var cells = new List<VisualElement>
            {
                C3StatisticsParts.Text(C3StatisticsGraph.TeamName(Screen.Text, team), 0),
                C3StatisticsParts.Text(Screen.Text.Key("ui.load_game.player_count", "%count% players")
                    .Replace("%count%", members.Count.ToString()), 0),
                C3StatisticsParts.Text(team.ToString(), 0),
                C3StatisticsParts.Text(result switch
                {
                    C3PlayerResult.Victorious => Screen.Text.Key("ui.match.victory", "Victory"),
                    C3PlayerResult.Defeated => Screen.Text.Key("ui.match.defeat", "Defeat"),
                    _ => Screen.Text.Key("ui.statistics.playing", "Playing")
                }, 0)
            };
            for (int index = 4; index < columns.Length; index++)
            {
                long sum = members.Sum(member => columns[index].Value!(report, member));
                cells.Add(C3StatisticsParts.Text(index == 4 ? C3HudScore.Format((int)Math.Min(int.MaxValue, sum))
                    : C3StatisticsReport.Number(sum), 0));
            }
            VisualElement row = board.Row(cells.ToArray());
            row.AddToClassList("c3-statistics-row");
            row.AddToClassList("c3-statistics-team-row");
            return row;
        }
    }
}
