// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Lobby;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    /// <summary>
    /// The small, session-independent launcher menu. Hosts decide what each
    /// request means and may replace this element with another screen.
    /// </summary>
    public sealed class C3MainMenuScreen : C3Screen
    {
        private readonly C3Sidebar sidebar;
        private readonly VisualElement workspace;
        private readonly VisualElement stack;
        // The screen beside the sidebar (Custom Game, Load Game), its window
        // and its button.
        private (VisualElement Screen, C3Modal Window, C3Button Button)? section;

        private readonly C3Image artwork;
        private readonly C3Button campaign;
        private readonly C3Button customGame;
        private readonly C3Button multiplayer;
        private readonly C3Button loadGame;
        private readonly C3Button editor;
        private readonly C3Button settings;
        private readonly C3Button addons;
        private readonly C3Button achievements;
        private readonly C3Button exit;
        private readonly C3Paper rejoinPaper;
        private readonly C3Button rejoin;
        private readonly C3Button abandon;
        private readonly C3Button stopServer;
        private readonly Label rejoinStatus;
        private C3ConfirmDialog? confirmation;
        // The open confirmation is Stop server's.
        private C3ConfirmDialog? stopConfirmation;
        private bool rejoinable;
        // Rejoin only tries again: the coordinator refused the player.
        private bool retriable;
        // The paper shows: Abandon always dismisses it.
        private bool abandonable;
        // The player's own server plays on without it: Stop server ends it.
        private bool stoppable;
        private readonly List<C3Button> buttons = new();
        private readonly C3ScreenNotice notice;
        private bool busy;

        public C3MainMenuScreen()
        {
            name = "main-menu";
            PrimaryControl = "custom-game";
            AddToClassList("c3-main-menu");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Menu")
                ?? throw new InvalidOperationException("C3Menu.uss is missing."));
            focusable = true;

            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3MainMenu")
                ?? throw new InvalidOperationException("C3MainMenu.uxml is missing.");
            template.CloneTree(this);
            artwork = this.Q<C3Image>("background");
            sidebar = this.Q<C3Sidebar>("sidebar");
            sidebar.Centered = true;
            workspace = this.Q("workspace");
            sidebar.Workspace = workspace;
            sidebar.Fitted += (_, windowSize) =>
            {
                if (section is { } open) open.Window.DesignSize = windowSize;
            };
            stack = this.Q<VisualElement>("stack");
            this.Q<Label>("status").RemoveFromHierarchy();
            notice = new C3ScreenNotice(this);

            buttons.AddRange(stack.Query<C3Button>().ToList());
            // A section's button does nothing while its screen stands beside the sidebar.
            campaign = Bind("campaign", () =>
            {
                if (section?.Button != campaign) CampaignRequested?.Invoke();
            });
            campaign.SetCaptionKey("ui.load_game.campaigns", "Campaign");
            campaign.style.display = DisplayStyle.None;
            customGame = Bind("custom-game", () =>
            {
                if (section?.Button != customGame) CustomGameRequested?.Invoke();
            });
            multiplayer = Bind("multiplayer", () => MultiplayerRequested?.Invoke());
            loadGame = Bind("load-game", () =>
            {
                if (section?.Button != loadGame) LoadGameRequested?.Invoke();
            });
            settings = Bind("settings", () => SettingsRequested?.Invoke());
            addons = Bind("addons", () => AddonsRequested?.Invoke());
            achievements = Bind("achievements", () => AchievementsRequested?.Invoke());
            editor = Bind("editor", () => EditorRequested?.Invoke());
            // Beside a section, Exit is Main Menu.
            exit = Bind("exit", () => (section == null ? ExitRequested : BackRequested)?.Invoke());
            rejoinPaper = this.Q<C3Paper>("rejoin");
            C3Layers.Follow(rejoinPaper, sidebar.Column);
            rejoin = Bind("rejoin-button", () => RejoinRequested?.Invoke());
            abandon = Bind("abandon", ConfirmAbandon);
            stopServer = Bind("stop-server", ConfirmStopServer);
            rejoinStatus = this.Q<Label>("rejoin-status");
            C3UiText.ApplyKey(this.Q<Label>("rejoin-title"), "ui.rejoin.title", "Match in progress");
            C3UiText.ApplyKey(this.Q<Label>("rejoin-description"), "ui.rejoin.description",
                "You left an unfinished match. Abandoning counts as a defeat.");
            buttons.Add(rejoin);
            buttons.Add(abandon);
            buttons.Add(stopServer);
            foreach (C3Button button in buttons) button.SetEnabled(IsInteractive(button));

            RegisterCallback<GeometryChangedEvent>(_ => artwork.BackgroundSize =
                contentRect.width / contentRect.height > 1920f / 1024f ? C3BackgroundSize.AutoHeight : C3BackgroundSize.AutoWidth);
        }

        public event Action? CampaignRequested;
        public event Action? CustomGameRequested;
        public event Action? MultiplayerRequested;
        public event Action? LoadGameRequested;
        public event Action? EditorRequested;
        public event Action? SettingsRequested;
        public event Action? AddonsRequested;
        public event Action? AchievementsRequested;
        public event Action? ExitRequested;
        // Main Menu beside a section: back to the centred menu.
        public event Action? BackRequested;
        public event Action? RejoinRequested;

        // Raised once the player confirmed giving the seat up; the paper is
        // hidden already.
        public event Action? AbandonRequested;

        // Raised once the host confirmed stopping its server for everyone.
        public event Action? StopServerRequested;

        // The remembered match's line on the rejoin paper; null hides the
        // paper. Rejoin waits for the match server to answer (available);
        // with retry, it tries reaching it again; with stopped, the server
        // does not answer and Rejoin is hidden. Abandon is offered whatever
        // the server's state.
        public void ShowRejoin(string? status, bool available, bool retry = false, bool stopped = false)
        {
            rejoinPaper.style.display = status == null ? DisplayStyle.None : DisplayStyle.Flex;
            rejoinStatus.text = status ?? string.Empty;
            rejoinable = status != null && available;
            retriable = status != null && retry;
            abandonable = status != null;
            rejoin.style.display = status != null && stopped ? DisplayStyle.None : DisplayStyle.Flex;
            rejoin.SetEnabled(!busy && (rejoinable || retriable));
            abandon.SetEnabled(!busy && abandonable);
            if (status == null)
            {
                CloseConfirmation();
                ShowStopServer(false);
            }
        }

        // The rejoin paper's Stop server, for the player's own server that
        // plays on without it; ShowRejoin(null) hides it too.
        public void ShowStopServer(bool shown)
        {
            stoppable = shown;
            stopServer.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            // A third Small button needs a wider paper than the authored 428px.
            rejoinPaper.DesignSize = new Vector2(shown ? 540 : 428, rejoinPaper.DesignSize.y);
            stopServer.SetEnabled(!busy && shown);
            // A confirmation for a stop no longer offered would do nothing.
            if (!shown && confirmation != null && confirmation == stopConfirmation) CloseConfirmation();
        }

        // details: the failed server's output, shown collapsed under the message.
        public void ShowLaunchFailure(string message, string? details = null)
        {
            SetBusy(false);
            notice.Show(string.IsNullOrWhiteSpace(message) ? C3UiText.KeyOf(this, "ui.menu.unable_to_start", "Unable to start.") : message,
                details);
        }

        public void SetBusy(bool value)
        {
            busy = value;
            foreach (C3Button button in buttons) button.SetEnabled(!busy && IsInteractive(button));
            notice.Show(busy ? C3UiText.KeyOf(this, "ui.menu.starting", "Starting...") : string.Empty, progress: busy);
        }

        // Campaign, Custom Game or Load Game beside the sidebar, its button marked and
        // its window as wide as it was authored, no wider than the room there.
        public void ShowSection(string button, VisualElement screen, C3Modal window)
        {
            if (section is { } open) CloseSection(open.Screen);
            // Read before the sidebar moves aside: its refit gives the window the room's size.
            float authoredWidth = window.DesignSize.x;
            section = (screen, window, stack.Q<C3Button>(button));
            section.Value.Button.Checked = true;
            exit.Caption = "@menu.btn.backtomainmenu";
            workspace.Add(screen);
            sidebar.Centered = false;
            sidebar.WindowWidth = authoredWidth;
        }

        // Centres the menu again when screen is the one beside it.
        public void CloseSection(VisualElement screen)
        {
            if (section is not { } open || open.Screen != screen) return;
            section = null;
            open.Button.Checked = false;
            exit.Caption = "Exit";
            screen.RemoveFromHierarchy();
            sidebar.Centered = true;
            sidebar.WindowWidth = null;
        }

        public void FocusDefaultAction() => (customGame.canGrabFocus ? customGame : editor).Focus();

        // Buttons without a handler stay visible but disabled until their feature lands.
        private C3Button Bind(string name, Action handler)
        {
            C3Button button = this.Q<C3Button>(name)
                ?? throw new InvalidOperationException($"C3MainMenu.uxml has no '{name}' button.");
            button.clicked += handler;
            return button;
        }

        private bool IsInteractive(C3Button button) =>
            button == campaign ||
            button == customGame ||
            button == multiplayer ||
            button == loadGame ||
            button == editor ||
            button == settings || button == addons || button == achievements || button == exit ||
            button == rejoin && (rejoinable || retriable) || button == abandon && abandonable ||
            button == stopServer && stoppable;

        private void ConfirmAbandon()
        {
            if (confirmation != null) return;
            confirmation = new C3ConfirmDialog("@ui.rejoin.abandon.title", "@ui.rejoin.abandon.message",
                "@ui.rejoin.abandon", "@btn.approve.no");
            confirmation.Confirmed += () =>
            {
                ShowRejoin(null, false);
                AbandonRequested?.Invoke();
            };
            confirmation.Cancelled += CloseConfirmation;
            confirmation.Open(this);
            confirmation.schedule.Execute(() => confirmation?.CancelButton.Focus()).ExecuteLater(1);
        }

        private void ConfirmStopServer()
        {
            if (confirmation != null) return;
            confirmation = new C3ConfirmDialog("@ui.rejoin.stop_server.title", "@ui.rejoin.stop_server.message",
                "@ui.rejoin.stop_server", "@btn.cancel");
            stopConfirmation = confirmation;
            confirmation.Confirmed += () =>
            {
                CloseConfirmation();
                StopServerRequested?.Invoke();
            };
            confirmation.Cancelled += CloseConfirmation;
            confirmation.Open(this);
            confirmation.schedule.Execute(() => confirmation?.CancelButton.Focus()).ExecuteLater(1);
        }

        private void CloseConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
        }
    }
}
