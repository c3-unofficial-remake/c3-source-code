// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Lobby;
using C3Runtime;
using C3World;

namespace C3Presentation
{
    // The match this session's player hosts on its child server: its launch
    // and its start, so a server that stopped unexpectedly resumes
    // (C3HostLaunch.Resume).
    public sealed class C3MatchHosting : IDisposable
    {
        private (C3Match? Match, C3HostLaunch Launch, C3LobbyStart Start, C3LobbySummary Summary)? hosted;

        // Null until its launch joined the match.
        internal (C3Match? Match, C3HostLaunch Launch, C3LobbyStart Start, C3LobbySummary Summary)? Hosted => hosted;

        internal void Launch(C3HostLaunch launch, C3LobbyStart start, C3LobbySummary summary) =>
            hosted = (null, launch, start, summary);

        // The launch joined its match, unless another took its place.
        internal void Joined(C3HostLaunch launch, C3Match joined)
        {
            if (hosted is { } current && current.Launch == launch)
                hosted = (joined, launch, current.Start, current.Summary);
        }

        internal void Release() => hosted = null;

        public void Dispose() => Release();
    }
}
