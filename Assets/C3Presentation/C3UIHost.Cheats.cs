// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Gameplay;
using C3Lobby;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3UI.Screens.Settings;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Bot;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;
using C3Replication;

namespace C3Presentation
{
    // The cheats bar at the HUD's edge, its dialogs, the palette and photo mode.
    public sealed partial class C3UIHost
    {
        public void OpenCheats()
        {
            if (session.MapEditor.Transitioning) return;
            if (CheatsBar != null)
            {
                if (!session.MapEditor.IsOpen) CloseCheats();
                // The editor's bar stays, hidden or shown by the same key.
                else CheatsBar.style.display = CheatsBar.resolvedStyle.display == DisplayStyle.None ? DisplayStyle.Flex : DisplayStyle.None;
                return;
            }
            if (controls == null || view == null || session.Flow.Transitioning || SettingsOpen || result != null ||
                session.Match.Current is ReplayMatch || MatchClient() is not { } client ||
                !client.Editing.Available || client.Control.WaitingForPlayers || MatchHud() is not { } hud) return;
            ContinueGame();
            CheatsBar = new C3CheatsBar(session.MapEditor.IsOpen, process.Hotkeys);
            session.Ui.Layers.WindowFocusChanged += FocusEditorWindow;
            CheatsBar.Passability.SetValueWithoutNotify(session.Overlays.OccupiedCells.Enabled);
            CheatsBar.Passability.RegisterValueChangedCallback(evt => session.Overlays.OccupiedCells.Enabled = evt.newValue);
            CheatsBar.Landmass.SetValueWithoutNotify(client.Editing.ShowLandmass);
            CheatsBar.Landmass.RegisterValueChangedCallback(evt => client.Editing.ShowLandmass = evt.newValue);
            CheatsBar.FreeCamera.RegisterValueChangedCallback(evt => C3FreeCamera.Set(client, Camera.main, evt.newValue));
            CheatsBar.Fog.SetValueWithoutNotify(FogDrawn(client));
            CheatsBar.Fog.RegisterValueChangedCallback(evt => client.Players.ShowFog(evt.newValue));
            // Ctrl+F and the map's own fog switch it too, on the bar's
            // scheduler: the menu's rows run none while it is closed.
            CheatsBar.schedule.Execute(() => CheatsBar?.Fog.SetValueWithoutNotify(FogDrawn(client))).Every(200);
            // /freecamera switches it too.
            CheatsBar.FreeCamera.schedule.Execute(() => CheatsBar?.FreeCamera.SetValueWithoutNotify(C3FreeCamera.Enabled(Camera.main)))
                .Every(200);
            CheatsBar.PaletteRequested += () =>
            {
                if (CheatsPanel != null) ClosePalette();
                else OpenPalette();
            };
            CheatsBar.DialogRequested += ToggleCheatsDialog;
            CheatsBar.Photo.Checked = photoMode != null;
            CheatsBar.PhotoRequested += TogglePhotoMode;
            CheatsBar.LoadRequested += OpenEditorLoad;
            CheatsBar.ScenarioList = ScenarioList;
            WireScenarioMenu(CheatsBar);
            // The script plays on the world as it is: nothing to save first.
            CheatsBar.ScenarioRequested += path => PlayScenarioFromEditor(path);
            CheatsBar.ScenariosRequested += paths => PlayScenariosFromEditor(paths);
            CheatsBar.ScenarioFolderRequested += () =>
            {
                System.IO.Directory.CreateDirectory(process.UserData.Scripts);
                C3FileBrowser.Open(process.UserData.Scripts);
            };
            CheatsBar.AutosaveExists = () => System.IO.File.Exists(C3MapFiles.AutosavePath(process.UserData.Maps));
            CheatsBar.OpenAutosaveRequested += () =>
            {
                if (controls != null && System.IO.File.Exists(C3MapFiles.AutosavePath(process.UserData.Maps)))
                    LeaveEditor(controls, () => ReopenEditor(C3MapFiles.AutosavePath(process.UserData.Maps), null));
            };
            CheatsBar.ResearchRequested += OpenResearch;
            CheatsBar.ViewRequested += SetStartView;
            CheatsBar.SaveRequested += SaveMap;
            CheatsBar.SaveAsRequested += () => _ = SaveEditorAsAsync();
            CheatsBar.UndoRequested += () => client.Editing.Undo();
            CheatsBar.RedoRequested += () => client.Editing.Redo();
            CheatsBar.EditRequested += key => MatchHud()?.EditEditorSelection(key);
            CheatsBar.ExitRequested += () =>
            {
                if (controls != null) LeaveEditor(controls, ReturnToMainMenu);
            };
            // A side's start: the camera goes to it, or, without one, the tool places it.
            CheatsBar.StartRequested += side =>
            {
                bool placed = client.Editing.Starts.ContainsKey(side);
                client.Editing.PlacingStart = placed || client.Editing.PlacingStart == side ? null : side;
                if (placed) MatchHud()?.ShowEditorStart(side);
            };
            CheatsBar.CancelTool = () => client.Editing.PlacingStart != null && (client.Editing.PlacingStart = null) == null;
            CheatsBar.Start.schedule.Execute(() =>
            {
                if (CheatsBar == null) return;
                CheatsBar.Start.Checked = client.Editing.PlacingStart != null;
                if (session.MapEditor.IsOpen)
                {
                    ShowEditorStatus(client);
                    ShowEditorReplay();
                }
            }).Every(100);
            CheatsBar.DebugRequested += () => OpenDebugWindow(C3DebugOverlay.For(process));
            CheatsBar.BotDebugRequested += () => OpenDebugWindow(C3DebugOverlay.ForBots(process));
            CheatsBar.PlayersRequested += () =>
            {
                if (CheatsPlayers == null) return;
                bool shown = CheatsPlayers.style.display != DisplayStyle.None;
                C3Layers.SetWindowVisible(CheatsPlayers, !shown);
                CheatsBar.Players.Checked = !shown;
            };
            CheatsBar.Closed += CloseCheats;
            CheatsBar.RegisterCallback<GeometryChangedEvent>(evt =>
            {
                hud.ReserveTop(evt.newRect.yMax);
                if (CheatsPlayers != null) CheatsPlayers.TopInset = evt.newRect.yMax;
                foreach (C3CheatsPanel? window in new[] { CheatsPanel, CheatsScenery, CheatsTemplates, CheatsTerrain, CheatsInspector })
                    if (window != null) window.TopInset = evt.newRect.yMax;
            });
            WorldParticipant[] sides = CheatSides(client);
            CheatsPlayers = new C3UI.Controls.Hud.C3HudSpectatorPlayers();
            // The editor's sides by their own names: their launch bots do not play (Player settings).
            bool editing = session.MapEditor.IsOpen;
            CheatsPlayers.SetPlayers(sides.Select(side => (
                editing ? side.DisplayName : session.Text.PlayerName(client.Roster, side.SlotId, side.DisplayName,
                    process.Settings.Current),
                editing ? null : session.Text.BotLabel(client.Roster, side.SlotId),
                session.Text.Country(side.CountrySid), C3Objects.C3PlayerColors.FlagOf(process, side.Color),
                editing ? null : session.Text.PlayerTooltip(client.Roster, side.SlotId, side.DisplayName,
                    process.Settings.Current))).ToArray());
            CheatsPlayers.Choose(Array.FindIndex(sides, side => side.SlotId == client.PrimarySlot) + 1);
            CheatsPlayers.PlayerDoubleClicked += row =>
            {
                if (row >= 1) MatchHud()?.ShowEditorStart(sides[row - 1].SlotId);
            };
            // Players' eye, or the bar's Players menu: the side to control.
            void Control(PlayerSlotId side)
            {
                if (side == client.PrimarySlot) return;
                client.Editing.CancelPlacement();
                CheatsPanel?.SetContentEnabled(false);
                CheatsPlayers.SetEnabled(false);
                if (!client.Editing.ControlSide(side))
                {
                    CheatsPanel?.SetContentEnabled(client.PrimarySlot.IsValid);
                    CheatsPlayers.SetEnabled(true);
                }
            }
            // Everyone's row: no side, watching all as a spectator does.
            CheatsPlayers.EyesChosen += row =>
            {
                if (row < 1)
                {
                    Control(default);
                    return;
                }
                if (CheatsPlayers.Chosen == row && session.MapEditor.InEdit)
                    MatchHud()?.ChangeEditorSelectionOwner(sides[row - 1].SlotId);
                Control(sides[row - 1].SlotId);
            };
            CheatsBar.SideRequested += Control;
            ShowBarSides(client);
            CheatsPlayers.Closed += () =>
            {
                C3Layers.SetWindowVisible(CheatsPlayers, false);
                CheatsBar.Players.Checked = false;
            };
            CheatsBar.Players.Checked = true;
            // Its fold kept as the other tool windows keep theirs.
            CheatsPlayers.Collapsed = process.Settings.Current.EditorWindowFolded(PlayersWindow);
            CheatsPlayers.CollapseToggled += collapsed => SaveEditorWindowFolded(PlayersWindow, collapsed);
            hud.ShowWindow(CheatsPlayers);
            client.Editing.SideControlReplied += OnSideControlled;
            client.Editing.PlacementChanged += OnCheatPlacementChanged;
            client.Editing.Changed += OnWorldEdited;
            client.Editing.StateChanged += OnCheatState;
            // The object tools replace the game's selection and orders: the
            // editor's alone, never another cheats match's.
            client.Editing.Tools = session.MapEditor.InEdit;
            CheatsBar.ShowPlaying(session.MapEditor.IsOpen && !session.MapEditor.InEdit, session.MapEditor.Paused,
                session.MapEditor.Watching);
            CheatsBar.PlayRequested += PlayEditor;
            CheatsBar.PauseRequested += PauseEditor;
            CheatsBar.StopRequested += StopEditor;
            CheatsBar.PinRequested += PinHistory;
            CheatsBar.WatchReplayRequested += WatchEditorReplay;
            CheatsBar.ReplayCamerasRequested += ToggleCameras;
            CheatsBar.RecordVideoRequested += () => _ = WatchEditorReplayThen(ToggleRecorder);
            ShowEditorReplay();
            CheatsBar.Pin.tooltip = string.Format(CultureInfo.CurrentCulture, session.Text.Key("ui.editor.history_pin",
                "Pin: the open snapshot stays past the last {0} pauses."), C3EditorHistory.KeptPauses);
            CheatsBar.History.tooltip = session.Text.Key("ui.editor.history_tooltip",
                "The map's history: each Pause keeps the world as Play left it, after the edit it started from, with its " +
                "terrain, starts and rules. The sky, start views and the map's name are shared by every snapshot.");
            CheatsBar.HistoryPicked += PickHistory;
            CheatsBar.ClearHistoryRequested += ClearPlayHistory;
            ShowHistory();
            CheatsBar.Mirror.SetValueWithoutNotify(client.Editing.Mirror.ToString());
            CheatsBar.MirrorChanged += mode => client.Editing.Mirror = mode;
            CheatsBar.SelectionShape.SetValueWithoutNotify(client.Editing.SelectionShape.ToString());
            CheatsBar.SelectionShape.RegisterValueChangedCallback(evt =>
                client.Editing.SelectionShape = Enum.Parse<C3SelectionShape>(evt.newValue));
            CheatsBar.SelectionSpace.SetValueWithoutNotify(client.Editing.SelectionSpace.ToString());
            CheatsBar.SelectionSpace.RegisterValueChangedCallback(evt =>
                client.Editing.SelectionSpace = Enum.Parse<C3SelectionSpace>(evt.newValue));
            CheatsBar.Pivot.SetValueWithoutNotify(client.Editing.Pivot.ToString());
            CheatsBar.Pivot.RegisterValueChangedCallback(evt => client.Editing.Pivot = Enum.Parse<C3PivotMode>(evt.newValue));
            CheatsBar.MirrorSelectionRequested += (axis, copy) => MatchHud()?.MirrorEditorSelection(axis, copy);
            CheatsBar.SceneryRequested += () =>
            {
                if (CheatsScenery != null) CloseScenery();
                else OpenScenery();
            };
            CheatsBar.TemplatesRequested += () =>
            {
                if (CheatsTemplates != null) CloseTemplates();
                else OpenTemplates();
            };
            CheatsBar.TerrainRequested += () =>
            {
                if (CheatsTerrain != null) CloseTerrain();
                else OpenTerrain();
            };
            CheatsBar.InspectorRequested += () =>
            {
                if (CheatsInspector != null) CloseInspector();
                else OpenInspector();
            };
            hud.ShowWindow(CheatsBar);
            OpenPalette();
        }

        private void OpenPalette()
        {
            if (MatchClient() is not { } client || MatchHud() is not { } hud || CheatsBar == null) return;
            var catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
            var mines = catalogs.Construction.Definitions.Where(definition => definition.Mine != null)
                .ToDictionary(definition => definition.Id, definition => definition.Mine!.ResourceKind switch
                {
                    C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
                    C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
                    C3ResourceDepositKind.Coal => C3ResourceKind.Coal,
                    _ => throw new ArgumentOutOfRangeException(nameof(definition))
                });
            C3Objects.C3ObjectCatalog objectCatalog = (C3Objects.C3ObjectCatalog)catalogs.Objects;
            C3Runtime.C3AddonSet addons = objectCatalog.Assets.Addons;
            var icons = C3UI.Assets.C3UiAssetCatalog.Load(process, gameRoot, addons);
            var balloon = C3ObjectPalette.Balloon(catalogs);
            string balloonIcon = catalogs.Research.Definitions.FirstOrDefault(definition => definition.Effect is C3ResearchEffect.Balloon)
                is { } research ? icons.ResolveResearchIcon(research.Id.ResearchSid.ToString()) : icons.ResolveObjectIcon(balloon.ObjectSid.ToString(), false);
            CheatsPanel = new C3CheatsPanel(process, session.Text, CheatSides(client), catalogs.Nations.All.SelectMany(country => country.EditorPalette),
                icons,
                C3Objects.C3UnitControlLocalization.Load(gameRoot, process.Settings.Current.Locale, addons),
                mines, client.PrimarySlot, balloon.IsValid ? (balloon, balloonIcon) : null);
            CheatsPanel.Palette.Chosen += client.Editing.BeginPlacement;
            CheatsPanel.SelectionCancelled += client.Editing.CancelPlacement;
            CheatsPanel.Closed += ClosePalette;
            CheatsPanel.Palette.SetSelected(client.Editing.PlacementDefinition);
            CheatsBar.Palette.Checked = true;
            RememberFold(CheatsPanel);
            hud.ShowWindow(CheatsPanel);
            ShowEditorToolsAvailable();
        }

        // A tool window folded as it was last left, every launch.
        private void RememberFold(C3CheatsPanel window)
        {
            window.Folded = process.Settings.Current.EditorWindowFolded(window.WindowName);
            window.FoldToggled += folded => SaveEditorWindowFolded(window.WindowName, folded);
        }

        private void SaveEditorWindowFolded(string window, bool folded)
        {
            C3SettingsValues values = process.Settings.Current;
            values.SetEditorWindowFolded(window, folded);
            process.Settings.Save(values);
        }

        private const string PlayersWindow = "cheats-players";

        private void ClosePalette()
        {
            if (CheatsPanel == null) return;
            MatchHud()?.HideWindow(CheatsPanel);
            CheatsPanel.RemoveFromHierarchy();
            CheatsPanel = null;
            if (CheatsBar != null) CheatsBar.Palette.Checked = false;
        }

        private void FocusEditorWindow(VisualElement? window)
        {
            if (focusedToolWindow == window || MatchClient() is not { } client) return;
            ArmEditorTool(client, window as C3CheatsPanel);
        }

        // The focused window's tool takes the map; none while the window is
        // unavailable (the editor's Play).
        private void ArmEditorTool(C3ClientSession client, C3CheatsPanel? window)
        {
            // Cancelled first: the placement change would clear the window's own pick.
            focusedToolWindow = null;
            client.Editing.CancelPlacement();
            client.Editing.Sculpting = null;
            client.Editing.Scattering = null;
            focusedToolWindow = window;
            if (window is null or { Unavailable: true }) return;
            if (focusedToolWindow is { Content: C3SceneryPaletteView }) client.Editing.Scattering = Scattering;
            switch (focusedToolWindow?.Content)
            {
                case C3ObjectPaletteView { Selected: { } definition }:
                    client.Editing.BeginPlacement(definition);
                    break;
                case C3SceneryPaletteView { SelectedVariants: { } variants }:
                    client.Editing.BeginScenery(variants);
                    break;
                case C3PatternPaletteView { Selection: { Count: > 0 } } patterns:
                    client.Editing.BeginPatterns(patterns.Selection);
                    break;
                case C3TerrainPage:
                    client.Editing.Sculpting = terrainMode;
                    break;
            }
        }

        // The windows that shape or paint the ground, in Play: shown,
        // darkened, and their tools off until Edit comes back. The Palette
        // and Scenery place and take objects, which the running match takes
        // as it takes a cheat's; they, the Inspector, the Players window and
        // the dialogs stay live.
        private void ShowEditorToolsAvailable()
        {
            bool playing = session.MapEditor.IsOpen && !session.MapEditor.InEdit;
            foreach (C3CheatsPanel? window in new[] { CheatsTemplates, CheatsTerrain })
                if (window != null) window.Unavailable = playing;
            if (playing == editorToolsUnavailable) return;
            editorToolsUnavailable = playing;
            if (MatchClient() is { } client && !client.Editing.PlacingBalloon) ArmEditorTool(client, focusedToolWindow);
        }

        private bool editorToolsUnavailable;

        private void ToggleCheatsDialog(C3Button button)
        {
            if (cheatsDialogs.ContainsKey(button))
            {
                CloseCheatsDialog(button);
                return;
            }
            if (CheatsBar is not { } bar || MatchClient() is not { } client || MatchHud() is not { } hud) return;
            C3CheatsDialog dialog;
            if (button == bar.Resources || button == bar.Stocks)
            {
                var catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
                string balloonResearch = catalogs.Research.Definitions
                    .FirstOrDefault(definition => definition.Effect is C3ResearchEffect.Balloon)?.Id.ResearchSid.ToString() ?? string.Empty;
                string balloonIcon = C3UI.Assets.C3UiAssetCatalog.Load(process, gameRoot,
                    ((C3Objects.C3ObjectCatalog)catalogs.Objects).Assets.Addons).ResolveResearchIcon(balloonResearch);
                bool editing = session.MapEditor.IsOpen;
                // The editor's Players settings and its Resources; the cheats' one window.
                bool players = editing && button == bar.Resources;
                C3MapState? map = players ? session.MapEditor.State : null;
                var page = new C3CheatsResourcesPage(process, CheatSides(client), button == bar.Stocks ? null : balloonIcon,
                    players ? process.OfferedBots : null, side => session.MapEditor.Bots.GetValueOrDefault(side, C3BotTypes.Idle.Id),
                    map == null ? null : side => map.StartingSets.GetValueOrDefault(side));
                page.BotChosen += (side, bot) => session.MapEditor.Bots[side] = bot;
                page.StartingSetChosen += (side, mode) =>
                {
                    session.MapEditor.SetStartingSet(side, mode);
                    // Watch refuses the pick: the select shows the map's own.
                    if (session.MapEditor.State is { } state)
                        page.ShowStartingSet(side, state.StartingSets.GetValueOrDefault(side));
                };
                page.ResearchRequested += OpenResearch;
                page.Changed += change => client.Editing.Change(change);
                // A name column of about nine letters beside the six stock
                // boxes, or the bot, balloon and research columns; the table
                // brings its own skin.
                dialog = button == bar.Stocks
                    ? new C3CheatsDialog("editor-resources-dialog", "ui.editor.resources", "Resources", page, 760, framed: false)
                    : new C3CheatsDialog("cheats-resources-dialog", "ui.cheats.resources", "Player settings", page,
                        players ? 700 : 800, framed: false);
                // Stocks run on while it is open; the server answers every query.
                dialog.schedule.Execute(() => client.Editing.Query()).Every(1000);
            }
            else if (button == bar.Research)
            {
                var catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
                C3Runtime.C3AddonSet addons = ((C3Objects.C3ObjectCatalog)catalogs.Objects).Assets.Addons;
                var page = new C3UI.Screens.Menu.C3ResearchPage(process, session.Text, CheatSides(client),catalogs,
                    C3UI.Assets.C3UiAssetCatalog.Load(process, gameRoot, addons),
                    C3Objects.C3UnitControlLocalization.Load(gameRoot,
                        process.Settings.Current.Locale, addons),
                    client.Editing.Researched, () => ResearchSelection(client), researchSide);
                page.Toggled += (shown, research, completed) => client.Editing.EditResearch(shown, research, completed);
                page.HostLevelSet += (ids, level) => client.Editing.SetState(ids, C3ObjectStateField.HostLevel, level, joins: false);
                page.GateRequested += ids => client.Editing.MakeGate(ids);
                // The editor's selection and its buildings' levels, as they change.
                string? seen = null;
                page.schedule.Execute(() =>
                {
                    string now = string.Join(",", ResearchSelection(client).Select(item => item.Id + ":" + item.Level));
                    if (now == seen) return;
                    seen = now;
                    page.SelectionChanged();
                }).Every(250);
                // Its own edits, undo and redo alike.
                Action<C3ObjectEditReply> edited = _ => page.Show(page.Shown);
                client.Editing.ObjectsEdited += edited;
                page.RegisterCallback<DetachFromPanelEvent>(_ => client.Editing.ObjectsEdited -= edited);
                dialog = new C3CheatsDialog("editor-research-dialog", "ui.editor.research", "Research", page, 0, framed: false);
                dialog.AddToHeader(page.Heading);
            }
            else if (button == bar.Environment)
            {
                var environment = client.World.GetExistingSystemManaged<C3EnvironmentEntitiesGraphicsSystem>();
                C3WorldSky? currentSky = session.MapEditor.State?.Sky ?? client.Editing.Sky?.Sky;
                var page = new C3EnvironmentPage(() => environment?.CurrentTimeHours ?? 0f,
                    currentSky is { } sky ? new C3WorldEdit
                    {
                        Hours = sky.Hour ?? environment?.CurrentTimeHours ?? 0f, HourSet = sky.Hour.HasValue,
                        Wind = sky.Wind, Cycle = sky.Cycle,
                        ClockSpeed = sky.ClockSpeed, Weather = sky.Weather,
                        Precipitation = sky.Precipitation
                    }
                    : environment == null ? default : new C3WorldEdit
                    {
                        Hours = environment.Hour ?? environment.CurrentTimeHours, HourSet = environment.Hour.HasValue,
                        Wind = environment.Wind, Cycle = environment.CycleEnabled,
                        ClockSpeed = environment.ClockSpeed, Weather = environment.Weather,
                        Precipitation = environment.Precipitation
                    }, session.MapEditor.Properties());
                page.Changed += change => client.Editing.Change(change);
                page.PropertiesChanged += (description, author) =>
                {
                    session.MapEditor.SetProperties(description, author);
                    // Watch refuses the edit: the fields show the map's own,
                    // so a later edit cannot carry the refused one along.
                    if (session.MapEditor.Properties() is { } held) page.ShowProperties(held.Description, held.Author);
                };
                dialog = new C3CheatsDialog("cheats-environment-dialog", "ui.cheats.environment", "Environment", page, 420);
            }
            else if (button == bar.NewMap)
            {
                dialog = NewMapDialog();
            }
            else
            {
                var page = new C3CheatsRulesPage(session.Text, MatchPresets(client));
                page.Changed += change => client.Editing.Change(change);
                dialog = new C3CheatsDialog("cheats-rules-dialog", "ui.cheats.rules", "Rules", page, 420, framed: false, height: 480);
            }
            dialog.Closed += () => CloseCheatsDialog(button);
            cheatsDialogs.Add(button, dialog);
            button.Checked = true;
            client.Editing.Query();
            dialog.Folded = process.Settings.Current.EditorWindowFolded(dialog.name);
            dialog.FoldToggled += folded => SaveEditorWindowFolded(dialog.name, folded);
            // A HUD window like the palette: the world and the HUD stay live.
            hud.ShowWindow(dialog);
        }

        private C3CheatsDialog NewMapDialog()
        {
            var page = new C3EditorNewMapPage(session.Text, process);
            // The generator gives the same map for the same keys, so Generate opens the one previewed.
            page.GenerateRequested += map => LeaveEditor(page, () => ReopenEditor(null, map.Parameters(map.PlayerCount)));
            CancellationTokenSource? previewing = null;
            async Task PreviewAsync()
            {
                previewing?.Cancel();
                page.ShowPreview(null, null);
                if (!page.PresetsAvailable) return;
                using var current = new CancellationTokenSource();
                previewing = current;
                C3LobbyMap map = page.Map;
                try
                {
                    C3GameInstallation install = process.Install.WithoutAddonPins();
                    C3SettingsValues values = process.Settings.Current;
                    C3AddonSet addons = C3MatchAddons.Set(install, C3WorldCatalogLoader.LocalRules(install.Addons, values));
                    GeneratedMap generated = await C3EditorMap.GenerateAsync(install, values, gameRoot,
                        map.Parameters(map.PlayerCount), current.Token);
                    current.Token.ThrowIfCancellationRequested();
                    Texture2D texture = await C3GeneratedMapPreview.CreateAsync(process, gameRoot, generated, current.Token,
                        addons, session.Match.Current?.Presentation);
                    if (!current.IsCancellationRequested) page.ShowPreview(texture, generated);
                    else Destroy(texture);
                }
                catch (OperationCanceledException) when (current.IsCancellationRequested) { }
                catch (C3PresetLoadException failure)
                {
                    if (!current.IsCancellationRequested) page.ShowPresetFailure(failure);
                }
                catch (Exception exception) { Debug.LogException(exception); }
                finally
                {
                    if (previewing == current) previewing = null;
                }
            }
            page.MapChanged += () => _ = PreviewAsync();
            page.RegisterCallback<DetachFromPanelEvent>(_ => previewing?.Cancel());
            _ = PreviewAsync();
            return new C3CheatsDialog("editor-new-map-dialog", "ui.editor.new_map", "New map", page, 640);
        }

        private bool PhotoModeAllowed() => PhotoModeAllowed(MatchClient());

        // Photo mode is one of the helpers: any match
        // or replay opens it unless the Helpers rule binds this player.
        internal static bool PhotoModeAllowed(C3ClientSession? client) => !BindsHelpers(client);

        // Replays, spectators, the editor and cheats matches keep the free
        // camera photo mode leaves: none of them hides anything it would show.
        private bool FreeCameraKept() => session.Match.Current is ReplayMatch ||
            MatchClient() is { } client && (C3FreeCamera.Allowed(client) || client.Players.IsSpectator);

        internal C3PhotoMode? PhotoMode => photoMode;

        internal void TogglePhotoMode()
        {
            if (photoMode != null)
            {
                ClosePhotoMode();
                return;
            }
            // A video records its own camera, as photo mode would take it.
            if (recorder?.Recording is { IsCompleted: false }) return;
            if (lifetime == null || !PhotoModeAllowed() || MatchHud() is not { } hud || Camera.main is not { } camera ||
                !camera.TryGetComponent(out C3TerrainCameraController controller)) return;
            C3ClientSession? client = (session.Match.Current as ReplayMatch)?.Client ?? MatchClient();
            photoMode = new C3PhotoMode(hud, camera, controller, lifetime.Token, MatchPaused, SetPaused, PauseAvailable,
                client?.World, process.UserData.Screenshots, FreeCameraKept);
            HidePlacedCameras();
            photoMode.Closed += ClosePhotoMode;
            if (CheatsBar != null) CheatsBar.Photo.Checked = true;
        }

        internal C3RecorderMode? Recorder => recorder;

        // The video recorder's window over a replay, from the spectator menu (C3RecorderMode).
        internal void ToggleRecorder()
        {
            if (recorder != null)
            {
                CloseRecorder();
                return;
            }
            if (lifetime == null || spectatorControls is not { Replay: { IsLiveSpectator: false } replay } controls ||
                MatchHud() is not { } hud) return;
            ClosePhotoMode();
            recorder = new C3RecorderMode(hud, replay, controls, process.Graphics, process.ScreenFrame, process.UiScale,
                process.UserData.Videos, lifetime.Token, (path, width, height, fps) => (VideoSinks ?? VideoSink)(path, width, height, fps),
                () => VideoSinks != null ? Task.CompletedTask : FindEncoderAsync());
            recorder.Closed += CloseRecorder;
        }

        private void CloseRecorder()
        {
            recorder?.Dispose();
            recorder = null;
        }

        internal C3CamerasMode? Cameras => cameras;

        private C3PlacedCameraMarkers? cameraMarkers;

        private void HidePlacedCameras()
        {
            cameras?.Update(null);
            cameraMarkers?.Hide();
        }

        private void UpdatePlacedCameras(UnitControlView? hud)
        {
            if (cameraMarkers != null && cameraMarkers.Hud != hud)
            {
                cameraMarkers.Dispose();
                cameraMarkers = null;
            }
            bool editorAuthoring = session.MapEditor.InEdit || session.MapEditor.Watching;
            bool hidden = hud == null || photoMode != null || recorder?.Recording is { IsCompleted: false } ||
                session.MapEditor.IsOpen && !editorAuthoring;
            C3RecorderDocument? document = editorAuthoring ? session.MapEditor.Recorder : spectatorControls?.RecorderDocument;
            if (hidden || document == null || (!editorAuthoring && recorder == null && cameras == null) ||
                (document.Cameras.All.Count == 0 && cameras == null) || Camera.main is not { } view)
            {
                HidePlacedCameras();
                return;
            }
            cameraMarkers ??= new C3PlacedCameraMarkers(hud!);
            cameras?.Update(cameraMarkers);
            cameraMarkers.Show(view, document.Cameras.All, cameras?.Chosen);
        }

        // The replay's placed cameras in their own window, from the spectator menu (C3CamerasMode).
        internal void ToggleCameras()
        {
            if (cameras != null)
            {
                CloseCameras();
                return;
            }
            C3RecorderDocument? authoring = session.MapEditor.InEdit || session.MapEditor.Watching
                ? session.MapEditor.Recorder
                : spectatorControls is { Replay: not null } controls ? controls.RecorderDocument : null;
            if (authoring == null || MatchHud() is not { } hud) return;
            cameras = new C3CamerasMode(hud, process.Hotkeys, authoring, () => spectatorControls?.FreeCamera());
            cameras.Closed += CloseCameras;
        }

        private void CloseCameras()
        {
            cameras?.Dispose();
            cameras = null;
        }

        // This machine's GPU encoder, found once on a worker: each candidate
        // encodes a test picture, which takes a while.
        private Task FindEncoderAsync()
        {
            if (encoderSearch != null) return encoderSearch;
            string ffmpeg = C3VideoEncoders.Ffmpeg();
            IReadOnlyList<C3VideoEncoders.Encoder> candidates = C3VideoEncoders.Candidates(Application.platform);
            encoderSearch = Task.Run(() =>
            {
                pickedEncoder = C3VideoEncoders.Pick(candidates, candidate => C3VideoEncoders.Works(ffmpeg, candidate), out string failure);
                encoderFailure = failure;
            });
            return encoderSearch;
        }

        private Task? encoderSearch;

        // The video file, encoded by this machine's GPU, the encoder found by FindEncoderAsync.
        private IC3VideoSink VideoSink(string path, int width, int height, int fps)
        {
            string ffmpeg = C3VideoEncoders.Ffmpeg();
            if (pickedEncoder is not { } encoder)
                throw new C3VideoEncoders.Unavailable(encoderFailure, string.Join(", ",
                    C3VideoEncoders.Candidates(Application.platform).Select(candidate => candidate.Name)));
            return new C3VideoRecorder(path, width, height, fps, ffmpeg, encoder.Options, encoder.InputOptions);
        }

        // What recordings hand their frames to in place of a video file: a test's.
        internal Func<string, int, int, int, IC3VideoSink>? VideoSinks { get; set; }

        private C3VideoEncoders.Encoder? pickedEncoder;
        private string encoderFailure = string.Empty;

        private void ClosePhotoMode()
        {
            photoMode?.Dispose();
            photoMode = null;
            if (CheatsBar != null) CheatsBar.Photo.Checked = false;
        }

        private void CloseCheatsDialog(C3Button button)
        {
            if (!cheatsDialogs.Remove(button, out C3CheatsDialog dialog)) return;
            MatchHud()?.HideWindow(dialog);
            dialog.RemoveFromHierarchy();
            button.Checked = false;
        }

        // The scenery palette's groups: trees, stones, deposits, the rest as
        // decor, an object each with the variants of the season the map shows.
        internal static IReadOnlyList<(string, IReadOnlyList<(string, string[])>)> SceneryGroups(C3UiText text,
            C3WorldCatalogs catalogs, C3CellSeason shown)
        {
            var objects = (C3Objects.C3ObjectCatalog)catalogs.Objects;
            var groups = new[] { new List<(string, string[])>(), new List<(string, string[])>(), new List<(string, string[])>(),
                new List<(string, string[])>() };
            foreach ((string name, string[] variants) in C3ObjectPalette.SceneryObjects(catalogs, shown == C3CellSeason.Winter, shown == C3CellSeason.Desert))
            {
                string sid = variants[0];
                int group = objects.Scenery.TryDepositKind(new ContentKey("c3.object:env/" + sid), out _) ? 2
                    : objects.TryGetEnvironmentResourceKind(sid, out var kind)
                        ? kind == C3Objects.C3EnvironmentResourceKind.Wood ? 0 : 1
                        : 3;
                groups[group].Add((name, variants));
            }
            return new (string, IReadOnlyList<(string, string[])>)[]
            {
                (text.Key("ui.cheats.trees", "Trees"), groups[0]), (text.Key("ui.cheats.stones", "Stones"), groups[1]),
                (text.Key("ui.cheats.deposits", "Deposits"), groups[2]), (text.Key("ui.cheats.decor", "Decor"), groups[3]),
                // A bridge is drawn from end to end; its first span pictures it.
                (text.Key("ui.cheats.bridges", "Bridges"),
                    new[] { (catalogs.Rules.Bridge.Name, new[] { catalogs.Rules.Bridge.Spans[0] }) })
            };
        }

        private void ShowBarSides(C3ClientSession client) => CheatsBar?.ShowSides(CheatSides(client).Select(side =>
            (side.SlotId, session.Text.PlayerName(client.Roster, side.SlotId, side.DisplayName, process.Settings.Current),
                C3Objects.C3PlayerColors.FlagOf(process, side.Color))).ToList(), client.PrimarySlot);

        internal static WorldParticipant[] CheatSides(C3ClientSession client) => client.Bootstrap!.Blueprint.Participants
            .Where(participant => client.Roster.Countries.Any(country => country.Slot == participant.SlotId)).ToArray();

        private void OnWorldEdited(C3WorldSky sky, ulong tick) =>
            CheatsPage<C3EnvironmentPage>()?.ShowEnvironment(new C3WorldEdit
            {
                Hours = sky.Hour, HourSet = sky.Hour.HasValue, Wind = sky.Wind, Cycle = sky.Cycle, ClockSpeed = sky.ClockSpeed,
                Weather = sky.Weather, Precipitation = sky.Precipitation
            });

        private void OnCheatState()
        {
            if (MatchClient()?.Editing is not { Fog: { } fog } editing) return;
            // The editor's Watch plays its replay on this client, which edits
            // nothing meanwhile: its menu bar stays, the way back to Edit,
            // and its pages keep the map's state, not the replay's.
            if (!editing.Available)
            {
                if (!session.MapEditor.IsOpen) CloseCheats();
                return;
            }
            CheatsPage<C3CheatsResourcesPage>()?.ShowState(fog, editing.Stocks);
            CheatsPage<C3CheatsRulesPage>()?.ShowRules(fog.Rules);
        }

        private void OnCheatPlacementChanged()
        {
            if (MatchClient() is not { } client) return;
            if (focusedToolWindow == CheatsPanel)
                CheatsPanel?.Palette.SetSelected(client.Editing.PlacementDefinition);
            if (focusedToolWindow == CheatsScenery)
                (CheatsScenery?.Content as C3SceneryPaletteView)?.SetSelected(client.Editing.PlacementScenery);
            if (focusedToolWindow == CheatsTemplates)
                (CheatsTemplates?.Content as C3PatternPaletteView)?.SetSelected(client.Editing.PlacementPattern);
        }

        // The fog as the player chose it, or as the map draws it now.
        private static bool FogDrawn(C3ClientSession client) =>
            client.Players.FogShown ?? client.World.GetExistingSystemManaged<C3ClientFogSystem>()?.Active == true;

        private void OnSideControlled(bool accepted)
        {
            if (MatchClient() is not { } client) return;
            if (accepted) ShowBarSides(client);
            if (accepted && client.PrimarySlot.IsValid && session.MapEditor.InEdit)
                MatchHud()?.ChangeEditorSelectionOwner(client.PrimarySlot);
            if (CheatsPlayers is { } players)
            {
                if (accepted)
                    players.Choose(Array.FindIndex(CheatSides(client), side => side.SlotId == client.PrimarySlot) + 1);
                players.SetEnabled(true);
            }
            if (CheatsPanel is { } panel)
            {
                if (accepted) panel.Choose(client.PrimarySlot);
                panel.SetContentEnabled(client.PrimarySlot.IsValid);
            }
        }

        private void CloseCheats()
        {
            if (CheatsBar == null) return;
            session.Ui.Layers.WindowFocusChanged -= FocusEditorWindow;
            FocusEditorWindow(null);
            if (MatchClient() is { } client)
            {
                client.Editing.SideControlReplied -= OnSideControlled;
                client.Editing.PlacementChanged -= OnCheatPlacementChanged;
                client.Editing.Tools = false;
                client.Editing.Changed -= OnWorldEdited;
                client.Editing.StateChanged -= OnCheatState;
            }
            foreach (C3Button button in cheatsDialogs.Keys.ToList()) CloseCheatsDialog(button);
            ClosePalette();
            CloseScenery();
            CloseTemplates();
            CloseTerrain();
            CloseInspector();
            thumbnails?.Dispose();
            thumbnails = null;
            if (CheatsPlayers != null)
            {
                MatchHud()?.HideWindow(CheatsPlayers);
                CheatsPlayers.RemoveFromHierarchy();
                CheatsPlayers = null;
            }
            MatchHud()?.ReserveTop(0f);
            MatchHud()?.HideWindow(CheatsBar);
            CheatsBar.RemoveFromHierarchy();
            CheatsBar = null;
            editorToolsUnavailable = false;
            menuOpenedFrame = Time.frameCount;
        }

        private static int HeldResource(C3ClientSession client, C3ResourceKind kind)
        {
            using EntityQuery resources = client.World.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3LocalPlayerResourceState>());
            if (resources.CalculateEntityCount() != 1) return 0;
            C3LocalPlayerResourceState held = resources.GetSingleton<C3LocalPlayerResourceState>();
            return kind switch
            {
                C3ResourceKind.Food => held.Food,
                C3ResourceKind.Wood => held.Wood,
                C3ResourceKind.Stone => held.Stone,
                C3ResourceKind.Gold => held.Gold,
                C3ResourceKind.Iron => held.Iron,
                C3ResourceKind.Coal => held.Coal,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }
    }
}
