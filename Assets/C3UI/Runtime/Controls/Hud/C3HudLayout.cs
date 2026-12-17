// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using UnityEngine;
using UnityEngine.UIElements;
using C3UI.Controls.UnitControl;

namespace C3UI.Controls.Hud
{
    // Shared by the in-game document and the HUD gallery.
    public sealed class C3HudLayout : C3ControlsRoot
    {
        private readonly VisualElement canvas = new() { name = "hud-canvas", pickingMode = PickingMode.Ignore };
        // Under the whole HUD: the world dims behind the game menu (Backdrop).
        private readonly VisualElement backdrop = new() { name = "hud-backdrop", pickingMode = PickingMode.Ignore };
        private readonly VisualElement leftHud = new() { name = "left-hud", pickingMode = PickingMode.Ignore };
        // The original's widest unit control (its command area is capped at the
        // unitpanel.rightbackground width) beside the 280px minimap and gaps.
        // A constant, so what is selected never rescales the HUD.
        private const float MinimumWidth = C3UnitControl.MaximumWidth + 288;
        // The original caps the command cells at cMaxControlBtnCount and at
        // what fits beside the minimap; MinimumWidth always fits the widest
        // stock panel.
        public int MaximumUnitControlColumns { get; private set; } = C3UnitControl.MaximumColumns;
        public C3ResourcePanel ResourcesPanel { get; } = new() { name = "resources" };
        public C3HomeIndicator Home { get; } = new();
        public C3HudStatusStack Status { get; } = new();
        public C3HudFormations Formations { get; } = new();
        public C3HudControlGroups ControlGroups { get; } = new();
        public C3GameMenuButton Menu { get; } = new() { name = "menu" };
        public C3HudPlanQueue Plans { get; } = new();
        // The build under the menu: faint, always on, never in the way of a click.
        private readonly Label build = new() { name = "hud-build", pickingMode = PickingMode.Ignore };
        public C3HudChat Chat { get; } = new();
        public C3HudNotifications Notifications { get; } = new();
        public C3MinimapControl Minimap { get; } = new() { name = "minimap" };
        public C3HudPlayersOverlay PlayersOverlay { get; } = new();
        public C3HudWaitingPlayers WaitingPlayers { get; } = new();
        // Always the unit control's height, selected or not: the chat and
        // notifications above it never move.
        public VisualElement Selection { get; } = new() { name = "hud-selection", pickingMode = PickingMode.Ignore };
        public VisualElement Messages { get; } = new() { name = "hud-messages", pickingMode = PickingMode.Ignore };
        public VisualElement BottomLeft { get; } = new() { name = "bottom-left", pickingMode = PickingMode.Ignore };

        public VisualElement SelectionRectangle { get; } = new() { name = "selection-rectangle", pickingMode = PickingMode.Ignore };
        // The editor's lasso and circle, in the rectangle's colour: a closed
        // line through Points, in this element's units.
        public C3SelectionOutline SelectionOutline { get; } = new();
        public C3HudPingOutline PingOutline { get; } = new();

        // A window over the match that leaves the chat to the player
        // (Statistics) shows this layer above itself: while it is on a panel
        // the chat is on it, where the HUD puts it and at the HUD's scale,
        // and the rest of the HUD stays under the window.
        public C3ControlsRoot ChatLayer { get; } = new() { name = "hud-chat-layer", pickingMode = PickingMode.Ignore };
        private readonly VisualElement liftedCanvas = new() { name = "hud-canvas", pickingMode = PickingMode.Ignore };
        private readonly VisualElement liftedBottomLeft = new() { name = "bottom-left", pickingMode = PickingMode.Ignore };
        private readonly VisualElement liftedMessages = new() { name = "hud-messages", pickingMode = PickingMode.Ignore };
        // The squads' and the control groups' shared spot in the left column.
        private readonly VisualElement unitLists = new() { name = "hud-unit-lists", pickingMode = PickingMode.Ignore };

        // Above the rest of the HUD, in its scaled coordinates: a replay's
        // window and players.
        public VisualElement Overlay { get; } = new() { name = "hud-overlay", pickingMode = PickingMode.Ignore };
        // Marks drawn over the world, under every panel of the HUD, at the
        // screen's own scale (C3PingOverlay).
        public VisualElement World { get; } = new() { name = "hud-world", pickingMode = PickingMode.Ignore };

        // What a replay plays, where the home indicator would be.
        private readonly C3HudSpectatorMenu badge = new();

        public C3HudLayout()
        {
            AddToClassList("c3-hud-layout");
            pickingMode = PickingMode.Ignore;
            // Papers opened over the HUD take its scale.
            canvas.AddToClassList(C3UiScale.WindowClass);
            focusable = true;
            foreach (string resource in new[] { "C3HudControls", "C3HudLayout" })
            {
                StyleSheet sheet = Resources.Load<StyleSheet>(resource)
                    ?? throw new InvalidOperationException(resource + ".uss is missing.");
                styleSheets.Add(sheet);
                ChatLayer.styleSheets.Add(sheet);
            }
            ChatLayer.AddToClassList("c3-hud-layout");
            liftedBottomLeft.Add(liftedMessages);
            // The unit panel's height, which the chat stands over.
            liftedBottomLeft.Add(new VisualElement { name = "hud-selection", pickingMode = PickingMode.Ignore });
            liftedCanvas.Add(liftedBottomLeft);
            ChatLayer.Add(liftedCanvas);
            ChatLayer.RegisterCallback<AttachToPanelEvent>(_ => liftedMessages.Add(Chat));
            ChatLayer.RegisterCallback<DetachFromPanelEvent>(_ => Messages.Add(Chat));
            Add(backdrop);
            World.style.position = Position.Absolute;
            World.style.left = World.style.top = World.style.right = World.style.bottom = 0;
            Add(World);
            Add(canvas);
            Add(SelectionRectangle);
            Add(SelectionOutline);
            Add(PingOutline);
            canvas.Add(ResourcesPanel);
            badge.style.display = DisplayStyle.None;
            badge.ReplayRequested += () => BadgeClicked?.Invoke();
            badge.PlayersRequested += () => PlayersClicked?.Invoke();
            badge.RecordRequested += () => RecordClicked?.Invoke();
            badge.CamerasRequested += () => CamerasClicked?.Invoke();
            badge.FreeCameraToggled += on => FreeCameraToggled?.Invoke(on);
            badge.RegisterCallback<GeometryChangedEvent>(_ => RefreshScale());
            leftHud.Add(Home);
            leftHud.Add(Status);
            // The squads and the control groups share one spot: their two
            // tabs, then the one expanded.
            var tabs = new VisualElement { name = "hud-unit-list-tabs", pickingMode = PickingMode.Ignore };
            // Right of the tabs, so a tab's tooltip covers neither tab.
            C3Tooltip.Prefer(tabs, C3TooltipPlacement.Beside);
            tabs.Add(Formations.Toggle);
            tabs.Add(ControlGroups.Toggle);
            unitLists.Add(tabs);
            unitLists.Add(Formations);
            unitLists.Add(ControlGroups);
            leftHud.Add(unitLists);
            unitLists.RegisterCallback<GeometryChangedEvent>(_ => RefreshScale());
            Formations.ExpandedChanged += expanded =>
            {
                if (expanded) ControlGroups.Expanded = false;
            };
            // Turning the squads off leaves the spot to the control groups.
            Formations.Withdrawn += () => ControlGroups.Expanded = true;
            ControlGroups.ExpandedChanged += expanded =>
            {
                if (expanded) Formations.Expanded = false;
            };
            canvas.Add(leftHud);
            // At the screen's corner, under the menu bar's strip, over the HUD's top left.
            canvas.Add(badge);
            canvas.Add(Menu);
            build.AddToClassList("c3-minimap-status");
            build.text = $"{Application.version} · {C3Build.ShortCommit}";
            canvas.Add(build);
            canvas.Add(Plans);
            Messages.Add(Chat);
            BottomLeft.Add(Messages);
            BottomLeft.Add(Selection);
            // Over the left column: the chat and the log keep their place and
            // draw over an expanded list of squads or control groups.
            canvas.Add(BottomLeft);
            canvas.Add(Notifications);
            canvas.Add(Minimap);
            canvas.Add(WaitingPlayers);
            canvas.Add(PlayersOverlay);
            canvas.Add(Overlay);
            RegisterCallback<GeometryChangedEvent>(OnGeometryChanged);
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                uiScale = C3UiScale.Of(this);
                if (uiScale != null) uiScale.Changed += RefreshScale;
                RefreshScale();
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                if (uiScale != null) uiScale.Changed -= RefreshScale;
                uiScale = null;
            });
        }

        private C3UiScale? uiScale;

        // The game menu is open over the match: the world fades
        // darker under the HUD.
        public bool Backdrop { set => backdrop.EnableInClassList("c3-hud-backdrop-shown", value); }

        // What one HUD unit measures on the panel (Scale).
        public float CanvasScale { get; private set; } = 1;

        public bool HandleChatKey(KeyCode key, bool control = false, bool alliesAvailable = false)
        {
            if (key == KeyCode.Return || key == KeyCode.KeypadEnter)
            {
                control &= alliesAvailable;
                C3Layers.Of(this)?.ConsumeSubmit();
                if (Chat.TakesText) { Chat.Submit(control); Focus(); }
                else Chat.Open(control);
            }
            // A slash opens the chat with a command started.
            else if (key == KeyCode.Slash && !Chat.TakesText)
                Chat.Open(text: "/");
            else return false;
            return true;
        }

        // The spectator menu's rows: the replay's windows, and the recorder.
        public event Action? BadgeClicked;
        public event Action? RecordClicked;
        public event Action? CamerasClicked;
        public event Action<bool>? FreeCameraToggled;
        public event Action? PlayersClicked;
        public C3HudSpectatorMenu SpectatorMenu => badge;

        // As the player saw the match: no chat and no build line, for a
        // video of a replay (C3RecorderMode).
        public void ShowAsPlayed(bool asPlayed)
        {
            DisplayStyle display = asPlayed ? DisplayStyle.None : DisplayStyle.Flex;
            Chat.style.display = display;
            build.style.display = display;
        }

        public void ShowBadge(string? text)
        {
            badge.Caption = text ?? string.Empty;
            badge.style.display = text == null ? DisplayStyle.None : DisplayStyle.Flex;
            RefreshScale();
        }

        private void OnGeometryChanged(GeometryChangedEvent evt)
        {
            Arrange(evt.newRect.width, evt.newRect.height);
        }

        internal static int UnitControlColumnsFor(float canvasWidth) => Math.Min(C3UnitControl.MaximumRosterColumns,
            Math.Max(C3UnitControl.MaximumColumns,
                (int)((canvasWidth - MinimumWidth) / C3UnitControl.CellSize) + C3UnitControl.MaximumColumns));

        private void Arrange(float width, float height)
        {
            if (width <= 0 || height <= 0 || uiScale == null) return;
            float hudScale = Scale(uiScale, width, height);
            CanvasScale = hudScale;
            float canvasWidth = width / hudScale;
            canvas.style.width = canvasWidth;
            canvas.style.height = height / hudScale;
            canvas.style.scale = new Scale(new Vector2(hudScale, hudScale));
            liftedCanvas.style.width = canvasWidth;
            liftedCanvas.style.height = height / hudScale;
            liftedCanvas.style.scale = new Scale(new Vector2(hudScale, hudScale));
            MaximumUnitControlColumns = UnitControlColumnsFor(canvasWidth);

            const float artworkWidth = 1159;
            const float menuWidth = 204;
            const float gap = 4;
            float leftHudWidth = badge.style.display == DisplayStyle.None ? 180 : 370;
            float availableRight = canvasWidth - menuWidth - gap;
            float resourceScale = Mathf.Min(1, availableRight / artworkWidth);
            float sharedRowScale = (availableRight - leftHudWidth - gap) / artworkWidth;
            bool shareTop = sharedRowScale >= 0.9f;
            if (shareTop) resourceScale = Mathf.Min(1, sharedRowScale);
            float barWidth = artworkWidth * resourceScale;
            float barLeft = Mathf.Clamp((canvasWidth - barWidth) / 2, 0, availableRight - barWidth);
            if (shareTop) barLeft = Mathf.Max(barLeft, leftHudWidth + gap);
            // Preserve the original artwork's (-39, -7) offset within the scaled bar.
            ResourcesPanel.style.left = barLeft + 39 * resourceScale;
            ResourcesPanel.style.top = TopInset;
            Menu.style.top = TopInset;
            badge.style.top = TopInset;
            build.style.top = 41 + TopInset;
            Plans.style.top = 62 + TopInset;
            ResourcesPanel.style.scale = new Scale(new Vector2(resourceScale, resourceScale));
            float leftTop = (shareTop ? 0 : 51 * resourceScale + gap) + TopInset;
            // The spectator strip holds the corner: the population and the
            // idle buttons go under it, whatever its height at this scale.
            if (badge.style.display != DisplayStyle.None && badge.layout.height > 0)
                leftTop = Mathf.Max(leftTop, TopInset + badge.layout.height + gap);
            leftHud.style.top = leftTop;
            VisualElement? objectives = Overlay.Q("mission-objectives");
            if (objectives != null) objectives.style.top = leftTop + 64f;
            BottomLeft.style.width = canvasWidth - 280 - 2 * gap;
            liftedBottomLeft.style.width = canvasWidth - 280 - 2 * gap;
            // The log's 1000px stops short of the minimap's column.
            Notifications.style.maxWidth = Mathf.Max(0, canvasWidth - 280 - gap - 4);
            // The chat sits seven log lines (cLogLineHeight, 23) over the
            // unit panel whatever is selected, clear of anything a panel draws
            // above itself, so it never moves; the log keeps the original's
            // place under it (#hud-canvas > .c3-hud-notifications).
            const float chatLift = 7 * 23;
            const float messagesBottom = 8 + chatLift;
            Chat.style.marginBottom = chatLift;
            // About half the screen, and never past the column the minimap
            // leaves (#hud-messages' margins inside it) or the resource bar.
            float canvasHeight = height / hudScale;
            // Down to the minimap's art (279 high) and a gap, never over it.
            Plans.MaximumHeight = canvasHeight - 279 - gap - (62 + TopInset);
            Chat.MaximumSize = new Vector2(Mathf.Min(canvasWidth / 2, canvasWidth - 280 - 2 * gap - 16),
                Mathf.Min(canvasHeight / 2, canvasHeight - C3UnitControl.Height - messagesBottom - 58));
            // The lists end above the unit control, however tall the column
            // over them (mission buttons, a large interface scale).
            float listsRoom = canvasHeight - C3UnitControl.Height - gap - (leftTop + unitLists.layout.y);
            ControlGroups.FitHeight(listsRoom);
            Formations.FitHeight(listsRoom);
        }

        private void RefreshScale() => Arrange(contentRect.width, contentRect.height);

        public void SyncMissionObjectivesPosition() => RefreshScale();

        // The menu bar's strip (C3CheatsBar) at the top, in HUD units: the
        // resources and the left column keep their layout under it.
        public float TopInset
        {
            get => topInset;
            set
            {
                if (Mathf.Approximately(topInset, value)) return;
                topInset = value;
                RefreshScale();
            }
        }

        private float topInset;

        // The HUD's scale for a panel size: the interface scale, capped so
        // the HUD fits.
        public static float Scale(C3UiScale uiScale, float width, float height) =>
            Mathf.Min(uiScale.Multiplier, width / MinimumWidth, height / 672);
    }
}
