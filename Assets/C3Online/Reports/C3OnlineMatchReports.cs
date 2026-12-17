// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Lobby;

namespace C3World
{
    internal sealed class C3OnlineMatchReports : IC3MatchReports
    {
        public IC3ServerMatchReport? Server(C3ServerSession session, Guid matchId, IWorldSource source)
        {
            C3MatchReportServer? report = null;
            C3OnlineMatchReport.Try(() => report = new C3MatchReportServer(session, matchId, source));
            return report;
        }

        public IC3MatchReportTarget Target(Uri coordinator, string coordinatorToken, string credential, string room) =>
            new C3MatchReportDestination(coordinator, coordinatorToken, credential, room);
    }
}
