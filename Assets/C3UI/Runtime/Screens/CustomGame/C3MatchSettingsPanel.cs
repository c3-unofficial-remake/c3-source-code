// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3MapGenerator;
using C3Presentation;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    // The Custom Game settings column: map fields, additional rules and the
    // generated map preview, built from the room's options (C3RoomOptions).
    // Custom Game and the LAN room bind it to their own layout's markup
    // ("fields", "map-preview", "generation-status").
    internal sealed class C3MatchSettingsPanel : IDisposable
    {
        // Tests pin it: some generator seeds fail.
        private readonly System.Random seeds;

        // The expanded layout's rule rows by option key: column, the heading
        // that opens a group, and a label of the layout's own. An option it
        // does not place goes last in the right column.
        [C3Runtime.C3ProcessShared("constant table")]
        internal static readonly (string Key, string Column, string? Heading, string? Label)[] ExpandedLayout =
        {
            ("peace-time", "rule-fields-left", "@ui.custom_game.start", null),
            ("starting-units", "rule-fields-left", null, "@ui.custom_game.starting_units"),
            ("cannons", "rule-fields-left", "@ui.custom_game.military", "@ui.custom_game.artillery"),
            ("century", "rule-fields-left", null, "@ui.custom_game.century"),
            ("balloon", "rule-fields-left", null, "@ui.custom_game.balloons"),
            ("mortars", "rule-fields-left", null, null),
            ("fleet", "rule-fields-left", null, null),
            ("paid-walls", "rule-fields-left", null, null),
            ("unreachable-construction", "rule-fields-left", null, null),
            ("squads-in-ships", "rule-fields-left", null, null),
            ("patrol", "rule-fields-left", null, null),
            ("capture", "rule-fields-left", null, null),
            ("capture-outcome", "rule-fields-left", null, null),
            ("downloads", "rule-fields-left", null, null),
            ("market-dip", "rule-fields-right", "@ui.custom_game.economy", "@ui.custom_game.market_diplomacy"),
            ("resource-transfers", "rule-fields-right", null, null),
            ("shortages", "rule-fields-right", null, null),
            ("limit", "rule-fields-right", null, null),
            ("victory", "rule-fields-right", "@ui.custom_game.match_flow", null),
            ("time-limit", "rule-fields-right", null, null),
            ("defeat", "rule-fields-right", null, null),
            ("game-speed", "rule-fields-right", null, null),
            ("pauses", "rule-fields-right", null, null),
            ("start-paused", "rule-fields-right", null, null),
            ("cheats", "rule-fields-right", null, null),
            ("helpers", "rule-fields-right", null, null),
            ("hide-names", "rule-fields-right", "@ui.custom_game.privacy", null),
            ("hide-scores", "rule-fields-right", null, null),
            ("spectator-view", "rule-fields-right", null, null),
            ("spectators", "rule-fields-right", null, null),
            ("spectator-delay", "rule-fields-right", null, null),
            // After Match flow; a room, whose Privacy follows Match flow,
            // shows them in the left column instead (EnvironmentColumn).
            ("time-of-day", "rule-fields-right", "@ui.custom_game.environment", null),
            ("day-cycle", "rule-fields-right", null, null),
            ("weather", "rule-fields-right", null, null),
            ("weather-strength", "rule-fields-right", null, null)
        };

        // Where the environment rules go: under Match flow, or at the end of
        // the left column where Privacy already lengthens the right, so the
        // two columns come out about as tall.
        private static string EnvironmentColumn(C3RoomOptions options) =>
            options.Find("hide-names") != null ? "rule-fields-left" : "rule-fields-right";

        private const string AdjustableSpeed = "adjustable-speed";
        // Fields other code finds by name; the others are named by key.
        private static readonly IReadOnlyDictionary<string, string> FieldNames = new Dictionary<string, string>
        {
            ["resources"] = "starting-resources", ["mines"] = "map-resources", ["map-preview"] = "map-preview-mode"
        };
        // The fields of the shown generator, which come and go with it
        // (SyncGeneratorFields); the others are made once.
        private readonly List<string> generatorFields = new();
        private readonly VisualElement fieldList;

        // Changing one of these generates another map.
        private static bool TerrainKey(string key) => key is "start-points" || C3RoomOptions.GeneratorField(key);

        private readonly Func<MapParameters, Task<GeneratedMap>> generateMap;
        private readonly Func<GeneratedMap, CancellationToken, Task<Texture2D>> createPreview;
        // The presets of the rules shown (C3MatchPresets), and what a fresh
        // Custom Game starts with under them: a field off it shows marked.
        private C3MatchPresets presets;
        private C3MatchRules? roomRules;
        private C3LobbyMap? roomMap;
        private C3PresetLoadException? roomPresetFailure;
        private (IReadOnlyList<C3AddonNeed> Addons, C3MatchRules Rules)? savedPresets;
        private C3AddonRegistry? presetRegistry;
        private CancellationTokenSource? presetCancellation;
        private Task presetLoad = Task.CompletedTask;
        private C3MatchRules? rulesAfterPresetLoad;
        private bool restoreLastGame;
        private readonly bool includeLocalGenerators;
        internal C3MatchPresets Presets => presets;
        internal Task PresetsLoaded => presetLoad;
        internal C3PresetLoadException? PresetFailure { get; private set; }
        internal bool PresetsPending { get; private set; }
        internal event Action? PresetFailureChanged;
        private IReadOnlyDictionary<string, string> defaults;

        // generator: the one whose fields the settings hold, by default
        // the first, which is also the default generator.
        private static Dictionary<string, string> DefaultsOf(C3MatchPresets presets, string? generator = null)
        {
            C3LobbyMap fresh = C3LobbyMap.Fresh(new System.Random(0));
            if (generator != null) fresh = fresh.WithValues(new Dictionary<string, string> { [C3MapSettings.Generator] = generator });
            Dictionary<string, string> settings = Settings(C3RoomOptions.Fit(presets, fresh),
                presets.Complete(C3MatchRules.Default.OnGeneratedMap()), presets);
            if (presets.GeneratorOf((string?)null) is { } first) settings[C3MapSettings.Generator] = first.Id;
            return settings;
        }

        // A field with nothing to choose: Generator with one generator, a
        // generator's field with one value besides Random.
        internal static bool Hidden(C3RoomOption option) => C3RoomOptions.GeneratorField(option.Key) &&
            option.Values.Count(value => value.Name != C3SettingField.Random) <= 1;

        // The rules a match gets from whoever sets them here: the common
        // addons turned on in the settings, which bring
        // the generators.
        internal static C3MatchRules AddonRules(C3Process process) =>
            C3WorldCatalogLoader.LocalRules(process.Install.Addons, process.Settings.Current);
        private const string ChangedClass = "c3-setting-changed";

        // Custom Game is its own server: it builds its options from the
        // install's terrain types. A room shows its server's (Options).
        private int? terrainTypes;
        private readonly Task<int>? installedTerrainTypes;
        // Custom Game's settings before the player's change, which the
        // generator's resolve is told of when they are fitted (FitValues).
        private C3LobbyMap? changedFrom;
        private C3RoomOptions options;
        // Every map setting and rule by key, as the records name them; the
        // option fields show and change some of them.
        private readonly Dictionary<string, string> values;
        private readonly Dictionary<string, C3Select> optionFields = new();
        // The source (C3UiText.Translate) each field's label shows.
        private readonly Dictionary<string, string> fieldLabels = new();
        private readonly C3Select playerCount, startPositions, mapPreview;
        private readonly C3IconButton refresh, shuffle;
        private readonly C3Tooltip buttonTooltip = new();
        private readonly VisualElement owner;
        private readonly C3SkinHeader settingsHeading;
        // The expanded layout's saved presets of the map and of the rules.
        private readonly C3PresetSelect? mapPresets, rulesPresets;
        // The heading each rule shows under; in the compact layout the
        // Additional Options label for every rule.
        private readonly Dictionary<string, Label> ruleHeadings = new();
        private readonly Label? resourcesHeading;
        private readonly C3SpawnPreview spawnPreview;
        private readonly List<(int Seat, int Team, int Color)> roster = new();
        private int[] assignments = Enumerable.Repeat(-1, C3LobbyState.MaximumPlayers).ToArray();
        private int fixedPlayerCount;
        private int assignmentSeed;
        private bool externalAssignments;
        private bool readOnly;
        private C3ConfirmDialog? mapConfirmation;
        private readonly C3Select? additional, additionalOptions;
        private readonly Label? additionalLabel;
        private string activeOption;
        private readonly bool expanded;
        // The expanded layout's rule columns, whose boxes FitRuleBoxes lines up.
        private readonly VisualElement? ruleFields;
        // The expanded layout's Adjustable speed: a gear on the Game speed row.
        private readonly C3Checkbox? adjustableSpeed;
        private readonly Label generationStatus;
        // Over the preview while a save fixes the map.
        private readonly Label saveStatus;
        // Over the preview, in place of its other status, while the pick
        // goes to the room's server: the room stays usable meanwhile.
        private readonly Label transferStatus;
        private string? shownSave;
        private bool unplayedSave;
        // The save shown, by its pick (ShowSave); null: the generated map.
        private string? shownPick;
        // Counts each time another save, or none, closed the rules editors:
        // an editor still opening then was asked for the rules before it.
        private int savesShown;
        private bool fromMap;
        private readonly IVisualElementScheduledItem generationSchedule;
        private int randomKey0;
        private int randomKey1;
        private int players;
        private MapParameters? pendingParameters;
        private MapParameters requestedParameters = null!;
        private TaskCompletionSource<GeneratedMap> mapCompletion = new();
        private CancellationTokenSource? previewCancellation;
        private Texture2D? previewTexture;
        private int version;
        private bool generating;
        private bool launching;
        private bool disposed;
        private C3SettingsValues previewSettings;
        private readonly C3Process process;
        private readonly C3UiText text;
        // The country and content rules' rows and windows (C3MatchRulesWindows).
        private Label? poolSummary;
        private Label? restrictionsSummary;
        private C3NationPoolPopup? poolPopup;
        private C3RestrictionsWindow? restrictionsWindow;
        // The restrictions' lists of the catalogs and locale they were built for.
        private (C3WorldCatalogs Catalogs, string Locale, Task<C3RestrictionLists> Lists)? restrictionLists;

        // terrainTypes: Custom Game's install, which offers its own options;
        // null for a room, whose server sends them (Options).
        public C3MatchSettingsPanel(
            C3Process process,
            C3UiText text,
            VisualElement owner,
            Func<MapParameters, Task<GeneratedMap>> generateMap,
            Func<GeneratedMap, CancellationToken, Task<Texture2D>> createPreview,
            int randomKey0,
            int randomKey1,
            int players,
            int? terrainTypes = null,
            System.Random? seeds = null,
            bool includeLocalGenerators = true,
            Task<int>? installedTerrainTypes = null)
        {
            this.process = process;
            this.text = text;
            this.seeds = seeds ?? new System.Random();
            previewSettings = process.Settings.Current;
            this.owner = owner;
            this.terrainTypes = terrainTypes;
            this.installedTerrainTypes = installedTerrainTypes;
            this.includeLocalGenerators = includeLocalGenerators;
            this.players = players;
            this.generateMap = generateMap;
            this.createPreview = createPreview;
            this.randomKey0 = randomKey0;
            this.randomKey1 = randomKey1;
            Task<C3MatchPresets> basePresets = C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, C3MatchRules.Default,
                includeLocalGenerators: false);
            presets = basePresets.IsCompletedSuccessfully ? basePresets.Result : C3MatchPresets.None;
            defaults = DefaultsOf(presets);
            values = new Dictionary<string, string>(defaults);
            options = C3RoomOptions.Build(presets, Map, Least, terrainTypes, room: terrainTypes == null);
            expanded = owner.Q<VisualElement>("rule-fields") != null;
            settingsHeading = owner.Q<C3SkinHeader>("settings-heading");
            if (!expanded) settingsHeading.SetTitleKey("settings.text.header", "Settings");
            fieldList = owner.Q<VisualElement>("fields");
            C3Tooltip.Prefer(fieldList, C3TooltipPlacement.Beside);
            foreach (C3RoomOption option in options.Options.Where(option =>
                         MainField(option.Key) && !C3RoomOptions.GeneratorField(option.Key)))
            {
                optionFields[option.Key] = AddSelect(fieldList, option.Label,
                    FieldNames.TryGetValue(option.Key, out string name) ? name : option.Key);
                fieldLabels[option.Key] = option.Label;
            }
            playerCount = optionFields["start-points"];
            mapPreview = optionFields["map-preview"];
            startPositions = optionFields["start-positions"];
            if (expanded)
            {
                C3Tooltip.Prefer(owner.Q<VisualElement>("rule-fields"), C3TooltipPlacement.Beside);
                Label? heading = null;
                var rows = ExpandedLayout.Where(row => options.Find(row.Key) != null || C3ContentSelects.IsSelect(row.Key))
                    .Select(row => C3MatchRules.SetsStartSky(row.Key) ? (row.Key, Column: EnvironmentColumn(options), row.Heading, row.Label) : row)
                    .ToList();
                foreach (C3RoomOption option in options.Options)
                    if (!MainField(option.Key) && option.Key != AdjustableSpeed && rows.All(row => row.Key != option.Key))
                        rows.Add((option.Key, "rule-fields-right", null, null));
                foreach (var row in rows)
                {
                    VisualElement column = owner.Q<VisualElement>(row.Column);
                    if (row.Heading != null)
                    {
                        var title = new C3LocalizedLabel(row.Heading)
                        {
                            name = "rule-heading-" + row.Heading[(row.Heading.LastIndexOf('.') + 1)..].Replace('_', '-')
                        };
                        title.AddToClassList("c3-custom-game-rule-heading");
                        title.AddToClassList("c3-section-title");
                        if (column.childCount != 0) title.AddToClassList("c3-custom-game-rule-group");
                        column.Add(title);
                        column.Add(new C3Rule());
                        heading = title;
                    }
                    if (heading != null) ruleHeadings[row.Key] = heading;
                    string fieldLabel = row.Label ?? options.Find(row.Key)?.Label ?? string.Empty;
                    C3Select control = AddSelect(column, fieldLabel, "rule-" + row.Key);
                    optionFields[row.Key] = control;
                    fieldLabels[row.Key] = fieldLabel;
                    // A rule whose label alone does not say what it does
                    // explains itself in its label's .hint text.
                    if (row.Key is "spectator-view" or "spectators" or "spectator-delay" or "squads-in-ships" or "helpers" or "unreachable-construction")
                    {
                        string label = options.Find(row.Key)!.Label;
                        buttonTooltip.Bind(control.labelElement, () => new C3TooltipContent(
                            new C3TooltipName(text.Translate(label)), description: text.Translate(label + ".hint")));
                    }
                    if (row.Key == "game-speed" && options.Find(AdjustableSpeed) != null)
                    {
                        // Between label and box; the lobby's host gear, with
                        // its insets (C3LobbyRoomScreen).
                        adjustableSpeed = new C3Checkbox { name = "adjustable-speed" };
                        adjustableSpeed.ShowArt("hud-material://btn.waitingtosubmitaliance.normal", new Vector4(0, 0, 2, 2));
                        control.Insert(1, adjustableSpeed);
                        if (heading != null) ruleHeadings[AdjustableSpeed] = heading;
                        buttonTooltip.Bind(adjustableSpeed, () => new C3TooltipContent(
                            new C3TooltipName(text.Translate("@ui.match.adjustable_speed")),
                            description: text.Translate("@ui.match.adjustable_speed.hint")));
                        BindRuleCheckbox(adjustableSpeed);
                    }
                    if (row.Key == "starting-units")
                    {
                        C3Select resources = optionFields["resources"];
                        resources.RemoveFromHierarchy();
                        column.Add(resources);
                        resourcesHeading = heading;
                    }
                }
                activeOption = string.Empty;
                // At the Game rules heading's end.
                C3SkinHeader rulesHeading = owner.Q<VisualElement>("rules").Q<C3SkinHeader>();
                rulesHeading.TitleLabel.style.flexGrow = 1;
                rulesHeading.Add(RestrictionsRow());
                ruleFields = owner.Q<VisualElement>("rule-fields");
                ruleFields.RegisterCallback<GeometryChangedEvent>(_ => FitRuleBoxes());
            }
            else
            {
                // Over the additional options: no option, so no category.
                fieldList.Add(RestrictionsRow());
                additionalLabel = new C3LocalizedLabel("customgame.text.additional", "Additional Options");
                additionalLabel.AddToClassList("c3-custom-game-additional-label");
                fieldList.Add(additionalLabel);
                additional = new C3Select(string.Empty, new List<string>()) { name = "additional" };
                fieldList.Add(additional);
                additionalOptions = AddSelect(fieldList, string.Empty, "additional-options");
                // The compact list keeps them as additional options; each
                // shows in place of the value box while its category is.
                foreach (string key in CompactAdditional)
                {
                    C3Select moved = optionFields[key];
                    moved.RemoveFromHierarchy();
                    fieldList.Add(moved);
                }
                activeOption = AdditionalKeys().First();
                additional.RegisterValueChangedCallback(evt =>
                {
                    if (evt.target != additional) return;
                    activeOption = additional.value;
                    Refresh();
                });
            }

            spawnPreview = new C3SpawnPreview(owner.Q("preview-surface").contentContainer, MovePlayer, process);
            spawnPreview.Drawn += (stroke, sequence, offset, points) => MapDrawn?.Invoke(stroke, sequence, offset, points);
            spawnPreview.Pinged += point => MapPinged?.Invoke(point);
            shuffle = new C3IconButton("shuffle") { name = "shuffle-assignment" };
            refresh = new C3IconButton("refresh") { name = "refresh-map" };
            buttonTooltip.Bind(shuffle, () => new C3TooltipContent(
                new C3TooltipName(text.Translate("@ui.spawn.shuffle")), description: text.Translate("@ui.spawn.shuffle_hint")));
            buttonTooltip.Bind(refresh, () => new C3TooltipContent(
                new C3TooltipName(text.Translate("@ui.spawn.refresh")), description: text.Translate("@ui.spawn.refresh_hint")));
            // In the label's column, so the box keeps its column.
            var startLabel = new VisualElement { name = "start-positions-label" };
            startPositions.Insert(0, startLabel);
            startLabel.Add(startPositions.labelElement);
            startLabel.Add(shuffle);
            if (!expanded)
            {
                // In the value slot the category names them: no caption; the
                // shuffle stays beside the box.
                foreach (string key in CompactAdditional) optionFields[key].labelElement.RemoveFromHierarchy();
                startLabel.style.flexGrow = 0;
                startLabel.style.flexBasis = StyleKeyword.Auto;
                shuffle.style.marginLeft = 0;
            }
            settingsHeading.Add(refresh);
            refresh.clicked += () => ConfirmMapChange(() =>
            {
                C3LobbyMap fresh = C3LobbyMap.Fresh(this.seeds);
                this.randomKey0 = fresh.Randkey0;
                this.randomKey1 = fresh.Randkey1;
                ClearAssignments();
                RequestGeneration();
                Changed?.Invoke();
            });
            shuffle.clicked += () =>
            {
                if (StartMode == C3StartPositions.Manual)
                {
                    ShuffleManual();
                    return;
                }
                assignmentSeed++;
                DrawAssignments();
                Changed?.Invoke();
            };
            generationStatus = owner.Q<Label>("generation-status");
            // A refusal's recommended addons link to their Workshop pages (MoreStarts).
            C3WorkshopLinks.Links(generationStatus, C3TextColors.Link, C3TextColors.LinkHover,
                () => C3WorkshopLinks.FromSteam(process.Install));
            C3UiText.ApplyKey(generationStatus, "progressbar.generatingterrain", "Generating terrain...", text);
            saveStatus = new Label { name = "save-status" };
            saveStatus.AddToClassList("c3-custom-game-generation-status");
            saveStatus.style.display = DisplayStyle.None;
            generationStatus.parent.Add(saveStatus);
            transferStatus = new Label { name = "transfer-status" };
            transferStatus.AddToClassList("c3-custom-game-generation-status");
            transferStatus.style.display = DisplayStyle.None;
            generationStatus.parent.Add(transferStatus);

            Changed += RefreshMarkers;
            Changed += RefreshStarts;
            generationSchedule = owner.schedule.Execute(BeginGeneration);
            generationSchedule.Pause();
            BindTerrainSelect(playerCount, "start-points");
            startPositions.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != startPositions) return;
                values["start-positions"] = evt.newValue;
                DrawAssignments();
                RefreshAssignmentControls();
                Changed?.Invoke();
            });
            mapPreview.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != mapPreview) return;
                if (shownSave != null)
                {
                    // A save fixes the map and its starts: the preview only
                    // changes what it shows. Manual needs the full preview.
                    SetPreview(evt.newValue);
                    RefreshAssignmentControls();
                    Changed?.Invoke();
                    return;
                }
                string proposed = evt.newValue;
                mapPreview.SetValueWithoutNotify(evt.previousValue);
                ConfirmPlacementLoss("@ui.spawn.confirm_clear_message", () =>
                {
                    SetPreview(proposed);
                    if (PreviewMode != C3MapPreview.Full)
                    {
                        // Whatever was shown before stops predicting the start.
                        assignmentSeed++;
                        ClearAssignments();
                        if (PreviewMode == C3MapPreview.Hidden)
                        {
                            C3LobbyMap fresh = C3LobbyMap.Fresh(this.seeds);
                            this.randomKey0 = fresh.Randkey0;
                            this.randomKey1 = fresh.Randkey1;
                            RequestGeneration();
                        }
                        else DrawAssignments();
                    }
                    RefreshAssignmentControls();
                    Changed?.Invoke();
                });
            });
            foreach ((string key, C3Select control) in optionFields)
            {
                if (key is "start-positions" or "map-preview" || TerrainKey(key)) continue;
                BindRuleSelect(control, () => key);
            }
            foreach ((string key, C3Select control) in optionFields)
            {
                control.Proposed += choice => Proposed?.Invoke(key, choice);
                BindPoint(control, () => key);
            }
            if (additionalOptions != null)
            {
                BindRuleSelect(additionalOptions, () => activeOption);
                additionalOptions.Proposed += choice => Proposed?.Invoke(activeOption, choice);
                BindPoint(additionalOptions, () => activeOption);
                if (additional != null) BindPoint(additional, () => activeOption);
            }
            ReloadPresets();
            owner.RegisterCallback<AttachToPanelEvent>(_ => generationSchedule.ExecuteLater(1));
            process.Settings.Changed += RefreshPreview;
            process.Settings.Changed += ReloadPresetsForSettings;
            process.Install.Overrides.Changed += RefreshAssetPreview;
            if (expanded)
            {
                mapPresets = new C3PresetSelect(process, text, C3PresetKind.Map, this, settingsHeading, LastGameMapPreset);
                rulesPresets = new C3PresetSelect(process, text, C3PresetKind.Match, this, owner.Q<C3SkinHeader>("rules-heading"),
                    LastGameRulesPreset);
            }
            RequestGeneration();
        }

        // The preset selects show what the settings hold now and who may apply one.
        private void RefreshPresets()
        {
            foreach (C3PresetSelect? presets in new[] { mapPresets, rulesPresets })
                if (presets != null) presets.CanApply = TakesPresets;
        }

        internal C3PresetSelect? MapPresets => mapPresets;

        // The saved preset a panel holds unchanged, or null.
        internal string? PresetOf(C3PresetKind kind) =>
            (kind == C3PresetKind.Map ? mapPresets : rulesPresets)?.CurrentPreset;
        internal C3PresetSelect? RulesPresets => rulesPresets;

        // A field whose change makes another map: confirmed where it loses
        // manual placements, then generated.
        private void BindTerrainSelect(C3Select control, string key)
        {
            control.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != control) return;
                string proposed = evt.newValue;
                control.SetValueWithoutNotify(evt.previousValue);
                ConfirmMapChange(() =>
                {
                    if (!control.choices.Contains(proposed)) return;
                    if (terrainTypes != null) changedFrom = Map;
                    values[key] = proposed;
                    if (key == C3MapSettings.Generator) Remember();
                    if (StartMode != C3StartPositions.Manual) assignmentSeed++;
                    ClearAssignments();
                    Refresh();
                    RequestGeneration();
                    Changed?.Invoke();
                });
            });
        }

        // Another generator picked: a field it shows that the last did not
        // takes its saved value, whichever generator it was saved under
        // (C3LastGameSettings.Merged); FitValues drops what it does not
        // take. A room's server fits what the host sends.
        private void Remember()
        {
            IReadOnlyDictionary<string, string>? saved = C3LastGameSettings.Map(process);
            foreach ((string field, string value) in saved ?? new Dictionary<string, string>())
                if (C3RoomOptions.GeneratorField(field) && field != C3MapSettings.Generator && !values.ContainsKey(field))
                    values[field] = value;
        }

        // The values hold the shown generator's fields, each a value it
        // offers, and none of another generator's; the defaults follow.
        // A room's server fits its map itself (C3LobbyState): here only
        // the fields its options no longer list go.
        private void FitValues()
        {
            if (terrainTypes == null)
            {
                foreach (string key in values.Keys.Where(key => C3RoomOptions.GeneratorField(key) && options.Find(key) == null).ToList())
                    values.Remove(key);
                defaults = DefaultsOf(presets, values.GetValueOrDefault(C3MapSettings.Generator));
                return;
            }

            C3LobbyMap fitted = C3RoomOptions.Fit(presets, Map, changedFrom);
            changedFrom = null;
            foreach (string key in values.Keys.Where(C3RoomOptions.GeneratorField).ToList()) values.Remove(key);
            foreach ((string key, string value) in fitted.Values) values[key] = value;
            values["start-points"] = fitted.PlayerCount.ToString(CultureInfo.InvariantCulture);
            defaults = DefaultsOf(presets, values.GetValueOrDefault(C3MapSettings.Generator));
        }

        // A select a field of the options' generator: the selects of
        // another generator's fields go.
        private void SyncGeneratorFields()
        {
            List<string> wanted = options.Options.Select(option => option.Key).Where(C3RoomOptions.GeneratorField).ToList();
            if (wanted.SequenceEqual(generatorFields)) return;
            foreach (string key in generatorFields)
            {
                optionFields[key].RemoveFromHierarchy();
                optionFields.Remove(key);
                fieldLabels.Remove(key);
            }
            generatorFields.Clear();
            int at = 0, shown = 0, afterThird = 0;
            foreach (string key in wanted)
            {
                string label = expanded && key == "mines" ? "@ui.custom_game.map_resources" : options.Find(key)!.Label;
                var select = new C3Select(label, new List<string>())
                    { name = FieldNames.TryGetValue(key, out string name) ? name : key, BrowseOnly = readOnly };
                fieldList.Insert(at++, select);
                if (key != C3MapSettings.Generator && !Hidden(options.Find(key)!) && ++shown == 3) afterThird = at;
                BindTerrainSelect(select, key);
                select.Proposed += proposal => Proposed?.Invoke(key, proposal);
                BindPoint(select, () => key);
                optionFields[key] = select;
                fieldLabels[key] = label;
                generatorFields.Add(key);
            }

            // The original lists the starting resources fourth, after three
            // shown map settings; the expanded layout has them among the
            // rules, and the minerals last of the map's own.
            if (optionFields.TryGetValue("resources", out C3Select? resources) && resources.parent == fieldList)
            {
                resources.RemoveFromHierarchy();
                fieldList.Insert(shown >= 3 ? afterThird : wanted.Count, resources);
            }
            if (expanded && optionFields.TryGetValue("mines", out C3Select? mines))
            {
                mines.RemoveFromHierarchy();
                fieldList.Insert(fieldList.IndexOf(playerCount), mines);
            }
        }

        // The player changed a field.
        public event Action? Changed;
        public event Action<IReadOnlyList<int>>? AssignmentsChanged;
        // Manual seats left unplaced draw a free point at the start.
        public bool CanStart => !PresetsPending && PresetFailure == null &&
            (StartMode == C3StartPositions.Manual || roster.All(player => assignments[player.Seat] >= 0)) &&
            (StartMode == C3StartPositions.Manual || !NeedsPoints || GeneratedMap != null) && !mapCompletion.Task.IsFaulted;
        // The map was asked for anew, arrived or failed: CanStart may have changed.
        public event Action? GenerationChanged;

        // A refusal in the player's language: its key's text with each
        // %name% place filled, a value behind "@" by its own text.
        internal static string RefusalText(C3UiText text, GeneratorRefusal refusal)
        {
            string message = text.Key(refusal.Key, refusal.Key);
            foreach ((string name, string value) in refusal.Arguments) message = message.Replace("%" + name + "%", text.Translate(value));
            return message;
        }

        // Past the generator's own start points, the addons that take more
        // (C3Generator.MoreStarts), as rich text with each Workshop mod linked
        // to its page: those this install has turned off, else those it
        // lacks; null where the refusal names none or every one is on.
        internal string? MoreStarts(GeneratorRefusal refusal)
        {
            if (!refusal.Arguments.TryGetValue(C3MapGeneration.MoreStartsArgument, out string? ids)) return null;
            C3AddonRegistry registry = process.Install.Addons;
            var enabled = new HashSet<string>(C3MatchRules.EnabledAddons(registry, process.Settings.Current));
            IReadOnlyList<C3GeneratorAddon> known = presets.GeneratorOf(values)?.MoreStarts ?? Array.Empty<C3GeneratorAddon>();
            var off = new List<string>();
            var absent = new List<string>();
            foreach (string id in ids.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (enabled.Contains(id)) continue;
                C3Addon? held = registry.Versions(id).FirstOrDefault();
                string name = held?.Name ?? known.FirstOrDefault(addon => addon.Id == id)?.Name ?? id;
                (held != null ? off : absent).Add(C3WorkshopLinks.Name(id, name, C3TextColors.Link));
            }

            string maximum = refusal.Arguments.TryGetValue("maximum", out string? most) ? most : string.Empty;
            return off.Count > 0
                ? string.Format(C3TextMarkup.Escape(text.Key("ui.map.more_starts.enable",
                    "More than {1} separate start points need {0}, which you have but is off: turn it on in Addons.")),
                    string.Join(", ", off), maximum)
                : absent.Count > 0
                    ? string.Format(C3TextMarkup.Escape(text.Key("ui.map.more_starts.install",
                        "More than {1} separate start points need a Steam Workshop mod with maps for them: subscribe to {0} and turn it on in Addons.")),
                        string.Join(", ", absent), maximum)
                    : null;
        }

        // What the room's server offers; a room shows them, Custom Game
        // offers its own.
        public C3RoomOptions Options
        {
            set
            {
                options = value;
                Refresh();
                RefreshAssignmentControls();
            }
        }

        public IReadOnlyList<int> SpawnPoints(System.Random random) => C3SpawnAssignment.FillUnassigned(
            roster.Select(player => assignments[player.Seat]).ToArray(), requestedParameters.Players, random, Teams);

        private int[] Teams => roster.Select(player => player.Team).ToArray();
        // Whether the draw needs the map's start points: allies start nearby.
        private bool NeedsPoints => C3SpawnAssignment.NeedsPoints(Teams, StartMode);
        // The start points the playing countries take: one each, or one a
        // team when allies share; and the fewest they can take.
        private int Starts => roster.Count == 0 ? players : Math.Max(1, C3SpawnAssignment.Starts(Teams, StartMode));
        // Before the roster arrives nothing is known to need more than one.
        private int Least => roster.Count == 0 ? 1 : Math.Max(1, C3SpawnAssignment.Least(Teams, StartMode));
        private (int Starts, C3StartPositions Mode)? shownStarts;

        // The roster or Start positions changed: Auto takes as many start
        // points as the countries now need, and the draw follows the mode.
        private void RefreshStarts()
        {
            if (shownStarts == (Starts, StartMode)) return;
            bool placement = shownStarts?.Mode != StartMode;
            shownStarts = (Starts, StartMode);
            int chosen = int.Parse(values["start-points"]);
            if (chosen > 0 && chosen < Least) values["start-points"] = Least.ToString();
            Refresh();
            if (requestedParameters.Players != Map.SpawnCount(Starts))
            {
                ClearAssignments();
                RequestGeneration();
            }
            else if (placement) DrawAssignments();
        }

        public VisualElement PlayerCell(VisualElement control, int seat) => spawnPreview.PlayerCell(control, seat);
        public void BindPlayerDrag(VisualElement element, int seat) => spawnPreview.BindPlayer(element, seat);

        public void SetRoster(IReadOnlyList<(int Seat, int Team, int Color)> players, IReadOnlyList<int>? shared = null)
        {
            bool changed = !roster.Select(player => (player.Seat, player.Team)).SequenceEqual(players.Select(player => (player.Seat, player.Team)));
            roster.Clear();
            roster.AddRange(players);
            RefreshStarts();
            if (shared != null)
            {
                externalAssignments = true;
                assignments = Enumerable.Repeat(-1, C3LobbyState.MaximumPlayers).ToArray();
                for (int i = 0; i < shared.Count; i++) assignments[i] = shared[i];
            }
            else if (changed)
            {
                for (int seat = 0; seat < assignments.Length; seat++)
                    if (!roster.Any(player => player.Seat == seat)) assignments[seat] = -1;
                if (StartMode == C3StartPositions.Manual)
                {
                    // A player who changed team leaves the other team's point.
                    int[] kept = C3SpawnAssignment.Untangle(roster.Select(player => assignments[player.Seat]).ToArray(), Teams,
                        requestedParameters.Players);
                    for (int index = 0; index < roster.Count; index++) assignments[roster[index].Seat] = kept[index];
                }
                DrawAssignments();
            }
            ShowAssignments();
        }

        private C3StartPositions StartMode => C3MatchArgument.ParseEnum<C3StartPositions>(values["start-positions"]);
        public C3MapPreview PreviewMode => C3MatchArgument.ParseEnum<C3MapPreview>(values["map-preview"]);

        // Manual needs the full preview: any other falls back to Random.
        private void SetPreview(string preview)
        {
            values["map-preview"] = preview;
            if (PreviewMode != C3MapPreview.Full && StartMode == C3StartPositions.Manual)
                values["start-positions"] = C3MatchArgument.EnumName(C3StartPositions.Random);
        }

        private void DrawAssignments()
        {
            if (!externalAssignments && StartMode != C3StartPositions.Manual)
            {
                IReadOnlyList<GeneratorVector2> points = GeneratedMap?.PlayerSpawns ?? new GeneratorVector2[Map.Parameters(Starts).Players];
                if (points.Count >= Starts)
                {
                    int[] drawn = C3SpawnAssignment.Draw(points, Teams, assignmentSeed, StartMode);
                    Array.Fill(assignments, -1);
                    for (int i = 0; i < roster.Count; i++) assignments[roster[i].Seat] = drawn[i];
                }
            }
            ShowAssignments();
        }

        private void ShowAssignments() => spawnPreview.Show(GeneratedMap, roster, assignments);

        // The preview for the loading screen, as the preview mode shows it;
        // null while it shows no map. seats: each country's row here.
        // A start shows when the lobby showed it or its country is an ally.
        internal VisualElement? LoadingPreview(C3MatchSetup setup, IReadOnlyList<int> seats, Func<int, bool> ally)
        {
            if (PreviewMode == C3MapPreview.Hidden) return null;
            var frame = new VisualElement { pickingMode = PickingMode.Ignore };
            frame.AddToClassList("c3-fill");
            frame.styleSheets.Add(Resources.Load<StyleSheet>("C3CustomGameScreen"));
            var shown = new C3SpawnPreview(frame, (_, _) => { }, process)
            {
                Mode = PreviewMode, Terrain = spawnPreview.Terrain, Owners = true, Peace = spawnPreview.Peace,
                // The room's lines carry on, and the team keeps drawing
                // until the match starts.
                Drawings = spawnPreview.Drawings, DrawColour = spawnPreview.DrawColour
            };
            shown.Drawn += (stroke, sequence, offset, points) => MapDrawn?.Invoke(stroke, sequence, offset, points);
            shown.Pinged += point => MapPinged?.Invoke(point);
            int[] starts = Enumerable.Repeat(-1, C3LobbyState.MaximumPlayers).ToArray();
            for (int index = 0; index < setup.Countries.Count; index++)
            {
                int point = setup.SpawnPoint(index);
                if (ally(index) || PreviewMode == C3MapPreview.Full && assignments[seats[index]] == point) starts[seats[index]] = point;
            }
            var roster = setup.Countries.Select((country, index) => (seats[index], country.Team, country.Color)).ToArray();
            // A launch that did not wait for the preview shows the logo
            // until one is rendered for the loading screen.
            if (spawnPreview.Terrain == null) _ = RenderLoadingPreviewAsync(frame, shown, roster, starts, mapCompletion.Task);
            else shown.Show(GeneratedMap, roster, starts);
            return frame;
        }

        // The texture goes with the loading screen's frame.
        private async Task RenderLoadingPreviewAsync(VisualElement frame, C3SpawnPreview shown,
            IReadOnlyList<(int Seat, int Team, int Color)> roster, IReadOnlyList<int> starts, Task<GeneratedMap> generation)
        {
            var cancellation = new CancellationTokenSource();
            frame.RegisterCallback<DetachFromPanelEvent>(_ => cancellation.Cancel());
            try
            {
                GeneratedMap map = await generation;
                Texture2D texture = await createPreview(map, cancellation.Token);
                if (cancellation.IsCancellationRequested)
                {
                    C3GeneratedObject.Destroy(texture);
                    return;
                }
                frame.RegisterCallback<DetachFromPanelEvent>(_ => C3GeneratedObject.Destroy(texture));
                shown.Terrain = texture;
                shown.Show(map, roster, starts);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (!cancellation.IsCancellationRequested)
            {
                // The launch reports a failed generation; the logo stays.
                Debug.LogException(exception);
            }
        }

        private void RefreshAssignmentControls()
        {
            bool points = PreviewMode == C3MapPreview.Full;
            bool placeable = shownSave == null;
            spawnPreview.Draggable = !readOnly && points && placeable;
            spawnPreview.Mode = PreviewMode;
            Refresh();
            refresh.style.display = readOnly ? DisplayStyle.None : DisplayStyle.Flex;
            // Disabled rather than hidden, so the Start positions row keeps its width.
            shuffle.SetEnabled(!readOnly && placeable && points);
            ShowAssignments();
        }

        // Manual keeps its mode: a random placement the host then adjusts by hand.
        private void ShuffleManual()
        {
            IReadOnlyList<GeneratorVector2> points = GeneratedMap?.PlayerSpawns ?? new GeneratorVector2[Map.Parameters(Starts).Players];
            // Fewer points than players: a team to a point.
            C3StartPositions draw = points.Count < Teams.Length ? C3StartPositions.AlliesShare : C3StartPositions.Random;
            if (points.Count < C3SpawnAssignment.Starts(Teams, draw)) return;
            int[] drawn = C3SpawnAssignment.Draw(points, Teams, seeds.Next(1, int.MaxValue), draw);
            int[] proposed = Enumerable.Repeat(-1, C3LobbyState.MaximumPlayers).ToArray();
            for (int i = 0; i < roster.Count; i++) proposed[roster[i].Seat] = drawn[i];
            if (!externalAssignments) assignments = proposed;
            ShowAssignments();
            AssignmentsChanged?.Invoke(proposed);
        }

        // A player dropped on a point: a teammate's point takes them in; on
        // another team's point the two sides change places, a whole stack
        // with the stack the player came from.
        private void MovePlayer(int seat, int point)
        {
            if (readOnly || PreviewMode != C3MapPreview.Full || !roster.Any(player => player.Seat == seat)) return;
            int[] proposed = (int[])assignments.Clone();
            if (StartMode != C3StartPositions.Manual)
            {
                // A drag edits the drawn placement by hand from here on, on the map it was drawn on.
                if (values["start-points"] == "0")
                    values["start-points"] = requestedParameters.Players.ToString(CultureInfo.InvariantCulture);
                values["start-positions"] = C3MatchArgument.EnumName(C3StartPositions.Manual);
                RefreshAssignmentControls();
                Changed?.Invoke();
            }
            int old = proposed[seat];
            int Team(int other) => roster.First(player => player.Seat == other).Team;
            List<int> At(int at) => roster.Select(player => player.Seat).Where(other => other != seat && proposed[other] == at).ToList();
            List<int> held = At(point), stack = old >= 0 ? At(old) : new List<int>();
            int team = Team(seat);
            if (held.Count > 0 && (team == 0 || held.Any(other => Team(other) != team)))
            {
                foreach (int other in held) proposed[other] = old;
                foreach (int other in stack) proposed[other] = point;
            }
            proposed[seat] = point;
            if (!externalAssignments) assignments = proposed;
            ShowAssignments();
            AssignmentsChanged?.Invoke(proposed);
        }

        private void ClearAssignments()
        {
            Array.Fill(assignments, -1);
            ShowAssignments();
        }

        private void ConfirmMapChange(Action change) => ConfirmPlacementLoss("@ui.spawn.confirm_message", change);

        private void ConfirmPlacementLoss(string message, Action change)
        {
            if (StartMode != C3StartPositions.Manual || !assignments.Any(point => point >= 0))
            {
                change();
                return;
            }
            if (mapConfirmation != null) return;
            var dialog = new C3ConfirmDialog("@ui.spawn.confirm_title", message, "@ui.spawn.change", "@btn.cancel");
            dialog.name = "change-map-confirmation";
            void Close() { dialog.RemoveFromHierarchy(); mapConfirmation = null; }
            dialog.Cancelled += Close;
            dialog.Confirmed += () => { Close(); change(); };
            mapConfirmation = dialog;
            dialog.Open(owner);
            dialog.CancelButton.Focus();
        }

        // A value the options do not offer now keeps the current one. The
        // map's seed is not remembered, and game speed comes from Settings.
        internal void RestoreLastGame()
        {
            if (PresetsPending || PresetFailure != null)
            {
                restoreLastGame = true;
                return;
            }
            var saved = new Dictionary<string, string>();
            if (C3LastGameSettings.Map(process) is { } map)
                foreach (var setting in C3LobbyMap.FromMap(map).ToMap()) saved.Add(setting.Key, setting.Value);
            if (C3LastGameSettings.Rules(process) is { } rules)
                foreach (var rule in C3ContentSelects.Settings(C3MatchRules.FromMap(rules), presets))
                    saved.Add(rule.Key, rule.Value);
            // The saved generator first: its fields are the ones to restore,
            // each by its id, whichever generator it was saved under.
            if (saved.TryGetValue(C3MapSettings.Generator, out string? generator) &&
                options.Find(C3MapSettings.Generator)?.Find(generator) is { Available: true })
            {
                values[C3MapSettings.Generator] = generator;
                Refresh();
            }
            foreach (C3RoomOption option in options.Options)
            {
                if (option.Key == "game-speed" || !saved.TryGetValue(option.Key, out string value)) continue;
                if (option.Key == "start-points" && value != "0")
                    value = Math.Max(int.Parse(value), Least).ToString();
                if (option.Takes(value)) values[option.Key] = value;
            }
            string defaultSpeed = C3LastGameSettings.DefaultGameSpeed(process, presets);
            if (options.Find("game-speed") is { } speedOption && speedOption.Takes(defaultSpeed))
                values["game-speed"] = defaultSpeed;
            TakeSelects();
            Refresh();
            mapPresets?.Refresh();
            rulesPresets?.Refresh();
            RefreshAssignmentControls();
            RequestGeneration();
        }

        // A rule only a room shows (C3RoomOptions.RoomRules). Custom Game
        // plays one human, so it has none.
        private bool RoomOnly(string key) => terrainTypes != null && C3RoomOptions.RoomRules.Contains(key);

        // A preset's values as this panel shows them, for telling whether it
        // holds a preset: Custom Game leaves the room-only rules out.
        // Rules on a generated map compare as it holds them: a preset or the
        // last game's As the map is the generated map's start value there.
        internal Dictionary<string, string> ShownOf(C3PresetKind kind, IReadOnlyDictionary<string, string> values) =>
            (kind == C3PresetKind.Match && shownSave == null && savedPresets == null ? C3MatchRules.OnGeneratedMap(values) : values)
                .Where(value => kind == C3PresetKind.Map ? !C3LobbyMap.NationPoolKeys.Contains(value.Key) : !RoomOnly(value.Key))
                .ToDictionary(value => value.Key, value => value.Value);

        // What a preset of this kind holds of the shown settings: the map's
        // without its keys, layout and nation pool, or the whole rules with
        // their addons and the nation pool, which goes with the restrictions.
        internal Dictionary<string, string> PresetValues(C3PresetKind kind) =>
            kind == C3PresetKind.Map ? MapPreset(C3LastGameSettings.SavedMap(Map)) : RulesPreset(Rules, Map);

        private static Dictionary<string, string> MapPreset(Dictionary<string, string> map)
        {
            foreach (string key in C3LobbyMap.NationPoolKeys) map.Remove(key);
            return map;
        }

        // The pool only when it leaves a nation out, as the rules write only
        // what differs from their defaults.
        private static Dictionary<string, string> RulesPreset(C3MatchRules rules, C3LobbyMap map)
        {
            Dictionary<string, string> values = rules.ToMap();
            if (map.NationPool.Equals(default(C3NationPool))) return values;
            Dictionary<string, string> mapValues = map.ToMap();
            foreach (string key in C3LobbyMap.NationPoolKeys) values[key] = mapValues[key];
            return values;
        }

        private Dictionary<string, string> LastGameRulesPreset() =>
            RulesPreset(C3LastGameSettings.RestoreRules(process, presets, Rules.Addons), C3LastGameSettings.RestoreMap(process, Map, Starts));

        private Dictionary<string, string> LastGameMapPreset() => MapPreset(LastGameMap());

        private Dictionary<string, string> LastGameMap()
        {
            C3LobbyMap map = C3LastGameSettings.RestoreMap(process, Map, Starts);
            if (savedPresets != null) return C3LastGameSettings.SavedMap(map);
            C3LobbyMap fitted = C3LastGameSettings.FitMap(presets, map);
            if (terrainTypes == null && map.Values.GetValueOrDefault(C3MapSettings.Generator) is { } generator &&
                generator == values.GetValueOrDefault(C3MapSettings.Generator))
            {
                var offered = new Dictionary<string, string> { [C3MapSettings.Generator] = generator };
                foreach (C3RoomOption option in options.Options.Where(option => C3RoomOptions.GeneratorField(option.Key)))
                {
                    if (map.Values.TryGetValue(option.Key, out string saved) && option.Find(saved) != null)
                        offered[option.Key] = saved;
                    else if (fitted.Values.TryGetValue(option.Key, out string fallback) && option.Find(fallback) != null)
                        offered[option.Key] = fallback;
                }
                fitted = fitted.WithValues(offered);
            }
            return C3LastGameSettings.SavedMap(fitted);
        }

        // A room server can offer fields and values from addons the
        // controller does not have. It fits the saved map and sends back
        // its options, including the fields of a newly picked generator.
        internal event Action<C3LobbyMap>? RestoreRoomMapRequested;
        internal bool ServerFitsLastGameMap => terrainTypes == null && !includeLocalGenerators;

        // The named preset can identify fields even when the controller
        // lacks the saved generator's schema.
        // Several generators can share one addon's namespace.
        internal Dictionary<string, string> SavedMapForComparison(IReadOnlyDictionary<string, string> saved,
            IReadOnlyDictionary<string, string> named)
        {
            string? generator = saved.GetValueOrDefault(C3MapSettings.Generator);
            C3Generator? schema = generator == null ? null : presets.GeneratorOf(generator);
            return saved.Where(field => !C3RoomOptions.GeneratorField(field.Key) || field.Key == C3MapSettings.Generator ||
                named.ContainsKey(field.Key) || schema?.Find(field.Key) != null).ToDictionary(field => field.Key, field => field.Value);
        }

        private static bool NamespacedTo(KeyValuePair<string, string> field, string prefix) =>
            field.Key.StartsWith(prefix, StringComparison.Ordinal) ||
            !field.Key.Contains('/') && field.Value.StartsWith(prefix, StringComparison.Ordinal);

        internal bool RequestLastGameMap()
        {
            if (RestoreRoomMapRequested is not { } request) return false;
            // Without a saved map, the defaults: but for the pool, which stays.
            Dictionary<string, string>? last = C3LastGameSettings.Map(process);
            Dictionary<string, string> saved = MapPreset(last ?? C3LastGameSettings.SavedMap(default));
            C3LobbyMap map = C3LastGameSettings.RestoreMap(saved, Map, Starts);
            string? generator = map.Values.GetValueOrDefault(C3MapSettings.Generator);
            IEnumerable<string> preferred = options.Options.Select(option => option.Key);
            IEnumerable<string> kept = last == null ? Enumerable.Empty<string>() : saved.Keys;
            IEnumerable<string> addonFields = Enumerable.Empty<string>();
            if (generator != null && generator != values.GetValueOrDefault(C3MapSettings.Generator))
            {
                IEnumerable<string> known = presets.GeneratorOf(generator)?.Fields.Select(field => field.Id)
                    ?? Enumerable.Empty<string>();
                string prefix = generator + "/";
                IEnumerable<string> namespaced = map.Values.Where(field => NamespacedTo(field, prefix)).Select(field => field.Key);
                preferred = known.Concat(namespaced).Concat(preferred.Where(key => !key.Contains('/')));
            }
            if (generator != null)
            {
                int separator = generator.IndexOf('/');
                string addonPrefix = (separator >= 0 ? generator[..separator] : generator) + "/";
                addonFields = kept.Where(key => key.StartsWith(addonPrefix, StringComparison.Ordinal));
            }
            // Older saves may list retained fields first. Give unqualified
            // fields and the generator's addon priority over other addons,
            // including fields the room's current options leave hidden.
            request(C3LobbyMapCodec.FitControlMap(map,
                preferred.Concat(kept.Where(key => !key.Contains('/'))).Concat(addonFields).Concat(kept)));
            return true;
        }

        // Whether the settings may take a preset now: not while they only
        // show, nor while a save fixes them.
        internal bool TakesPresets => !PresetsPending && PresetFailure == null && !readOnly && shownSave == null && savedPresets == null;

        // A preset's values, as if the player had picked each: false, and
        // nothing changes, when one is not available now (a generator, a
        // field's value, an addon). The map keeps its keys; a start point
        // count below the players rises to them.
        internal bool ApplyPreset(C3PresetKind kind, IReadOnlyDictionary<string, string> preset)
        {
            if (!TakesPresets) return false;
            // TakesPresets: a generated map, which holds no As the map.
            if (kind == C3PresetKind.Match) preset = C3MatchRules.OnGeneratedMap(preset);
            C3LobbyMap map = Map;
            C3MatchRules rules = Rules;
            C3NationPool? pool = null;
            try
            {
                if (kind == C3PresetKind.Map)
                {
                    Dictionary<string, string> mapValues = map.ToMap();
                    foreach (string key in mapValues.Keys.Where(C3RoomOptions.GeneratorField).ToList()) mapValues.Remove(key);
                    foreach ((string key, string value) in preset)
                    {
                        if (!C3LobbyMap.ContainsKey(key) || key is "seed" or "assignment-seed" or "fixed-start-points") return false;
                        // The pool is the rules preset's.
                        if (!C3LobbyMap.NationPoolKeys.Contains(key)) mapValues[key] = value;
                    }
                    if (int.Parse(mapValues["start-points"], CultureInfo.InvariantCulture) is var count and > 0 && count < Least)
                        mapValues["start-points"] = Least.ToString(CultureInfo.InvariantCulture);
                    map = C3LobbyMap.FromMap(mapValues);
                }
                else
                {
                    rules = C3MatchRules.FromMap(preset.Where(value => !C3LobbyMap.NationPoolKeys.Contains(value.Key))
                        .ToDictionary(value => value.Key, value => value.Value));
                    // The match's addons are the ones turned on here: a preset
                    // takes none that is not.
                    if (rules.Addons.Any(addon => !Rules.HasAddon(addon))) return false;
                    rules = rules.WithAddons(Rules.Addons);
                    // Without a pool, every nation; one that leaves none of
                    // the nations played is not available.
                    pool = C3NationPool.Parse(preset.GetValueOrDefault("nation-pool", "blacklist"),
                        preset.GetValueOrDefault("nation-pool-nations", string.Empty));
                    if (!pool.Value.FitsRoomSettings ||
                        pool.Value.Drawable(C3PlayableNations.Of(process.Install, roomRules is { } room ? rules.WithAddons(room.Addons) : rules)).Length == 0)
                        return false;
                }
            }
            // A value this build does not read, a pool that names no nation among them.
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                return false;
            }

            string? generator = map.Values.GetValueOrDefault(C3MapSettings.Generator);
            bool otherGenerator = generator != values.GetValueOrDefault(C3MapSettings.Generator);
            if (otherGenerator && (generator == null || options.Find(C3MapSettings.Generator) is not { Editable: true } offered ||
                                   !offered.Takes(generator)))
                return false;
            C3MatchPresets next = presets;
            // Another generator's fields are offered as this install has them;
            // a room's server fits what it gets.
            C3RoomOptions offers = otherGenerator
                ? C3RoomOptions.Build(next, map, Least, terrainTypes, room: terrainTypes == null,
                    fromMap: next.IsFromMap(rules))
                : options;
            Dictionary<string, string> wanted = Settings(map, rules, next);
            IEnumerable<string> keys = kind == C3PresetKind.Map
                ? wanted.Keys.Where(C3LobbyMap.ContainsKey)
                : wanted.Keys.Where(key => !C3LobbyMap.ContainsKey(key) && !key.StartsWith(C3MatchRules.AddonKey, StringComparison.Ordinal));
            foreach (string key in keys)
            {
                if (key is "seed" or "assignment-seed" or "fixed-start-points") continue;
                if (offers.Find(key) is not { } option)
                {
                    // A field the generator does not show is none of its.
                    if (C3RoomOptions.GeneratorField(key) && key != C3MapSettings.Generator) return false;
                    continue;
                }
                string value = wanted[key];
                if (values.TryGetValue(key, out string? now) && now == value && !otherGenerator) continue;
                if (!option.Editable || !option.Takes(value)) return false;
            }

            bool terrain = !map.SameTerrain(Map);
            if (terrainTypes != null && otherGenerator) options = offers;
            if (kind == C3PresetKind.Map)
            {
                foreach (string key in values.Keys.Where(C3RoomOptions.GeneratorField).ToList()) values.Remove(key);
                foreach ((string key, string value) in map.ToMap())
                    if (key is not ("seed" or "assignment-seed" or "fixed-start-points")) values[key] = value;
            }
            else
            {
                fromMap = next.IsFromMap(rules);
                Take(C3ContentSelects.Settings(rules, next));
                values["nation-pool"] = C3MatchArgument.EnumName(pool!.Value.Mode);
                values["nation-pool-nations"] = pool.Value.NationsText;
            }
            if (PreviewMode != C3MapPreview.Full && StartMode == C3StartPositions.Manual)
                values["start-positions"] = C3MatchArgument.EnumName(C3StartPositions.Random);
            if (terrain)
            {
                if (StartMode != C3StartPositions.Manual) assignmentSeed++;
                ClearAssignments();
            }
            Refresh();
            RefreshAssignmentControls();
            if (terrain) RequestGeneration();
            else DrawAssignments();
            Changed?.Invoke();
            return true;
        }

        // A browse-only field's pick: the option's key and the picked value's name.
        public event Action<string, string>? Proposed;

        // The ping key (Alt) and a left click on a rule's row, as the match
        // pings with them: the option's key and the value it holds, or the
        // Random pool's or restrictions' pointer.
        public event Action<string, string>? Pointed;
        internal const string PoolPointer = "@pool";
        internal const string RestrictionsPointer = "@restrictions";

        internal bool PointPressed(IPointerEvent evt) => evt.button == (int)MouseButton.LeftMouse &&
            UnityEngine.InputSystem.Keyboard.current is { } keyboard && process.Hotkeys.HeldThroughCommands("interface:ping", keyboard);

        // A room's members draw and ping on its map and the loading
        // screen's, for their team (C3PreviewDrawings); Custom Game does
        // neither.
        internal C3PreviewDrawings? Drawings => spawnPreview.Drawings;
        public event Action<uint, uint, uint, Vector2[]>? MapDrawn;
        public event Action<Vector2>? MapPinged;

        internal void EnableDrawing(Func<Color> colour, Func<(int Id, int Team)> viewer)
        {
            spawnPreview.Drawings = new C3PreviewDrawings { Viewer = viewer };
            spawnPreview.DrawColour = colour;
        }

        // Ahead of the select's own opening; the adjustable speed box inside
        // the game speed's row points at its own rule.
        private void BindPoint(C3Select control, Func<string> key) =>
            control.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (Pointed == null || !PointPressed(evt)) return;
                string pointed = adjustableSpeed != null && evt.target is VisualElement target && adjustableSpeed.Contains(target)
                    ? AdjustableSpeed : key();
                evt.StopImmediatePropagation();
                if (values.TryGetValue(pointed, out string? value)) Pointed(pointed, value);
            }, TrickleDown.TrickleDown);

        // A row of controls of its own points at what it sums up.
        private void BindPoint(VisualElement row, string pointer) =>
            row.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (Pointed == null || !PointPressed(evt)) return;
                evt.StopImmediatePropagation();
                Pointed(pointer, string.Empty);
            }, TrickleDown.TrickleDown);

        // The texts a proposal names, as this panel shows them: false when it
        // names nothing here.
        public bool TryDescribe(string key, string choice, out string settingText, out string valueText)
        {
            settingText = valueText = string.Empty;
            if (options.Find(key) is not { } option || option.Find(choice) is null) return false;
            settingText = optionFields.TryGetValue(key, out C3Select field) && field.label.Length != 0
                ? field.label
                : text.Translate(option.Label);
            valueText = ValueText(text, option, choice);
            return true;
        }

        // What a proposal's option holds now; false when the host cannot
        // pick the proposed value here.
        public bool TryProposalCurrent(string key, string choice, out string current)
        {
            current = string.Empty;
            if (options.Find(key) is not { Editable: true } option || !option.Takes(choice) ||
                !values.TryGetValue(key, out string? now))
                return false;
            current = now;
            return true;
        }

        // The proposed value, as if the host had picked it.
        public void ApplyProposal(string key, string choice)
        {
            if (optionFields.TryGetValue(key, out C3Select field)) field.value = choice;
            else if (key == AdjustableSpeed && adjustableSpeed != null)
                adjustableSpeed.value = choice == C3MatchArgument.EnumName(C3AdjustableSpeedRule.On);
            else
            {
                values[key] = choice;
                if (C3ContentSelects.IsSelect(key)) TakeSelects();
                Refresh();
                Changed?.Invoke();
            }
        }

        // A rule select's value made its bans (C3ContentSelects), and every
        // select shown as the bans have it.
        private void TakeSelects() => Take(C3ContentSelects.Settings(Rules, presets));

        public GeneratedMap? GeneratedMap { get; private set; }
        public MapParameters Parameters => requestedParameters;

        public C3LobbyMap Map
        {
            get
            {
                Dictionary<string, string> map = values.Where(value => C3LobbyMap.ContainsKey(value.Key))
                    .ToDictionary(value => value.Key, value => value.Value);
                foreach ((string key, string value) in new C3LobbyMap(randomKey0, randomKey1, assignmentSeed: assignmentSeed,
                             fixedPlayerCount: fixedPlayerCount).ToMap())
                    if (key is "seed" or "assignment-seed" or "fixed-start-points") map[key] = value;
                return C3LobbyMap.FromMap(map);
            }
        }

        // Custom Game plays one human: the room's rules keep their defaults,
        // whatever a continued save carried.
        // The match's common addons are no field here: they are the ones
        // whoever sets these rules has turned on in the settings.
        public C3MatchRules Rules => C3ContentSelects.Rules(values.Where(value => !C3LobbyMap.ContainsKey(value.Key) &&
                !RoomOnly(value.Key))
            .ToDictionary(value => value.Key, value => value.Value), presets)
            .WithAddons(savedPresets is { } save ? save.Addons.Select(addon => addon.Id).ToArray()
                : roomRules?.Addons ?? AddonRules(process).Addons);

        // The Nation column's heading: the Random pool's count and its window.
        public VisualElement NationHeader()
        {
            var header = new VisualElement { name = "nation-pool-header" };
            header.styleSheets.Add(C3MatchRulesFrame.Styles());
            var title = new C3LocalizedLabel("customgame.text.nation", "Nation");
            title.AddToClassList("c3-match-rules-name");
            title.style.flexGrow = 1;
            header.Add(title);
            // A layout built again brings the one summary along.
            poolSummary = new Label { name = "nation-pool-summary" };
            header.Add(poolSummary);
            var edit = new C3IconButton("list") { name = "nation-pool-edit" };
            edit.clicked += () =>
            {
                if (poolPopup?.panel != null)
                {
                    poolPopup.RemoveFromHierarchy();
                    return;
                }
                void Lock(string setting, bool on)
                {
                    values[setting] = on ? "on" : "off";
                    Refresh();
                    Changed?.Invoke();
                }
                // Only a room's host has other players to lock out.
                C3PoolLocks? locks = roomRules != null && !readOnly
                    ? new C3PoolLocks(Map.CountriesLocked, Map.TeamsLocked, on => Lock("lock-countries", on), on => Lock("lock-teams", on))
                    : null;
                poolPopup = new C3NationPoolPopup(text, Nations, header, Map.NationPool, readOnly ? null : pool => NationPool = pool,
                    locks, Proposes ? pool => NationPoolProposed?.Invoke(pool) : null);
                VisualElement host = Host;
                // Under the Nation column's heading.
                Rect column = (header.parent ?? header).worldBound;
                UnityEngine.Vector2 at = host.contentContainer.WorldToLocal(new UnityEngine.Vector2(column.xMin, column.yMax));
                poolPopup.style.left = at.x;
                poolPopup.style.top = at.y;
                host.Add(poolPopup);
            };
            header.Add(edit);
            BindPoint(header, PoolPointer);
            RefreshRulesRows();
            return header;
        }

        // The nations a Random seat draws from (C3LobbyMap.NationPool).
        public C3NationPool NationPool
        {
            set
            {
                values["nation-pool"] = C3MatchArgument.EnumName(value.Mode);
                values["nation-pool-nations"] = value.NationsText;
                Refresh();
                Changed?.Invoke();
            }
        }

        // A room's member drafts the restrictions and the pool and proposes
        // each whole to the host, who may apply it (C3LobbySetting.Content,
        // NationPool); a save fixes them.
        private bool Proposes => readOnly && roomRules != null && shownSave == null;

        public event Action<C3MatchContentRules>? ContentProposed;
        public event Action<C3NationPool>? NationPoolProposed;

        // Whether the host may take a member's proposed restrictions or pool now.
        internal bool TakesRulesProposals => TakesPresets;

        // Whether this pool leaves a nation the match may be played as.
        internal bool Draws(C3NationPool pool) => pool.Drawable(Nations).Length != 0;

        private void CloseRulesEditors()
        {
            poolPopup?.RemoveFromHierarchy();
            restrictionsWindow?.RemoveFromHierarchy();
        }

        // This member's own proposal, as the room relayed it: its editor
        // proposes that draft no more.
        internal void Relayed(C3LobbyProposal proposal)
        {
            if (proposal.Setting == C3LobbySetting.Content && restrictionsWindow?.panel != null)
                restrictionsWindow.Relayed(proposal.ProposedContent);
            else if (proposal.Setting == C3LobbySetting.NationPool && poolPopup?.panel != null)
                poolPopup.Relayed(proposal.ProposedPool);
        }

        // The nations a pool draws, in this viewer's language.
        internal IEnumerable<string> Allowed(C3NationPool pool) => CountryNames(text, AllowedIds(pool));

        internal IReadOnlyList<string> AllowedIds(C3NationPool pool) => pool.Drawable(Nations).Select(nation => nation.Id).ToArray();

        internal static IEnumerable<string> CountryNames(C3UiText text, IEnumerable<string> ids) =>
            ids.Select(text.Country).OrderBy(name => name, StringComparer.CurrentCulture);

        // The option the room offers by key and the source its field's label
        // shows, null when it offers none.
        internal (C3RoomOption Option, string Label)? Option(string key) => options.Find(key) is { } option
            ? (option, fieldLabels.TryGetValue(key, out string? label) && label.Length != 0 ? label : option.Label)
            : null;

        // A restrictions entry ("country/sid", "*/sid") by the name the
        // restrictions window gives it, with its nation's when it names one;
        // its sid until the window's lists are built (RestrictionNamesAsync).
        internal string EntryName(string entry, bool research)
        {
            int slash = entry.IndexOf('/');
            string country = entry[..slash];
            string name = entry[(slash + 1)..];
            if (restrictionLists is { Lists: { IsCompletedSuccessfully: true } built })
            {
                if (entryNames.Lists != built.Result)
                {
                    var names = new Dictionary<(bool, string), string>();
                    foreach (C3RestrictionItem item in built.Result.Items)
                        foreach (C3ContentEntry member in item.Members)
                        {
                            names.TryAdd((member.Research, member.All), item.Name);
                            names.TryAdd((member.Research, member.Own), item.Name);
                        }
                    foreach (C3RestrictionChain chain in built.Result.Chains)
                        foreach (C3RestrictionLevel level in chain.Levels)
                            foreach ((C3ContentEntry member, _) in level.Members)
                            {
                                names.TryAdd((true, member.All), level.Name);
                                names.TryAdd((true, member.Own), level.Name);
                            }
                    entryNames = (built.Result, names);
                }
                if (entryNames.Names!.TryGetValue((research, entry), out string? named)) name = named;
            }
            return country == C3MatchContentRules.AllNations ? name : $"{name} ({text.Country(country)})";
        }

        private (C3RestrictionLists? Lists, Dictionary<(bool, string), string>? Names) entryNames;

        // The restrictions window's lists, for EntryName; false when they
        // cannot be built.
        internal async Task<bool> RestrictionNamesAsync() =>
            await RestrictionListsAsync(ContentRules, process.Settings.Current.Locale) != null;

        // The nations a pool leaves out, in this viewer's language.
        internal IEnumerable<string> LeftOut(C3NationPool pool) => CountryNames(text, LeftOutIds(pool));

        internal IReadOnlyList<string> LeftOutIds(C3NationPool pool)
        {
            C3Nation[] drawable = pool.Drawable(Nations);
            return Nations.Where(nation => !drawable.Contains(nation)).Select(nation => nation.Id).ToArray();
        }

        // "15/21": the nations a pool draws of those the match may be played as.
        internal string PoolCount(C3NationPool pool) =>
            pool.Drawable(Nations).Length.ToString(CultureInfo.CurrentCulture) + "/" + Nations.Count.ToString(CultureInfo.CurrentCulture);

        // The one-click sets of bans the rules offer.
        internal IReadOnlyList<C3MatchContentPreset> ContentPresets => presets.Content;

        // The match's bans and limits (C3MatchContentRules).
        public C3MatchContentRules Content
        {
            get => Rules.Content;
            set
            {
                Take(C3ContentSelects.Settings(Rules.WithContent(value), presets));
                Refresh();
                Changed?.Invoke();
            }
        }

        // The windows open over the whole screen.
        private VisualElement Host => owner.GetFirstAncestorOfType<C3Modal>() ?? owner.parent ?? owner;

        private VisualElement RestrictionsRow()
        {
            restrictionsSummary = new Label { name = "restrictions-summary" };
            var edit = new C3IconButton("list") { name = "restrictions-edit" };
            edit.clicked += () => _ = OpenRestrictionsAsync();
            edit.RegisterCallback<AttachToPanelEvent>(attached => edit.schedule.Execute(() =>
            {
                // Built while the screen shows, so the window opens at once.
                if (!disposed && edit.panel != null) _ = RestrictionListsAsync(ContentRules, process.Settings.Current.Locale);
            }).ExecuteLater(250));
            VisualElement row = RuleRow("restrictions-row", "ui.match.restrictions", "Restrictions", restrictionsSummary, edit);
            BindPoint(row, RestrictionsPointer);
            return row;
        }

        // A rule row of controls of its own, labelled as the selects are.
        private static VisualElement RuleRow(string name, string key, string fallback, params VisualElement[] controls)
        {
            var row = new VisualElement { name = name };
            row.AddToClassList("c3-match-rules-rule");
            row.styleSheets.Add(C3MatchRulesFrame.Styles());
            var label = new C3LocalizedLabel(key, fallback);
            label.AddToClassList("unity-base-field__label");
            row.Add(label);
            var value = new VisualElement();
            value.AddToClassList("c3-match-rules-value");
            foreach (VisualElement control in controls) value.Add(control);
            row.Add(value);
            return row;
        }

        // The rules whose nations and content the rows show: a room's own addons.
        private C3MatchRules ContentRules => roomRules is { } room ? Rules.WithAddons(room.Addons) : Rules;

        // The nations a match under the shown rules may be played as.
        private IReadOnlyList<C3Nation> Nations => C3PlayableNations.Of(process.Install, ContentRules);

        private Task OpenRestrictionsAsync()
        {
            if (restrictionsWindow?.panel != null)
            {
                restrictionsWindow.RemoveFromHierarchy();
                return Task.CompletedTask;
            }
            return LoadCurrentRestrictionsAsync(
                () => (ContentRules, process.Install.KnownAddons, process.Settings.Current.Locale, savesShown),
                RestrictionListsAsync,
                () => !disposed && owner.panel != null && restrictionsWindow?.panel == null,
                ShowRestrictions);
        }

        // Saves: how many times a shown save closed the editors.
        internal static async Task LoadCurrentRestrictionsAsync<T>(
            Func<(C3MatchRules Rules, C3AddonRegistry Registry, string Locale, int Saves)> current,
            Func<C3MatchRules, string, Task<T?>> load,
            Func<bool> canShow, Action<T> show) where T : struct
        {
            while (canShow())
            {
                var selection = current();
                T? ready = await load(selection.Rules, selection.Locale);
                if (!canShow()) return;

                var latest = current();
                // A save shown meanwhile, another one too, closed the
                // editors: the click was for the rules before it.
                if (latest.Saves != selection.Saves) return;
                // A room may change its addons while the worker builds the lists.
                if (selection.Registry != latest.Registry || selection.Locale != latest.Locale ||
                    !selection.Rules.Addons.SequenceEqual(latest.Rules.Addons))
                    continue;

                if (ready is { } result) show(result);
                return;
            }
        }

        private void ShowRestrictions((C3WorldCatalogs Catalogs, C3RestrictionLists Lists, C3AddonSet Addons) ready)
        {
            // A save fixes the restrictions: its window only shows them.
            restrictionsWindow = new C3RestrictionsWindow(text, Nations, ready.Catalogs, ready.Lists, Rules.Content,
                readOnly || shownSave != null ? null : value => Content = value, Proposes ? value => ContentProposed?.Invoke(value) : null);
            C3Layers.Open(restrictionsWindow, restrictionsWindow.Frame, owner, restrictionsWindow.RemoveFromHierarchy);
            // The rows show the addons' own icons too.
            restrictionsWindow.GetFirstAncestorOfType<C3ControlsRoot>()?.AssetProvider?.UseContent(ready.Addons);
        }

        // The restrictions' lists for the shown rules' catalogs and the locale,
        // built once on a worker thread; null, logged, when they cannot be,
        // and tried again the next time.
        private async Task<(C3WorldCatalogs, C3RestrictionLists, C3AddonSet)?> RestrictionListsAsync(C3MatchRules rules, string locale)
        {
            try
            {
                string root = process.Install.ResolveGameRoot();
                C3WorldCatalogs catalogs = await C3WorldCatalogLoader.LoadAsync(root, CancellationToken.None, rules, process.Install);
                C3AddonSet addons = ((C3Objects.C3ObjectCatalog)catalogs.Objects).Assets.Addons;
                if (restrictionLists is not { } ready || ready.Catalogs != catalogs || ready.Locale != locale || ready.Lists.IsFaulted)
                {
                    restrictionLists = ready = (catalogs, locale, Task.Run(() => C3RestrictionLists.Collect(text, catalogs,
                        C3UI.Assets.C3UiAssetCatalog.Load(process, root, addons), C3Objects.C3UnitControlLocalization.Load(root, locale, addons))));
                }
                return (catalogs, await ready.Lists, addons);
            }
            catch (Exception exception) when (exception is System.IO.IOException or System.IO.InvalidDataException
                                                  or InvalidOperationException or FormatException or C3GameplayDataException)
            {
                Debug.LogWarning("The restrictions' lists could not be built: " + exception);
                return null;
            }
        }

        // The pool's count, the restrictions' summary and the lock, as the
        // values hold them; open windows follow another member's change.
        private void RefreshRulesRows()
        {
            C3NationPool pool = Map.NationPool;
            if (poolSummary != null)
            {
                IReadOnlyList<C3Nation> nations = Nations;
                int drawable = pool.Drawable(nations).Length;
                poolSummary.text = PoolCount(pool);
                poolSummary.tooltip = text.Key("ui.match.nation_pool", "Random: %count%")
                    .Replace("%count%", C3NationPoolPopup.Count(text, drawable, nations.Count));
                poolSummary.EnableInClassList("c3-match-rules-restricted", drawable != nations.Count);
            }
            if (poolPopup?.panel != null) poolPopup.Show(pool, Map.CountriesLocked, Map.TeamsLocked);
            C3MatchContentRules content = Rules.Content;
            if (restrictionsSummary != null)
                restrictionsSummary.text = C3RestrictionsWindow.Summary(text, content);
            if (restrictionsWindow?.panel != null && readOnly) restrictionsWindow.Show(content);
        }

        // The playing countries: the generated map has a start for each, or
        // for each team when teams share starts.
        public int Players
        {
            get => players;
            set
            {
                if (value == players || value <= 0) return;
                players = value;
                RefreshStarts();
            }
        }

        // A save fixes the map and the options a continued match may not
        // change (C3RoomOptions): the map's own fields hide, the other ones
        // only show, and the preview names the save in place of the
        // generated terrain. pick names the save and its checkpoint: the
        // same pick shown again, as each room state shows it, changes nothing
        // the rules editors show.
        // unplayed: a map nobody played yet, whose environment rules stay a
        // choice (C3RoomOptions.Build).
        public void ShowSave(string? name, string? pick, bool unplayed = false)
        {
            unplayedSave = name != null && unplayed;
            bool generated = name == null;
            string? text = generated ? null
                // A joiner never learns the save's name.
                : name.Length == 0
                    ? this.text.Key("ui.rejoin.saved_game", "Saved game")
                    : this.text.Key("ui.custom_game.saved_game", "Saved game: %name%").Replace("%name%", name);
            if (generated && shownSave == null) return;
            // A save fixes the restrictions and the pool; leaving it, the
            // editors that only showed them go too.
            if (generated ? shownPick != null : pick != shownPick)
            {
                CloseRulesEditors();
                savesShown++;
            }
            shownPick = generated ? null : pick;
            shownSave = text;
            saveStatus.text = text ?? string.Empty;
            // What only shapes a generated map and its starts would show the
            // random map's values, which the save does not use; a map's own
            // resources stay a choice.
            foreach ((string key, C3Select field) in optionFields)
                if (MainField(key) && key != "map-preview" && !(key == "resources" && fromMap))
                    field.style.display = generated && !(options.Find(key) is { } option && Hidden(option))
                        ? DisplayStyle.Flex : DisplayStyle.None;
            refresh.SetEnabled(generated);
            RefreshAssignmentControls();
            Visibility shown = generated ? Visibility.Visible : Visibility.Hidden;
            spawnPreview.MapVisibility = shown;
            generationStatus.style.visibility = shown;
            saveStatus.style.display = generated ? DisplayStyle.None : DisplayStyle.Flex;
            RefreshPresets();
        }

        public void ShowTransfer(string? text)
        {
            transferStatus.text = text ?? string.Empty;
            transferStatus.style.display = text == null ? DisplayStyle.None : DisplayStyle.Flex;
            StyleFloat covered = text == null ? new StyleFloat(StyleKeyword.Null) : 0;
            generationStatus.style.opacity = covered;
            saveStatus.style.opacity = covered;
        }

        // What the room shows of its save over the preview, or nothing.
        public void ShowSavePreview(VisualElement? content) => spawnPreview.ShowContent(content);

        // A joiner sees the host's settings and cannot change them.
        public bool ReadOnly
        {
            set
            {
                readOnly = value;
                // Browse-only fields propose instead of changing. The first
                // additional select only chooses which option the second one
                // shows, so it stays changeable locally.
                foreach (C3Select field in optionFields.Values) field.BrowseOnly = value;
                if (additionalOptions != null) additionalOptions.BrowseOnly = value;
                RefreshAssignmentControls();
                RefreshRulesRows();
                RefreshPresets();
            }
        }

        // Shows rules without raising Changed. A value the options do not
        // list shows as the rule's default.
        public void ApplyRules(C3MatchRules rules)
        {
            if (PresetsPending)
            {
                rulesAfterPresetLoad = rules;
                return;
            }
            // A map's own resources stay a choice (C3RoomOptions).
            fromMap = presets.IsFromMap(rules);
            Take(C3ContentSelects.Settings(rules, presets));
            Refresh();
            RefreshPresets();
        }

        internal Task UseSavePresets(IReadOnlyList<C3AddonNeed>? addons, C3MatchRules rules = default)
        {
            savedPresets = addons == null ? null : (addons, rules);
            rulesAfterPresetLoad = null;
            if (addons != null) StopGeneration();
            ReloadPresets();
            if (addons == null && !PresetsPending && PresetFailure == null && pendingParameters == null) RequestGeneration();
            return presetLoad;
        }

        // Shows another member's settings without raising Changed.
        public void Apply(C3LobbyMap map, C3MatchRules rules, C3PresetLoadException? failure = null, bool previewChanged = false)
        {
            bool changed = !map.SameTerrain(Map);
            randomKey0 = map.Randkey0;
            randomKey1 = map.Randkey1;
            fixedPlayerCount = map.FixedPlayerCount;
            assignmentSeed = map.AssignmentSeed;
            // The room's map names every field of its generator: another's go.
            foreach (string key in values.Keys.Where(C3RoomOptions.GeneratorField).ToList()) values.Remove(key);
            bool reload = roomRules is not { } before || !before.Addons.SequenceEqual(rules.Addons) ||
                roomPresetFailure?.Message != failure?.Message ||
                !ReferenceEquals(presetRegistry, process.Install.Addons);
            // Another room's addons make other nations and content: an open
            // editor, a draft in it, belongs to the room before.
            if (roomRules is { } shown && !shown.Addons.SequenceEqual(rules.Addons)) CloseRulesEditors();
            roomRules = rules;
            roomMap = map;
            Take(Settings(map, rules, presets));
            if (reload)
            {
                roomPresetFailure = failure;
                ReloadPresets();
            }
            RefreshAssignmentControls();
            // A failed map goes again with the next settings shown.
            if (previewChanged) RefreshRoomPreview();
            else if (changed || mapCompletion.Task.IsFaulted) RequestGeneration();
            RefreshRulesRows();
            RefreshPresets();
        }

        // Whole rules: bans they lack go.
        private void Take(Dictionary<string, string> settings)
        {
            foreach (string key in C3MatchContentRules.Keys) values.Remove(key);
            foreach ((string key, string value) in settings)
            {
                // A match's addons are shown in no field.
                if (key.StartsWith(C3MatchRules.AddonKey, StringComparison.Ordinal)) continue;
                values[key] = options.Find(key) is { } option && option.Find(value) == null &&
                    defaults.TryGetValue(key, out string? fallback) ? fallback : value;
            }
        }

        public void ShowLaunching()
        {
            launching = true;
            previewCancellation?.Cancel();
            generationStatus.text = text.Key("ui.custom_game.starting", "Starting game...");
            generationStatus.tooltip = string.Empty;
            generationStatus.style.display = DisplayStyle.Flex;
        }

        public void ShowLaunchCancelled()
        {
            launching = false;
            generationStatus.tooltip = string.Empty;
            if (spawnPreview.Terrain != null) generationStatus.style.display = DisplayStyle.None;
            else if (GeneratedMap != null) _ = UpdatePreviewAsync(GeneratedMap, version);
            else generationStatus.text = text.Key("progressbar.generatingterrain", "Generating terrain...");
        }

        public Task<GeneratedMap> GetGeneratedMapAsync()
        {
            if (disposed) throw new ObjectDisposedException(nameof(C3MatchSettingsPanel));
            if (PresetsPending) return GenerateWhenPresetsLoadAsync();
            if (PresetFailure is { } failure) return Task.FromException<GeneratedMap>(failure);
            if (mapCompletion.Task.IsFaulted) RequestGeneration();
            generationSchedule.Pause();
            BeginGeneration();
            return mapCompletion.Task;
        }

        private async Task<GeneratedMap> GenerateWhenPresetsLoadAsync()
        {
            while (PresetsPending) await presetLoad;
            if (disposed) throw new OperationCanceledException();
            return await GetGeneratedMapAsync();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            PresetsPending = false;
            presetCancellation?.Cancel();
            mapConfirmation?.RemoveFromHierarchy();
            mapPresets?.Dispose();
            rulesPresets?.Dispose();
            process.Settings.Changed -= RefreshPreview;
            process.Settings.Changed -= ReloadPresetsForSettings;
            process.Install.Overrides.Changed -= RefreshAssetPreview;
            previewCancellation?.Cancel();
            mapCompletion.TrySetCanceled();
            generationSchedule.Pause();
            pendingParameters = null;
            GeneratedMap = null;
            spawnPreview.Terrain = null;
            C3GeneratedObject.Destroy(previewTexture);
            previewTexture = null;
        }

        // A match file's main settings besides the shape and size, which a
        // match names on their own: (setting, value), translated.
        // mapLabels: the file's (C3MatchMeta.mapLabels).
        internal static IEnumerable<(string Setting, string Value)> MainSettings(C3UiText uiText, C3MatchPresets presets,
            C3MatchSetup setup, string mapLabels) =>
            FileSettings(uiText, presets, setup, mapLabels, Main);

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Main = { "season", "relief", "resources", "mines" };

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Loading =
            { "season", C3MatchPresets.ShapeField, "relief", "size", "resources", "peace-time" };

        // What the loading screen tells of a generated match.
        internal static IEnumerable<(string Setting, string Value)> LoadingSettings(C3UiText uiText, C3MatchPresets presets,
            C3MatchSetup setup) =>
            Settings(uiText, presets, setup, Loading);

        // The same of a match file's match.
        internal static IEnumerable<(string Setting, string Value)> LoadingSettings(C3UiText uiText, C3MatchPresets presets,
            C3MatchSetup setup, string mapLabels) =>
            FileSettings(uiText, presets, setup, mapLabels, Loading);

        // A match file's map settings as the file names them (C3MapLabels),
        // which a reader without its generator's addons has too; a map field
        // the file does not name is left out. Its rules by these presets.
        // A file before map labels, of a generator these presets have,
        // reads by them as it did.
        private static IEnumerable<(string Setting, string Value)> FileSettings(C3UiText uiText, C3MatchPresets presets,
            C3MatchSetup setup, string mapLabels, params string[] keys)
        {
            if (C3MapLabels.ByPresets(presets, setup, mapLabels))
            {
                foreach ((string, string) setting in Settings(uiText, presets, setup, keys)) yield return setting;
                yield break;
            }
            C3RoomOptions rules = C3RoomOptions.Build(presets, C3LobbyMap.Fresh(new System.Random(0)));
            C3MatchRules complete = presets.Complete(setup.Rules);
            foreach (string key in keys)
            {
                if (C3LobbyMap.ContainsKey(key))
                {
                    if (C3MapLabels.Read(uiText, mapLabels, key) is { } named) yield return named;
                    continue;
                }
                if (rules.Find(key) is not { } option) continue;
                string chosen = C3MatchRules.FindRule(key).TextOf(complete);
                yield return (uiText.Translate(option.Label), option.Find(chosen) == null ? "?" : ValueText(uiText, option, chosen));
            }
        }

        private static IEnumerable<(string Setting, string Value)> Settings(C3UiText uiText, C3MatchPresets presets,
            C3MatchSetup setup, params string[] keys)
        {
            // The setup's map with every field of its generator named; a
            // generator without one of the keys tells nothing of it.
            C3LobbyMap map = C3RoomOptions.Fit(presets, C3LobbyMap.FromMap(C3MapSettings.ToMap(setup.Map)));
            Dictionary<string, string> settings = map.ToMap();
            C3RoomOptions all = C3RoomOptions.Build(presets, map);
            C3MatchRules rules = presets.Complete(setup.Rules);
            foreach (string key in keys)
            {
                if (all.Find(key) is not { } option) continue;
                string chosen = settings.TryGetValue(key, out string text) ? text : C3MatchRules.FindRule(key).TextOf(rules);
                // The map shows its season at once, so a Random one is named as drawn.
                if (key == "season" && chosen == C3SettingField.Random) chosen = Drawn(presets, setup, key) ?? chosen;
                yield return (uiText.Translate(option.Label), option.Find(chosen) == null ? "?" : ValueText(uiText, option, chosen));
            }
        }

        private static string? Drawn(C3MatchPresets presets, C3MatchSetup setup, string key)
        {
            try
            {
                return C3MapGeneration.Resolve(presets, setup.Map).Find(key);
            }
            catch (FormatException)
            {
                // Settings this build cannot generate keep their Random.
                return null;
            }
        }

        // The additional options that differ from their default:
        // (option, value), translated.
        internal static List<(string Option, string Value)> ChangedOptions(C3UiText uiText, C3MatchPresets presets,
            C3MatchRules rules)
        {
            var texts = new List<(string Option, string Value)>();
            Dictionary<string, string> chosen = C3ContentSelects.Settings(presets.Complete(rules), presets);
            Dictionary<string, string> defaults = DefaultsOf(presets);
            foreach (C3RoomOption option in C3RoomOptions.Build(presets, C3LobbyMap.Fresh(new System.Random(0))).Options)
            {
                if (MainField(option.Key) || chosen[option.Key] == defaults[option.Key]) continue;
                // Another machine's archive may hold a value this build lacks.
                if (option.Find(chosen[option.Key]) is { } value) texts.Add((uiText.Translate(option.Label), Text(uiText, value)));
            }

            return texts;
        }

        // Map options and the starting resources are the settings list's;
        // the other rules are additional options.
        private static bool MainField(string key) => key == "resources" || C3LobbyMap.ContainsKey(key);

        private IEnumerable<string> AdditionalKeys() =>
            (expanded ? Enumerable.Empty<string>() : CompactAdditional)
            .Concat(options.Options.Select(option => option.Key)
                .Where(key => !MainField(key) && (key != TimeLimit || HasTimeLimit)));

        // Only a victory decided at the time limit has one.
        private const string TimeLimit = "time-limit";
        private bool HasTimeLimit => values["victory"] != C3MatchArgument.EnumName(C3VictoryRule.Elimination);

        // Map fields the compact settings list keeps among its additional options.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] CompactAdditional = { "start-points", "map-preview", "start-positions" };

        private static Dictionary<string, string> Settings(C3LobbyMap map, C3MatchRules rules, C3MatchPresets presets)
        {
            Dictionary<string, string> settings = map.ToMap();
            foreach (var rule in C3ContentSelects.Settings(rules, presets)) settings.Add(rule.Key, rule.Value);
            return settings;
        }

        internal static Dictionary<string, (string? Key, string Text)> ChoiceLabels(C3UiText uiText, C3RoomOption option) =>
            option.Values.ToDictionary(value => value.Name, value => value.LabelValue == null
                ? (value.Label.StartsWith('@') ? value.Label[1..] : null, value.Label)
                : ((string?)null, Text(uiText, value)));

        private static string Text(C3UiText uiText, C3RoomOptionValue value,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? labels = null)
        {
            string text = labels == null ? uiText.Translate(value.Label) : uiText.Translate(value.Label, labels);
            return value.LabelValue == null ? text : text.Replace("%value%", value.LabelValue);
        }

        // labels: a room's labels (C3RoomOptions.Labels) other than those shown now.
        internal static string ValueText(C3UiText uiText, C3RoomOption? option, string name,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? labels = null) =>
            option?.Find(name) is { } value ? Text(uiText, value, labels) : name;

        // Browse-only, as a joiner's selects: a click proposes the other
        // value and leaves the box as the host set it.
        private void BindRuleCheckbox(C3Checkbox control)
        {
            control.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != control) return;
                string value = C3MatchArgument.EnumName(evt.newValue ? C3AdjustableSpeedRule.On : C3AdjustableSpeedRule.Off);
                if (readOnly)
                {
                    control.SetValueWithoutNotify(evt.previousValue);
                    Proposed?.Invoke(AdjustableSpeed, value);
                    return;
                }
                values[AdjustableSpeed] = value;
                Refresh();
                Changed?.Invoke();
            });
        }

        private void BindRuleSelect(C3Select control, Func<string> key)
        {
            control.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != control || !control.choices.Contains(evt.newValue)) return;
                values[key()] = evt.newValue;
                if (C3ContentSelects.IsSelect(key())) TakeSelects();
                Refresh();
                Changed?.Invoke();
            });
        }

        // The player's addon choice: of their settings, only a change to it
        // makes other presets.
        private (C3AddonRegistry Registry, string? Addons, string? Order, string? Versions) AddonSelection
        {
            get
            {
                C3SettingsValues values = process.Settings.Current;
                return (process.Install.Addons, values.Addons, values.AddonOrder, values.AddonVersions);
            }
        }

        // The addon choice the presets were last loaded under.
        private (C3AddonRegistry Registry, string? Addons, string? Order, string? Versions) presetAddons;

        private void ReloadPresetsForSettings()
        {
            if (AddonSelection == presetAddons)
            {
                _ = RefreshTextAsync();
                return;
            }
            // A preference change reloads the presets while the host's
            // edits may still be waiting for the room's answer.
            if (roomRules != null && !readOnly && !PresetsPending && PresetFailure == null)
            {
                roomRules = ContentRules;
                roomMap = Map;
            }
            ReloadPresets();
        }

        // The choices the panel spells itself, as a numbered value or
        // "Category: value", follow the language once its text loaded.
        private async Task RefreshTextAsync()
        {
            Task loading = text.ContentLoaded;
            await loading;
            if (!disposed && loading == text.ContentLoaded) Refresh();
        }

        // Every field lists its option's values the server offers, and the
        // current one; it changes only while its option does. Category items
        // read "Category: value", as the original builds them; the value
        // list shows the active category with its stored value selected.
        private void ReloadPresets()
        {
            presetCancellation?.Cancel();
            var request = new CancellationTokenSource();
            presetCancellation = request;
            CancellationToken cancellation = request.Token;
            presetLoad = ReloadPresetsAsync(request);
            Task loading = presetLoad;
            C3Background.Run("match presets", () => loading, cancellation);
        }

        private async Task ReloadPresetsAsync(CancellationTokenSource request)
        {
            C3MatchPresets before = presets;
            C3PresetLoadException? previous = PresetFailure;
            presetRegistry = process.Install.Addons;
            presetAddons = AddonSelection;
            CancellationToken cancellation = request.Token;
            try
            {
                if (roomPresetFailure != null) throw roomPresetFailure;
                Task<C3MatchPresets> loading = savedPresets is { } save
                    ? C3WorldCatalogLoader.SavedPresetsAsync(process.Install, save.Addons, cancellation)
                    : terrainTypes != null
                        ? C3WorldCatalogLoader.LocalPresetsAsync(process.Install, process.Settings.Current, cancellation)
                        : roomRules is { } room
                            ? C3WorldCatalogLoader.PresetsAsync(process.Install, room, allowMissingAddons: true,
                                includeLocalGenerators: includeLocalGenerators, cancellationToken: cancellation)
                            : C3WorldCatalogLoader.BasePresetsAsync(process.Install, cancellation);
                if (!loading.IsCompleted || !text.ContentLoaded.IsCompleted ||
                    installedTerrainTypes?.IsCompleted == false && savedPresets == null)
                {
                    PresetsPending = true;
                    owner.SetEnabled(false);
                    StopGeneration();
                    RefreshPresets();
                    PresetFailureChanged?.Invoke();
                    GenerationChanged?.Invoke();
                }
                C3MatchPresets loaded = await loading;
                await text.ContentLoaded;
                int? availableTerrains = installedTerrainTypes != null && savedPresets == null
                    ? await installedTerrainTypes : terrainTypes;
                cancellation.ThrowIfCancellationRequested();
                bool wasPending = PresetsPending;
                PresetsPending = false;
                owner.SetEnabled(true);
                terrainTypes = availableTerrains;
                presets = loaded;
                PresetFailure = null;
                C3MatchRules? apply = savedPresets?.Rules ?? rulesAfterPresetLoad;
                rulesAfterPresetLoad = null;
                if (terrainTypes != null && savedPresets == null)
                    foreach ((string key, string value) in Settings(Map, presets.Complete(Rules), presets))
                        if (!C3LobbyMap.ContainsKey(key)) values[key] = value;
                if (apply is { } selected) ApplyRules(selected);
                else if (roomMap is { } shown && roomRules is { } current) Take(Settings(shown, current, presets));
                Refresh();

                if (PresetFailure != null) return;
                if (restoreLastGame && savedPresets == null)
                {
                    restoreLastGame = false;
                    RestoreLastGame();
                }
                if (wasPending || previous != null)
                {
                    PresetFailureChanged?.Invoke();
                    GenerationChanged?.Invoke();
                }
                if (wasPending || previous != null || !ReferenceEquals(before, presets))
                {
                    RefreshPresets();
                    RequestGeneration();
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (C3PresetLoadException failure)
            {
                if (cancellation.IsCancellationRequested) return;
                PresetsPending = false;
                owner.SetEnabled(true);
                presets = before;
                ShowPresetFailure(failure);
            }
            finally
            {
                if (presetCancellation == request) presetCancellation = null;
                request.Dispose();
            }
        }

        private void ShowPresetFailure(C3PresetLoadException failure)
        {
            PresetFailure = failure;
            StopGeneration();
            PresetFailureChanged?.Invoke();
            GenerationChanged?.Invoke();
        }

        private void StopGeneration()
        {
            pendingParameters = null;
            generationSchedule.Pause();
            previewCancellation?.Cancel();
            version++;
            mapCompletion.TrySetCanceled();
        }

        private void Refresh()
        {
            if (PresetsPending || PresetFailure != null) return;
            try { RefreshChoices(); }
            catch (C3PresetLoadException failure) { ShowPresetFailure(failure); }
        }

        private void RefreshChoices()
        {
            // The save owns its terrain. The generated map's settings stay
            // available when its player goes back to making a new map.
            bool continuingSave = savedPresets != null;
            if (continuingSave) defaults = Settings(Map, presets.Complete(C3MatchRules.Default), presets);
            else FitValues();
            // A preset, the last game or a map left behind may hold As the
            // map, which a generated map does not offer; a room's rules are
            // its host's state's, which sees to it (C3LobbyState).
            if (!continuingSave && shownSave == null && roomRules == null)
            {
                C3MatchRules generated = Rules.OnGeneratedMap();
                foreach (string key in values.Keys.Where(C3MatchRules.SetsStartSky).ToList())
                    values[key] = C3MatchRules.FindRule(key).TextOf(generated);
            }
            // A save's map starts its sky As the map.
            if (continuingSave || shownSave != null)
                defaults = defaults.ToDictionary(value => value.Key, value => C3MatchRules.SetsStartSky(value.Key)
                    ? C3MatchRules.FindRule(value.Key).TextOf(C3MatchRules.Default) : value.Value);
            spawnPreview.Peace = presets.PeaceTimes.Find(Rules.PeaceTime) is { Minutes: not 0 };
            if (terrainTypes is { } installed)
                options = C3RoomOptions.Build(presets, Map, Least, installed, shownSave != null || continuingSave,
                    room: false, fromMap: fromMap, includeGeneratorFields: !continuingSave, unplayed: unplayedSave);
            if (!continuingSave) SyncGeneratorFields();
            foreach ((string key, C3Select field) in optionFields) Show(field, key);
            if (expanded)
                foreach (var row in ExpandedLayout.Where(row => row.Label == null && C3ContentSelects.IsSelect(row.Key)))
                    if (options.Find(row.Key) is { } option)
                    {
                        // Built before the presets loaded, it has no label yet.
                        C3Select field = optionFields[row.Key];
                        if (field.labelElement.parent == null)
                        {
                            field.Insert(0, field.labelElement);
                            field.labelElement.AddToClassList("c3-field-label");
                        }
                        C3UiText.Apply(field.labelElement, option.Label, text);
                    }
            if (optionFields.TryGetValue(TimeLimit, out C3Select timeLimit))
                timeLimit.style.display = HasTimeLimit ? DisplayStyle.Flex : DisplayStyle.None;
            if (adjustableSpeed != null)
            {
                adjustableSpeed.SetValueWithoutNotify(values[AdjustableSpeed] == C3MatchArgument.EnumName(C3AdjustableSpeedRule.On));
                adjustableSpeed.SetEnabled(options.Find(AdjustableSpeed)?.Editable == true);
            }
            playerCount.Indicator = fixedPlayerCount == 0;
            // Start positions only follow a shown preview.
            if (PreviewMode == C3MapPreview.Hidden) startPositions.SetEnabled(false);
            if (additional != null && additionalOptions != null)
            {
                additional.choices = AdditionalKeys().ToList();
                if (!additional.choices.Contains(activeOption)) activeOption = additional.choices[0];
                additional.ChoiceLabels = additional.choices.ToDictionary(key => key, key => ((string?)null,
                    text.Translate(options.Find(key)!.Label) + ": " + ValueText(text, options.Find(key), values[key])));
                additional.ChoiceClass = key =>
                    values[key] != defaults[key] && options.Find(key)?.Editable == true ? ChangedClass : null;
                additional.SetValueWithoutNotify(activeOption);
                bool own = CompactAdditional.Contains(activeOption);
                if (!own) Show(additionalOptions, activeOption);
                additionalOptions.style.display = own ? DisplayStyle.None : DisplayStyle.Flex;
                foreach (string key in CompactAdditional)
                    optionFields[key].style.display = key == activeOption ? DisplayStyle.Flex : DisplayStyle.None;
            }
            RefreshMarkers();
            RefreshRulesRows();
            // A language or addon change can change the defaults' and labels'
            // text without moving the columns: fit them again once laid out.
            ruleFields?.schedule.Execute(FitRuleBoxes);
        }

        private void Show(C3Select field, string key)
        {
            if (options.Find(key) is not { } option)
            {
                field.SetEnabled(false);
                return;
            }
            // A room's generator this install lacks has fields it cannot show.
            if (!values.TryGetValue(key, out string? current))
            {
                field.SetEnabled(false);
                return;
            }
            field.choices = option.Values.Where(value => value.Available || value.Name == current)
                .Select(value => value.Name).ToList();
            field.ChoiceLabels = ChoiceLabels(text, option);
            field.SetValueWithoutNotify(current);
            field.SetEnabled(option.Editable && C3RoomOptions.Counts(key, values));
            if (C3RoomOptions.GeneratorField(key))
                field.style.display = shownSave != null || Hidden(option) ? DisplayStyle.None : DisplayStyle.Flex;
        }

        // Marks each field off its default, with a tooltip naming the
        // default, and each heading over a marked field. A field a save fixes
        // is no choice, so it stays unmarked.
        private void RefreshMarkers()
        {
            var marked = new HashSet<Label>();
            void Mark(C3Select field, bool changed, string defaultText, Label? heading)
            {
                changed &= field.enabledSelf && field.style.display != DisplayStyle.None;
                MarkChanged(text, field, changed, defaultText);
                if (changed && heading != null) marked.Add(heading);
            }

            Label mapHeading = settingsHeading.TitleLabel;
            foreach ((string key, C3Select field) in optionFields)
            {
                if (!values.TryGetValue(key, out string? shown) || !defaults.TryGetValue(key, out string? unchanged)) continue;
                bool changed = shown != unchanged;
                string defaultText = ValueText(text, options.Find(key), unchanged);
                // An authored layout's count comes with the map.
                if (key == "start-points") changed &= fixedPlayerCount == 0;
                // The Adjustable speed gear belongs to the Game speed row.
                if (key == "game-speed" && adjustableSpeed != null)
                {
                    changed |= adjustableSpeed.enabledSelf && values[AdjustableSpeed] != defaults[AdjustableSpeed];
                    defaultText += ", " + text.Translate(options.Find(AdjustableSpeed)!.Label) + ": " +
                        ValueText(text, options.Find(AdjustableSpeed), defaults[AdjustableSpeed]);
                }
                Label? heading = key == "resources" ? resourcesHeading ?? mapHeading
                    : MainField(key) ? mapHeading
                    : ruleHeadings.TryGetValue(key, out Label rule) ? rule : null;
                Mark(field, changed, defaultText, heading);
            }
            if (additionalOptions != null)
            {
                Mark(additionalOptions, values[activeOption] != defaults[activeOption],
                    ValueText(text, options.Find(activeOption), defaults[activeOption]), null);
                // The compact list shows the other categories only by name.
                if (AdditionalKeys().Any(key => values[key] != defaults[key] && options.Find(key)!.Editable))
                    marked.Add(additionalLabel!);
                // Its one header is over every field.
                if (marked.Count != 0) marked.Add(mapHeading);
            }

            foreach (Label heading in ruleHeadings.Values.Append(additionalLabel).Append(resourcesHeading)
                         .Append(mapHeading).OfType<Label>().Distinct())
                heading.EnableInClassList(ChangedClass, marked.Contains(heading));
        }

        // Marks a field off its default, with a tooltip naming the default.
        internal static void MarkChanged(C3UiText uiText, VisualElement field, bool changed, string defaultText)
        {
            field.EnableInClassList(ChangedClass, changed);
            field.tooltip = changed
                ? uiText.Key("ui.custom_game.default", "Default: %value%").Replace("%value%", defaultText)
                : string.Empty;
        }

        // A rule box's narrowest and widest; its stylesheet starts it at the narrowest.
        private const float RuleBoxMin = 160, RuleBoxMax = 232;

        // A column's boxes share one width, that of its widest default value
        // within the bounds, so they line up whatever is picked; the labels
        // take the rest and a longer value ends in an ellipsis. A label with
        // a word longer than the rest leaves takes a line of its own over its
        // box, as a label never breaks inside a word.
        private void FitRuleBoxes()
        {
            if (ruleFields == null) return;
            static float Width(TextElement element, string value) => element.MeasureTextSize(value, 0,
                VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined).x;
            foreach (VisualElement column in ruleFields.Children())
            {
                var rows = optionFields.Where(pair => column.Contains(pair.Value) && pair.Value.resolvedStyle.display != DisplayStyle.None)
                    .Select(pair => (pair.Key, Field: pair.Value, Box: pair.Value.Q(className: "c3-select-trigger"), Value: pair.Value.Q<Label>("value")))
                    .ToList();
                float width = RuleBoxMin;
                foreach ((string key, C3Select field, VisualElement box, Label value) in rows)
                {
                    if (float.IsNaN(box.layout.width) || float.IsNaN(value.contentRect.width) || float.IsNaN(field.contentRect.width)) return;
                    string shown = defaults.TryGetValue(key, out string? unchanged) ? ValueText(text, options.Find(key), unchanged) : value.text;
                    float chrome = box.layout.width - value.contentRect.width;
                    width = Mathf.Max(width, Mathf.Ceil(Width(value, shown) + chrome));
                }
                width = Mathf.Min(width, RuleBoxMax);
                foreach ((_, C3Select field, VisualElement box, _) in rows)
                {
                    if (box.style.width.value.value != width) box.style.width = width;
                    Label label = field.labelElement;
                    if (label.parent != field) continue;
                    // Beside its box, past its gap (a stacked label has none, so
                    // the gap is the stylesheet's), and the gear on the Game speed row.
                    float beside = field.contentRect.width - width - (float)C3Space.Tight -
                        field.Children().Where(child => child != label && child != box).Sum(child => child.layout.width);
                    bool stacked = label.text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(word => Width(label, word) > beside);
                    field.EnableInClassList("c3-custom-game-rule-stacked", stacked);
                }
            }
        }

        private static C3Select AddSelect(VisualElement parent, string label, string name)
        {
            var select = new C3Select(label, new List<string>()) { name = name };
            parent.Add(select);
            return select;
        }

        // The addons the shown map was asked for: another set makes another map.

        internal void RefreshRoomPreview() => RequestGeneration(clearWhilePending: true);

        private void RequestGeneration() => RequestGeneration(clearWhilePending: false);

        private void RequestGeneration(bool clearWhilePending)
        {
            if (disposed) return;
            // GeneratorRandom accepts signed keys, but negative keys produce negative mask indices.
            pendingParameters = requestedParameters = Map.Parameters(Starts);
            bool canGenerate = !PresetsPending && PresetFailure == null && savedPresets == null;
            if (!canGenerate)
            {
                pendingParameters = null;
                if (!clearWhilePending) return;
            }
            version++;
            mapCompletion.TrySetCanceled();
            mapCompletion = new TaskCompletionSource<GeneratedMap>(TaskCreationOptions.RunContinuationsAsynchronously);
            previewCancellation?.Cancel();
            GeneratedMap = null;
            DrawAssignments();
            spawnPreview.Terrain = null;
            C3GeneratedObject.Destroy(previewTexture);
            previewTexture = null;
            generationStatus.text = text.Key("progressbar.generatingterrain", "Generating terrain...");
            generationStatus.style.display = canGenerate ? DisplayStyle.Flex : DisplayStyle.None;
            generationStatus.tooltip = string.Empty;
            if (canGenerate) generationSchedule.ExecuteLater(150);
            GenerationChanged?.Invoke();
        }

        private void BeginGeneration()
        {
            if (!generating && !disposed) _ = GenerateLatestAsync();
        }

        private async Task GenerateLatestAsync()
        {
            generating = true;
            try
            {
                // The native generator cannot be interrupted. Finish one job, discard stale results,
                // then generate only the latest request instead of spawning competing generators.
                while (pendingParameters != null && !disposed)
                {
                    MapParameters parameters = pendingParameters;
                    pendingParameters = null;
                    int requestVersion = version;
                    try
                    {
                        GeneratedMap map = await generateMap(parameters);
                        if (disposed || requestVersion != version) continue;
                        GeneratedMap = map;
                        DrawAssignments();
                        if (!externalAssignments) AssignmentsChanged?.Invoke(assignments);
                        mapCompletion.TrySetResult(map);
                        if (!launching) _ = UpdatePreviewAsync(map, requestVersion);
                        GenerationChanged?.Invoke();
                    }
                    catch (Exception exception)
                    {
                        if (disposed || requestVersion != version) continue;
                        mapCompletion.TrySetException(exception);
                        // A generator's own words for the player; anything else is logged.
                        if (exception is GeneratorRefusal refusal)
                        {
                            string said = C3TextMarkup.Escape(RefusalText(text, refusal));
                            generationStatus.text = MoreStarts(refusal) is { } more ? said + "\n" + more : said;
                            generationStatus.tooltip = string.Empty;
                        }
                        else
                        {
                            generationStatus.text = text.Key("ui.custom_game.map_generation_failed", "Map generation failed");
                            generationStatus.tooltip = exception.Message;
                            Debug.LogException(exception);
                        }
                        GenerationChanged?.Invoke();
                    }
                }
            }
            finally { generating = false; }
        }

        private void RefreshAssetPreview()
        {
            if (!disposed && !launching && GeneratedMap != null)
                _ = UpdatePreviewAsync(GeneratedMap, version);
        }

        private void RefreshPreview()
        {
            C3SettingsValues next = process.Settings.Current;
            bool changed = next.TextureQuality != previewSettings.TextureQuality ||
                next.TextureFiltering != previewSettings.TextureFiltering ||
                next.ShaderQuality != previewSettings.ShaderQuality ||
                next.EffectiveShadowQuality != previewSettings.EffectiveShadowQuality ||
                next.ShadowSampling != previewSettings.ShadowSampling ||
                next.WaterReflectionQuality != previewSettings.WaterReflectionQuality ||
                next.ScreenSpaceAmbientOcclusion != previewSettings.ScreenSpaceAmbientOcclusion ||
                next.FastApproximateAntiAliasing != previewSettings.FastApproximateAntiAliasing;
            previewSettings = next;
            if (changed && !disposed && !launching && GeneratedMap != null)
                _ = UpdatePreviewAsync(GeneratedMap, version);
        }

        private async Task UpdatePreviewAsync(GeneratedMap map, int requestVersion)
        {
            previewCancellation?.Cancel();
            using var cancellation = new CancellationTokenSource();
            previewCancellation = cancellation;
            generationStatus.text = text.Key("ui.custom_game.rendering_preview", "Rendering preview...");
            generationStatus.style.display = DisplayStyle.Flex;
            try
            {
                Texture2D texture = await createPreview(map, cancellation.Token);
                if (cancellation.IsCancellationRequested || disposed || requestVersion != version)
                {
                    C3GeneratedObject.Destroy(texture);
                    return;
                }
                C3GeneratedObject.Destroy(previewTexture);
                previewTexture = texture;
                spawnPreview.Terrain = texture;
                generationStatus.style.display = DisplayStyle.None;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception exception)
            {
                if (disposed || requestVersion != version || launching || cancellation.IsCancellationRequested) return;
                generationStatus.text = text.Key("ui.custom_game.map_preview_failed", "Map preview failed");
                generationStatus.tooltip = exception.Message;
                Debug.LogException(exception);
            }
            finally
            {
                if (previewCancellation == cancellation) previewCancellation = null;
            }
        }
    }
}
