// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // Everyone in the match while the players overlay's key is held: each side's player with its connection, the spectators,
    // then the requests to watch, in a C3Table on metal whose header row is
    // its only header. The host kicks spectators and answers requests from it.
    public sealed class C3HudPlayersOverlay : VisualElement
    {
        // Dropped: red, its time to surrender running; Out: defeated or
        // surrendered, greyed as the minimap's list greys it. Kick: the
        // host's, on a spectator; Decide: the host's, on a request. Ping:
        // a connected human's round trip, null for an AI or a watcher.
        public readonly struct Row
        {
            public Row(string name, Color? flag, string state, bool dropped, bool @out, Action? kick, Action<bool>? decide,
                uint? ping = null, string flagName = "")
            {
                Name = name;
                Flag = flag;
                FlagName = flagName;
                State = state;
                Dropped = dropped;
                Out = @out;
                Kick = kick;
                Decide = decide;
                Ping = ping;
            }

            public string Name { get; }
            public Color? Flag { get; }
            // The flag colour's name, its tooltip.
            public string FlagName { get; }
            public string State { get; }
            public bool Dropped { get; }
            public bool Out { get; }
            public Action? Kick { get; }
            public Action<bool>? Decide { get; }
            public uint? Ping { get; }
        }

        // A round trip under GoodPing reads green, under FairPing amber,
        // and red from there.
        public const uint GoodPing = 100;
        public const uint FairPing = 200;

        private readonly C3Table table = new() { name = "players-overlay-table", Selectable = false, ControlRows = true };

        public C3HudPlayersOverlay()
        {
            name = "players-overlay";
            AddToClassList("c3-hud-players-overlay");
            pickingMode = PickingMode.Ignore;
            var frame = new C3Metal { name = "players-overlay-window" };
            frame.Add(table);
            Add(frame);
            table.SetColumns(
                new C3TableColumn(() => Heading("ui.match.column.player", "Player"), 240) { Stretch = false },
                new C3TableColumn(() => Heading("ui.match.column.state", "State"), StyleKeyword.Auto) { Divider = false, JoinsSkin = true },
                new C3TableColumn(() => new VisualElement(), 72) { Stretch = false, Divider = false, JoinsSkin = true },
                new C3TableColumn(() => Heading("internet.ping", "Ping", "c3-hud-players-overlay-ping"), 48) { Stretch = false });
            style.display = DisplayStyle.None;
        }

        public bool Shown => style.display == DisplayStyle.Flex;

        // The rows as last drawn, which the next Show updates in place while
        // the same people and actions stay: a rebuilt row would drop a
        // hovered button and restart its tooltip at every refresh.
        private readonly List<(string Name, bool Kick, bool Decide)> shownRows = new();
        private readonly List<(VisualElement Row, C3Image Flag, VisualElement Identity, Label Name, Label State, Label Ping)> cells = new();
        private readonly List<Row> current = new();

        public void Show(IReadOnlyList<Row> list)
        {
            style.display = DisplayStyle.Flex;
            current.Clear();
            current.AddRange(list);
            bool same = shownRows.Count == list.Count;
            for (int index = 0; same && index < list.Count; index++)
                same = shownRows[index] == (list[index].Name, list[index].Kick != null, list[index].Decide != null);
            if (same)
            {
                for (int index = 0; index < list.Count; index++) Fill(index, list[index]);
                return;
            }
            shownRows.Clear();
            cells.Clear();
            table.ClearRows();
            C3UiText? text = C3UiText.Of(this);
            for (int index = 0; index < list.Count; index++)
            {
                Row entry = list[index];
                int at = index;
                var identity = new VisualElement { pickingMode = PickingMode.Ignore };
                identity.AddToClassList("c3-hud-players-overlay-identity");
                // The players window's tinted flag (C3HudSpectatorPlayers).
                var flag = new C3Image { Source = "hud-material://customgame.flag.2", tooltip = entry.FlagName };
                flag.AddToClassList("replay-player-flag");
                identity.Add(flag);
                Label name = Cell(entry.Name, "c3-hud-players-overlay-name");
                identity.Add(name);
                var actions = new VisualElement { pickingMode = PickingMode.Ignore };
                actions.AddToClassList("c3-hud-players-overlay-actions");
                // The latest row's actions, whichever Show drew the button.
                if (entry.Decide != null)
                {
                    actions.Add(C3HudChat.ActionButton("deny-spectator", "cancelalliance",
                        text?.Key("ui.spectator.request.deny", "Deny") ?? "Deny", () => current[at].Decide?.Invoke(false)));
                    actions.Add(C3HudChat.ActionButton("allow-spectator", "acceptalliance",
                        text?.Key("ui.spectator.request.allow", "Allow") ?? "Allow", () => current[at].Decide?.Invoke(true)));
                }
                if (entry.Kick != null)
                    actions.Add(C3HudChat.ActionButton("kick-spectator", "cancelalliance",
                        text?.Key("ui.match.kick", "Kick") ?? "Kick", () => current[at].Kick?.Invoke()));
                Label state = Cell(entry.State, "c3-hud-players-overlay-state");
                Label ping = Cell(string.Empty, "c3-hud-players-overlay-ping");
                VisualElement row = table.Row(identity, state, actions, ping);
                row.AddToClassList("c3-hud-players-overlay-row");
                row.style.height = table.RowHeight;
                table.Rows.AddRow(row);
                shownRows.Add((entry.Name, entry.Kick != null, entry.Decide != null));
                cells.Add((row, flag, identity, name, state, ping));
                Fill(index, entry);
            }
            table.style.height = table.HeightFor(list.Count);
        }

        private void Fill(int index, Row entry)
        {
            var (row, flag, identity, name, state, ping) = cells[index];
            if (entry.Flag is { } colour)
            {
                flag.Tint = colour;
                flag.style.visibility = Visibility.Visible;
            }
            else flag.style.visibility = Visibility.Hidden;
            flag.EnableInClassList("c3-player-defeated", entry.Out);
            identity.EnableInClassList("c3-hud-players-overlay-out", entry.Out);
            row.EnableInClassList("c3-hud-players-overlay-out", entry.Out);
            name.text = entry.Name;
            state.text = entry.State;
            ping.text = entry.Dropped ? "–" : entry.Ping?.ToString() ?? string.Empty;
            foreach (Label label in new[] { name, state, ping })
                label.EnableInClassList("c3-hud-players-overlay-dropped", entry.Dropped);
            uint? good = entry.Dropped ? null : entry.Ping;
            ping.EnableInClassList("c3-hud-players-overlay-ping-good", good < GoodPing);
            ping.EnableInClassList("c3-hud-players-overlay-ping-fair", good is >= GoodPing and < FairPing);
            ping.EnableInClassList("c3-hud-players-overlay-ping-poor", good >= FairPing);
        }

        public void Hide() => style.display = DisplayStyle.None;

        private static VisualElement Heading(string key, string fallback, string? column = null)
        {
            var label = new C3LocalizedLabel(key, fallback) { pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-hud-players-overlay-heading");
            if (column != null) label.AddToClassList(column);
            return label;
        }

        // A dropped player's ping is a dash in red, not its last round trip (Fill).
        private static Label Cell(string value, string column)
        {
            var label = new Label(value) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-hud-players-overlay-cell");
            label.AddToClassList(column);
            return label;
        }
    }
}
