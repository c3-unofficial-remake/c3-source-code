// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Mathematics;

namespace C3Presentation
{
    // An edit arrives before the view reaches its tick. Keep the prior sky's
    // path for those last frames. Seeking later needs only the new anchor.
    internal sealed class C3WindTravel
    {
        private DriftSum current, previous;

        public C3WindTravel(bool fog = false)
        {
            current = new DriftSum(fog);
            previous = new DriftSum(fog);
        }

        public double2 At(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            if (current.Sky is not { } shown || !shown.Equals(sky))
            {
                (current, previous) = (previous, current);
                current.Use(sky);
            }

            return seconds < C3Weather.DriftStart(sky, ticksPerSecond) && previous.Sky is { } before &&
                C3Weather.DriftStart(before, ticksPerSecond) < C3Weather.DriftStart(sky, ticksPerSecond)
                ? previous.Drift(before, seconds, ticksPerSecond)
                : current.Drift(sky, seconds, ticksPerSecond);
        }

        // One sky's drift, the steps already summed kept, and the sum at
        // every Mark steps, so a frame adds only the steps since the last and
        // a seek back resumes from the mark before it; the sums are
        // C3Weather.Drift's, step for step.
        private sealed class DriftSum
        {
            private const int Mark = 1024;
            private readonly System.Collections.Generic.List<double2> marks = new();
            private readonly bool fog;
            private long steps;
            private double2 travel;

            public DriftSum(bool fog) => this.fog = fog;

            public C3WorldSky? Sky { get; private set; }

            public void Use(in C3WorldSky sky)
            {
                Sky = sky;
                marks.Clear();
                (steps, travel) = (0, double2.zero);
            }

            public double2 Drift(in C3WorldSky sky, double seconds, int ticksPerSecond)
            {
                double start = C3Weather.DriftStart(sky, ticksPerSecond);
                if (seconds <= start) return fog ? sky.FogDriftFrom : sky.DriftFrom;
                long wanted = C3Weather.DriftSteps(start, seconds);
                if (steps > wanted)
                {
                    int mark = (int)math.min(wanted / Mark, marks.Count - 1);
                    (steps, travel) = ((long)mark * Mark, marks[mark]);
                }
                for (; steps < wanted; steps++)
                {
                    if (steps % Mark == 0 && steps / Mark == marks.Count) marks.Add(travel);
                    travel = fog
                        ? C3Weather.FogDriftStep(sky, start, steps, ticksPerSecond, travel)
                        : C3Weather.DriftStep(sky, start, steps, ticksPerSecond, travel);
                }
                return fog
                    ? C3Weather.FogDriftAt(sky, start, wanted, seconds, ticksPerSecond, travel)
                    : C3Weather.DriftAt(sky, start, wanted, seconds, ticksPerSecond, travel);
            }
        }
    }
}
