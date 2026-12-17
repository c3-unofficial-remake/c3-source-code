// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Net;

namespace C3Lobby
{
    // A lobby's link over an online room, which online
    // play provides: the room's members are its connections, its host may
    // leave or hand it over, and a hosted room's controller kicks through it.
    internal interface IC3RoomLink : IC3NetworkLink
    {
        // This member's id and the host's.
        string You { get; }
        string Host { get; }

        // A hosted room's controller; empty in a player-hosted room.
        string Controller { get; }

        // A dropped socket that its owner joins again.
        bool Rejoins { get; }

        // The host changed, after the link moved its host connection.
        event Action<string>? HostChanged;

        // Back in the room after the socket dropped.
        event Action? JoinedRoom;

        event Action? Kicked;

        // The socket is gone, and why.
        event Action<string>? Closed;

        uint ConnectHost();
        bool TryGetConnection(string member, out uint connection);
        bool TryGetMember(uint connection, out string member);
        bool HasMember(string member);

        // The member with this nickname, null for none.
        string? MemberNamed(string nickname);

        void HandOver(string member);

        // completed: null once kicked, else the refusal.
        void Kick(string member, string? controller, Action<string?> completed);
    }
}
