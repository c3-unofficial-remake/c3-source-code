// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Lobby
{
    // A room host whose match server resumed tells its members where the
    // match goes on (C3LobbyMatchServerMoved): every member now, each member
    // that enters later (a rejoin enters the room anew), and all of them again
    // once the host is back in a room the coordinator opened again. The owner
    // disposes it with the match.
    internal sealed class C3MatchServerAnnouncement : IDisposable
    {
        private readonly C3CentralRoom room;
        private readonly byte[] packet;
        private readonly HashSet<string> told = new();

        public C3MatchServerAnnouncement(C3CentralRoom room, string serverAddress, ushort port)
        {
            this.room = room;
            packet = C3LobbyMatchServerMoved.Packet(serverAddress, port);
            room.MembersChanged += Tell;
            room.JoinedRoom += TellAgain;
            Tell();
        }

        public void Dispose()
        {
            room.MembersChanged -= Tell;
            room.JoinedRoom -= TellAgain;
        }

        private void TellAgain()
        {
            told.Clear();
            Tell();
        }

        private void Tell()
        {
            if (!room.Joined || room.IsClosed) return;
            told.RemoveWhere(member => room.Member(member) == null);
            foreach (C3CentralMember member in room.Members)
            {
                if (member.member == room.You || !told.Add(member.member)) continue;
                room.SendLobby(member.member, packet);
            }
        }
    }
}
