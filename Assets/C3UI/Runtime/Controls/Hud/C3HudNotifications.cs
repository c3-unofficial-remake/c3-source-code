// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // The original's log-message stack: newest at the bottom, at most eight
    // lines, each fading in and out on its own. Notices are white, warnings
    // pulse between white and red, errors are red. While Clickable, a line
    // with a place shows a mark and takes a click, which the original's
    // lines never do.
    [UxmlElement]
    public partial class C3HudNotifications : VisualElement
    {
        private readonly C3NotificationFeedModel model = new();
        private readonly VisualElement[] rows = new VisualElement[C3NotificationFeedModel.MaximumLines];
        private readonly Label[] names = new Label[C3NotificationFeedModel.MaximumLines];
        // A line naming a player in its colour, word by word: the row wraps
        // them within the feed as a plain line's text wraps, and its mark
        // follows the last word.
        private readonly List<Label>[] words = new List<Label>[C3NotificationFeedModel.MaximumLines];
        private readonly ulong[] laidOut = new ulong[C3NotificationFeedModel.MaximumLines];
        // The line each row's data names (LineData), 0 for none.
        private readonly ulong[] tagged = new ulong[C3NotificationFeedModel.MaximumLines];
        private const float WordSpace = 4;
        private readonly Label[] labels = new Label[C3NotificationFeedModel.MaximumLines];
        private readonly C3HudPlaceMark[] marks = new C3HudPlaceMark[C3NotificationFeedModel.MaximumLines];
        // The hovered line, which stays under the pointer as older lines
        // leave above it; 0 for none.
        private ulong hovered;
        private bool clickable;
        private readonly Label matchEnd = new()
        {
            name = "match-ends-in", enableRichText = false, pickingMode = PickingMode.Ignore
        };
        private readonly VisualElement dropped = new() { name = "players-dropped", pickingMode = PickingMode.Ignore };
        private readonly VisualElement requests = new() { name = "spectator-requests", pickingMode = PickingMode.Ignore };
        // The passing notices; the held lines below stay when it hides.
        private readonly VisualElement feed = new() { name = "notices", pickingMode = PickingMode.Ignore };
        private readonly Label progress = new()
        {
            name = "progress", enableRichText = false, pickingMode = PickingMode.Ignore
        };

        public C3HudNotifications()
        {
            AddToClassList("c3-hud-notifications");
            pickingMode = PickingMode.Ignore;
            for (int index = 0; index < labels.Length; index++)
            {
                labels[index] = new Label { enableRichText = false, pickingMode = PickingMode.Ignore };
                labels[index].style.display = DisplayStyle.None;
                rows[index] = new VisualElement { pickingMode = PickingMode.Ignore };
                rows[index].style.flexDirection = FlexDirection.Row;
                names[index] = new Label { enableRichText = false, pickingMode = PickingMode.Ignore };
                words[index] = new List<Label>();
                names[index].style.display = DisplayStyle.None;
                marks[index] = new C3HudPlaceMark();
                marks[index].style.display = DisplayStyle.None;
                // A row is as wide as its text and never wider than the feed,
                // so the world beside it keeps the pointer.
                rows[index].style.alignSelf = Align.FlexStart;
                rows[index].style.maxWidth = Length.Percent(100);
                rows[index].style.flexWrap = Wrap.Wrap;
                rows[index].Add(labels[index]);
                rows[index].Add(names[index]);
                rows[index].Add(marks[index]);
                int line = index;
                rows[index].RegisterCallback<PointerEnterEvent>(_ => Hover(line, true));
                rows[index].RegisterCallback<PointerLeaveEvent>(_ => Hover(line, false));
                rows[index].RegisterCallback<ClickEvent>(evt => OnClick(line, evt));
                C3UI.Scripting.C3UiCells.Set(rows[index], (button, _, _) => Press(line, button));
                feed.Add(rows[index]);
            }
            Add(feed);

            progress.style.display = matchEnd.style.display = DisplayStyle.None;
            Add(dropped);
            Add(requests);
            Add(progress);
            Add(matchEnd);
            schedule.Execute(Refresh).Every(33);
        }

        public C3NotificationFeedModel Model => model;

        // A click on a line with a place, or on its mark.
        public event System.Action<C3HudPlace>? PlaceClicked;

        // Whether lines with a place take clicks: off under the Helpers rule.
        public bool Clickable
        {
            get => clickable;
            set
            {
                if (clickable == value) return;
                clickable = value;
                Refresh();
            }
        }

        private bool TakesClick(int line) => clickable && line < model.Count && model[line].Place.HasValue;

        private void Hover(int line, bool entered)
        {
            if (line >= model.Count) return;
            if (entered) hovered = model[line].Serial;
            else if (hovered == model[line].Serial) hovered = 0;
            Refresh();
        }

        private void OnClick(int line, ClickEvent evt)
        {
            if (evt.button != 0 || !TakesClick(line)) return;
            evt.StopPropagation();
            PlaceClicked?.Invoke(model[line].Place!.Value);
        }

        // A script's press of a line (ui.press), as a click on it.
        private void Press(int line, int button)
        {
            if (button == 0 && TakesClick(line)) PlaceClicked?.Invoke(model[line].Place!.Value);
        }

        // The data a line's row carries (C3UiData), which a script finds it by
        // wherever older lines move it.
        public static string LineData(ulong serial) => "notice:" + serial.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Hides the passing notices, such as the hint to open the chat, while
        // the game menu holds the chat open over them; the held lines stay.
        public bool FeedHidden { set => feed.style.display = value ? DisplayStyle.None : DisplayStyle.Flex; }

        public void Clear()
        {
            model.Clear();
            ShowMatchEnd(null);
            ShowDropped(System.Array.Empty<string>());
            ShowRequests(System.Array.Empty<string>());
            Refresh();
        }

        // A live countdown cannot expire or be crowded out by transient notices.
        public void ShowMatchEnd(string? text)
        {
            matchEnd.text = text;
            matchEnd.style.display = text == null ? DisplayStyle.None : DisplayStyle.Flex;
        }

        // One line per dropped player, held as the match end's countdown is.
        public void ShowDropped(System.Collections.Generic.IReadOnlyList<string> lines) => Hold(dropped, lines);

        // One line per request to watch the host has yet to answer.
        public void ShowRequests(System.Collections.Generic.IReadOnlyList<string> lines) => Hold(requests, lines);

        private static void Hold(VisualElement held, System.Collections.Generic.IReadOnlyList<string> lines)
        {
            while (held.childCount > lines.Count) held.RemoveAt(held.childCount - 1);
            while (held.childCount < lines.Count)
                held.Add(new Label { enableRichText = false, pickingMode = PickingMode.Ignore });
            for (int index = 0; index < lines.Count; index++) ((Label)held[index]).text = lines[index];
        }

        // A notice line that stays while work goes on behind the match, such
        // as a save coming down from its server; null hides it.
        public void ShowProgress(string? text)
        {
            progress.text = text;
            progress.style.display = text == null ? DisplayStyle.None : DisplayStyle.Flex;
        }

        public void Add(string text, C3NotificationKind kind, C3LogMessage message = C3LogMessage.None,
            ulong subjectEntityId = 0, C3HudPlace? place = null)
        {
            if (model.Add(text, kind, message, C3LogMessages.AllowsDuplicates(message), Time.realtimeSinceStartupAsDouble,
                    subjectEntityId: subjectEntityId, place: place))
                Refresh();
        }

        public void AddNamed(string name, Color colour, string template, C3HudPlace? place = null)
        {
            int at = template.IndexOf("%from%", System.StringComparison.Ordinal);
            if (at < 0)
            {
                Add(template, C3NotificationKind.Notice, place: place);
                return;
            }
            string prefix = template[..at], suffix = template[(at + 6)..];
            if (model.Add(prefix + name + suffix, C3NotificationKind.Notice, C3LogMessage.Custom, true,
                Time.realtimeSinceStartupAsDouble, name, colour, prefix, suffix, place: place)) Refresh();
        }

        private void Refresh()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            C3HudFeedTiming timing = C3HudFeedTiming.Notifications;
            model.Expire(now, timing);
            // The original's Sin(GetCurrentTime*7) between white and red.
            Color warning = Color.Lerp(Color.white, Color.red, 0.5f + 0.5f * Mathf.Sin((float)now * 7f));
            for (int index = 0; index < labels.Length; index++)
            {
                VisualElement row = rows[index];
                Label label = labels[index];
                if (index >= model.Count)
                {
                    C3UI.Scripting.C3UiData.Set(row, null);
                    tagged[index] = 0;
                    row.style.display = label.style.display = names[index].style.display =
                        marks[index].style.display = DisplayStyle.None;
                    laidOut[index] = 0;
                    row.pickingMode = PickingMode.Ignore;
                    row.RemoveFromClassList("c3-hud-notification-hover");
                    continue;
                }

                ref readonly C3NotificationFeedModel.Line line = ref model[index];
                if (tagged[index] != line.Serial)
                {
                    tagged[index] = line.Serial;
                    C3UI.Scripting.C3UiData.Set(row, LineData(line.Serial));
                }
                if (line.Name == null && !ReferenceEquals(label.text, line.Text)) label.text = line.Text;
                LayOut(index, line);
                names[index].style.color = line.NameColour;
                row.style.display = DisplayStyle.Flex;
                row.EnableInClassList("c3-hud-notification-warning", line.Kind == C3NotificationKind.Warning);
                row.EnableInClassList("c3-hud-notification-error", line.Kind == C3NotificationKind.Error);
                bool takesClick = TakesClick(index);
                bool hover = takesClick && hovered == line.Serial;
                row.pickingMode = takesClick ? PickingMode.Position : PickingMode.Ignore;
                row.EnableInClassList("c3-hud-notification-hover", hover);
                marks[index].style.display = takesClick ? DisplayStyle.Flex : DisplayStyle.None;
                label.style.display = line.Name == null ? DisplayStyle.Flex : DisplayStyle.None;
                float opacity = timing.Opacity(now - line.Created);
                label.style.opacity = names[index].style.opacity = marks[index].style.opacity = opacity;
                foreach (Label word in words[index]) word.style.opacity = opacity;
                bool pulsing = line.Kind == C3NotificationKind.Warning && !hover;
                label.style.color = pulsing ? warning : new StyleColor(StyleKeyword.Null);
                // The mark takes the line's colour; the stylesheet's (hover,
                // error) shows on the label from its next layout.
                if (takesClick)
                    marks[index].Paint(pulsing ? warning : label.resolvedStyle.color,
                        line.Kind == C3NotificationKind.Warning);
            }
        }

        // Splits a named line into its words once, the name one of them in
        // its colour; a word followed by a space keeps that space after it,
        // so a word that wraps starts its line flush.
        private void LayOut(int index, in C3NotificationFeedModel.Line line)
        {
            if (laidOut[index] == line.Serial) return;
            laidOut[index] = line.Serial;
            VisualElement row = rows[index];
            List<Label> shown = words[index];
            foreach (Label word in shown) word.RemoveFromHierarchy();
            Label name = names[index];
            name.RemoveFromHierarchy();
            if (line.Name == null)
            {
                name.style.display = DisplayStyle.None;
                row.Insert(row.IndexOf(marks[index]), name);
                return;
            }
            int used = 0;
            VisualElement? last = null;
            void Place(VisualElement piece, bool spaced)
            {
                if (spaced && last != null) last.style.marginRight = WordSpace;
                piece.style.marginRight = 0;
                row.Insert(row.IndexOf(marks[index]), piece);
                last = piece;
            }
            void Words(string text)
            {
                bool spaced = false;
                int start = 0;
                for (int at = 0; at <= text.Length; at++)
                {
                    if (at < text.Length && !char.IsWhiteSpace(text[at])) continue;
                    if (at > start)
                    {
                        if (used == shown.Count)
                            shown.Add(new Label { enableRichText = false, pickingMode = PickingMode.Ignore });
                        Label word = shown[used++];
                        word.text = text[start..at];
                        Place(word, spaced);
                        spaced = false;
                    }
                    if (at < text.Length) spaced = true;
                    start = at + 1;
                }
                if (spaced && last != null) last.style.marginRight = WordSpace;
            }
            Words(line.Prefix ?? string.Empty);
            name.text = line.Name;
            name.style.display = DisplayStyle.Flex;
            Place(name, false);
            Words(line.Suffix ?? string.Empty);
            // A last word followed by the mark keeps its gap from the
            // stylesheet's mark margin.
            if (last != null) last.style.marginRight = 0;
            shown.RemoveRange(used, shown.Count - used);
        }
    }
}
