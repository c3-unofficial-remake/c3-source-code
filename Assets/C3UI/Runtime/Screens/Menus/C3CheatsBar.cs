// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using Chord = C3UI.Controls.C3AppMenuChord;
using Side = C3UI.Controls.C3AppMenuSide;

namespace C3UI.Screens.Menu
{
    // Which of the map's start views the View menu sets: the spectators',
    // the controlled side's, or none for that side.
    public enum C3StartView { Spectators, Side, SideAtMarker }

    // The menu bar fixed at the top: the editor's File, Edit, Tools, Map,
    // Players and View, or a cheats match's Tools, Players, Map and View,
    // which its close button or the cheats hotkey hides. Its menus are the
    // same buttons and settings as rows; the editor's have fixed shortcuts.
    public sealed class C3CheatsBar : C3AppMenu
    {
        private static readonly IReadOnlyDictionary<string, (string? Key, string Text)> MirrorModes =
            new Dictionary<string, (string? Key, string Text)>
        {
            [nameof(C3MirrorMode.Off)] = ("ui.cheats.mirror_off", "Mirror: off"),
            [nameof(C3MirrorMode.X)] = ("ui.cheats.mirror_x", "Mirror: X"),
            [nameof(C3MirrorMode.Z)] = ("ui.cheats.mirror_z", "Mirror: Z"),
            [nameof(C3MirrorMode.Both)] = ("ui.cheats.mirror_both", "Mirror: X + Z"),
            [nameof(C3MirrorMode.Point)] = ("ui.cheats.mirror_point", "Mirror: 180°")
        };

        private readonly C3HotkeyInput hotkeys;

        internal C3CheatsBar(bool editor, C3HotkeyInput hotkeys) : base(hotkeys.MacOS)
        {
            this.hotkeys = hotkeys;
            name = "cheats-bar";
            // With every menu closed, Escape ends an armed tool, as the palette's
            // selection, then closes the cheats bar; the editor's menu bar stays.
            Escape = () =>
            {
                if (CancelTool?.Invoke() == true) return true;
                if (editor) return false;
                Closed?.Invoke();
                return true;
            };
            styleSheets.Add(UnityEngine.Resources.Load<StyleSheet>("C3Cheats"));
            Palette = Button("cheats-open-palette", "ui.cheats.palette", "Palette", () => PaletteRequested?.Invoke());
            Scenery = Button("cheats-open-scenery", "ui.cheats.scenery", "Scenery", () => SceneryRequested?.Invoke());
            Templates = Button("cheats-open-templates", "ui.cheats.templates", "Landscape templates", () => TemplatesRequested?.Invoke());
            Terrain = Button("cheats-open-terrain", "ui.cheats.terrain", "Terrain", () => TerrainRequested?.Invoke());
            Inspector = Button("cheats-open-inspector", "ui.cheats.inspector", "Inspector", () => InspectorRequested?.Invoke());
            Players = Button("cheats-open-players", "internet.players", "Players", () => PlayersRequested?.Invoke());
            Debug = Button("editor-debug", "ui.debug.title", "Debug (F3)", () => DebugRequested?.Invoke());
            BotDebug = Button("editor-bot-debug", "ui.bot_debug.title", "Bot debugger (Shift+F3)", () => BotDebugRequested?.Invoke());
            // Its row opens the sides' list; Alt+S is the controlled side's.
            Start = new C3Button { name = "cheats-start", Size = C3ButtonSize.Plain };
            Start.SetCaptionKey("ui.editor.start_markers", "Start markers");
            // Its row opens the sides' list; Alt+9 is the controlled side's.
            Research = new C3Button { name = "editor-research", Size = C3ButtonSize.Plain };
            Research.SetCaptionKey("ui.editor.research", "Research");
            Resources = Button("cheats-open-resources", "ui.cheats.resources", "Player settings",
                () => DialogRequested?.Invoke(Resources));
            // The editor's: each side's stocks, apart from its Player settings.
            Stocks = Button("editor-resources", "ui.editor.resources", "Resources", () => DialogRequested?.Invoke(Stocks));
            Environment = Button("cheats-open-environment", "ui.cheats.environment", "Environment",
                () => DialogRequested?.Invoke(Environment));
            Rules = Button("cheats-open-rules", "ui.cheats.rules", "Rules", () => DialogRequested?.Invoke(Rules));
            Play = Button("cheats-play", "ui.cheats.play", "Play", () => PlayRequested?.Invoke());
            NewMap = Button("editor-menu-new-map", "ui.editor.new_map", "New map", () => DialogRequested?.Invoke(NewMap));
            Load = Button("editor-load", "ui.editor.open", "Open…", () => LoadRequested?.Invoke());
            Save = Button("editor-save", "ui.editor.save", "Save", () => SaveRequested?.Invoke());
            SaveAs = Button("editor-save-as", "ui.editor.save_as", "Save as…", () => SaveAsRequested?.Invoke());
            ClearHistory = Button("editor-clear-history", "ui.editor.clear_history", "Clear play history",
                () => ClearHistoryRequested?.Invoke());
            Pause = Button("editor-pause", "text.pause", "Pause", () => PauseRequested?.Invoke());
            Stop = Button("editor-stop", "ui.editor.stop", "Stop", () => StopRequested?.Invoke());
            // ★ pins the open entry of the history past the pause limit.
            Pin = Button("editor-history-pin", "ui.editor.history_pin_mark", "★", () => PinRequested?.Invoke());
            // The map history (ShowHistory): one line of edit states and Play results.
            History = new C3Select(string.Empty, new List<string>()) { name = "editor-history", TranslateChoices = false };
            History.RegisterValueChangedCallback(evt => HistoryPicked?.Invoke(evt.newValue));
            Mirror = new C3Select(string.Empty, new List<string>(MirrorModes.Keys))
                { name = "cheats-mirror", ChoiceLabels = MirrorModes };
            SelectionShape = new C3Select(string.Empty, new List<string>(SelectionShapes.Keys))
                { name = "editor-selection-shape", ChoiceLabels = SelectionShapes };
            SelectionSpace = new C3Select(string.Empty, new List<string>(SelectionSpaces.Keys))
                { name = "editor-selection-space", ChoiceLabels = SelectionSpaces };
            Pivot = new C3Select(string.Empty, new List<string>(PivotModes.Keys)) { name = "editor-pivot", ChoiceLabels = PivotModes };
            FlipCopy = new C3Checkbox("As a copy") { name = "editor-flip-copy" };
            C3UI.Localization.C3UiText.ApplyKey(FlipCopy.labelElement, "ui.editor.flip_copy", "As a copy");
            Mirror.RegisterValueChangedCallback(evt => MirrorChanged?.Invoke(Enum.Parse<C3MirrorMode>(evt.newValue)));
            Passability = new C3Checkbox("Passability") { name = "editor-passability" };
            C3UI.Localization.C3UiText.ApplyKey(Passability.labelElement, "ui.cheats.terrain_passability", "Passability");
            Landmass = new C3Checkbox("Landmass") { name = "editor-landmass" };
            C3UI.Localization.C3UiText.ApplyKey(Landmass.labelElement, "ui.cheats.terrain_landmass", "Landmass");
            // The map's start views from the camera as it stands (C3MapViews).
            SpectatorView = Button("editor-spectator-view", "ui.editor.spectator_view", "Spectators start here",
                () => ViewRequested?.Invoke(C3StartView.Spectators));
            SideView = Button("editor-side-view", "ui.editor.side_view", "This side starts here",
                () => ViewRequested?.Invoke(C3StartView.Side));
            SideMarkerView = Button("editor-side-marker-view", "ui.editor.side_marker_view", "This side starts at its marker",
                () => ViewRequested?.Invoke(C3StartView.SideAtMarker));
            Fog = new C3Checkbox("Fog") { name = "editor-fog" };
            C3UI.Localization.C3UiText.ApplyKey(Fog.labelElement, "ui.editor.fog", "Fog");
            FreeCamera = new C3Checkbox("Free camera") { name = "editor-free-camera" };
            C3UI.Localization.C3UiText.ApplyKey(FreeCamera.labelElement, "ui.cheats.free_camera", "Free camera");
            Photo = Button("editor-photo-mode", "ui.photo.title", "Photo mode", () => PhotoRequested?.Invoke());
            // The replay the editor writes by itself (C3EditorReplay): to watch,
            // and to film with its cameras and the video recorder.
            WatchReplay = Button("editor-replay-watch", "ui.editor.replay_watch", "Watch", () => WatchReplayRequested?.Invoke());
            ReplayCameras = Button("editor-replay-cameras", "ui.cameras.title", "Cameras", () => ReplayCamerasRequested?.Invoke());
            RecordVideo = Button("editor-replay-record", "ui.recorder.title", "Record", () => RecordVideoRequested?.Invoke());
            if (editor) EditorMenus();
            else CheatsMenus();
        }

        // No shortcuts: in a match the keys are the game's. At the right, the close button.
        private void CheatsMenus()
        {
            Menu("editor-menu-tools", "ui.editor.menu_tools", "Tools", new C3AppMenuItem[] { new(Palette) });
            Menu("editor-menu-players", "internet.players", "Players", new C3AppMenuItem[] { new(Players), new(Resources) });
            Menu("editor-menu-map", "ui.editor.menu_map", "Map", new C3AppMenuItem[] { new(Environment), new(Rules) });
            Menu("editor-menu-view", "ui.editor.menu_view", "View", new C3AppMenuItem[] { new(FreeCamera), new(Photo, hotkeys.Hint("camera:photo")) });
            Divider(Side.Right);
            var close = new C3CloseButton { name = "cheats-close" };
            close.clicked += () => Closed?.Invoke();
            Place(close, Side.Right);
        }

        // The editor's: past the menus, », then Mirror's mode, which opens
        // its modes; at the right, the current tool, the map, the cell
        // under the pointer, the selection and Play.
        private void EditorMenus()
        {
            var undo = Button("editor-undo", "ui.editor.undo", "Undo", () => UndoRequested?.Invoke());
            var redo = Button("editor-redo", "ui.editor.redo", "Redo", () => RedoRequested?.Invoke());
            // The keys the editor tools already read (C3EditorObjectTool): here they only flash Edit.
            C3AppMenuItem Edit(string id, string key, string fallback, Key press, string shortcut, Chord chord = Chord.Control) =>
                new(Button("editor-" + id, key, fallback, () => EditRequested?.Invoke(press)), shortcut, press, chord)
                    { Pressed = () => { } };
            var exit = Button("editor-exit", "ui.editor.exit", "Exit to menu", () => ExitRequested?.Invoke());
            var autosave = Button("editor-open-autosave", "ui.editor.open_autosave", "Open autosave",
                () => OpenAutosaveRequested?.Invoke());
            // An autosave appears and goes during a session: checked as File opens.
            Opening += () => autosave.SetEnabled(AutosaveExists?.Invoke() == true);
            Menu("editor-menu-file", "ui.editor.menu_file", "File", new C3AppMenuItem[]
            {
                new(NewMap, "Ctrl+N", Key.N, Chord.Control), new(Load, "Ctrl+O", Key.O, Chord.Control), new(autosave),
                new(Save, "Ctrl+S", Key.S, Chord.Control), new(SaveAs), new(ClearHistory), new(exit)
            });
            // Mirror selection: across X, Z or through the pivot, in place or as a copy.
            var flips = List("editor-flip-list");
            C3Button Flip(string id, string key, string fallback, C3MirrorMode axis) =>
                Button("editor-flip-" + id, key, fallback, () => MirrorSelectionRequested?.Invoke(axis, FlipCopy.value));
            foreach (C3Button row in new[] { Flip("x", "ui.editor.flip_x", "Flip X", C3MirrorMode.X),
                         Flip("z", "ui.editor.flip_z", "Flip Z", C3MirrorMode.Z),
                         Flip("point", "ui.editor.flip_point", "Turn 180°", C3MirrorMode.Point) })
                flips.Add(Row(new C3AppMenuItem(row)));
            flips.Add(new C3Rule());
            flips.Add(Row(new C3AppMenuItem(FlipCopy)));
            var flip = new C3Button { name = "editor-flip", Size = C3ButtonSize.Plain };
            flip.SetCaptionKey("ui.editor.flip", "Mirror selection");
            Menu("editor-menu-edit", "ui.editor.menu_edit", "Edit", new C3AppMenuItem[]
            {
                new(undo, "Ctrl+Z", Key.Z, Chord.Control) { Pressed = () => { } },
                new(redo, "Ctrl+Y", Key.Y, Chord.Control) { Pressed = () => { } },
                Edit("cut", "ui.editor.cut", "Cut", Key.X, "Ctrl+X"), Edit("copy", "ui.editor.copy", "Copy", Key.C, "Ctrl+C"),
                Edit("paste", "ui.editor.paste", "Paste", Key.V, "Ctrl+V"),
                Edit("duplicate", "ui.editor.duplicate", "Duplicate", Key.D, "Ctrl+D"),
                Edit("delete", "ui.editor.delete", "Delete", Key.Delete, "Del", Chord.None),
                new C3AppMenuItem(flip) { Submenu = flips }
            });
            // Selection: the drag's shape, the space it lies in and the gizmo's
            // pivot, one checked row per choice, the groups apart.
            VisualElement choosing = Menu("editor-menu-selection", "ui.editor.menu_selection", "Selection",
                Array.Empty<C3AppMenuItem>());
            RadioRows(choosing, "selection", SelectionShape, SelectionShapes, Key.B);
            choosing.Add(new C3Rule());
            RadioRows(choosing, "space", SelectionSpace, SelectionSpaces, Key.W);
            choosing.Add(new C3Rule());
            RadioRows(choosing, "pivot", Pivot, PivotModes, Key.V);
            starts = List("editor-start-markers-list");
            research = List("editor-research-list");
            Menu("editor-menu-tools", "ui.editor.menu_tools", "Tools", new C3AppMenuItem[]
            {
                new(Palette, "Alt+1", Key.Digit1, Chord.Alt), new(Scenery, "Alt+2", Key.Digit2, Chord.Alt), new(Templates),
                new(Terrain, "Alt+3", Key.Digit3, Chord.Alt), new(Inspector, "Alt+4", Key.Digit4, Chord.Alt)
            });
            Menu("editor-menu-map", "ui.editor.menu_map", "Map", new C3AppMenuItem[]
                { new(Environment, "Alt+7", Key.Digit7, Chord.Alt), new(Rules, "Alt+8", Key.Digit8, Chord.Alt) });
            // The sides' rows come first (ShowSides).
            sides = Menu("editor-menu-players", "internet.players", "Players", new C3AppMenuItem[]
            {
                new(Players, "Alt+5", Key.Digit5, Chord.Alt), new(Resources, "Alt+6", Key.Digit6, Chord.Alt),
                new(Stocks, "Alt+0", Key.Digit0, Chord.Alt),
                new(Research, "Alt+9", Key.Digit9, Chord.Alt) { Submenu = research, Pressed = () => ResearchRequested?.Invoke(controlled) },
                new(Start, "Alt+S", Key.S, Chord.Alt) { Submenu = starts, Pressed = () => StartRequested?.Invoke(controlled) }
            });
            // Scenarios: the user's and the game's
            // examples, listed afresh as the menu opens; a row plays its own.
            scenarios = Menu("editor-menu-scenarios", "ui.editor.menu_scenarios", "Scenarios", Array.Empty<C3AppMenuItem>());
            Opening += ListScenarios;
            ScenarioMenu();
            Menu("editor-menu-view", "ui.editor.menu_view", "View", new C3AppMenuItem[]
            {
                new(Passability, hotkeys.Hint("interface:viewcollision")), new(Landmass, "Alt+L", Key.L, Chord.Alt),
                new(Fog, hotkeys.Hint("interface:fog")), new(FreeCamera, "Alt+C", Key.C, Chord.Alt),
                new(Photo, hotkeys.Hint("camera:photo")),
                new(SpectatorView), new(SideView), new(SideMarkerView), new(Debug), new(BotDebug)
            });
            Menu("editor-menu-replay", "ui.editor.menu_replay", "Replay", new C3AppMenuItem[]
                { new(WatchReplay), new(ReplayCameras), new(RecordVideo) });
            Overflow("editor-menu-overflow");
            Divider();
            ModeSlot("mirror", Mirror, MirrorModes, Key.X);
            // The current tool leads the right group, ruled off from the map.
            tool = Status("editor-tool", false, Side.Right);
            statusRules[tool] = Divider(Side.Right);
            statusRules[tool].style.display = DisplayStyle.None;
            map = Status("editor-map", false, Side.Right);
            // The map's name opens its Environment, as Map > Environment does.
            map.pickingMode = PickingMode.Position;
            map.RegisterCallback<ClickEvent>(_ =>
            {
                Close();
                if (!Environment.Checked) DialogRequested?.Invoke(Environment);
            });
            cursor = Status("editor-cursor", true, Side.Right);
            selection = Status("editor-selection", true, Side.Right);
            Divider(Side.Right);
            // The history hides last, once every menu has folded into ».
            Place(History, Side.Right, hides: true);
            Command(Pin, "", Key.None, Chord.None, Side.Right);
            // ★ has no key: no shortcut beside it.
            Pin.Q<Label>(className: "c3-app-menu-shortcut")?.RemoveFromHierarchy();
            Divider(Side.Right);
            // F4 as ever; Stop as debuggers key it, Shift with the run key;
            // Pause on F2, the first function key neither the game nor the
            // editor binds (F1 reads as help, Steam takes F12).
            Command(Play, "F4", Key.F4, Chord.None, Side.Right);
            Command(Pause, "F2", Key.F2, Chord.None, Side.Right);
            Command(Stop, "Shift+F4", Key.F4, Chord.Shift, Side.Right);
        }

        // Scenario: the controls of a scenario from Scenarios
        // while it plays, its menu shown only then.
        private void ScenarioMenu()
        {
            var speeds = List("editor-scenario-speeds");
            foreach (float speed in ScenarioSpeeds)
            {
                var box = new C3Checkbox("×" + speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                    { name = "editor-scenario-speed-" + speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) };
                box.RegisterValueChangedCallback(evt =>
                {
                    if (evt.newValue) ScenarioSpeedRequested?.Invoke(speed);
                    else box.SetValueWithoutNotify(true);
                });
                speedRows.Add((speed, box));
                speeds.Add(Row(new C3AppMenuItem(box)));
            }
            var speedTitle = new C3Button { name = "editor-scenario-speed", Size = C3ButtonSize.Plain };
            speedTitle.SetCaptionKey("ui.scenario.speed", "Preview speed");
            scenario = Menu("editor-menu-scenario", "ui.scenario.title", "Scenario", new C3AppMenuItem[]
            {
                new(ScenarioPause), new(ScenarioResume), new(ScenarioRestart), new(speedTitle) { Submenu = speeds },
                new(ScenarioCopyCamera), new(ScenarioStop)
            });
            Title(scenario).style.display = DisplayStyle.None;
        }

        public static readonly IReadOnlyList<float> ScenarioSpeeds = new[] { 0.25f, 0.5f, 1f, 2f, 4f };
        private VisualElement? scenario;
        private readonly List<(float Speed, C3Checkbox Box)> speedRows = new();
        public C3Button ScenarioPause { get; } = Button("editor-scenario-pause", "text.pause", "Pause", () => { });
        public C3Button ScenarioResume { get; } = Button("editor-scenario-resume", "ui.scenario.resume", "Resume", () => { });
        public C3Button ScenarioRestart { get; } = Button("editor-scenario-restart", "ui.scenario.restart", "Restart", () => { });
        public C3Button ScenarioCopyCamera { get; } = Button("editor-scenario-copy-camera", "ui.scenario.copy_camera", "Copy camera", () => { });
        public C3Button ScenarioStop { get; } = Button("editor-scenario-stop", "ui.editor.stop", "Stop", () => { });
        public event Action<float>? ScenarioSpeedRequested;

        // The scenario playing, or none: whether it is paused, its file
        // saved since it started (Restart marked), the error that holds it,
        // and its preview speed.
        public void ShowScenario(bool playing, bool paused, bool changed, string? failure, float speed)
        {
            if (scenario == null) return;
            Title(scenario).style.display = playing ? DisplayStyle.Flex : DisplayStyle.None;
            if (!playing && OpenMenu == scenario) Close();
            ScenarioPause.style.display = playing && failure == null && !paused ? DisplayStyle.Flex : DisplayStyle.None;
            ScenarioResume.style.display = playing && (paused || failure != null) ? DisplayStyle.Flex : DisplayStyle.None;
            ScenarioRestart.Checked = changed;
            foreach ((float each, C3Checkbox box) in speedRows) box.SetValueWithoutNotify(Mathf.Approximately(each, speed));
        }

        private VisualElement? scenarios;
        // The folders' lists the Scenarios menu made as it last opened.
        private readonly List<VisualElement> scenarioFolders = new();
        // The scenarios the Scenarios menu lists, in order: the folder each
        // is in ("" for none), its name and its file.
        public Func<IReadOnlyList<(string Folder, string Name, string Path)>>? ScenarioList { get; set; }
        public event Action<string>? ScenarioRequested;
        // A folder's scenarios, played one after another in their order.
        public event Action<IReadOnlyList<string>>? ScenariosRequested;
        public event Action? ScenarioFolderRequested;

        private void ListScenarios()
        {
            if (scenarios == null) return;
            scenarios.Clear();
            foreach (VisualElement old in scenarioFolders) Forget(old);
            scenarioFolders.Clear();
            var listed = ScenarioList?.Invoke() ?? Array.Empty<(string, string, string)>();
            foreach ((string folder, string name, string path) in listed.Where(each => each.Folder.Length == 0))
                scenarios.Add(Row(new C3AppMenuItem(ScenarioButton(name, path))));
            // A folder opens beside its row: Play all, then its scenarios.
            foreach (var folder in listed.Where(each => each.Folder.Length > 0).GroupBy(each => each.Folder, StringComparer.OrdinalIgnoreCase))
            {
                VisualElement list = List("editor-scenarios-" + folder.Key.Replace('/', '-'));
                scenarioFolders.Add(list);
                string[] paths = folder.Select(each => each.Path).ToArray();
                list.Add(Row(new C3AppMenuItem(Button("editor-scenarios-play-all-" + folder.Key.Replace('/', '-'), "ui.editor.scenarios_play_all", "Play all",
                    () => ScenariosRequested?.Invoke(paths)))));
                list.Add(new C3Rule());
                foreach ((_, string name, string path) in folder) list.Add(Row(new C3AppMenuItem(ScenarioButton(name, path))));
                var opener = new C3Button { name = "editor-scenarios-folder-" + folder.Key.Replace('/', '-'), Size = C3ButtonSize.Plain };
                C3UiText.Literal(opener.Q<Label>("caption"), folder.Key);
                scenarios.Add(Row(new C3AppMenuItem(opener) { Submenu = list }));
            }
            scenarios.Add(new C3Rule());
            scenarios.Add(Row(new C3AppMenuItem(Button("editor-scenarios-folder", "ui.editor.scenarios_folder", "Open scenarios folder",
                () => ScenarioFolderRequested?.Invoke()))));
        }

        private C3Button ScenarioButton(string name, string path)
        {
            var run = new C3Button { name = "editor-scenario-" + name, Size = C3ButtonSize.Plain };
            // A file's name as it is, never a text the game translates ("winter").
            C3UiText.Literal(run.Q<Label>("caption"), name);
            run.clicked += () => ScenarioRequested?.Invoke(path);
            return run;
        }

        // A reading on the strip, after a rule when ruled; both hide while it is empty.
        private Label Status(string id, bool ruled, Side side)
        {
            var label = new Label { name = id, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-editor-menu-status");
            label.style.display = DisplayStyle.None;
            if (ruled)
            {
                C3Rule rule = Divider(side);
                rule.style.display = DisplayStyle.None;
                statusRules[label] = rule;
            }
            Place(label, side);
            return label;
        }

        private readonly Dictionary<Label, C3Rule> statusRules = new();
        private VisualElement? sides, starts, research;
        private Label tool = null!, map = null!, cursor = null!, selection = null!;
        private PlayerSlotId controlled;

        // Each side as a row with its flag: in Players, to control it (the
        // controlled one checked), and in Players > Start markers and Research.
        public void ShowSides(IReadOnlyList<(PlayerSlotId Side, string Name, Color Flag)> all, PlayerSlotId current)
        {
            controlled = current;
            if (sides == null || starts == null || research == null) return;
            foreach (VisualElement old in sides.Query(className: "c3-editor-side").ToList()) old.RemoveFromHierarchy();
            starts.Clear();
            research.Clear();
            int index = 0;
            foreach ((PlayerSlotId side, string name, Color flag) in all)
            {
                VisualElement row = SideRow("editor-side-" + side.Value, name, flag, () => SideRequested?.Invoke(side));
                ((C3Button)row).Checked = side == current;
                sides.Insert(index++, row);
                starts.Add(SideRow("editor-start-" + side.Value, name, flag, () => StartRequested?.Invoke(side)));
                research.Add(SideRow("editor-research-" + side.Value, name, flag, () => ResearchRequested?.Invoke(side)));
            }
            var divider = new C3Rule();
            divider.AddToClassList("c3-editor-side");
            sides.Insert(index, divider);
        }

        private VisualElement SideRow(string id, string name, Color flag, Action picked)
        {
            var button = new C3Button { name = id, Caption = name };
            button.clicked += picked;
            var image = new C3Image { Source = "hud-material://customgame.flag.2", Tint = flag, pickingMode = PickingMode.Ignore };
            image.AddToClassList("replay-player-flag");
            button.Insert(button.IndexOf(button.Q<Label>("caption")), image);
            VisualElement row = Row(new C3AppMenuItem(button));
            row.AddToClassList("c3-editor-side");
            return row;
        }

        // The current tool, the map (its name, a dot while unsaved, its
        // size), the cell and height under the pointer and the selection;
        // an empty one hides.
        public void ShowStatus(string toolName, string mapName, string pointer, string selected)
        {
            foreach ((Label label, string text) in new[] { (tool, toolName), (map, mapName), (cursor, pointer), (selection, selected) })
            {
                if (label.text != text) label.text = text;
                DisplayStyle display = text.Length == 0 ? DisplayStyle.None : DisplayStyle.Flex;
                label.style.display = display;
                if (statusRules.TryGetValue(label, out C3Rule rule)) rule.style.display = display;
            }
        }

        private static readonly IReadOnlyDictionary<string, (string? Key, string Text)> SelectionShapes =
            new Dictionary<string, (string? Key, string Text)>
        {
            [nameof(C3SelectionShape.Box)] = ("ui.editor.selection_box", "Box"),
            [nameof(C3SelectionShape.Lasso)] = ("ui.editor.selection_lasso", "Lasso"),
            [nameof(C3SelectionShape.Circle)] = ("ui.editor.selection_circle", "Circle")
        };

        private static readonly IReadOnlyDictionary<string, (string? Key, string Text)> SelectionSpaces =
            new Dictionary<string, (string? Key, string Text)>
        {
            [nameof(C3SelectionSpace.Screen)] = ("ui.editor.selection_screen", "Screen"),
            [nameof(C3SelectionSpace.World)] = ("ui.editor.selection_world", "World")
        };

        private static readonly IReadOnlyDictionary<string, (string? Key, string Text)> PivotModes =
            new Dictionary<string, (string? Key, string Text)>
        {
            [nameof(C3PivotMode.Centre)] = ("ui.editor.selection_centre", "Centre"),
            [nameof(C3PivotMode.Individual)] = ("ui.editor.selection_each", "Each"),
            [nameof(C3PivotMode.Active)] = ("ui.editor.selection_last", "Last picked"),
            [nameof(C3PivotMode.Cursor)] = ("ui.editor.selection_cursor", "Cursor")
        };

        // A setting on the strip: its title the current mode, a row per mode,
        // the current one checked; Alt+key steps to the next. It folds last.
        private void ModeSlot(string id, C3Select select, IReadOnlyDictionary<string, (string? Key, string Text)> modes, Key key)
        {
            VisualElement list = Menu("editor-menu-" + id, modes[select.value].Key!, modes[select.value].Text,
                Array.Empty<C3AppMenuItem>(), foldOrder: 1);
            C3Button title = Title(list);
            var rows = modes.Select(mode => (Mode: mode.Key, Row: Button("editor-" + id + "-" + mode.Key.ToLowerInvariant(),
                mode.Value.Key!, mode.Value.Text, () => select.value = mode.Key))).ToList();
            foreach ((var row, int index) in rows.Select((row, index) => (row, index)))
                list.Add(Row(index == 0 ? Step(row.Row, select, key) : new C3AppMenuItem(row.Row)));
            void Mark()
            {
                foreach ((string mode, C3Button row) in rows) row.Checked = select.value == mode;
                title.SetCaptionKey(modes[select.value].Key!, modes[select.value].Text);
            }
            Keep(list, select, Mark);
        }

        // A select's modes as checkbox rows, as View's are, one checked at a
        // time: a row checks its mode, and the checked one stays checked. The
        // first row shows the Alt+key that steps to the next.
        private void RadioRows(VisualElement list, string id, C3Select select,
            IReadOnlyDictionary<string, (string? Key, string Text)> modes, Key key)
        {
            var rows = new List<(string Mode, C3Checkbox Box)>();
            foreach ((string mode, (string? text, string fallback)) in modes)
            {
                var box = new C3Checkbox(fallback) { name = "editor-" + id + "-" + mode.ToLowerInvariant() };
                C3UI.Localization.C3UiText.ApplyKey(box.labelElement, text!, fallback);
                box.RegisterValueChangedCallback(evt =>
                {
                    if (evt.newValue) select.value = mode;
                    else if (select.value == mode) box.SetValueWithoutNotify(true);
                });
                list.Add(Row(rows.Count == 0 ? Step(box, select, key) : new C3AppMenuItem(box)));
                rows.Add((mode, box));
            }
            Keep(list, select, () =>
            {
                foreach ((string mode, C3Checkbox box) in rows) box.SetValueWithoutNotify(select.value == mode);
            });
        }

        // The first row of a select's modes shows the Alt+key that steps to the next.
        private static C3AppMenuItem Step(VisualElement row, C3Select select, Key key) =>
            new(row, "Alt+" + key, key, Chord.Alt) { Pressed = () => select.index = (select.index + 1) % select.choices.Count };

        // The rows stand for the select, which stays in the list for its
        // change events; they follow it as it changes and as the menu opens.
        private void Keep(VisualElement list, C3Select select, Action mark)
        {
            select.RegisterValueChangedCallback(_ => mark());
            mark();
            Opening += mark;
            select.style.display = DisplayStyle.None;
            list.Add(select);
        }

        // Checked while what it opens is open.
        public C3Button Palette { get; }
        // The editor's scenery palette.
        public C3Button Scenery { get; }
        public event Action? SceneryRequested;
        // The editor's Landscape templates: the map generator's patterns.
        public C3Button Templates { get; }
        public event Action? TemplatesRequested;
        // The editor's Terrain window and its height brush.
        public C3Button Terrain { get; }
        public event Action? TerrainRequested;
        public C3Button Inspector { get; }
        public event Action? InspectorRequested;
        public C3Button Players { get; }
        public C3Button Debug { get; }
        public C3Button BotDebug { get; }
        // Tools > Start markers: a side's start, to place or to go to.
        public C3Button Start { get; }
        public event Action<PlayerSlotId>? StartRequested;
        public C3Button Research { get; }
        public event Action<PlayerSlotId>? ResearchRequested;
        // Players: the side to control.
        public event Action<PlayerSlotId>? SideRequested;
        // Ends the armed tool; false when none is armed.
        public Func<bool>? CancelTool { get; set; }
        public C3Button Resources { get; }
        public C3Button Stocks { get; }
        public C3Button Environment { get; }
        public C3Button Rules { get; }
        // The editor's New map window and its Open list: either replaces the map edited.
        public C3Button NewMap { get; }
        public C3Button Load { get; }
        public event Action? LoadRequested;
        public event Action? OpenAutosaveRequested;
        // Whether there is an autosave for Open autosave to open.
        public Func<bool>? AutosaveExists { get; set; }
        // Save writes the map in Edit; Save as can bring it back from Watch.
        public C3Button Save { get; }
        public C3Button SaveAs { get; }
        public C3Button ClearHistory { get; }
        public event Action? ClearHistoryRequested;
        // On, Stop leaves Play's result open; off, the edit state it started from.
        public C3Button Pause { get; }
        public C3Button Stop { get; }
        public C3Button Pin { get; }
        public event Action? PauseRequested;
        public event Action? StopRequested;
        public event Action? PinRequested;
        public C3Select History { get; }
        // A snapshot of the map history picked by its key.
        public event Action<string>? HistoryPicked;

        // The map history's snapshots in line order, and the open one.
        public void ShowHistory(IReadOnlyList<(string Key, string Text)> items, string open)
        {
            History.ChoiceLabels = items.ToDictionary(item => item.Key, item => ((string?)null, item.Text));
            History.choices = items.Select(item => item.Key).ToList();
            History.SetValueWithoutNotify(open);
        }
        public C3Select Mirror { get; }
        // Selection's choices: a drag's shape and the gizmo ring's pivot (C3SelectionShape, C3PivotMode).
        public C3Select SelectionShape { get; }
        // Whether that shape lies on the screen or the ground (C3SelectionSpace).
        public C3Select SelectionSpace { get; }
        public C3Select Pivot { get; }
        // Edit > Mirror selection: the axis, and whether the originals stay.
        public C3Checkbox FlipCopy { get; }
        public event Action<C3MirrorMode, bool>? MirrorSelectionRequested;
        // The editor's Edit and Play: the caption names the mode it switches to.
        public C3Button Play { get; }
        // The original's Q view (C3OccupiedCellsLayer).
        public C3Checkbox Passability { get; }
        public C3Checkbox Landmass { get; }
        // The editor's free camera, as /freecamera switches it.
        public C3Checkbox FreeCamera { get; }
        // View > Photo mode, checked while it is open; its key is the
        // hotkey's, which C3UIHost handles.
        public C3Button Photo { get; }
        public event Action? PhotoRequested;
        // Fog drawn, for the side as it is (C3MatchPlayersClient.ShowFog);
        // its key is the hotkey's, which C3UIHost handles.
        public C3Checkbox Fog { get; }
        public C3Button SpectatorView { get; }
        public C3Button SideView { get; }
        public C3Button SideMarkerView { get; }
        public event Action<C3StartView>? ViewRequested;
        public event Action? PlayRequested;
        // The editor's Edit and File menus.
        public event Action? UndoRequested;
        public event Action? RedoRequested;
        // Cut, Copy, Paste, Duplicate and Delete, by their key.
        public event Action<Key>? EditRequested;
        // Save into the map's own file; Save as names it in the save dialog.
        public event Action? SaveRequested;
        public event Action? SaveAsRequested;
        public event Action? ExitRequested;

        // Watch opens the replay or brings its window back. While the window
        // is visible, the same menu position offers Back to Edit.
        public C3Button WatchReplay { get; }
        public event Action? WatchReplayRequested;
        // The placed cameras and the replay's video recorder.
        public C3Button ReplayCameras { get; }
        public event Action? ReplayCamerasRequested;
        public C3Button RecordVideo { get; }
        public event Action? RecordVideoRequested;

        private bool replayWindowVisible;

        public void ShowReplay(bool watching, bool windowVisible, bool canWatch, bool canEditCameras)
        {
            if (replayWindowVisible != windowVisible)
            {
                replayWindowVisible = windowVisible;
                if (windowVisible) WatchReplay.SetCaptionKey("ui.editor.watch_leave", "Back to Edit");
                else WatchReplay.SetCaptionKey("ui.editor.replay_watch", "Watch");
            }
            WatchReplay.Checked = watching;
            WatchReplay.SetEnabled(watching || canWatch);
            ReplayCameras.SetEnabled(canEditCameras);
            RecordVideo.SetEnabled(watching || canWatch);
        }

        // playing: Play runs; paused: Pause holds a run, which Stop ends;
        // watching: the editor plays its replay, which Stop ends as Watch does.
        public void ShowPlaying(bool playing, bool paused = false, bool watching = false)
        {
            Play.Checked = playing && !watching;
            Pause.Checked = paused;
            Play.SetEnabled(!playing);
            Pause.SetEnabled(playing && !watching);
            Stop.SetEnabled(playing || paused);
            NewMap.SetEnabled(!playing);
            Load.SetEnabled(!playing);
            Save.SetEnabled(!playing);
            SaveAs.SetEnabled(!playing || watching);
            ClearHistory.SetEnabled(!playing && !paused);
            History.SetEnabled(!playing);
            Pin.SetEnabled(!playing);
        }
        public event Action<C3MirrorMode>? MirrorChanged;
        public event Action? PaletteRequested;
        public event Action? PlayersRequested;
        public event Action? DebugRequested;
        public event Action? BotDebugRequested;
        // Resources, Environment, Rules or New map: the button whose dialog to open.
        public event Action<C3Button>? DialogRequested;
        public event Action? Closed;

        // A menu row or title: Plain, sized to its caption, as C3AppMenu lays it out.
        private static C3Button Button(string name, string key, string fallback, Action clicked)
        {
            var command = new C3Button { name = name, Size = C3ButtonSize.Plain };
            command.SetCaptionKey(key, fallback);
            command.clicked += clicked;
            return command;
        }
    }
}
