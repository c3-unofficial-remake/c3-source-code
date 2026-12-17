// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using UnityEngine;

namespace C3Audio
{
    // Walking audio keeps one pending sound per family, with the count and
    // summed distance of the units in the frustum that walk it.
    internal sealed class C3WalkingSoundCounters
    {
        private readonly Dictionary<string, Request> requests = new();
        private uint variantSequence;

        public void Clear() => requests.Clear();

        public void Add(C3AudioCue cue, float distance)
        {
            if (!cue.IsValid)
            {
                return;
            }

            requests[cue.Family] = requests.TryGetValue(cue.Family, out Request request)
                ? new Request(cue, request.Count + 1, request.Distance + distance)
                : new Request(cue, 1, distance);
        }

        public void Flush(
            C3SoundCatalog catalog,
            C3AudioVoicePool voices,
            float frustumRadius)
        {
            foreach (Request request in requests.Values)
            {
                int variant = (int)(variantSequence++ %
                    (uint)request.Cue.Variants.Count);
                if (!catalog.TryResolve(
                        request.Cue.Variants[variant],
                        out C3SoundDefinition definition))
                {
                    continue;
                }

                float gain = Gain(
                    request.Cue.FootstepVolume,
                    request.Distance / request.Count,
                    frustumRadius);
                if (gain <= 0f)
                {
                    continue;
                }

                // The original uses a shared emitter near the listener instead of
                // one positional emitter per moving unit.
                voices.PlayEffect(
                    definition,
                    gain);
            }

            requests.Clear();
        }

        // The cue's footstep volume, fading with the walkers' mean distance
        // from the frustum centre.
        public static float Gain(float footstepVolume, float meanDistance, float frustumRadius) =>
            frustumRadius > 0f
                ? Mathf.Clamp01(footstepVolume * (frustumRadius - meanDistance) / frustumRadius)
                : 0f;

        private readonly struct Request
        {
            public Request(C3AudioCue cue, int count, float distance)
            {
                Cue = cue;
                Count = count;
                Distance = distance;
            }

            public C3AudioCue Cue { get; }
            public int Count { get; }
            public float Distance { get; }
        }
    }
}
