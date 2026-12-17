// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Bot
{
    internal readonly struct C3BotPerformance
    {
        internal readonly int Count, Failed;
        internal readonly double Main, Longest, Index, Brief, Admit, Collect, Lua, Memory, Truth;

        internal C3BotPerformance(int count, double main, double longest, double index, double brief,
            double admit, double collect, double lua, double memory, double truth, int failed) =>
            (Count, Main, Longest, Index, Brief, Admit, Collect, Lua, Memory, Truth, Failed) =
            (count, main, longest, index, brief, admit, collect, lua, memory, truth, failed);

        internal string Format(C3BotPerformance baseline, double longest) => FormattableString.Invariant(
            $"count={Count} main={(Main - baseline.Main) * 1000:F2}ms longest_frame={longest * 1000:F2}ms index={(Index - baseline.Index) * 1000:F2}ms brief={(Brief - baseline.Brief) * 1000:F2}ms admit={(Admit - baseline.Admit) * 1000:F2}ms collect={(Collect - baseline.Collect) * 1000:F2}ms lua_worker={(Lua - baseline.Lua) * 1000:F2}ms team_memory={(Memory - baseline.Memory) * 1000:F2}ms perception_truth={(Truth - baseline.Truth) * 1000:F2}ms failed_thinks={Failed - baseline.Failed}");
    }
}
