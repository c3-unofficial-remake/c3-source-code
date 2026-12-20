// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Screens.UnitControl;
using C3Objects;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    [UxmlElement]
    public partial class C3MinimapControl : VisualElement
    {
        private readonly C3Image content;
        private readonly Label status;
        private readonly Label fps;
        private readonly Label ping;
        private readonly VisualElement tick = new() { name = "minimap-tick", pickingMode = PickingMode.Ignore };
        private readonly Label peace;
        private readonly Label timeLeft;
        private readonly VisualElement players;
        private readonly VisualElement header;
        private readonly VisualElement unteamed = new() { pickingMode = PickingMode.Ignore };

        public C3MinimapControl()
        {
            AddToClassList("c3-minimap-area");
            pickingMode = PickingMode.Ignore;
            // The readouts over the map never take a click from the world under them.
            header = new VisualElement { pickingMode = PickingMode.Ignore };
            header.AddToClassList("c3-minimap-header");
            players = new VisualElement { pickingMode = PickingMode.Ignore };
            players.AddToClassList("c3-minimap-players");
            header.Add(players);
            unteamed.AddToClassList("c3-minimap-unteamed");
            // The chat's /fps and /ping readouts follow the game time on its line.
            var statusRow = new C3Flex { Direction = C3FlexDirection.Row, pickingMode = PickingMode.Ignore };
            status = StatusLabel("minimap-time");
            fps = StatusLabel("minimap-fps");
            ping = StatusLabel("minimap-ping");
            statusRow.Add(status);
            statusRow.Add(fps);
            statusRow.Add(ping);
            header.Add(statusRow);
            for (int row = 0; row < 7; row++) tick.Add(StatusLabel("minimap-tick-" + row));
            header.Add(tick);
            peace = new Label { name = "minimap-peace", pickingMode = PickingMode.Ignore };
            peace.AddToClassList("c3-minimap-status");
            header.Add(peace);
            timeLeft = new Label { name = "minimap-time-left", pickingMode = PickingMode.Ignore };
            timeLeft.AddToClassList("c3-minimap-status");
            header.Add(timeLeft);
            Add(header);

            var frame = new C3Image
            {
                Source = "hud-material://minimap.background",
                BackgroundSize = C3BackgroundSize.Native
            };
            frame.AddToClassList("c3-minimap-frame");
            content = new C3Image();
            content.style.display = DisplayStyle.None;
            content.AddToClassList("c3-fill");
            // As in the original, strips in the player's key colour edge the map.
            ownColor.AddToClassList("c3-minimap-own-color");
            frame.Add(ownColor);
            MapSurface = new VisualElement { pickingMode = PickingMode.Ignore };
            MapSurface.AddToClassList("c3-minimap-content");
            MapSurface.Add(content);
            frame.Add(MapSurface);
            Add(frame);
            UpdateHeaderLayout();
        }

        public VisualElement MapSurface { get; }

        private readonly VisualElement ownColor = new() { pickingMode = PickingMode.Ignore };

        // The key colour of the country this client plays; none for a spectator.
        public Color? OwnColor
        {
            set
            {
                ownColor.style.display = value.HasValue ? DisplayStyle.Flex : DisplayStyle.None;
                if (value is { } color) ownColor.style.borderLeftColor = ownColor.style.borderRightColor =
                    ownColor.style.borderTopColor = ownColor.style.borderBottomColor = color;
            }
        }

        public bool Winter
        {
            get => ClassListContains("c3-minimap-winter");
            set => EnableInClassList("c3-minimap-winter", value);
        }
        public string Status
        {
            get => status.text;
            set
            {
                status.text = value;
                UpdateHeaderLayout();
            }
        }

        // Null hides a readout; a shown one follows the game time after a bullet.
        public void SetReadouts(string? framesPerSecond, string? roundTrip, string? tickStatistics = null)
        {
            fps.text = framesPerSecond == null ? string.Empty : ReadoutSeparator + framesPerSecond;
            ping.text = roundTrip == null ? string.Empty : ReadoutSeparator + roundTrip;
            string[] rows = tickStatistics?.Split('\n') ?? Array.Empty<string>();
            for (int row = 0; row < tick.childCount; row++)
            {
                var label = (Label)tick[row];
                label.text = row < rows.Length ? rows[row] : string.Empty;
                ShowWhenSet(label);
            }
            tick.style.display = tickStatistics == null ? DisplayStyle.None : DisplayStyle.Flex;
            UpdateHeaderLayout();
        }

        // No-break spaces: a label drops a leading plain space.
        internal const string ReadoutSeparator = " · ";

        private static Label StatusLabel(string name)
        {
            var label = new Label { name = name, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-minimap-status");
            return label;
        }

        // palette: the match's own player colours; the menu's when null.
        public void SetPlayers(C3Runtime.C3Process process, IReadOnlyList<C3MinimapPlayer> entries,
            IReadOnlyList<Color>? palette = null, IReadOnlyList<string>? paletteNames = null)
        {
            ClearPlayers();
            bool extendedKeyColors = GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider?.Catalog.HasExtendedKeyColors == true;
            var ordered = entries.OrderBy(player => player.Slot).ToArray();
            var teams = ordered.Where(player => player.Team != 0).GroupBy(player => player.Team)
                .Where(group => group.Count() > 1).OrderBy(group => group.Key).ToArray();
            var grouped = teams.Select(group => group.Key).ToHashSet();
            foreach (var team in teams)
            {
                var members = team.ToArray();
                var group = new VisualElement { pickingMode = PickingMode.Ignore };
                group.AddToClassList("c3-minimap-team");
                decimal total = 0;
                bool scored = true;
                foreach (var member in members)
                {
                    if (member.Score is { } score) total += score;
                    else scored = false;
                }
                var value = new Label(scored ? C3HudScore.Format(total / members.Length) : string.Empty)
                    { pickingMode = PickingMode.Ignore };
                value.AddToClassList("c3-minimap-team-score");
                group.Add(value);
                group.Add(new TeamBracket(palette != null
                    ? C3PlayerColors.In(palette, members[0].ColorIndex - 1)
                    : C3PlayerColors.Of(process, members[0].ColorIndex - 1)));
                var rows = new VisualElement { pickingMode = PickingMode.Ignore };
                rows.AddToClassList("c3-minimap-team-rows");
                foreach (var player in members) AddPlayer(rows, player, process, extendedKeyColors, palette, paletteNames);
                group.Add(rows);
                players.Add(group);
            }
            foreach (var player in ordered)
                if (!grouped.Contains(player.Team)) AddPlayer(unteamed, player, process, extendedKeyColors, palette, paletteNames);
            players.Add(unteamed);
            players.EnableInClassList("c3-minimap-players-compact", ordered.Length > 8);
            UpdateHeaderLayout();
        }

        private static void AddPlayer(VisualElement parent, C3MinimapPlayer player, C3Runtime.C3Process process, bool extendedKeyColors,
            IReadOnlyList<Color>? palette, IReadOnlyList<string>? paletteNames) =>
            parent.Add(PlayerRow(player, process, C3UiText.Of(parent), extendedKeyColors, palette, paletteNames));

        // A player's line of the score list: colour, name, bot and score.
        public static VisualElement PlayerRow(C3MinimapPlayer player, C3Runtime.C3Process? process = null, C3UiText? text = null,
            bool extendedKeyColors = false, IReadOnlyList<Color>? palette = null, IReadOnlyList<string>? paletteNames = null)
        {
            var row = new VisualElement { pickingMode = PickingMode.Ignore };
            row.AddToClassList("c3-minimap-player");
            // A dropped player still plays: a red name, not grey, tells it
            // apart. An AI country whose bot does not run stays grey.
            row.EnableInClassList("c3-player-inactive", player.Defeated || player.Disconnected && player.Bot != null);
            row.EnableInClassList("c3-player-dropped", player.Disconnected && !player.Defeated && player.Bot == null);
            // Solid dark border rather than icons.keycolor.16, which 16-player mods repurpose for player 16 (white).
            var swatch = new VisualElement();
            // The match's own names: the menu's may need another load.
            if (paletteNames != null) swatch.tooltip = C3UiText.PlayerColorOf(text, paletteNames, player.ColorIndex - 1);
            else if (process != null) swatch.tooltip = C3UiText.PlayerColorOf(text, process, player.ColorIndex - 1);
            swatch.style.backgroundColor = (Color)new Color32(16, 16, 16, 255);
            swatch.AddToClassList("c3-player-swatch");
            swatch.EnableInClassList("c3-player-defeated", player.Defeated);
            swatch.EnableInClassList("c3-player-host", player.Host);
            var color = new C3Image { pickingMode = PickingMode.Ignore };
            bool useSwatchArt = player.ColorIndex <= 14 || process == null || extendedKeyColors;
            if (useSwatchArt)
            {
                color.Source = "hud-material://icons.keycolor." + player.ColorIndex;
            }
            else
            {
                color.style.backgroundColor = palette != null
                    ? C3PlayerColors.In(palette, player.ColorIndex - 1)
                    : C3PlayerColors.Of(process!, player.ColorIndex - 1);
            }
            color.AddToClassList("c3-player-color");
            swatch.Add(color);
            row.Add(swatch);
            var label = new Label(player.Name) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-player-name");
            row.Add(label);
            if (player.Bot != null && !string.Equals(player.Bot, player.Name, StringComparison.OrdinalIgnoreCase))
            {
                var bot = new Label(player.Bot) { enableRichText = false, pickingMode = PickingMode.Ignore };
                bot.AddToClassList("c3-player-bot");
                row.Add(bot);
            }
            if (player.Score is { } score)
            {
                var value = new Label(" : " + C3HudScore.Format(score)) { pickingMode = PickingMode.Ignore };
                value.AddToClassList("c3-player-score");
                row.Add(value);
            }
            return row;
        }

        public void SetPeaceSeconds(int seconds)
        {
            peace.text = seconds > 0
                ? C3UiText.KeyOf(this, "minimap.info.peacetime", "P.t. left") + " " + FormatTime(seconds)
                : string.Empty;
            UpdateHeaderLayout();
        }

        public void SetTimeLeftSeconds(int seconds)
        {
            timeLeft.text = seconds > 0
                ? C3UiText.KeyOf(this, "ui.match.time_left", "Time left") + " " + FormatTime(seconds)
                : string.Empty;
            UpdateHeaderLayout();
        }

        public static string FormatTime(int seconds) =>
            FormattableString.Invariant($"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}");

        public void ClearPlayers()
        {
            players.Clear();
            unteamed.Clear();
            UpdateHeaderLayout();
        }

        private void UpdateHeaderLayout()
        {
            ShowWhenSet(status);
            ShowWhenSet(fps);
            ShowWhenSet(ping);
            ShowWhenSet(peace);
            ShowWhenSet(timeLeft);
        }

        private static void ShowWhenSet(Label label) =>
            label.style.display = string.IsNullOrEmpty(label.text) ? DisplayStyle.None : DisplayStyle.Flex;

        // A one-pixel brace with a notch at its midpoint marks a team.
        private sealed class TeamBracket : VisualElement
        {
            public TeamBracket(Color color)
            {
                style.color = color;
                pickingMode = PickingMode.Ignore;
                AddToClassList("c3-minimap-team-bracket");
                generateVisualContent += Draw;
            }

            private void Draw(MeshGenerationContext context)
            {
                var painter = context.painter2D;
                painter.lineWidth = 1;
                DrawBrace(painter, new Vector2(1, 1), Color.black);
                DrawBrace(painter, Vector2.zero, resolvedStyle.color);
            }

            private void DrawBrace(Painter2D painter, Vector2 offset, Color stroke)
            {
                float bottom = contentRect.height - 5;
                float middle = contentRect.height * .5f;
                painter.strokeColor = stroke;
                painter.BeginPath();
                painter.MoveTo(new Vector2(6, 5) + offset);
                painter.LineTo(new Vector2(4, 7) + offset);
                painter.LineTo(new Vector2(4, middle - 3) + offset);
                painter.LineTo(new Vector2(2, middle) + offset);
                painter.LineTo(new Vector2(4, middle + 3) + offset);
                painter.LineTo(new Vector2(4, bottom - 2) + offset);
                painter.LineTo(new Vector2(6, bottom) + offset);
                painter.Stroke();
            }
        }
    }
}
