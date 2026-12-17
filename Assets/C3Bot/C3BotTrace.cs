// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;

namespace C3Bot
{
    // What the seats did, for the bot debugger window: each
    // seat's thinks, the events they were handed and its log lines, a capped
    // history a seat, recorded only while the window is open. Main thread.
    internal sealed class C3BotTrace
    {
        internal const int KeptTurns = 200;
        internal const int KeptEvents = 1000;
        internal const int KeptLogs = 500;

        private readonly Dictionary<uint, Seat> seats = new();

        internal readonly struct Think
        {
            public Think(ulong turn, ulong tick, ulong due, double seconds, long stateBytes, int events, C3BotOrder[] orders)
            {
                Turn = turn;
                Tick = tick;
                Due = due;
                Seconds = seconds;
                StateBytes = stateBytes;
                Events = events;
                Orders = orders;
            }

            public ulong Turn { get; }
            // The tick its orders were admitted on, and the one they were due.
            public ulong Tick { get; }
            public ulong Due { get; }
            public double Seconds { get; }
            public long StateBytes { get; }
            public int Events { get; }
            public C3BotOrder[] Orders { get; }
        }

        internal sealed class Seat
        {
            public Queue<Think> Thinks { get; } = new();
            public Queue<(ulong Turn, EventRow Row)> Events { get; } = new();
            public Queue<C3BotLogRow> Logs { get; } = new();
        }

        // Set by the window: on while it is open.
        public bool Recording { get; set; }

        public Seat? Of(uint slot) => seats.TryGetValue(slot, out Seat? seat) ? seat : null;

        // A think the seat ended: what it took and sent, and the events it was
        // handed.
        public void Thought(C3LuaBot bot, C3BotOutbox outbox, ulong tick)
        {
            if (!Recording) return;
            Seat seat = SeatOf(bot.Slot);
            EventRow[] events = bot.Direct.Events;
            Keep(seat.Thinks, new Think(bot.ThinkTurn, tick, bot.Due, bot.LastThinkSeconds, bot.LastStateBytes, events.Length,
                outbox.Orders.ToArray()), KeptTurns);
            foreach (EventRow row in events) Keep(seat.Events, (bot.ThinkTurn, row), KeptEvents);
        }

        public void Log(C3BotLogRow line)
        {
            if (Recording) Keep(SeatOf(line.Slot).Logs, line, KeptLogs);
        }

        private Seat SeatOf(uint slot)
        {
            if (!seats.TryGetValue(slot, out Seat? seat)) seats.Add(slot, seat = new Seat());
            return seat;
        }

        private static void Keep<T>(Queue<T> rows, T row, int kept)
        {
            rows.Enqueue(row);
            while (rows.Count > kept) rows.Dequeue();
        }
    }
}
