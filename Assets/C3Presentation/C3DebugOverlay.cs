// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using C3Gameplay;
using C3Runtime;
using C3UI;
using C3UI.Assets;
using C3UI.Controls;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;

namespace C3Presentation
{
    // The debug window (F3): a floating tool window, framed like the cheats
    // and replay windows, with tabs for frame, network, entity and
    // per-system figures and the debug overlay toggles (C3DebugOverlays),
    // built from the game's own controls, dragged by its header. In a match
    // it is a HUD tool window, as the cheats are: in the HUD's
    // overlay, under the game menu and its dialogs. Elsewhere (the menus) it
    // is in a UI document of its own. The bot debugger (Shift+F3) is a second
    // window of this kind: the bot layers and one seat's recorded thinks,
    // events and logs, recorded only while it is open (C3BotTrace).
    // The process's windows (C3Process.DebugWindow, BotDebugWindow), from its
    // start; the host whose game they show attaches that game's session: the
    // document is registered with the session's C3UiPointer, so world input
    // ignores clicks and drags on it, and the overlays tab switches the
    // session's overlays, until the session ends. Batch mode creates it only
    // on request (For). Per-system times need a development build or the
    // editor: release players have no system markers.
    internal sealed class C3DebugOverlay : MonoBehaviour
    {
        private const string PanelSettingsResource = "C3HudPanelSettings";
        private const int FrameHistory = 240;
        private const int SystemSamples = 30;
        private const int SystemRows = 30;
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] DebugTabs = { "Frame", "Network", "Entities", "Systems", "Overlays" };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] BotTabs = { "Overlays", "Turns", "Events", "Logs" };

        private readonly float[] frameTimes = new float[FrameHistory];
        private readonly float[] sorted = new float[FrameHistory];
        private readonly List<string[]> rows = new();
        private readonly List<SystemTime> systemTimes = new();
        private readonly List<(string Name, ProfilerRecorder Recorder)> systemRecorders = new();
        private readonly List<ProfilerRecorderHandle> handles = new();
        private readonly List<C3Button> tabButtons = new();
        // The bot debugger, not the debug window.
        private bool bots;
        private string[] tabs = DebugTabs;
        private UIDocument? document;
        private PanelSettings? panelSettings;
        private C3UiAssetProvider? assets;
        private VisualElement? window;
        // The window's own root, and the HUD that holds it in a match.
        private C3ControlsRoot? ownRoot;
        private C3UI.Screens.UnitControl.UnitControlView? hostHud;
        private C3Table? table;
        private C3ScrollView? overlays;
        // The overlays' rows, apart from the list's skin.
        private VisualElement? overlayList;
        private C3Select? botSeat;
        private C3SkinHeader? windowHeader;
        // The Turns tab's detail of one think, beside the list.
        private C3ScrollView? detail;
        private Label? detailText;
        // Under the tabs (and the seat select): the line before the content.
        private C3Rule? listRule;
        // The table's borders the window draws: one between the Turns
        // table and its detail, one below the content.
        private C3Rule? detailRule;
        private readonly List<uint> botSlots = new();
        private readonly List<(C3DebugOverlayLayer Layer, C3Checkbox Toggle, Label Hint)> overlayRows = new();
        // The labels of the rows on screen, for updating them in place: a
        // rebuild would reset the scroll position.
        private readonly List<Label[]> shownLabels = new();
        private int shownTab = -1;
        // The selected row by key, not index: rows reorder and come and go.
        private string? selectedKey;
        private bool restoringSelection;
        private Vector2 dragOffset;
        private bool dragging;
        private int tab;
        private int frameIndex;
        private int frameCount;
        private int worldsVersion = -1;
        private float nextRefresh;
        private ProfilerRecorder gcAllocated;
        private ProfilerRecorder drawCalls;
        private ProfilerRecorder triangles;

        private readonly struct SystemTime
        {
            public SystemTime(string name, string world, double milliseconds)
            {
                Name = name;
                World = world;
                Milliseconds = milliseconds;
            }

            public string Name { get; }
            public string World { get; }
            public double Milliseconds { get; }
        }

        private const string BotTitle = "Bot debugger (Shift+F3)";

        private bool Visible => window != null && window.style.display == DisplayStyle.Flex;
        private string Tab => tabs[tab];

        internal static void Create(C3Process process)
        {
            if (Application.isBatchMode)
            {
                return;
            }

            For(process);
            ForBots(process);
        }

        // The process's windows, created on demand where they were skipped
        // (batch-mode editors, for C3Director runs).
        internal static C3DebugOverlay For(C3Process process) => process.DebugWindow ?? Make(process, false);

        internal static C3DebugOverlay ForBots(C3Process process) => process.BotDebugWindow ?? Make(process, true);

        private static C3DebugOverlay Make(C3Process process, bool bots)
        {
            // Not HideAndDontSave: that would outlive play mode in the editor.
            // Inactive until it has its process: OnEnable reads it.
            GameObject host = new(bots ? "C3 Bot Debugger" : "C3 Debug Overlay") { hideFlags = HideFlags.HideInHierarchy };
            host.SetActive(false);
            DontDestroyOnLoad(host);
            C3DebugOverlay overlay = host.AddComponent<C3DebugOverlay>();
            overlay.process = process;
            overlay.bots = bots;
            overlay.tabs = bots ? BotTabs : DebugTabs;
            if (bots) process.BotDebugWindow = overlay;
            else process.DebugWindow = overlay;
            host.SetActive(true);
            // The bot debugger shows the debug window's game.
            if (bots && process.DebugWindow?.session is { } shown) overlay.Attach(shown);
            return overlay;
        }

        private C3Process process = null!;
        // The game it shows, until that game ends.
        private C3Session? session;
        private CancellationTokenRegistration sessionEnds;

        internal void Attach(C3Session attached)
        {
            if (!bots) process.BotDebugWindow?.Attach(attached);
            if (session == attached) return;
            Detach();
            session = attached;
            if (document != null) session.Ui.Pointer.Register(document.rootVisualElement);
            ShowLayers();
            sessionEnds = attached.Lifetime.Register(Detach);
        }

        private void Detach()
        {
            if (session == null) return;
            Record(false);
            sessionEnds.Dispose();
            if (document != null) session.Ui.Pointer.Unregister(document.rootVisualElement);
            session = null;
            Host();
            ShowLayers();
        }

        // Opens the window on the overlays tab; the toggles there are named
        // "overlay-<id>" and "overlay-<id>-<option index>".
        internal VisualElement ShowOverlays() => ShowTab("Overlays");

        // Opens the window on a tab by its title.
        internal VisualElement ShowTab(string title)
        {
            int index = Array.IndexOf(tabs, title);
            if (index < 0) throw new ArgumentException($"The debug window has no tab '{title}'.", nameof(title));
            SetVisible(true);
            SelectTab(index);
            return window!;
        }

        internal void Hide() => SetVisible(false);

        // The menus' entry: opens the window on the tab it last showed.
        internal void Show() => SetVisible(true);

        private void OnEnable()
        {
            process.UiScale.Changed += RefreshScale;
            RefreshScale();
            gcAllocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            drawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            triangles = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
        }

        private void OnDisable()
        {
            process.UiScale.Changed -= RefreshScale;
            gcAllocated.Dispose();
            drawCalls.Dispose();
            triangles.Dispose();
            StopSystemRecorders();
        }

        private void OnDestroy()
        {
            Detach();
            if (process.DebugWindow == this) process.DebugWindow = null;
            if (process.BotDebugWindow == this) process.BotDebugWindow = null;
            assets?.Dispose();
            assets = null;
            if (panelSettings != null)
            {
                if (Application.isPlaying) Destroy(panelSettings);
                else DestroyImmediate(panelSettings);
            }
        }

        private void Update()
        {
            frameTimes[frameIndex] = Time.unscaledDeltaTime * 1000f;
            frameIndex = (frameIndex + 1) % FrameHistory;
            frameCount = Math.Min(frameCount + 1, FrameHistory);
            // F3 the debug window, Shift+F3 the bot debugger.
            if (Keyboard.current is { } keyboard && keyboard.f3Key.wasPressedThisFrame && keyboard.shiftKey.isPressed == bots)
            {
                SetVisible(!Visible);
            }
            if (Visible && process.Settings.HelpersOff) SetVisible(false);

            if (!Visible || Time.unscaledTime < nextRefresh)
            {
                return;
            }

            Host();
            Refresh();
        }

        // Gathers the shown tab's rows; ShowRows puts them in the table.
        private void Refresh()
        {
            nextRefresh = Time.unscaledTime + 0.25f;
            rows.Clear();
            C3Bot.C3BotSystem? seats = bots ? ShowSeat() : null;
            switch (Tab)
            {
                case "Frame": FrameTab(); break;
                case "Network": NetworkTab(); break;
                case "Entities": EntitiesTab(); break;
                case "Systems": SystemsTab(); break;
                case "Overlays": OverlaysTab(); break;
                case "Turns": TurnsTab(seats); break;
                case "Events": EventsTab(seats); break;
                default: LogsTab(seats); break;
            }
        }

        // A match whose Helpers rule is off offers its players neither
        // window; the Q view is no part of them.
        private void SetVisible(bool visible)
        {
            if (visible && process.Settings.HelpersOff) return;
            if (visible && window == null) Build();
            if (window == null) return;
            if (visible) Host();
            window.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            if (visible) ShowNow();
            else
            {
                StopSystemRecorders();
                Record(false);
            }
        }

        private void Build()
        {
            PanelSettings template = Resources.Load<PanelSettings>(PanelSettingsResource)
                ?? throw new InvalidOperationException($"{PanelSettingsResource} is missing.");
            panelSettings = Instantiate(template);
            panelSettings.name = "C3 Debug Panel Settings";
            panelSettings.scaleMode = PanelScaleMode.ConstantPixelSize;
            panelSettings.scale = 1;
            panelSettings.sortingOrder = 300;
            panelSettings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("C3RuntimeTheme");
            process.ScreenFrame?.Adopt(panelSettings);
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            VisualElement root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.style.position = Position.Absolute;
            root.style.left = 0;
            root.style.top = 0;
            root.style.right = 0;
            root.style.bottom = 0;

            try
            {
                assets = new C3UiAssetProvider(process, process.Install.ResolveGameRoot());
            }
            catch (Exception exception)
            {
                // Without the game's textures the controls draw unskinned.
                Debug.LogWarning($"C3 debug window: no game assets ({exception.Message}).");
            }

            C3ControlsRoot controls = new() { AssetProvider = assets, pickingMode = PickingMode.Ignore };
            controls.style.flexGrow = 1;
            root.Add(controls);
            controls.RegisterCallback<GeometryChangedEvent>(_ => RefreshScale());

            window = new VisualElement { name = "debug-window" };
            // Beside the debug window, not over it.
            if (bots) window.style.left = 852;
            window.styleSheets.Add(Resources.Load<StyleSheet>("C3DebugWindow")
                ?? throw new InvalidOperationException("C3DebugWindow.uss is missing."));
            ownRoot = controls;
            controls.Add(window);
            window.RegisterCallback<GeometryChangedEvent>(_ => RefreshScale());
            var frame = new C3Metal();
            window.Add(frame);

            C3SkinHeader header = new() { name = "debug-header", Title = bots ? BotTitle : "Debug (F3)" };
            windowHeader = header;
            header.Insert(0, new VisualElement { name = "debug-grip", pickingMode = PickingMode.Ignore });
            C3CloseButton close = new();
            close.clicked += () => SetVisible(false);
            header.Add(close);
            header.AddToClassList("c3-cursor-move");
            close.AddToClassList("c3-cursor-default");
            frame.Add(header);
            frame.Add(new C3Rule());
            // The lists draw their own skins; the controls above them sit on one.
            var body = new VisualElement { name = "debug-body" };
            var controlsSkin = new C3Skin { name = "debug-controls" };
            body.Add(controlsSkin);
            frame.Add(body);
            header.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.target is VisualElement target && (target == close || close.Contains(target))) return;
                OnDragStart(evt);
            });
            header.RegisterCallback<PointerMoveEvent>(OnDrag);
            header.RegisterCallback<PointerUpEvent>(OnDragEnd);
            header.RegisterCallback<PointerCaptureOutEvent>(_ => dragging = false);

            VisualElement tabsRow = new() { name = "tabs" };
            tabsRow.AddToClassList("c3-debug-window-tabs");
            for (int index = 0; index < tabs.Length; index++)
            {
                int selected = index;
                C3Button button = new(tabs[index]) { Size = C3ButtonSize.Mini, Checked = index == tab };
                button.clicked += () => SelectTab(selected);
                tabButtons.Add(button);
                tabsRow.Add(button);
            }

            controlsSkin.Add(tabsRow);
            C3Select seats = new(string.Empty, new List<string>()) { name = "bot-seat", TranslateChoices = false };
            seats.AddToClassList("c3-debug-window-seat");
            seats.RegisterValueChangedCallback(_ =>
            {
                // The first choice follows the current slot.
                int picked = seats.index;
                if (session != null && picked >= 0 && picked < botSlots.Count) session.Overlays.BotSeat = botSlots[picked];
                nextRefresh = 0f;
            });
            botSeat = seats;
            // In a padded row, as the Palette holds its nation select.
            if (bots)
            {
                var seatRow = new C3Flex { Padding = new C3Insets(C3Space.Inset) };
                seatRow.Add(seats);
                controlsSkin.Add(seatRow);
            }
            listRule = new C3Rule();
            body.Add(listRule);
            // The game's one table: its header, column skins,
            // a rule per column and its scrollbar's rule; the window frame
            // is its outer border. One rule before the Turns detail.
            table = new C3Table { name = "figures", Selectable = true };
            // Columns fit the width; what does not fit clips.
            table.Scroll.mode = ScrollViewMode.Vertical;
            table.Scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            table.SelectionChanged += index =>
            {
                if (restoringSelection) return;
                selectedKey = index >= 0 && index < shownLabels.Count ? Key(shownLabels[index]) : null;
                nextRefresh = 0f;
            };
            table.AddToClassList("c3-debug-window-table");
            // The list and, on the Turns tab, the picked think's detail
            // beside it, sharing the width.
            VisualElement panes = new() { name = "panes" };
            panes.AddToClassList("c3-debug-window-panes");
            panes.Add(table);
            detail = new C3ScrollView { name = "detail", ShowMetalDivider = true, ClearsGrip = true, horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            detail.mode = ScrollViewMode.Vertical;
            detail.AddToClassList("c3-debug-window-detail");
            detailText = new Label { name = "detail-text" };
            detailText.AddToClassList("c3-debug-window-detail-text");
            detail.Add(detailText);
            detailRule = new C3Rule { Orientation = C3RuleOrientation.Vertical };
            panes.Add(detailRule);
            panes.Add(detail);
            body.Add(panes);
            overlays = new C3ScrollView { name = "overlays", ShowMetalDivider = true, ClearsGrip = true, horizontalScrollerVisibility = ScrollerVisibility.Hidden };
            overlays.AddToClassList("c3-debug-window-overlays");
            overlayList = new VisualElement { name = "overlay-rows" };
            overlays.Add(overlayList);
            body.Add(overlays);
            // The HUD tool windows' resize grip, over the corner; the tabs wrap
            // and the list clips in a narrow window.
            body.Add(C3WindowResize.Grip(window, new Vector2(320, 240), new Vector2(1600, 1000)));
            ShowLayers();
            ShowTabContent();
            session?.Ui.Pointer.Register(root);
            window.schedule.Execute(ShowRows).Every(250);
        }

        private void SelectTab(int selected)
        {
            tab = selected;
            rows.Clear();
            for (int index = 0; index < tabButtons.Count; index++) tabButtons[index].Checked = index == tab;
            if (Tab != "Systems") StopSystemRecorders();
            ShowTabContent();
            ShowNow();
        }

        // The shown tab's rows in the table at once: the table is shared by
        // the tabs, and its timed rebuild would leave the last tab's rows up
        // until then.
        private void ShowNow()
        {
            if (!Visible) return;
            Refresh();
            ShowRows();
        }

        private void ShowTabContent()
        {
            if (table == null || overlays == null || detail == null || listRule == null || detailRule == null) return;
            table.parent.style.display = Tab == "Overlays" ? DisplayStyle.None : DisplayStyle.Flex;
            // On Turns the detail's scrollbar runs down beside the grip.
            table.Scroll.ClearsGrip = Tab != "Turns";
            detail.style.display = detailRule.style.display = Tab == "Turns" ? DisplayStyle.Flex : DisplayStyle.None;
            overlays.style.display = Tab == "Overlays" ? DisplayStyle.Flex : DisplayStyle.None;
        }

        // One checkbox per overlay of the attached game, its options indented
        // under it, and a hint line for why it draws nothing: the bot layers
        // in the bot debugger, the others in the debug window.
        private void ShowLayers()
        {
            if (overlayList == null) return;
            VisualElement list = overlayList;
            list.Clear();
            overlayRows.Clear();
            if (session == null) return;
            foreach (C3DebugOverlayLayer layer in session.Overlays.Layers)
            {
                if (layer is C3DebugBotLayer != bots) continue;
                C3Checkbox toggle = new(layer.Title) { name = "overlay-" + layer.Id, value = layer.Enabled };
                toggle.RegisterValueChangedCallback(change => layer.Enabled = change.newValue);
                list.Add(toggle);
                for (int index = 0; index < layer.Options.Count; index++)
                {
                    C3DebugOverlayOption option = layer.Options[index];
                    C3Checkbox optionToggle = new(option.Title) { name = $"overlay-{layer.Id}-{index}", value = option.Value };
                    optionToggle.AddToClassList("c3-debug-window-overlay-option");
                    optionToggle.RegisterValueChangedCallback(change => option.Value = change.newValue);
                    list.Add(optionToggle);
                }

                Label hint = new();
                hint.AddToClassList("c3-debug-window-overlay-hint");
                list.Add(hint);
                overlayRows.Add((layer, toggle, hint));
            }
        }

        // Server overlays need the server world in this process; elsewhere
        // their toggles are off and say so.
        private void OverlaysTab()
        {
            foreach ((C3DebugOverlayLayer layer, C3Checkbox toggle, Label hint) in overlayRows)
            {
                bool available = layer.DataSource == C3DebugOverlaySource.Client || layer.Available;
                toggle.SetEnabled(available);
                if (!available && layer.Enabled) layer.Enabled = false;
                toggle.SetValueWithoutNotify(layer.Enabled);
                string text = !available && layer.DataSource == C3DebugOverlaySource.LocalServer
                    ? "Needs a local server."
                    : layer.Enabled ? layer.Status : string.Empty;
                hint.text = text;
                hint.style.display = text.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            }
        }

        // The attached game's HUD holds the window while there is one; the
        // window's own document holds it otherwise. The HUD keeps its
        // windows over a rebuild.
        private void Host()
        {
            if (window == null || ownRoot == null) return;
            C3UI.Screens.UnitControl.UnitControlView? hud = session?.Match.Current?.Presentation?.UnitControl;
            // A destroyed HUD (a match that ended) is none.
            if (hud == null) hud = null;
            if (hud == hostHud && window.parent != null) return;
            if (hostHud != null) hostHud.HideWindow(window);
            window.RemoveFromHierarchy();
            hostHud = hud;
            if (hud != null) hud.ShowWindow(window);
            else ownRoot.Add(window);
            window.schedule.Execute(RefreshScale);
        }

        private void OnDragStart(PointerDownEvent evt)
        {
            if (window?.parent == null || evt.button != 0) return;
            dragging = true;
            dragOffset = (Vector2)window.parent.WorldToLocal(evt.position) - new Vector2(window.layout.x, window.layout.y);
            evt.currentTarget.CapturePointer(evt.pointerId);
            evt.StopPropagation();
        }

        private void OnDrag(PointerMoveEvent evt)
        {
            if (!dragging || window?.parent == null) return;
            Vector2 position = (Vector2)window.parent.WorldToLocal(evt.position) - dragOffset;
            PlaceWindow(position);
        }

        private void RefreshScale()
        {
            // Before its first layout its position is no place to keep.
            if (window?.parent == null || !(window.layout.width > 0)) return;
            // The HUD scales its overlay, the window with it.
            if (hostHud != null)
            {
                window.style.scale = new Scale(Vector2.one);
                PlaceWindow(window.layout.position);
                return;
            }

            Rect viewport = window.parent.contentRect;
            float scale = process.UiScale.Fit(viewport.width, viewport.height, window.layout.width, window.layout.height);
            if (scale <= 0 || !float.IsFinite(scale)) return;
            window.style.transformOrigin = new TransformOrigin(0, 0);
            window.style.scale = new Scale(new Vector2(scale, scale));
            PlaceWindow(window.layout.position);
        }

        private void PlaceWindow(Vector2 position)
        {
            if (window?.parent == null) return;
            Rect viewport = window.parent.contentRect;
            float scale = window.style.scale.value.value.x;
            window.style.left = Mathf.Clamp(position.x, 0, Mathf.Max(0, viewport.width - window.layout.width * scale));
            window.style.top = Mathf.Clamp(position.y, 0, Mathf.Max(0, viewport.height - window.layout.height * scale));
        }

        private void OnDragEnd(PointerUpEvent evt)
        {
            if (!dragging) return;
            dragging = false;
            evt.currentTarget.ReleasePointer(evt.pointerId);
        }

        // The rows the last refresh gathered, in the current tab's columns;
        // the first column takes the remaining width. Plain labels: the
        // figures are not localized, and a localized label would stay bound
        // after each rebuild.
        private void ShowRows()
        {
            if (table == null || !Visible) return;
            if (shownTab == tab && SameShape())
            {
                for (int row = 0; row < rows.Count; row++)
                {
                    for (int column = 0; column < shownLabels[row].Length; column++)
                        shownLabels[row][column].text = column < rows[row].Length ? rows[row][column] : string.Empty;
                }
            }
            else
            {
                Rebuild();
            }

            // The selection follows its row's key; while the row is gone
            // nothing is selected, and it comes back with the row. Turns
            // shows the newest think until one is picked.
            string? key = selectedKey ?? (Tab == "Turns" && shownLabels.Count > 0 ? Key(shownLabels[0]) : null);
            int found = key == null ? -1 : shownLabels.FindIndex(labels => Key(labels) == key);
            if (found == table.selectedIndex) return;
            restoringSelection = true;
            table.Select(found);
            restoringSelection = false;
        }

        private bool SameShape()
        {
            if (shownLabels.Count != rows.Count) return false;
            for (int row = 0; row < rows.Count; row++)
                if (shownLabels[row].Length != rows[row].Length) return false;
            return true;
        }

        // A row is known by its first cell (and its world, for systems).
        private string Key(Label[] labels) =>
            Tab == "Systems" && labels.Length > 1 ? labels[0].text + "|" + labels[1].text : labels.Length > 0 ? labels[0].text : string.Empty;

        private void Rebuild()
        {
            Vector2 scroll = shownTab == tab ? table!.Scroll.scrollOffset : Vector2.zero;
            string? keep = shownTab == tab ? selectedKey : null;
            shownTab = tab;
            shownLabels.Clear();
            (string Title, float Width)[] columns = Tab switch
            {
                "Frame" => new[] { ("Frame", 0f), ("Value", 140f) },
                "Network" => new[] { ("Peer", 0f), ("Ping", 60f), ("Out KiB/s", 90f), ("In KiB/s", 90f), ("Quality", 80f), ("Pending", 80f) },
                "Entities" => new[] { ("World", 0f), ("Entities", 80f), ("Chunks", 70f), ("Archetypes", 90f), ("Units", 70f), ("Systems", 70f) },
                "Turns" => new[] { ("Turn", 60f), ("Think ms", 80f), ("Memory", 80f), ("Events", 60f), ("Sent", 0f) },
                "Events" => new[] { ("Turn", 60f), ("Event", 130f), ("Detail", 0f) },
                "Logs" => new[] { ("Turn", 60f), ("Line", 0f) },
                _ => new[] { ("System", 0f), ("World", 80f), ("ms", 70f) }
            };
            C3TableColumn<string[]>[] definitions = new C3TableColumn<string[]>[columns.Length];
            for (int index = 0; index < columns.Length; index++)
            {
                int column = index;
                string title = columns[index].Title;
                definitions[index] = new C3TableColumn<string[]>(
                    () => new Label(title),
                    columns[index].Width == 0f ? StyleKeyword.Auto : new StyleLength(columns[index].Width),
                    row => Cell(row, column))
                {
                    Stretch = columns[index].Width == 0f
                };
            }

            C3Table shown = table!;
            shown.SetRows(new List<string[]>(rows), definitions);
            // After layout: the new rows have no height yet.
            shown.schedule.Execute(() => shown.Scroll.scrollOffset = scroll);
            selectedKey = keep;
        }

        // The table builds a row's cells in column order.
        private Label Cell(string[] row, int column)
        {
            if (column == 0) shownLabels.Add(new Label[row.Length]);
            Label label = new(column < row.Length ? row[column] : string.Empty);
            Label[] labels = shownLabels[shownLabels.Count - 1];
            if (column < labels.Length) labels[column] = label;
            return label;
        }

        private void FrameTab()
        {
            int count = frameCount;
            Array.Copy(frameTimes, sorted, count);
            Array.Sort(sorted, 0, count);
            float sum = 0f;
            for (int index = 0; index < count; index++) sum += sorted[index];
            float mean = count == 0 ? 0f : sum / count;
            Row($"FPS", $"{(mean > 0f ? 1000f / mean : 0f):F1}");
            Row($"Frame mean", $"{mean:F2} ms");
            Row($"Frame P95", $"{Percentile(count, 0.95f):F2} ms");
            Row($"Frame P99", $"{Percentile(count, 0.99f):F2} ms");
            Row($"Frame max", $"{(count == 0 ? 0f : sorted[count - 1]):F2} ms");
            Row($"GC allocation", $"{Recorded(gcAllocated) / 1024.0:F1} KiB/frame");
            Row($"Managed heap", $"{GC.GetTotalMemory(false) / (1024.0 * 1024.0):F1} MiB");
            // Render counters exist in development builds and the editor only.
            if (drawCalls.Valid && drawCalls.LastValue > 0)
            {
                Row($"Draw calls", $"{Recorded(drawCalls)}");
                Row($"Triangles", $"{Recorded(triangles)}");
            }

            Row($"Time scale", $"{Time.timeScale:F2}");
            foreach (World world in World.All)
            {
                using EntityQuery clock = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
                if (clock.CalculateEntityCount() != 1) continue;
                C3SimulationClock value = clock.GetSingleton<C3SimulationClock>();
                Row($"{Role(world)} tick", $"{value.Tick} at {value.TicksPerSecond} Hz");
            }
        }

        private float Percentile(int count, float fraction) =>
            count == 0 ? 0f : sorted[Math.Min(count - 1, (int)(count * fraction))];

        private void NetworkTab()
        {
            foreach (World world in World.All)
            {
                C3NetworkTransportSystem? transport = world.GetExistingSystemManaged<C3NetworkTransportSystem>();
                if (transport == null) continue;
                bool server = (world.Flags & WorldFlags.GameServer) == WorldFlags.GameServer;
                bool network = false;
                foreach (int peer in transport.NetworkPeerIds)
                {
                    if (!transport.TryGetPeerStats(peer, out C3LinkStats stats)) continue;
                    network = true;
                    Row($"{Role(world)} peer {peer}", $"{stats.PingMilliseconds} ms",
                        $"{stats.OutBytesPerSecond / 1024f:F1}", $"{stats.InBytesPerSecond / 1024f:F1}",
                        $"{stats.QualityLocal:P0}",
                        $"{(stats.PendingReliableBytes + stats.PendingUnreliableBytes) / 1024f:F1} KiB");
                }

                if (!network)
                    Row($"{Role(world)}: {(transport.IsConnected || server ? "in-process or no peers" : "not connected")}");
            }

            if (rows.Count == 0) Row($"No network transport.");
        }

        private void EntitiesTab()
        {
            using NativeList<EntityArchetype> archetypes = new(Allocator.Temp);
            foreach (World world in World.All)
            {
                EntityManager entities = world.EntityManager;
                if ((world.Flags & WorldFlags.Streaming) != 0) continue;
                using EntityQuery all = entities.CreateEntityQuery(new EntityQueryDesc
                {
                    Options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab
                });
                using EntityQuery units = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Unit>());
                archetypes.Clear();
                entities.GetAllArchetypes(archetypes);
                Row($"{Role(world)}", $"{all.CalculateEntityCount()}", $"{all.CalculateChunkCount()}",
                    $"{archetypes.Length}", $"{units.CalculateEntityCount()}", $"{world.Systems.Count}");
            }
        }

        private void SystemsTab()
        {
            if (worldsVersion != World.All.Count || systemRecorders.Count == 0)
            {
                StartSystemRecorders();
            }

            if (systemRecorders.Count == 0)
            {
                Row($"No system markers: per-system times need a development build or the editor.");
                return;
            }

            systemTimes.Clear();
            foreach ((string name, ProfilerRecorder recorder) in systemRecorders)
            {
                if (recorder.Count == 0) continue;
                long total = 0;
                for (int index = 0; index < recorder.Count; index++) total += recorder.GetSample(index).Value;
                int space = name.IndexOf(' ');
                systemTimes.Add(new SystemTime(name.Substring(space + 1), name.Substring(0, space),
                    total / (double)recorder.Count / 1e6));
            }

            // Main-thread ms per frame, mean of the last SystemSamples frames.
            systemTimes.Sort((left, right) => right.Milliseconds.CompareTo(left.Milliseconds));
            for (int index = 0; index < Math.Min(SystemRows, systemTimes.Count); index++)
            {
                SystemTime time = systemTimes[index];
                Row($"{time.Name}", $"{time.World}", $"{time.Milliseconds:F3}");
            }
        }

        // One recorder per system update marker ("<world> <system>"); groups
        // contain the other systems and are left out.
        private void StartSystemRecorders()
        {
            StopSystemRecorders();
            worldsVersion = World.All.Count;
            Dictionary<string, string> prefixes = new();
            foreach (World world in World.All) prefixes[world.Name + " "] = Role(world);
            handles.Clear();
            ProfilerRecorderHandle.GetAvailable(handles);
            foreach (ProfilerRecorderHandle handle in handles)
            {
                string name = ProfilerRecorderHandle.GetDescription(handle).Name;
                if (name.EndsWith("Group", StringComparison.Ordinal)) continue;
                foreach ((string prefix, string role) in prefixes)
                {
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    ProfilerRecorder recorder = new(handle, SystemSamples);
                    recorder.Start();
                    // "<world> <namespace>.<system>" becomes "<role> <system>".
                    string system = name.Substring(prefix.Length);
                    systemRecorders.Add(($"{role} {system.Substring(system.LastIndexOf('.') + 1)}", recorder));
                    break;
                }
            }
        }

        private void StopSystemRecorders()
        {
            foreach ((string _, ProfilerRecorder recorder) in systemRecorders) recorder.Dispose();
            systemRecorders.Clear();
        }

        // Records every seat while the bot debugger is open.
        private void Record(bool on)
        {
            if (bots && session?.Overlays.LocalServerWorld()?.GetExistingSystemManaged<C3Bot.C3BotSystem>() is { } seats)
                seats.Trace.Recording = on;
        }

        // The seat select and a line of what plays the shown seat; the bot
        // system of the server in this process, recording, or null.
        private C3Bot.C3BotSystem? ShowSeat()
        {
            C3Bot.C3BotSystem? seats = session?.Overlays.LocalServerWorld()?.GetExistingSystemManaged<C3Bot.C3BotSystem>();
            if (seats != null) seats.Trace.Recording = true;
            SeatChoices(seats);
            if (windowHeader == null) return seats;
            uint shown = session?.Overlays.ShownSeat ?? 0;
            C3Bot.C3LuaBot? bot = seats == null ? null : C3DebugBotLayer.Seat(seats, shown);
            // The seat's state in the title: no extra row.
            string state = session?.Overlays.LocalServerWorld() == null ? "needs a local server"
                : shown == 0 ? "no current slot"
                : bot == null ? FormattableString.Invariant($"slot {shown}: no bot")
                : bot.FailedThinks > 0
                    ? FormattableString.Invariant($"slot {shown}: {bot.Package.Id}/{bot.Seat.Type}, {bot.FailedThinks} failed")
                    : FormattableString.Invariant($"slot {shown}: {bot.Package.Id}/{bot.Seat.Type}");
            windowHeader.Title = $"{BotTitle} — {state}";
            return seats;
        }

        // The shown seat's recorded history, or null with a row saying why.
        private C3Bot.C3BotTrace.Seat? History(C3Bot.C3BotSystem? seats)
        {
            C3Bot.C3BotTrace.Seat? seat = seats?.Trace.Of(session?.Overlays.ShownSeat ?? 0);
            if (seat == null) Row($"Nothing recorded yet: the seat is recorded while this window is open.");
            return seat;
        }

        // Newest first: each think's turn, time, memory, the events it was
        // handed and the commands it sent.
        private void TurnsTab(C3Bot.C3BotSystem? seats)
        {
            if (detailText != null) detailText.text = string.Empty;
            if (History(seats) is not { } seat) return;
            foreach (C3Bot.C3BotTrace.Think think in seat.Thinks.Reverse())
                Row($"{think.Turn}", $"{think.Seconds * 1000:F1}", $"{think.StateBytes / (1024.0 * 1024.0):F2} MiB", $"{think.Events}",
                    $"{Sent(think.Orders)}");
            if (detailText == null || seat.Thinks.Count == 0) return;
            C3Bot.C3BotTrace.Think shown = seat.Thinks.Last();
            if (ulong.TryParse(selectedKey, NumberStyles.None, CultureInfo.InvariantCulture, out ulong picked))
                foreach (C3Bot.C3BotTrace.Think think in seat.Thinks)
                    if (think.Turn == picked) shown = think;
            detailText.text = Detail(seat, shown);
        }

        // Everything the think did: what it took, each command it sent with
        // its refusal if any, the events it was handed and its log lines.
        private static string Detail(C3Bot.C3BotTrace.Seat seat, in C3Bot.C3BotTrace.Think think)
        {
            ulong turn = think.Turn;
            System.Text.StringBuilder text = new();
            text.AppendLine(FormattableString.Invariant(
                $"Turn {turn}: think {think.Seconds * 1000:F1} ms, {think.StateBytes / (1024.0 * 1024.0):F2} MiB, {think.Events} events handed"));
            text.AppendLine();
            text.AppendLine(FormattableString.Invariant($"Sent ({think.Orders.Length})"));
            foreach (C3Bot.C3BotOrder order in think.Orders)
            {
                text.Append(FormattableString.Invariant($"#{order.Number} {Command(order)}"));
                foreach ((ulong _, C3Bot.EventRow row) in seat.Events)
                    if (row.Kind == C3Bot.C3BotEventKind.Refused && row.Id == order.Number)
                        text.Append(" — refused: ").Append(Refusal(row));
                text.AppendLine();
            }

            text.AppendLine();
            text.AppendLine("Events handed");
            foreach ((ulong at, C3Bot.EventRow row) in seat.Events)
                if (at == turn) text.AppendLine($"{row.Kind}: {Detail(row)}");
            text.AppendLine();
            text.AppendLine("Log");
            foreach (C3BotLogRow line in seat.Logs)
                if (line.Turn == turn) text.AppendLine(line.Error ? "error: " + line.Text : line.Text);
            return text.ToString().TrimEnd();
        }

        // A command whole: its kind, then each of its fields; an array by
        // its length, or its items when there are few.
        private static string Command(C3Bot.C3BotOrder order)
        {
            if (order.Shore != 0) return FormattableString.Invariant($"Land at shore {order.Shore}: {order.Units.Length} ferries");
            if (order.Patch != 0) return FormattableString.Invariant($"Gather at patch {order.Patch}: {order.Units.Length} units");
            if (order.Payload is not { } payload) return "nothing";
            List<string> parts = new();
            const System.Reflection.BindingFlags members = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
            foreach (System.Reflection.PropertyInfo property in payload.GetType().GetProperties(members))
                if (property.GetIndexParameters().Length == 0)
                    parts.Add(property.Name + " " + Value(property.GetValue(payload)));
            foreach (System.Reflection.FieldInfo field in payload.GetType().GetFields(members))
                parts.Add(field.Name + " " + Value(field.GetValue(payload)));
            return $"{Describe(order).Split(',')[0]}: {string.Join(", ", parts)}";
        }

        private static string Value(object? value) => value switch
        {
            null => "-",
            Unity.Mathematics.float2 point => FormattableString.Invariant($"({point.x:F1}, {point.y:F1})"),
            Array items when items.Length > 4 => FormattableString.Invariant($"{items.Length} items"),
            Array items => "[" + string.Join(", ", items.Cast<object?>().Select(Value)) + "]",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "-"
        };

        // Newest first: every event the seat's thinks were handed.
        private void EventsTab(C3Bot.C3BotSystem? seats)
        {
            if (History(seats) is not { } seat) return;
            foreach ((ulong turn, C3Bot.EventRow row) in seat.Events.Reverse())
                Row($"{turn}", $"{row.Kind}", $"{Detail(row)}");
        }

        // Newest first: the seat's log lines and why its calls failed.
        private void LogsTab(C3Bot.C3BotSystem? seats)
        {
            if (History(seats) is not { } seat) return;
            foreach (C3BotLogRow line in seat.Logs.Reverse())
                Row($"{line.Turn}", $"{(line.Error ? "error: " : string.Empty)}{Line(line.Text)}");
        }

        private static string Sent(C3Bot.C3BotOrder[] orders)
        {
            if (orders.Length == 0) return "-";
            const int listed = 3;
            string sent = string.Join("; ", orders.Take(listed).Select(Describe));
            return orders.Length > listed ? FormattableString.Invariant($"{orders.Length}: {sent}; ...") : sent;
        }

        private static string Detail(in C3Bot.EventRow row) => row.Kind switch
        {
            C3Bot.C3BotEventKind.Refused => FormattableString.Invariant($"#{row.Id}: {Refusal(row)}"),
            C3Bot.C3BotEventKind.OrderFailed => FormattableString.Invariant(
                $"unit {row.Id}: {(C3UnitOrderKind)row.Other}, {(C3Bot.C3BotOrderFailure)row.Reason}"),
            C3Bot.C3BotEventKind.Idle or C3Bot.C3BotEventKind.OrderFinished => FormattableString.Invariant(
                $"unit {row.Id}: {(C3UnitOrderKind)row.Other}"),
            _ => FormattableString.Invariant($"id {row.Id}, slot {row.Slot}, at {row.X:F0} {row.Z:F0}")
        };

        // The current slot, then each seat; the select's choices change only
        // with them, so an open popup keeps them. The pick is the overlays'
        // own (C3DebugOverlays.BotSeat), shared with the bot layers.
        private void SeatChoices(C3Bot.C3BotSystem? bots)
        {
            if (botSeat == null || session == null) return;
            uint current = session.Overlays.CurrentSlot();
            List<string> choices = new()
            {
                current == 0 ? "Current slot (none)" : FormattableString.Invariant($"Current slot ({current})")
            };
            botSlots.Clear();
            botSlots.Add(0);
            if (bots != null)
                foreach (C3Bot.C3LuaBot bot in bots.Bots)
                {
                    botSlots.Add(bot.Slot);
                    choices.Add(FormattableString.Invariant($"Slot {bot.Slot}: {bot.Package.Id}/{bot.Seat.Type}"));
                }

            if (!choices.SequenceEqual(botSeat.choices)) botSeat.choices = choices;
            int at = botSlots.IndexOf(session.Overlays.BotSeat);
            botSeat.SetValueWithoutNotify(choices[at >= 0 ? at : 0]);
        }

        private static string Line(string text)
        {
            int end = text.IndexOf('\n');
            string first = end >= 0 ? text[..end] : text;
            return first.Length > 160 ? first[..160] + "..." : first;
        }

        private static string Describe(C3Bot.C3BotOrder order)
        {
            if (order.Shore != 0) return FormattableString.Invariant($"land at shore {order.Shore}, {order.Units.Length} ferries");
            if (order.Patch != 0) return FormattableString.Invariant($"gather at patch {order.Patch}, {order.Units.Length} units");
            string kind = order.Payload?.GetType().Name ?? "nothing";
            if (kind.StartsWith("C3", StringComparison.Ordinal)) kind = kind[2..];
            if (kind.EndsWith("Command", StringComparison.Ordinal)) kind = kind[..^"Command".Length];
            return order.Units.Length > 0 ? FormattableString.Invariant($"{kind}, {order.Units.Length} units") : kind;
        }

        private static string Refusal(in C3Bot.EventRow row)
        {
            C3Bot.C3BotRefusal why = (C3Bot.C3BotRefusal)row.Reason;
            return why switch
            {
                C3Bot.C3BotRefusal.Admission => $"{why}: {(C3CommandRejectReason)row.Other}",
                C3Bot.C3BotRefusal.Economy => $"{why}: {(C3EconomyBlockReason)row.Other}",
                _ => why.ToString()
            };
        }

        private static string Role(World world) =>
            (world.Flags & WorldFlags.GameServer) == WorldFlags.GameServer ? "server"
            : (world.Flags & WorldFlags.GameClient) == WorldFlags.GameClient ? "client"
            : world.Name.Replace(' ', '-');

        private static long Recorded(ProfilerRecorder recorder) => recorder.Valid ? recorder.LastValue : 0;

        private void Row(params FormattableString[] cells)
        {
            string[] row = new string[cells.Length];
            for (int index = 0; index < cells.Length; index++) row[index] = cells[index].ToString(CultureInfo.InvariantCulture);
            rows.Add(row);
        }
    }
}
