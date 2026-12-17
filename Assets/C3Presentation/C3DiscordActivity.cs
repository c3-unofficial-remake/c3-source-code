// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Presentation
{
    // One Discord activity, as the Discord client's SET_ACTIVITY takes it.
    // Images are the asset keys uploaded to the Discord application.
    internal sealed record C3DiscordActivity
    {
        public string? Details { get; set; }
        public string? State { get; set; }
        public string LargeImage { get; set; } = C3DiscordAssets.Logo;
        public string? LargeText { get; set; }
        public string? SmallImage { get; set; }
        public string? SmallText { get; set; }
        // Discord counts the elapsed time up from here.
        public DateTimeOffset? Start { get; set; }
        public string? PartyId { get; set; }
        public int PartySize { get; set; }
        public int PartyMax { get; set; }
        // An https page; Discord buttons take no other links.
        public string? JoinUrl { get; set; }
        public string? JoinLabel { get; set; }

        public C3DiscordActivityPayload Payload() => new()
        {
            Details = Details == null ? null : Clip(Details),
            State = State == null ? null : Clip(State),
            Assets = new C3DiscordActivityAssets
            {
                LargeImage = LargeImage,
                LargeText = LargeText == null ? null : Clip(LargeText),
                SmallImage = SmallImage,
                SmallText = SmallText == null ? null : Clip(SmallText)
            },
            Timestamps = Start is { } start ? new C3DiscordActivityTimestamps { Start = start.ToUnixTimeSeconds() } : null,
            Party = PartyId != null && PartyMax > 0
                ? new C3DiscordActivityParty { Id = PartyId, Size = new[] { PartySize, PartyMax } }
                : null,
            Buttons = JoinUrl != null
                ? new[] { new C3DiscordActivityButton { Label = Clip(JoinLabel ?? "Join", 32), Url = JoinUrl } }
                : null
        };

        // Discord refuses the whole activity over one text longer than it
        // takes, or shorter than two characters.
        private static string Clip(string text, int maximum = 128)
        {
            if (text.Length > maximum) text = text.Substring(0, maximum - 1) + "…";
            return text.Length < 2 ? text.PadRight(2) : text;
        }
    }

    // The art the Discord application holds under these keys: the game's
    // logo, and a small mark of what the player does.
    internal static class C3DiscordAssets
    {
        public const string Logo = "logo";
        public const string Menu = "state_menu";
        public const string Room = "state_room";
        public const string Playing = "state_playing";
        public const string Spectating = "state_spectating";
        public const string Replay = "state_replay";
        public const string Editor = "state_editor";
        public const string Loading = "state_loading";
        public const string Browsing = "state_browsing";
        public const string Setup = "state_setup";
        public const string Campaign = "state_campaign";
        public const string Battle = "state_battle";
    }
}
