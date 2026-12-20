// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Settings;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    /// <summary>
    /// The game menu over the match: its actions on paper under
    /// the HUD's menu button and the match rules under the resource bar. It
    /// owns its exit and surrender confirmations.
    /// </summary>
    public sealed class C3InGameMenu : C3Screen
    {
        private readonly C3Paper paper;
        private C3ConfirmDialog? confirmation;
        private readonly Label status;
        private readonly C3Button continueButton;
        private readonly C3Button settingsButton;
        private readonly C3Button addonsButton;
        private readonly C3Button exitButton;
        private readonly C3Button surrenderButton;
        private readonly C3Button statisticsButton;
        private readonly C3Button saveGameButton;
        private readonly C3Button loadGameButton;
        private readonly C3Button transferButton;
        private readonly C3Button pauseButton;
        private readonly VisualElement pauseHint;
        private readonly C3Tooltip pauseTooltip = new();
        private readonly C3Tooltip saveTooltip = new();
        // Why the player may not pause, or null when it may.
        private string? pauseRefusal;
        private IReadOnlyList<WorldParticipant> transferAllies = Array.Empty<WorldParticipant>();
        private IReadOnlyList<WorldParticipant> transferOthers = Array.Empty<WorldParticipant>();
        private C3RosterView transferRoster = C3RosterView.Empty;
        private Func<C3ResourceKind, int> transferStock = _ => 0;
        private Func<C3ResourceTransferCommand, bool> transferSubmit = _ => false;
        public C3ResourceTransferDialog? TransferDialog { get; private set; }
        private bool busy;
        private bool surrenderEnabled = true;
        private bool saveGameEnabled;
        private readonly C3MatchSpeedSetting? matchSpeed;
        private readonly C3Select speedSelect = new() { name = "game-speed" };
        // The speed as a player who may not change it reads it.
        private readonly Label speedText = new() { name = "rule-game-speed" };
        private readonly C3MatchRulesWindow? rulesWindow;
        private readonly C3Runtime.C3Process process;
        private readonly C3UiText text;

        // rules: the running match's and the presets that name them; the
        // window shows the speed alone without them. map: the match's map,
        // which the window shows over the rules.
        public C3InGameMenu(C3Runtime.C3Process process, C3UiText text, C3MatchSpeedSetting? matchSpeed = null,
            C3MatchPresets? presets = null, C3MatchRules? rules = null, C3MatchMapView? map = null)
        {
            this.process = process;
            this.text = text;
            this.matchSpeed = matchSpeed;
            name = "in-game-menu";
            PrimaryControl = "continue";
            AddToClassList("c3-in-game-menu");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Menu")
                ?? throw new InvalidOperationException("C3Menu.uss is missing."));
            focusable = true;

            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3InGameMenu")
                ?? throw new InvalidOperationException("C3InGameMenu.uxml is missing.");
            template.CloneTree(this);
            paper = this.Q<C3Paper>("panel");
            paper.AddToClassList(C3UiScale.WindowClass);
            C3Tooltip.Prefer(this.Q("actions"), C3TooltipPlacement.Beside);
            C3UiText.Apply(this.Q<Label>("title"), "Game Menu", text);
            status = this.Q<Label>("status");
            status.style.display = DisplayStyle.None;
            C3BuildLine.Bind(this.Q<Label>("version"));
            if (rules != null || matchSpeed != null)
            {
                VisualElement? speedRow = matchSpeed switch
                {
                    null => null,
                    { Editable: true } => speedSelect,
                    _ => speedText
                };
                rulesWindow = new C3MatchRulesWindow(text, presets, rules, speedRow, map);
                rulesWindow.SpectatorPolicyRequested += (mode, password, delay) =>
                    SpectatorPolicyRequested?.Invoke(mode, password, delay);
                rulesWindow.Folded = process.Settings.Current.MatchRulesFolded;
                rulesWindow.FoldToggled += folded =>
                {
                    C3Runtime.C3SettingsValues values = process.Settings.Current;
                    values.MatchRulesFolded = folded;
                    process.Settings.Save(values);
                };
                Add(rulesWindow);
                rulesWindow.RegisterCallback<GeometryChangedEvent>(_ => Place());
            }
            speedSelect.choices = matchSpeed?.Presets.Select(preset => preset.Label).ToList() ?? new List<string>();
            speedSelect.RegisterValueChangedCallback(evt =>
            {
                if (evt.target != speedSelect || busy || matchSpeed is not { Editable: true }) return;
                int picked = speedSelect.choices.IndexOf(evt.newValue);
                if (picked >= 0 && picked != matchSpeed.CurrentPreset()) matchSpeed.Request(picked);
            });
            RefreshSpeed();
            this.Q("layout").RegisterCallback<GeometryChangedEvent>(evt =>
            {
                paper.DesignSize = new Vector2(294, evt.newRect.height + 32);
                Place();
            });
            this.Q<C3Button>("cheats").clicked += () => CheatsRequested?.Invoke();
            continueButton = this.Q<C3Button>("continue");
            continueButton.clicked += () => ContinueRequested?.Invoke();
            pauseHint = this.Q<VisualElement>("pause-hint");
            pauseButton = this.Q<C3Button>("pause");
            pauseButton.clicked += () => PauseRequested?.Invoke();
            // On the button's wrapper: a disabled button takes no hover.
            pauseTooltip.Bind(pauseHint, () => pauseRefusal == null ? null : C3TooltipContent.Text(pauseRefusal));
            settingsButton = this.Q<C3Button>("settings");
            settingsButton.clicked += () => SettingsRequested?.Invoke();
            addonsButton = this.Q<C3Button>("addons");
            addonsButton.clicked += () => AddonsRequested?.Invoke();
            saveGameButton = this.Q<C3Button>("save-game");
            saveGameButton.clicked += () => SaveGameRequested?.Invoke();
            saveGameButton.SetEnabled(false);
            saveTooltip.Bind(this.Q<VisualElement>("save-hint"),
                () => SaveGameHint == null ? null : C3TooltipContent.Text(SaveGameHint));
            loadGameButton = this.Q<C3Button>("load-game");
            loadGameButton.clicked += () => LoadGameRequested?.Invoke();
            loadGameButton.style.display = DisplayStyle.None;
            transferButton = this.Q<C3Button>("transfer-resources");
            transferButton.SetEnabled(false);
            transferButton.clicked += OpenTransfer;
            exitButton = this.Q<C3Button>("exit");
            exitButton.clicked += ConfirmExit;
            surrenderButton = this.Q<C3Button>("surrender");
            surrenderButton.clicked += () => Confirm("@menu.btn.surrender", "@menu.btn.surrender.approve",
                "@btn.approve.yes", "@btn.approve.no", () => SurrenderRequested?.Invoke());
            statisticsButton = this.Q<C3Button>("statistics");
            statisticsButton.clicked += () => StatisticsRequested?.Invoke();
            StatisticsAvailable = false;

            C3UiScale.KeepFitted(this, Place);
            // The chat opens with the menu and lays out in the HUD's panel,
            // whose geometry this one never hears of.
            schedule.Execute(() =>
            {
                if (PassThrough != null && PassThrough() != placedChat) Place();
            }).Every(0);
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                if (matchSpeed != null) matchSpeed.Changed += RefreshSpeed;
                RefreshSpeed();
                Place();
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                if (matchSpeed != null) matchSpeed.Changed -= RefreshSpeed;
            });
            // Its confirmation and transfer papers stack above it and take Escape first.
            C3Layers.Register(this, () =>
            {
                if (!busy) ContinueRequested?.Invoke();
                return true;
            });
        }

        public event Action? CheatsRequested;
        // The button opens the editor's Editor window, or a match's Cheats.
        public bool CheatsOpenEditor
        {
            set => this.Q<C3Button>("cheats").Caption = value
                ? text.Key("ui.cheats.editor", "Editor")
                : text.Key("ui.cheats.title", "Cheats");
        }
        public bool CheatsEnabled
        {
            set => this.Q<C3Button>("cheats").style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
        }
        public event Action? ContinueRequested;
        // Pause or Resume (ConfigurePause): the menu closes as Continue does.
        public event Action? PauseRequested;
        public event Action? SettingsRequested;
        public event Action? AddonsRequested;
        public event Action? MainMenuRequested;
        public bool ExitConfirmationEnabled { get; set; } = true;
        // Leaving gives this player's seat up (a multiplayer match it plays):
        // the confirmation says it counts as a defeat and raises
        // AbandonRequested instead of MainMenuRequested.
        public bool LeavingAbandons { get; set; }
        public event Action? AbandonRequested;
        // The host leaves and ends the match its server would play on.
        public event Action? StopServerRequested;
        // Other players its server plays on for once the host leaves.
        public Func<int> OthersPlaying { get; set; } = () => 0;
        public event Action? SurrenderRequested;
        public event Action? SaveGameRequested;
        public event Action? LoadGameRequested;
        public event Action? StatisticsRequested;
        // The match rule decides who is listed; submit sends a request and
        // tells whether it was queued.
        public void ConfigureTransfer(IReadOnlyList<WorldParticipant> participants, PlayerSlotId sender, C3RosterView roster,
            C3ResourceTransferRule rule, Func<C3ResourceKind, int> stock, Func<C3ResourceTransferCommand, bool> submit)
        {
            transferRoster = roster;
            transferStock = stock;
            transferSubmit = submit;
            byte team = participants.FirstOrDefault(player => player.SlotId == sender)?.Team ?? 0;
            WorldParticipant[] recipients = rule == C3ResourceTransferRule.Disabled
                ? Array.Empty<WorldParticipant>()
                : participants.Where(player => player.SlotId != sender && !C3MatchRoster.IsNeutral(player)).ToArray();
            transferAllies = team == 0 ? Array.Empty<WorldParticipant>() : recipients.Where(player => player.Team == team).ToArray();
            transferOthers = rule == C3ResourceTransferRule.Everyone
                ? recipients.Except(transferAllies).ToArray()
                : Array.Empty<WorldParticipant>();
            transferButton.SetEnabled(!busy && transferAllies.Count + transferOthers.Count > 0);
        }

        private void OpenTransfer()
        {
            if (busy || TransferDialog != null || transferAllies.Count + transferOthers.Count == 0) return;
            TransferDialog = new C3ResourceTransferDialog(process, text, transferAllies, transferOthers, transferRoster, transferStock,
                transferSubmit);
            TransferDialog.Closed += CloseTransfer;
            // The dialog replaces the menu until it closes.
            AddToClassList("c3-in-game-menu-covered");
            Add(TransferDialog);
        }

        private void CloseTransfer()
        {
            TransferDialog?.RemoveFromHierarchy();
            TransferDialog = null;
            RemoveFromClassList("c3-in-game-menu-covered");
            ContinueRequested?.Invoke();
        }

        // Off for a spectator and a player whose match is over.
        public bool SurrenderEnabled
        {
            get => surrenderEnabled;
            set
            {
                surrenderEnabled = value;
                surrenderButton.SetEnabled(!busy && value);
            }
        }

        // Statistics take Surrender's place once the player cannot surrender.
        public bool StatisticsAvailable
        {
            get => statisticsButton.style.display == DisplayStyle.Flex;
            set
            {
                statisticsButton.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                surrenderButton.style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
            }
        }

        // On when this machine records the match, as in the original, or
        // when its host saves it on the match server; off in a replay.
        public bool SaveGameEnabled
        {
            get => saveGameEnabled;
            set
            {
                saveGameEnabled = value;
                saveGameButton.SetEnabled(!busy && value);
            }
        }

        // Shown where the original enables it: in any match not played
        // online; elsewhere it is left out rather than shown off.
        public bool LoadGameShown
        {
            get => loadGameButton.style.display == DisplayStyle.Flex;
            set => loadGameButton.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
        }

        // Why Save Game is off, or how it saves when the match server makes
        // the save; null for no tooltip.
        public string? SaveGameHint { get; set; }

        // Shows Pause, or Resume once a resume ends the pause; refusal: why
        // the player may not pause (the pause rule is Off), which disables
        // it. Hidden for anyone who may not pause, as a spectator.
        public void ConfigurePause(bool resumes, string? refusal)
        {
            pauseHint.style.display = DisplayStyle.Flex;
            pauseButton.SetCaptionKey(resumes ? "ui.match.resume" : "text.pause", resumes ? "Resume" : "Pause");
            pauseRefusal = resumes ? null : refusal;
            pauseButton.SetEnabled(!busy && pauseRefusal == null);
        }

        public bool IsConfirming => confirmation != null;
        public C3ConfirmDialog? Confirmation => confirmation;

        public void SetBusy(bool value)
        {
            busy = value;
            RefreshSpeed();
            continueButton.SetEnabled(!busy);
            settingsButton.SetEnabled(!busy);
            addonsButton.SetEnabled(!busy);
            exitButton.SetEnabled(!busy);
            surrenderButton.SetEnabled(!busy && surrenderEnabled);
            statisticsButton.SetEnabled(!busy);
            saveGameButton.SetEnabled(!busy && saveGameEnabled);
            loadGameButton.SetEnabled(!busy);
            transferButton.SetEnabled(!busy && transferAllies.Count + transferOthers.Count > 0);
            pauseButton.SetEnabled(!busy && pauseRefusal == null);

            if (busy)
            {
                status.text = text.Key("ui.menu.working", "Working...");
                status.style.display = DisplayStyle.Flex;
            }
            else status.style.display = DisplayStyle.None;
        }

        private void RefreshSpeed()
        {
            if (matchSpeed == null) return;
            int current = matchSpeed.CurrentPreset();
            if (current >= 0) speedSelect.SetValueWithoutNotify(matchSpeed.Presets[current].Label);
            if (current >= 0) speedText.text = text.Translate(matchSpeed.Presets[current].Label);
            speedSelect.SetEnabled(!busy && matchSpeed.Editable);
        }

        public void ShowLaunchFailure(string message)
        {
            SetBusy(false);
            status.text = string.IsNullOrWhiteSpace(message)
                ? text.Key("ui.menu.leave_failed", "Unable to leave the session.")
                : message;
            status.tooltip = message ?? string.Empty;
            status.style.display = DisplayStyle.Flex;
        }

        public void FocusDefaultAction()
        {
            (confirmation?.CancelButton ?? continueButton).Focus();
        }

        // Who watches the match and asks to, and who may: the host's to
        // change (SpectatorPolicyRequested).
        public void ShowSpectators(C3SpectatorsView view) => rulesWindow?.ShowSpectators(view);

        public event Action<C3SpectatorsRule, string?, C3SpectatorDelayRule>? SpectatorPolicyRequested;

        // The HUD's menu button and resource bar on the panel and its scale
        // (UnitControlView.GameMenuAnchors); without them both hang from the
        // top edge at the interface scale.
        public Func<(Rect MenuButton, Rect Resources, float Scale)?>? HudAnchors { get; set; }

        // What the menu leaves to the HUD under it: the open chat.
        public Func<Rect>? PassThrough { get; set; }

        public override bool ContainsPoint(Vector2 localPoint) =>
            base.ContainsPoint(localPoint) && PassThrough?.Invoke().Contains(this.LocalToWorld(localPoint)) != true;

        // The paper hangs under the menu button at the screen's right edge,
        // shrunk only to fit; the rules beside it, clear of the open chat, at
        // the HUD's scale: from the paper's top and no taller than it.
        private void Place()
        {
            placedChat = PassThrough?.Invoke() ?? Rect.zero;
            Vector2 viewport = contentRect.size;
            Vector2 design = paper.DesignSize;
            if (viewport.x <= 0 || viewport.y <= 0 || design.y <= 0) return;
            // The screen-edge margin, in HUD units.
            const float edge = 8;
            (Rect MenuButton, Rect Resources, float Scale)? anchors = HudAnchors?.Invoke();
            if (anchors is not { MenuButton: { width: > 0 } } hud)
            {
                float top = edge * process.UiScale.Multiplier;
                hud = (new Rect(0, 0, 0, top), new Rect(0, 0, 0, 0), process.UiScale.Multiplier);
            }
            float scale = Mathf.Min(hud.Scale, (viewport.y - hud.MenuButton.yMax) / (design.y + edge));
            float paperLeft = Mathf.Round(viewport.x - (design.x + edge) * scale);
            C3UiScale.Place(paper, design, scale, new Vector2(paperLeft, hud.MenuButton.yMax));
            if (rulesWindow == null || rulesWindow.layout.width <= 0) return;
            float right = paperLeft - edge * hud.Scale;
            float left = (placedChat.width > 0 ? placedChat.xMax : 0) + edge * hud.Scale;
            rulesWindow.Fit((right - left) / hud.Scale, design.y * scale / hud.Scale);
            rulesWindow.style.scale = new Scale(new Vector2(hud.Scale, hud.Scale));
            rulesWindow.style.left = Mathf.Round(right - rulesWindow.layout.width * hud.Scale);
            rulesWindow.style.top = Mathf.Round(hud.MenuButton.yMax);
        }

        private Rect placedChat;

        // A host whose server plays on for others leaves it running unless
        // it deliberately ticks Stop the match for everyone. A player whose
        // leaving abandons hears so; with the box, unticked abandons and
        // ticked stops, never both.
        private void ConfirmExit()
        {
            if (busy || confirmation != null) return;
            if (!ExitConfirmationEnabled)
            {
                MainMenuRequested?.Invoke();
                return;
            }

            int others = OthersPlaying();
            string defeat = text.Key("ui.match.leave.defeat", "Leaving counts as a defeat.") + " " +
                text.Key("ui.rejoin.abandon.message", "Your seat is given up and you cannot return to this match.");
            if (others == 0 && LeavingAbandons)
            {
                string abandons = text.Translate("@menu.exittomainmenu") + "\n" + defeat;
                Confirm("@menu.exittomainmenu.header", abandons, "@btn.approve.yes", "@btn.approve.no",
                    () => AbandonRequested?.Invoke());
                return;
            }

            if (others == 0)
            {
                Confirm("@menu.exittomainmenu.header", "@menu.exittomainmenu",
                    "@btn.approve.yes", "@btn.approve.no", () => MainMenuRequested?.Invoke());
                return;
            }

            string message = text.Key("ui.match.server_plays_on",
                    "Other players are still in the match (%count%). The server keeps running until it ends.")
                .Replace("%count%", others.ToString(System.Globalization.CultureInfo.CurrentCulture));
            if (LeavingAbandons) message += "\n" + defeat;
            var stop = new C3Checkbox(text.Key("ui.match.stop_for_everyone", "Stop the match for everyone"))
            {
                name = "stop-for-everyone"
            };
            C3ConfirmDialog? dialog = Confirm("@menu.exittomainmenu.header", message, "@ui.match.leave", "@btn.cancel",
                () =>
                {
                    if (stop.value) StopServerRequested?.Invoke();
                    else if (LeavingAbandons) AbandonRequested?.Invoke();
                    else MainMenuRequested?.Invoke();
                });
            if (dialog == null) return;
            VisualElement buttons = dialog.Q("buttons");
            buttons.parent.Insert(buttons.parent.IndexOf(buttons), stop);
        }

        // The original's confirmations open on top of the menu, which stays as it is.
        private C3ConfirmDialog? Confirm(string title, string message, string confirm, string cancel, Action confirmed)
        {
            if (busy || confirmation != null) return null;
            confirmation = new C3ConfirmDialog(title, message, confirm, cancel);
            confirmation.Confirmed += () =>
            {
                if (busy) return;
                HideConfirmation();
                confirmed();
            };
            confirmation.Cancelled += HideConfirmation;
            confirmation.Open(this);
            return confirmation;
        }

        private void HideConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
            FocusDefaultAction();
        }
    }
}
