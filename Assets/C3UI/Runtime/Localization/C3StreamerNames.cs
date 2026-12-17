// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using C3Runtime;

namespace C3UI.Localization
{
    // Streamer mode's stand-ins for player nicknames: every label that shows
    // a player's name passes it through Display. A name draws a free entry of
    // the bundled pool (the botname. keys of the process's text, C3UiTextCatalogs) the
    // first time it shows and keeps it for the session (C3UiText.StreamerNames),
    // so a match or replay names each player the same way throughout and no
    // two alike. Display only: match files and the wire keep the real names.
    public sealed class C3StreamerNames
    {
        private readonly C3UiTextCatalogs texts;
        private readonly Dictionary<string, int> Assigned = new(StringComparer.Ordinal);
        // Bot names (C3BotPlayerNames) of the matches shown: no stand-in
        // takes one, so no human reads as a bot.
        private readonly HashSet<string> BotKeys = new(StringComparer.Ordinal);
        private string[]? order;
        private int next;

        public C3StreamerNames(C3UiTextCatalogs texts) => this.texts = texts;

        [return: NotNullIfNotNull("name")]
        public string? Display(string? name, C3SettingsValues settings) =>
            name is { } real && real.Trim().Length > 0 && settings.StreamerMode ? StandIn(real.Trim(), settings.Locale) : name;

        internal string StandIn(string name, string locale)
        {
            C3UiOverlayLocalization project = texts.Project;
            order ??= Shuffled(project.Own(C3SettingsValues.DefaultLocale).Keys.Where(key => key.StartsWith(C3Bot.C3BotPlayerNames.Prefix, StringComparison.Ordinal)));
            if (!Assigned.TryGetValue(name, out int index) || index < order.Length && BotKeys.Contains(order[index]))
            {
                while (next < order.Length && BotKeys.Contains(order[next])) next++;
                index = next++;
                Assigned[name] = index;
            }

            if (order.Length == 0) return "#" + (index + 1);
            string key = order[index % order.Length];
            string text = project.Text(locale, key, key);
            // Past the pool's end the draw repeats with a number, still unique.
            return index < order.Length ? text : text + " " + (index / order.Length + 1);
        }

        internal void HoldForBots(IEnumerable<string?> keys)
        {
            foreach (string? key in keys)
                if (key != null) BotKeys.Add(key);
        }

        private static string[] Shuffled(IEnumerable<string> keys)
        {
            var random = new System.Random();
            return keys.OrderBy(_ => random.Next()).ToArray();
        }
    }
}
