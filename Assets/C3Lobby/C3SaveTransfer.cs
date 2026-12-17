// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Net;

namespace C3Lobby
{
    // A room sends a save whole over its GameNetworkingSockets link, on a
    // lane of its own (C3Transfer): the receiver asks
    // for a file with a transfer id (SaveWanted). Online the link is the
    // room's peer-to-peer link (C3RoomPeers), on the LAN the lobby's own
    // connection.
    internal static class C3SaveLane
    {
        public const int Lane = 1;

        // A link with the lobby's lane first and the save lane after it.
        public static C3GnsLink CreateLink(C3PeerSignals? signals = null) =>
            new(new[] { 0, 1 }, new ushort[] { 1, 1 }, signals);
    }

    // Where a coordinator room's save lane runs: the room's peer-to-peer
    // link (C3RoomPeers), by member.
    public interface IC3SavePeers
    {
        bool SendSave(string member, byte[] data, int length);
        bool TryGetSaveStats(string member, out C3LinkStats stats);
        bool SetSaveRate(string member, int minBytesPerSecond, int maxBytesPerSecond);
        event Action<string, byte[]>? SaveReceived;
    }

    // An online room's peer-to-peer link, which carries its match server's
    // ICE signals once the server is up (C3RoomPeers).
    internal interface IC3MatchServerPeers
    {
        void AttachMatchServer(C3World.C3ServerProcess server);
    }
}
