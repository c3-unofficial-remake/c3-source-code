// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Localization;
using C3World;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using C3Presentation;
using C3Rendering;
using C3Runtime;
using C3UI.Controls;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Settings
{
    public sealed class C3SettingsModal
    {
        private readonly C3Modal modal;
        private readonly C3SkinHeader pageHeading;
        private readonly C3Flex rows;
        private readonly C3ScrollView scroll;
        private readonly VisualElement navigation;
        private readonly C3Input search;
        private readonly C3Button save;
        private readonly C3Button cancel;
        private readonly Label empty;
        private C3HotkeysPanel hotkeys = null!;
        private C3LicensesPanel licenses = null!;
        private readonly C3Button resetHotkeys;
        private readonly VisualElement hotkeyActions;
        private readonly List<Category> categories = new();
        private readonly List<(VisualElement Header, Category Category, int Start)> sections = new();
        private readonly List<Action> refreshEditors = new();
        private C3SettingsValues draft;
        // An Apply is running: it holds Apply and Cancel until it ends.
        private bool applying;
        private int activeCategory;
        private C3ConfirmDialog? confirmation;
        private const string Off = "@CFG.VALUE.OFF";
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly string? launcher;
        private readonly C3MatchSpeedSetting? matchSpeed;
        private IReadOnlyList<C3SpeedPreset> speedPresets;
        private C3Select speedSelect = null!;
        private CancellationTokenSource? speedLoad;
        // In a room or match: the speed picked manually in Settings, kept
        // apart from draft.GameSpeed so unrelated Apply clicks never overwrite
        // the saved default, and the applied speed held until the server or
        // room confirms it.
        private int? pendingGameSpeed;
        private int? appliedGameSpeed;

        // launcher: what Restart starts the game again through, or null to
        // offer only Later, as in the editor or during a match.
        // matchSpeed: the running match's or open room's speed, or null in the
        // menu where Game speed edits the saved default directly.
        public C3SettingsModal(C3Process process, C3UiText text, string? launcher = null,
            C3MatchSpeedSetting? matchSpeed = null)
        {
            this.process = process;
            this.text = text;
            this.launcher = launcher;
            this.matchSpeed = matchSpeed;
            speedPresets = this.matchSpeed?.Presets ?? Array.Empty<C3SpeedPreset>();
            process.Settings.RefreshWindowSize();
            draft = process.Settings.Current;
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3Settings")
                ?? throw new InvalidOperationException("C3Settings.uxml is missing.");
            var holder = new VisualElement();
            template.CloneTree(holder);
            modal = holder.Q<C3Modal>("settings");
            modal.RemoveFromHierarchy();
            modal.CanDismiss = ConfirmClose;
            // C3Settings.uxml's inline style is a StyleSheet at the same
            // resource path; Resources.Load returns it before the .uss.
            modal.styleSheets.Add(Resources.LoadAll<StyleSheet>("C3Settings").SingleOrDefault(sheet => sheet.name == "C3Settings")
                ?? throw new InvalidOperationException("C3Settings.uss is missing."));
            var appliedMode = (draft.Fullscreen, draft.FullscreenType);
            void FollowDisplayMode()
            {
                // The OS or the fullscreen hotkey switched the window: the editors follow.
                var mode = (process.Settings.Current.Fullscreen, process.Settings.Current.FullscreenType);
                if (mode == appliedMode) return;
                appliedMode = mode;
                // This modal's own Apply, or its rollback when the save fails:
                // the draft keeps what the player chose.
                if (applying || mode == (draft.Fullscreen, draft.FullscreenType)) return;
                (draft.Fullscreen, draft.FullscreenType) = mode;
                Refresh();
            }
            process.Settings.Changed += FollowDisplayMode;
            process.Settings.HelpersChanged += Refresh;
            void FollowMatchSpeed()
            {
                bool visibilityChanged = false;
                if (this.matchSpeed?.Presets is { } loaded && !ReferenceEquals(speedPresets, loaded))
                {
                    visibilityChanged = (speedPresets.Count == 0) != (loaded.Count == 0);
                    ReplaceGameSpeeds(loaded);
                    pendingGameSpeed = null;
                }
                appliedGameSpeed = null;
                if (!MatchSpeedEditable ||
                    pendingGameSpeed == LiveSpeedIndex())
                    pendingGameSpeed = null;
                if (visibilityChanged) Refresh();
                else Changed();
            }
            if (this.matchSpeed != null) this.matchSpeed.Changed += FollowMatchSpeed;
            modal.Closed += () =>
            {
                speedLoad?.Cancel();
                speedLoad?.Dispose();
                speedLoad = null;
                process.Settings.Changed -= FollowDisplayMode;
                process.Settings.HelpersChanged -= Refresh;
                if (this.matchSpeed != null) this.matchSpeed.Changed -= FollowMatchSpeed;
                HideConfirmation();
                process.Settings.RestoreAudio();
                Closed?.Invoke();
            };

            search = modal.Q<C3Input>("settings-search");
            search.RegisterValueChangedCallback(_ => Filter());
            navigation = modal.Q<VisualElement>("settings-categories");
            pageHeading = modal.Q<C3SkinHeader>("settings-page-heading");
            scroll = modal.Q<C3ScrollView>("settings-scroll");
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            // MetalV separates the items from the scrollbar.
            scroll.VerticalRail.Add(new C3Rule { Orientation = C3RuleOrientation.Vertical });
            rows = new C3Flex { name = "settings-items", Gap = C3Space.Gap, Padding = new C3Insets(C3Space.Inset) };
            C3Tooltip.Prefer(rows, C3TooltipPlacement.Beside);
            scroll.Add(rows);
            BuildPages();
            Localize();
            empty = new C3LocalizedLabel("ui.settings.empty", "No settings match your search.");
            empty.AddToClassList("c3-settings-empty");
            scroll.Add(empty);

            pageHeading.Add(hotkeys.Heading);
            resetHotkeys = new C3Button("@ui.hotkeys.reset_all")
                { name = "hotkeys-reset-all", Size = C3ButtonSize.Medium };
            resetHotkeys.clicked += hotkeys.Reset;
            hotkeyActions = new VisualElement();
            hotkeyActions.style.flexGrow = 1;
            hotkeyActions.style.marginLeft = (float)C3Space.Panel;
            hotkeyActions.style.flexDirection = FlexDirection.Row;
            // Beside Cancel and Apply: the build line's note runs right past its column.
            hotkeyActions.style.justifyContent = Justify.FlexEnd;
            hotkeyActions.Add(resetHotkeys);
            modal.Q("settings-lead").Add(hotkeyActions);

            cancel = modal.Q<C3Button>("settings-cancel");
            cancel.clicked += modal.RequestDismissal;
            save = modal.Q<C3Button>("settings-save");
            save.clicked += () => _ = Save();
            Refresh();
            if (matchSpeed == null) LoadMenuSpeedPresets();
        }

        // Text that has no C3UiText binding: tooltips and the placeholder.
        private void Localize()
        {
            search.tooltip = text.Key("ui.settings.search", "Search all settings");
            search.Q<TextField>().textEdition.placeholder = text.Key("ui.settings.search_placeholder", "Search settings");
            rows.Query<C3SettingsItem>().ForEach(item => item.Localize());
        }

        public event Action? Closed;
        public void Show(C3ControlsRoot host)
        {
            hotkeys.Definitions = host.AssetProvider?.Catalog.Hotkeys ?? C3Hotkeys.Definitions;
            modal.Show(host);
        }
        // Off the screen: closed, or cleared away with its screen.
        public bool Shown => modal.panel != null;

        // Opens on a category by id, such as "general".
        public void ShowCategory(string id)
        {
            int index = categories.FindIndex(category => category.Button.name == id + "-category");
            if (index < 0) throw new ArgumentException($"No settings category '{id}'.", nameof(id));
            activeCategory = index;
            search.SetValueWithoutNotify(string.Empty);
            Filter();
        }
        public void Close() => modal.Close();

        private bool HasUnappliedChanges => !draft.Equals(process.Settings.Current) || pendingGameSpeed.HasValue;

        private bool ConfirmClose()
        {
            if (applying) return false;
            if (!HasUnappliedChanges) return true;
            if (confirmation != null) return false;
            hotkeys.CancelCapture();
            confirmation = new C3ConfirmDialog("@ui.settings.unapplied.title", "@ui.settings.unapplied.message",
                "@ui.settings.apply", "@btn.cancel") { name = "settings-confirm", PrimaryControl = "confirm" };
            C3Button discard = confirmation.AddAction("@ui.settings.discard", modal.Close);
            discard.name = "discard";
            confirmation.Cancelled += HideConfirmation;
            confirmation.Confirmed += async () =>
            {
                HideConfirmation();
                // A failure returns to the settings, still changed: that says it.
                if (await Save(reportFailure: false)) return;
                if (!HasUnappliedChanges) modal.Close();
            };
            confirmation.Open(modal);
            return false;
        }

        private void HideConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
        }

        private void BuildPages()
        {
            void Section(Category category, string id, string title, string? description = null)
            {
                var header = new Label { name = id + "-section" };
                C3UiText.Apply(header, title, text);
                header.AddToClassList("c3-custom-game-rule-heading");
                header.AddToClassList("c3-section-title");
                header.styleSheets.Add(Resources.LoadAll<StyleSheet>("C3CustomGameV2")
                    .Single(sheet => sheet.name == "C3CustomGameV2"));
                VisualElement heading = header;
                if (description != null)
                {
                    // The description shows and hides with its title.
                    heading = new VisualElement { name = id + "-heading" };
                    heading.Add(header);
                    var line = new Label { name = id + "-description" };
                    C3UiText.Apply(line, description, text);
                    line.AddToClassList("c3-settings-item-description");
                    heading.Add(line);
                }
                rows.Add(heading);
                sections.Add((heading, category, category.Rows.Count));
            }

            Category general = AddCategory("general", "@ui.settings.category.general");
            Section(general, "game", "@ui.settings.section.game");
            BuildGameSpeed(general);
            AddToggle(general, "autosave", "@ui.settings.autosave.title", "@ui.settings.autosave.description",
                () => draft.Autosave, value => draft.Autosave = value, process.Settings.Defaults.Autosave);
            Section(general, "profile", "@ui.settings.section.profile");
            // Endonyms, untranslated: a player stuck in a language they cannot
            // read still finds their own. The original only has translated names
            // (tools.txt CFG.VALUE.EN...).
            C3UiOverlayLocalization texts = process.TextCatalogs.Project;
            string[] locales = texts.Locales.ToArray();
            int LocaleIndex(string locale) => Math.Max(0, Array.IndexOf(locales, texts.Available(locale)));
            AddSelect(general, "locale", "@ui.settings.locale.title", "@ui.settings.locale.description",
                locales.Select(texts.Name).ToArray(), () => LocaleIndex(draft.Locale), value => draft.Locale = locales[value],
                LocaleIndex(process.Settings.Defaults.Locale), translateChoices: false);
            BuildProfile(general);
            Section(general, "interface", "@ui.settings.section.interface");
            AddSlider(general, "interface-scale", "@ui.settings.interface_scale.title", "@ui.settings.interface_scale.description",
                C3SettingsValues.MinimumInterfaceScale, C3SettingsValues.MaximumInterfaceScale,
                () => draft.InterfaceScale, value => draft.InterfaceScale = value, process.Settings.Defaults.InterfaceScale);
            AddToggle(general, "scale-cursor-with-interface", "@ui.settings.scale_cursor.title",
                "@ui.settings.scale_cursor.description", () => draft.ScaleCursorWithInterface,
                value => draft.ScaleCursorWithInterface = value, process.Settings.Defaults.ScaleCursorWithInterface);
            AddToggle(general, "new-ui", "@ui.settings.new_ui.title", "@ui.settings.new_ui.description",
                () => draft.NewUI, value => draft.NewUI = value, process.Settings.Defaults.NewUI);
            AddToggle(general, "control-groups", "@ui.settings.control_groups.title",
                "@ui.settings.control_groups.description", () => draft.ShowControlGroups,
                value => draft.ShowControlGroups = value, process.Settings.Defaults.ShowControlGroups);
            AddToggle(general, "squads", "@ui.settings.squads.title",
                "@ui.settings.squads.description", () => draft.ShowSquads,
                value => draft.ShowSquads = value, process.Settings.Defaults.ShowSquads);

            Helper(AddSelect(general, "inspection-mode", "@ui.settings.inspection.title", "@ui.settings.inspection.description",
                new[] { "@ui.settings.inspection.modern", "@ui.settings.inspection.legacy" },
                () => (int)draft.InspectionMode, value => draft.InspectionMode = (C3InspectionMode)value,
                (int)process.Settings.Defaults.InspectionMode));
            Helper(AddToggle(general, "mill-fields", "@ui.settings.mill_fields.title", "@ui.settings.mill_fields.description",
                () => draft.ShowMillFields, value => draft.ShowMillFields = value, process.Settings.Defaults.ShowMillFields));
            Helper(AddToggle(general, "weapon-ranges", "@ui.settings.weapon_ranges.title", "@ui.settings.weapon_ranges.description",
                () => draft.ShowWeaponRanges, value => draft.ShowWeaponRanges = value,
                process.Settings.Defaults.ShowWeaponRanges));
            Helper(AddToggle(general, "locked-commands", "@ui.settings.locked_commands.title",
                "@ui.settings.locked_commands.description", () => draft.ShowLockedCommands,
                value => draft.ShowLockedCommands = value, process.Settings.Defaults.ShowLockedCommands));

            // One select per badge group, all on the same modes, and
            // whether allies' objects get them too.
            Section(general, "world-badges", "@ui.settings.section.world_badges");
            string[] badgeModes =
            {
                "@ui.settings.world_badges.always", "@ui.settings.world_badges.show_on_hover",
                "@ui.settings.world_badges.hold_to_show",
                "@ui.settings.world_badges.hold_to_hide", "@ui.settings.world_badges.off"
            };
            void AddBadges(string id, string key, Func<C3WorldBadgeMode> read, Action<C3WorldBadgeMode> write,
                C3WorldBadgeMode defaultMode) =>
                Helper(AddSelect(general, id, $"@ui.settings.world_badges.{key}.title",
                    $"@ui.settings.world_badges.{key}.description", badgeModes, () => (int)read(),
                    value => write((C3WorldBadgeMode)value), (int)defaultMode));
            AddBadges("mine-badges", "mines", () => draft.MineBadges, value => draft.MineBadges = value,
                process.Settings.Defaults.MineBadges);
            AddBadges("transport-badges", "transports", () => draft.TransportBadges,
                value => draft.TransportBadges = value, process.Settings.Defaults.TransportBadges);
            AddBadges("production-badges", "production", () => draft.ProductionBadges,
                value => draft.ProductionBadges = value, process.Settings.Defaults.ProductionBadges);
            AddBadges("upgrade-badges", "upgrades", () => draft.UpgradeBadges, value => draft.UpgradeBadges = value,
                process.Settings.Defaults.UpgradeBadges);
            Helper(AddToggle(general, "allied-badges", "@ui.settings.world_badges.allies.title",
                "@ui.settings.world_badges.allies.description", () => draft.AlliedBadges,
                value => draft.AlliedBadges = value, process.Settings.Defaults.AlliedBadges));

            Category controls = AddCategory("controls", "@ui.settings.category.controls");
            AddToggle(controls, "edge-scrolling", "@ui.settings.edge_scrolling.title", "@ui.settings.edge_scrolling.description",
                () => draft.EdgeScrolling, value => draft.EdgeScrolling = value, process.Settings.Defaults.EdgeScrolling);
            Helper(AddToggle(controls, "minimap-zoom", "@ui.settings.minimap_zoom.title", "@ui.settings.minimap_zoom.description",
                () => draft.MinimapZoom, value => draft.MinimapZoom = value, process.Settings.Defaults.MinimapZoom));
            AddToggle(controls, "touchpad", "@ui.settings.touchpad.title", "@ui.settings.touchpad.description",
                () => draft.Touchpad, value => draft.Touchpad = value, process.Settings.Defaults.Touchpad);
            AddSlider(controls, "camera-move-speed", "@ui.settings.camera_move_speed.title", "@ui.settings.camera_move_speed.description", 0.25f, 3,
                () => draft.CameraMoveSpeed, value => draft.CameraMoveSpeed = value, process.Settings.Defaults.CameraMoveSpeed);
            AddSlider(controls, "camera-zoom-speed", "@ui.settings.camera_zoom_speed.title", "@ui.settings.camera_zoom_speed.description", 0.25f, 3,
                () => draft.CameraZoomSpeed, value => draft.CameraZoomSpeed = value, process.Settings.Defaults.CameraZoomSpeed);
            AddSlider(controls, "camera-rotation-speed", "@ui.settings.camera_rotation_speed.title",
                "@ui.settings.camera_rotation_speed.description", 0.25f, 3,
                () => draft.CameraRotationSpeed, value => draft.CameraRotationSpeed = value, process.Settings.Defaults.CameraRotationSpeed);

#if !UNITY_STANDALONE_OSX && !UNITY_EDITOR_OSX
            AddToggle(controls, "mouse-lock", "@ui.settings.mouse_lock.title", "@ui.settings.mouse_lock.description",
                () => draft.MouseLock, value => draft.MouseLock = value, process.Settings.Defaults.MouseLock);
#endif
            AddToggle(controls, "repeating-production", "@ui.settings.repeating_production.title", "@ui.settings.repeating_production.description",
                () => draft.RepeatingProductionOnLeftClick, value => draft.RepeatingProductionOnLeftClick = value,
                process.Settings.Defaults.RepeatingProductionOnLeftClick);
            AddSelect(controls, "box-selection", "@ui.settings.box_selection.title", "@ui.settings.box_selection.description",
                new[] { "@ui.settings.box_selection.land_first", "@ui.settings.box_selection.ships_first",
                    "@ui.settings.box_selection.everything" },
                () => (int)draft.BoxSelection, value => draft.BoxSelection = (C3BoxSelection)value,
                (int)process.Settings.Defaults.BoxSelection);
            AddToggle(controls, "z-selects-all-types", "@ui.settings.z_selects_all_types.title", "@ui.settings.z_selects_all_types.description",
                () => draft.ZSelectsAllTypes, value => draft.ZSelectsAllTypes = value, process.Settings.Defaults.ZSelectsAllTypes);
            AddToggle(controls, "squad-first-row", "@ui.settings.squad_first_row.title", "@ui.settings.squad_first_row.description",
                () => draft.SquadCenterOnFirstRow, value => draft.SquadCenterOnFirstRow = value,
                process.Settings.Defaults.SquadCenterOnFirstRow);
            Helper(AddToggle(controls, "plan-buildings", "@ui.settings.plan_buildings.title", "@ui.settings.plan_buildings.description",
                () => draft.ShiftPlansBuildings, value => draft.ShiftPlansBuildings = value,
                process.Settings.Defaults.ShiftPlansBuildings));
            Helper(AddToggle(controls, "ferry-landing-spots", "@ui.settings.ferry_landing_spots.title",
                "@ui.settings.ferry_landing_spots.description", () => draft.FerryLandingSpots,
                value => draft.FerryLandingSpots = value, process.Settings.Defaults.FerryLandingSpots));

            Category graphics = AddCategory("graphics", "@ui.settings.category.graphics");
            Section(graphics, "display", "@ui.settings.section.display");
            AddToggle(graphics, "fullscreen", "@ui.settings.fullscreen.title", "@ui.settings.fullscreen.description",
                () => draft.Fullscreen, value => draft.Fullscreen = value, process.Settings.Defaults.Fullscreen)
                .Q<C3Checkbox>().RegisterValueChangedCallback(_ => Filter());
            C3FullscreenType[] fullscreenTypes = C3SettingsValues.FullscreenTypes(Application.platform);
            if (fullscreenTypes.Length > 1)
            {
                C3SettingsItem fullscreenTypeRow = AddSelect(graphics, "fullscreen-type", "@ui.settings.fullscreen_type.title",
                    "@ui.settings.fullscreen_type.description",
                    Array.ConvertAll(fullscreenTypes, type => type == C3FullscreenType.Borderless
                        ? "@ui.settings.fullscreen_type.borderless" : "@ui.settings.fullscreen_type.fullscreen"),
                    () => Math.Max(0, Array.IndexOf(fullscreenTypes, draft.FullscreenType)),
                    value => draft.FullscreenType = fullscreenTypes[value],
                    Math.Max(0, Array.IndexOf(fullscreenTypes, process.Settings.Defaults.FullscreenType)));
                fullscreenTypeRow.Available = () => draft.Fullscreen;
            }
            var resolutions = Screen.resolutions
                .Select(resolution => (Width: resolution.width, Height: resolution.height))
                .Append((Width: draft.ResolutionWidth, Height: draft.ResolutionHeight))
                .Append((Width: process.Settings.Defaults.ResolutionWidth, Height: process.Settings.Defaults.ResolutionHeight))
                .Where(resolution => resolution.Width >= 640 && resolution.Height >= 480)
                .Distinct()
                .OrderBy(resolution => resolution.Width)
                .ThenBy(resolution => resolution.Height)
                .ToList();
            var resolutionSelect = new C3Select(string.Empty,
                resolutions.Select(resolution => $"{resolution.Width} × {resolution.Height}").ToList());
            resolutionSelect.RegisterValueChangedCallback(_ =>
            {
                if (resolutionSelect.index < 0) return;
                var resolution = resolutions[resolutionSelect.index];
                (draft.ResolutionWidth, draft.ResolutionHeight) = (resolution.Width, resolution.Height);
                Changed();
            });
            refreshEditors.Add(() => resolutionSelect.SetValueWithoutNotify(
                $"{draft.ResolutionWidth} × {draft.ResolutionHeight}"));
            C3SettingsItem resolutionRow = AddRow(graphics, "resolution", "@ui.settings.display_resolution.title", "@ui.settings.display_resolution.description", resolutionSelect,
                () => (draft.ResolutionWidth, draft.ResolutionHeight) =
                    (process.Settings.Defaults.ResolutionWidth, process.Settings.Defaults.ResolutionHeight),
                () => (draft.ResolutionWidth, draft.ResolutionHeight) !=
                    (process.Settings.Defaults.ResolutionWidth, process.Settings.Defaults.ResolutionHeight));
            // A window keeps the size it is resized to; Save records it.
            resolutionRow.Available = () => draft.Fullscreen &&
                !C3SettingsValues.FullscreenAtDisplaySize(Application.platform);
            var actualResolution = new Label();
            var worldResolution = new Label();
            void RefreshRenderSize()
            {
                Camera camera = Camera.main;
                Vector2Int output = camera != null
                    ? new Vector2Int(camera.pixelWidth, camera.pixelHeight)
                    : new Vector2Int(Screen.width, Screen.height);
                actualResolution.text = $"{output.x} × {output.y}";
                // Previews the unsaved render scale; URP truncates the scaled size.
                float scale = process.Graphics.WorldScale(draft);
                worldResolution.text = $"{(int)(output.x * scale)} × {(int)(output.y * scale)}";
            }
            RefreshRenderSize();
            actualResolution.schedule.Execute(RefreshRenderSize).Every(250);
            AddRow(graphics, "actual-resolution", "@ui.settings.actual_resolution.title",
                "@ui.settings.actual_resolution.description", actualResolution, () => { }, () => false);
            AddToggle(graphics, "vertical-sync", "@ui.settings.vertical_sync.title", "@ui.settings.vertical_sync.description",
                () => draft.VerticalSync, value => draft.VerticalSync = value, process.Settings.Defaults.VerticalSync);
            var limits = new List<string> { "@randommap.settings.limit.default", "30 FPS", "60 FPS", "90 FPS", "120 FPS", "144 FPS", "240 FPS" };
            C3FrameRateLimit[] rates = { C3FrameRateLimit.Unlimited, C3FrameRateLimit.Fps30, C3FrameRateLimit.Fps60,
                C3FrameRateLimit.Fps90, C3FrameRateLimit.Fps120, C3FrameRateLimit.Fps144, C3FrameRateLimit.Fps240 };
            var frameRate = new C3Select(string.Empty, limits);
            frameRate.RegisterValueChangedCallback(_ => { draft.FrameRateLimit = rates[frameRate.index]; Changed(); });
            refreshEditors.Add(() =>
            {
                frameRate.SetValueWithoutNotify(limits[Array.IndexOf(rates, draft.FrameRateLimit)]);
                frameRate.SetEnabled(!draft.VerticalSync);
            });
            AddRow(graphics, "frame-rate", "@ui.settings.frame_rate.title", "@ui.settings.frame_rate.description", frameRate,
                () => draft.FrameRateLimit = process.Settings.Defaults.FrameRateLimit,
                () => draft.FrameRateLimit != process.Settings.Defaults.FrameRateLimit);

            string[] lowMediumHigh = { "@settings.low", "@settings.medium", "@settings.high" };
            C3GraphicsBackend[] backends = C3GraphicsBackends.Supported(Application.platform);
            if (C3GraphicsBackends.HasChoice(Application.platform))
                AddSelect(graphics, "graphics-backend", "@ui.settings.graphics_backend.title",
                    "@ui.settings.graphics_backend.description",
                    Array.ConvertAll(backends, backend => backend == C3GraphicsBackend.Automatic
                        ? "@ui.settings.graphics_backend.automatic" : backend.ToString()),
                    () => Math.Max(0, Array.IndexOf(backends, draft.GraphicsBackend)),
                    value => draft.GraphicsBackend = backends[value], 0);
            Section(graphics, "rendering", "@ui.settings.section.rendering");
            AddSlider(graphics, "render-scale", "@ui.settings.render_scale.title", "@ui.settings.render_scale.description",
                0.5f, 2f, () => draft.RenderScalePercent / 100f,
                value => draft.RenderScalePercent = Mathf.RoundToInt(value * 20) * 5, 1f, step: 0.05f);
            AddRow(graphics, "world-resolution", "@ui.settings.world_resolution.title",
                "@ui.settings.world_resolution.description", worldResolution, () => { }, () => false);
            refreshEditors.Add(RefreshRenderSize);
            C3SettingsItem upscalerRow = AddSelect(graphics, "upscaler", "@ui.settings.upscaler.title",
                "@ui.settings.upscaler.description", new[] { "FSR 1.0", "@ui.settings.upscaler.bilinear" },
                () => (int)draft.Upscaler, value => draft.Upscaler = (C3Upscaler)value, 0);
            C3SettingsItem sharpnessRow = AddSlider(graphics, "fsr-sharpness", "@ui.settings.fsr_sharpness.title",
                "@ui.settings.fsr_sharpness.description", 0, 1, () => draft.FsrSharpness,
                value => draft.FsrSharpness = value, process.Settings.Defaults.FsrSharpness);
            refreshEditors.Add(() =>
            {
                bool upscales = draft.RenderScalePercent < 100;
                upscalerRow.SetEditorEnabled(upscales);
                sharpnessRow.SetEditorEnabled(upscales && draft.Upscaler == C3Upscaler.Fsr);
            });
            AddToggle(graphics, "fast-approximate-anti-aliasing", "@ui.settings.fxaa.title",
                "@ui.settings.fxaa.description",
                () => draft.FastApproximateAntiAliasing,
                value => draft.FastApproximateAntiAliasing = value,
                process.Settings.Defaults.FastApproximateAntiAliasing);
            AddToggle(graphics, "screen-space-ambient-occlusion", "@ui.settings.ssao.title",
                "@ui.settings.ssao.description",
                () => draft.ScreenSpaceAmbientOcclusion,
                value => draft.ScreenSpaceAmbientOcclusion = value,
                process.Settings.Defaults.ScreenSpaceAmbientOcclusion);

            Section(graphics, "quality", "@ui.settings.section.quality");
            AddSelect(graphics, "graphics-preset", "@ui.settings.graphics_preset.title",
                "@ui.settings.graphics_preset.description",
                lowMediumHigh.Append("@settings.text.presetcustom").ToArray(),
                () => (int)draft.GraphicsPresetAmong(process.Settings.Enhancements),
                value => draft.ApplyGraphicsPreset((C3GraphicsPreset)value, process.Settings.Enhancements),
                (int)process.Settings.Defaults.GraphicsPresetAmong(process.Settings.Enhancements));
            AddSelect(graphics, "texture-filtering", "@ui.settings.texture_filtering.title",
                "@ui.settings.texture_filtering.description",
                new[]
                {
                    "@CFG.VALUE.TFNONE", "@CFG.VALUE.TFISOTROPIC", "@ui.settings.texture_filtering.anisotropic_2x",
                    "@CFG.VALUE.TFANISOTROPIC4X", "@CFG.VALUE.TFANISOTROPIC8X", "@CFG.VALUE.TFANISOTROPIC16X"
                },
                () => (int)draft.TextureFiltering,
                value => draft.TextureFiltering = (C3TextureFiltering)value,
                (int)process.Settings.Defaults.TextureFiltering);
            AddSelect(graphics, "texture-quality", "@ui.settings.texture_quality.title",
                "@ui.settings.texture_quality.description",
                lowMediumHigh,
                () => (int)draft.TextureQuality,
                value => draft.TextureQuality = (C3TextureQuality)value,
                (int)process.Settings.Defaults.TextureQuality);
            AddSelect(graphics, "shader-quality", "@ui.settings.shader_quality.title",
                "@ui.settings.shader_quality.description",
                new[] { "@CFG.VALUE.SHADERTYPE.1", "@CFG.VALUE.SHADERTYPE.3" },
                () => (int)draft.ShaderQuality,
                value => draft.ShaderQuality = (C3ShaderQuality)value,
                (int)process.Settings.Defaults.ShaderQuality);
            C3SettingsItem normalShadows = AddSelect(graphics, "shadow-quality", "@ui.settings.shadows.title",
                "@ui.settings.shadows.description",
                new[] { Off, "@ui.settings.shadows.low", "@ui.settings.shadows.medium", "@ui.settings.shadows.high" },
                () => (int)draft.EffectiveShadowQuality,
                value =>
                {
                    if (draft.ShadowSampling == C3ShadowSamplingStyle.Default)
                        draft.ShadowQuality = (C3ShadowQuality)value;
                },
                (int)process.Settings.Defaults.ShadowQuality);
            Label shadowOverrideNote = normalShadows.AddNote("@ui.settings.shadows.overridden");
            refreshEditors.Add(() =>
            {
                bool overridden = draft.ShadowSampling != C3ShadowSamplingStyle.Default;
                normalShadows.SetEditorEnabled(!overridden);
                shadowOverrideNote.style.display = overridden ? DisplayStyle.Flex : DisplayStyle.None;
            });
            AddSelect(graphics, "water-reflection-quality", "@ui.settings.water_reflection.title",
                "@ui.settings.water_reflection.description",
                new[] { "@CFG.VALUE.WRMLOW", "@CFG.VALUE.WRMMEDIUM", "@CFG.VALUE.WRMHIGH" },
                () => (int)draft.WaterReflectionQuality,
                value => draft.WaterReflectionQuality = (C3WaterReflectionQuality)value,
                (int)process.Settings.Defaults.WaterReflectionQuality);
            // Hidden, as every section without rows, until an enhancement is declared.
            Section(graphics, "enhancements", "@ui.settings.section.enhancements",
                "@ui.settings.section.enhancements.description");
            foreach (C3Enhancement enhancement in process.Settings.Enhancements)
                AddToggle(graphics, "enhancement-" + enhancement.Key, enhancement.Title, enhancement.Description,
                    () => draft.Enhancement(enhancement), value => draft.SetEnhancement(enhancement, value),
                    process.Settings.Defaults.Enhancement(enhancement));

            Category audio = AddCategory("audio", "@ui.settings.category.audio");
            AddSlider(audio, "master-volume", "@ui.settings.master_volume.title", "@ui.settings.master_volume.description", 0, 1,
                () => draft.MasterVolume, value =>
                {
                    draft.MasterVolume = value;
                    process.Settings.PreviewAudio(draft);
                }, process.Settings.Defaults.MasterVolume);
            AddSlider(audio, "music-volume", "@ui.settings.music_volume.title", "@ui.settings.music_volume.description", 0, 1,
                () => draft.MusicVolume, value =>
                {
                    draft.MusicVolume = value;
                    process.Settings.PreviewAudio(draft);
                }, process.Settings.Defaults.MusicVolume);
            AddSlider(audio, "ambient-volume", "@ui.settings.ambient_volume.title", "@ui.settings.ambient_volume.description", 0, 1,
                () => draft.AmbientVolume, value =>
                {
                    draft.AmbientVolume = value;
                    process.Settings.PreviewAudio(draft);
                }, process.Settings.Defaults.AmbientVolume);
            AddSlider(audio, "sound-effects-volume", "@ui.settings.sound_effects_volume.title", "@ui.settings.sound_effects_volume.description", 0, 1,
                () => draft.SoundEffectsVolume, value =>
                {
                    draft.SoundEffectsVolume = value;
                    process.Settings.PreviewAudio(draft);
                },
                process.Settings.Defaults.SoundEffectsVolume);
            AddSlider(audio, "interface-volume", "@ui.settings.interface_volume.title", "@ui.settings.interface_volume.description", 0, 1,
                () => draft.InterfaceVolume, value =>
                {
                    draft.InterfaceVolume = value;
                    process.Settings.PreviewAudio(draft);
                },
                process.Settings.Defaults.InterfaceVolume);
            AddSlider(audio, "voice-volume", "@ui.settings.voice_volume.title", "@ui.settings.voice_volume.description", 0, 1,
                () => draft.VoiceVolume, value =>
                {
                    draft.VoiceVolume = value;
                    process.Settings.PreviewAudio(draft);
                }, process.Settings.Defaults.VoiceVolume);
            AddToggle(audio, "chat-sound", "@ui.settings.chat_sound.title", "@ui.settings.chat_sound.description",
                () => draft.ChatSound, value => draft.ChatSound = value, process.Settings.Defaults.ChatSound);

            Category hotkeyCategory = AddCategory("hotkeys", "@settings.text.keybinding");
            hotkeys = new C3HotkeysPanel(text, draft.Hotkeys, value =>
            {
                draft.Hotkeys = value;
                Changed();
            });
            modal.Q("settings-page-body").Add(hotkeys);
            var configureHotkeys = new C3Button("@settings.text.keybinding") { name = "configure-hotkeys" };
            configureHotkeys.clicked += () => ShowCategory("hotkeys");
            AddRow(hotkeyCategory, "hotkeys", "@settings.text.keybinding", "@ui.hotkeys.description", configureHotkeys,
                hotkeys.Reset, () => draft.Hotkeys.Length > 0);

            // Folders is no setting: its tab sits apart, at the bottom of the column.
            Category folders = AddCategory("folders", "@ui.settings.category.folders");
            folders.Button.style.marginTop = StyleKeyword.Auto;
            AddFolder(folders, "matches-folder", "@ui.settings.matches_folder.title",
                "@ui.settings.matches_folder.description", () => process.UserData.Matches);
            AddFolder(folders, "screenshots-folder", "@ui.settings.screenshots_folder.title",
                "@ui.settings.screenshots_folder.description", () => process.UserData.Screenshots);
            AddFolder(folders, "logs-folder", "@ui.settings.logs_folder.title",
                "@ui.settings.logs_folder.description", () => Path.GetDirectoryName(Application.consoleLogPath)!);

            // Its own page, like the hotkeys: no setting rows, never searched.
            AddCategory("licenses", "@ui.settings.category.licenses");
            licenses = new C3LicensesPanel();
            modal.Q("settings-page-body").Add(licenses);
        }

        private void BuildGameSpeed(Category general)
        {
            speedSelect = new C3Select(string.Empty, speedPresets.Select(preset => preset.Label).ToList()) { name = "game-speed" };
            int DefaultIndex() => SpeedIndex(speedPresets, process.Settings.Defaults.GameSpeed);
            int Read() => matchSpeed != null ? pendingGameSpeed ?? LiveSpeedIndex() : SpeedIndex(speedPresets, draft.GameSpeed);
            void Pick(int picked)
            {
                if (speedPresets.Count == 0) return;
                if (matchSpeed != null)
                {
                    if (!MatchSpeedEditable) return;
                    pendingGameSpeed = picked == LiveSpeedIndex() ? null : picked;
                }
                else draft.GameSpeed = speedPresets[picked].Id;
            }
            speedSelect.RegisterValueChangedCallback(evt =>
            {
                int picked = speedSelect.choices.IndexOf(evt.newValue);
                if (picked < 0 || picked == Read()) return;
                Pick(picked);
                Changed();
            });
            refreshEditors.Add(() => speedSelect.SetValueWithoutNotify(
                speedPresets.Count == 0 ? string.Empty : speedPresets[Read()].Label));
            C3SettingsItem row = AddRow(general, "game-speed", C3MatchSpeedText.SettingSource,
                "@ui.settings.game_speed.description", speedSelect, () => Pick(DefaultIndex()),
                () => speedPresets.Count != 0 && Read() != DefaultIndex());
            row.Available = () => speedPresets.Count != 0;
            if (matchSpeed == null) return;
            Label notice = row.AddNotice(string.Empty);
            string? shownReason = null;
            refreshEditors.Add(() =>
            {
                bool editable = MatchSpeedEditable;
                row.SetEditorEnabled(editable);
                string? reason = matchSpeed.DisabledReason;
                if (reason != shownReason)
                {
                    shownReason = reason;
                    if (reason != null) C3UiText.Apply(notice, reason, text);
                }
                notice.style.display = reason != null ? DisplayStyle.Flex : DisplayStyle.None;
            });
        }

        // The data's speeds; none without a game root.
        private void LoadMenuSpeedPresets()
        {
            try { process.Install.ResolveGameRoot(); }
            catch (DirectoryNotFoundException) { return; }
            speedLoad = new CancellationTokenSource();
            CancellationToken cancellation = speedLoad.Token;
            C3Background.Run("settings speed presets", async () =>
            {
                C3MatchPresets loaded = await C3WorldCatalogLoader.SummaryPresetsAsync(process.Install,
                    C3MatchSettingsPanel.AddonRules(process), cancellationToken: cancellation);
                cancellation.ThrowIfCancellationRequested();
                ReplaceGameSpeeds(loaded.Speeds.Rows);
                Refresh();
            }, cancellation);
        }

        private void ReplaceGameSpeeds(IReadOnlyList<C3SpeedPreset> loaded)
        {
            speedPresets = loaded;
            speedSelect.choices = loaded.Select(preset => preset.Label).ToList();
        }

        private int LiveSpeedIndex() =>
            Math.Clamp(appliedGameSpeed ?? matchSpeed!.CurrentPreset(), 0, Math.Max(0, speedPresets.Count - 1));

        private bool MatchSpeedEditable => speedPresets.Count != 0 && matchSpeed is { Editable: true } &&
            ReferenceEquals(speedPresets, matchSpeed.Presets);

        // The id's row, else the settings' default speed's, else the
        // presets' default, else the first.
        private int SpeedIndex(IReadOnlyList<C3SpeedPreset> presets, string? id)
        {
            foreach (string? wanted in new[] { id, process.Settings.Defaults.GameSpeed })
                if (!string.IsNullOrEmpty(wanted))
                    for (int index = 0; index < presets.Count; index++)
                        if (presets[index].Id == wanted) return index;
            for (int index = 0; index < presets.Count; index++)
                if (presets[index].IsDefault) return index;
            return 0;
        }

        // Who the player is in rooms and online.
        private void BuildProfile(Category general)
        {
            var playerName = new C3Input(string.Empty) { name = "player-name-input" };
            // Empty means the OS user name, which the placeholder shows.
            playerName.Q<TextField>().maxLength = 32;
            playerName.Q<TextField>().textEdition.placeholder = Environment.UserName;
            playerName.RegisterValueChangedCallback(evt => { draft.PlayerName = evt.newValue; Changed(); });
            refreshEditors.Add(() =>
            {
                // Streamer mode shows the stand-in, read-only, never the nickname.
                playerName.SetValueWithoutNotify(draft.StreamerMode
                    ? text.StreamerNames.StandIn(draft.EffectivePlayerName, process.Settings.Current.Locale)
                    : draft.PlayerName ?? string.Empty);
                playerName.SetEnabled(!draft.StreamerMode);
                playerName.tooltip = draft.StreamerMode ? text.Translate("@ui.settings.streamer_mode.hidden") : null;
            });
            AddRow(general, "player-name", "@ui.settings.player_name.title", "@ui.settings.player_name.description", playerName,
                () => draft.PlayerName = process.Settings.Defaults.PlayerName,
                () => draft.EffectivePlayerName != process.Settings.Defaults.EffectivePlayerName);
            AddToggle(general, "streamer-mode", "@ui.settings.streamer_mode.title", "@ui.settings.streamer_mode.description",
                () => draft.StreamerMode, value => draft.StreamerMode = value, process.Settings.Defaults.StreamerMode);
            AddToggle(general, "discord-activity", "@ui.settings.discord_activity.title",
                "@ui.settings.discord_activity.description", () => draft.DiscordActivity,
                value => draft.DiscordActivity = value, process.Settings.Defaults.DiscordActivity);

            // Only rooms use the preferred colour; wrap into two rows of eight.
            // A flex gap trails every swatch but the last, shifting the last row
            // off the columns, so each column but the first leads with the gap.
            const int ColorColumns = 8;
            var colors = new VisualElement { name = "player-color" };
            colors.style.flexDirection = FlexDirection.Row;
            colors.style.alignItems = Align.Center;
            colors.style.flexShrink = 0;
            colors.style.flexWrap = Wrap.Wrap;
            // 31 is --c3-size-flag-width, the swatch width in C3Settings.uss.
            colors.style.width = ColorColumns * 31 + (ColorColumns - 1) * (float)C3Space.Gap;
            var flags = new List<(C3Button Button, C3Image Flag)>();
            void ShowColor()
            {
                for (int index = 0; index < flags.Count; index++)
                {
                    bool chosen = index == draft.PlayerColor;
                    flags[index].Button.Checked = chosen;
                    flags[index].Flag.Source = chosen ? "hud-material://customgame.flag.2" : "hud-material://customgame.flag.1";
                }
            }

            for (int index = 0; index < C3SettingsValues.PlayerColors; index++)
            {
                int color = index;
                var button = new C3Button { name = "player-color-" + index, Size = C3ButtonSize.Plain,
                    tooltip = C3UiText.PlayerColorOf(text, process, index) };
                button.AddToClassList("c3-settings-player-color");
                if (index % ColorColumns != 0) button.style.marginLeft = (float)C3Space.Gap;
                var flag = new C3Image
                {
                    BackgroundSize = C3BackgroundSize.Stretch,
                    Tint = C3Objects.C3PlayerColors.FlagOf(process, index)
                };
                flag.AddToClassList("c3-settings-player-color-flag");
                button.Add(flag);
                button.clicked += () =>
                {
                    draft.PlayerColor = color;
                    ShowColor();
                    Changed();
                };
                flags.Add((button, flag));
                colors.Add(button);
            }

            refreshEditors.Add(ShowColor);
            AddRow(general, "player-color", "@ui.settings.player_color.title", "@ui.settings.player_color.description",
                colors, () => draft.PlayerColor = process.Settings.Defaults.PlayerColor,
                () => draft.PlayerColor != process.Settings.Defaults.PlayerColor);

            // What a room this player hosts does when a joiner lacks an addon.
            AddSelect(general, "addon-sharing", "@ui.settings.addon_sharing.title", "@ui.settings.addon_sharing.description",
                new[] { "@ui.settings.addon_sharing.on", "@ui.settings.addon_sharing.off", "@ui.settings.addon_sharing.request" },
                () => (int)draft.AddonSharing, value => draft.AddonSharing = (C3AddonSharing)value,
                (int)process.Settings.Defaults.AddonSharing);
        }

        private Category AddCategory(string id, string title)
        {
            var button = new C3Button(title) { name = id + "-category", Size = C3ButtonSize.Medium };
            int categoryIndex = categories.Count;
            button.clicked += () =>
            {
                activeCategory = categoryIndex;
                search.SetValueWithoutNotify(string.Empty);
                Filter();
            };
            navigation.Add(button);
            var category = new Category(title, button);
            categories.Add(category);
            return category;
        }

        // A helper's row: the player's own value, disabled, with a notice
        // while the match's Helpers rule binds this player
        // (C3Settings.HelpersOff); the match follows the forced value.
        private void Helper(C3SettingsItem row)
        {
            Label note = row.AddNotice("@ui.settings.helpers_off");
            refreshEditors.Add(() =>
            {
                bool off = process.Settings.HelpersOff;
                row.SetEditorEnabled(!off);
                note.style.display = off ? DisplayStyle.Flex : DisplayStyle.None;
            });
        }

        private C3SettingsItem AddRow(Category category, string id, string title, string description, VisualElement editor,
            Action reset, Func<bool> isNonDefault)
        {
            var item = new C3SettingsItem(text, id, title, description, editor, () => { reset(); Changed(); }, isNonDefault);
            category.Rows.Add(item);
            rows.Add(item);
            return item;
        }

        // A folder setting has nothing to reset: its row opens the folder.
        private void AddFolder(Category category, string id, string title, string description, Func<string> folder)
        {
            var open = new C3Button("@ui.folders.open");
            open.clicked += () => C3FileBrowser.Open(folder());
            AddRow(category, id, title, description, open, () => { }, () => false);
        }

        private C3SettingsItem AddToggle(Category category, string id, string title, string description,
            Func<bool> read, Action<bool> write, bool defaultValue)
        {
            return AddToggle(category, id, title, description, read, write, defaultValue,
                available: true);
        }

        private C3SettingsItem AddToggle(Category category, string id, string title, string description,
            Func<bool> read, Action<bool> write, bool defaultValue, bool available)
        {
            // The design's checkbox variant: the On/Off caption sits left of the box.
            var toggle = new C3Checkbox { name = id + "-toggle", LabelPosition = C3LabelPosition.Left };
            toggle.RegisterValueChangedCallback(evt => { write(evt.newValue); Changed(); });
            refreshEditors.Add(() =>
            {
                toggle.SetValueWithoutNotify(read());
                toggle.label = text.Translate(read() ? "@CFG.VALUE.ON" : Off);
                toggle.SetEnabled(available || read());
            });
            return AddRow(category, id, title, description, toggle, () => write(defaultValue), () => read() != defaultValue);
        }

        private C3SettingsItem AddSelect(Category category, string id, string title, string description,
            IReadOnlyList<string> choices, Func<int> read, Action<int> write, int defaultIndex,
            bool available = true, Func<string, bool>? choiceAvailable = null, bool translateChoices = true)
        {
            var select = new C3Select(string.Empty, choices.ToList()) { TranslateChoices = translateChoices };
            select.SetEnabled(available);
            select.IsChoiceAvailable = choiceAvailable;
            // The picked value comes from the event: a refresh may already
            // have shown the stored one again, and re-writing it is no pick.
            select.RegisterValueChangedCallback(evt =>
            {
                int picked = select.choices.IndexOf(evt.newValue);
                if (picked < 0 || picked == read()) return;
                write(picked);
                Changed();
            });
            refreshEditors.Add(() => select.SetValueWithoutNotify(choices[read()]));
            return AddRow(category, id, title, description, select,
                () => write(defaultIndex), () => read() != defaultIndex);
        }

        private C3SettingsItem AddSlider(Category category, string id, string title, string description, float minimum, float maximum,
            Func<float> read, Action<float> write, float defaultValue, float step = 0.01f)
        {
            // The slider fills the slot beside a fixed percentage readout.
            var editor = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Gap };
            editor.AddToClassList("c3-settings-slider");
            var slider = new C3Slider(string.Empty, minimum, maximum) { name = id + "-slider" };
            var value = new Label { name = id + "-value" };
            value.AddToClassList("c3-settings-item-value");
            slider.RegisterValueChangedCallback(evt => { write(Mathf.Round(evt.newValue / step) * step); Changed(); });
            refreshEditors.Add(() =>
            {
                slider.SetValueWithoutNotify(read());
                value.text = $"{Mathf.RoundToInt(read() * 100)}%";
            });
            editor.Add(slider);
            editor.Add(value);
            return AddRow(category, id, title, description, editor, () => write(defaultValue), () => read() != defaultValue);
        }

        private void Changed()
        {
            foreach (Action refresh in refreshEditors) refresh();
            save.SetEnabled(HasUnappliedChanges && !applying);
            cancel.SetEnabled(!applying);
            rows.Query<C3SettingsItem>().ForEach(item => item.UpdateReset());
        }

        private void Refresh()
        {
            Changed();
            Filter();
        }

        private void Filter()
        {
            string query = search.value.Trim();
            bool showHotkeys = query.Length == 0 && categories[activeCategory].Button.name == "hotkeys-category";
            bool showLicenses = query.Length == 0 && categories[activeCategory].Button.name == "licenses-category";
            hotkeys.Shown = showHotkeys;
            hotkeyActions.style.display = showHotkeys ? DisplayStyle.Flex : DisplayStyle.None;
            licenses.style.display = showLicenses ? DisplayStyle.Flex : DisplayStyle.None;
            scroll.style.display = showHotkeys || showLicenses ? DisplayStyle.None : DisplayStyle.Flex;
            if (!showHotkeys) hotkeys.CancelCapture();
            pageHeading.Title = query.Length == 0 ? categories[activeCategory].Title : "@ui.settings.search_results";
            int matches = 0;
            foreach (Category category in categories)
            {
                bool selected = query.Length == 0 && category == categories[activeCategory];
                int visible = 0;
                foreach (C3SettingsItem row in category.Rows)
                {
                    bool show = query.Length == 0 ? selected : (text.Translate(category.Title) + " " + row.SearchText)
                        .IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    show &= row.Available();
                    row.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
                    if (show) visible++;
                }
                category.Button.Checked = selected;
                matches += visible;
            }
            for (int index = 0; index < sections.Count; index++)
            {
                var section = sections[index];
                int end = index + 1 < sections.Count && sections[index + 1].Category == section.Category
                    ? sections[index + 1].Start : section.Category.Rows.Count;
                section.Header.style.display = section.Category.Rows.Skip(section.Start).Take(end - section.Start)
                    .Any(row => row.style.display.value == DisplayStyle.Flex) ? DisplayStyle.Flex : DisplayStyle.None;
            }
            empty.style.display = matches == 0 && !showHotkeys && !showLicenses ? DisplayStyle.Flex : DisplayStyle.None;
            scroll.scrollOffset = Vector2.zero;
        }

        // True when it asks to restart, which closes the settings itself.
        // While it runs, Apply and Cancel stay off: an apply that reruns the
        // asset stage takes seconds, and a second click would only queue it again.
        private async System.Threading.Tasks.Task<bool> Save(bool reportFailure = true)
        {
            if (applying) return false;
            applying = true;
            Changed();
            try
            {
                 if (!Application.isEditor && !draft.Fullscreen &&
                     !process.Settings.Current.Fullscreen && Screen.fullScreenMode == FullScreenMode.Windowed)
                 {
                     draft.WindowWidth = Math.Max(640, Screen.width);
                     draft.WindowHeight = Math.Max(480, Screen.height);
                 }
                 // New asset overrides rerun the asset stage: off the main
                 // thread, before the settings apply them.
                 C3SettingsValues values = draft;
                 IReadOnlyList<C3SpeedPreset> speedRows = speedPresets;
                 int? speedToApply = MatchSpeedEditable ? pendingGameSpeed : null;
                 await C3Assets.C3AssetSet.PrepareAsync(process, C3WorkshopAssets.GetRoots(values, process.Install));
                 if (speedToApply is int picked && ReferenceEquals(speedRows, speedPresets) && MatchSpeedEditable)
                     values.GameSpeed = speedRows[picked].Id;
                 else speedToApply = null;
                 C3SettingsValues previous = process.Settings.Current;
                 process.Settings.Save(values);
                 if (speedToApply is int applied)
                 {
                     draft.GameSpeed = values.GameSpeed;
                     pendingGameSpeed = null;
                     appliedGameSpeed = applied;
                     matchSpeed!.Request(applied);
                 }
                 applying = false;
                 Changed();
                 Localize();
                 bool backend = values.GraphicsBackend != previous.GraphicsBackend &&
                     C3GraphicsBackends.RequiresRestart(values.GraphicsBackend, Application.platform, SystemInfo.graphicsDeviceType);
                 bool enhancements = process.Settings.Enhancements.Any(enhancement =>
                     enhancement.RequiresRestart && values.Enhancement(enhancement) != previous.Enhancement(enhancement));
                 if (!backend && !enhancements) return false;
                 AskRestart(backend);
                 return true;
            }
            catch (Exception exception)
            {
                 // The settings kept what they had: the changes stay unapplied,
                 // and the player is told so instead of Apply seeming to do nothing.
                 Debug.LogException(exception);
                 applying = false;
                 Changed();
                 if (reportFailure && Shown) ReportFailure();
                 return false;
            }
        }

        private void ReportFailure()
        {
            HideConfirmation();
            hotkeys.CancelCapture();
            var paper = new C3ConfirmDialog("@ui.settings.failed.title", "@ui.settings.failed.message",
                "@ui.settings.apply", "@btn.close") { name = "settings-failed" };
            confirmation = paper;
            paper.ConfirmButton.style.display = DisplayStyle.None;
            paper.Cancelled += HideConfirmation;
            paper.Open(modal);
        }

        // Later keeps the saved backend or enhancements for the next start;
        // Restart starts the game again through its launcher, which passes
        // the backend's flag.
        private void AskRestart(bool backend)
        {
            HideConfirmation();
            hotkeys.CancelCapture();
            string message = launcher != null
                ? backend ? "@ui.settings.restart.message" : "@ui.settings.restart.enhancement_message"
                : backend ? "@ui.settings.restart.next_start" : "@ui.settings.restart.enhancement_next_start";
            var paper = new C3ConfirmDialog("@ui.settings.restart.title", message,
                "@ui.settings.restart.restart", "@ui.settings.restart.later") { name = "settings-restart" };
            confirmation = paper;
            if (launcher == null) paper.ConfirmButton.style.display = DisplayStyle.None;
            else paper.PrimaryControl = "confirm";
            paper.Cancelled += modal.Close;
            paper.Confirmed += () =>
            {
                try
                {
                    C3ChildProcess.Start(launcher!, C3GraphicsBackends.RestartArguments(Environment.GetCommandLineArgs()),
                        Environment.CurrentDirectory, redirect: false).Dispose();
                    Application.Quit();
                }
                catch (System.IO.IOException exception)
                {
                    Debug.LogError($"Could not restart through {launcher}: {exception.Message}");
                    modal.Close();
                }
            };
            paper.Open(modal);
        }

        private sealed class Category
        {
            public Category(string title, C3Button button)
            {
                Title = title;
                Button = button;
            }
            public string Title { get; }
            public C3Button Button { get; }
            public List<C3SettingsItem> Rows { get; } = new();
        }
    }
}
