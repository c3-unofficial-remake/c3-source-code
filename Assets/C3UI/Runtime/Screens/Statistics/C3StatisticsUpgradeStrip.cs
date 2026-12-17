// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3UI.Assets;
using C3UI.Controls;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    internal sealed class C3StatisticsUpgradeStrip
    {
        private readonly C3StatisticsScreen screen;
        private readonly C3StatisticsChart chart;
        private readonly C3ScrollView timeline;
        private readonly Dictionary<C3StatisticsUpgradeFilter, C3Button> filters = new();
        private float iconSize;
        private float? pinned;
        private readonly List<Track> tracks = new();

        private sealed class Track
        {
            public Track(C3StatisticsReport report, C3StatisticsPlayer player, VisualElement lane, VisualElement guide,
                VisualElement pin, IReadOnlyList<C3StatisticsUpgrade> upgrades)
            {
                Report = report;
                Player = player;
                Lane = lane;
                Guide = guide;
                Pin = pin;
                Upgrades = upgrades;
            }

            public C3StatisticsReport Report { get; }
            public C3StatisticsPlayer Player { get; }
            public VisualElement Lane { get; }
            public VisualElement Guide { get; }
            public VisualElement Pin { get; }
            public IReadOnlyList<C3StatisticsUpgrade> Upgrades { get; }
        }

        public C3StatisticsUpgradeStrip(C3StatisticsScreen screen, C3StatisticsChart chart)
        {
            this.screen = screen;
            this.chart = chart;
            var text = screen.Text;
            Root.AddToClassList("c3-statistics-upgrade-strip");
            timeline = new C3ScrollView
            {
                name = "statistics-chart-players",
                Skin = false,
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Auto
            };
            timeline.style.flexGrow = 1;
            timeline.style.minHeight = 0;
            timeline.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => SizeRows());
            Root.Add(timeline);
            AddFilter(C3StatisticsUpgradeFilter.Key, text.Key("ui.statistics.filter_key", "Key upgrades"));
            AddFilter(C3StatisticsUpgradeFilter.Mines, text.Key("ui.statistics.filter_mines", "Mine upgrades"));
            AddFilter(C3StatisticsUpgradeFilter.Units, text.Key("ui.statistics.filter_units", "Unit upgrades"));
            AddFilter(C3StatisticsUpgradeFilter.All, text.Key("ui.statistics.all", "All"));
            chart.Hovered += ShowGuide;
            chart.PinShown += seconds =>
            {
                pinned = seconds;
                foreach (Track track in tracks) PlacePin(track);
            };

            void AddFilter(C3StatisticsUpgradeFilter filter, string label)
            {
                var button = C3StatisticsParts.Link(label);
                button.clicked += () =>
                {
                    C3StatisticsUpgradeFilter previous = screen.Selection.UpgradeFilter;
                    if (filter == C3StatisticsUpgradeFilter.All)
                        screen.Selection.UpgradeFilter = !button.Checked ? filter : C3StatisticsUpgradeFilter.Key;
                    else
                    {
                        if (previous == C3StatisticsUpgradeFilter.All)
                            previous = C3StatisticsUpgradeFilter.Key | C3StatisticsUpgradeFilter.Mines | C3StatisticsUpgradeFilter.Units;
                        screen.Selection.UpgradeFilter = !button.Checked ? previous | filter : previous & ~filter;
                    }
                    screen.Invalidate();
                };
                filters.Add(filter, button);
                Filters.Add(button);
            }
        }

        public C3Flex Root { get; } = new();
        // The filters, which the chart's toolbar shows.
        public C3Flex Filters { get; } = C3StatisticsParts.Row("c3-statistics-upgrade-filters");

        public void Show(C3StatisticsReport report, int? resourceSubject)
        {
            var selection = screen.Selection;
            var filter = selection.UpgradeFilter;
            foreach (var pair in filters)
                pair.Value.Checked = filter == C3StatisticsUpgradeFilter.All || (filter & pair.Key) != 0;
            float scroll = timeline.scrollOffset.y;
            iconSize = report.Players.Count <= 4 ? 42 : 28;
            tracks.Clear();
            timeline.Clear();
            foreach (C3StatisticsPlayer player in report.Players)
            {
                var row = C3StatisticsParts.Row("c3-statistics-timeline-row");
                var upgrades = report.Upgrades(player, filter);
                bool team = report.Teams && selection.CompareTeams && player.Team != 0;
                bool hidden = resourceSubject.HasValue
                    ? resourceSubject != (int)player.Slot && (player.Team == 0 || resourceSubject != -player.Team)
                    : selection.HiddenPlayers.Contains(player.Slot);
                row.EnableInClassList("c3-statistics-hidden", hidden);
                string heading = team ? C3StatisticsGraph.TeamName(screen.Text, player.Team) + " · " : string.Empty;
                Color color = team
                    ? report.Players.FirstOrDefault(member => member.Team == player.Team &&
                        (resourceSubject.HasValue || !selection.HiddenPlayers.Contains(member.Slot)))?.LineColor ?? player.LineColor
                    : player.LineColor;
                var label = C3StatisticsParts.Link(player.Name, color);
                label.AddToClassList("c3-statistics-timeline-country");
                // An upgrade at the very start extends half its width before the first tick.
                label.style.width = C3StatisticsChart.Left - iconSize / 2 - (float)C3Space.Tight;
                label.tooltip = heading + player.Name + " · " +
                    screen.Text.Key("ui.statistics.upgrades_researched", "Upgrades researched") + " " + upgrades.Count;
                // In the six-resource chart a track picks the subject. Keep the
                // other countries in place so their upgrade times stay comparable.
                label.clicked += () =>
                {
                    if (resourceSubject.HasValue) selection.TimelineSubject = (int)player.Slot;
                    else if (!selection.HiddenPlayers.Add(player.Slot)) selection.HiddenPlayers.Remove(player.Slot);
                    screen.Invalidate();
                };
                row.Add(label);
                var lane = new VisualElement();
                lane.AddToClassList("c3-statistics-timeline-track");
                row.Add(lane);
                var guide = new VisualElement { pickingMode = PickingMode.Ignore };
                guide.AddToClassList("c3-statistics-guide");
                guide.style.display = DisplayStyle.None;
                lane.Add(guide);
                var pin = new VisualElement { pickingMode = PickingMode.Ignore };
                pin.AddToClassList("c3-statistics-pin-guide");
                lane.Add(pin);
                var track = new Track(report, player, lane, guide, pin, upgrades);
                PlacePin(track);
                lane.RegisterCallback<GeometryChangedEvent>(_ => Place(track));
                lane.RegisterCallback<PointerMoveEvent>(evt =>
                {
                    if (evt.target == lane) chart.SetGuide(chart.SecondsAt(chart.WorldToLocal(evt.position).x));
                });
                lane.RegisterCallback<PointerLeaveEvent>(_ => chart.SetGuide(null));
                tracks.Add(track);
                timeline.Add(row);
            }
            SizeRows();
            timeline.schedule.Execute(() => timeline.scrollOffset = new Vector2(0, scroll));
        }

        private void SizeRows()
        {
            if (tracks.Count == 0) return;
            float height = timeline.contentViewport.contentRect.height;
            if (!float.IsFinite(height)) return;
            float minimum = iconSize + (float)C3Space.Tight;
            int visible = Mathf.Clamp(Mathf.FloorToInt(height / minimum), 1, tracks.Count);
            float rowHeight = Mathf.Max(minimum, height / visible);
            foreach (Track track in tracks) track.Lane.parent.style.height = rowHeight;
        }

        public void Place()
        {
            foreach (Track track in tracks) Place(track);
            ShowGuide(null);
        }

        private float LaneX(Track track, float seconds) =>
            track.Lane.WorldToLocal(chart.LocalToWorld(new Vector2(chart.X(seconds), 0))).x;

        private void Place(Track track)
        {
            if (float.IsNaN(track.Lane.contentRect.width) || track.Lane.contentRect.width <= 0) return;
            for (int index = track.Lane.childCount - 1; index >= 0; index--)
                if (track.Lane[index] != track.Guide && track.Lane[index] != track.Pin) track.Lane.RemoveAt(index);
            PlacePin(track);
            C3UiAssetCatalog? icons = screen.GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider?.Catalog;
            var visible = track.Upgrades.Where(u => chart.Contains((float)track.Report.Seconds(u.Tick))).ToArray();
            float[] centers = visible.Select(u => LaneX(track, (float)track.Report.Seconds(u.Tick))).ToArray();
            Spread(centers, LaneX(track, chart.Range.x), LaneX(track, chart.Range.y), iconSize);
            for (int i = 0; i < visible.Length; i++)
            {
                float x = centers[i];
                var icon = new UpgradeIcon
                {
                    Source = icons?.ResolveResearchIcon(visible[i].Research.ResearchSid.ToString()) ?? string.Empty,
                    BackgroundSize = C3BackgroundSize.Contain,
                    pickingMode = PickingMode.Position,
                    HitLeft = i == 0 ? 0 : (iconSize + centers[i - 1] - x) / 2,
                    HitRight = i + 1 == centers.Length ? iconSize : (iconSize + centers[i + 1] - x) / 2
                };
                AddMarker(track, icon, x, visible[i]);
            }
            if (track.Report.LeftSeconds(track.Player) is { } finished && chart.Contains((float)finished))
            {
                var marker = new C3Image { Source = "hud-material://icons.kills", pickingMode = PickingMode.Ignore };
                marker.AddToClassList("c3-statistics-finish-marker");
                marker.style.left = LaneX(track, (float)finished);
                marker.style.top = Length.Percent(50);
                track.Lane.Add(marker);
            }
        }

        // Leave a sliver of simultaneous icons exposed. The guide and tooltip
        // still use the recorded time, even when several events share a tick.
        internal static void Spread(float[] centers, float left, float right, float size)
        {
            const float step = 6;
            for (int first = 0; first < centers.Length;)
            {
                int last = first;
                while (last + 1 < centers.Length && centers[last + 1] - centers[last] < step) last++;
                if (last > first)
                {
                    float extra = Mathf.Min(size / 2, step * (last - first) - (centers[last] - centers[first]));
                    float min = first == 0 ? left : centers[first - 1] + step / 2;
                    float max = last + 1 == centers.Length ? right : centers[last + 1] - step / 2;
                    float width = Mathf.Min(max - min, centers[last] - centers[first] + extra);
                    float start = Mathf.Clamp((centers[first] + centers[last] - width) / 2, min, max - width);
                    for (int i = first; i <= last; i++)
                        centers[i] = Mathf.Lerp(start, start + width, (float)(i - first) / (last - first));
                }
                first = last + 1;
            }
        }

        // Divide the shared area at the midpoint. Raising the hovered icon
        // must not steal its neighbours' pointer targets.
        private sealed class UpgradeIcon : C3Image
        {
            internal float HitLeft, HitRight;

            public override bool ContainsPoint(Vector2 point) =>
                point.x >= HitLeft && point.x < HitRight && base.ContainsPoint(point);
        }

        private void AddMarker(Track track, C3Image icon, float x, C3StatisticsUpgrade upgrade)
        {
            icon.AddToClassList("c3-statistics-upgrade");
            icon.style.width = iconSize;
            icon.style.height = iconSize;
            icon.style.top = Mathf.Floor((track.Lane.contentRect.height - iconSize) / 2);
            icon.style.left = x - iconSize / 2;
            var frame = new VisualElement { pickingMode = PickingMode.Ignore };
            frame.AddToClassList("c3-statistics-upgrade-frame");
            icon.Add(frame);
            if (track.Report.Catalogs.Research.TryGet(upgrade.Research, out C3Research? research) && research.Level > 1)
            {
                var level = new C3Image
                {
                    Source = "hud-material://icons.num.small." + research.Level,
                    pickingMode = PickingMode.Ignore
                };
                level.AddToClassList("c3-statistics-upgrade-level");
                icon.Add(level);
            }
            screen.Tooltip.Bind(icon, () => C3StatisticsTooltips.Upgrade(track.Report, track.Player, upgrade));
            icon.RegisterCallback<PointerEnterEvent>(_ =>
            {
                icon.BringToFront();
                chart.SetGuide((float)track.Report.Seconds(upgrade.Tick));
            });
            icon.RegisterCallback<PointerLeaveEvent>(_ => chart.SetGuide(null));
            track.Lane.Add(icon);
        }

        private void PlacePin(Track track)
        {
            bool shown = pinned.HasValue && !float.IsNaN(track.Lane.contentRect.width) && track.Lane.contentRect.width > 0;
            track.Pin.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            if (shown) track.Pin.style.left = LaneX(track, pinned!.Value);
        }

        private void ShowGuide(float? seconds)
        {
            foreach (Track track in tracks)
            {
                track.Guide.style.display = seconds.HasValue ? DisplayStyle.Flex : DisplayStyle.None;
                if (seconds.HasValue) track.Guide.style.left = LaneX(track, seconds.Value);
            }
        }
    }
}
