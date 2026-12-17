// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Lobby;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // When a hosted room gives up its lobby or match for a fresh one
    // (Hosted rooms). Times are in seconds on any clock
    // that only goes forward.
    internal sealed class C3HostedRoomOccupancy
    {
        // A match with no player left waits this long in real time for its
        // dropped players, paused or not.
        public static readonly TimeSpan DropWait = C3MatchPlayersServer.AbsenceTimeout;

        // A player was in the lobby since it opened, or since the server
        // was back in its room.
        private bool occupied;
        // When the started match last lost its last player, until one is back.
        private double? emptySince;

        // A fresh lobby: nobody has been in it yet.
        public void Opened()
        {
            occupied = false;
            emptySince = null;
        }

        // Back in a room the coordinator created again, nobody else is in it
        // yet: its players come back on their own, as new members, so an
        // empty lobby after a rejoin is no "last player left".
        public void Rejoined() => occupied = false;

        // Whether a player is in the room: a member other than the server
        // and its external spectators, who watch and hold nothing.
        public static bool PlayersIn(IReadOnlyList<C3CentralMember> members)
        {
            foreach (C3CentralMember member in members)
                if (!member.server && !member.spectator) return true;
            return false;
        }

        // Each frame before Start: why the lobby resets now, or null to keep it.
        public string? UpdateLobby(bool playersIn)
        {
            if (playersIn) occupied = true;
            return occupied && !playersIn ? "the last player left" : null;
        }

        // Each frame of a started match: why the room gives it up now, or
        // null to keep it. players: its match server, null until it serves;
        // roomPlayersIn: PlayersIn of the room, whose players are the
        // match's until its world runs, as those still loading are in no
        // match yet.
        public string? UpdateMatch(double now, bool humanSeats, C3MatchPlayersServer? players, bool holdingStart,
            bool roomPlayersIn) =>
            UpdateMatch(now, humanSeats,
                decided: players?.MatchDecided ?? false,
                anyoneIn: roomPlayersIn || players?.ConnectedPlayers > 0,
                playerIn: players?.AnyonePlayingConnected == true || (players == null || holdingStart) && roomPlayersIn,
                dropped: players?.AnySeatCountingDown ?? false);

        // humanSeats: the roster seats a human player; decided: the match
        // has its result; anyoneIn: a human in the room or connected to the
        // match, out or not; playerIn: a connected human whose countries
        // still play; dropped: a seat that lost its connection still counts
        // down to its surrender. One that left on purpose is waited for by
        // nobody.
        public string? UpdateMatch(double now, bool humanSeats, bool decided, bool anyoneIn, bool playerIn,
            bool dropped)
        {
            // A match of bots plays to its result, whose grace ends it.
            if (!humanSeats) return null;
            // A result's grace ends a match someone is in.
            if (decided) return anyoneIn ? null : "it has a result and nobody is in it";
            if (playerIn)
            {
                if (emptySince != null) Debug.Log("Hosted room: a player is back; the match goes on.");
                emptySince = null;
                return null;
            }

            if (!dropped) return "no player is left in it";
            if (emptySince == null)
            {
                emptySince = now;
                Debug.Log(FormattableString.Invariant(
                    $"Hosted room: no player is left; keeping the match {DropWait.TotalMinutes:0} min for its dropped players."));
            }

            return now - emptySince.Value < DropWait.TotalSeconds ? null : "nobody came back to its match";
        }
    }
}
