// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    // In the order of the root tab bar.
    // ResourceGraph shows one country's six resources, ResourcesByCountry the
    // countries' one resource or total.
    public enum C3StatisticsTab { Overview, Scoreboard, Resources, ResourceGraph, ResourcesByCountry, Army }

    public enum C3StatisticsMetric { Population, Score, Army, Gathered, Stock, Kills, Losses, Peasants, Buildings, GatheringRate }

    [Flags]
    public enum C3StatisticsUpgradeFilter { Key = 1, Mines = 2, Units = 4, All = 8 }

    // A tab's subject: a player, a team's sum, or, where the tab offers it,
    // every player.
    public sealed class C3StatisticsSubject
    {
        public uint Player;
        public int? Team;
        public bool All;
    }

    // What the screen remembers while it is open: the tab, each tab's picked
    // player or team, and the graph panel's choices.
    public sealed class C3StatisticsSelection
    {
        public C3StatisticsTab Tab = C3StatisticsTab.Overview;
        // Army and Resources each keep their own pick; Resources opens on
        // every player.
        public readonly C3StatisticsSubject Army = new();
        public readonly C3StatisticsSubject Resources = new() { All = true };
        public bool IncludePeasants = true;
        public C3StatisticsMetric Metric = C3StatisticsMetric.Population;
        public readonly HashSet<uint> HiddenPlayers = new();
        // One line per team instead of one per player.
        public bool CompareTeams;
        public C3ResourceKind? TimelineResource;
        public readonly HashSet<C3ResourceKind?> HiddenResources = new() { null };
        public int TimelineSubject;
        // The time pinned on the timelines, shared by both timeline tabs.
        public float? PinnedSeconds;
        // A minute: the rate per minute reads as what was gathered in the
        // last minute.
        public int GatheringWindowSeconds = 60;
        public C3StatisticsUpgradeFilter UpgradeFilter = C3StatisticsUpgradeFilter.Key;
        public Vector2? TimeRange;
        // The scoreboard's sort column; null sorts by team then score.
        public string? SortColumn;
        // The Resources table's picked row, None for no pick.
        public C3ResourceStatistic EconomyRow = C3ResourceStatistic.None;
        // The resource graphs' own metric.
        public C3StatisticsMetric ResourceGraphMetric = C3StatisticsMetric.Gathered;
    }

    // The match statistics: a modal over the match (or Load Game) with five
    // tabs. It reads the report it is given on a timer and refreshes the open
    // tab when the report's revision changes.
    public sealed class C3StatisticsScreen : VisualElement
    {
        private readonly Func<C3StatisticsReport?> read;
        private readonly Label result;
        private readonly Label matchInfo;
        private readonly VisualElement page;
        private readonly VisualElement pageControls;
        private readonly Dictionary<C3StatisticsTab, C3Button> tabs = new();
        private readonly Dictionary<C3StatisticsTab, C3StatisticsPage> pages = new();
        private C3StatisticsReport? report;
        private uint? revision;

        // watchHint: why Watch replay is off; null turns it on.
        public C3StatisticsScreen(C3UiText text, Func<C3StatisticsReport?> read, bool saveReplay, bool exitToMenu = true,
            string? watchHint = null)
        {
            Text = text;
            this.read = read;
            name = "match-statistics";
            AddToClassList("c3-statistics");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Statistics")
                ?? throw new InvalidOperationException("C3Statistics.uss is missing."));
            (Resources.Load<VisualTreeAsset>("C3Statistics")
                ?? throw new InvalidOperationException("C3Statistics.uxml is missing.")).CloneTree(this);
            Modal = this.Q<C3Modal>("statistics-modal");
            Modal.DismissRequested += () => ReturnRequested?.Invoke();
            result = this.Q<Label>("result");
            matchInfo = this.Q<Label>("match-info");
            page = this.Q("page");
            Tooltip = new C3Tooltip();
            Tooltip.AddToClassList("c3-tooltip-wrap-notes");
            pageControls = this.Q("page-controls");
            Step("previous", -1);
            Step("next", 1);

            foreach ((C3StatisticsTab tab, string key, string fallback) in new[]
            {
                (C3StatisticsTab.Overview, "ui.statistics.chart", "Chart"),
                (C3StatisticsTab.Scoreboard, "ui.statistics.scoreboard", "Scoreboard"),
                (C3StatisticsTab.Resources, "ui.statistics.resources", "Resources"),
                (C3StatisticsTab.ResourceGraph, "ui.statistics.resource_graph", "Resource graph"),
                (C3StatisticsTab.ResourcesByCountry, "ui.statistics.resources_by_country", "Resources by player"),
                (C3StatisticsTab.Army, "ui.statistics.army", "Army")
            })
            {
                C3Button button = this.Q<C3Button>(TabName(tab));
                button.SetCaptionKey(key, fallback);
                C3StatisticsTab target = tab;
                button.clicked += () => ShowTab(target);
                tabs.Add(tab, button);
            }

            var exit = this.Q<C3Button>("exit");
            exit.SetCaptionKey("endgamestatistics.exittomenu", "Exit to Menu");
            exit.clicked += () => ExitRequested?.Invoke();
            exit.style.display = exitToMenu ? DisplayStyle.Flex : DisplayStyle.None;
            var save = this.Q<C3Button>("save-replay");
            save.SetCaptionKey("endgamestatistics.savereplay", "Save replay");
            save.clicked += () => SaveReplayRequested?.Invoke();
            save.SetEnabled(saveReplay);
            var watch = this.Q<C3Button>("watch-replay");
            watch.SetCaptionKey("ui.statistics.watch_replay", "Watch replay");
            watch.clicked += () => WatchReplayRequested?.Invoke();
            watch.SetEnabled(watchHint == null);
            if (watchHint != null)
            {
                // A disabled button gets no pointer events; its wrapper shows why.
                var watchHolder = new VisualElement();
                watch.parent.Insert(watch.parent.IndexOf(watch), watchHolder);
                watchHolder.Add(watch);
                Tooltip.Bind(watchHolder, () => C3TooltipContent.Text(watchHint));
            }
            var back = this.Q<C3Button>("return");
            // Without a match behind it (Load Game) there is no game to return to.
            if (exitToMenu) back.SetCaptionKey("ui.statistics.return", "Return to game");
            else back.SetCaptionKey("ui.lobby.btn.back", "Back");
            back.clicked += () => ReturnRequested?.Invoke();

            // Only Enter's submit: a submit without it activates the control.
            RegisterCallback<NavigationSubmitEvent>(evt =>
            {
                if (UnityEngine.InputSystem.Keyboard.current is { } keyboard &&
                    (keyboard.enterKey.isPressed || keyboard.numpadEnterKey.isPressed))
                    SwallowEnter(evt);
            }, TrickleDown.TrickleDown);
            RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is KeyCode.Return or KeyCode.KeypadEnter) SwallowEnter(evt);
            }, TrickleDown.TrickleDown);

            schedule.Execute(Refresh).Every(1000);
            ShowTab(C3StatisticsTab.Overview);
        }

        // Enter over Statistics only opens the chat: a clicked
        // tab, filter or button keeps the focus, and its submit would toggle it.
        // A field or an open list keeps its keys.
        private static void SwallowEnter(EventBase evt)
        {
            if (evt.target is not VisualElement target || C3Select.ListHasFocus(target) ||
                target is TextField || target.GetFirstAncestorOfType<TextField>() != null)
                return;
            evt.StopImmediatePropagation();
            target.focusController?.IgnoreEvent(evt);
        }

        internal static string TabName(C3StatisticsTab tab) => tab switch
        {
            C3StatisticsTab.Overview => "tab-overview",
            C3StatisticsTab.Scoreboard => "tab-scoreboard",
            C3StatisticsTab.Resources => "tab-resources",
            C3StatisticsTab.ResourceGraph => "tab-resource-graph",
            C3StatisticsTab.ResourcesByCountry => "tab-resources-by-country",
            C3StatisticsTab.Army => "tab-army",
            _ => throw new ArgumentOutOfRangeException(nameof(tab))
        };

        private void Step(string name, int direction)
        {
            var button = this.Q<C3Button>(name);
            button.clicked += () => ShowTab((C3StatisticsTab)(((int)Selection.Tab + direction + tabs.Count) % tabs.Count));
        }

        internal C3UiText Text { get; }
        public C3Modal Modal { get; }
        public C3Tooltip Tooltip { get; }
        public C3StatisticsSelection Selection { get; } = new();
        public C3StatisticsReport? Report => report;
        // The open tab's chart, when it has one.
        internal C3StatisticsChart? Chart => Timeline(Selection.Tab) ? page.Q<C3StatisticsChart>() : null;

        private static bool Timeline(C3StatisticsTab tab) =>
            tab is C3StatisticsTab.Overview or C3StatisticsTab.ResourceGraph or C3StatisticsTab.ResourcesByCountry;
        public event Action? ReturnRequested;
        public event Action? ExitRequested;
        public event Action? SaveReplayRequested;
        public event Action? WatchReplayRequested;

        public void ShowTab(C3StatisticsTab tab)
        {
            Selection.Tab = tab;
            foreach (var button in tabs) button.Value.Checked = button.Key == tab;
            Tooltip.Hide();
            page.Clear();
            if (!pages.TryGetValue(tab, out C3StatisticsPage? shown))
            {
                shown = tab switch
                {
                    C3StatisticsTab.Overview => new C3StatisticsGraphPage(this, resources: false),
                    C3StatisticsTab.Army => new C3StatisticsArmyPage(this),
                    C3StatisticsTab.Resources => new C3StatisticsEconomyPage(this),
                    C3StatisticsTab.ResourceGraph => new C3StatisticsGraphPage(this, resources: true, byResource: true),
                    C3StatisticsTab.ResourcesByCountry => new C3StatisticsGraphPage(this, resources: true, byResource: false),
                    C3StatisticsTab.Scoreboard => new C3StatisticsScoreboardPage(this),
                    _ => throw new ArgumentOutOfRangeException(nameof(tab))
                };
                pages.Add(tab, shown);
            }
            pageControls.Clear();
            pageControls.Add(shown.Header);
            page.Add(shown.Root);
            revision = null;
            Refresh();
        }

        // Rebuilds the open tab from the latest report.
        public void Invalidate()
        {
            revision = null;
            Refresh();
        }

        public void Refresh()
        {
            bool timeline = Timeline(Selection.Tab);
            page.EnableInClassList("c3-statistics-details", !timeline);
            C3StatisticsReport? next = read();
            if (next == null || next.Revision == revision) return;
            revision = next.Revision;
            report = next;
            ShowHeader(next);
            C3StatisticsPlayer? local = null;
            foreach (C3StatisticsPlayer player in next.Players)
                if (player.Local && !next.Viewer) local = player;
            uint fallback = (local ?? (next.Players.Count > 0 ? next.Players[0] : null))?.Slot ?? 0;
            foreach (C3StatisticsSubject subject in new[] { Selection.Army, Selection.Resources })
                if (!subject.Team.HasValue && !ContainsPlayer(next, subject.Player)) subject.Player = fallback;
            pages[Selection.Tab].Show(next);
        }

        private static bool ContainsPlayer(C3StatisticsReport report, uint slot)
        {
            foreach (C3StatisticsPlayer player in report.Players)
                if (player.Slot == slot) return true;
            return false;
        }

        private void ShowHeader(C3StatisticsReport shown)
        {
            result.RemoveFromClassList("c3-statistics-good");
            result.RemoveFromClassList("c3-statistics-bad");
            switch (shown.Outcome)
            {
                case C3PlayerResult.Victorious:
                    result.text = Text.Key("ui.match.victory", "Victory");
                    result.AddToClassList("c3-statistics-good");
                    break;
                case C3PlayerResult.Defeated or C3PlayerResult.Surrendered:
                    result.text = Text.Key("ui.match.defeat", "Defeat");
                    result.AddToClassList("c3-statistics-bad");
                    break;
                default:
                    result.text = Text.Key("endgamestatistics.header", "Statistics");
                    break;
            }
            ShowClock(shown);
            matchInfo.tooltip = shown.Date?.ToLocalTime().ToString("dd.MM.yyyy") ?? string.Empty;
        }

        internal void ShowClock(C3StatisticsReport shown)
        {
            string clock = Chart != null && Selection.TimeRange is { } range
                ? C3StatisticsReport.Clock(range.x) + " – " + C3StatisticsReport.Clock(range.y)
                : C3StatisticsReport.Clock(shown.EndSeconds);
            matchInfo.text = "·  " + shown.Mode.Replace(" vs ", "v") + "  ·  " + clock;
        }

        internal string MetricName(C3StatisticsMetric metric) => metric switch
        {
            C3StatisticsMetric.Population => Text.Key("ui.statistics.metric.population", "Population"),
            C3StatisticsMetric.Score => Text.Key("ui.statistics.metric.score", "Score"),
            C3StatisticsMetric.Army => Text.Key("ui.statistics.metric.army", "Army"),
            C3StatisticsMetric.Gathered => Text.Key("ui.statistics.metric.gathered", "Resources gathered"),
            C3StatisticsMetric.Stock => Text.Key("ui.statistics.metric.stock", "Resources in stock"),
            C3StatisticsMetric.Kills => Text.Key("ui.statistics.metric.kills", "Kills"),
            C3StatisticsMetric.Losses => Text.Key("ui.statistics.metric.losses", "Losses"),
            C3StatisticsMetric.Peasants => Text.Key("ui.statistics.metric.peasants", "Peasants"),
            C3StatisticsMetric.Buildings => Text.Key("ui.statistics.buildings", "Buildings"),
            C3StatisticsMetric.GatheringRate => Text.Key("ui.statistics.metric.rate", "Gathering rate / min"),
            _ => throw new ArgumentOutOfRangeException(nameof(metric))
        };
    }

    internal abstract class C3StatisticsPage
    {
        protected C3StatisticsPage(C3StatisticsScreen screen)
        {
            Screen = screen;
            Root = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Panel, Grow = 1 };
            Root.style.height = Length.Percent(100);
            Root.style.minHeight = 0;
        }

        protected C3StatisticsScreen Screen { get; }
        public C3Flex Root { get; }
        public C3Flex Header { get; } = C3StatisticsParts.Row();
        public abstract void Show(C3StatisticsReport report);
    }
}
