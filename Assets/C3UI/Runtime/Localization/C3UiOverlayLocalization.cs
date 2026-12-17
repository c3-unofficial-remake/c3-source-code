// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Lua;
using C3Runtime;
using UnityEngine;

namespace C3UI.Localization
{
    // Project-owned UI text and bot player names by stable key, one table a
    // locale, built by the text stage (builtin loader/texts):
    // the core packages' texts.luau, then each enabled addon's.
    // The stage reads nothing of the install, so the menus have text before
    // one is chosen. English holds every key; a key another locale lacks
    // falls back to English. A locale is any table that names itself
    // (NameKey); its id is also the original's locale folder for the original's
    // text. The layers also list the loading screen's
    // hints, the keys of their texts by group, and the achievements.
    internal sealed class C3UiOverlayLocalization
    {
        // A locale's own name, in itself, and its culture for collation.
        internal const string NameKey = "ui.locale.name";
        internal const string CultureKey = "ui.locale.culture";

        // What the stage may take: the core packages' texts need a fraction.
        private const double LimitSeconds = 30;
        private const long MemoryBytes = 256L << 20;

        [C3ProcessShared("the text stage's tables by the addons that built them, read once")]
        private static readonly ConcurrentDictionary<string, (string Stamp, Lazy<C3UiOverlayLocalization> Load)> Built = new();

#if UNITY_EDITOR
        [C3ProcessShared("the editor test's barrier before building a text layer")]
        internal static Action<C3AddonSet>? Building;
#endif

        private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tables;
        private readonly HashSet<string> missingLogged = new(StringComparer.Ordinal);

        private C3UiOverlayLocalization(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tables,
            IReadOnlyList<string> locales, IReadOnlyDictionary<string, IReadOnlyList<string>> hints,
            IReadOnlyList<C3AchievementDefinition> achievements)
        {
            this.tables = tables;
            Locales = locales;
            Hints = hints;
            Achievements = achievements;
        }

        private static C3UiOverlayLocalization Of(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tables,
            IReadOnlyDictionary<string, IReadOnlyList<string>> hints, IReadOnlyList<C3AchievementDefinition> achievements) =>
            new(tables, tables.Where(table => table.Value.ContainsKey(NameKey)).Select(table => table.Key)
                .OrderBy(id => id != C3SettingsValues.DefaultLocale).ThenBy(id => id, StringComparer.Ordinal).ToArray(),
                hints, achievements);

        // The selectable locales' ids, the default first.
        internal IReadOnlyList<string> Locales { get; }

        // The loading screen's hints: the keys of their texts, by group.
        internal IReadOnlyDictionary<string, IReadOnlyList<string>> Hints { get; }

        // The achievements, in the order the Achievements window lists them.
        internal IReadOnlyList<C3AchievementDefinition> Achievements { get; }

        internal string Name(string locale) => Own(locale).TryGetValue(NameKey, out string name) ? name : locale;

        // The locale if it is loaded, else the default, logged once.
        internal string Available(string locale)
        {
            if (Locales.Contains(locale) || locale == C3SettingsValues.DefaultLocale) return locale;
            lock (missingLogged)
                if (missingLogged.Add(locale))
                    Debug.LogWarning($"The locale '{locale}' is not loaded; showing '{C3SettingsValues.DefaultLocale}'.");
            return C3SettingsValues.DefaultLocale;
        }

        // The core packages' texts alone.
        internal static C3UiOverlayLocalization Base => For(C3AddonSet.Empty);

        internal static C3UiOverlayLocalization? ReadyBase =>
            Built.TryGetValue(C3AddonSet.Empty.Key, out var built) && built.Load.IsValueCreated ? built.Load.Value : null;

        // The texts with the texts layers of these addons over the base
        // game's. Addons whose layer fails are logged and left out.
        internal static C3UiOverlayLocalization For(C3AddonSet addons)
        {
            string stamp = addons.ContentStamp();
            if (Built.TryGetValue(addons.Key, out var cached) && cached.Stamp == stamp) return cached.Load.Value;
            var next = (stamp, new Lazy<C3UiOverlayLocalization>(() => Build(addons)));
            return Built.AddOrUpdate(addons.Key, next, (_, current) => current.Stamp == stamp ? current : next).Load.Value;
        }

        private static C3UiOverlayLocalization Build(C3AddonSet addons)
        {
            try
            {
#if UNITY_EDITOR
                Building?.Invoke(addons);
#endif
                (var tables, var hints, var achievements) = Run(addons);
                return Of(tables, hints, achievements);
            }
            catch (Exception exception) when (addons.Count > 0)
            {
                Debug.LogError($"The addons' texts did not load: {exception.Message}");
                return Base;
            }
            catch (Exception exception)
            {
                // Every text then shows its fallback, as the error dialogs need.
                Debug.LogError($"The game's texts did not load: {exception.Message}");
                return Of(new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                    new Dictionary<string, IReadOnlyList<string>>(), Array.Empty<C3AchievementDefinition>());
            }
        }

        // Whether For has these addons' texts, without waiting for a stage
        // that builds them.
        internal static bool IsBuilt(C3AddonSet addons) => Built.TryGetValue(addons.Key, out var built) &&
            built.Load.IsValueCreated && built.Stamp == addons.ContentStamp();

        internal static string Get(string locale, string key, string fallback) => Base.Text(locale, key, fallback);

        internal static bool Has(string key) => Base.Own(C3SettingsValues.DefaultLocale).ContainsKey(key);

        internal static IReadOnlyDictionary<string, string> Table(string locale) => Base.Own(locale);

        internal string Text(string locale, string key, string fallback) =>
            Own(locale).TryGetValue(key, out string translated)
                ? translated
                : Own(C3SettingsValues.DefaultLocale).TryGetValue(key, out string value) ? value : fallback;

        // The locale's own entries, without the English fallback.
        internal IReadOnlyDictionary<string, string> Own(string locale) =>
            tables.TryGetValue(locale, out IReadOnlyDictionary<string, string> table)
                ? table
                : new Dictionary<string, string>();

        private static (Dictionary<string, IReadOnlyDictionary<string, string>> Texts,
            Dictionary<string, IReadOnlyList<string>> Hints, IReadOnlyList<C3AchievementDefinition> Achievements)
            Run(C3AddonSet addons)
        {
            using C3DataStage stage = new("texts", addons, MemoryBytes, LimitSeconds);
            return stage.Call("texts", stack => stage.PushLayers(stack, "texts.luau"), stack => Read(stage, stack));
        }

        private static (Dictionary<string, IReadOnlyDictionary<string, string>> Texts,
            Dictionary<string, IReadOnlyList<string>> Hints, IReadOnlyList<C3AchievementDefinition> Achievements)
            Read(C3DataStage state, IntPtr stack)
        {
            // The stage returns the texts, the hints and the achievements, on
            // top of the stack.
            int achievements = C3Luau.GetTop(stack);
            int hints = achievements - 1;
            int texts = hints - 1;
            if (C3Luau.Type(stack, texts) != C3Luau.Table) throw state.Drop("the text stage returned no texts");
            var byDirectory = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            C3Luau.PushNil(stack);
            while (C3Luau.Next(stack, texts) != 0)
            {
                int entries = C3Luau.GetTop(stack);
                if (C3Luau.Type(stack, -2) != C3Luau.String || C3Luau.Type(stack, entries) != C3Luau.Table)
                    throw state.Drop("the texts are a table of locales, each a table of texts");
                var table = new Dictionary<string, string>(StringComparer.Ordinal);
                byDirectory[C3Luau.Text(stack, -2)!] = table;
                C3Luau.PushNil(stack);
                while (C3Luau.Next(stack, entries) != 0)
                {
                    if (C3Luau.Type(stack, -2) != C3Luau.String || C3Luau.Type(stack, -1) != C3Luau.String)
                        throw state.Drop("a locale's texts are strings by string keys");
                    table[C3Luau.Text(stack, -2)!] = C3Luau.Text(stack, -1)!;
                    C3Luau.SetTop(stack, -2);
                }

                C3Luau.SetTop(stack, -2);
            }

            if (C3Luau.Type(stack, hints) != C3Luau.Table) throw state.Drop("the text stage returned no hints");
            var byGroup = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            C3Luau.PushNil(stack);
            while (C3Luau.Next(stack, hints) != 0)
            {
                int keys = C3Luau.GetTop(stack);
                if (C3Luau.Type(stack, -2) != C3Luau.String || C3Luau.Type(stack, keys) != C3Luau.Table)
                    throw state.Drop("the hints are a table of groups, each a list of text keys");
                string group = C3Luau.Text(stack, -2)!;
                var list = new List<string>();
                for (int index = 1; ; index++)
                {
                    C3Luau.GetIndex(stack, keys, index);
                    if (C3Luau.Type(stack, -1) == C3Luau.Nil)
                    {
                        C3Luau.SetTop(stack, -2);
                        break;
                    }

                    if (C3Luau.Type(stack, -1) != C3Luau.String)
                        throw state.Drop($"the hint group {group} lists something other than a text key");
                    list.Add(C3Luau.Text(stack, -1)!);
                    C3Luau.SetTop(stack, -2);
                }

                byGroup[group] = list;
                C3Luau.SetTop(stack, -2);
            }

            if (C3Luau.Type(stack, achievements) != C3Luau.Table) throw state.Drop("the text stage returned no achievements");
            var catalog = new List<C3AchievementDefinition>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 1; ; index++)
            {
                C3Luau.GetIndex(stack, achievements, index);
                if (C3Luau.Type(stack, -1) == C3Luau.Nil)
                {
                    C3Luau.SetTop(stack, -2);
                    break;
                }

                if (C3Luau.Type(stack, -1) != C3Luau.Table)
                    throw state.Drop($"achievement {index} is not a table of id, rule and target");
                int entry = C3Luau.GetTop(stack);
                var numbers = new Dictionary<string, double>(StringComparer.Ordinal);
                var fields = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                C3Luau.PushNil(stack);
                while (C3Luau.Next(stack, entry) != 0)
                {
                    string field = C3Luau.Type(stack, -2) == C3Luau.String ? C3Luau.Text(stack, -2)! : string.Empty;
                    int value = C3Luau.GetTop(stack);
                    switch (C3Luau.Type(stack, value))
                    {
                        case C3Luau.Number:
                            numbers[field] = C3Luau.ToNumber(stack, value);
                            break;
                        case C3Luau.String:
                            fields[field] = new[] { C3Luau.Text(stack, value)! };
                            break;
                        case C3Luau.Table:
                            var list = new List<string>();
                            for (int item = 1; ; item++)
                            {
                                C3Luau.GetIndex(stack, value, item);
                                int type = C3Luau.Type(stack, -1);
                                if (type == C3Luau.Nil) break;
                                if (type != C3Luau.String)
                                    throw state.Drop($"achievement {index}'s {field} lists something other than text");
                                list.Add(C3Luau.Text(stack, -1)!);
                                C3Luau.SetTop(stack, -2);
                            }
                            fields[field] = list;
                            break;
                        default:
                            throw state.Drop($"achievement {index}'s {field} is no number, text or list of texts");
                    }

                    C3Luau.SetTop(stack, value - 1);
                }

                string? id = fields.TryGetValue("id", out IReadOnlyList<string> named) && named.Count == 1 ? named[0] : null;
                string? rule = fields.TryGetValue("rule", out IReadOnlyList<string> rules) && rules.Count == 1 ? rules[0] : null;
                double target = numbers.TryGetValue("target", out double count) ? count : 0;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(rule) || target < 1 || target != Math.Floor(target))
                    throw state.Drop($"achievement {index} needs an id, a rule and a whole target of at least 1");
                if (!ids.Add(id!)) throw state.Drop($"the achievement {id} is listed twice");
                catalog.Add(new C3AchievementDefinition(id!, rule!, (long)target, numbers, fields));
                C3Luau.SetTop(stack, entry - 1);
            }

            return (byDirectory.ToDictionary(pair => pair.Key, pair => (IReadOnlyDictionary<string, string>)pair.Value),
                byGroup, catalog);
        }
    }
}
