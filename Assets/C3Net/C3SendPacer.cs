// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;

namespace C3Net
{
    // One connection's send rate and how much more it may queue. GameNetworkingSockets estimates no bandwidth:
    // it sends at the rate it is given, and queues whatever it is handed. The
    // pacer gives it a rate from what the link delivers, and its senders hand
    // it only what keeps the queue under a few ticks, so nothing backs up.
    //
    // The rate follows BBR's shape: each window (two round trips, at least
    // 0.1 s, or 0.05 s in startup) samples the delivered rate, over the
    // last four busy windows once past startup; the bandwidth is the largest
    // of the last samples, and the rate is a gain on it. A sample counts
    // only when the link was busy or it beats the bandwidth, so idle windows
    // between bursts never pull the estimate down. Startup never lowers the
    // link's first estimate (at least Start) and doubles until three busy
    // windows bring no quarter more; then one window probes a quarter above,
    // one drains a quarter below, and six hold, but a busy window that kept
    // up with the rate probes again.
    //
    // Bulk transfers fill the queue only up to a room, but always get
    // BulkShare of the rate, so a save progresses however busy state keeps
    // the link.
    //
    // GameNetworkingSockets drops a connection once a packet arrives more
    // than 16384 packet numbers after the last one its peer heard, and it
    // sends, and resends what goes unacknowledged, at the rate it is given
    // however long the peer is silent. So the rate is never more than
    // UnheardBytes over twice the silence, and a connection that has
    // acknowledged nothing for the silence while it has reliable bytes on
    // their way sends at the floor, and bulk queues nothing, until the peer
    // acknowledges again.
    internal sealed class C3SendPacer
    {
        // Every connection's send rate bounds, as c3net_init sets them.
        public const int DefaultSendRateMin = 256 * 1024;
        public const int DefaultSendRateMax = 64 * 1024 * 1024;
        private const int Floor = 4 * 1024;
        private const int Start = 256 * 1024;
        private const int Ceiling = 64 * 1024 * 1024;
        // Bulk transfers fill the queue with what the link sends in two
        // gaps between frames (updates come in bursts within one), at least
        // BulkSeconds of it: their senders run once a tick, and the link
        // must not run dry between them. State goes first on its lanes, so it is
        // congested only once it waits past that by StateSeconds or a gap.
        private const double BulkSeconds = 0.1;
        private const double StateSeconds = 0.05;
        private const double BulkShare = 0.1;
        // A few ticks' worth of round trips and gaps between frames with no
        // acknowledgement: no ordinary delay, but well before the
        // connection's own timeout.
        private const double SilenceSeconds = 0.15;
        private const int SilenceRoundTrips = 3;
        // What may go on the wire while the peer hears nothing, before the
        // pacer notices: under half the packet window even in full packets.
        private const int UnheardBytes = 10 * 1024 * 1024;
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly double[] Gains = { 1.25, 0.75, 1, 1, 1, 1, 1, 1 };

        private readonly IC3NetworkLink link;
        private readonly uint connection;
        private readonly double[] samples = new double[30];
        // The last busy windows' delivered bytes and lengths, which a sample
        // after startup spans: acknowledgements come in bursts.
        private readonly (long Bytes, double Seconds)[] windows = new (long, double)[4];
        private int window;
        private C3LinkStats stats;
        private bool hasStats;
        // Bytes handed to the link, and bulk bytes reserved since the last
        // stats, which do not count them yet.
        private long sent;
        private long reliableSent;
        // Acknowledged at the last update, and when it last grew or nothing
        // reliable was on its way.
        private long acknowledged;
        private long heardAt;
        private bool silent;
        private long reserved;
        private long lost;
        // Bytes bulk may queue past the room: BulkShare of the rate accrues.
        private double bulkCredit;
        private long windowAt;
        private long updatedAt;
        // The gap between frames, smoothed: updates closer than 2 ms are
        // within one frame.
        private double interval = 0.02;
        private long windowWired;
        private long windowDelivered;
        private int sample;
        private bool startup = true;
        private double plateau;
        private int flatWindows;
        private int phase;
        // The link's own rate before the pacer set one.
        private int before;

        public C3SendPacer(IC3NetworkLink link, uint connection)
        {
            this.link = link;
            this.connection = connection;
        }

        public int Rate { get; private set; }

        public int PingMilliseconds => hasStats ? stats.PingMilliseconds : 0;

        public long? OutstandingReliableBytes => hasStats
            ? (long)stats.PendingReliableBytes + stats.SentUnackedReliableBytes : null;

        // State waits: the queue already holds more than it should.
        public bool Congested => hasStats && Queued > BulkRoom + Math.Max(StateSeconds, interval) * Rate;

        private double BulkRoom => Math.Max(BulkSeconds, 2 * interval) * Rate;

        private long Queued => stats.PendingReliableBytes + stats.PendingUnreliableBytes + reserved;

        // Bytes the link has put on the wire, and those acknowledged.
        private long Wired => sent - stats.PendingReliableBytes - stats.PendingUnreliableBytes;

        // Unreliable bytes count as delivered once on the wire, unless their
        // datagram is known lost.
        private long Delivered => Wired - stats.SentUnackedReliableBytes - lost;

        // Reliable bytes handed to the link and no longer queued or unacked.
        // Headers, which GameNetworkingSockets counts too, and messages sent
        // past the pacer only hold it back, and what goes unacknowledged for
        // long returns to the queue: between updates only an
        // acknowledgement raises it.
        private long Acknowledged => reliableSent - stats.PendingReliableBytes - stats.SentUnackedReliableBytes;

        private double Silence => Math.Max(SilenceSeconds,
            SilenceRoundTrips * Math.Max(stats.PingMilliseconds / 1000.0, interval));

        // Counts bytes handed to the link.
        public void Sent(int bytes, bool reliable = true)
        {
            sent += bytes;
            if (reliable) reliableSent += bytes;
        }

        public void Lost(int bytes) => lost += bytes;

        // Whether a bulk transfer may queue bytes more now, which it then
        // does: while the queue holds less than the room, so the last
        // message may go past it, or on its share of the rate.
        public bool TryReserve(int bytes)
        {
            if (silent) return false;
            if (hasStats && Queued >= BulkRoom)
            {
                if (bulkCredit < bytes) return false;
                bulkCredit -= bytes;
            }

            reserved += bytes;
            return true;
        }

        // Reads the link and adjusts the rate; once per update, at now
        // (Stopwatch ticks).
        public void Update() => Update(Stopwatch.GetTimestamp());

        internal void Update(long now)
        {
            if (!link.TryGetStats(connection, out stats))
            {
                hasStats = false;
                return;
            }

            hasStats = true;
            reserved = 0;
            double gap = (now - updatedAt) / (double)Stopwatch.Frequency;
            if (updatedAt != 0 && gap > 0.002) interval += 0.1 * (Math.Min(0.25, gap) - interval);
            // Never more than a room's worth, so an idle stretch is no burst.
            if (updatedAt != 0) bulkCredit = Math.Min(BulkRoom, bulkCredit + BulkShare * Rate * gap);
            updatedAt = now;
            if (Rate == 0)
            {
                // On a LAN the link's first estimate is far above Start.
                before = stats.SendRateBytesPerSecond;
                heardAt = now;
                acknowledged = Acknowledged;
                silent = false;
                SetRate(Math.Max(Start, before));
                Restart(now);
                return;
            }

            // Nothing on the wire waits for the peer; while silent, only
            // nothing queued either, as unacknowledged bytes go back to the
            // queue to be resent.
            bool awaiting = stats.SentUnackedReliableBytes > 0 || silent && stats.PendingReliableBytes > 0;
            bool heard = Acknowledged > acknowledged;
            acknowledged = Acknowledged;
            if (heard || !awaiting)
            {
                heardAt = now;
                if (silent)
                {
                    silent = false;
                    link.SetSendRate(connection, Rate, Rate);
                    Restart(now);
                    return;
                }
            }
            else if (!silent && (now - heardAt) / (double)Stopwatch.Frequency > Silence)
            {
                silent = true;
                link.SetSendRate(connection, Floor, Floor);
            }

            if (silent) return;

            double seconds = (now - windowAt) / (double)Stopwatch.Frequency;
            if (seconds < Math.Max(startup ? 0.05 : 0.1, 2 * stats.PingMilliseconds / 1000.0)) return;
            double delivered = (Delivered - windowDelivered) / seconds;
            // Only a window the link spent sending says what it carries: a
            // queue that happens to hold a tick's sends does not.
            bool busy = (Wired - windowWired) / seconds >= 0.8 * Rate;
            if (busy) windows[window++ % windows.Length] = (Delivered - windowDelivered, seconds);
            if (!startup && busy)
            {
                long bytes = 0;
                double span = 0;
                foreach ((long Bytes, double Seconds) recent in windows)
                {
                    bytes += recent.Bytes;
                    span += recent.Seconds;
                }

                delivered = bytes / span;
            }

            Restart(now);
            if (!busy && delivered <= Bandwidth()) return;
            samples[sample++ % samples.Length] = delivered;
            double bandwidth = Bandwidth();
            if (startup)
            {
                if (bandwidth >= 1.25 * plateau)
                {
                    plateau = bandwidth;
                    flatWindows = 0;
                }
                else if (busy && ++flatWindows >= 3)
                {
                    startup = false;
                }
            }

            double gain = startup ? 2 : Gains[phase++ % Gains.Length];
            // A busy link that kept up with the rate may take more: it
            // probes every window rather than every eighth.
            if (!startup && busy && delivered >= 0.9 * Rate) gain = Math.Max(gain, Gains[0]);
            SetRate(startup ? Math.Max(Rate, (int)(gain * bandwidth)) : (int)(gain * bandwidth));
        }

        private double Bandwidth()
        {
            double largest = 0;
            foreach (double value in samples) largest = Math.Max(largest, value);
            return largest;
        }

        private void Restart(long now)
        {
            windowAt = now;
            windowWired = Wired;
            windowDelivered = Delivered;
        }

        private void SetRate(int bytesPerSecond)
        {
            Rate = Math.Clamp(bytesPerSecond, Floor, Math.Min(Ceiling, (int)(UnheardBytes / (2 * Silence))));
            link.SetSendRate(connection, Rate, Rate);
        }

        // Gives the connection back the rate it had and its default bounds.
        // GameNetworkingSockets applies bounds when it next clamps the rate,
        // which a stats query does: without one between them the old rate
        // never takes.
        public void Release()
        {
            if (Rate == 0) return;
            link.SetSendRate(connection, before, before);
            link.TryGetStats(connection, out _);
            link.SetSendRate(connection, DefaultSendRateMin, DefaultSendRateMax);
            Rate = 0;
        }
    }
}
