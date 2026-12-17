// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Net
{
    // The state lane's datagrams: a network connection
    // gets the latest-value tracks (unit activity, combat, movement keys)
    // unreliably, each datagram within one link packet, so a loss costs one
    // packet and nothing waits behind it. The server learns what arrived from
    // the client's acks and brings an entity whose datagram was lost up to
    // date with its latest state, as it does a stale one.
    //
    //   datagram := u16 sequence, varint tick, varint ticksPerSecond,
    //               varint count, item*
    //   item     := byte tag, then a state record (Record) or an entity id
    //               and its movement key (Key)
    //   ack      := u16 newest applied sequence, u32+u32 history: bit n is
    //               the sequence n + 1 before the newest
    //
    // A client applies datagrams in sequence order and acks only those it
    // applied: one older than the newest it applied is dropped, unacked, so
    // the server counts it lost.
    internal static class C3StateDatagram
    {
        // Fits one link packet with GameNetworkingSockets' headers.
        public const int MaximumBytes = 1100;
        public const int HeaderBytes = 2 + 10 + 5 + 5;
        public const int AckBytes = 2 + 8;
        public const byte Record = 1;
        public const byte Key = 2;
        // Acks reach this far back.
        public const int History = 64;

        // Whether sequence a comes after b, across the wrap.
        public static bool Newer(ushort a, ushort b) => a != b && (ushort)(a - b) < 0x8000;
    }

    // What a client acks (C3StateDatagram): the newest datagram it applied
    // whole and the history behind it. One it skipped, or applied only in
    // part, keeps its bit clear, so the server counts it lost.
    internal struct C3DatagramAcks
    {
        public bool Any;
        public ushort Newest;
        public ulong History;

        public void Applied(ushort sequence)
        {
            if (!Any)
            {
                Any = true;
                Newest = sequence;
                History = 0;
                return;
            }

            if (!C3StateDatagram.Newer(sequence, Newest))
            {
                int behind = (ushort)(Newest - sequence);
                if (behind >= 1 && behind <= C3StateDatagram.History) History |= 1UL << (behind - 1);
                return;
            }

            int ahead = (ushort)(sequence - Newest);
            History = ahead > C3StateDatagram.History ? 0
                : ahead == C3StateDatagram.History ? 1UL << (ahead - 1)
                : History << ahead | 1UL << (ahead - 1);
            Newest = sequence;
        }
    }
}
