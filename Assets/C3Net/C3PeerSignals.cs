// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Concurrent;
using System.Collections.Generic;

namespace C3Net
{
    // A match session's peer-to-peer signaling (ICE candidates, handshakes):
    // what its GameNetworkingSockets links have to send, by the identity of
    // the peer it is for, and what peers sent, for the links to take in. The
    // links pump it when they poll; who carries the signals between
    // processes is the owner's (the game coordinator room, a child server's
    // stdin and stdout).
    public sealed class C3PeerSignals
    {
        private readonly ConcurrentQueue<byte[]> incoming = new();
        private readonly ConcurrentQueue<(string Peer, byte[] Signal)> outgoing = new();

        // A signal for the next link to poll; any thread.
        public void Deliver(byte[] signal) => incoming.Enqueue(signal);

        // The next signal to carry to a peer; any thread.
        public bool TryTake(out string peer, out byte[] signal)
        {
            if (outgoing.TryDequeue(out (string Peer, byte[] Signal) next))
            {
                (peer, signal) = next;
                return true;
            }

            peer = string.Empty;
            signal = System.Array.Empty<byte>();
            return false;
        }

        internal bool TryTakeIncoming(out byte[] signal) => incoming.TryDequeue(out signal!);

        internal void Send(string peer, byte[] signal) => outgoing.Enqueue((peer, signal));

        // Drops what a closed room or match left behind.
        public void Clear()
        {
            while (incoming.TryDequeue(out _))
            {
            }

            while (outgoing.TryDequeue(out _))
            {
            }
        }
    }
}
