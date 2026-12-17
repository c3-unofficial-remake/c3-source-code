// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Net
{
    // A server's send pacing per peer (C3SendPacer):
    // whether state that can wait should, and whether a bulk transfer may
    // queue more bytes now. In-process and recording peers are not paced.
    internal interface IC3SendPacing
    {
        bool Paces(int peerId);

        bool Congested(int peerId);

        // Reserves the bytes when the peer's queue has room for them.
        bool TryReserve(int peerId, int bytes);

        // A datagram of these bytes never arrived (C3StateDatagram).
        void Lost(int peerId, int bytes);

        // The peer's round trip; 0 for one not paced.
        int PingMilliseconds(int peerId);
    }
}
