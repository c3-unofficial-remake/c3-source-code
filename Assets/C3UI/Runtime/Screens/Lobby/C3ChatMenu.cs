// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Lobby;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Lobby
{
    internal sealed class C3ChatMenu
    {
        private const string Prefix = "@ui.moderation.";
        private Action? close;
        private long? menuTarget;
        public C3ChatRole Role { get; private set; }
        private string caller = string.Empty;
        public event Action<C3ChatModeration>? Submitted;
        public event Action? Bound;

        public void Bind(C3ChatRole role, string accountId)
        {
            Close();
            Role = role;
            caller = accountId;
            Bound?.Invoke();
        }

        public void Close() => close?.Invoke();

        public void MessageDeleted(long id)
        {
            if (menuTarget == id) Close();
        }

        public void Open(VisualElement owner, Vector2 point, string sender, long messageId, string? accountId,
            bool deleted = false, bool revealed = false, Action? toggle = null, Action? block = null)
        {
            Close();
            if ((Role == C3ChatRole.None && block == null) || caller == accountId) return;

            var popup = new VisualElement { pickingMode = PickingMode.Ignore };
            popup.AddToClassList("c3-fill");
            popup.styleSheets.Add(Resources.Load<StyleSheet>("C3AppMenu"));
            var list = new VisualElement { name = "chat-menu" };
            list.AddToClassList("c3-app-menu-list");
            popup.Add(list);
            var header = new Label(sender) { enableRichText = false };
            header.AddToClassList("c3-chat-menu-header");
            list.Add(header);

            void Item(string key, Action run, bool divider = false)
            {
                if (divider || list.childCount == 1) list.Add(new C3Rule());
                string caption = key is "mute" or "ban"
                    ? C3UiText.TranslateOf(owner, Prefix + key) + "…" : Prefix + key;
                var button = new C3Button(caption) { name = key, Size = C3ButtonSize.Plain };
                C3AppMenu.StyleRow(button);
                button.clicked += () =>
                {
                    Close();
                    run();
                };
                list.Add(button);
            }

            void Offer(C3ChatAction action, string key, bool divider = false)
            {
                var request = new C3ChatModeration(action, messageId, accountId);
                if (!request.Allowed(Role, caller)) return;
                Item(key, () =>
                {
                    if (action is C3ChatAction.Ban or C3ChatAction.Mute)
                        Prompt(owner, sender, request, key);
                    else if (action is C3ChatAction.Assign or C3ChatAction.Remove)
                        Confirm(owner, sender, request, key);
                    else
                        Submitted?.Invoke(request);
                }, divider);
            }

            if (!deleted) Offer(C3ChatAction.Delete, "delete");
            else if (toggle != null) Item(revealed ? "hide" : "show", toggle);
            Offer(C3ChatAction.Mute, "mute", divider: true);
            Offer(C3ChatAction.Unmute, "unmute");
            Offer(C3ChatAction.Ban, "ban");
            Offer(C3ChatAction.Unban, "unban");
            Offer(C3ChatAction.Assign, "assign", divider: true);
            Offer(C3ChatAction.Remove, "remove");
            if (block != null) Item("block", block, divider: true);
            if (list.childCount == 1) return;

            menuTarget = messageId;
            close = () =>
            {
                close = null;
                menuTarget = null;
                popup.RemoveFromHierarchy();
            };
            void Outside(PointerDownEvent evt)
            {
                if (evt.target is VisualElement target && target != list && !list.Contains(target)) Close();
            }
            popup.RegisterCallback<AttachToPanelEvent>(evt =>
                evt.destinationPanel.visualTree.RegisterCallback<PointerDownEvent>(Outside, TrickleDown.TrickleDown));
            popup.RegisterCallback<DetachFromPanelEvent>(evt =>
                evt.originPanel.visualTree.UnregisterCallback<PointerDownEvent>(Outside, TrickleDown.TrickleDown));
            C3Layers.Register(popup, () =>
            {
                Close();
                return true;
            }, window: false);
            C3Layers.Open(popup, list, owner, Close, anchor: point);
        }

        private void Confirm(VisualElement owner, string sender, C3ChatModeration request, string key)
        {
            string question = C3UiText.TranslateOf(owner, Prefix + key + "_confirm").Replace("%name%", sender);
            var dialog = new C3ConfirmDialog(Prefix + key, question, Prefix + key + "_button", "@btn.cancel");
            dialog.ConfirmButton.parent.AddToClassList("c3-single-line-actions");
            dialog.Q<Label>("message").enableRichText = false;
            close = () =>
            {
                close = null;
                dialog.RemoveFromHierarchy();
            };
            dialog.Cancelled += Close;
            dialog.Confirmed += () =>
            {
                Close();
                Submitted?.Invoke(request);
            };
            dialog.Open(owner);
        }

        private void Prompt(VisualElement owner, string sender, C3ChatModeration request, string key)
        {
            bool ban = request.Action == C3ChatAction.Ban;
            var dialog = new C3LobbyDialog(C3UiText.TranslateOf(owner, Prefix + key) + " · " + sender);
            dialog.Q<Label>("title").enableRichText = false;
            dialog.Q<C3Paper>("paper").style.width = StyleKeyword.Auto;
            dialog.Q<C3Flex>("content").style.width = StyleKeyword.Auto;
            close = dialog.Close;
            dialog.Closed += () => close = null;
            var choices = new List<string>();
            var durations = new List<TimeSpan?>();
            void Duration(string label, TimeSpan? duration)
            {
                choices.Add(Prefix + label);
                durations.Add(duration);
            }
            if (!ban)
            {
                Duration("15m", TimeSpan.FromMinutes(15));
                Duration("1h", TimeSpan.FromHours(1));
            }
            Duration("24h", TimeSpan.FromHours(24));
            if (ban) Duration("7d", TimeSpan.FromDays(7));
            Duration("permanent", null);
            var duration = new C3Select(string.Empty, choices) { name = "duration" };
            dialog.Add(duration);
            var reason = new C3Input { name = "reason" };
            reason.Q<TextField>().textEdition.placeholder =
                C3UiText.TranslateOf(owner, Prefix + (ban ? "required" : "optional"));
            dialog.Add(reason);
            var submit = new C3Button(Prefix + key) { name = "submit" };
            var cancel = new C3Button("@btn.cancel") { name = "cancel" };
            cancel.clicked += dialog.Close;
            var buttons = new C3Flex
            {
                Direction = C3FlexDirection.Row, Gap = C3Space.Gap, Justify = C3FlexJustify.Center
            };
            buttons.AddToClassList("c3-single-line-actions");
            buttons.Add(cancel);
            buttons.Add(submit);
            dialog.Add(buttons);
            if (ban)
            {
                submit.SetEnabled(false);
                reason.RegisterValueChangedCallback(evt => submit.SetEnabled(!string.IsNullOrWhiteSpace(evt.newValue)));
            }
            submit.clicked += () =>
            {
                if (ban && string.IsNullOrWhiteSpace(reason.value)) return;
                long? until = durations[duration.index] is { } span
                    ? DateTimeOffset.UtcNow.Add(span).ToUnixTimeMilliseconds() : null;
                Close();
                Submitted?.Invoke(new C3ChatModeration(request.Action, request.MessageId, request.AccountId,
                    until, reason.value));
            };
            dialog.PrimaryControl = "reason";
            C3Layers.Open(dialog, dialog.Q<C3Paper>("paper"), owner, dialog.Close);
        }
    }
}
