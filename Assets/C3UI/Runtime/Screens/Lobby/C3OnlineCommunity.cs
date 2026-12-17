// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Lobby;
using C3Runtime;
using C3UI.Controls;
using C3UI.Controls.Hud;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Lobby
{
    // A line of the online community chat's transcript.
    public readonly struct C3CommunityMessage
    {
        public C3CommunityMessage(string sender, string text, long at, bool markdown, bool announcement,
            long messageId = 0, string? accountId = null, bool deleted = false, bool blocked = false)
        {
            Sender = sender;
            Text = text;
            At = at;
            Markdown = markdown;
            Announcement = announcement;
            MessageId = messageId;
            AccountId = accountId;
            Deleted = deleted;
            Blocked = blocked;
        }

        public string Sender { get; }
        public string Text { get; }
        public long At { get; }
        public bool Markdown { get; }
        public bool Announcement { get; }
        public long MessageId { get; }
        public string? AccountId { get; }
        public bool Deleted { get; }
        public bool Blocked { get; }
    }

    // The global chat drawer under the window: collapsed, the last message;
    // expanded, the chat and who is online. A view only.
    internal sealed class C3OnlineCommunity : VisualElement
    {
        private readonly C3SelectableList players;
        private readonly C3HudChat chat;
        private readonly C3Input input;
        private readonly Label lastMessage;
        private long lastMessageId;
        private bool lastBlocked;
        private string? accountNickname;
        private int online;
        private int rooms;
        private bool expanded;
        // While expanded the drawer is the top layer: Escape collapses it.
        private IDisposable? layer;
        private readonly C3Settings settings;
        private readonly C3UiText text;

        public C3OnlineCommunity(C3UiText text, C3Settings settings)
        {
            this.settings = settings;
            this.text = text;
            name = "online-community";
            style.flexGrow = 1;
            style.minHeight = 0;
            (Resources.Load<VisualTreeAsset>("C3MultiplayerCommunity")
                ?? throw new InvalidOperationException("C3MultiplayerCommunity.uxml is missing.")).CloneTree(this);
            chat = this.Q<C3HudChat>("community-chat");
            chat.HistoryLimit = 100;
            Moderation.Bound += () => chat.MarkDeleted(null, DeletedText);
            // Outside a match only the commands that need no match: /help.
            chat.Commands = C3CommandSet.Create(C3CommandSide.Client, "/", text.Key);
            chat.MessageSubmitted += (message, _) => Submitted?.Invoke(message);
            input = this.Q<C3Input>("chat-input");
            // The coordinator's cap on a chat line.
            input.Q<TextField>().maxLength = 300;
            input.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is KeyCode.Return or KeyCode.KeypadEnter)
                {
                    Submit();
                    evt.StopPropagation();
                }
                else if (evt.keyCode == KeyCode.None && evt.character is '\n' or '\r')
                    evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            players = new C3SelectableList { name = "online-players", Padding = new C3Insets(C3Space.Inset, C3Space.None) };
            this.Q<C3ScrollView>("online-players-scroll").Add(players);
            lastMessage = this.Q<Label>("last-message");
            C3TextMarkup.Links(lastMessage, C3TextColors.Link, C3TextColors.LinkHover);
            this.Q<C3ArtButton>("expand").clicked += () => Expanded = true;
            this.Q<C3ArtButton>("collapse").clicked += () => Expanded = false;
            // A screen that goes with the drawer open leaves no layer behind.
            RegisterCallback<DetachFromPanelEvent>(_ => Expanded = false);
            Localize();
        }

        public event Action<string>? Submitted;
        internal event Action? Collapsed;
        internal event Action<long>? BlockRequested;

        internal void EnableInput(bool enabled) => input.SetEnabled(enabled);

        internal string? AccountNickname
        {
            set
            {
                if (accountNickname != value) Moderation.Close();
                accountNickname = value;
            }
        }

        internal C3ChatMenu Moderation { get; } = new();

        public bool Expanded
        {
            get => expanded;
            set
            {
                if (!value && expanded)
                {
                    Moderation.Close();
                    Collapsed?.Invoke();
                }
                expanded = value;
                layer?.Dispose();
                layer = value ? C3Layers.Push(this, () =>
                {
                    Expanded = false;
                    return true;
                }) : null;
                this.Q("chat-drawer").style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                this.Q("chat-strip").style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
                if (value) chat.FocusInput();
            }
        }

        public void Localize()
        {
            if (lastBlocked) lastMessage.text = BlockedText();
            input.Q<TextField>().textEdition.placeholder = text.Translate("@ui.multiplayer.write_message");
            string summary = text.Key("ui.multiplayer.chat_summary", "Chat · %online% online · %rooms% rooms")
                .Replace("%online%", online.ToString()).Replace("%rooms%", rooms.ToString());
            this.Q<Label>("strip-summary").text = summary;
            this.Q<Label>("drawer-summary").text = summary;
        }

        public void ShowRoomCount(int count)
        {
            rooms = count;
            Localize();
        }

        public void ShowUsers(IReadOnlyList<C3MultiplayerUser> users)
        {
            online = users.Count;
            Localize();
            players.Clear();
            foreach (C3MultiplayerUser user in users)
            {
                var row = new C3Flex { Direction = C3FlexDirection.Row, Gap = C3Space.Inset, Align = C3FlexAlign.Center, Padding = new C3Insets(C3Space.None, C3Space.Inset) };
                row.style.height = C3Size.Row;
                var label = new Label(text.StreamerNames.Display(user.Nickname, settings.Current)) { enableRichText = false };
                label.style.flexGrow = 1;
                label.style.minWidth = 0;
                row.Add(label);
                var status = new C3LocalizedLabel(user.Status switch
                {
                    C3MultiplayerUserStatus.Game => "@ui.multiplayer.in_game",
                    C3MultiplayerUserStatus.Lobby => "@ui.multiplayer.in_lobby",
                    _ => "@ui.multiplayer.idle"
                });
                status.style.width = 72;
                status.AddToClassList(user.Status switch
                {
                    C3MultiplayerUserStatus.Game => "c3-multiplayer-status-game",
                    C3MultiplayerUserStatus.Lobby => "c3-multiplayer-status-lobby",
                    _ => "c3-multiplayer-status-idle"
                });
                row.Add(status);
                players.AddRow(row);
            }
        }

        // A Markdown message renders the coordinator's Markdown subset and shows
        // its first line on the collapsed strip; a plain one links its
        // addresses and takes no other markup. An announcement is the
        // coordinator's, a block apart with no sender.
        public void AddMessage(string sender, string message, long at = 0, bool notify = false, bool markdown = false,
            bool announcement = false, long messageId = 0, string? accountId = null)
        {
            AddMessage(new C3CommunityMessage(sender, message, at, markdown, announcement, messageId, accountId), notify);
        }

        internal void AddMessage(C3CommunityMessage line, bool notify = false)
        {
            lastMessageId = line.MessageId;
            lastBlocked = line.Blocked;
            lastMessage.EnableInClassList("c3-chat-deleted", line.Blocked);
            if (line.Blocked)
            {
                lastMessage.text = BlockedText();
                chat.AddBlocked(BlockedText);
                return;
            }

            string sender = text.StreamerNames.Display(line.Sender, settings.Current);
            string message = line.Deleted ? string.Empty : line.Text;
            lastMessage.text = Preview(sender, message, line.Markdown, line.Announcement);
            if (line.Announcement)
            {
                chat.AddAnnouncement(message, line.Markdown);
                return;
            }

            bool revealed = false;
            void Open(Vector2 point, Label label, bool deleted)
            {
                // Ordinary game sessions do not receive sender account IDs.
                if (string.IsNullOrEmpty(line.AccountId) && line.Sender == accountNickname) return;

                void Toggle()
                {
                    if (Moderation.Role == C3ChatRole.None) return;
                    revealed = !revealed;
                    label.text = revealed
                        ? text.Key("ui.moderation.original", "[Deleted] %text%").Replace("%text%", line.Text)
                        : DeletedText;
                }
                Moderation.Open(this, point, sender, line.MessageId, line.AccountId, deleted, revealed,
                    toggle: deleted && Moderation.Role != C3ChatRole.None && !string.IsNullOrEmpty(line.Text) ? Toggle : null,
                    block: accountNickname != null ? () => BlockRequested?.Invoke(line.MessageId) : null);
            }

            (string time, string full) = line.At > 0 ? C3HudChat.ClockTime(line.At) : (string.Empty, string.Empty);
            chat.AddMessage(sender, null, message, time: time, timeTooltip: full, notify: notify, markdown: line.Markdown,
                messageId: line.MessageId, contextMenu: line.MessageId > 0 ? Open : null);
            if (line.Deleted) DeleteMessage(line.MessageId);
        }

        private static string Preview(string sender, string message, bool markdown, bool announcement)
        {
            string strip = C3HudChat.FormatText(markdown ? FirstLine(message) : message, markdown);
            return announcement ? strip : C3TextMarkup.Escape(sender + ": ") + strip;
        }

        private string BlockedText() => text.Key("ui.blocks.placeholder", "Blocked user");

        private string DeletedText => text.Key("ui.moderation.deleted", "Deleted message");

        internal void DeleteMessage(long id)
        {
            Moderation.MessageDeleted(id);
            if (!lastBlocked && lastMessageId == id)
            {
                lastMessage.AddToClassList("c3-chat-deleted");
                lastMessage.text = DeletedText;
            }
            chat.MarkDeleted(id, DeletedText);
        }

        public void SetMessages(IEnumerable<C3CommunityMessage> messages)
        {
            Moderation.Close();
            chat.ClearMessages(includeSystem: true);
            Populate(messages);
        }

        internal void ReplaceHistory(IEnumerable<C3CommunityMessage> messages)
        {
            Moderation.Close();
            chat.ReplaceTranscript(() => Populate(messages));
        }

        private void Populate(IEnumerable<C3CommunityMessage> messages)
        {
            lastBlocked = false;
            lastMessage.RemoveFromClassList("c3-chat-deleted");
            lastMessage.text = string.Empty;
            lastMessageId = 0;
            foreach (C3CommunityMessage message in messages) AddMessage(message);
        }

        public void AddNotice(Func<string> message) => chat.AddNotice(message);
        public void AddNotice(string markdown) => chat.AddNotice(markdown, markdown: true);

        private static string FirstLine(string markdown) =>
            Array.Find(markdown.Replace("\r\n", "\n").Split('\n'), line => line.Trim().Length > 0) ?? string.Empty;

        public void Submit()
        {
            chat.Submit();
        }
    }
}
