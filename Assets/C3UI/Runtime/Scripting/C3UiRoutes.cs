// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3UI.Scripting
{
    // The screens and panels a script opens by id, each by the
    // way the player gets there: a path of presses, tried in order until one
    // starts from what shows now, and the element that shows once it is
    // open. A press is a selector, or "hotkey:" and a hotkey's id, whose
    // bound key the player taps.
    public static class C3UiRoutes
    {
        public sealed class Route
        {
            public Route(string shows, params string[][] ways)
            {
                Shows = shows;
                Ways = ways;
            }

            public string Shows { get; }
            public IReadOnlyList<string[]> Ways { get; }
        }

        private const string GameMenu = "hotkey:interface:gamemenu";

        public static readonly IReadOnlyDictionary<string, Route> All = new Dictionary<string, Route>(StringComparer.Ordinal)
        {
            ["main-menu"] = new("main-menu/sidebar", Array.Empty<string>()),
            ["campaigns"] = new("campaigns", new[] { "main-menu/campaign" }),
            ["custom-game"] = new(".c3-custom-game", new[] { "main-menu/custom-game" }),
            ["multiplayer"] = new("multiplayer", new[] { "main-menu/multiplayer" }),
            ["load-game"] = new("load-game/load-game-modal", new[] { "main-menu/load-game" }, new[] { GameMenu, "in-game-menu/load-game" }),
            ["settings"] = new("settings-page", new[] { "main-menu/settings" }, new[] { GameMenu, "in-game-menu/settings" }),
            ["addons"] = new("addons-table", new[] { "main-menu/addons" }, new[] { GameMenu, "in-game-menu/addons" }),
            ["achievements"] = new("achievements-table", new[] { "main-menu/achievements" }),
            ["game-menu"] = new("in-game-menu/panel", new[] { GameMenu }),
            ["statistics"] = new("match-statistics", new[] { GameMenu, "in-game-menu/statistics" }),
            ["recorder"] = new("recorder", new[] { "spectator-menu", "spectator-menu-record" }),
            ["cameras"] = new("cameras", new[] { "spectator-menu", "spectator-menu-cameras" }),
        };

        // The hotkey a press taps, or null for a selector.
        public static string? Key(string press) => press.StartsWith("hotkey:", StringComparison.Ordinal) ? press[7..] : null;
    }
}
