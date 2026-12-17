// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using UnityEngine;

namespace C3Presentation
{
    // When a hosted room asked to drain may quit (Hosted rooms): never during a match, as soon as nobody is in its
    // lobby, and once players kept in the lobby had LobbyWait since the
    // request. Times are in seconds on any clock that only goes forward.
    internal sealed class C3HostedRoomDrain
    {
        public static readonly TimeSpan LobbyWait = TimeSpan.FromMinutes(10);
        private double nextFileCheck;
        private double? requestedAt;

        public bool Requested => requestedAt != null;

        public void Request(double now) => requestedAt ??= now;

        public void CheckFile(double now, string drainFile, DateTime started)
        {
            if (Requested || drainFile.Length == 0 || now < nextFileCheck) return;
            nextFileCheck = now + 1;
            if (File.Exists(drainFile) && File.GetLastWriteTimeUtc(drainFile) > started) Begin(now);
        }

        public void Begin(double now)
        {
            if (Requested)
            {
                Debug.Log("Hosted room: already draining.");
                return;
            }

            Request(now);
            Debug.Log(FormattableString.Invariant(
                $"Hosted room: draining; quitting once no match runs and its lobby is empty, or {LobbyWait.TotalMinutes:0} min from now with only a lobby."));
        }

        // Whether a started match holds a drain: a player is in it or may
        // still rejoin it, or someone watches it. One nobody plays or watches,
        // such as a match of bots, loses nobody.
        public static bool MatchHeld(bool matchStarted, bool playersIn, int mayRejoin, int watchers = 0) =>
            matchStarted && (playersIn || mayRejoin > 0 || watchers > 0);

        // matchRunning: a match being prepared or one whose server still
        // runs that a player holds (MatchHeld). lobbyOccupied: players
        // besides the server in its room.
        public bool MayQuit(double now, bool matchRunning, bool lobbyOccupied) =>
            requestedAt != null && !matchRunning &&
            (!lobbyOccupied || now - requestedAt >= LobbyWait.TotalSeconds);
    }
}
