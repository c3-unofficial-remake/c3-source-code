// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading.Tasks;

namespace C3World
{
    // How a player left a match that was not decided for it yet.
    internal enum C3MatchLeft
    {
        Left,
        HostGone,
        LostConnection
    }

    // The online service's record of its rooms' matches,
    // kept by online play; a build without it records none.
    internal interface IC3MatchReports
    {
        // Null when the record could not start: the match plays on unrecorded.
        IC3ServerMatchReport? Server(C3ServerSession session, Guid matchId, IWorldSource source);

        // A room's record, reported as the credential's holder.
        IC3MatchReportTarget Target(Uri coordinator, string coordinatorToken, string credential, string room);
    }

    // Where a room's match is recorded.
    internal interface IC3MatchReportTarget
    {
        IC3ClientMatchReport Client(C3ClientSession session, IWorldSource source, WorldBootstrap world);
    }

    // A player's own record of its match.
    internal interface IC3ClientMatchReport : IDisposable
    {
        void Loaded();
        void Left(C3MatchLeft how);
    }

    // The match server's record of its match, which it sends once it knows
    // the room.
    internal interface IC3ServerMatchReport : IDisposable
    {
        // The record's start while it is being sent.
        Task? Pending { get; }

        // roomMembers: null keeps the ones it has.
        void Connect(IC3MatchReportTarget target, string[]? roomMembers = null);

        void Stopped();

        // Every frame, paused too: the live score on the wall clock.
        void Update(double now);

        // The match file is closed at path: its hash goes after the end.
        void Recorded(string path);
    }
}
