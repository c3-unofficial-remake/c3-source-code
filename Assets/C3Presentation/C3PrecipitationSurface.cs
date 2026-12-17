// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Mathematics;

namespace C3Presentation
{
    // What the weather's precipitation does to the surfaces it falls on: how
    // hard it rings the water and speckles the ground, and how wet the ground
    // has grown (C3Weather.Wetness). Both are functions of the sky and the
    // presented match time, so a seek shows them as playing up to it would.
    // A frame sums only the wetness steps since the last.
    internal sealed class C3PrecipitationSurface
    {
        private C3WorldSky? sky;
        private long reached = long.MinValue;
        private float wetness;

        // The precipitation's strength, 0 to 1: how many rings the water
        // shows and how many speckles the ground.
        public float Strength { get; private set; }
        // How wet the ground under rain is, 0 to 1.
        public float Wetness { get; private set; }

        public void Step(in C3WorldSky shown, double seconds, int ticksPerSecond, bool enabled)
        {
            if (!enabled)
            {
                (Strength, Wetness, sky, reached, wetness) = (0f, 0f, null, long.MinValue, 0f);
                return;
            }
            Strength = math.saturate(C3Weather.At(shown, seconds, ticksPerSecond).Precipitation / C3WorldEdit.MaximumPrecipitation);
            long wanted = C3Weather.WetnessSteps(seconds);
            long first = C3Weather.WetnessFirst(shown, seconds, ticksPerSecond);
            // A new sky, a seek back or a jump past the memory sums anew.
            if (sky is not { } kept || !kept.Equals(shown) || reached > wanted || reached < first)
                (sky, reached, wetness) = (shown, first, C3Weather.WetnessAtFirst(shown, first, ticksPerSecond));
            for (; reached < wanted; reached++) wetness = C3Weather.WetnessStep(shown, reached, ticksPerSecond, wetness);
            Wetness = wetness;
        }
    }
}
