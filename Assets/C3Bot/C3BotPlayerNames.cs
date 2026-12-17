// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using C3UI.Localization;

namespace C3Bot
{
    // The player names of bot countries: keys of the bundled pool
    // (vanilla/locale/botnames), "botname.<country
    // sid>.<n>" for one nation's countries and "botname.common.<n>" for any.
    // Matches store the key, so every viewer reads the name in its own
    // language.
    public static class C3BotPlayerNames
    {
        internal const string Prefix = "botname.";
        private const string CommonPool = "common";

        // Whether the key may name a country of this nation; a random
        // nation (null) takes only the common pool.
        public static bool Fits(string key, string? countrySid)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            int dot = key.IndexOf('.', Prefix.Length);
            if (dot < 0) return false;
            string pool = key[Prefix.Length..dot];
            return pool == CommonPool || pool == countrySid;
        }

        // The English text, for files and logs; the key when this build
        // lacks it.
        public static string English(string key) =>
            C3UiOverlayLocalization.Table(C3SettingsValues.DefaultLocale).TryGetValue(key, out string text) ? text : key;

        // A generated world's participant name, its record key ("player0"),
        // which no list shows.
        public static bool IsRecordKey(string participantName) =>
            participantName.StartsWith("player", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(participantName.AsSpan(6), out _);

        public static bool Known(string key) => key.StartsWith(Prefix, StringComparison.Ordinal) &&
            C3UiOverlayLocalization.Has(key);

        // The bots' names, in order. A bot keeps its key while it still fits
        // its nation, no earlier bot has it and it reads as no human's name
        // in any language; the others draw a free one, null when the pool
        // has none left.
        public static string?[] Assign(IReadOnlyList<(string? Key, string? CountrySid)> bots,
            IEnumerable<string> humans, Random random)
        {
            var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string human in humans) people.Add(human.Trim());
            string?[] keys = new string?[bots.Count];
            var taken = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < bots.Count; index++)
            {
                if (bots[index].Key is not { } key || !Fits(key, bots[index].CountrySid) || taken.Contains(key) ||
                    Clashes(key, people)) continue;
                keys[index] = key;
                taken.Add(key);
            }

            for (int index = 0; index < bots.Count; index++)
            {
                if (keys[index] != null) continue;
                var free = new List<string>();
                foreach (string key in C3UiOverlayLocalization.Table(C3SettingsValues.DefaultLocale).Keys)
                    if (Fits(key, bots[index].CountrySid) && !taken.Contains(key) && !Clashes(key, people))
                        free.Add(key);
                if (free.Count == 0) continue;
                // The pool's order, so a seeded draw is the same everywhere.
                free.Sort(StringComparer.Ordinal);
                keys[index] = free[random.Next(free.Count)];
                taken.Add(keys[index]!);
            }

            return keys;
        }

        private static bool Clashes(string key, HashSet<string> people)
        {
            if (people.Count == 0) return false;
            foreach (string locale in C3UiOverlayLocalization.Base.Locales)
                if (C3UiOverlayLocalization.Table(locale).TryGetValue(key, out string text) && people.Contains(text.Trim()))
                    return true;
            return false;
        }
    }
}
