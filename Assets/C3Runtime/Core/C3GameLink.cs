// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Text.RegularExpressions;

namespace C3Runtime
{
    public enum C3GameLinkAction
    {
        Join,
        Watch
    }

    // A c3://join/<room> or c3://watch/<room> link.
    // The launcher, which shares this source, takes it from the system and
    // the player opens it.
    public sealed class C3GameLink
    {
        public const string Scheme = "c3";

        // The coordinator's room ids.
        private static readonly Regex RoomId = new("^[A-Za-z0-9_-]{1,64}$");

        private C3GameLink(C3GameLinkAction action, string room)
        {
            Action = action;
            Room = room;
        }

        public C3GameLinkAction Action { get; }
        public string Room { get; }

        public override string ToString() => $"{Scheme}://{Action.ToString().ToLowerInvariant()}/{Room}";

        public static bool IsLink(string argument) => argument.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

        // Null for anything but a join or watch of a valid room id. What
        // follows the room is dropped and named in warn.
        public static C3GameLink? Parse(string text, Action<string> warn)
        {
            if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme != Scheme) return null;
            C3GameLinkAction action;
            if (uri.Host == "join") action = C3GameLinkAction.Join;
            else if (uri.Host == "watch") action = C3GameLinkAction.Watch;
            else return null;

            string[] path = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (path.Length == 0 || !RoomId.IsMatch(path[0])) return null;
            if (path.Length > 1 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                warn($"{text} carries more than its room; the rest is ignored.");
            return new C3GameLink(action, path[0]);
        }
    }
}
