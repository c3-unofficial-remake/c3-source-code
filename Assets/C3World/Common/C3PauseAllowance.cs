// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    // How often each player of a network match may pause, as the original:
    // a pause within Window of the player's last one counts towards Count,
    // and one after a longer gap counts as its first again. Resuming costs
    // nothing. Real seconds, paused time included. Only the Competitive
    // pause rule limits pauses; its pauses also resume by themselves after
    // AutoResume, which the original lacks.
    internal sealed class C3PauseAllowance
    {
        public const int Count = 4;
        public static readonly TimeSpan Window = TimeSpan.FromSeconds(120);
        public static readonly TimeSpan AutoResume = TimeSpan.FromSeconds(60);

        private readonly int[] used;
        private readonly double[] last;

        public C3PauseAllowance(int players)
        {
            used = new int[players];
            last = new double[players];
            Array.Fill(last, double.NegativeInfinity);
        }

        public int Left(int player, double now) =>
            now - last[player] > Window.TotalSeconds ? Count : Count - used[player];

        // Spends one of the player's pauses, or says in how many seconds the
        // next one is free (the original's pause.limit message).
        public bool TryUse(int player, double now, out uint wait)
        {
            wait = 0;
            if (now - last[player] > Window.TotalSeconds)
            {
                used[player] = 0;
            }
            else if (used[player] >= Count)
            {
                wait = (uint)Math.Max(0, Math.Round(Window.TotalSeconds - (now - last[player])));
                return false;
            }

            used[player]++;
            last[player] = now;
            return true;
        }
    }
}
