// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Runtime;
using C3World;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // A storm's strikes as the view shows them: the
    // scene's flash, the glare over the frame and the bolts, at the strikes'
    // match times (C3Weather.Strikes), and the thunder each owes the listener
    // once its sound has crossed the distance.
    internal sealed class C3Lightning : System.IDisposable
    {
        // How long a strike lights the scene, in match seconds; its two
        // pulses, their starts and lengths; how long its bolt shows.
        public const double FlashSeconds = 0.6d;
        private const double SecondPulse = 0.14d;
        private const float FirstPulseLength = 0.05f, SecondPulseLength = 0.08f, SecondPulseLevel = 0.7f;
        private const double BoltSeconds = 0.22d;
        // How much of the scene's flash a strike gives at the view and far
        // off, and the distance (metres) it falls off over.
        private const float FarFlash = 0.25f, FlashReach = 600f;
        // The scene's flash at its whole, and the glare over the frame:
        // never near white.
        private const float SceneFlash = 0.65f, ScreenFlash = 0.12f;
        [C3ProcessShared("constant colour")]
        private static readonly Vector4 FlashColour = new(0.85f, 0.9f, 1f, 0f);
        // Metres a second sound travels.
        public const float SpeedOfSound = 343f;
        // Thunder plays only while the match runs at most this fast and steps
        // at most this many match seconds a frame; a seek plays none.
        private const float ThunderSpeed = 2.5f;
        private const double ThunderStep = 0.5d;
        // The furthest strike heard (metres), so how far back thunder is owed.
        public const float ThunderReach = 6000f;

        private static readonly int ScreenFlashId = Shader.PropertyToID("_C3ScreenFlash");

        private readonly List<C3LightningStrike> strikes = new();
        private readonly List<C3LightningStrike> heard = new();
        private readonly List<Thunder> thunder = new();
        private readonly C3LightningBolts bolts = new();
        private readonly C3FlashLimiter limiter = new();
        private double lastSeconds = double.NaN;

        // A thunder owed: how far off its strike fell and how bright it was.
        public readonly struct Thunder
        {
            public readonly float Distance;
            public readonly float Brightness;
            public readonly uint Shape;

            public Thunder(float distance, float brightness, uint shape)
            {
                Distance = distance;
                Brightness = brightness;
                Shape = shape;
            }
        }

        // The scene's flash now, 0 to 1, for the light (C3SkyLight).
        public float Flash { get; private set; }

        public void Dispose()
        {
            Shader.SetGlobalVector(ScreenFlashId, Vector4.zero);
            bolts.Dispose();
        }

        // How bright a strike is since it fell: two pulses, then nothing.
        public static float Envelope(double since)
        {
            if (since < 0d || since >= FlashSeconds) return 0f;
            float first = math.exp(-(float)since / FirstPulseLength);
            float second = since >= SecondPulse
                ? SecondPulseLevel * math.exp(-(float)(since - SecondPulse) / SecondPulseLength)
                : 0f;
            return math.saturate(math.max(first, second));
        }

        // How much of its flash a strike this far from the view gives.
        public static float Nearness(float distance) =>
            math.lerp(1f, FarFlash, math.smoothstep(0f, FlashReach, distance));

        // Match seconds a strike's thunder takes to reach a listener.
        public static double ThunderDelay(float distance) => distance / SpeedOfSound;

        // Where on the ground a strike falls: its place across the map,
        // centred on the world's origin as the heightmap is.
        public static float2 Ground(in C3LightningStrike strike, float width, float height) =>
            new((strike.Place.x - 0.5f) * width, (0.5f - strike.Place.y) * height);

        // The scene's flash at seconds for a view centred at view: each
        // strike's pulses, nearer ones brighter.
        public static float FlashAt(IReadOnlyList<C3LightningStrike> strikes, double seconds, float2 view, float width,
            float height)
        {
            float flash = 0f;
            foreach (C3LightningStrike strike in strikes)
                flash += strike.Brightness * Envelope(seconds - strike.Seconds) *
                    Nearness(math.distance(view, Ground(strike, width, height)));
            return math.saturate(flash);
        }

        // The thunders whose sound reaches the listener between two presented
        // times, if the step is play at a hearable speed and not a seek.
        public static void ThunderBetween(in C3WorldSky sky, double from, double to, float realSeconds, int ticksPerSecond,
            float2 listener, float width, float height, List<C3LightningStrike> scratch, List<Thunder> into)
        {
            if (!(to > from) || to - from > ThunderStep || realSeconds <= 0f ||
                (to - from) / realSeconds > ThunderSpeed) return;
            C3Weather.Strikes(sky, from - ThunderReach / SpeedOfSound, to, ticksPerSecond, scratch);
            foreach (C3LightningStrike strike in scratch)
            {
                float distance = math.distance(listener, Ground(strike, width, height));
                if (distance > ThunderReach) continue;
                double arrives = strike.Seconds + ThunderDelay(distance);
                if (arrives >= from && arrives < to) into.Add(new Thunder(distance, strike.Brightness, strike.Shape));
            }
        }

        // The thunders owed since the last take.
        public void TakeThunder(List<Thunder> into)
        {
            into.AddRange(thunder);
            thunder.Clear();
        }

        public void Update(in C3WorldSky sky, double seconds, int ticksPerSecond, float2 view, float width, float height,
            bool flashes, Camera? camera, System.Func<float, float, float> groundHeight)
        {
            double from = double.IsNaN(lastSeconds) ? seconds : lastSeconds;
            // The frame clock: the game never scales time, so it runs as the
            // viewer's does, and a recording's fixed frame rate keeps it in
            // step with what the video shows.
            float realStep = Time.deltaTime;
            if (!double.IsNaN(lastSeconds))
                ThunderBetween(sky, lastSeconds, seconds, realStep, ticksPerSecond, view, width, height, heard, thunder);
            lastSeconds = seconds;
            C3Weather.Strikes(sky, seconds - FlashSeconds, seconds + 1e-9d, ticksPerSecond, strikes);
            limiter.Step(strikes, from, seconds, Time.time, realStep);
            float flash = flashes ? FlashAt(limiter.Shown, seconds, view, width, height) : 0f;
            Flash = flash * SceneFlash;
            Shader.SetGlobalVector(ScreenFlashId, new Vector4(FlashColour.x, FlashColour.y, FlashColour.z, flash * ScreenFlash));
            if (flashes && camera != null) DrawBolts(seconds, width, height, camera, groundHeight);
        }

        private void DrawBolts(double seconds, float width, float height, Camera camera,
            System.Func<float, float, float> groundHeight)
        {
            bolts.Begin();
            Vector3 view = camera.transform.forward;
            foreach (C3LightningStrike strike in limiter.Shown)
            {
                double since = seconds - strike.Seconds;
                if (since < 0d || since >= BoltSeconds) continue;
                float2 ground = Ground(strike, width, height);
                bolts.Add(new float3(ground.x, groundHeight(ground.x, ground.y), ground.y), strike.Shape,
                    strike.Brightness * Envelope(since), view);
            }
            bolts.Draw();
        }
    }
}
