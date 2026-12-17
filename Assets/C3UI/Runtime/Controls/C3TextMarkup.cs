// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.UIElements.Experimental;

namespace C3UI.Controls
{
    // Coordinator and player text as label rich text, in the two formats the
    // coordinator accepts and its web console renders: a
    // Markdown subset, or plain text whose web addresses link. Everything
    // else shows as written; only http and https addresses become links.
    public static class C3TextMarkup
    {
        // Paragraphs, line breaks, bold, italic, [text](url) and bare
        // addresses, with CommonMark's rules for where they start and end.
        // Links are underlined, in linkColour (C3TextColors, per background).
        public static string Markdown(string source, string linkColour)
        {
            var output = new StringBuilder(source.Length + 16);
            var paragraph = new StringBuilder();
            bool any = false;
            foreach (string raw in source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    any |= Flush(output, paragraph, any, linkColour);
                    continue;
                }
                if (paragraph.Length > 0) paragraph.Append('\n');
                paragraph.Append(line);
            }
            Flush(output, paragraph, any, linkColour);
            return output.ToString();
        }

        // A player's line: its addresses link, nothing else is markup.
        public static string Plain(string source, string linkColour)
        {
            var output = new StringBuilder(source.Length + 16);
            for (int index = 0; index < source.Length;)
            {
                if (BareUrl(source, index, out int end, out string? url))
                {
                    AppendLink(output, url!, Escape(source[index..end]), linkColour);
                    index = end;
                }
                else Escape(output, source[index++]);
            }
            return output.ToString();
        }

        public static string Escape(string text)
        {
            var output = new StringBuilder(text.Length);
            foreach (char character in text) Escape(output, character);
            return output.ToString();
        }

        // An absolute http or https address, as a link carries it; null otherwise.
        public static string? Url(string text)
        {
            if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
                return null;
            string url = uri.AbsoluteUri;
            return url.IndexOfAny(new[] { '"', '<', '>' }) < 0 ? url : null;
        }

        // A label's links open in the system browser and, under the pointer,
        // take the hover colour and show their address over the hovered spot;
        // the label takes rich text and the pointer for them. colour: the one
        // its text was built with.
        public static void Links(Label label, string colour, string hover, Action<string>? open = null)
        {
            open ??= Application.OpenURL;
            label.enableRichText = true;
            label.pickingMode = PickingMode.Position;
            // The tooltip's anchor: the hovered spot on the link's line, beside
            // the label rather than in it, since a label with children no
            // longer sizes to its text. The glyph post-processing callback
            // would give the link's own box, but setting it stops the text
            // engine raising link events.
            var anchor = new VisualElement { pickingMode = PickingMode.Ignore };
            anchor.style.position = Position.Absolute;
            C3Tooltip? tooltip = null;
            // The text as built while a link shows hovered; null otherwise.
            string? unhovered = null;
            string? hovered = null;
            void Hide()
            {
                if (tooltip?.Anchor == anchor) tooltip.Hide();
                // Text set meanwhile stays as set.
                if (unhovered != null && label.text == hovered) label.text = unhovered;
                unhovered = hovered = null;
            }
            label.RegisterCallback<PointerOverLinkTagEvent>(evt =>
            {
                if (Url(evt.linkID) is not { } url) return;
                Hide();
                Vector2 pointer = label.WorldToLocal(evt.position);
                float line = label.resolvedStyle.fontSize;
                VisualElement beside = label.hierarchy.parent;
                if (anchor.hierarchy.parent != beside) beside.hierarchy.Add(anchor);
                Rect shown = label.ChangeCoordinatesTo(beside, new Rect(pointer.x, pointer.y - line / 2, 0, line));
                anchor.style.left = shown.x;
                anchor.style.top = shown.y;
                anchor.style.width = shown.width;
                anchor.style.height = shown.height;
                unhovered = label.text;
                string tag = "<link=\"" + evt.linkID + "\"><color=";
                hovered = unhovered.Replace(tag + colour + ">", tag + hover + ">");
                label.text = hovered;
                tooltip ??= new C3Tooltip();
                tooltip.SetContent(C3TooltipContent.Text(url));
                tooltip.Show(anchor);
            });
            label.RegisterCallback<PointerOutLinkTagEvent>(_ => Hide());
            label.RegisterCallback<PointerLeaveEvent>(_ => Hide());
            label.RegisterCallback<DetachFromPanelEvent>(_ => Hide());
            label.RegisterCallback<PointerUpLinkTagEvent>(evt =>
            {
                if (Url(evt.linkID) is { } url) open(url);
            });
        }

        private static bool Flush(StringBuilder output, StringBuilder paragraph, bool separate, string? linkColour)
        {
            if (paragraph.Length == 0) return false;
            if (separate) output.Append("\n\n");
            Inline(output, paragraph.ToString(), linkColour);
            paragraph.Clear();
            return true;
        }

        private sealed class Node
        {
            public string Text = string.Empty;
            public char Delimiter;
            public int Length;
            public int Left;
            public bool CanOpen;
            public bool CanClose;
            public string Opens = string.Empty;
            public string Closes = string.Empty;
        }

        // CommonMark's emphasis: delimiter runs flank by the characters around
        // them, each closing run takes the nearest opening run of its
        // character, strong first, and runs between them stay literal, so the
        // tags always nest. links: false inside a link's own text.
        private static void Inline(StringBuilder output, string text, string? linkColour, bool links = true)
        {
            var nodes = new List<Node>();
            var literal = new StringBuilder();
            void Literal()
            {
                if (literal.Length == 0) return;
                nodes.Add(new Node { Text = literal.ToString() });
                literal.Clear();
            }
            void Linked(string url, string label)
            {
                Literal();
                var linked = new StringBuilder();
                AppendLink(linked, url, label, linkColour);
                nodes.Add(new Node { Text = linked.ToString() });
            }
            for (int index = 0; index < text.Length;)
            {
                char character = text[index];
                if (character == '\\' && index + 1 < text.Length && IsAsciiPunctuation(text[index + 1]))
                {
                    Escape(literal, text[index + 1]);
                    index += 2;
                }
                else if (character is '*' or '_')
                {
                    int end = index;
                    while (end < text.Length && text[end] == character) end++;
                    char before = index > 0 ? text[index - 1] : ' ';
                    char after = end < text.Length ? text[end] : ' ';
                    bool left = !char.IsWhiteSpace(after) &&
                        (!IsPunctuation(after) || char.IsWhiteSpace(before) || IsPunctuation(before));
                    bool right = !char.IsWhiteSpace(before) &&
                        (!IsPunctuation(before) || char.IsWhiteSpace(after) || IsPunctuation(after));
                    Literal();
                    nodes.Add(new Node
                    {
                        Delimiter = character,
                        Length = end - index,
                        Left = end - index,
                        CanOpen = character == '*' ? left : left && (!right || IsPunctuation(before)),
                        CanClose = character == '*' ? right : right && (!left || IsPunctuation(after))
                    });
                    index = end;
                }
                else if (links && character == '[' && LinkAt(text, index, out int end, out string label, out string target))
                {
                    var inner = new StringBuilder();
                    Inline(inner, label, null, links: false);
                    if (Url(target) is { } url) Linked(url, inner.ToString());
                    else
                    {
                        // As the console does, a link to anything but the web keeps only its text.
                        Literal();
                        nodes.Add(new Node { Text = inner.ToString() });
                    }
                    index = end;
                }
                else if (links && BareUrl(text, index, out int urlEnd, out string? bare))
                {
                    Linked(bare!, Escape(text[index..urlEnd]));
                    index = urlEnd;
                }
                else
                {
                    Escape(literal, character);
                    index++;
                }
            }
            Literal();

            var openers = new List<Node>();
            foreach (Node closer in nodes)
            {
                if (closer.Delimiter == default) continue;
                while (closer.CanClose && closer.Left > 0)
                {
                    int found = openers.Count - 1;
                    for (; found >= 0; found--)
                    {
                        Node candidate = openers[found];
                        if (candidate.Delimiter != closer.Delimiter) continue;
                        // The rule of 3: a run that could both open and close
                        // pairs only by lengths whose sum is no multiple of 3.
                        bool both = candidate.CanClose || closer.CanOpen;
                        if (both && (candidate.Length + closer.Length) % 3 == 0 &&
                            !(candidate.Length % 3 == 0 && closer.Length % 3 == 0))
                            continue;
                        break;
                    }
                    if (found < 0) break;
                    Node opener = openers[found];
                    openers.RemoveRange(found + 1, openers.Count - found - 1);
                    int used = opener.Left >= 2 && closer.Left >= 2 ? 2 : 1;
                    string tag = used == 2 ? "b" : "i";
                    opener.Opens = "<" + tag + ">" + opener.Opens;
                    closer.Closes += "</" + tag + ">";
                    opener.Left -= used;
                    closer.Left -= used;
                    if (opener.Left == 0) openers.RemoveAt(found);
                }
                if (closer.CanOpen && closer.Left > 0) openers.Add(closer);
            }

            foreach (Node node in nodes)
            {
                output.Append(node.Closes).Append(node.Text);
                if (node.Left > 0) output.Append(node.Delimiter, node.Left);
                output.Append(node.Opens);
            }
        }

        // An inline link as CommonMark reads one: [text](destination "title"),
        // the text's brackets balanced, the destination in <angle brackets>
        // or bare with balanced parentheses.
        private static bool LinkAt(string text, int start, out int end, out string label, out string target)
        {
            end = 0;
            label = target = string.Empty;
            int depth = 0;
            int close = -1;
            for (int index = start + 1; index < text.Length; index++)
            {
                if (text[index] == '\\') { index++; continue; }
                if (text[index] == '[') depth++;
                else if (text[index] == ']' && depth-- == 0) { close = index; break; }
            }
            if (close < 0 || close + 1 >= text.Length || text[close + 1] != '(') return false;
            int at = SkipSpace(text, close + 2);
            var destination = new StringBuilder();
            if (at < text.Length && text[at] == '<')
            {
                for (at++; ; at++)
                {
                    if (at >= text.Length || text[at] is '\n' or '<') return false;
                    if (text[at] == '>') { at++; break; }
                    if (text[at] == '\\' && at + 1 < text.Length && IsAsciiPunctuation(text[at + 1])) at++;
                    destination.Append(text[at]);
                }
            }
            else
            {
                int parentheses = 0;
                for (; at < text.Length; at++)
                {
                    char character = text[at];
                    if (character <= ' ') break;
                    if (character == '\\' && at + 1 < text.Length && IsAsciiPunctuation(text[at + 1]))
                    {
                        destination.Append(text[++at]);
                        continue;
                    }
                    if (character == '(') parentheses++;
                    else if (character == ')' && parentheses-- == 0) break;
                    destination.Append(character);
                }
                if (parentheses > 0) return false;
            }
            int beforeTitle = at;
            at = SkipSpace(text, at);
            if (at > beforeTitle && at < text.Length && text[at] is '"' or '\'' or '(')
            {
                char closing = text[at] == '(' ? ')' : text[at];
                for (at++; ; at++)
                {
                    if (at >= text.Length) return false;
                    if (text[at] == '\\') { at++; continue; }
                    if (text[at] == closing) { at++; break; }
                }
                at = SkipSpace(text, at);
            }
            if (at >= text.Length || text[at] != ')') return false;
            label = text[(start + 1)..close];
            target = destination.ToString();
            end = at + 1;
            return true;
        }

        // Spaces and at most one line break.
        private static int SkipSpace(string text, int at)
        {
            bool broke = false;
            while (at < text.Length && (text[at] is ' ' or '\t' || (text[at] == '\n' && !broke)))
            {
                broke |= text[at] == '\n';
                at++;
            }
            return at;
        }

        // A GFM autolink literal as micromark reads one (the console's
        // renderer): http:// or https:// after anything but an ASCII letter,
        // a domain whose last two segments hold no '_', then anything up to a
        // space or '<', less the trailing punctuation around it.
        private static bool BareUrl(string text, int start, out int end, out string? url)
        {
            end = start;
            url = null;
            if (start > 0 && text[start - 1] is >= 'a' and <= 'z' or >= 'A' and <= 'Z') return false;
            int scheme = At(text, start, "https://") ? 8 : At(text, start, "http://") ? 7 : 0;
            if (scheme == 0) return false;
            int domain = start + scheme;
            end = domain;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) &&
                   (text[end] is '-' or '.' or '_' || !IsPunctuation(text[end])))
                end++;
            string[] segments = text[domain..end].TrimEnd('.', '_').Split('.');
            if (segments[0].Length == 0 || segments[^1].Contains('_') ||
                (segments.Length > 1 && segments[^2].Contains('_')))
                return false;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != '<') end++;
            while (end > domain)
            {
                char last = text[end - 1];
                if (last is '!' or '"' or '\'' or '*' or ',' or '.' or ':' or '?' or '_' or '~' or ']')
                    end--;
                else if (last == ')' && Count(text, start, end, '(') < Count(text, start, end, ')'))
                    end--;
                else if (last == ';' && EntityStart(text, domain, end - 1) is var entity and >= 0)
                    end = entity;
                else if (last == ';')
                    end--;
                else break;
            }
            url = Url(text[start..end]);
            return url != null;
        }

        // Where an &name; ending at semicolon starts; -1 when none does.
        private static int EntityStart(string text, int from, int semicolon)
        {
            int at = semicolon - 1;
            while (at >= from && char.IsLetterOrDigit(text[at]) && text[at] < 0x80) at--;
            return at >= from && at < semicolon - 1 && text[at] == '&' ? at : -1;
        }

        private static bool At(string text, int start, string prefix) =>
            string.Compare(text, start, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0;

        private static int Count(string text, int start, int end, char character)
        {
            int count = 0;
            for (int index = start; index < end; index++)
                if (text[index] == character) count++;
            return count;
        }

        private static bool IsAsciiPunctuation(char character) =>
            character is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~';

        private static bool IsPunctuation(char character) => char.IsPunctuation(character) || char.IsSymbol(character);

        private static void AppendLink(StringBuilder output, string url, string label, string? colour)
        {
            output.Append("<link=\"").Append(url).Append("\">");
            if (colour != null) output.Append("<color=").Append(colour).Append('>');
            output.Append("<u>").Append(label).Append("</u>");
            if (colour != null) output.Append("</color>");
            output.Append("</link>");
        }

        // '<' is the one character that starts a tag.
        private static void Escape(StringBuilder output, char character)
        {
            if (character == '<') output.Append("<noparse><</noparse>");
            else output.Append(character);
        }
    }
}
