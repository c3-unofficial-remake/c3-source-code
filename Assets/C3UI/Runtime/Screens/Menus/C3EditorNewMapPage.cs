// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3MapGenerator;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The editor's New map: the generated map's preview with its numbered
    // start points (Custom Game's) in a metal frame, the map running edge to
    // edge; beside it the map settings, then Refresh, which rolls new map
    // keys, and Generate, in a row of their own under the settings. The
    // preview sets the page's height: a generator with more fields than
    // fit beside it scrolls them, the buttons staying where they are.
    public sealed class C3EditorNewMapPage : VisualElement
    {
        internal C3EditorNewMapPage(C3UiText text, C3Process process) : this(text, null, process) { }

        internal C3EditorNewMapPage(C3UiText text, C3MatchPresets? presets, C3Process? process = null,
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? labels = null)
        {
            name = "editor-new-map";
            styleSheets.Add(Resources.Load<StyleSheet>("C3CustomGameScreen"));
            row = new C3Flex { Direction = C3FlexDirection.Row };
            Add(row);
            var side = new C3Flex { Padding = new C3Insets(C3Space.Gap) };
            side.style.flexShrink = 0;
            row.Add(side);
            var frame = new C3Metal { name = "preview-frame" };
            var square = new VisualElement { name = "preview-square" };
            square.style.width = square.style.height = PreviewSize;
            frame.Add(square);
            spawns = new C3SpawnPreview(square, (_, _) => { }, process) { Mode = C3MapPreview.Full };
            side.Add(frame);
            // As tall as the preview's side whatever it holds: its content
            // lies over it and adds nothing to its height.
            var beside = new VisualElement { name = "new-map-settings" };
            beside.style.flexGrow = 1;
            row.Add(beside);
            var column = new C3Flex();
            column.style.position = Position.Absolute;
            column.style.left = column.style.right = column.style.top = column.style.bottom = 0;
            beside.Add(column);
            var scroll = new C3ScrollView
            {
                // The dialog's body is the skin: a second would frame the fields apart from the preview.
                name = "new-map-fields", ShowMetalDivider = true, Skin = false,
                horizontalScrollerVisibility = ScrollerVisibility.Hidden
            };
            scroll.style.flexGrow = 1;
            scroll.style.minHeight = 0;
            column.Add(scroll);
            fields = new C3Flex { Gap = C3Space.Tight, Padding = new C3Insets(C3Space.Gap, C3Space.Gap, C3Space.None, C3Space.None) };
            scroll.Add(fields);
            this.text = text;
            this.presets = presets ?? C3MatchPresets.None;
            this.process = process;
            addonLabels = labels;
            values = C3LobbyMap.Fresh(new System.Random()).ToMap();
            RegisterCallback<DetachFromPanelEvent>(_ => ShowPreview(null, null));
            var refresh = new C3Button { name = "new-map-refresh", Size = C3ButtonSize.Small };
            refresh.SetCaptionKey("ui.editor.refresh", "Refresh");
            refresh.clicked += () =>
            {
                // New keys for the same settings.
                if (!PresetsAvailable) return;
                values[C3World.C3MapSettings.Seed] = C3LobbyMap.Fresh(new System.Random()).ToMap()[C3World.C3MapSettings.Seed];
                MapChanged?.Invoke();
            };
            Generate = new C3Button { name = "new-map-generate", Size = C3ButtonSize.Small };
            Generate.SetCaptionKey("ui.editor.generate", "Generate");
            Generate.clicked += () =>
            {
                if (PresetsAvailable) GenerateRequested?.Invoke(Map);
            };
            // The footer under the settings, the primary action on the right.
            var actions = new C3Flex
            {
                name = "new-map-actions", Direction = C3FlexDirection.Row, Justify = C3FlexJustify.End, Gap = C3Space.Inset,
                Padding = new C3Insets(C3Space.Tight, C3Space.Gap, C3Space.Gap, C3Space.None)
            };
            actions.style.flexShrink = 0;
            actions.Add(refresh);
            actions.Add(Generate);
            column.Add(actions);
            notice.style.minHeight = PreviewSize;
            Add(notice);
            if (presets != null) BuildFields();
            else
            {
                RegisterCallback<AttachToPanelEvent>(_ =>
                {
                    process!.Settings.Changed += ReloadPresets;
                    if (reopen) ReloadPresets();
                });
                RegisterCallback<DetachFromPanelEvent>(_ =>
                {
                    process!.Settings.Changed -= ReloadPresets;
                    reopen = true;
                    presetCancellation?.Cancel();
                });
                ReloadPresets();
            }
        }

        private void ReloadPresets()
        {
            reopen = false;
            presetCancellation?.Cancel();
            var request = new CancellationTokenSource();
            presetCancellation = request;
            CancellationToken cancellation = request.Token;
            Task loading = PresetsLoaded = ReloadPresetsAsync(request);
            C3Background.Run("new map presets", () => loading, cancellation);
        }

        internal Task PresetsLoaded { get; private set; } = Task.CompletedTask;
        private CancellationTokenSource? presetCancellation;
        private bool reopen;

        private async Task ReloadPresetsAsync(CancellationTokenSource request)
        {
            CancellationToken cancellation = request.Token;
            try
            {
                C3SettingsValues values = process!.Settings.Current;
                C3GameInstallation local = process.Install.WithoutAddonPins();
                C3MatchRules rules = C3WorldCatalogLoader.LocalRules(local.Addons, values);
                var readLabels = C3RoomOptions.LabelReader(local, rules, cancellation);
                async Task<(C3MatchPresets Presets, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Labels)> LoadAsync()
                {
                    C3MatchPresets loaded = await C3WorldCatalogLoader.LocalPresetsAsync(local, values, cancellation).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    return (loaded, await readLabels().ConfigureAwait(false));
                }

                var loading = LoadAsync();
                if (!loading.IsCompleted)
                {
                    PresetsAvailable = false;
                    row.SetEnabled(false);
                    Generate.SetEnabled(false);
                    notice.Show(text, null);
                    row.style.display = DisplayStyle.Flex;
                    MapChanged?.Invoke();
                }
                var loaded = await loading;
                cancellation.ThrowIfCancellationRequested();
                presets = loaded.Presets;
                addonLabels = loaded.Labels;
                BuildFields();
                row.style.display = DisplayStyle.Flex;
                row.SetEnabled(true);
                notice.Show(text, null);
                PresetsAvailable = true;
                Generate.SetEnabled(true);
                MapChanged?.Invoke();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (C3PresetLoadException failure)
            {
                if (!cancellation.IsCancellationRequested) ShowPresetFailure(failure);
            }
            finally
            {
                if (presetCancellation == request) presetCancellation = null;
                request.Dispose();
            }
        }

        internal void ShowPresetFailure(C3PresetLoadException failure)
        {
            PresetsAvailable = false;
            Generate.SetEnabled(false);
            row.style.display = DisplayStyle.None;
            notice.Show(text, failure);
            MapChanged?.Invoke();
        }

        // Generator, then one select a field the picked generator shows, as
        // Custom Game lists them (C3RoomOptions), then the player count; a
        // field with nothing to choose shows none (C3MatchSettingsPanel.Hidden).
        // Picking another generator builds its fields in place of these.
        private void BuildFields()
        {
            C3LobbyMap map = C3RoomOptions.Fit(presets, C3LobbyMap.FromMap(values));
            values = map.ToMap();
            C3RoomOptions options = C3RoomOptions.Build(presets, map, playing: 2);
            text.UseRoomLabels(options.WithLabels(addonLabels).Labels);
            fields.Clear();
            selects.Clear();
            // The page's own order for the original's fields, size first;
            // any other field follows in its schema's order.
            string[] first = { C3World.C3MapSettings.Generator, "size", "shape", "relief", "mines", "season" };
            foreach (C3RoomOption option in options.Options
                         .Where(option => C3RoomOptions.GeneratorField(option.Key) && !C3MatchSettingsPanel.Hidden(option))
                         .OrderBy(option => Array.IndexOf(first, option.Key) is var at && at < 0 ? first.Length : at)
                         .Concat(options.Options.Where(option => option.Key == "start-points")))
            {
                string key = option.Key;
                // A new map names its own player count: no Auto, and only counts the shape allows.
                var select = new C3Select(string.Empty, option.Values
                    .Where(value => key != "start-points" || (value.Name != "0" && value.Available))
                    .Select(value => value.Name).ToList()) { name = "new-map-" + key };
                select.ChoiceLabels = C3MatchSettingsPanel.ChoiceLabels(text, option);
                string initial = values.GetValueOrDefault(key, string.Empty);
                select.SetValueWithoutNotify(select.choices.Contains(initial) ? initial : select.choices[0]);
                values[key] = select.value;
                select.RegisterValueChangedCallback(evt =>
                {
                    if (evt.target != select) return;
                    values[key] = select.value;
                    if (key == C3World.C3MapSettings.Generator &&
                        presets.GeneratorOf(evt.previousValue) != presets.GeneratorOf(evt.newValue))
                    {
                        try { BuildFields(); }
                        catch (C3PresetLoadException failure)
                        {
                            ShowPresetFailure(failure);
                            return;
                        }
                    }
                    MapChanged?.Invoke();
                });
                selects.Add(key, select);
                fields.Add(C3EnvironmentPage.Row(new C3LocalizedLabel(option.Label), select));
            }
            fields.ApplyGap();
        }

        // The map's square inside its metal frame, 216 by 212 with the frame.
        private const float PreviewSize = 208f;
        private readonly C3SpawnPreview spawns;
        private readonly C3Flex fields;
        private readonly C3Flex row;
        private readonly C3PresetLoadNotice notice = new();
        private readonly C3UiText text;
        private C3MatchPresets presets;
        private readonly C3Process? process;
        private IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? addonLabels;
        private readonly Dictionary<string, C3Select> selects = new();
        private Dictionary<string, string> values;

        // The map the settings and the current keys make.
        public C3LobbyMap Map => C3LobbyMap.FromMap(values);

        // The preview's texture is the page's from here on; null clears it.
        // The generator's start point n is side n's start (C3UIHost.OpenEditor),
        // so each point carries that side's number and colour.
        public void ShowPreview(Texture2D? texture, GeneratedMap? map)
        {
            if (Preview != null) UnityEngine.Object.Destroy(Preview);
            spawns.Terrain = texture;
            int count = map?.PlayerSpawns.Count ?? 0;
            spawns.Show(map, Enumerable.Range(0, count).Select(side => (side, side, side)).ToList(),
                Enumerable.Range(0, count).ToList());
        }

        public Texture? Preview => spawns.Terrain;
        // A setting changed or refresh rolled new keys: the preview is stale.
        public event Action? MapChanged;
        // The selects shown now, by their settings' keys.
        public IReadOnlyDictionary<string, C3Select> Settings => selects;
        public C3Button Generate { get; }
        internal bool PresetsAvailable { get; private set; } = true;
        public event Action<C3LobbyMap>? GenerateRequested;
    }
}
