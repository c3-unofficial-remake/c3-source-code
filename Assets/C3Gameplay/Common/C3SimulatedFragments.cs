// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;

namespace C3Gameplay
{
    public static class C3SimulatedFragments
    {
        public static float3 Landing(float3 origin, uint seed, C3ExplosionParameters parameters, out float delay)
        {
            var random = new Random(seed == 0 ? 1 : seed);
            float2 normal;
            float square;
            do
            {
                normal = random.NextFloat2(-1, 1);
                square = math.lengthsq(normal);
            } while (square >= 1 || square <= 0);
            float spread = parameters.FragmentMean + math.clamp(parameters.FragmentStandardDeviation * normal.y *
                math.sqrt(-2 * math.log(square) / square) * 0.5f, -parameters.FragmentGaussianClamp, parameters.FragmentGaussianClamp);
            if (spread < 0) spread += 1;
            else if (spread > 1) spread = 2 - spread;
            float minimum = parameters.FragmentMinimumSeconds;
            float maximum = minimum + (parameters.FragmentMaximumSeconds - minimum) * (0.5f + spread * 0.5f);
            float delta = spread * (maximum - minimum);
            delay = minimum + delta + random.NextFloat() * (maximum - minimum - delta);
            float angle = random.NextFloat(0, math.PI * 2);
            origin.xz += new float2(math.cos(angle), math.sin(angle)) * (spread * parameters.FragmentMaximumDistance);
            return origin;
        }
    }
}
