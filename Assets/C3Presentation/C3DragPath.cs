// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using Unity.Mathematics;

namespace C3Presentation
{
    // Points at even spacing along a palette drag, from the last one laid
    // toward the cursor, so a fast move leaves no gaps, or along a Shift+drag
    // line from the press to the cursor. The palette lays them; construction
    // rows try each as a site.
    internal sealed class C3DragPath
    {
        private float2? last;

        // A building's footprint extent on each axis, in world units.
        public static float2 FootprintSize(C3ConstructionDefinition building)
        {
            if (building.Footprint.Count == 0) return new float2(1f);
            int2 minimum = int.MaxValue, maximum = int.MinValue;
            foreach (int2 cell in building.Footprint)
            {
                minimum = math.min(minimum, cell);
                maximum = math.max(maximum, cell);
            }
            return (float2)(maximum - minimum + 1) * C3ConstructionPlacement.NavigationCellSize;
        }

        // The press point, then every spacing toward the cursor.
        public static void Line(float2 from, float2 to, float spacing, List<float2> into, int maximum)
        {
            if (into.Count >= maximum) return;
            into.Add(from);
            float distance = math.distance(from, to);
            if (distance <= 0f) return;
            float2 direction = (to - from) / distance;
            for (int index = 1; index * spacing <= distance && into.Count < maximum; index++)
                into.Add(from + direction * spacing * index);
        }

        public void Begin(float2 at) => last = at;

        public void Clear() => last = null;

        public void Extend(float2 to, float spacing, List<float2> into, int maximum)
        {
            if (last is not { } from) return;
            float distance = math.distance(from, to);
            if (distance <= 0f) return;
            float2 direction = (to - from) / distance;
            for (int index = 1; index * spacing <= distance && into.Count < maximum; index++)
            {
                float2 point = from + direction * spacing * index;
                into.Add(point);
                last = point;
            }
        }
    }
}
