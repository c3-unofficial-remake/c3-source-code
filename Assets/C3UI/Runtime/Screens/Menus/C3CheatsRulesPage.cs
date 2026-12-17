// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Lobby;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The cheats' rules: those a world edit may change
    // (C3WorldEdit.EditableRule), as Custom Game offers them on Continue,
    // in one column. Each choice raises Changed with its rule alone. A rule
    // off its default shows marked, as in Custom Game.
    public sealed class C3CheatsRulesPage : VisualElement
    {
        internal C3CheatsRulesPage(C3UiText text, C3MatchPresets presets)
        {
            name = "cheats-rules";
            Search = new C3Input { name = "rules-search" };
            Search.Q<TextField>().textEdition.placeholder = text.Key("ui.cheats.filter_rules", "Filter rules…");
            Search.RegisterValueChangedCallback(_ => Filter());
            scroll = new C3ScrollView
            {
                name = "rules-scroll", ShowMetalDivider = true,
                horizontalScrollerVisibility = ScrollerVisibility.Hidden
            };
            Add(scroll);
            var header = new C3Skin();
            var filter = new C3Flex { Padding = new C3Insets(C3Space.Inset) };
            header.Add(filter);
            filter.Add(Search);
            scroll.AddHeader(header);
            scroll.Add(column);
            this.text = text;
            this.presets = presets;
            Dictionary<string, string> defaults = C3ContentSelects.Settings(presets.Complete(C3MatchRules.Default), presets);
            var options = C3RoomOptions.Build(presets, C3LobbyMap.Fresh(new System.Random(0)), continuing: true);
            foreach (C3RoomOption option in options.Options)
            {
                if (C3WorldEdit.EditableRule(option.Key) == null && !C3ContentSelects.IsSelect(option.Key)) continue;
                var select = new C3Select(string.Empty, option.Values.Select(value => value.Name).ToList())
                    { name = "rule-" + option.Key };
                select.ChoiceLabels = C3UI.Screens.CustomGame.C3MatchSettingsPanel.ChoiceLabels(text, option);
                string key = option.Key;
                string defaultValue = defaults[key];
                string defaultText = C3UI.Screens.CustomGame.C3MatchSettingsPanel.ValueText(text, option, defaultValue);
                void Mark(string value) => C3UI.Screens.CustomGame.C3MatchSettingsPanel.MarkChanged(
                    text, select, value != defaultValue, defaultText);
                marks.Add(key, Mark);
                select.RegisterValueChangedCallback(evt =>
                {
                    Mark(evt.newValue);
                    Changed?.Invoke(new C3WorldEdit { RuleKey = key, RuleValue = evt.newValue });
                });
                // They wait for the server's rules.
                select.SetEnabled(false);
                Rules.Add(key, select);
                C3Flex row = C3EnvironmentPage.Row(new C3LocalizedLabel(option.Label), select);
                rows.Add((row, option.Label));
                column.Add(row);
            }
        }

        public Dictionary<string, C3Select> Rules { get; } = new();
        public C3Input Search { get; }
        public event Action<C3WorldEdit>? Changed;
        private readonly C3UiText text;
        private readonly C3ScrollView scroll;
        private readonly C3Flex column = new()
        {
            name = "rules-column", Gap = C3Space.Tight, Padding = new C3Insets(C3Space.Inset)
        };
        private readonly List<(VisualElement Row, string Label)> rows = new();
        private readonly Dictionary<string, Action<string>> marks = new();
        private readonly C3MatchPresets presets;

        private void Filter()
        {
            string query = Search.value.Trim();
            foreach ((VisualElement row, string label) in rows)
                row.style.display = text.Translate(label).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                    ? DisplayStyle.Flex : DisplayStyle.None;
            column.ApplyGap();
            scroll.scrollOffset = UnityEngine.Vector2.zero;
        }

        public void ShowRules(C3MatchRules rules)
        {
            Dictionary<string, string> shown = C3ContentSelects.Settings(rules, presets);
            foreach ((string key, C3Select select) in Rules)
            {
                select.SetEnabled(true);
                select.SetValueWithoutNotify(shown[key]);
                marks[key](select.value);
            }
        }
    }
}
