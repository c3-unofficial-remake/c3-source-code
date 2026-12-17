// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Lobby
{
    // A small lobby dialog (Create Room, the password prompt, Join by
    // Address): a C3Paper centred over a scrim, as the in-game
    // menu is, not the large Modal. Laid out as the original's: the title on
    // the paper, the content below it, the close button in the paper's top
    // right corner. It covers the screen, so the screen behind takes no
    // pointer input, and keeps keyboard focus to itself as a C3Layers layer:
    // Tab cycles its controls, Escape closes it.
    public sealed class C3LobbyDialog : C3Screen
    {
        private readonly C3Flex content;
        private readonly C3Paper paper;

        public C3LobbyDialog(string title)
        {
            AddToClassList("c3-lobby-dialog");
            styleSheets.Add(Resources.Load<StyleSheet>("C3LobbyScreens")
                ?? throw new InvalidOperationException("C3LobbyScreens.uss is missing."));
            focusable = true;
            paper = new C3Paper { name = "paper" };
            paper.style.width = 640;
            paper.style.flexShrink = 0;
            var layout = new C3Flex { Gap = C3Space.Gap, Align = C3FlexAlign.Center, Padding = new C3Insets(C3Space.Section) };
            var heading = new Label(title) { name = "title" };
            heading.AddToClassList("c3-lobby-dialog-title");
            layout.Add(heading);
            content = new C3Flex { name = "content", Gap = C3Space.Gap };
            layout.Add(content);
            paper.Add(layout);
            var close = new C3CloseButton { name = "close" };
            close.AddToClassList("c3-lobby-dialog-close");
            close.clicked += Close;
            paper.hierarchy.Add(close);
            hierarchy.Add(paper);
            C3Layers.Register(this, () =>
            {
                Close();
                return true;
            });
        }

        // Null while the base constructor runs, before the paper exists.
        public override VisualElement contentContainer => (VisualElement?)content ?? this;
        public event Action? Closed;

        public void Show(C3ControlsRoot host) => C3Layers.Open(this, paper, host, Close);

        public void Close()
        {
            if (parent == null) return;
            RemoveFromHierarchy();
            Closed?.Invoke();
        }
    }

    // Owns transient feedback independently of the screen's layout and forms.
    // A server's start failure, which has the server's output as details,
    // shows on a titled paper that copies them.
    internal sealed class C3ScreenNotice
    {
        private readonly VisualElement owner;
        private C3LobbyDialog? dialog;
        private C3ConfirmDialog? failure;
        private string message = string.Empty;
        private string? details;
        private bool progress;
        private Action? cancel;
        // The message is rich text whose links open as C3WorkshopLinks
        // opens them, in Steam's client where steam says the game runs from Steam.
        private bool links;
        private Func<bool> steam = () => false;

        public C3ScreenNotice(VisualElement owner)
        {
            this.owner = owner;
            owner.RegisterCallback<AttachToPanelEvent>(_ => Present());
            owner.RegisterCallback<DetachFromPanelEvent>(_ => Close());
        }

        public void Show(string text, bool progress = false, Action? cancel = null) => Show(text, null, progress, cancel);

        public void Show(string text, string? details, bool progress = false, Action? cancel = null)
        {
            Close();
            message = C3UiText.Of(owner)?.Refusal(text) ?? text;
            this.details = string.IsNullOrEmpty(details) ? null : details;
            this.progress = progress;
            this.cancel = progress ? cancel : null;
            links = false;
            Present();
        }

        // A message of rich text with links (C3WorkshopLinks), in the paper's link colour.
        public void ShowLinks(string markup, Func<bool> steam)
        {
            Close();
            message = markup;
            details = null;
            progress = false;
            cancel = null;
            links = true;
            this.steam = steam;
            Present();
        }

        // A progress notice's text changes in place, without presenting it
        // again; anything else shown stays.
        public void UpdateProgress(string text)
        {
            if (!progress || message.Length == 0) return;
            message = text;
            if (dialog?.Q<Label>("message") is { } label) label.text = text;
        }

        // Hides a progress notice only: a message shown over it stays.
        public void HideProgress()
        {
            if (progress) Hide();
        }

        public void Hide()
        {
            Close();
            message = string.Empty;
            details = null;
        }

        private void Present()
        {
            if (message.Length == 0 || dialog != null || failure != null ||
                owner.GetFirstAncestorOfType<C3ControlsRoot>() is not { } host) return;
            if (details != null)
            {
                PresentFailure(host, details);
                return;
            }

            dialog = new C3LobbyDialog(string.Empty);
            dialog.Q<Label>("title").style.display = DisplayStyle.None;
            dialog.AddToClassList("c3-lobby-notice");
            var text = new Label(message) { name = "message", enableRichText = links };
            text.AddToClassList("c3-lobby-notice-message");
            if (links) C3WorkshopLinks.Links(text, C3TextColors.InkLink, C3TextColors.InkLinkHover, steam);
            dialog.Add(text);
            if (!progress)
            {
                var dismiss = new C3Button("@btn.close") { name = "dismiss", Size = C3ButtonSize.Large };
                dismiss.clicked += dialog.Close;
                dialog.Add(dismiss);
            }
            else if (cancel != null)
            {
                var cancelButton = new C3Button("@btn.cancel") { name = "cancel", Size = C3ButtonSize.Large };
                cancelButton.clicked += dialog.Close;
                dialog.Add(cancelButton);
            }
            Action? onCancel = cancel;
            dialog.Closed += () =>
            {
                bool userClosed = dialog != null;
                dialog = null;
                message = string.Empty;
                cancel = null;
                if (userClosed) onCancel?.Invoke();
            };
            dialog.Show(host);
        }

        // A titled paper: the one-line reason over Copy details and Close. The
        // output itself stays in the log; the paper only copies it.
        private void PresentFailure(C3ControlsRoot host, string output)
        {
            var paper = new C3ConfirmDialog("@ui.server_failed.title", message, "@ui.startup.close",
                "@ui.startup.close") { name = "failure" };
            paper.Q<Label>("message").enableRichText = false;
            // An information paper: Close is its only answer.
            paper.CancelButton.style.display = DisplayStyle.None;
            paper.AddAction("@ui.server_failed.copy", () => GUIUtility.systemCopyBuffer = output).name = "copy";
            paper.Confirmed += Close;
            paper.Cancelled += Close;
            failure = paper;
            paper.Open(host);
            paper.schedule.Execute(() => paper.ConfirmButton.Focus()).ExecuteLater(1);
        }

        private void Close()
        {
            cancel = null;
            C3LobbyDialog? current = dialog;
            dialog = null;
            current?.Close();
            if (failure == null) return;
            // As a closed dialog does, a closed paper forgets its message.
            failure.RemoveFromHierarchy();
            failure = null;
            message = string.Empty;
            details = null;
        }
    }
}
