// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;

namespace C3Audio
{
    // Thunder, made rather than loaded: the original ships none. Each is
    // noise shaped the way the real one is, by its strike's seed and
    // distance, so two strikes never sound alike: near, a sharp crack and
    // then a long rolling rumble; far, only a deep roll.
    internal static class C3WeatherSounds
    {
        public const int SampleRate = 22050;
        // A thunder's length near and far, in seconds, and how much one
        // strike's may differ; how far (metres) a strike still cracks, and
        // by how far only its lowest roll is left.
        private const float NearLength = 4.5f, FarLength = 9f, LengthSpread = 0.2f, CrackReach = 900f, LowReach = 4000f;
        // A thunder's rolls: how many, the share of its length they start
        // in, and how long each rolls against the thunder's.
        private const int Rolls = 7;
        private const float RollsWithin = 0.55f, RollLeast = 0.15f, RollMost = 0.45f;
        // Its body's low pass near and far (a one-pole filter's step), how
        // much one strike's pitch may differ, and the share of its deepest
        // layer.
        private const float NearCutoff = 0.07f, FarCutoff = 0.02f, PitchSpread = 0.2f, SubShare = 0.6f;
        // The loudest sample: a little under full scale, so it never clips.
        public const float Peak = 0.89f;

        // A thunder for a strike distance metres away.
        public static float[] Thunder(uint seed, float distance)
        {
            var random = new Random(seed | 1u);
            float near = 1f - math.smoothstep(0f, CrackReach, distance);
            float far = math.smoothstep(0f, LowReach, distance);
            float length = math.lerp(NearLength, FarLength, far) * random.NextFloat(1f - LengthSpread, 1f + LengthSpread);
            float pitch = random.NextFloat(1f - PitchSpread, 1f + PitchSpread);
            var samples = new float[(int)(length * SampleRate)];
            float[] starts = new float[Rolls], levels = new float[Rolls], lengths = new float[Rolls];
            for (int roll = 0; roll < Rolls; roll++)
            {
                starts[roll] = roll == 0 ? 0f : random.NextFloat(0.03f, RollsWithin) * length;
                levels[roll] = roll == 0 ? 1f : random.NextFloat(0.3f, 0.85f);
                lengths[roll] = random.NextFloat(RollLeast, RollMost) * length;
            }
            float body = math.lerp(NearCutoff, FarCutoff, far) * pitch, sub = FarCutoff * 0.5f * pitch;
            float attack = math.lerp(0.02f, 0.4f, far);
            float brown = 0f, low = 0f, deep = 0f, high = 0f, previous = 0f, peak = 0f;
            for (int index = 0; index < samples.Length; index++)
            {
                float time = (float)index / SampleRate;
                float white = random.NextFloat(-1f, 1f);
                brown = math.clamp(brown * 0.997f + white * 0.06f, -1f, 1f);
                low += body * (brown - low);
                deep += sub * (low - deep);
                high = 0.9f * (high + white - previous);
                previous = white;
                float rolling = 0f;
                for (int roll = 0; roll < Rolls; roll++)
                {
                    float since = time - starts[roll];
                    if (since < 0f) continue;
                    rolling += levels[roll] * math.saturate(since / attack) * math.exp(-since / lengths[roll]);
                }
                // The crack: a split-second of highs, struck twice, only near.
                float crack = near * (math.exp(-time / 0.04f) + 0.6f * (time > 0.07f ? math.exp(-(time - 0.07f) / 0.05f) : 0f));
                float fade = math.saturate((length - time) / 1.5f);
                float sample = ((low * (1f - SubShare) + deep * 4f * SubShare) * 3f * rolling + high * crack * 0.7f) * fade;
                samples[index] = sample;
                peak = math.max(peak, math.abs(sample));
            }
            if (peak > 0f)
                for (int index = 0; index < samples.Length; index++) samples[index] *= Peak / peak;
            return samples;
        }
    }
}
