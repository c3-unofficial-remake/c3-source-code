// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Presentation
{
    // Which player holds a hosted room's match host role (Requirement: the controller). The coordinator names a new controller
    // once the old one is gone from the room, which a dropped connection
    // also causes. The match moves its host role to the named player only
    // once the host has really left: at once when its seat is released (it
    // left the match or surrendered its seat), after the room's drop wait
    // when it dropped and did not come back. Until then nobody else
    // controls the match. Times are in seconds on any clock that only goes
    // forward.
    internal sealed class C3HostedMatchHost
    {
        // Since when the host has had no match connection.
        private double? droppedSince;

        // Each frame of a started match. named: the roster player the
        // coordinator names controller, null while it names none the match
        // knows, which leaves the role where it is.
        public void Update(double now, int? named, C3World.C3MatchPlayersServer players)
        {
            int? host = players.Host;
            if (host is not int current || players.SeatConnected(current) || players.SeatReleased(current))
                droppedSince = null;
            else droppedSince ??= now;
            if (named is not int controller || controller == host) return;
            if (droppedSince is { } since && now - since < C3HostedRoomOccupancy.DropWait.TotalSeconds) return;
            if (host is int seated && players.SeatConnected(seated) && !players.SeatReleased(seated)) return;
            droppedSince = null;
            players.SetHost(controller);
        }
    }
}
