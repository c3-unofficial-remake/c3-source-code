// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Runtime;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // Shared match, room and internet chat. One framed list, built as the
    // other C3UI lists (metal, skin behind the rows, metal rail and
    // scrollbar), then a metal rule and the input. Closed, only the lines
    // show, and only the recent ones, as the original's chat overlay
    // (C3HudFeedTiming.Chat); opening shows the frame around them without
    // moving them. The sender is written in its owner colour. A pinned
    // match chat stays open while its input has no focus; only a focused
    // chat takes the keyboard.
    [UxmlElement]
    public partial class C3HudChat : VisualElement
    {
        // The original's overlay line count follows the screen height; the
        // compact HUD keeps eight.
        public const int FeedLines = 8;

        // The original's chat history limit; a full history drops its oldest
        // 16 lines.
        public const int HistoryLines = 64;

        // The frame's size in HUD units, so it follows the interface scale:
        // three history lines (one cLogLineHeight, 23, each) over a usable
        // input row at least; at most what the HUD allows it (C3HudLayout).
        public static readonly Vector2 MinimumSize = new(240, 110);

        private readonly C3Metal frame = new();
        private readonly C3ScrollView history = new();
        private readonly C3SelectableList lines = new() { name = "chat-lines", Justify = C3FlexJustify.End };
        private readonly C3Input input = new();
        // The original checkbox art: the game ships no pin icon.
        private readonly C3Checkbox pin = new() { name = "chat-pin", focusable = false };
        // The replay window's resize art, in the frame's top-right corner.
        private readonly VisualElement grip = new() { name = "chat-resize" };
        private readonly C3DoubleClickGesture gripClicks;
        private Vector2? size;
        private Vector2 maximumSize = new(float.PositiveInfinity, float.PositiveInfinity);
        private readonly C3SkinHeader heading = new();
        private readonly C3Rule headingDivider = new();
        // What a closed chat keeps from taking clicks over the map.
        private readonly List<VisualElement> unpicked = new();
        private bool showCaption = true;
        private bool followLatest;
        private int openedWithSlashFrame = -1;
        // The matches of an ambiguous completion, which repeated Tabs cycle
        // through in the input; they never become a line in the log.
        private IReadOnlyList<string> cycleLines = Array.Empty<string>();
        private int cycleIndex = -1;
        private string? completedLine;
        private IDisposable? layer;
        // A press inside the chat may blur the input before its release puts
        // focus back; focus has not left the chat then.
        private bool pressed;
        // Opened for typing, with focus still to arrive: a check queued when
        // the previous line was sent must not close it.
        private bool focusPending;
        private C3UiText? localized;

        private enum RowKind { Player, Event, Notice, Announcement }

        private sealed class Row : VisualElement
        {
            public readonly Label Text = new() { name = "message", enableRichText = false, pickingMode = PickingMode.Ignore };
            public double Created = Time.realtimeSinceStartupAsDouble;
            public readonly RowKind Kind;
            public long MessageId;
            public bool Deleted;
            public Action<Vector2, Label, bool>? ContextMenu;
            public readonly bool PartOfTranscript;
            public bool KeepVisible;
            // Says the line again in the current language; null keeps it as
            // it is, as a player's own words. A null result keeps it too.
            public Func<string?>? Render;
            // Says the rest again, as tooltips.
            public Action? Relocalized;

            public Row(RowKind kind, string message, bool markup, bool partOfTranscript = false)
            {
                Kind = kind;
                PartOfTranscript = partOfTranscript;
                AddToClassList("c3-hud-chat-message");
                pickingMode = PickingMode.Ignore;
                AddToClassList(kind switch
                {
                    RowKind.Player => "c3-hud-chat-player",
                    RowKind.Event => "c3-hud-chat-event",
                    RowKind.Notice => "c3-hud-chat-notice",
                    _ => "c3-hud-chat-block"
                });
                Text.AddToClassList("c3-hud-chat-text");
                Text.enableRichText = markup;
                if (markup && message.Contains("<link=", StringComparison.Ordinal))
                    C3TextMarkup.Links(Text, C3TextColors.Link, C3TextColors.LinkHover);
                Text.text = message;
                Add(Text);
            }

            public void ShowSender(string sender, Color? colour, string prefix, string time, string timeTooltip)
            {
                var clock = new Label(time) { enableRichText = false, tooltip = timeTooltip,
                    pickingMode = timeTooltip.Length == 0 ? PickingMode.Ignore : PickingMode.Position };
                clock.AddToClassList("c3-hud-chat-time");
                clock.style.display = time.Length == 0 ? DisplayStyle.None : DisplayStyle.Flex;
                var channel = new Label(prefix) { enableRichText = false, pickingMode = PickingMode.Ignore };
                channel.AddToClassList("c3-hud-chat-channel");
                channel.style.display = prefix.Length == 0 ? DisplayStyle.None : DisplayStyle.Flex;
                var name = new Label(sender) { enableRichText = false, pickingMode = PickingMode.Ignore };
                name.AddToClassList("c3-hud-chat-sender");
                if (colour.HasValue) name.style.color = (Color)PlayerColour(colour);
                Insert(0, clock);
                Insert(1, channel);
                Insert(2, name);
            }
        }

        public C3HudChat()
        {
            AddToClassList("c3-hud-chat");
            pickingMode = PickingMode.Ignore;
            styleSheets.Add(Resources.Load<StyleSheet>("C3Chat")
                ?? throw new InvalidOperationException("C3Chat.uss is missing."));
            frame.AddToClassList("c3-hud-chat-surface");
            heading.style.display = DisplayStyle.None;
            headingDivider.style.display = DisplayStyle.None;
            frame.Add(heading);
            frame.Add(headingDivider);
            history.AddToClassList("c3-hud-chat-history");
            history.name = "chat-log";
            history.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            history.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            history.VerticalRail.Add(new C3Rule { Orientation = C3RuleOrientation.Vertical, style = { width = 4 } });
            lines.AddToClassList("c3-hud-chat-lines");
            history.Add(lines);
            history.contentViewport.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                lines.style.minHeight = history.contentViewport.contentRect.height;
                // A resize moves the end: keep the latest line in the same frame.
                if (followLatest) ScrollToLatest();
            });
            lines.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                if (followLatest) ScrollToLatest();
            });
            history.RegisterCallback<PointerDownEvent>(_ => followLatest = false, TrickleDown.TrickleDown);
            history.RegisterCallback<WheelEvent>(_ => followLatest = false, TrickleDown.TrickleDown);
            frame.Add(history);
            // The history list owns row selection; the scroller returns focus
            // to the input without discarding the typed line.
            frame.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (IsOpen && evt.target is VisualElement target && target != lines && !lines.Contains(target))
                    input.FocusInput();
            });
            // A metal rule, then the input with the original's "Say:"
            // caption.
            var divider = new C3Rule();
            divider.AddToClassList("c3-hud-chat-divider");
            frame.Add(divider);
            input.AddToClassList("c3-hud-chat-input");
            input.name = "chat-input";
            input.RegisterCallback<KeyDownEvent>(OnInputKeyDown, TrickleDown.TrickleDown);
            // Tab completes a command, else switches the channel; it never
            // moves focus out of the chat.
            C3Layers.TakeTab(input, () =>
            {
                if (Commands != null && Input.StartsWith("/", StringComparison.Ordinal)) CompleteInput();
                else if (CanChatToAllies?.Invoke() == true) SetAlliesOnly(!AlliesOnly);
                return true;
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                CloseLayer();
                if (localized != null) localized.Refreshed -= Relocalize;
                localized = null;
            });
            // A room's chat moves between layouts and screens: under any
            // session's text, its lines follow that text's language.
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                localized = C3UiText.Of(this);
                if (localized == null) return;
                localized.Refreshed += Relocalize;
                Relocalize();
            });
            // Clicking into a shown chat makes it the top layer before focus moves in.
            frame.RegisterCallback<PointerDownEvent>(_ =>
            {
                pressed = true;
                if (IsOpen && !Persistent && layer == null) PushLayer();
            }, TrickleDown.TrickleDown);
            RegisterCallback<PointerUpEvent>(_ =>
            {
                pressed = false;
                schedule.Execute(CheckFocusLeft);
            });
            RegisterCallback<FocusOutEvent>(_ => schedule.Execute(CheckFocusLeft), TrickleDown.TrickleDown);
            // Typing ends a completion.
            input.RegisterCallback<ChangeEvent<string>>(evt =>
            {
                if (evt.newValue != completedLine) EndCompletion();
            });
            var footer = new VisualElement { name = "chat-footer", pickingMode = PickingMode.Ignore };
            footer.AddToClassList("c3-hud-chat-footer");
            // The history scrolls its own skin; this one lies under the input
            // and the pin: the input art's transparent edges and the pin's
            // cell show skin, never the world.
            var skin = new C3MaterialFrame { Material = "skin", pickingMode = PickingMode.Ignore };
            skin.AddToClassList("c3-fill");
            skin.AddToClassList("c3-hud-chat-skin");
            footer.Add(skin);
            footer.Add(input);
            pin.AddToClassList("c3-hud-chat-pin");
            pin.tooltip = C3UiText.KeyOf(this, "ui.chat.pin", "Keep the chat open");
            RegisterCallback<AttachToPanelEvent>(_ => pin.tooltip = C3UiText.KeyOf(this, "ui.chat.pin", "Keep the chat open"));
            pin.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue && !IsOpen) Open(focusInput: false);
                else if (!evt.newValue && IsOpen && !HasFocus && !heldOpen) Close();
                PinnedChanged?.Invoke(evt.newValue);
            });
            footer.Add(pin);
            frame.Add(footer);
            // Over the metal, so the corner cell above the scrollbar is its own.
            grip.AddToClassList("c3-hud-chat-resize");
            grip.AddToClassList("c3-cursor-resize-nesw");
            frame.hierarchy.Add(grip);
            gripClicks = new C3DoubleClickGesture(grip);
            // The bottom-left corner stays: the grip widens to the right and
            // grows upwards. A double click goes back to the default size.
            C3PointerDrag.Register(grip, this, () => new Vector2(resolvedStyle.width, frame.resolvedStyle.height),
                (start, delta) =>
                {
                    size = Clamp(new Vector2(start.x + delta.x, start.y - delta.y));
                    ApplySize();
                },
                evt =>
                {
                    if (!gripClicks.Click(grip, evt)) return true;
                    Size = null;
                    SizeChanged?.Invoke(null);
                    return false;
                },
                () => SizeChanged?.Invoke(size));
            AddToClassList("c3-hud-chat-resizable");
            Add(frame);
            schedule.Execute(UpdateFade).Every(33);
            Dismiss();
        }

        public bool IsOpen { get; private set; }
        [UxmlAttribute]
        public string Title
        {
            get => heading.Title;
            set
            {
                heading.Title = value;
                heading.style.display = headingDivider.style.display = string.IsNullOrEmpty(value)
                    ? DisplayStyle.None : DisplayStyle.Flex;
            }
        }

        [UxmlAttribute]
        public bool ShowCaption
        {
            get => showCaption;
            set { showCaption = value; UpdateCaption(); }
        }

        [UxmlAttribute]
        public bool Persistent
        {
            get => ClassListContains("c3-chat-persistent");
            set
            {
                EnableInClassList("c3-chat-persistent", value);
                pin.style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
                EnableInClassList("c3-hud-chat-resizable", !value);
                ApplySize();
                if (value) Open(focusInput: false);
                else Dismiss();
            }
        }
        public string Input { get => input.value; set => input.value = value; }

        // Shown while its input has no focus; the match HUD persists it.
        public bool Pinned { get => pin.value; set => pin.value = value; }

        // Shown as a pinned chat is while the game menu is open over the
        // match, leaving the pin as its player set it.
        public bool HeldOpen
        {
            get => heldOpen;
            set
            {
                if (heldOpen == value) return;
                heldOpen = value;
                if (value && !IsOpen) Open(focusInput: false);
                else if (!value && IsOpen && !Pinned && !Persistent && !HasFocus) Close();
            }
        }

        private bool heldOpen;
        public event Action<bool>? PinnedChanged;

        // The size the player gave the frame, clamped as shown; null for the
        // default. The match HUD persists it.
        public Vector2? Size
        {
            get => size;
            set
            {
                size = value;
                ApplySize();
            }
        }

        public event Action<Vector2?>? SizeChanged;

        // The largest frame the HUD leaves room for.
        public Vector2 MaximumSize
        {
            get => maximumSize;
            set
            {
                maximumSize = value;
                ApplySize();
            }
        }

        public bool HasFocus => focusController?.focusedElement is VisualElement focused && Contains(focused);

        // The chat takes the keyboard while focused or about to be (a key
        // right after Enter must not reach a hotkey); an unpinned chat is
        // open only for that.
        public bool TakesText => HasFocus || focusPending || (IsOpen && !Pinned && !heldOpen && !Persistent);

        // Whether Tab may switch to the allies channel: a teammate would read it.
        public Func<bool>? CanChatToAllies { get; set; }
        public int HistoryCount => lines.childCount;
        public int HistoryLimit { get; set; } = HistoryLines;
        public event Action<string, bool>? MessageSubmitted;

        // Lines starting with a slash run here; without commands everything is a message.
        public C3CommandSet? Commands { get; set; }
        public bool AlliesOnly { get; private set; }

        // A line's time before the sender, its full local moment on hover;
        // notify sounds a line from someone else the player may not see. An
        // always-shown chat, as a room's, is never opened to be read, so every
        // such line sounds there.
        public void AddMessage(string sender, Color? slotColour, string message, bool alliesOnly = false,
            string time = "", string timeTooltip = "", bool notify = false, bool markdown = false,
            Action<Vector2, Label, bool>? contextMenu = null, long messageId = 0)
        {
            string prefix = string.Empty;
            string suffix = ":";
            if (alliesOnly)
            {
                const string fallback = "[ALLIES] %from%: %text%";
                string template = C3UiText.KeyOf(this, "chat.ally", fallback);
                int name = template.IndexOf("%from%", StringComparison.Ordinal);
                if (name < 0)
                {
                    template = fallback;
                    name = template.IndexOf("%from%", StringComparison.Ordinal);
                }
                prefix = template[..name].TrimEnd();
                suffix = template[(name + 6)..].Replace("%text%", string.Empty).TrimEnd();
            }
            string formatted = FormatText(message, markdown);
            bool markup = markdown || formatted.Contains("<link=", StringComparison.Ordinal);
            var row = new Row(RowKind.Player, markup ? formatted : message, markup);
            row.MessageId = messageId;
            row.ContextMenu = contextMenu;
            row.ShowSender(sender + suffix, slotColour, prefix, time, timeTooltip);
            AddRow(row);
            if (contextMenu != null)
                row.parent.RegisterCallback<PointerDownEvent>(evt =>
                {
                    if (evt.button != (int)MouseButton.RightMouse || row.ContextMenu == null) return;
                    evt.StopPropagation();
                    row.ContextMenu(evt.position, row.Text, row.Deleted);
                }, TrickleDown.TrickleDown);
            if (notify && (!IsOpen || Persistent || !Shown || !Application.isFocused))
                C3ControlsRoot.SessionOf(this)?.Ui.Sounds.ChatReceived();
        }

        private bool Shown
        {
            get
            {
                for (VisualElement? element = this; element != null; element = element.parent)
                    if (element.resolvedStyle.display == DisplayStyle.None) return false;
                return panel != null;
            }
        }

        // A lobby line: the local wall clock, the full local date and time on hover.
        public static (string Time, string Tooltip) ClockTime(long unixMilliseconds)
        {
            DateTime local = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).LocalDateTime;
            return (local.ToString("HH:mm", CultureInfo.InvariantCulture), local.ToString(CultureInfo.CurrentCulture));
        }

        // A match line: the match time since its start, as replays show it too.
        public static string MatchTime(double seconds)
        {
            var time = TimeSpan.FromSeconds(Math.Floor(Math.Max(0, seconds)));
            return time.TotalHours >= 1
                ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
        }

        public static string FormatText(string text, bool markdown = false) => markdown
            ? C3TextMarkup.Markdown(text, C3TextColors.Link)
            : C3TextMarkup.Plain(text, C3TextColors.Link);

        // The darkest slot colours need enough lift to read over skin and the
        // map. Quantize once so a label and a rich-text tag use the same RGB.
        private static Color32 PlayerColour(Color? slotColour) => slotColour is { } colour
            ? (Color32)Color.Lerp(colour, Color.white, 0.5f)
            : (Color32)Color.white;

        public static string PlayerMarkup(string name, Color? slotColour = null) =>
            $"<b><color=#{ColorUtility.ToHtmlStringRGB(PlayerColour(slotColour))}>{C3TextMarkup.Escape(name)}</color></b>";

        public static string OptionMarkup(string option) =>
            $"<color={C3TextColors.Bright}>{C3TextMarkup.Escape(option)}</color>";

        public static string ValueMarkup(string value) =>
            $"<b><color={C3TextColors.Value}>{C3TextMarkup.Escape(value)}</color></b>";

        public void AddPlayerEvent(string sender, Color? slotColour, string template) =>
            AddEvent(C3TextMarkup.Escape(template).Replace("%from%", PlayerMarkup(sender, slotColour)));

        // A player's event whose template the current language gives.
        public void AddPlayerEvent(string sender, Color? slotColour, Func<string> template)
        {
            string name = PlayerMarkup(sender, slotColour);
            AddEvent(() => C3TextMarkup.Escape(template()).Replace("%from%", name));
        }

        public void AddEvent(string markup) => AddRow(new Row(RowKind.Event, markup, markup: true));

        // A line the chat says again whenever the language changes.
        public void AddEvent(Func<string?> markup) => AddRow(Rendered(new Row(RowKind.Event, markup() ?? string.Empty, markup: true), markup));

        // A command's answer: a notice a line, none for an empty one.
        public void AddNotices(string text)
        {
            foreach (string line in text.Split('\n'))
                if (line.Length > 0) AddNotice(line);
        }

        // A command's answer said again in another language: line by line,
        // while it keeps its number of lines.
        public void AddNotices(Func<string> text)
        {
            string[] Lines() => text().Split('\n').Where(line => line.Length > 0).ToArray();
            string[] first = Lines();
            for (int index = 0; index < first.Length; index++)
            {
                int at = index;
                AddNotice(() => Lines() is { } now && now.Length == first.Length ? now[at] : null);
            }
        }

        public void AddNotice(string message, bool markdown = false) =>
            AddRow(new Row(RowKind.Notice, markdown ? FormatText(message, markdown: true) : message, markdown));

        public void AddNotice(Func<string?> message) =>
            AddRow(Rendered(new Row(RowKind.Notice, message() ?? string.Empty, markup: false), message));

        public void AddServerMessage(string message) =>
            AddRow(new Row(RowKind.Notice, message, markup: false, partOfTranscript: true));

        public void AddServerMessage(Func<string?> message) =>
            AddRow(Rendered(new Row(RowKind.Notice, message() ?? string.Empty, markup: false, partOfTranscript: true), message));

        private static Row Rendered(Row row, Func<string?> render)
        {
            row.Render = render;
            return row;
        }

        private void Relocalize()
        {
            for (int index = 0; index < lines.childCount; index++)
            {
                var row = (Row)lines.ElementAt(index).ElementAt(1);
                if (row.Render?.Invoke() is { } said) row.Text.text = said;
                row.Relocalized?.Invoke();
            }
        }

        public void AddAnnouncement(string message, bool markdown = false) =>
            AddRow(new Row(RowKind.Announcement, FormatText(message, markdown), markup: true));

        // An interactive chat notice carrying Allow/Deny-style diplomacy buttons
        // (reused by lobby proposals and in-match spectator requests).
        public sealed class ActionNotice
        {
            private readonly Action<string?> resolve;
            private readonly Action dismiss;
            private readonly VisualElement actions;
            private readonly Label text;
            private bool resolved;
            private Func<string?>? tooltip;

            internal ActionNotice(Action<string?> resolve, Action dismiss, VisualElement actions, Label text)
            {
                this.resolve = resolve;
                this.dismiss = dismiss;
                this.actions = actions;
                this.text = text;
            }

            // The tooltip again for the current language.
            internal void Relocalize()
            {
                if (tooltip != null) ShowTooltip(tooltip());
            }

            // A tooltip said again whenever the language changes.
            public void SayTooltip(Func<string?> said)
            {
                tooltip = said;
                ShowTooltip(said());
            }

            public VisualElement Actions => actions;

            // Its line is still in the chat: not dropped for the chat's length.
            public bool InChat => text.GetFirstAncestorOfType<C3HudChat>() != null;

            // The line itself, as markup.
            public string Markup
            {
                set => text.text = value;
            }

            // The line's own tooltip, for what it does not say.
            public string? Tooltip
            {
                get => text.tooltip.Length == 0 ? null : text.tooltip;
                set
                {
                    tooltip = null;
                    ShowTooltip(value);
                }
            }

            private void ShowTooltip(string? value)
            {
                text.tooltip = value ?? string.Empty;
                text.pickingMode = value == null ? PickingMode.Ignore : PickingMode.Position;
            }

            public void Resolve(string? replacementText = null)
            {
                if (resolved) return;
                resolved = true;
                resolve(replacementText);
            }

            public void Dismiss()
            {
                if (resolved) return;
                resolved = true;
                dismiss();
            }
        }

        // The diplomacy panel's tick and cross; every state shares one frame.
        internal static Button ActionButton(string name, string art, string tooltip, Action clicked)
        {
            var button = new Button(clicked) { name = name, tooltip = tooltip, focusable = false };
            button.AddToClassList("c3-chat-action-button");
            var image = new C3Image { Source = $"hud-material://btn.{art}.normal", pickingMode = PickingMode.Ignore };
            image.AddToClassList("c3-fill");
            button.Add(image);
            return button;
        }

        public ActionNotice AddActionNotice(string markup, string declineName, string declineTooltip, Action onDecline,
            string acceptName, string acceptTooltip, Action onAccept, bool notify = true) =>
            AddActionNotice(() => markup, declineName, () => declineTooltip, onDecline, acceptName, () => acceptTooltip, onAccept, notify);

        // The line and its buttons' tooltips are said again whenever the
        // language changes.
        public ActionNotice AddActionNotice(Func<string?> markup, string declineName, Func<string> declineTooltip, Action onDecline,
            string acceptName, Func<string> acceptTooltip, Action onAccept, bool notify = true)
        {
            var row = Rendered(new Row(RowKind.Event, markup() ?? string.Empty, markup: true), markup);
            row.KeepVisible = true;
            var actions = new VisualElement { pickingMode = PickingMode.Position };
            actions.AddToClassList("c3-chat-action-row");
            Button decline = ActionButton(declineName, "cancelalliance", declineTooltip(), onDecline);
            Button accept = ActionButton(acceptName, "acceptalliance", acceptTooltip(), onAccept);
            actions.Add(decline);
            actions.Add(accept);
            row.Add(actions);
            AddRow(row);
            if (notify) C3ControlsRoot.SessionOf(this)?.Ui.Sounds.ChatReceived();
            ActionNotice? notice = null;
            row.Relocalized = () =>
            {
                decline.tooltip = declineTooltip();
                accept.tooltip = acceptTooltip();
                notice!.Relocalize();
            };
            return notice = new ActionNotice(
                replacementText =>
                {
                    actions.RemoveFromHierarchy();
                    row.KeepVisible = false;
                    row.Created = Time.realtimeSinceStartupAsDouble;
                    if (replacementText != null)
                    {
                        row.Render = null;
                        row.Text.text = C3TextMarkup.Escape(replacementText);
                    }
                    UpdateFade();
                },
                () =>
                {
                    actions.RemoveFromHierarchy();
                    row.KeepVisible = false;
                    if (row.parent is { } wrapper)
                    {
                        int index = lines.IndexOf(wrapper);
                        if (index >= 0) lines.RemoveRowAt(index);
                    }
                    unpicked.RemoveAll(element => element.parent == null);
                    UpdateFade();
                },
                actions, row.Text);
        }

        internal void AddBlocked(Func<string> placeholder)
        {
            var row = Rendered(new Row(RowKind.Player, placeholder(), markup: false), placeholder);
            row.AddToClassList("c3-chat-deleted");
            AddRow(row);
        }

        // A block confirmation can arrive on either side of the replacement snapshot.
        internal void ReplaceTranscript(Action populate)
        {
            var notices = lines.Children().Select(entry => (Row)entry.ElementAt(1))
                .Where(row => row.Kind == RowKind.Notice && !row.PartOfTranscript).ToArray();
            ClearMessages(includeSystem: true);
            populate();
            foreach (var notice in notices) AddRow(notice);
        }

        internal void MarkDeleted(long? id, string placeholder)
        {
            for (int index = 0; index < lines.childCount; index++)
            {
                var row = (Row)lines.ElementAt(index).ElementAt(1);
                if (row.Kind != RowKind.Player) continue;
                if (id.HasValue ? row.MessageId != id || row.Deleted : !row.Deleted) continue;
                row.Deleted = true;
                row.AddToClassList("c3-chat-deleted");
                row.Text.enableRichText = false;
                row.Text.text = placeholder;
                if (!id.HasValue) row.ContextMenu = null;
            }
        }

        public void ClearMessages(bool includeSystem = false)
        {
            for (int index = lines.childCount - 1; index >= 0; index--)
            {
                var row = (Row)lines.ElementAt(index).ElementAt(1);
                if (includeSystem || row.Kind == RowKind.Player || row.PartOfTranscript)
                    lines.RemoveRowAt(index);
            }
            unpicked.RemoveAll(element => element.parent == null);
        }

        private void AddRow(Row row)
        {
            bool atBottom = history.scrollOffset.y >= history.verticalScroller.highValue - 1;
            if (HistoryCount >= HistoryLimit)
            {
                int trim = HistoryLimit == HistoryLines ? 16 : 1;
                for (int index = 0; index < trim; index++) lines.RemoveRowAt(0);
                unpicked.RemoveAll(element => element.parent == null);
            }

            lines.AddRow(row);
            if (!IsOpen && row.parent.pickingMode == PickingMode.Position)
            {
                row.parent.pickingMode = PickingMode.Ignore;
                unpicked.Add(row.parent);
            }
            UpdateFade();
            if (!IsOpen || atBottom) ScrollToLatest();
        }

        public void Open(bool alliesOnly = false, bool focusInput = true, string text = "")
        {
            // A pinned chat keeps the line its player left in it.
            if (!IsOpen || text.Length > 0) input.value = text;
            IsOpen = true;
            openedWithSlashFrame = text == "/" ? Time.frameCount : -1;
            EndCompletion();
            SetAlliesOnly(alliesOnly);
            EnableInClassList("c3-hud-chat-open", true);
            EnableInClassList("c3-hud-chat-closed", false);
            if (focusInput && !Persistent && layer == null) PushLayer();
            foreach (VisualElement element in unpicked) element.pickingMode = PickingMode.Position;
            unpicked.Clear();
            UpdateFade();
            ScrollToLatest();
            if (!focusInput) return;
            // Sending or closing first cancels the focus.
            focusPending = true;
            schedule.Execute(() =>
            {
                if (!focusPending || !IsOpen) return;
                focusPending = false;
                input.FocusInput();
                input.MoveCursorToEnd();
            }).ExecuteLater(1);
        }

        // Sent or cancelled: the line goes, and so does the keyboard. A pinned
        // chat stays shown.
        public void Dismiss()
        {
            if (Persistent)
            {
                input.value = string.Empty;
                return;
            }
            if (Pinned || heldOpen)
            {
                input.value = string.Empty;
                EndCompletion();
                focusPending = false;
                ReleaseFocus();
                CloseLayer();
                return;
            }
            Close();
        }

        // The keyboard goes back to the world at once; focus leaving closes an
        // unpinned chat.
        public void ReleaseFocus()
        {
            if (focusController?.focusedElement is VisualElement focused && Contains(focused)) focused.Blur();
            CheckFocusLeft();
        }

        private void Close()
        {
            IsOpen = false;
            focusPending = false;
            input.value = string.Empty;
            EndCompletion();
            // The hidden input lets go of the keyboard; the layer hands focus back.
            ReleaseFocus();
            CloseLayer();
            lines.Select(-1);
            // The same tree stays laid out: only the frame, skin, scrollbar
            // and input hide, so the lines keep their place.
            EnableInClassList("c3-hud-chat-open", false);
            EnableInClassList("c3-hud-chat-closed", true);
            frame.Query<VisualElement>().ForEach(element =>
            {
                if (element.pickingMode != PickingMode.Position) return;
                if (element.ClassListContains("c3-chat-action-row") || element.ClassListContains("c3-chat-action-button")) return;
                element.pickingMode = PickingMode.Ignore;
                unpicked.Add(element);
            });
            UpdateFade();
            ScrollToLatest();
        }

        public void Submit(bool alliesOnly = false)
        {
            string? message = Input.Trim();
            if (Commands != null) message = Commands.SubmitRendered(message, AddNotices, AddNotices);
            if (!string.IsNullOrEmpty(message)) MessageSubmitted?.Invoke(message, alliesOnly || AlliesOnly);
            Dismiss();
        }

        // Completes as far as the matches agree, then cycles through them in
        // the input on each further Tab.
        public void CompleteInput()
        {
            if (Commands == null) return;
            if (cycleLines.Count > 0 && cycleIndex >= 0 && Input == cycleLines[cycleIndex])
            {
                cycleIndex = (cycleIndex + 1) % cycleLines.Count;
                SetCompleted(cycleLines[cycleIndex]);
                return;
            }
            C3CommandCompletion completion = Commands.Complete(Input);
            if (completion.Candidates.Count == 0)
            {
                EndCompletion();
                if (completion.Line != Input) SetCompleted(completion.Line);
                return;
            }
            cycleLines = completion.Lines;
            cycleIndex = -1;
            if (completion.Line != Input) SetCompleted(completion.Line);
            else
            {
                cycleIndex = 0;
                SetCompleted(cycleLines[0]);
            }
        }

        private void SetCompleted(string line)
        {
            completedLine = line;
            Input = line;
            input.MoveCursorToEnd();
        }

        private void EndCompletion()
        {
            cycleLines = Array.Empty<string>();
            cycleIndex = -1;
            completedLine = null;
        }

        private void OnInputKeyDown(KeyDownEvent evt)
        {
            // The slash that opened the chat, delivered again once the input
            // has focus (macOS sends text after the key).
            if (evt.character == '/' && Input == "/" && openedWithSlashFrame >= 0 &&
                Time.frameCount - openedWithSlashFrame <= 2)
            {
                openedWithSlashFrame = -1;
                evt.StopImmediatePropagation();
                return;
            }
            // Tab itself goes through C3Layers; its text event types nothing.
            if (evt.keyCode == KeyCode.None && evt.character == '\t') evt.StopImmediatePropagation();
        }

        private void CheckFocusLeft()
        {
            if (!IsOpen || Persistent || pressed || focusPending || HasFocus) return;
            // A dialog above holds focus for now and hands it back when it goes.
            if (layer != null && !C3Layers.IsTopmost(this)) return;
            if (Pinned || heldOpen)
            {
                EndCompletion();
                CloseLayer();
            }
            else Close();
        }

        // An open match chat is the top UI layer while it takes text: it
        // takes Escape, and Tab stays in its input.
        private void PushLayer()
        {
            if (panel == null) return;
            layer = C3Layers.Push(this, () =>
            {
                if (!IsOpen) return false;
                Dismiss();
                return true;
            });
        }

        private Vector2 Clamp(Vector2 wanted) => new(
            Mathf.Clamp(wanted.x, MinimumSize.x, Mathf.Max(MinimumSize.x, maximumSize.x)),
            Mathf.Clamp(wanted.y, MinimumSize.y, Mathf.Max(MinimumSize.y, maximumSize.y)));

        private void ApplySize()
        {
            if (Persistent || size is not { } wanted)
            {
                style.width = StyleKeyword.Null;
                frame.style.height = StyleKeyword.Null;
                return;
            }
            Vector2 shown = Clamp(wanted);
            style.width = shown.x;
            frame.style.height = shown.y;
        }

        private void SetAlliesOnly(bool alliesOnly)
        {
            AlliesOnly = alliesOnly;
            UpdateCaption();
            EnableInClassList("c3-hud-chat-allies", alliesOnly);
        }

        private void CloseLayer()
        {
            layer?.Dispose();
            layer = null;
        }

        public void FocusInput() => input.FocusInput();

        private void UpdateCaption()
        {
            if (!ShowCaption)
            {
                input.prefix = string.Empty;
                C3UiText.Apply(input.PrefixLabel, string.Empty);
                return;
            }
            string fallback = AlliesOnly ? "Say to allies:" : "Say:";
            input.prefix = fallback;
            C3UiText.ApplyKey(input.PrefixLabel, AlliesOnly ? "chat.saytoally" : "chat.say", fallback);
        }

        private void ScrollToLatest()
        {
            followLatest = true;
            history.scrollOffset = new Vector2(0, history.verticalScroller.highValue);
            schedule.Execute(() =>
            {
                if (followLatest)
                    history.scrollOffset = new Vector2(0, history.verticalScroller.highValue);
            })
                .ExecuteLater(1);
        }

        // Open, every line shows; closed, the latest FeedLines fade with age.
        private void UpdateFade()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            C3HudFeedTiming timing = C3HudFeedTiming.Chat;
            int count = lines.childCount;
            for (int index = 0; index < count; index++)
            {
                VisualElement wrapper = lines.ElementAt(index);
                var row = (Row)wrapper.ElementAt(1);
                float opacity = IsOpen || row.KeepVisible ? 1
                    : index < count - FeedLines ? 0
                    : timing.Opacity(now - row.Created);
                if (wrapper.style.opacity.keyword != StyleKeyword.Undefined || wrapper.style.opacity.value != opacity)
                    wrapper.style.opacity = opacity;
            }
        }
    }
}
