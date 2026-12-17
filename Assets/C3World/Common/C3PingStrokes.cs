// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Mathematics;

namespace C3World
{
    // A drawing's line as its chunks arrive, in any order: each lands at its
    // offset, and a point not yet arrived is NaN, where the line breaks.
    public static class C3PingStrokes
    {
        public static float2[] Merge(float2[] known, uint offset, float2[] points)
        {
            int length = Math.Max(known.Length, (int)offset + points.Length);
            var merged = new float2[length];
            for (int index = 0; index < length; index++)
                merged[index] = index < known.Length ? known[index] : new float2(float.NaN);
            for (int index = 0; index < points.Length; index++) merged[offset + index] = points[index];
            return merged;
        }

        public static bool Known(float2 point) => math.all(math.isfinite(point));
    }
}
