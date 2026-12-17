// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Presentation;
using C3UI.Localization;
using C3World;

namespace C3Runtime
{
    // Online play through the game coordinator, which
    // composes itself into the process (C3Process.ComposeOnline). A build
    // without it plays on the LAN and offline only.
    internal interface IC3Online
    {
        IC3MatchReports Reports { get; }

        // Takes an online host's room over once its host left (C3HeadlessHost).
        C3TakeOverRoom TakeOverRoom(C3Process process);

        // With the process entry: what runs on its own, as a hosted room's server.
        void Start(C3Process process);

        // A session's online play: the coordinator's rooms.
        IC3RoomConnector Play(C3Process process, C3UiText text, C3MatchRuntime match);
    }
}
