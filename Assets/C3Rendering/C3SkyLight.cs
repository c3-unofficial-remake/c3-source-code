// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;

namespace C3Rendering
{
    // The view's own light over the original's palette:
    // factors on the palette's gamma-encoded colours for the hour's sun and
    // moon, the weather's cover and a storm's flash. The original's tables
    // light every hour alike, so the night, the twilight and the overcast
    // are ours.
    public struct C3SkyLight
    {
        // Factors on the palette's sun diffuse and specular, on its ambient
        // (the light model's and the light's), and on its sky dome and cloud
        // colours.
        public float3 Sun;
        public float3 Ambient;
        public float3 Sky;
        // The main light's shadow strength.
        public float Shadow;
        // How bright the world is against a clear noon, for what the light
        // does not reach (water, precipitation) and what must not dim
        // (markers).
        public float Gain;
        // Whether the moon, not the sun, gives the light its direction.
        public bool Moon;

        public static C3SkyLight Noon => new()
        {
            Sun = new float3(1f), Ambient = new float3(1f), Sky = new float3(1f), Shadow = 1f, Gain = 1f
        };

        // The sun's height, from the horizon (0) to overhead (1), at which
        // the daylight's ambient is gone and is whole, and at which the
        // sun's direct light starts and is whole.
        private const float TwilightBelow = -0.2f, DayHeight = 0.45f, SunHeight = 0.4f;
        // Below this height the low sun reddens towards the dusk tint.
        private const float WarmHeight = 0.55f, Warmth = 0.75f;
        private static readonly float3 DuskTint = new(1f, 0.72f, 0.5f);
        // The moonlight against the sun's, its tint, and the height at which
        // it is whole; its shadows' strength.
        private const float MoonLevel = 0.3f, MoonHeight = 0.3f, MoonShadow = 0.45f;
        private static readonly float3 MoonTint = new(0.7f, 0.82f, 1f);
        // The night's ambient against the day's, cool, and its sky and clouds.
        private const float NightAmbient = 0.46f, NightSky = 0.22f;
        private static readonly float3 NightTint = new(0.66f, 0.76f, 1f);
        // The world is never darker than these against noon: at night and
        // under the heaviest overcast by day.
        public const float NightFloor = 0.44f, OvercastFloor = 0.5f;
        // The original's cloud level where overcast starts, and the shares of
        // full clouds and the heaviest precipitation in the cover.
        private const float CoverFrom = 30f, CloudCover = 0.75f, FallCover = 0.5f;
        // Under full cover: the sun's light, the ambient, the shadows and the
        // sky against a clear sky.
        private const float OvercastSun = 0.3f, OvercastAmbient = 0.78f, OvercastShadow = 0.1f, OvercastSky = 0.55f;
        // A whole flash's ambient and sky, added, and its cold tint.
        private const float FlashAmbient = 0.9f, FlashSky = 2.5f;
        private static readonly float3 FlashTint = new(0.85f, 0.9f, 1f);
        // The weights of the ambient and the sun in the gain.
        private const float AmbientWeight = 0.65f, SunWeight = 0.35f;

        // The light for the sun's and the moon's heights (their directions'
        // y, -1 to 1), the original's cloud level (0 to 99), the share of the
        // heaviest precipitation (0 to 1) and a storm's flash (0 to 1).
        public static C3SkyLight Of(float sunHeight, float moonHeight, float clouds, float precipitation, float flash)
        {
            float day = math.smoothstep(TwilightBelow, DayHeight, sunHeight);
            float sun = math.smoothstep(0f, SunHeight, sunHeight);
            float warm = Warmth * (1f - math.smoothstep(0f, WarmHeight, math.abs(sunHeight)));
            float moon = MoonLevel * math.smoothstep(0f, MoonHeight, moonHeight) * (1f - day);

            float3 sunLight = sun * math.lerp(new float3(1f), DuskTint, warm);
            float3 moonLight = moon * MoonTint;
            bool byMoon = math.csum(moonLight) > math.csum(sunLight);
            float3 direct = byMoon ? moonLight : sunLight;
            // Where the sun hands the light to the moon both are faint, and
            // the shadows fade out so the turn of their direction never shows.
            float strongest = math.max(math.csum(sunLight), math.csum(moonLight));
            float handover = strongest > 0f ? math.abs(math.csum(sunLight) - math.csum(moonLight)) / strongest : 0f;
            float shadow = (byMoon ? MoonShadow : 1f) * math.smoothstep(0f, 0.25f, handover) * math.smoothstep(0f, 0.35f, strongest);

            float3 ambient = math.lerp(NightAmbient * NightTint, new float3(1f), day);
            ambient *= math.lerp(new float3(1f), DuskTint, warm * 0.35f * day);
            float3 sky = math.lerp(NightSky * NightTint, new float3(1f), day);

            float cover = math.saturate(CloudCover * math.smoothstep(CoverFrom, 99f, clouds) +
                FallCover * math.saturate(precipitation));
            direct *= math.lerp(1f, OvercastSun, cover);
            ambient *= math.lerp(1f, OvercastAmbient, cover);
            shadow *= math.lerp(1f, OvercastShadow, cover);
            sky *= math.lerp(1f, OvercastSky, cover);

            float floor = math.lerp(NightFloor, OvercastFloor, day);
            // Below the floor the ambient makes up the difference: the
            // moonlight stays as dim as it is.
            float ambientPart = AmbientWeight * Luminance(ambient);
            float needed = floor - SunWeight * Luminance(direct);
            if (ambientPart > 0f && ambientPart < needed) ambient *= needed / ambientPart;
            ambient += FlashAmbient * math.saturate(flash) * FlashTint;
            sky += FlashSky * math.saturate(flash) * FlashTint;

            return new C3SkyLight
            {
                Sun = direct, Ambient = ambient, Sky = sky, Shadow = math.saturate(shadow), Gain = Brightness(ambient, direct),
                Moon = byMoon
            };
        }

        // The factor on what lights itself, as the original's fields do with
        // emission alone: as bright as the world against a clear noon (Gain),
        // in the ambient's hue, so it darkens and cools with the ground.
        public readonly float3 Emission
        {
            get
            {
                float luminance = Luminance(Ambient);
                return luminance > 0f ? Ambient * (Gain / luminance) : new float3(Gain);
            }
        }

        private static float Brightness(float3 ambient, float3 direct) =>
            AmbientWeight * Luminance(ambient) + SunWeight * Luminance(direct);

        private static float Luminance(float3 colour) => math.dot(colour, new float3(0.299f, 0.587f, 0.114f));
    }
}
