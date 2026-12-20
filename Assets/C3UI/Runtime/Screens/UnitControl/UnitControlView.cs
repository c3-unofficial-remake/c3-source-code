// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Runtime;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

namespace C3UI.Screens.UnitControl
{
    [ExecuteAlways]
    [DefaultExecutionOrder(-100)]
    [DisallowMultipleComponent]
    public sealed class UnitControlView : MonoBehaviour
    {
        private const string PanelSettingsResource = "C3HudPanelSettings";

        [SerializeField] private UIDocument? document;
        [SerializeField] private ThemeStyleSheet? themeStyleSheet;
        [SerializeField] private string? gameRoot;
        [SerializeField, HideInInspector] private PanelSettings?
            generatedPanelSettings;
        [SerializeField, HideInInspector] private Texture2D[]?
            generatedTextures;

        [NonSerialized] private C3Process? process;
        // The session whose interface the HUD joins; none outside one.
        [NonSerialized] private C3Session? session;
        [NonSerialized] private C3UiText? text;
        [NonSerialized] private C3UiAssetProvider? assetProvider;
        [NonSerialized] private C3Runtime.C3AddonSet addons = C3Runtime.C3AddonSet.Empty;
        [NonSerialized] private UnitControlActions? actions;
        [NonSerialized] internal UnitControlState state =
            UnitControlState.Empty();
        [NonSerialized] internal UnitControlPresenter? presenter;
        [NonSerialized] private C3MinimapState? minimapState;
        [NonSerialized] private C3ResourceIconState? resourceIconState;
        [NonSerialized] private C3ResourceIconsElement? resourceIcons;
        [NonSerialized] internal C3HudLayout? hud;
        [NonSerialized] private IReadOnlyList<(string Name, bool Joined)>? waitingPlayers;
        [NonSerialized] private string? pauseTitle;
        [NonSerialized] private double? pauseResumesAt;
        [NonSerialized] private string? pauseHint;
        [NonSerialized] private int commandClearedFrame = -1;
        [NonSerialized] private bool minimapHidden;
        [NonSerialized] private VisualElement? overlay;
        [NonSerialized] private VisualElement? worldMarkers;
        [NonSerialized] private VisualElement? pingMarkers;
        [NonSerialized] private readonly List<VisualElement> windows = new();
        [NonSerialized] private VisualElement? backdrop;
        [NonSerialized] private string? badge;
        [NonSerialized] private bool hudHidden;
        [NonSerialized] private readonly List<Keyboard> textKeyboards = new();
        [NonSerialized] private bool slashTyped;
        [NonSerialized] private IReadOnlyList<C3HudFormation> formations = Array.Empty<C3HudFormation>();
        [NonSerialized] private IReadOnlyList<C3HudControlGroup?> controlGroups = Array.Empty<C3HudControlGroup?>();
        [NonSerialized] private bool controlGroupsShown = true;
        [NonSerialized] private bool squadsShown = true;
        [NonSerialized] private bool formationsExpanded;
        [NonSerialized] private bool controlGroupsExpanded;
        [NonSerialized] private IReadOnlyList<C3HudPlanItem> plans = Array.Empty<C3HudPlanItem>();
        [NonSerialized] private bool plansExpanded = true;
        [NonSerialized] private char chatOpeningCharacter;
        [NonSerialized] private int chatOpenedFrame = -1;

        public event Action? InterfaceCancelled;
        public event Action? ConstructionPlaced;
        public event Action? MoveOrdered;
        public event Action<C3World.PlayerSlotId>? EditorOwnerRequested;
        // The editor's selected objects, by id, for its Inspector window.
        public Func<IReadOnlyCollection<ulong>>? EditorSelection { get; set; }
        // The sides whose starts the editor has selected.
        public Func<IReadOnlyCollection<C3World.PlayerSlotId>>? EditorStartSelection { get; set; }
        internal void ChangeEditorSelectionOwner(C3World.PlayerSlotId owner) => EditorOwnerRequested?.Invoke(owner);
        public event Action<C3World.PlayerSlotId>? EditorStartRequested;
        internal void ShowEditorStart(C3World.PlayerSlotId side) => EditorStartRequested?.Invoke(side);
        // Delete, Cut, Copy, Paste or Duplicate from the editor's menu, as its key does.
        public event Action<UnityEngine.InputSystem.Key>? EditorEditRequested;
        // The ground under the pointer, while the editor's tools have it.
        public Func<Vector3?>? EditorPointer { get; set; }
        // The menu bar's strip (C3CheatsBar), which the HUD keeps clear (C3HudLayout.TopInset).
        public void ReserveTop(float height)
        {
            if (hud != null) hud.TopInset = height;
        }
        internal void EditEditorSelection(UnityEngine.InputSystem.Key key) => EditorEditRequested?.Invoke(key);
        // Edit > Mirror selection: the axis, and whether the originals stay.
        public event Action<C3World.C3MirrorMode, bool>? EditorMirrorRequested;
        internal void MirrorEditorSelection(C3World.C3MirrorMode axis, bool copy) => EditorMirrorRequested?.Invoke(axis, copy);

        internal UnitControlState State => state;

        // The session whose interface the HUD joins; none outside one. A test
        // that builds the HUD itself sets it.
        public C3Session? Session
        {
            get => session;
            internal set => session = value;
        }

        // The HUD's text: its session's, or its host's own outside one. A test
        // that builds the HUD itself sets it or the session.
        internal C3UiText Text
        {
            get => text ?? session?.Text ?? throw new InvalidOperationException("UnitControlView is not initialized.");
            set => text = value;
        }

        public void Initialize(
            C3Process targetProcess,
            C3Session? targetSession,
            C3UiText targetText,
            UIDocument targetDocument,
            string sourceGameRoot,
            ThemeStyleSheet sourceThemeStyleSheet)
        {
            document = targetDocument;
            gameRoot = sourceGameRoot;
            process = targetProcess;
            session = targetSession;
            text = targetText;
            targetText.Configure(sourceGameRoot);
            themeStyleSheet = sourceThemeStyleSheet;
            if (isActiveAndEnabled)
            {
                Build();
            }
        }

        public void SetActions(UnitControlActions targetActions)
        {
            actions = targetActions;
            presenter?.SetActions(actions);
        }

        internal void SetAddons(C3Runtime.C3AddonSet roots)
        {
            addons = roots;
            if (isActiveAndEnabled && document != null && !string.IsNullOrWhiteSpace(gameRoot)) Build();
        }

        public void Apply(UnitControlState nextState)
        {
            state = nextState;
            if (presenter == null)
            {
                return;
            }

            presenter.Apply(state);
            CaptureGeneratedTextures();
        }

        // A state that differs from the shown one in its resources alone.
        public void ApplyResources(UnitControlState nextState)
        {
            state = nextState;
            presenter?.ApplyResources(state);
        }

        // Every frame while a reloading type is shown; restyles one element.
        public void ApplyReload(float fraction) => presenter?.ApplyReload(fraction);

        public void ApplyCommandProgress(int command, float fraction) => presenter?.ApplyCommandProgress(command, fraction);

        public C3MinimapState? Minimap => minimapState;
        public C3UiPointerTarget? PointerTarget(Vector2 screenPosition) => presenter?.PointerTarget(screenPosition);
        public Vector2? PanelPoint(C3UiPointerTarget target) => presenter?.PanelPoint(target);

        public void ConfigureMinimap(C3MinimapState state)
        {
            minimapState = state;
            presenter?.ConfigureMinimap(state);
        }

        // The deposit icons sit under the rest of the HUD.
        // An alarm lens at a world X/Z point (C3MatchNotices).
        public void RaiseMinimapAlarm(Vector2 worldPosition) => minimapState?.RaiseAlarm(worldPosition);

        // The pings shown now (C3MatchNotices).
        public void ShowMinimapPings(System.Collections.Generic.IReadOnlyList<C3MinimapPing> pings) =>
            minimapState?.ShowPings(pings);

        internal void ResetTimeline() => hud?.Notifications.Clear();

        // As in the original, Alt+M hides and shows the minimap.
        public void ToggleMinimap()
        {
            minimapHidden = !minimapHidden;
            ApplyMinimapVisibility();
        }

        public void ToggleHud()
        {
            hudHidden = !hudHidden;
            if (hudHidden) hud?.Chat.Dismiss();
            ApplyHudVisibility();
        }

        public bool HudHidden => hudHidden;

        // A colour over the whole screen, HUD included, that takes no input:
        // a client script's fade. Clear or transparent removes it.
        public void SetFade(Color color)
        {
            fade ??= new VisualElement
            {
                name = "screen-fade", pickingMode = PickingMode.Ignore,
                style = { position = Position.Absolute, left = 0, top = 0, right = 0, bottom = 0 }
            };
            fade.style.backgroundColor = color;
            if (color.a <= 0f || !ShowOverScreen(fade)) fade.RemoveFromHierarchy();
        }
        private VisualElement? fade;

        // What a client script lays over the whole screen, HUD included,
        // taking no input, bottom to top: its image, fade, caption and
        // cursor. Scripts reach the screen through it alone, so the HUD's
        // own layout is no part of their contract.
        [C3ProcessShared("constant table")]
        private static readonly string[] OverScreenOrder = { "screen-image", "screen-fade", "screen-caption", "screen-cursor" };
        private VisualElement? overScreen;

        // Lays an element named in OverScreenOrder over the screen; false
        // while this view shows no HUD.
        public bool ShowOverScreen(VisualElement element)
        {
            if (hud?.parent is not { } root) return false;
            overScreen ??= new VisualElement
            {
                name = "screen-over", pickingMode = PickingMode.Ignore,
                style = { position = Position.Absolute, left = 0, top = 0, right = 0, bottom = 0 }
            };
            if (overScreen.parent != root || root.IndexOf(overScreen) != root.childCount - 1) root.Add(overScreen);
            if (element.parent == overScreen) return true;
            int rank = Array.IndexOf(OverScreenOrder, element.name);
            int at = 0;
            while (at < overScreen.childCount && Array.IndexOf(OverScreenOrder, overScreen[at].name) < rank) at++;
            overScreen.Insert(at, element);
            return true;
        }

        private void ApplyHudVisibility()
        {
            DisplayStyle display = hudHidden ? DisplayStyle.None : DisplayStyle.Flex;
            if (hud != null) hud.style.display = display;
            if (resourceIcons != null) resourceIcons.style.display = hudHidden || markersHidden ? DisplayStyle.None : DisplayStyle.Flex;
        }

        // Photo mode's Markers off: the deposit icons hide with the HUD shown.
        public bool MarkersHidden
        {
            get => markersHidden;
            set
            {
                markersHidden = value;
                ApplyHudVisibility();
            }
        }
        private bool markersHidden;

        private void ApplyMinimapVisibility()
        {
            if (hud != null) hud.Minimap.style.display = minimapHidden ? DisplayStyle.None : DisplayStyle.Flex;
        }

        public void ConfigureResourceIcons(C3ResourceIconState state)
        {
            resourceIconState = state;
            VisualElement? root = hud?.parent;
            if (root != null && process != null && assetProvider != null) AddResourceIcons(root, state, process, assetProvider);
        }

        // The mine counts the world's resource icons show, in icon order.
        internal IEnumerable<string> MineCountTexts() =>
            resourceIcons?.CountTexts() ?? Array.Empty<string>();

        // The building and transport badges as text, in badge order.
        internal IEnumerable<string> StatusBadgeTexts() =>
            resourceIcons?.BadgeTexts() ?? Array.Empty<string>();

        internal IEnumerable<(string Text, Rect Box)> StatusBadgeBoxes(float pixelWidth, float pixelHeight) =>
            resourceIcons?.BadgeBoxes(pixelWidth, pixelHeight) ?? Array.Empty<(string, Rect)>();

        internal IEnumerable<(string Text, Vector2 Point)> StatusBadgeScreenPoints(float pixelWidth, float pixelHeight) =>
            resourceIcons?.BadgeScreenPoints(pixelWidth, pixelHeight) ?? Array.Empty<(string, Vector2)>();

        internal IEnumerable<string> MissingMineCountArt() =>
            resourceIcons?.MissingCountArt() ?? Array.Empty<string>();

        // The presentation that owned the icons is gone.
        public void ClearResourceIcons(C3ResourceIconState state)
        {
            if (resourceIconState != state) return;
            resourceIconState = null;
            resourceIcons?.RemoveFromHierarchy();
            resourceIcons?.Dispose();
            resourceIcons = null;
        }

        private void AddResourceIcons(VisualElement root, C3ResourceIconState state, C3Process process, C3UiAssetProvider assets)
        {
            resourceIcons?.RemoveFromHierarchy();
            resourceIcons?.Dispose();
            resourceIcons = new C3ResourceIconsElement(state, process.UiScale, assets);
            root.Insert(0, resourceIcons);
            ApplyHudVisibility();
        }

        public void ApplyStatus(HudStatusState status) => presenter?.ApplyStatus(status);

        public void ShowGameSeconds(int seconds) => presenter?.ShowGameSeconds(seconds);

        public void ShowEconomy(bool visible, bool side = true) => presenter?.ShowEconomy(visible, side);

        // The local player's formations; kept for a HUD rebuilt meanwhile.
        public void ApplyFormations(IReadOnlyList<C3HudFormation> next)
        {
            formations = next;
            hud?.Formations.Show(next);
        }

        public IReadOnlyList<C3HudFormation> Formations => formations;

        // The control groups by number; kept for a HUD rebuilt meanwhile.
        public void ApplyControlGroups(IReadOnlyList<C3HudControlGroup?> next, bool shown)
        {
            controlGroups = next;
            controlGroupsShown = shown;
            ShowControlGroups();
        }

        public IReadOnlyList<C3HudControlGroup?> ControlGroups => controlGroups;

        // The Show squads setting; kept for a HUD rebuilt meanwhile.
        public void ShowSquads(bool shown)
        {
            squadsShown = shown;
            if (hud != null) hud.Formations.Available = shown;
        }

        private void ShowControlGroups()
        {
            if (hud == null) return;
            hud.ControlGroups.Available = controlGroupsShown;
            hud.ControlGroups.Show(controlGroups);
        }
        // The plan queue as shown; kept for a HUD rebuilt meanwhile.
        public void ApplyPlans(IReadOnlyList<C3HudPlanItem> next)
        {
            plans = next;
            hud?.Plans.Show(next);
        }

        public IReadOnlyList<C3HudPlanItem> Plans => plans;

        // The formation slot under the pointer, or 0.
        public ulong HoveredFormation => hud?.Formations.Hovered ?? 0;

        // An open chat blocks only its own rectangle; the keyboard is its
        // while focused.
        public bool IsWorldInputBlocked(Vector2 screenPosition) =>
            IsPointerOverInterface(screenPosition) || WorldPointerTaken?.Invoke(screenPosition) == true;

        // A menu, a modal or the interface under the point, without the tools over the world.
        public bool IsPointerOverInterface(Vector2 screenPosition) =>
            IsPointerInputBlocked || session?.Ui.Pointer.IsOverInterface(screenPosition) == true;

        // A tool over the world takes the pointer at this screen point, as
        // the replay's camera gizmo does under the pointer and while dragged.
        public Func<Vector2, bool>? WorldPointerTaken { get; set; }

        public bool ActivateShortcut(string shortcut) => presenter?.ActivateShortcut(shortcut) == true;
        public bool ActivateHotkeys() => presenter?.ActivateHotkeys() == true;

        private bool hasPlacementTool;
        public bool HasPlacementTool
        {
            get => hasPlacementTool;
            set
            {
                if (hasPlacementTool && !value) commandClearedFrame = Time.frameCount;
                hasPlacementTool = value;
            }
        }
        public bool HasSelectedCommand => HasPlacementTool || presenter?.HasSelectedCommand == true;
        // The armed command's identity; empty when none is.
        public string SelectedCommandId => presenter?.SelectedCommandId ?? string.Empty;
        // Escape under every open layer (C3Layers), as in the original: an
        // order mode or placement cancels, else the selection clears. An open
        // chat is a layer above and closes first. False when the press goes
        // on to unpause.
        public bool HandleEscape()
        {
            if (IsKeyboardInputBlocked) return true;
            // A minimap line being drawn ends unsent first.
            if (presenter?.CancelSketch() == true) return true;
            return actions?.CancelOnEscape() == true;
        }

        public bool IsSelectionInputBlocked(Vector2 screenPosition)
        {
            return IsPointerInputBlocked || session?.Ui.Pointer.IsOverInterface(screenPosition) == true ||
                WorldPointerTaken?.Invoke(screenPosition) == true || HasSelectedCommand ||
                Time.frameCount <= commandClearedFrame || actions?.PingHeld == true;
        }

        public void SetSelectedCommand(string commandId)
        {
            // Only clearing a selected command swallows this frame's click:
            // the command controller also clears every frame while it has no
            // countries to command (spectators, replays).
            if (string.IsNullOrEmpty(commandId) && HasSelectedCommand)
            {
                commandClearedFrame = Time.frameCount;
            }

            presenter?.SelectCommand(commandId);
        }

        public void NotifyConstructionPlaced() => ConstructionPlaced?.Invoke();

        public void NotifyMoveOrdered() => MoveOrdered?.Invoke();

        // A followed replay player's armed command, lit as theirs was.
        public void ShowFollowedCommand(string commandId) => presenter?.ShowFollowedCommand(commandId);
        // The part of the map the HUD minimap shows, from its left and bottom
        // edge: the viewer's own, and another player's followed in its place.
        public Rect MinimapView => presenter?.MinimapView ?? new Rect(0f, 0f, 1f, 1f);
        public void FollowMinimap(Rect? view) => presenter?.FollowMinimap(view);

        public void NotifyInterfaceCancelled() => InterfaceCancelled?.Invoke();

        public void RequestGameMenu() => actions?.OpenGameMenu();

        private void OnEnable()
        {
            foreach (InputDevice device in InputSystem.devices) ListenForText(device);
            InputSystem.onDeviceChange += OnDeviceChange;
            InputSystem.onAfterUpdate += ReleaseChatOnWorldPress;
            if (document != null &&
                !string.IsNullOrWhiteSpace(gameRoot))
            {
                Build();
            }
        }

        private void OnDestroy()
        {
            Dispose();
        }

        private void OnDisable()
        {
            InputSystem.onDeviceChange -= OnDeviceChange;
            InputSystem.onAfterUpdate -= ReleaseChatOnWorldPress;
            foreach (Keyboard keyboard in textKeyboards) keyboard.onTextInput -= OnTextInput;
            textKeyboards.Clear();
            ReleaseGeneratedResources();
        }

        // "/" is a character, not a key: layouts put it on different keys.
        private void ListenForText(InputDevice device)
        {
            if (device is not Keyboard keyboard || textKeyboards.Contains(keyboard)) return;
            keyboard.onTextInput += OnTextInput;
            textKeyboards.Add(keyboard);
        }

        private void OnDeviceChange(InputDevice device, InputDeviceChange change)
        {
            if (change == InputDeviceChange.Added) ListenForText(device);
            else if (change == InputDeviceChange.Removed && device is Keyboard keyboard && textKeyboards.Remove(keyboard))
                keyboard.onTextInput -= OnTextInput;
        }

        // A slash typed into a menu, the loading screen or any focused text
        // field is that field's; only a free keyboard opens the chat.
        private void OnTextInput(char character)
        {
            if (character != '/' || IsPointerInputBlocked || TextFieldHasFocus()) return;
            slashTyped = true;
        }

        // Rare (only on a typed slash), so every document's focus is checked;
        // the HUD's own document is a hidden object FindObjectsByType skips.
        private static bool TextFieldHasFocus()
        {
            foreach (UIDocument document in Resources.FindObjectsOfTypeAll<UIDocument>())
            {
                if (document.rootVisualElement?.panel?.focusController?.focusedElement is VisualElement focused &&
                    (focused is TextField || focused.GetFirstAncestorOfType<TextField>() != null || C3Select.ListHasFocus(focused)))
                    return true;
            }
            return false;
        }

        public void Dispose()
        {
            ReleaseGeneratedResources();
        }

        public bool IsKeyboardInputBlocked => IsTypingBlocked || PhotoMode || CamerasFlying;

        // The replay's Cameras window (C3CamerasMode) flies the view with
        // the keys while it is open: the game's own camera keys and hotkeys rest.
        public bool CamerasFlying { get; set; }

        // The game menu is open over the match: the world dims
        // under the HUD and the chat stays shown to read and type in.
        public bool GameMenuOpen
        {
            set
            {
                gameMenuOpen = value;
                hud?.Menu.EnableInClassList("c3-game-menu-open", value);
                if (hud == null) return;
                hud.Backdrop = gameMenuOpen || statisticsOpen;
                hud.Chat.HeldOpen = value && !hudHidden;
                hud.Notifications.FeedHidden = value;
            }
        }

        private bool gameMenuOpen;

        // Statistics is open over the match: the world dims as
        // under the game menu, the HUD stays under the window, and the chat
        // works as in the match from its layer over the window (ChatLayer).
        public bool StatisticsOpen
        {
            set
            {
                statisticsOpen = value;
                if (hud != null) hud.Backdrop = gameMenuOpen || statisticsOpen;
            }
        }

        private bool statisticsOpen;

        // The chat's layer for a window over the match to show above itself;
        // none while the HUD is hidden.
        public VisualElement? ChatLayer => hud == null || hudHidden ? null : hud.ChatLayer;

        // Where the game menu lays out on the panel: under the menu button
        // and the resource bar, at the HUD's scale; null while the HUD is
        // hidden.
        public (Rect MenuButton, Rect Resources, float Scale)? GameMenuAnchors =>
            hud == null || hudHidden ? null : (hud.Menu.worldBound, hud.ResourcesPanel.worldBound, hud.CanvasScale);

        // Who is in the match, for the players overlay while its key is held; none outside a match with players.
        public Func<IReadOnlyList<C3UI.Controls.Hud.C3HudPlayersOverlay.Row>>? PlayersSource { get; set; }
        private double playersShownAt;
        private bool playersHeld;

        // Held, its key shows the overlay, unless a menu, the chat or a
        // layer holding the keyboard takes the key first (C3Layers).
        // Tab is the players overlay's while nothing over the HUD holds the
        // keyboard: the panel's own navigation would walk the
        // HUD's controls into the chat and hide the overlay.
        private void KeepTab(NavigationMoveEvent evt)
        {
            if (evt.direction is not (NavigationMoveEvent.Direction.Next or NavigationMoveEvent.Direction.Previous) ||
                hud == null || hud.Chat.TakesText || session?.Ui.Layers.HoldsFocus(hud.panel) == true) return;
            evt.StopPropagation();
            hud.panel?.focusController?.IgnoreEvent(evt);
        }

        private void UpdatePlayersOverlay()
        {
            if (hud == null) return;
            bool held = !hudHidden && PlayersSource != null && !IsKeyboardInputBlocked && Keyboard.current is { } keyboard &&
                process?.Hotkeys.HeldThroughCommands("interface:players", keyboard) == true &&
                session?.Ui.Layers.HoldsFocus(hud.panel) != true;
            if (!held)
            {
                if (playersHeld) hud.PlayersOverlay.Hide();
                playersHeld = false;
                return;
            }
            // Countdowns tick while it shows.
            if (playersHeld && Time.realtimeSinceStartupAsDouble - playersShownAt < 0.25) return;
            playersHeld = true;
            playersShownAt = Time.realtimeSinceStartupAsDouble;
            hud.PlayersOverlay.Show(PlayersSource!());
        }

        // The open chat's place on the panel, which the game menu leaves to
        // the HUD under it.
        public Rect ChatBounds => hud is { Chat: { IsOpen: true } chat } && !hudHidden ? chat.worldBound : Rect.zero;

        // A menu, the chat or a text field has the keyboard.
        public bool IsTypingBlocked => IsPointerInputBlocked || hud?.Chat.TakesText == true || HudTakesText;

        // Photo mode (C3PhotoMode) takes the keyboard from the game and the
        // chat, and hides the pause paper, while it is on.
        public bool PhotoMode
        {
            get => photoMode;
            set
            {
                photoMode = value;
                ApplyWaitingPlayers();
            }
        }
        private bool photoMode;

        // A scenario holds the screen: its pauses are its own, with no pause paper.
        public bool PausePaperHidden
        {
            get => pausePaperHidden;
            set
            {
                pausePaperHidden = value;
                ApplyWaitingPlayers();
            }
        }

        private bool pausePaperHidden;

        // Photo mode's shot, as fractions of the screen from its top left:
        // the HUD fits inside it and the screen around it darkens. Null for
        // the whole screen. Kept for a HUD rebuilt meanwhile.
        public Rect? PhotoFrame
        {
            set
            {
                photoFrame = value;
                ApplyPhotoFrame();
            }
        }
        private Rect? photoFrame;
        private readonly VisualElement?[] photoBands = new VisualElement?[4];

        private void ApplyPhotoFrame()
        {
            if (hud == null) return;
            Rect frame = photoFrame ?? new Rect(0, 0, 1, 1);
            hud.style.left = Length.Percent(100 * frame.xMin);
            hud.style.top = Length.Percent(100 * frame.yMin);
            hud.style.right = Length.Percent(100 * (1 - frame.xMax));
            hud.style.bottom = Length.Percent(100 * (1 - frame.yMax));
            // Left and right run the full height; top and bottom span the frame's width.
            (float Left, float Top, float Width, float Height)[] bands =
            {
                (0, 0, frame.xMin, 1), (frame.xMax, 0, 1 - frame.xMax, 1),
                (frame.xMin, 0, frame.width, frame.yMin), (frame.xMin, frame.yMax, frame.width, 1 - frame.yMax)
            };
            for (int index = 0; index < bands.Length; index++)
            {
                VisualElement band = photoBands[index] ??= new VisualElement
                {
                    pickingMode = PickingMode.Ignore,
                    style = { position = Position.Absolute, backgroundColor = new Color(0f, 0f, 0f, 0.6f) }
                };
                if (photoFrame == null || hud.parent == null)
                {
                    band.RemoveFromHierarchy();
                    continue;
                }
                if (band.parent != hud.parent) hud.parent.Insert(hud.parent.IndexOf(hud), band);
                band.style.left = Length.Percent(100 * bands[index].Left);
                band.style.top = Length.Percent(100 * bands[index].Top);
                band.style.width = Length.Percent(100 * bands[index].Width);
                band.style.height = Length.Percent(100 * bands[index].Height);
            }
        }

        // A text field in a HUD window, such as a cheats stock box, or an open list has the keyboard.
        private bool HudTakesText => hud?.panel?.focusController?.focusedElement is VisualElement focused &&
            (focused is TextField || focused.GetFirstAncestorOfType<TextField>() != null || C3Select.ListHasFocus(focused));
        private bool IsPointerInputBlocked => session != null &&
            (session.Ui.IsMenuInputBlocked || session.Ui.IsLoadingScreenActive ||
             session.Ui.IsAnyModalOpen);

        // A press on the world hands the keyboard back from the chat. Right
        // after the input update, so no Update this frame sees the chat focused.
        private void ReleaseChatOnWorldPress()
        {
            if (InputState.currentUpdateType is InputUpdateType.Editor or InputUpdateType.BeforeRender) return;
            if (hud?.Chat.TakesText != true || Mouse.current is not { } mouse) return;
            if (!mouse.leftButton.wasPressedThisFrame && !mouse.rightButton.wasPressedThisFrame &&
                !mouse.middleButton.wasPressedThisFrame) return;
            if (session?.Ui.Pointer.IsOverInterface(mouse.position.ReadValue()) != true) hud.Chat.ReleaseFocus();
        }

        // template, text: what the current language says, asked again when it changes.
        public void AddChatPlayerEvent(string sender, Color? colour, Func<string> template) =>
            hud?.Chat.AddPlayerEvent(sender, colour, template);

        public void AddChatNotices(string text) => hud?.Chat.AddNotices(text);

        public void AddChatNotice(Func<string> text) => hud?.Chat.AddNotice(text);

        public void AddServerChat(Func<string> text) => hud?.Chat.AddServerMessage(text);

        public void AddChatMessage(string sender, Color? senderColour, string message, bool alliesOnly = false,
            string time = "", string timeTooltip = "", bool notify = false) =>
            hud?.Chat.AddMessage(sender, senderColour, message, alliesOnly, time, timeTooltip, notify);

        // Drops the players' and the server's lines, keeping notices and events.
        public void ClearChatMessages() => hud?.Chat.ClearMessages();

        internal C3HudChat? Chat => hud?.Chat;
        private readonly Dictionary<string, C3HudChat.ActionNotice> spectatorChatRequests = new();

        internal void ShowSpectatorChatRequests(IReadOnlyDictionary<string, string> requests, Action<string, bool> decide)
        {
            if (Chat is not { } chat) return;
            foreach (string id in spectatorChatRequests.Keys.ToArray())
            {
                if (requests.ContainsKey(id) && chat.Contains(spectatorChatRequests[id].Actions)) continue;
                spectatorChatRequests[id].Dismiss();
                spectatorChatRequests.Remove(id);
            }
            foreach ((string id, string nickname) in requests)
            {
                if (spectatorChatRequests.ContainsKey(id)) continue;
                string shown = process != null ? Text.StreamerNames.Display(nickname, process.Settings.Current) : nickname;
                string name = C3HudChat.PlayerMarkup(shown);
                string Line() => C3TextMarkup.Escape(Text.Key("ui.spectator.request.asks", "%name% wants to watch this match."))
                    .Replace("%name%", name);
                spectatorChatRequests.Add(id, chat.AddActionNotice(Line,
                    "deny-spectator", () => Text.Key("ui.spectator.request.deny", "Deny"), () => decide(id, false),
                    "allow-spectator", () => Text.Key("ui.spectator.request.allow", "Allow"), () => decide(id, true), notify: false));
            }
        }

        internal void ResolveSpectatorChatRequest(string id)
        {
            if (spectatorChatRequests.Remove(id, out C3HudChat.ActionNotice? notice)) notice.Resolve();
        }

        // Held under the notices until the host answers in the players
        // overlay, whose key each line names.
        public void ShowSpectatorRequests(System.Collections.Generic.IReadOnlyList<string> nicknames)
        {
            if (hud == null) return;
            string key = process?.Hotkeys.Hint("interface:players") ?? string.Empty;
            var lines = new string[nicknames.Count];
            for (int index = 0; index < lines.Length; index++)
            {
                string shownName = process != null
                    ? Text.StreamerNames.Display(nicknames[index], process.Settings.Current) : nicknames[index];
                lines[index] = (key.Length > 0
                    ? Text.Key("ui.spectator.request.status", "%name% wants to watch. Hold %key% to allow or deny.")
                        .Replace("%key%", key)
                    : Text.Key("ui.spectator.request.asks", "%name% wants to watch this match.")).Replace("%name%", shownName);
            }
            hud.Notifications.ShowRequests(lines);
        }

        public bool TryOwnMaker(UnitControlCommand command, out ulong maker, out Vector3 position)
        {
            maker = 0;
            position = default;
            return actions?.TryOwnMaker(command, out maker, out position) == true;
        }

        // With a place, the line takes clicks as an event's line does.
        public void NotifyPlayer(string name, Color colour, string template,
            C3UI.Controls.Hud.C3HudPlace? place = null) =>
            hud?.Notifications.AddNamed(name, colour, template, place);

        // Outlines the unit control's cell of this id, or the part of the HUD
        // of this ping topic, for a while, as a tutorial points at a button.
        public void Highlight(string target) => presenter?.Highlight(target);

        public void Notify(string text, C3World.C3NotificationKind kind, C3World.C3LogMessage message = C3World.C3LogMessage.None,
            ulong subjectEntityId = 0, C3UI.Controls.Hud.C3HudPlace? place = null) =>
            hud?.Notifications.Add(text, kind, message, subjectEntityId, place);

        public void ShowMatchEnd(string? text) => hud?.Notifications.ShowMatchEnd(text);

        public void ShowDropped(System.Collections.Generic.IReadOnlyList<string> lines) =>
            hud?.Notifications.ShowDropped(lines);

        public void ShowProgress(string? text) => hud?.Notifications.ShowProgress(text);

        // A replay's controls over the HUD, or null; kept for a HUD rebuilt
        // meanwhile.
        public void SetOverlay(VisualElement? element)
        {
            overlay?.RemoveFromHierarchy();
            overlay = element;
            if (overlay != null) hud?.Overlay.Add(overlay);
        }

        // Pings drawn over the world (C3PingOverlay) sit under every panel of
        // the HUD, including after a HUD rebuild.
        public void SetPingMarkers(VisualElement? element)
        {
            pingMarkers?.RemoveFromHierarchy();
            pingMarkers = element;
            if (pingMarkers != null) hud?.World.Add(pingMarkers);
        }

        // Passive world markers sit under the controls, including after a HUD rebuild.
        public void SetWorldMarkers(VisualElement? element)
        {
            worldMarkers?.RemoveFromHierarchy();
            worldMarkers = element;
            if (worldMarkers != null) hud?.Overlay.Insert(0, worldMarkers);
        }

        // Tool windows over the HUD: the cheats' panel and palette. Kept for
        // a HUD rebuilt meanwhile.
        // The window last pressed shows over the others.
        public void ShowWindow(VisualElement element)
        {
            C3Layers.RegisterWindow(element);
            windows.Add(element);
            hud?.Overlay.Add(element);
            // One opened while the view is the player's, such as photo mode
            // during a recording, waits with the others until it is not.
            if (asPlayed && !hiddenForPlayed.ContainsKey(element))
            {
                hiddenForPlayed[element] = element.style.display;
                element.style.display = DisplayStyle.None;
            }
        }

        public void HideWindow(VisualElement element)
        {
            windows.Remove(element);
            hiddenForPlayed.Remove(element);
            element.RemoveFromHierarchy();
        }

        // An element under the whole HUD, or null: a replay's last frame
        // while it seeks. Kept for a HUD rebuilt meanwhile.
        public void SetBackdrop(VisualElement? element)
        {
            backdrop?.RemoveFromHierarchy();
            backdrop = element;
            if (backdrop != null) hud?.parent?.Insert(0, backdrop);
        }

        // The strip at the top left naming what a replay plays; null hides it.
        public void SetBadge(string? text)
        {
            badge = text;
            hud?.ShowBadge(asPlayed ? null : text);
        }

        // A replay shown as its player saw it, for a video: no replay badge,
        // chat or build line. Kept for a HUD rebuilt meanwhile.
        public void ShowAsPlayed(bool shown)
        {
            if (shown && !asPlayed && hud?.panel?.focusController.focusedElement is VisualElement focused &&
                windows.Any(window => window == focused || window.Contains(focused)))
                focusedForPlayed = focused;
            asPlayed = shown;
            if (worldMarkers != null) worldMarkers.style.visibility = shown ? Visibility.Hidden : StyleKeyword.Null;
            hud?.ShowAsPlayed(shown);
            hud?.ShowBadge(shown ? null : badge);
            // No tool window is the player's: the editor's bar and windows,
            // the replay's, stay out of the view and come back as they were.
            if (shown)
            {
                foreach (VisualElement window in windows)
                {
                    if (window.resolvedStyle.display == DisplayStyle.None || hiddenForPlayed.ContainsKey(window)) continue;
                    hiddenForPlayed[window] = window.style.display;
                    window.style.display = DisplayStyle.None;
                }
                return;
            }
            foreach ((VisualElement window, StyleEnum<DisplayStyle> display) in hiddenForPlayed) window.style.display = display;
            hiddenForPlayed.Clear();
            // Hiding a window clears panel focus. Restore after the shown
            // windows have their layout, without choosing an opening control.
            if (focusedForPlayed is { } restore)
            {
                focusedForPlayed = null;
                restore.schedule.Execute(() =>
                {
                    if (restore.panel != null && restore.canGrabFocus) restore.Focus();
                });
            }
        }

        [NonSerialized] private readonly Dictionary<VisualElement, StyleEnum<DisplayStyle>> hiddenForPlayed = new();
        [NonSerialized] private VisualElement? focusedForPlayed;

        [NonSerialized] private bool asPlayed;
        public bool ShowingAsPlayed => asPlayed;

        public event Action? BadgeClicked;
        public event Action? RecordClicked;
        public event Action? CamerasClicked;
        public event Action<bool>? FreeCameraToggled;

        // The spectator menu's Free camera as the camera is, kept for a HUD rebuilt meanwhile.
        public void ShowFreeCamera(bool on)
        {
            if (on == freeCameraShown) return;
            freeCameraShown = on;
            hud?.SpectatorMenu.FreeCamera.SetValueWithoutNotify(on);
        }

        [NonSerialized] private bool freeCameraShown;
        public event Action? PlayersClicked;

        // Whether the spectator menu offers the recorder: a replay's.
        // Kept for a HUD rebuilt meanwhile.
        public void ShowRecordEntry(bool shown)
        {
            recordEntry = shown;
            hud?.SpectatorMenu.ShowRecord(shown);
        }

        [NonSerialized] private bool recordEntry;

        // The players a network match waits for, or null once it runs. Kept
        // for a HUD rebuilt meanwhile.
        public void ShowWaitingPlayers(IReadOnlyList<(string Name, bool Joined)>? players)
        {
            waitingPlayers = players;
            pauseTitle = null;
            ApplyWaitingPlayers();
        }

        // A paused network match: who paused it, or null for no paper, when
        // it resumes by itself (Time.realtimeSinceStartupAsDouble), and how
        // the player resumes it. Kept for a HUD rebuilt meanwhile.
        public void ShowPausePaper(string? title, double? resumesAt = null, string? hint = null)
        {
            waitingPlayers = null;
            pauseTitle = title;
            pauseResumesAt = resumesAt;
            pauseHint = hint;
            ApplyWaitingPlayers();
        }

        private void ApplyWaitingPlayers()
        {
            if (hud == null) return;
            if (pauseTitle != null && (photoMode || pausePaperHidden)) hud.WaitingPlayers.Hide();
            else if (pauseTitle != null) hud.WaitingPlayers.ShowPause(pauseTitle, pauseResumesAt, pauseHint);
            else if (waitingPlayers == null) hud.WaitingPlayers.Hide();
            else hud.WaitingPlayers.Show(waitingPlayers);
        }

        private void Update()
        {
            UpdateMouseLock();
            // Read before any early return, so a slash never waits for a later frame.
            bool slash = slashTyped;
            slashTyped = false;
            if (!Application.isPlaying || hud == null) return;
            UpdatePlayersOverlay();
            if (IsPointerInputBlocked)
            {
                // The chat the game menu leaves open sends on Enter; over
                // Statistics its key opens it as in the match, unless a field
                // or list there has the keyboard.
                if (Keyboard.current is not { } typing) return;
                if (hud.Chat.HasFocus && (typing.enterKey.wasPressedThisFrame || typing.numpadEnterKey.wasPressedThisFrame))
                    hud.Chat.Submit(typing.ctrlKey.isPressed);
                else if (statisticsOpen && !hudHidden && !hud.Chat.HasFocus && !TextFieldHasFocus() &&
                         process?.Hotkeys.Pressed("interface:chat", anyControl: true, anyShift: true) == true)
                    OpenChat(typing);
                return;
            }
            if (HudTakesText && !hud.Chat.TakesText || photoMode) return;
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null) return;
            if (!keyboard.shiftKey.isPressed) presenter?.CommitTypeSelection();
            if (keyboard.f6Key.wasPressedThisFrame)
                ToggleHud();
            else if (!hudHidden && (hud.Chat.TakesText
                ? (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame) &&
                    process?.Hotkeys.Pressed("interface:fullscreen") != true
                : process?.Hotkeys.Pressed("interface:chat", anyControl: true, anyShift: true) == true))
            {
                if (!hud.Chat.TakesText) OpenChat(keyboard);
                else HandleChatKey(KeyCode.Return, keyboard.ctrlKey.isPressed);
            }
            // An open chat types the slash itself.
            else if (!hudHidden && slash && !IsKeyboardInputBlocked)
                HandleChatKey(KeyCode.Slash);
            else if (!IsKeyboardInputBlocked && process?.Hotkeys.Pressed("interface:minimap") == true)
                ToggleMinimap();
        }

        // The chat key opens the chat; a printable key's text event, which can
        // arrive once the input has focus, must not type itself (OnKeyDown).
        private void OpenChat(Keyboard keyboard)
        {
            if (hud == null) return;
            chatOpenedFrame = Time.frameCount;
            chatOpeningCharacter = '\0';
            foreach (var key in keyboard.allKeys)
            {
                if (!key.wasPressedThisFrame || key.displayName is not { Length: 1 } name) continue;
                chatOpeningCharacter = name[0];
                break;
            }
            hud.HandleChatKey(KeyCode.Return, keyboard.ctrlKey.isPressed, actions?.CanChatToAllies == true);
        }

        private void UpdateMouseLock(bool release = false)
        {
            // Unity does not support cursor confinement on macOS.
#if !UNITY_STANDALONE_OSX && !UNITY_EDITOR_OSX
            // Batch proofs and editors must never confine the desktop cursor.
            if (Application.isEditor || Application.isBatchMode) return;
            CursorLockMode mode = !release && Application.isPlaying && Application.isFocused &&
                hud != null && !IsPointerInputBlocked && process?.Settings.Current.MouseLock == true
                ? CursorLockMode.Confined : CursorLockMode.None;
            if (UnityEngine.Cursor.lockState != mode) UnityEngine.Cursor.lockState = mode;
#endif
        }

        private void OnApplicationFocus(bool focused) => ApplicationFocusChanged(focused);

        internal void ApplicationFocusChanged(bool focused)
        {
            UpdateMouseLock(release: !focused);
            if (focused) return;
            presenter?.CancelTypeSelection();
            presenter?.CancelSketch();
        }

        private void OnKeyDown(KeyDownEvent evt)
        {
            if (HudTakesText && hud?.Chat.TakesText != true) return;
            // The printable shortcut's text event can arrive after it opened
            // and focused the input, as the opening slash does.
            if (chatOpeningCharacter != '\0' && evt.character != '\0' &&
                Time.frameCount - chatOpenedFrame <= 2)
            {
                char opening = chatOpeningCharacter;
                chatOpeningCharacter = '\0';
                if (char.ToUpperInvariant(evt.character) == char.ToUpperInvariant(opening))
                {
                    evt.StopImmediatePropagation();
                    return;
                }
            }
            // Enter's text event, which macOS delivers after the chat input
            // took focus: a single-line field hands its focus back to its root.
            if (evt.keyCode == KeyCode.None && evt.character is '\n' or '\r')
            {
                evt.StopImmediatePropagation();
                return;
            }

            // Update acts on Enter through the Input System, once; the panel's
            // copy of the key must not reach the chat input as well.
            if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                evt.StopImmediatePropagation();
        }

        private void HandleChatKey(KeyCode key, bool control = false)
        {
            if (hudHidden || hud == null || IsPointerInputBlocked) return;
            hud.HandleChatKey(key, control, actions?.CanChatToAllies == true);
        }

        internal VisualElement? SelectionRectangle => hud?.SelectionRectangle;
        internal C3UI.Controls.Hud.C3SelectionOutline? SelectionOutline => hud?.SelectionOutline;

        private void Build()
        {
            UIDocument? activeDocument = document;
            string? activeGameRoot = gameRoot;
            C3Process? activeProcess = process;
            C3UiText? activeText = text;
            if (activeDocument == null ||
                string.IsNullOrWhiteSpace(activeGameRoot) ||
                activeProcess == null ||
                activeText == null)
            {
                return;
            }

            ReleaseGeneratedResources();
            C3UiAssetProvider activeAssetProvider =
                new(activeProcess, activeGameRoot, addons);
            activeAssetProvider.Changed += RebuildForAssetChange;
            assetProvider = activeAssetProvider;
            PanelSettings? panelSettingsTemplate =
                Resources.Load<PanelSettings>(PanelSettingsResource);
            if (panelSettingsTemplate == null)
            {
                throw new InvalidOperationException(
                    $"Required {PanelSettingsResource} resource is unavailable.");
            }

            PanelSettings activePanelSettings = C3GeneratedObject.Mark(
                Instantiate(panelSettingsTemplate));
            generatedPanelSettings = activePanelSettings;
            activePanelSettings.name = "C3 HUD Panel Settings";
            activePanelSettings.scaleMode = PanelScaleMode.ConstantPixelSize;
            activePanelSettings.sortingOrder = 100f;
            activePanelSettings.themeStyleSheet = themeStyleSheet;
            activeProcess.ScreenFrame?.Adopt(activePanelSettings);

#if UNITY_EDITOR
            activeDocument.runInEditMode = true;
#endif
            activeDocument.panelSettings = activePanelSettings;
            activeDocument.sortingOrder = 100f;
            VisualElement root = activeDocument.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.style.flexGrow = 1;
            hud = new C3HudLayout { Process = activeProcess, Session = session, AssetProvider = activeAssetProvider };
            if (resourceIconState != null) AddResourceIcons(root, resourceIconState, activeProcess, activeAssetProvider);
            hud.RegisterCallback<AttachToPanelEvent>(evt =>
                evt.destinationPanel.visualTree.RegisterCallback<NavigationMoveEvent>(KeepTab, TrickleDown.TrickleDown));
            root.Add(hud);
            if (backdrop != null) root.Insert(0, backdrop);
            if (worldMarkers != null) hud.Overlay.Insert(0, worldMarkers);
            if (pingMarkers != null) hud.World.Add(pingMarkers);
            if (overlay != null) hud.Overlay.Add(overlay);
            foreach (VisualElement window in windows) hud.Overlay.Add(window);
            ApplyPhotoFrame();
            if (badge != null && !asPlayed) hud.ShowBadge(badge);
            hud.ShowAsPlayed(asPlayed);
            hud.ControlGroups.Expanded = controlGroupsExpanded;
            hud.Formations.Expanded = formationsExpanded;
            hud.Formations.Available = squadsShown;
            hud.Formations.Show(formations);
            ShowControlGroups();
            hud.Plans.Expanded = plansExpanded;
            hud.Plans.Show(plans);
            hud.BadgeClicked += () => BadgeClicked?.Invoke();
            hud.RecordClicked += () => RecordClicked?.Invoke();
            hud.CamerasClicked += () => CamerasClicked?.Invoke();
            hud.FreeCameraToggled += on => FreeCameraToggled?.Invoke(on);
            hud.SpectatorMenu.FreeCamera.SetValueWithoutNotify(freeCameraShown);
            hud.PlayersClicked += () => PlayersClicked?.Invoke();
            hud.SpectatorMenu.ShowRecord(recordEntry);
            ApplyWaitingPlayers();
            ApplyMinimapVisibility();
            ApplyHudVisibility();
            root.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            hud.ChatLayer.Session = session;
            hud.ChatLayer.Process = activeProcess;
            hud.ChatLayer.AssetProvider = activeAssetProvider;
            hud.ChatLayer.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            session?.Ui.Pointer.Register(root);
            presenter = new UnitControlPresenter(activeProcess, activeText, hud, actions);
            presenter.Apply(state);
            if (minimapState != null)
            {
                presenter.ConfigureMinimap(minimapState);
            }

            CaptureGeneratedTextures();
        }

        private void CaptureGeneratedTextures()
        {
            C3UiAssetProvider? activeAssetProvider = assetProvider;
            if (activeAssetProvider == null)
            {
                return;
            }

            generatedTextures = new Texture2D[
                activeAssetProvider.LoadedTextures.Count];
            int textureIndex = 0;
            foreach (Texture2D texture in activeAssetProvider.LoadedTextures)
            {
                generatedTextures[textureIndex++] = texture;
            }
        }

        private void ReleaseGeneratedResources()
        {
            UpdateMouseLock(release: true);
            presenter?.Dispose();
            presenter = null;
            if (hud != null)
            {
                formationsExpanded = hud.Formations.Expanded;
                controlGroupsExpanded = hud.ControlGroups.Expanded;
                plansExpanded = hud.Plans.Expanded;
                // The hierarchy is the drawing order, including windows raised
                // by keyboard focus or reopened without a pointer press.
                windows.Sort((left, right) => hud.Overlay.IndexOf(left).CompareTo(hud.Overlay.IndexOf(right)));
            }
            hud?.RemoveFromHierarchy();
            hud = null;
            resourceIcons?.RemoveFromHierarchy();
            resourceIcons?.Dispose();
            resourceIcons = null;
            if (document != null)
            {
                VisualElement? root = document.rootVisualElement;
                if (root != null)
                {
                    root.UnregisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
                    session?.Ui.Pointer.Unregister(root);
                    root.Clear();
                }
                document.visualTreeAsset = null;
                document.panelSettings = null;
            }

            if (assetProvider != null)
            {
                assetProvider.Changed -= RebuildForAssetChange;
                assetProvider.Dispose();
                assetProvider = null;
            }
            else if (generatedTextures != null)
            {
                foreach (Texture2D texture in generatedTextures)
                {
                    C3GeneratedObject.Destroy(texture);
                }
            }

            generatedTextures = null;
            if (generatedPanelSettings != null)
            {
                C3GeneratedObject.Destroy(generatedPanelSettings);
                generatedPanelSettings = null;
            }
        }

        private void RebuildForAssetChange()
        {
            if (isActiveAndEnabled && document != null)
                Build();
        }
    }
}
