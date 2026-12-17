// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    internal sealed class C3StatisticsGraph
    {
        private readonly C3StatisticsScreen screen;
        private readonly bool economy;
        private readonly bool byResource;
        private readonly C3StatisticsMetric[] metrics;
        public C3Select Metric { get; }
        private readonly C3Button teams;
        private readonly C3Select resource;
        private readonly C3Select subject;
        private readonly C3Select window;
        private readonly C3Flex toggles;
        private readonly List<C3Button> resourceButtons = new();
        private readonly C3StatisticsUpgradeStrip upgrades;
        private readonly C3StatisticsTimeRange range;
        private readonly List<Subject> subjects = new();

        [C3Runtime.C3ProcessShared("fixed resource choices")]
        private static readonly C3ResourceKind?[] Resources = { null, C3ResourceKind.Food, C3ResourceKind.Wood,
            C3ResourceKind.Stone, C3ResourceKind.Gold, C3ResourceKind.Iron, C3ResourceKind.Coal };
        [C3Runtime.C3ProcessShared("fixed gathering rate windows")]
        private static readonly int[] GatheringWindows = { 15, 30, 60, 120, 300 };

        private readonly struct Subject
        {
            public Subject(int id, string name, Color color, C3StatisticsPlayer[] players)
            {
                Id = id;
                Name = name;
                Color = color;
                Players = players;
            }

            public int Id { get; }
            public string Name { get; }
            public Color Color { get; }
            public C3StatisticsPlayer[] Players { get; }
        }

        // economy: a resource graph, which plots resources only; byResource:
        // one country's or team's six resources instead of the countries'
        // one resource or total.
        public C3StatisticsGraph(C3StatisticsScreen screen, bool economy = false, bool byResource = false)
        {
            this.screen = screen;
            this.economy = economy;
            this.byResource = byResource;
            Root = new C3Flex { Grow = 1 };
            Root.style.minHeight = 0;
            var paper = new C3Paper();
            paper.AddToClassList("c3-statistics-chart-paper");
            Chart = new C3StatisticsChart { Tooltip = screen.Tooltip };
            paper.Add(Chart);
            Root.Add(paper);
            range = new C3StatisticsTimeRange(screen.Text);
            range.Changed += ChangeRange;
            Chart.RangeSelected += ChangeRange;
            Chart.PinChanged += seconds => screen.Selection.PinnedSeconds = seconds;
            Chart.Add(range);
            // The chart's controls in one row under the paper, as wide as it,
            // above the upgrade tracks; the paper keeps its whole height for
            // the plot.
            var toolbar = C3StatisticsParts.Row("c3-statistics-toolbar");
            toolbar.name = "chart-toolbar";
            Root.Add(toolbar);
            upgrades = new C3StatisticsUpgradeStrip(screen, Chart);
            Root.Add(upgrades.Root);

            metrics = economy ? new[] { C3StatisticsMetric.Gathered, C3StatisticsMetric.GatheringRate, C3StatisticsMetric.Stock }
                : Enum.GetValues(typeof(C3StatisticsMetric)).Cast<C3StatisticsMetric>().ToArray();
            Metric = new C3Select { name = "chart-title", TranslateChoices = false, TextAlign = TextAnchor.MiddleCenter };
            Metric.choices = metrics.Select(value => value == C3StatisticsMetric.Population
                ? screen.Text.Key("ui.statistics.population_upgrades", "Population & Upgrades")
                : screen.MetricName(value)).ToList();
            Metric.RegisterValueChangedCallback(_ =>
            {
                if (economy) screen.Selection.ResourceGraphMetric = metrics[Metric.index];
                else screen.Selection.Metric = metrics[Metric.index];
                screen.Invalidate();
            });

            var lead = C3StatisticsParts.Row("c3-statistics-toolbar-group");
            toolbar.Add(lead);
            resource = Select(lead, "chart-resource", null, Resources.Select(ResourceName), index =>
            {
                screen.Selection.TimelineResource = Resources[index];
                screen.Invalidate();
            });
            subject = Select(lead, "chart-subject", null, Array.Empty<string>(), index =>
            {
                screen.Selection.TimelineSubject = subjects[index].Id;
                screen.Invalidate();
            });
            toggles = C3StatisticsParts.Row("c3-statistics-resources", "c3-statistics-toolbar-group");
            foreach (C3ResourceKind? kind in Resources)
            {
                var toggle = C3StatisticsParts.Link(ResourceName(kind), ResourceColor(kind));
                toggle.clicked += () =>
                {
                    var hidden = screen.Selection.HiddenResources;
                    if (!hidden.Add(kind)) hidden.Remove(kind);
                    screen.Invalidate();
                };
                toggles.Add(toggle);
                resourceButtons.Add(toggle);
            }
            toolbar.Add(toggles);
            teams = C3StatisticsParts.Link(screen.Text.Key("ui.statistics.compare_teams", "Compare teams"));
            teams.name = "chart-teams";
            teams.clicked += () =>
            {
                screen.Selection.CompareTeams = !screen.Selection.CompareTeams;
                screen.Invalidate();
            };
            toolbar.Add(teams);
            var trail = C3StatisticsParts.Row("c3-statistics-toolbar-group", "c3-statistics-toolbar-end");
            toolbar.Add(trail);
            // The rolling window the gathering rate is averaged over.
            window = Select(trail, "chart-rate-window", screen.Text.Key("ui.statistics.rate_window", "Average over"),
                GatheringWindows.Select(seconds => C3StatisticsReport.Clock(seconds)), index =>
                {
                    screen.Selection.GatheringWindowSeconds = GatheringWindows[index];
                    screen.Invalidate();
                });
            trail.Add(upgrades.Filters);
        }

        public C3Flex Root { get; }
        public C3StatisticsChart Chart { get; }

        public void Show(C3StatisticsReport report)
        {
            C3StatisticsSelection selection = screen.Selection;
            C3StatisticsMetric selected = economy ? selection.ResourceGraphMetric : selection.Metric;
            Metric.SetValueWithoutNotify(Metric.choices[Array.IndexOf(metrics, selected)]);
            bool resourceMetric = selected is C3StatisticsMetric.Gathered or C3StatisticsMetric.Stock or C3StatisticsMetric.GatheringRate;
            Display(resource.parent, resourceMetric && !byResource);
            resource.SetValueWithoutNotify(resource.choices[Array.IndexOf(Resources, selection.TimelineResource)]);
            Display(subject.parent, byResource);
            Display(toggles, byResource);
            // One country's resources picks a team among the countries.
            Display(teams, report.Teams && !byResource);
            teams.Checked = selection.CompareTeams;
            Display(window.parent, selected == C3StatisticsMetric.GatheringRate);
            window.SetValueWithoutNotify(window.choices[Array.IndexOf(GatheringWindows, selection.GatheringWindowSeconds)]);
            for (int index = 0; index < resourceButtons.Count; index++)
                resourceButtons[index].Checked = !selection.HiddenResources.Contains(Resources[index]);
            subjects.Clear();
            subjects.AddRange(Choices(report));
            int chosen = subjects.FindIndex(group => group.Id == selection.TimelineSubject);
            if (chosen < 0) chosen = Math.Max(0, subjects.FindIndex(group => group.Players.Any(player => player.Local)));
            subject.choices = subjects.Select(group => group.Id.ToString()).ToList();
            subject.SetValueWithoutNotify(chosen < subjects.Count ? subject.choices[chosen] : string.Empty);
            subject.ChoiceLabels = subjects.ToDictionary(group => group.Id.ToString(), group => ((string?)null, group.Name));
            List<C3ChartSeries> lines = byResource && chosen < subjects.Count
                ? Resources.Where(kind => !selection.HiddenResources.Contains(kind))
                    .Select(kind => Line(report, subjects[chosen], selected, kind, ResourceName(kind), ResourceColor(kind))).ToList()
                : Subjects(report, Shown(report)).Select(group => Line(report, group, selected, resourceMetric ? selection.TimelineResource : null,
                    group.Name, group.Color)).ToList();
            Chart.Title = screen.MetricName(selected);
            if (resourceMetric && !byResource) Chart.Title += " · " + ResourceName(selection.TimelineResource);
            else if (byResource && chosen < subjects.Count) Chart.Title += " · " + subjects[chosen].Name;
            Metric.ChoiceLabels = resourceMetric
                ? new Dictionary<string, (string?, string)> { [Metric.value] = (null, Chart.Title) }
                : null;
            Chart.FormatValue = value => FormatValue(selected, value);
            Chart.HoverContent = seconds => HoverTooltip(lines, selected, seconds);
            Chart.ValueText = (line, seconds) => ValueText(line, selected, seconds);
            float end = Mathf.Max(1, (float)report.EndSeconds);
            Vector2? shown = selection.TimeRange is { } bounds ? C3StatisticsTimeRange.Clamp(bounds, end) : null;
            range.Show(end, shown);
            Chart.SetData(lines, end, shown);
            Chart.SetPin(selection.PinnedSeconds);
            upgrades.Show(report, byResource && chosen < subjects.Count ? subjects[chosen].Id : null);

            static void Display(VisualElement element, bool shown) =>
                element.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void ChangeRange(Vector2? bounds)
        {
            if (screen.Report is not { } report) return;
            screen.Selection.TimeRange = bounds;
            screen.ShowClock(report);
            float end = Mathf.Max(1, (float)report.EndSeconds);
            range.Show(end, bounds);
            Chart.SetRange(bounds ?? new Vector2(0, end));
            upgrades.Place();
        }

        private static C3Select Select(C3Flex parent, string name, string? title, IEnumerable<string> choices, Action<int> changed)
        {
            var field = C3StatisticsParts.Row();
            field.Gap = C3Space.Tight;
            if (title != null)
            {
                Label caption = C3StatisticsParts.Text(title, 0, "c3-statistics-small");
                caption.style.flexGrow = 0;
                field.Add(caption);
            }
            var select = new C3Select { name = name, TranslateChoices = false, choices = choices.ToList() };
            select.style.height = C3Size.Row;
            select.RegisterValueChangedCallback(_ =>
            {
                if (select.index >= 0) changed(select.index);
            });
            field.Add(select);
            parent.Add(field);
            return select;
        }

        private string ResourceName(C3ResourceKind? kind) => kind is { } resourceKind
            ? C3StatisticsReport.ResourceName(screen.Text, resourceKind)
            : screen.Text.Key("ui.statistics.total", "Total");

        private static Color ResourceColor(C3ResourceKind? kind) => kind switch
        {
            C3ResourceKind.Food => new(0.07f, 0.49f, 0.12f),
            C3ResourceKind.Wood => new(0.73f, 0.16f, 0.06f),
            C3ResourceKind.Stone => new(0.04f, 0.48f, 0.58f),
            C3ResourceKind.Gold => new(0.98f, 0.60f, 0.01f),
            C3ResourceKind.Iron => new(0.08f, 0.22f, 0.82f),
            C3ResourceKind.Coal => new(0.60f, 0.05f, 0.63f),
            _ => new(0.17f, 0.14f, 0.12f)
        };

        private IEnumerable<Subject> Subjects(C3StatisticsReport report, IEnumerable<C3StatisticsPlayer> playersInView)
        {
            bool teamsShown = screen.Selection.CompareTeams && report.Teams;
            foreach (IGrouping<int, C3StatisticsPlayer> group in playersInView.GroupBy(player =>
                         teamsShown && player.Team != 0 ? -player.Team : (int)player.Slot))
            {
                C3StatisticsPlayer[] members = group.ToArray();
                string name = group.Key < 0 ? TeamName(screen.Text, -group.Key) : members[0].Name;
                yield return new Subject(group.Key, name, members[0].LineColor, members);
            }
        }

        // What one country's resources may show: each country, then each team.
        private IEnumerable<Subject> Choices(C3StatisticsReport report)
        {
            foreach (C3StatisticsPlayer player in report.Players)
                yield return new Subject((int)player.Slot, player.Name, player.LineColor, new[] { player });
            if (!report.Teams) yield break;
            foreach (IGrouping<int, C3StatisticsPlayer> team in report.Players.Where(player => player.Team != 0).GroupBy(player => player.Team))
                yield return new Subject(-team.Key, TeamName(screen.Text, team.Key), team.First().LineColor, team.ToArray());
        }

        private C3ChartSeries Line(C3StatisticsReport report, Subject group, C3StatisticsMetric metric,
            C3ResourceKind? resource, string name, Color color)
        {
            if (group.Id >= 0)
                return PlayerLine(report, group.Players[0], metric, resource, screen.Selection.GatheringWindowSeconds, name, color);

            var members = group.Players.Select(player => PlayerLine(report, player, metric, resource,
                screen.Selection.GatheringWindowSeconds, player.Name, player.LineColor)).ToArray();
            float[] times = members.SelectMany(line => line.Points).Select(point => point.x).Distinct().OrderBy(x => x).ToArray();
            if (metric == C3StatisticsMetric.GatheringRate)
            {
                var points = new List<Vector2>(times.Length);
                var ends = members.Where(line => line.Points.Count > 0).Select(line => line.Points[^1].x).ToHashSet();
                foreach (float time in times)
                {
                    float rate = RateAt(time);
                    points.Add(new Vector2(time, rate));
                    if (time == times[^1] || !ends.Contains(time)) continue;
                    // Draw a vertical drop at the final sample so the team
                    // line represents the value on each side of the finish.
                    float after = RateAt(time, after: true);
                    if (rate != after) points.Add(new Vector2(time, after));
                }
                return new C3ChartSeries(name, color, points, time => RateAt(time));
            }
            float At(C3ChartSeries line, float time) => line.ValueAt(time) ??
                (Cumulative(metric) && line.Points.Count > 0 && time > line.Points[^1].x ? line.Points[^1].y : 0);
            return new C3ChartSeries(name, color,
                times.Select(time => new Vector2(time, members.Sum(line => At(line, time)))).ToList());

            float RateAt(float time, bool after = false)
            {
                float rate = 0;
                foreach (C3ChartSeries line in members)
                    if (line.Points.Count > 0 && (!after || time < line.Points[^1].x))
                        rate += line.ValueAt(time) ?? 0;
                return rate;
            }
        }

        private static C3ChartSeries PlayerLine(C3StatisticsReport report, C3StatisticsPlayer player,
            C3StatisticsMetric metric, C3ResourceKind? resource, int windowSeconds, string name, Color color)
        {
            C3PlayerStatistics statistics = player.Statistics;
            C3ChartSeries line;
            if (metric == C3StatisticsMetric.GatheringRate)
            {
                float RateAt(float time) => (float)statistics.GatheringRate((double)time * report.TicksPerSecond,
                    (ulong)windowSeconds * report.TicksPerSecond, report.TicksPerSecond, resource);
                double last = statistics.History.Count == 0 ? 0 : report.Seconds(statistics.History[^1].Tick);
                var times = new SortedSet<float>();
                foreach (C3StatisticsPoint point in statistics.History)
                {
                    double time = report.Seconds(point.Tick);
                    times.Add((float)time);
                    // Either end of the rolling window can cross a sample.
                    if (time + windowSeconds < last) times.Add((float)(time + windowSeconds));
                }
                line = new C3ChartSeries(name, color, times.Select(time => new Vector2(time, RateAt(time))).ToList(), RateAt);
            }
            else
            {
                var points = statistics.History.Select(point => new Vector2((float)report.Seconds(point.Tick), metric switch
                {
                    C3StatisticsMetric.Gathered => resource is { } kind ? point.Counters.Gathered[kind] : point.Gathered,
                    C3StatisticsMetric.Stock => resource is { } kind ? point.Gauges.Stock[kind] : point.Gauges.Stock.Total,
                    _ => point[(C3StatisticsSeries)metric]
                })).ToList();
                line = new C3ChartSeries(name, color, points);
            }

            if (report.LeftSeconds(player) is not { } left) return line;
            line.FinishedAt = (float)left;
            bool surrendered = player.Statistics.Result == C3PlayerResult.Surrendered;
            line.FinishedStatus = surrendered ? report.Text.Key("ui.statistics.left", "left") :
                report.Text.Key("ui.statistics.defeated", "defeated");
            line.MarkEnd = left < report.EndSeconds - 1;
            return line;
        }

        private IEnumerable<C3StatisticsPlayer> Shown(C3StatisticsReport report) =>
            report.Players.Where(player => !screen.Selection.HiddenPlayers.Contains(player.Slot));

        internal static string TeamName(C3UiText text, int team) => text.Key("customgame.text.team", "Team") + " " + team;

        private C3TooltipContent HoverTooltip(IReadOnlyList<C3ChartSeries> lines, C3StatisticsMetric metric, float seconds)
        {
            var notes = new List<string> { Controls.C3Tooltip.Escape(Chart.Title) };
            if (lines.Count > 0)
                notes.Add(string.Join("\n", lines.Select(line => HoverLine(line, metric, seconds))));
            return new C3TooltipContent(new C3TooltipName(C3StatisticsReport.Clock(seconds)), notes: notes);
        }

        internal static string HoverLine(C3StatisticsReport report, C3StatisticsPlayer player, C3StatisticsMetric metric,
            float seconds) => HoverLine(PlayerLine(report, player, metric, null, 60, player.Name, player.LineColor), metric, seconds);

        private static string HoverLine(C3ChartSeries line, C3StatisticsMetric metric, float seconds)
        {
            (string amount, string status) = Value(line, metric, seconds);
            if (amount.Length > 0) amount = "<color=#FFAA00>" + amount + "</color>";
            if (status.Length > 0) status = C3StatisticsReport.Colored(status, new Color(0.67f, 0.67f, 0.67f));
            return C3StatisticsReport.Colored(line.Name, Color.Lerp(line.Color, Color.white, 0.45f)) + ": " +
                Join(amount, status);
        }

        // The pinned readout's plain value: no markup on the paper.
        private static string ValueText(C3ChartSeries line, C3StatisticsMetric metric, float seconds)
        {
            (string amount, string status) = Value(line, metric, seconds);
            return Join(amount, status);
        }

        private static string Join(string amount, string status) =>
            amount.Length > 0 && status.Length > 0 ? amount + " " + status :
            amount.Length == 0 && status.Length == 0 ? "—" : amount + status;

        // A line's amount at a time and, past its finish, why it ended.
        private static (string Amount, string Status) Value(C3ChartSeries line, C3StatisticsMetric metric, float seconds)
        {
            float? value = line.ValueAt(seconds);
            bool finished = seconds >= (line.FinishedAt ?? float.PositiveInfinity);
            if (finished && (metric != C3StatisticsMetric.GatheringRate || seconds > line.FinishedAt))
                value = Cumulative(metric) && line.Points.Count > 0 ? value ?? line.Points[^1].y : null;
            string amount = value is { } shown ? FormatValue(metric, (long)Math.Round(shown)) : string.Empty;
            return (amount, finished ? line.FinishedStatus ?? string.Empty : string.Empty);
        }

        private static string FormatValue(C3StatisticsMetric metric, long value) => metric == C3StatisticsMetric.Score
            ? C3HudScore.Format(value) : C3StatisticsReport.Number(value);

        private static bool Cumulative(C3StatisticsMetric metric) =>
            metric is C3StatisticsMetric.Gathered or C3StatisticsMetric.Kills or C3StatisticsMetric.Losses;
    }

    internal static class C3StatisticsTooltips
    {
        public static C3TooltipContent Upgrade(C3StatisticsReport report, C3StatisticsPlayer player,
            C3StatisticsUpgrade upgrade)
        {
            if (!report.Catalogs.Research.TryGet(upgrade.Research, out C3Research? research))
                return C3TooltipContent.Text(upgrade.Research.ResearchSid.ToString());
            var costs = research.Costs.Select(cost =>
                new C3TooltipCost(C3StatisticsReport.ResourceName(report.Text, cost.Kind), C3StatisticsReport.Number(cost.Amount))).ToList();
            string building = report.Text.UnitName(upgrade.Host.ObjectSid.ToString());
            string researched = report.Text.Key("ui.statistics.researched_at", "Researched at %time%")
                .Replace("%time%", "<color=#FFAA00>" + C3StatisticsReport.Clock(report.Seconds(upgrade.Tick)) + "</color>");
            return new C3TooltipContent(report.Text.ResearchTitle(research), costs: costs,
                description: report.Text.TooltipDescription(upgrade.Research.ResearchSid.ToString()),
                notes: new[]
                {
                    researched + "\n" + C3StatisticsReport.Colored(player.Name, player.TextColor) + " (" +
                    Controls.C3Tooltip.Escape(building) + ")"
                });
        }
    }
}
