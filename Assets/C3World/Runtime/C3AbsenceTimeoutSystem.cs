// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3World
{
    // Drives the disconnected players' absence clock every frame
    // (C3MatchPlayersServer.UpdateAbsence) at its rate (C3AbsenceClock);
    // the start hold gives up on
    // silent players instead. It also drives a hosted
    // match's grace after its result (C3MatchControlServer.UpdateEndGrace),
    // the coordinator's live score (C3MatchControlServer.UpdateReports)
    // and a pause's timed resume
    // (C3MatchControlServer.UpdateAutoResume), the replies of typed
    // server commands and the players' round trips in the roster
    // (C3MatchPlayersServer.UpdatePings). Runs in the initialization
    // group, so it also sees the paused frames.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(C3NetworkTransportSystem))]
    public partial class C3AbsenceTimeoutSystem : SystemBase
    {
        private C3MatchPlayersServer? players;
        private C3MatchControlServer? control;

        internal void Configure(C3MatchPlayersServer matchPlayers, C3MatchControlServer matchControl)
        {
            players = matchPlayers;
            control = matchControl;
        }

        protected override void OnUpdate()
        {
            if (players == null) return;
            players.UpdateAbsence(control!.AbsenceRate);
            players.UpdatePings();
            if (control.HoldingStart) control.GiveUpOnSilentPlayers();
            control.UpdateEndGrace();
            control.UpdateReports();
            control.UpdateAutoResume();
            control.SendCommandReplies();
        }
    }
}
