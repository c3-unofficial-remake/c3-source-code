// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Lobby;
using C3MapGenerator;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The game menu's match rules: every rule of the running
    // match, grouped and labelled as the room shows them, read-only but for
    // the game speed, whose select the menu hands in.
    public sealed class C3MatchRulesWindow : VisualElement
    {
        // Each column's rules in the room's order (C3MatchSettingsPanel.ExpandedLayout),
        // with the starting resources and Adjustable speed, which the room
        // shows elsewhere, beside their kin.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[][] Columns =
        {
            new[] { "peace-time", "resources", "starting-units", "cannons", "century", "balloon", "mortars", "fleet",
                "paid-walls", "unreachable-construction", "squads-in-ships", "patrol", "capture", "capture-outcome", "downloads",
                "time-of-day", "day-cycle", "weather", "weather-strength" },
            new[] { "market-dip", "resource-transfers", "shortages", "limit", "victory", "time-limit", "defeat", "game-speed",
                "adjustable-speed", "pauses", "start-paused", "cheats", "helpers", "hide-names", "hide-scores", "spectator-view" }
        };

        // rules: null when the match's rules are unknown, which leaves the
        // speed alone; speed: the game speed's current row value, which
        // follows the server, or null for the rule's.
        // map: the match's map, which the Map section over the rules shows;
        // null leaves the section out.
        public C3MatchRulesWindow(C3UiText text, C3MatchPresets? presets, C3MatchRules? rules, VisualElement? speed,
            C3MatchMapView? map = null)
        {
            name = "match-rules";
            AddToClassList("c3-match-rules");
            // Custom Game's rule rows, headings and changed values, as the
            // room shows these rules (C3CustomGameV2.uss, #rule-fields).
            AddToClassList("c3-custom-game-v2");
            styleSheets.Add(UnityEngine.Resources.Load<StyleSheet>("C3CustomGameV2")
                ?? throw new InvalidOperationException("C3CustomGameV2.uss is missing."));
            var frame = new C3Metal();
            var header = new C3SkinHeader { name = "match-rules-header" };
            header.SetTitleKey("ui.match.rules", "Match rules");
            header.TitleLabel.style.flexGrow = 1;
            // The HUD windows' fold button (C3HudSpectatorPlayers).
            fold.clicked += () =>
            {
                Folded = !Folded;
                FoldToggled?.Invoke(Folded);
            };
            header.Add(fold);
            frame.Add(header);
            frame.Add(divider);
            // A framed list: the rows scroll past the game menu paper's height.
            body = new C3ScrollView
            {
                name = "match-rules-body", ShowMetalDivider = true, horizontalScrollerVisibility = ScrollerVisibility.Hidden
            };
            columns = new VisualElement { name = "rule-fields" };
            columns.AddToClassList("c3-match-rules-columns");
            // The match is what this player is shown now: its choices read
            // as the room named them.
            if (map?.Labels != null) text.UseRoomLabels(map.Labels);
            if (map != null)
            {
                mapSection = new VisualElement { name = "match-rules-map" };
                mapSection.AddToClassList("c3-match-rules-column");
                mapSection.AddToClassList("c3-match-rules-map");
                BuildMap(text, presets, map);
                body.Add(mapSection);
            }
            body.Add(columns);
            frame.Add(body);
            Add(frame);

            Dictionary<string, string> values = rules is { } shown && presets != null
                ? C3ContentSelects.Settings(presets.Complete(shown), presets)
                : new Dictionary<string, string>();
            C3RoomOptions? options = presets == null
                ? null
                : C3RoomOptions.Build(presets, C3LobbyMap.Fresh(new System.Random(0)), continuing: true);
            // What a fresh Custom Game starts with: a rule off it shows
            // marked, as in the room.
            Dictionary<string, string> defaults = presets == null
                ? new Dictionary<string, string>()
                : C3ContentSelects.Settings(presets.Complete(C3MatchRules.Default), presets);
            Dictionary<string, (string? Heading, string? Label)> layout = new();
            foreach ((string key, string _, string? heading, string? label) in C3MatchSettingsPanel.ExpandedLayout)
                layout[key] = (heading, label);
            this.text = text;
            foreach (string[] keys in Columns)
            {
                var column = new VisualElement();
                column.AddToClassList("c3-match-rules-column");
                Label? groupTitle = null;
                foreach (string key in keys)
                {
                    VisualElement? value = key == "game-speed" && speed != null
                        ? speed
                        : options?.Find(key) is { } option && values.TryGetValue(key, out string? current)
                            ? new Label(C3MatchSettingsPanel.ValueText(text, option, current)) { name = "rule-" + key }
                            : null;
                    if (value == null) continue;
                    layout.TryGetValue(key, out (string? Heading, string? Label) placed);
                    if (placed.Heading != null) groupTitle = Heading(column, placed.Heading);
                    string label = placed.Label ?? options?.Find(key)?.Label ?? C3MatchSpeedText.SettingSource;
                    var row = new VisualElement();
                    row.AddToClassList("c3-match-rules-row");
                    var nameLabel = new C3LocalizedLabel(label);
                    nameLabel.AddToClassList("unity-base-field__label");
                    row.Add(nameLabel);
                    value.AddToClassList("c3-match-rules-value");
                    if (value is Label && options?.Find(key) is { } shownOption && values.TryGetValue(key, out string? held) &&
                        defaults.TryGetValue(key, out string? unchanged) && held != unchanged)
                    {
                        C3MatchSettingsPanel.MarkChanged(text, value, true, C3MatchSettingsPanel.ValueText(text, shownOption, unchanged));
                        groupTitle?.AddToClassList("c3-setting-changed");
                    }
                    row.Add(value);
                    column.Add(row);
                }
                columns.Add(column);
            }
            BuildSpectators(options);
            spectators.style.display = DisplayStyle.None;
            columns[0].Add(spectators);
            // Every language's names whole: refit whenever a text changes.
            RegisterCallback<GeometryChangedEvent>(_ => FitColumns());
        }

        private readonly VisualElement columns;
        private readonly VisualElement? mapSection;
        // The Map rows in two columns over the rule columns, side by side or
        // one under the other as they are.
        private readonly VisualElement mapColumns = new() { name = "match-rules-map-columns" };
        private readonly C3ScrollView body;

        // The seasons by the generator's numbers, as the room's Season names them.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] SeasonLabels =
        {
            "@ui.map.season_summer", "@ui.map.season_autumn", "@ui.map.season_winter", "@ui.map.season_spring",
            "@ui.map.season_desert"
        };

        private const string SeasonField = "season";

        // The map's name and season; a generated match's settings as the
        // room's Map panel lists them instead, with its start points. The
        // rows split over the rule columns, the first column's half the larger.
        private void BuildMap(C3UiText text, C3MatchPresets? presets, C3MatchMapView map)
        {
            VisualElement section = mapSection!;
            Heading(section, "@ui.custom_game.map");
            List<VisualElement> rows = MapRows(text, map.Presets ?? presets, map);
            mapColumns.AddToClassList("c3-match-rules-map-columns");
            for (int index = 0; index < 2; index++)
            {
                var column = new VisualElement();
                column.AddToClassList("c3-match-rules-map-column");
                int half = (rows.Count + 1) / 2;
                foreach (VisualElement row in index == 0 ? rows.Take(half) : rows.Skip(half)) column.Add(row);
                mapColumns.Add(column);
            }
            section.Add(mapColumns);
        }

        // presets: the lobby's, whose generators name the fields; a match's
        // own bring none.
        private static List<VisualElement> MapRows(C3UiText text, C3MatchPresets? presets, C3MatchMapView map)
        {
            var section = new List<VisualElement>();
            string seasons = SeasonsText(text, map.Seasons);
            if (map.Generated is not { } parameters || presets == null)
            {
                section.Add(ValueRow("@ui.load_game.name", map.Name, "map-name"));
                section.Add(ValueRow("@customgame.text.season", seasons, "map-season"));
                return section;
            }

            // Every field of the generator named, as the room names them; a
            // Random one as drawn.
            C3LobbyMap lobby = C3RoomOptions.Fit(presets, C3LobbyMap.FromMap(C3MapSettings.ToMap(parameters)));
            C3RoomOptions options = C3RoomOptions.Build(presets, lobby, continuing: true);
            Dictionary<string, string> settings = lobby.ToMap();
            MapParameters? drawn = Drawn(presets, parameters);
            IReadOnlyList<C3SettingField> fields = presets.GeneratorOf(lobby.Values)?.Fields ?? Array.Empty<C3SettingField>();
            string seasonLabel = fields.FirstOrDefault(field => field.Id == SeasonField)?.Label ?? "@customgame.text.season";
            section.Add(ValueRow(seasonLabel, seasons, "map-season"));
            foreach (C3SettingField field in fields)
            {
                if (field.Id == SeasonField || options.Find(field.Id) is not { } option ||
                    !settings.TryGetValue(field.Id, out string? value)) continue;
                if (value == C3SettingField.Random && drawn?.Find(field.Id) is { } picked) value = picked;
                section.Add(ValueRow(option.Label, C3MatchSettingsPanel.ValueText(text, option, value), "map-" + field.Id));
            }
            section.Add(ValueRow("@ui.spawn.start_points", parameters.Players.ToString(CultureInfo.InvariantCulture),
                "map-start-points"));
            return section;
        }

        private static MapParameters? Drawn(C3MatchPresets presets, MapParameters parameters)
        {
            try
            {
                return C3MapGeneration.Resolve(presets, parameters);
            }
            catch (FormatException)
            {
                // Settings this build cannot generate keep their Random.
                return null;
            }
        }

        // One season, or a mixed map's seasons after Mixed.
        private static string SeasonsText(C3UiText text, IReadOnlyList<int> seasons)
        {
            string Season(int season) => season >= 0 && season < SeasonLabels.Length
                ? text.Translate(SeasonLabels[season])
                : season.ToString(CultureInfo.InvariantCulture);
            return seasons.Count == 1
                ? Season(seasons[0])
                : text.Translate("@ui.map.season_mixed") + " (" + string.Join(", ", seasons.Select(Season)) + ")";
        }

        private static VisualElement ValueRow(string label, string value, string name) =>
            SettingRow(label, new Label(value) { name = name }, null);
        private readonly C3Rule divider = new();
        private readonly C3ArtButton fold = new() { name = "match-rules-fold", Art = "unexpand" };

        /// <summary>Folded, the window shows its title and the fold button alone.</summary>
        public bool Folded
        {
            get => body.style.display == DisplayStyle.None;
            set
            {
                body.style.display = divider.style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
                fold.Art = value ? "expand" : "unexpand";
            }
        }

        // The player folded or unfolded the window.
        public event Action<bool>? FoldToggled;

        // Both columns' widths side by side, names and values, as FitColumns
        // last measured them.
        private float columnsWidth;

        /// <summary>The columns side by side when they fit the width, else
        /// one under the other; the window no taller than the height, its
        /// rows scrolling past it. Both in the window's own units.</summary>
        public void Fit(float width, float height)
        {
            style.maxHeight = height;
            if (Folded) return;
            // What the window takes beyond its columns: frame, scrollbar.
            float chrome = layout.width - columns.layout.width;
            bool side = columnsWidth + chrome <= width;
            columns.style.flexDirection = mapColumns.style.flexDirection = side ? FlexDirection.Row : FlexDirection.Column;
            // The second Map column starts where the second rule column does.
            if (mapColumns.childCount == 2 && columns.childCount == 2)
                mapColumns[1].style.marginLeft = side ? columns[0].resolvedStyle.marginRight + columns[1].resolvedStyle.marginLeft : 0;
        }

        public bool SideBySide => columns.resolvedStyle.flexDirection == FlexDirection.Row;

        // A column's names, then its values, take the width of the widest in
        // the current language, the values at least a select's.
        private void FitColumns()
        {
            columnsWidth = 0;
            int index = 0;
            bool side = SideBySide;
            foreach (VisualElement column in columns.Children())
            {
                List<VisualElement> rows = column.Query(className: "c3-match-rules-row").ToList();
                // Each Map column's rows line up with the rule column under
                // them: side by side its own, one under the other the first.
                foreach (VisualElement mapColumn in mapColumns.Children().Where((_, at) => side ? at == index : index == 0))
                    rows.AddRange(mapColumn.Query(className: "c3-match-rules-row").ToList());
                index++;
                float names = 0, values = SelectWidth;
                foreach (VisualElement row in rows)
                {
                    if (row.childCount < 2) continue;
                    // A gap between the name and its value, past the label's own margin.
                    if (row[0] is Label name) names = Mathf.Max(names, Mathf.Ceil(TextWidth(name)) + (float)C3Space.Gap);
                    foreach (Label value in row.Children().OfType<Label>().Where(Value))
                        values = Mathf.Max(values, Mathf.Ceil(TextWidth(value)));
                }
                columnsWidth += names + values + column.resolvedStyle.marginLeft + column.resolvedStyle.marginRight;
                foreach (VisualElement row in rows)
                {
                    if (row.childCount < 2) continue;
                    Fit(row[0], names);
                    foreach (VisualElement value in row.Children().Where(Value)) Fit(value, values);
                }
            }

            static void Fit(VisualElement element, float width)
            {
                if (element.style.width.value.value == width && element.style.flexGrow.value == 0) return;
                element.style.width = width;
                element.style.minWidth = width;
                element.style.flexGrow = 0;
                element.style.flexBasis = StyleKeyword.Auto;
            }
        }

        private static bool Value(VisualElement element) => element.ClassListContains("c3-match-rules-value");

        // The rule panel's select (C3CustomGameV2.uss, #rule-fields).
        private const float SelectWidth = 160;

        private static float TextWidth(Label label) => label.MeasureTextSize(label.text, 0,
            VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined).x;

        private readonly C3UiText text;
        // Who may watch, the password and the delay: the first column's last
        // group, under the shorter list, shown once a match client tells them (ShowSpectators).
        private readonly VisualElement spectators = new() { name = "match-rules-spectators" };
        private readonly C3Select spectatorMode = new() { name = "spectator-mode" };
        private readonly C3Select spectatorDelay = new() { name = "spectator-delay" };
        private readonly Label spectatorModeText = new() { name = "rule-spectators" };
        private readonly Label spectatorDelayText = new() { name = "rule-spectator-delay" };
        private readonly C3Input spectatorPassword = new() { name = "spectator-password", isPasswordField = true };
        private VisualElement passwordRow = new();
        private readonly Label spectatorsFixed = new() { name = "spectators-fixed" };
        private C3SpectatorsView? shownSpectators;

        // The host changes who may watch, the password (null keeps it) and
        // the delay of new watchers.
        public event Action<C3SpectatorsRule, string?, C3SpectatorDelayRule>? SpectatorPolicyRequested;

        private void BuildSpectators(C3RoomOptions? options)
        {
            C3RoomOption? mode = options?.Find("spectators");
            C3RoomOption? delay = options?.Find("spectator-delay");
            if (mode != null)
            {
                spectatorMode.choices = mode.Values.Select(value => value.Name).ToList();
                // A value before the labels, which name it.
                spectatorMode.SetValueWithoutNotify(spectatorMode.choices[0]);
                spectatorMode.ChoiceLabels = C3MatchSettingsPanel.ChoiceLabels(text, mode);
            }
            if (delay != null)
            {
                spectatorDelay.choices = delay.Values.Select(value => value.Name).ToList();
                spectatorDelay.SetValueWithoutNotify(spectatorDelay.choices[0]);
                spectatorDelay.ChoiceLabels = C3MatchSettingsPanel.ChoiceLabels(text, delay);
            }
            spectatorMode.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != spectatorMode || shownSpectators == null) return;
                C3SpectatorsRule picked = Mode(evt.newValue);
                passwordRow.style.display = picked == C3SpectatorsRule.Password ? DisplayStyle.Flex : DisplayStyle.None;
                // Password mode waits for a password unless the room has one.
                if (picked == C3SpectatorsRule.Password && !shownSpectators.HasPassword)
                {
                    spectatorPassword.FocusInput();
                    return;
                }
                SpectatorPolicyRequested?.Invoke(picked, null, Delay(spectatorDelay.value));
            });
            spectatorDelay.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != spectatorDelay || shownSpectators == null) return;
                SpectatorPolicyRequested?.Invoke(shownSpectators.Mode, null, Delay(evt.newValue));
            });
            spectatorPassword.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (KeyCode.Return or KeyCode.KeypadEnter) || spectatorPassword.value.Length == 0) return;
                SpectatorPolicyRequested?.Invoke(Mode(spectatorMode.value), spectatorPassword.value, Delay(spectatorDelay.value));
                spectatorPassword.value = string.Empty;
            }, TrickleDown.TrickleDown);

            Heading(spectators, "@ui.match.spectators").AddToClassList("c3-custom-game-rule-group");
            spectators.Add(SettingRow(mode?.Label ?? "@ui.match.spectators", spectatorMode, spectatorModeText));
            passwordRow = SettingRow("@ui.match.room_password", spectatorPassword, null);
            passwordRow.style.display = DisplayStyle.None;
            spectators.Add(passwordRow);
            spectators.Add(SettingRow(delay?.Label ?? "@ui.match.spectator_delay", spectatorDelay, spectatorDelayText));
            spectatorsFixed.AddToClassList("c3-match-rules-note");
            spectators.Add(spectatorsFixed);
        }

        // A group's title over its rule, as the room's rules panel heads
        // them (C3CustomGameV2.uss).
        private static Label Heading(VisualElement group, string title)
        {
            var heading = new C3LocalizedLabel(title);
            heading.AddToClassList("c3-section-title");
            heading.AddToClassList("c3-custom-game-rule-heading");
            if (group.childCount != 0) heading.AddToClassList("c3-custom-game-rule-group");
            group.Add(heading);
            group.Add(new C3Rule());
            return heading;
        }

        private static VisualElement SettingRow(string label, VisualElement control, Label? readOnly)
        {
            var row = new VisualElement();
            row.AddToClassList("c3-match-rules-row");
            var name = new C3LocalizedLabel(label);
            name.AddToClassList("unity-base-field__label");
            row.Add(name);
            control.AddToClassList("c3-match-rules-value");
            row.Add(control);
            if (readOnly != null)
            {
                readOnly.AddToClassList("c3-match-rules-value");
                row.Add(readOnly);
            }
            return row;
        }

        private static C3SpectatorsRule Mode(string name) =>
            C3MatchRules.FindRule("spectators").TryParse(name, out object value) ? (C3SpectatorsRule)value : C3SpectatorsRule.Off;

        private static C3SpectatorDelayRule Delay(string name) =>
            C3MatchRules.FindRule("spectator-delay").TryParse(name, out object value)
                ? (C3SpectatorDelayRule)value : C3SpectatorDelayRule.NoDelay;

        // Who may watch: editable for the host, read for everyone else.
        public void ShowSpectators(C3SpectatorsView view)
        {
            shownSpectators = view;
            spectators.style.display = DisplayStyle.Flex;
            string mode = C3MatchRules.FindRule("spectators").TextFromId((int)view.Mode);
            string delay = C3MatchRules.FindRule("spectator-delay").TextFromId((int)view.Delay);
            spectatorMode.SetValueWithoutNotify(mode);
            spectatorDelay.SetValueWithoutNotify(delay);
            spectatorModeText.text = Shown(spectatorMode, mode);
            spectatorDelayText.text = Shown(spectatorDelay, delay);
            bool editable = view.Editable && view.Fixed == null;
            spectatorMode.style.display = spectatorDelay.style.display = editable ? DisplayStyle.Flex : DisplayStyle.None;
            spectatorModeText.style.display = spectatorDelayText.style.display = editable ? DisplayStyle.None : DisplayStyle.Flex;
            passwordRow.style.display = editable && view.Mode == C3SpectatorsRule.Password ? DisplayStyle.Flex : DisplayStyle.None;
            spectatorsFixed.text = view.Fixed ?? string.Empty;
            spectatorsFixed.style.display = view.Fixed == null ? DisplayStyle.None : DisplayStyle.Flex;
        }

        // A select's value as its list names it.
        private string Shown(C3Select select, string value) =>
            select.ChoiceLabels != null && select.ChoiceLabels.TryGetValue(value, out var label)
                ? label.Key != null ? text.Key(label.Key, label.Text) : label.Text
                : value;
    }

    // The match's map as the rules window's Map section shows it.
    public sealed class C3MatchMapView
    {
        // generated: the generated match's map settings, null for a loaded
        // map; seasons: the seasons its ground shows by the generator's
        // numbers, more than one where a mixed map split it; presets: the
        // lobby's, whose generators name the settings' fields; labels: the
        // text of their choices' keys this player's own texts lack
        // (C3RoomOptions.Labels).
        public C3MatchMapView(string name, MapParameters? generated, IReadOnlyList<int> seasons, C3MatchPresets? presets = null,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? labels = null)
        {
            Name = name;
            Generated = generated;
            Seasons = seasons;
            Presets = presets;
            Labels = labels;
        }

        public string Name { get; }
        public MapParameters? Generated { get; }
        public C3MatchPresets? Presets { get; }
        public IReadOnlyList<int> Seasons { get; }
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Labels { get; }
    }

    // Who may watch, as the rules window's Spectators group shows it (C3MatchRulesWindow.ShowSpectators).
    public sealed class C3SpectatorsView
    {
        public C3SpectatorsRule Mode { get; set; }
        public C3SpectatorDelayRule Delay { get; set; }
        public bool HasPassword { get; set; }
        // The host may change them.
        public bool Editable { get; set; }
        // Why who may watch can't change in this match; null when it can.
        public string? Fixed { get; set; }
    }
}
