// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;

namespace C3Presentation
{
    // The waits before tries to reach the game coordinator again: doubling
    // from first up to maximum, each spread by half either way, so clients it
    // dropped together (a deploy, an evicted object) do not all come back at
    // the same instant. Reset only once a try got through (welcomed, joined),
    // not when a socket merely opened: a coordinator that accepts and then
    // closes keeps backing it off.
    internal sealed class C3Backoff
    {
        [ThreadStatic]
        [C3Runtime.C3ProcessShared("a random source per thread; no game reads its sequence")]
        private static System.Random? spread;

        private readonly TimeSpan first;
        private readonly TimeSpan maximum;
        private TimeSpan next;

        public C3Backoff(TimeSpan first, TimeSpan maximum)
        {
            this.first = first;
            this.maximum = maximum;
            next = first;
        }

        // What the next wait is about, before its spread.
        public TimeSpan Next => next;

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            double seconds = next.TotalSeconds * (0.5 + (spread ??= new System.Random()).NextDouble());
            next = TimeSpan.FromTicks(Math.Min(next.Ticks * 2, maximum.Ticks));
            // Real time: scaled time stands still while paused, and in Edit Mode.
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        }

        public void Reset() => next = first;
    }
}
