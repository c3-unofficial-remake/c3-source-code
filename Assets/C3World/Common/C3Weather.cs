// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // A match's sky as its server last set it (C3MapState.Sky), which its
    // saves keep, so a continued match goes on with the sky it had: edits,
    // a change under way and the weather it would have drawn. Until Set (a
    // new match, or a map nobody played), its server starts from the map
    // and the rules (C3MapState.ApplyRules).
    public struct C3MatchSky : IComponentData
    {
        public uint Seed;
        public byte Set;
        public float2 Wind;
        public int Weather;
        public int Precipitation;
        public byte Cycle;
        public float ClockSpeed;
        public byte HasHour;
        public float Hour;
        public byte HasAnchorHour;
        public float AnchorHour;
        public ulong HourTick;
        // 0 for none, else 1 + the strength (C3WorldSky.Drawn).
        public byte Drawn;
        public byte Changing;
        public ulong ChangeTick;
        public C3WeatherState ChangeFrom;
        public double2 DriftFrom;
        public double2 FogDriftFrom;
        public float WetFrom;

        public static C3MatchSky Of(in C3WorldSky sky) => new()
        {
            Seed = sky.Seed, Set = 1, Wind = sky.Wind, Weather = sky.Weather, Precipitation = sky.Precipitation,
            Cycle = sky.Cycle ? (byte)1 : (byte)0, ClockSpeed = sky.ClockSpeed,
            HasHour = sky.Hour.HasValue ? (byte)1 : (byte)0, Hour = sky.Hour ?? 0f,
            HasAnchorHour = sky.AnchorHour.HasValue ? (byte)1 : (byte)0, AnchorHour = sky.AnchorHour ?? 0f,
            HourTick = sky.HourTick, Drawn = sky.Drawn is { } drawn ? (byte)(1 + (byte)drawn) : (byte)0,
            Changing = sky.ChangeTick.HasValue ? (byte)1 : (byte)0, ChangeTick = sky.ChangeTick ?? 0, ChangeFrom = sky.ChangeFrom,
            DriftFrom = sky.DriftFrom, FogDriftFrom = sky.FogDriftFrom, WetFrom = sky.WetFrom
        };

        public readonly C3WorldSky Sky => new()
        {
            Seed = Seed, Wind = Wind, Weather = Weather, Precipitation = Precipitation, Cycle = Cycle != 0, ClockSpeed = ClockSpeed,
            Hour = HasHour != 0 ? Hour : null, AnchorHour = HasAnchorHour != 0 ? AnchorHour : null, HourTick = HourTick,
            Drawn = Drawn > 0 ? (C3WeatherStrengthRule)(Drawn - 1) : null,
            ChangeTick = Changing != 0 ? ChangeTick : null, ChangeFrom = Changing != 0 ? ChangeFrom : default,
            DriftFrom = Changing != 0 ? DriftFrom : default, FogDriftFrom = Changing != 0 ? FogDriftFrom : default,
            WetFrom = Changing != 0 ? WetFrom : 0f
        };
    }

    // What the sky shows at a moment: its cloud level (the original's, 0 to
    // C3WorldEdit.MaximumWeather), its precipitation strength (0 to
    // C3WorldEdit.MaximumPrecipitation), its wind (the original's X and Z)
    // and the gust that wind carries now, a factor of its force.
    public struct C3WeatherState : System.IEquatable<C3WeatherState>
    {
        public float Clouds;
        public float Precipitation;
        public float2 Wind;
        public float Gust;

        public readonly bool IsValid => float.IsFinite(Clouds) && Clouds >= 0f && Clouds <= C3WorldEdit.MaximumWeather &&
            float.IsFinite(Precipitation) && Precipitation >= 0f && Precipitation <= C3WorldEdit.MaximumPrecipitation &&
            math.all(math.isfinite(Wind)) && math.all(math.abs(Wind) <= C3WorldEdit.MaximumWind) &&
            float.IsFinite(Gust) && Gust >= 0f && Gust <= MaximumGust;

        // A gust at most this factor of the wind (C3Weather).
        public const float MaximumGust = 2f;

        public readonly bool Equals(C3WeatherState other) => Clouds.Equals(other.Clouds) &&
            Precipitation.Equals(other.Precipitation) && Wind.Equals(other.Wind) && Gust.Equals(other.Gust);
        public override readonly bool Equals(object? obj) => obj is C3WeatherState other && Equals(other);
        public override readonly int GetHashCode() => System.HashCode.Combine(Clouds, Precipitation, Wind, Gust);
    }

    // A lightning strike of a storm (C3Weather.Strikes): its match time, its
    // place as a share of the map's width and height, how bright it is
    // against the brightest, and the seed of its bolt's shape.
    public struct C3LightningStrike
    {
        public double Seconds;
        public float2 Place;
        public float Brightness;
        public uint Shape;
    }

    // The server's weather as a function of its sky and the match time: the server and every view evaluate the same
    // sky at the same time to the same weather, so nothing but a change of
    // the sky is ever sent. Presentation only: nothing in play reads it.
    public static class C3Weather
    {
        // Match seconds a change of the weather eases over.
        public const double ChangeSeconds = 20d;
        // Match seconds between the drawn weather's turns: it eases from one
        // to the next, so a clear spell, a build-up, a downpour and its
        // easing off each last about this long.
        public const double TurnSeconds = 150d;
        // The drawn weather's wetness at which clouds start and finish
        // gathering, and at which precipitation starts and peaks.
        private const float CloudsFrom = 0.25f, CloudsFull = 0.65f, FallFrom = 0.6f, FallFull = 0.92f;
        // A clear sky's few clouds.
        private const float ClearClouds = 5f;
        // How far the wind's heading wanders either side of its own, in
        // radians, and the match seconds between its turns.
        private const float Wander = 0.6f;
        private const double WanderSeconds = 90d;
        // How much its force swells and slackens, and the seconds between.
        private const float Swell = 0.25f;
        private const double SwellSeconds = 60d;
        // How much heavier the wind blows at the heaviest precipitation.
        private const float StormWind = 1f;
        // Gusts: their seconds apart, and how strong at calm and at the
        // heaviest precipitation.
        private const double GustSeconds = 5d;
        private const float GustCalm = 0.3f, GustStorm = 0.6f;
        // The wind a map without one of its own starts from, its force
        // between these (the original's wind length).
        private const float StartWindLeast = 0.6f, StartWindMost = 1.6f;

        // The clouds and the precipitation strength the drawn weather peaks
        // at under each strength.
        public static (int Clouds, int Precipitation) Cap(C3WeatherStrengthRule strength) => strength switch
        {
            C3WeatherStrengthRule.Light => (60, 3),
            C3WeatherStrengthRule.Heavy => (C3WorldEdit.MaximumWeather, C3WorldEdit.MaximumPrecipitation),
            _ => (85, 6)
        };

        // The hour each time of day starts at: the original's sun is up
        // from 7 to 23.
        public static float? Hour(C3TimeOfDayRule time) => time switch
        {
            C3TimeOfDayRule.Dawn => 7.5f,
            C3TimeOfDayRule.Day => 13f,
            C3TimeOfDayRule.Dusk => 21.5f,
            C3TimeOfDayRule.Night => 2f,
            _ => null
        };

        // Game seconds a second of each day and night speed; Off holds the
        // hour. The original's clock runs at Slow's.
        public static float? ClockSpeed(C3DayCycleRule cycle) => cycle switch
        {
            C3DayCycleRule.Off => 0f,
            C3DayCycleRule.Slow => 8f,
            C3DayCycleRule.Normal => 24f,
            C3DayCycleRule.Fast => 96f,
            _ => null
        };

        // A wind for a map without one of its own, by the seed.
        public static float2 StartWind(uint seed)
        {
            float angle = Hash(seed, 0x5157u) * 2f * math.PI;
            float force = math.lerp(StartWindLeast, StartWindMost, Hash(seed, 0x5158u));
            return new float2(math.cos(angle), math.sin(angle)) * force;
        }

        // What the sky shows seconds into the match, a change under way
        // eased in.
        public static C3WeatherState At(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            C3WeatherState target = Target(sky, seconds);
            if (sky.ChangeTick is not { } tick || ticksPerSecond <= 0) return target;
            double progress = (seconds - (double)tick / ticksPerSecond) / ChangeSeconds;
            if (progress >= 1d) return target;
            float eased = math.smoothstep(0f, 1f, (float)math.saturate(progress));
            C3WeatherState from = sky.ChangeFrom;
            return new C3WeatherState
            {
                Clouds = math.lerp(from.Clouds, target.Clouds, eased),
                Precipitation = math.lerp(from.Precipitation, target.Precipitation, eased),
                Wind = Turn(from.Wind, target.Wind, eased),
                Gust = math.lerp(from.Gust, target.Gust, eased)
            };
        }

        // What the sky shows with no change under way.
        public static C3WeatherState Target(in C3WorldSky sky, double seconds)
        {
            float clouds = sky.Weather, precipitation = sky.Precipitation;
            if (sky.Drawn is { } strength)
            {
                (int cloudCap, int fallCap) = Cap(strength);
                float wetness = Noise(sky.Seed, 0x7E7u, seconds / TurnSeconds);
                clouds = math.lerp(ClearClouds, cloudCap, math.smoothstep(CloudsFrom, CloudsFull, wetness));
                precipitation = fallCap * math.smoothstep(FallFrom, FallFull, wetness);
            }
            float heavy = precipitation / C3WorldEdit.MaximumPrecipitation;
            float2 wind = sky.Wind;
            float gust = 1f;
            if (sky.Seed != 0)
            {
                float force = math.length(wind);
                float heading = force > 0f ? math.atan2(wind.y, wind.x) : Hash(sky.Seed, 0x5157u) * 2f * math.PI;
                heading += Wander * (2f * Noise(sky.Seed, 0xA11u, seconds / WanderSeconds) - 1f);
                force *= 1f + Swell * (2f * Noise(sky.Seed, 0xB22u, seconds / SwellSeconds) - 1f);
                force = force * (1f + StormWind * heavy) + StormWind * heavy;
                wind = new float2(math.cos(heading), math.sin(heading)) *
                    math.min(force, C3WorldEdit.MaximumWind);
                gust = 1f + math.lerp(GustCalm, GustStorm, heavy) *
                    math.max(0f, 2f * Noise(sky.Seed, 0xC33u, seconds / GustSeconds) - 1f);
            }
            return new C3WeatherState { Clouds = clouds, Precipitation = precipitation, Wind = wind, Gust = gust };
        }

        // How wet rain has made the ground, 0 to 1, for the view
        // (C3PrecipitationSurface): it wets within about Wetting seconds of
        // full rain and, once it stops, dries evenly to dry ground within
        // Drying seconds of being wet through, never lingering damp under a
        // clear sky. It sums the weather in steps from the sky's last change,
        // where it had WetFrom, and from no further back than WetnessMemory,
        // long past drying and past steady rain wetting it through; so a
        // seek and a rejoin show what playing up to the time does, and a
        // change of the sky carries it on.
        public const float Wetting = 40f, Drying = 120f;
        public const double WetnessMemory = 6d * Drying;
        public const double WetnessStepSeconds = 1d;

        public static float Wetness(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            long first = WetnessFirst(sky, seconds, ticksPerSecond);
            float wetness = WetnessAtFirst(sky, first, ticksPerSecond);
            long wanted = WetnessSteps(seconds);
            for (long step = first; step < wanted; step++) wetness = WetnessStep(sky, step, ticksPerSecond, wetness);
            return wetness;
        }

        // The whole steps before seconds.
        public static long WetnessSteps(double seconds) => (long)math.floor(seconds / WetnessStepSeconds);

        // The step the wetness at seconds sums from.
        public static long WetnessFirst(in C3WorldSky sky, double seconds, int ticksPerSecond) => math.min(WetnessSteps(seconds),
            (long)math.ceil(math.max(math.max(seconds - WetnessMemory, 0d), DriftStart(sky, ticksPerSecond)) / WetnessStepSeconds));

        // The wetness at the step it sums from: the sky's at its change when
        // it sums from there, else dry.
        public static float WetnessAtFirst(in C3WorldSky sky, long first, int ticksPerSecond) =>
            sky.ChangeTick.HasValue && first == (long)math.ceil(DriftStart(sky, ticksPerSecond) / WetnessStepSeconds) ? sky.WetFrom : 0f;

        // The wetness after one more step: rain wets the ground as hard as
        // it falls; with less, it dries at a steady pace down to what falls.
        public static float WetnessStep(in C3WorldSky sky, long step, int ticksPerSecond, float wetness)
        {
            float fall = math.saturate(At(sky, step * WetnessStepSeconds, ticksPerSecond).Precipitation / C3WorldEdit.MaximumPrecipitation);
            if (fall > wetness)
                return wetness + (fall - wetness) * (1f - math.exp(-(float)WetnessStepSeconds * fall / Wetting));
            return math.max(fall, wetness - (float)WetnessStepSeconds / Drying);
        }

        // Match seconds a step of the drift (Drift): short beside a gust.
        public const double DriftStepSeconds = 0.25d;

        // How far the wind has carried what drifts with it (precipitation)
        // along the world's x and z by then: what it had at the sky's last
        // change (DriftFrom) and the wind since, summed in fixed steps, so the
        // same sky at the same time gives the same drift whatever came before,
        // and a change of the sky carries it on.
        public static double2 Drift(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            double start = DriftStart(sky, ticksPerSecond);
            if (seconds <= start) return sky.DriftFrom;
            long steps = DriftSteps(start, seconds);
            double2 travel = double2.zero;
            for (long step = 0; step < steps; step++) travel = DriftStep(sky, start, step, ticksPerSecond, travel);
            return DriftAt(sky, start, steps, seconds, ticksPerSecond, travel);
        }

        public static double DriftStart(in C3WorldSky sky, int ticksPerSecond) =>
            sky.ChangeTick is { } tick && ticksPerSecond > 0 ? (double)tick / ticksPerSecond : 0d;

        public static long DriftSteps(double start, double seconds) => (long)math.floor((seconds - start) / DriftStepSeconds);

        // The sum after one more step.
        public static double2 DriftStep(in C3WorldSky sky, double start, long step, int ticksPerSecond, double2 travel) =>
            travel + DriftVelocity(sky, start + step * DriftStepSeconds, ticksPerSecond) * DriftStepSeconds;

        // The drift at seconds from the sum of the whole steps before it.
        public static double2 DriftAt(in C3WorldSky sky, double start, long steps, double seconds, int ticksPerSecond,
            double2 travel) => sky.DriftFrom + (travel + DriftVelocity(sky, start + steps * DriftStepSeconds, ticksPerSecond) *
                (seconds - start - steps * DriftStepSeconds));

        // How far fog has carried along the world's x and z by then: what it
        // had at the sky's last change (FogDriftFrom) and the historical wind
        // heading since, summed in the same fixed steps as Drift. Fog moves at
        // a constant one metre a second, so gusts and wind force do not change
        // its speed.
        public static double2 FogDrift(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            double start = DriftStart(sky, ticksPerSecond);
            if (seconds <= start) return sky.FogDriftFrom;
            long steps = DriftSteps(start, seconds);
            double2 travel = double2.zero;
            for (long step = 0; step < steps; step++)
                travel = FogDriftStep(sky, start, step, ticksPerSecond, travel);
            return FogDriftAt(sky, start, steps, seconds, ticksPerSecond, travel);
        }

        // The sum after one more fixed step of fog drift.
        public static double2 FogDriftStep(in C3WorldSky sky, double start, long step, int ticksPerSecond,
            double2 travel) => travel + FogDriftVelocity(sky, start + step * DriftStepSeconds, ticksPerSecond) *
                DriftStepSeconds;

        // The fog drift at seconds from the sum of its whole steps before it.
        public static double2 FogDriftAt(in C3WorldSky sky, double start, long steps, double seconds, int ticksPerSecond,
            double2 travel) => sky.FogDriftFrom + (travel + FogDriftVelocity(sky,
                start + steps * DriftStepSeconds, ticksPerSecond) *
                (seconds - start - steps * DriftStepSeconds));

        // The wind as it carries things: downwind on the world's x and z
        // (the original's X and -Z), its gust in it.
        private static double2 DriftVelocity(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            C3WeatherState shown = At(sky, seconds, ticksPerSecond);
            float2 wind = shown.Wind * shown.Gust;
            return new double2(wind.x, -wind.y);
        }

        // The fog follows the wind's historical heading, not its varying
        // force. A calm map keeps the same default heading as fog clouds.
        private static double2 FogDriftVelocity(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            float2 wind = At(sky, seconds, ticksPerSecond).Wind;
            float2 direction = math.lengthsq(wind) > 0f
                ? math.normalize(new float2(wind.x, -wind.y))
                : math.normalize(new float2(-0.742f, 0.867f));
            return (double2)direction;
        }

        // The share of the precipitation scale a downpour storms from, and
        // at which its storm peaks: above every strength's cap but Heavy's.
        private const float StormFrom = 0.75f, StormFull = 1f;
        // How many of the downpours that reach it storm, and the band the
        // seed's draw eases a storm in and out over.
        private const float StormShare = 0.5f, StormEase = 0.1f;
        // Match seconds a slot of the strikes: at most one strike falls in a
        // slot, in its first half, so two strikes stand at least half a slot
        // apart and a flash never repeats faster than a viewer can bear.
        public const double StrikeSlotSeconds = 2d;
        // The chance a slot strikes at the storm's peak.
        private const float StrikeChance = 0.55f;
        // How bright the dimmest strike is against the brightest.
        private const float StrikeLeast = 0.35f;

        // How stormy the sky is seconds into the match, 0 to 1: the seed
        // turns some downpours at the top of the scale into storms, which
        // build and fade with them.
        public static float Storm(in C3WorldSky sky, double seconds, int ticksPerSecond)
        {
            C3WeatherState shown = At(sky, seconds, ticksPerSecond);
            float heavy = math.smoothstep(StormFrom, StormFull, shown.Precipitation / C3WorldEdit.MaximumPrecipitation);
            if (heavy <= 0f) return 0f;
            float draw = MixedNoise(sky.Seed, 0x5707u, seconds / TurnSeconds);
            return heavy * math.smoothstep(1f - StormShare - StormEase, 1f - StormShare + StormEase, draw);
        }

        // The strikes falling from seconds from up to seconds to, earliest
        // first, each at a whole tick where the match has ticks.
        public static void Strikes(in C3WorldSky sky, double from, double to, int ticksPerSecond,
            System.Collections.Generic.List<C3LightningStrike> into)
        {
            into.Clear();
            if (!(to > from)) return;
            long first = (long)math.floor(from / StrikeSlotSeconds), last = (long)math.floor(to / StrikeSlotSeconds);
            for (long slot = first; slot <= last; slot++)
            {
                if (StrikeIn(sky, slot, ticksPerSecond) is not { } strike) continue;
                if (strike.Seconds >= from && strike.Seconds < to) into.Add(strike);
            }
        }

        // The strike a slot holds, if any.
        public static C3LightningStrike? StrikeIn(in C3WorldSky sky, long slot, int ticksPerSecond)
        {
            double start = slot * StrikeSlotSeconds;
            uint index = (uint)slot ^ (uint)(slot >> 32);
            if (Mixed(sky.Seed, 0x1170u, index, 0u) >= StrikeChance * Storm(sky, start, ticksPerSecond)) return null;
            double seconds = start + Mixed(sky.Seed, 0x1170u, index, 1u) * StrikeSlotSeconds * 0.5d;
            if (ticksPerSecond > 0) seconds = math.ceil(seconds * ticksPerSecond) / ticksPerSecond;
            return new C3LightningStrike
            {
                Seconds = seconds,
                Place = new float2(Mixed(sky.Seed, 0x1170u, index, 2u), Mixed(sky.Seed, 0x1170u, index, 3u)),
                Brightness = math.lerp(StrikeLeast, 1f, Mixed(sky.Seed, 0x1170u, index, 4u)),
                Shape = Avalanche(math.hash(new uint4(sky.Seed, 0x1170u, index, 5u)))
            };
        }

        // Unity's hash of a vector is linear in its parts, so two streams of
        // it move together; the storm's draws mix it through, so a storm
        // never follows from the downpour's own draw.
        private static float Mixed(uint seed, uint stream, uint value, uint part) =>
            (Avalanche(math.hash(new uint4(seed, stream, value, part))) >> 8) * (1f / (1 << 24));

        private static uint Avalanche(uint hash)
        {
            hash ^= hash >> 16;
            hash *= 0x85EBCA6Bu;
            hash ^= hash >> 13;
            hash *= 0xC2B2AE35u;
            return hash ^ (hash >> 16);
        }

        private static float MixedNoise(uint seed, uint stream, double at)
        {
            double step = math.floor(at);
            long index = (long)step;
            float from = Mixed(seed, stream, (uint)index, (uint)(index >> 32));
            float to = Mixed(seed, stream, (uint)(index + 1), (uint)((index + 1) >> 32));
            return math.lerp(from, to, math.smoothstep(0f, 1f, (float)(at - step)));
        }

        // The wind from one to another, its heading the short way round.
        private static float2 Turn(float2 from, float2 to, float t)
        {
            float fromForce = math.length(from), toForce = math.length(to);
            if (fromForce <= 0f || toForce <= 0f) return math.lerp(from, to, t);
            float fromHeading = math.atan2(from.y, from.x);
            float turn = math.atan2(to.y, to.x) - fromHeading;
            turn -= 2f * math.PI * math.round(turn / (2f * math.PI));
            float heading = fromHeading + turn * t;
            return new float2(math.cos(heading), math.sin(heading)) * math.lerp(fromForce, toForce, t);
        }

        // Smooth noise in 0..1 along time: a value per whole step, eased
        // between.
        private static float Noise(uint seed, uint stream, double at)
        {
            double step = math.floor(at);
            float within = (float)(at - step);
            long index = (long)step;
            float from = Hash(seed ^ stream, (uint)index ^ (uint)(index >> 32));
            float to = Hash(seed ^ stream, (uint)(index + 1) ^ (uint)((index + 1) >> 32));
            return math.lerp(from, to, math.smoothstep(0f, 1f, within));
        }

        private static float Hash(uint seed, uint value)
        {
            uint hash = math.hash(new uint2(seed, value));
            return (hash >> 8) * (1f / (1 << 24));
        }
    }
}
