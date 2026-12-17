// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Clouds;
using C3World;
using Unity.Mathematics;

namespace C3Presentation
{
    // Each weather band has its own cadence. At a shared boundary only the
    // band shown then emits. A pool-sized suffix of emission attempts bounds
    // the work even when opening a replay hours into a match.
    internal sealed class C3CloudSchedule
    {
        internal readonly List<(double Seconds, float2 Wind, int Count)> Batches = new();
        private readonly double[] times;
        private C3WorldSky? source;
        private double start, end;

        public C3CloudSchedule(int bands) => times = new double[bands];

        public bool Sample(C3CloudInstance clouds, in C3WorldSky sky, int rate, double seconds, bool initial)
        {
            if (source is { } held && held.Equals(sky) && start <= seconds && seconds < end) return false;
            source = sky;
            Batches.Clear();
            start = 0d;
            end = double.PositiveInfinity;
            for (int band = 0; band < times.Length; band++)
            {
                double interval = clouds.Interval(band);
                if (interval <= 0 || !double.IsFinite(interval)) { times[band] = -1; continue; }
                double slot = Math.Floor(seconds / interval);
                times[band] = slot * interval;
                start = Math.Max(start, times[band]);
                end = Math.Min(end, (slot + 1) * interval);
            }

            int remaining = clouds.InitialStates.Count;
            for (int scanned = 0; remaining > 0 && scanned < clouds.InitialStates.Count * times.Length; scanned++)
            {
                double birth = -1;
                for (int i = 0; i < times.Length; i++) birth = Math.Max(birth, times[i]);
                if (birth < 0 || birth == 0 && !initial) break;
                C3WeatherState weather = C3Weather.At(sky, birth, rate);
                int active = math.clamp((int)math.round(weather.Clouds) / 10, 0, times.Length - 1);
                if (birth == times[active])
                {
                    int count = Math.Min(remaining, clouds.Count(active));
                    if (count > 0 && math.lengthsq(weather.Wind) > 0)
                        Batches.Add((birth, weather.Wind, count));
                    remaining -= count;
                }
                if (birth == 0) break;
                for (int i = 0; i < times.Length; i++)
                {
                    if (times[i] != birth) continue;
                    double interval = clouds.Interval(i);
                    times[i] = (Math.Round(birth / interval) - 1) * interval;
                }
            }
            return true;
        }
    }
}
