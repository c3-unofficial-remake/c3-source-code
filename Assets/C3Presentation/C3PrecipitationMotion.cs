// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Mathematics;

namespace C3Presentation
{
    // How much precipitation falls and how far the wind has carried it, both
    // functions of the sky and the presented match time, so the same time
    // draws the same drops whatever was played or seeked before: the
    // strength is the weather's then, and the drift the sky's (C3Weather.Drift),
    // which a change of the sky carries on. A pause holds both; a change of
    // the wind turns the drops without moving them.
    internal sealed class C3PrecipitationMotion
    {
        private readonly float2 period;
        private readonly float rainWind, snowWind;
        private readonly C3WindTravel wind = new();

        // period: a tile along x and z; rainWind and snowWind: how far each
        // kind drifts for the wind's length.
        public C3PrecipitationMotion(float2 period, float rainWind, float snowWind)
        {
            this.period = period;
            this.rainWind = rainWind;
            this.snowWind = snowWind;
        }

        // The strength, 0 to 1.
        public float Strength { get; private set; }
        // The drift of each kind along x and z, within a tile.
        public float2 RainDrift { get; private set; }
        public float2 SnowDrift { get; private set; }

        public void Step(in C3WorldSky sky, double seconds, int ticksPerSecond, bool enabled)
        {
            Strength = enabled
                ? math.saturate(C3Weather.At(sky, seconds, ticksPerSecond).Precipitation / C3WorldEdit.MaximumPrecipitation)
                : 0f;
            double2 travel = wind.At(sky, seconds, ticksPerSecond);
            RainDrift = Wrap(travel * rainWind);
            SnowDrift = Wrap(travel * snowWind);
        }

        private float2 Wrap(double2 drift) => (float2)(drift - math.floor(drift / period) * period);
    }
}
