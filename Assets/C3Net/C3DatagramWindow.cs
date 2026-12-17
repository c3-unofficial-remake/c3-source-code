// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;

namespace C3Net
{
    // One connection's state datagrams in flight (C3StateDatagram), by
    // sequence, with the entities each carried. An ack clears what it covers;
    // a datagram is lost when an ack that reaches it lacks it and three newer
    // ones were acked past it, when no ack came within the timeout, or when
    // its slot is needed again. Lost hands over its entities and bytes.
    //
    // The timeout is TCP's (RFC 6298) on the time from a datagram to its ack,
    // in ticks: the smoothed time and four times its deviation. The client
    // acks once an update, so that time holds its frames as well as the
    // round trip. Until an ack has timed one, the round trip sets it. A
    // datagram is never resent, so an ack that comes after its timeout still
    // times it, and the slow ones a timeout cut short count too. Each round
    // of timeouts doubles the timeout until an ack comes in time, and nothing
    // times out before the client's first ack: a client still loading its
    // snapshot acks late, and every false loss would cost exact keys.
    internal sealed class C3DatagramWindow
    {
        // Holds the tick a whole army sets off for a spectator (about a
        // thousand datagrams in a 45k fight): what does not fit goes stale
        // and costs a refresh several times its bytes.
        public const int Size = 2048;
        // Passed over by this many newer acked ones, a datagram is lost: the
        // client applies them in order and never acks a late one.
        private const int Reorder = 3;

        private readonly Slot[] slots = new Slot[Size];
        private readonly List<ulong>[] entities = new List<ulong>[Size];

        public delegate void LostHandler(List<ulong> entities, int bytes);

        public ushort Next;

        public int Pending { get; private set; }

        public int Free => Size - Pending;

        // Whether the client has acked anything yet: until then it drops what
        // comes before its snapshot, which says nothing about the link.
        public bool Acked { get; private set; }

        private double smoothed;
        private double deviation;
        private int backoff = 1;

        // A datagram is lost once it went this many ticks ago unacked; at
        // least four.
        public ulong TimeoutTicks(int pingMilliseconds, int ticksPerSecond) =>
            (ulong)Math.Max(4, backoff * Math.Ceiling(smoothed > 0
                ? smoothed + Math.Max(2, 4 * deviation)
                // Before any ack: one and a half round trips and four ticks, at
                // least a quarter second.
                : Math.Max(ticksPerSecond / 4.0, 1.5 * pingMilliseconds * ticksPerSecond / 1000.0 + 4)));

        // The datagram that went under sequence, at tick, with its bytes and
        // count entities of source from first. One still in the slot is lost.
        public void Sent(ushort sequence, ulong tick, int bytes, NativeList<ulong> source, int first, int count,
            LostHandler lost)
        {
            int slot = sequence % Size;
            if (slots[slot].Pending) Lose(slot, lost);
            slots[slot].Late = false;
            slots[slot] = new Slot { Pending = true, Sequence = sequence, Tick = tick, Bytes = bytes };
            List<ulong> carried = entities[slot] ??= new List<ulong>();
            carried.Clear();
            for (int index = first; index < first + count; index++) carried.Add(source[index]);
            Pending++;
        }

        // Only the sequences the ack reaches: an older one is settled by an
        // older ack, read in any order, or by the timeout.
        public void Ack(ushort newest, ulong history, ulong tick, LostHandler lost)
        {
            Acked = true;
            for (int behind = 0; behind <= C3StateDatagram.History; behind++)
            {
                ushort sequence = (ushort)(newest - behind);
                int slot = sequence % Size;
                if (slots[slot].Sequence != sequence) continue;
                bool acked = behind == 0 || (history >> (behind - 1) & 1) != 0;
                if (slots[slot].Late)
                {
                    if (!acked) continue;
                    slots[slot].Late = false;
                    Time(tick - slots[slot].Tick);
                    continue;
                }

                if (!slots[slot].Pending) continue;
                if (acked)
                {
                    slots[slot].Pending = false;
                    Pending--;
                    Time(tick - slots[slot].Tick);
                    backoff = 1;
                }
                else if (behind >= Reorder)
                {
                    Lose(slot, lost);
                }
            }
        }

        public void Expire(ulong tick, ulong timeoutTicks, LostHandler lost)
        {
            if (Pending == 0 || !Acked) return;
            bool expired = false;
            for (int slot = 0; slot < Size; slot++)
                if (slots[slot].Pending && tick > slots[slot].Tick + timeoutTicks)
                {
                    Lose(slot, lost);
                    slots[slot].Late = true;
                    expired = true;
                }

            if (expired) backoff = Math.Min(backoff * 2, 8);
        }

        private void Time(ulong ticks)
        {
            if (smoothed == 0)
            {
                smoothed = Math.Max(1, ticks);
                deviation = smoothed / 2;
                return;
            }

            deviation += 0.25 * (Math.Abs(smoothed - ticks) - deviation);
            smoothed += 0.125 * (ticks - smoothed);
        }

        private void Lose(int slot, LostHandler lost)
        {
            slots[slot].Pending = false;
            Pending--;
            lost(entities[slot], slots[slot].Bytes);
        }

        private struct Slot
        {
            public bool Pending;
            // Lost to the timeout, and its ack may still come.
            public bool Late;
            public ushort Sequence;
            public ulong Tick;
            public int Bytes;
        }
    }
}
