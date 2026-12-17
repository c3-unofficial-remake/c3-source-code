// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace C3Rendering
{
    public sealed class C3MapEnvironment
    {
        internal C3MapEnvironment(
            C3MapEnvironmentCore core,
            C3MapDateTime dateTime,
            C3MapSkydome skydome,
            C3MapAir air,
            C3MapClouds clouds,
            C3MapLensFlare lensFlare,
            C3MapMoonLensFlare moonLensFlare,
            IReadOnlyList<C3EnvironmentLight> lights,
            C3EnvironmentLight? mainLight,
            string lensFlareConfiguration,
            bool spawnProceduralCloudsAtStartup = false)
        {
            Core = core;
            DateTime = dateTime;
            Skydome = skydome;
            Air = air;
            Clouds = clouds;
            LensFlare = lensFlare;
            MoonLensFlare = moonLensFlare;
            Lights = lights;
            MainLight = mainLight;
            LensFlareConfiguration = lensFlareConfiguration;
            SpawnProceduralCloudsAtStartup = spawnProceduralCloudsAtStartup;
        }

        public C3MapEnvironmentCore Core { get; }

        public C3MapDateTime DateTime { get; }

        public C3MapSkydome Skydome { get; }

        public C3MapAir Air { get; }

        public C3MapClouds Clouds { get; }

        public C3MapLensFlare LensFlare { get; }

        public C3MapMoonLensFlare MoonLensFlare { get; }

        public IReadOnlyList<C3EnvironmentLight> Lights { get; }

        public C3EnvironmentLight? MainLight { get; }

        public string LensFlareConfiguration { get; }

        public bool SpawnProceduralCloudsAtStartup { get; }
    }

    public sealed class C3MapEnvironmentCore
    {
        internal C3MapEnvironmentCore(
            bool visible,
            bool active,
            C3MapCelestialOrbit sun,
            C3MapCelestialOrbit moon)
        {
            Visible = visible;
            Active = active;
            Sun = sun;
            Moon = moon;
        }

        public bool Visible { get; }

        public bool Active { get; }

        public C3MapCelestialOrbit Sun { get; }

        public C3MapCelestialOrbit Moon { get; }
    }

    public sealed class C3MapCelestialOrbit
    {
        internal C3MapCelestialOrbit(
            int sunriseHour,
            int dawnHour,
            float radius,
            float zOffset,
            float angle)
        {
            SunriseHour = sunriseHour;
            DawnHour = dawnHour;
            Radius = radius;
            ZOffset = zOffset;
            Angle = angle;
        }

        public int SunriseHour { get; }

        public int DawnHour { get; }

        public float Radius { get; }

        public float ZOffset { get; }

        public float Angle { get; }

        // The original's X/Y/Z, converted to Unity world coordinates by the lighting consumer.
        public Vector3 CalculateOrbitPosition(float timeOfDayHours)
        {
            const float SecondsPerHour = 3600f;
            const float SecondsPerDay = 86400f;
            float startSeconds = SunriseHour * SecondsPerHour;
            float endSeconds = DawnHour * SecondsPerHour;
            float currentSeconds = Mathf.Repeat(timeOfDayHours, 24f) * SecondsPerHour;
            float phaseOffset = 0f;
            float lower = startSeconds;
            float upper = endSeconds;
            if (upper < lower)
            {
                phaseOffset = Mathf.PI;
                (lower, upper) = (upper, lower);
            }

            float interval = upper - lower;
            float progress;
            if (interval <= 0f)
            {
                progress = currentSeconds / SecondsPerDay * 2f;
            }
            else if (currentSeconds <= lower)
            {
                progress = 1f +
                    (SecondsPerDay - (lower - currentSeconds) - interval) /
                    (SecondsPerDay - interval);
            }
            else if (currentSeconds > upper)
            {
                // Past the arc, on round to the next one: the hours before
                // midnight carry on into those after it without a jump.
                progress = 1f + (currentSeconds - upper) / (SecondsPerDay - interval);
            }
            else
            {
                progress = (currentSeconds - lower) / interval;
            }

            float orbitAngle = Mathf.PI * progress;
            float tilt = Angle * Mathf.Deg2Rad;
            float cosTilt = Mathf.Cos(tilt);
            return new Vector3(
                Mathf.Cos(phaseOffset + orbitAngle) * cosTilt,
                Mathf.Sin(phaseOffset + orbitAngle) * cosTilt,
                Mathf.Sin(orbitAngle) * Mathf.Sin(tilt) + ZOffset) *
                Radius;
        }
    }

    public sealed class C3MapDateTime
    {
        internal C3MapDateTime(
            int year,
            int month,
            int day,
            int hour,
            int minute,
            int second,
            float speedFactor,
            float normalSpeedFactor,
            bool enabled)
        {
            Year = year;
            Month = month;
            Day = day;
            Hour = hour;
            Minute = minute;
            Second = second;
            SpeedFactor = speedFactor;
            NormalSpeedFactor = normalSpeedFactor;
            Enabled = enabled;
        }

        public int Year { get; }

        public int Month { get; }

        public int Day { get; }

        public int Hour { get; }

        public int Minute { get; }

        public int Second { get; }

        public float SpeedFactor { get; }

        public float NormalSpeedFactor { get; }

        public bool Enabled { get; }

        public float IntervalFactor => SpeedFactor / NormalSpeedFactor;

        public DateTime ToDateTime()
        {
            return new DateTime(
                Year,
                Month,
                Day,
                Hour,
                Minute,
                Second,
                DateTimeKind.Unspecified);
        }

        public int Season => Month switch
        {
            12 or 1 or 2 => 0,
            3 or 4 or 5 => 1,
            6 or 7 or 8 => 2,
            9 or 10 or 11 => 3,
            _ => throw new InvalidDataException($"Invalid Cossacks month: {Month}")
        };
    }

    public sealed class C3MapSkydome
    {
        internal C3MapSkydome(
            bool visible,
            bool active,
            C3MapSkydomeBand upperBand,
            C3MapSkydomeBand lowerBand,
            C3MapStars stars,
            string materialName)
        {
            Visible = visible;
            Active = active;
            UpperBand = upperBand;
            LowerBand = lowerBand;
            Stars = stars;
            MaterialName = materialName;
        }

        public bool Visible { get; }

        public bool Active { get; }

        public C3MapSkydomeBand UpperBand { get; }

        public C3MapSkydomeBand LowerBand { get; }

        public C3MapStars Stars { get; }

        public string MaterialName { get; }
    }

    public sealed class C3MapSkydomeBand
    {
        internal C3MapSkydomeBand(
            float startAngle,
            float stopAngle,
            Vector3 colorRgb,
            int slices,
            int stacks)
        {
            StartAngle = startAngle;
            StopAngle = stopAngle;
            ColorRgb = colorRgb;
            Slices = slices;
            Stacks = stacks;
        }

        public float StartAngle { get; }

        public float StopAngle { get; }

        public Vector3 ColorRgb { get; }

        public int Slices { get; }

        public int Stacks { get; }
    }

    public sealed class C3MapStars
    {
        internal C3MapStars(
            bool visible,
            bool active,
            bool twinkle,
            float radius,
            int maximumCount,
            int startHour,
            int endHour,
            IReadOnlyList<C3MapStar> stars)
        {
            Visible = visible;
            Active = active;
            Twinkle = twinkle;
            Radius = radius;
            MaximumCount = maximumCount;
            StartHour = startHour;
            EndHour = endHour;
            Stars = stars;
        }

        public bool Visible { get; }

        public bool Active { get; }

        public bool Twinkle { get; }

        public float Radius { get; }

        public int MaximumCount { get; }

        public int StartHour { get; }

        public int EndHour { get; }

        public IReadOnlyList<C3MapStar> Stars { get; }
    }

    public sealed class C3MapStar
    {
        internal C3MapStar(
            Vector4 color,
            float phi,
            float theta,
            float magnitude)
        {
            Color = color;
            Phi = phi;
            Theta = theta;
            Magnitude = magnitude;
        }

        public Vector4 Color { get; }

        public float Phi { get; }

        public float Theta { get; }

        public float Magnitude { get; }
    }

    public sealed class C3MapLensFlareSecondary
    {
        internal C3MapLensFlareSecondary(Vector2 scale, Vector2 multiplier)
        {
            Scale = scale;
            Multiplier = multiplier;
        }

        public Vector2 Scale { get; }

        public Vector2 Multiplier { get; }
    }

    public sealed class C3MapLensFlare
    {
        internal C3MapLensFlare(
            bool autoDepthTest,
            bool flareIsNotOccluded,
            bool proceduralVisible,
            int texturedSize,
            int texturedSeed,
            int texturedSecondaryCount,
            bool texturedAutoDepthTest,
            bool texturedVisible,
            Vector2 glowScale,
            Vector2 glowSecondaryScale,
            Vector2 raysScale,
            Vector2 ringScale,
            Vector2 ringMultiplier,
            Vector2 secondariesScale,
            IReadOnlyList<C3MapLensFlareSecondary> secondaries,
            bool textured,
            int interpolationTime)
        {
            AutoDepthTest = autoDepthTest;
            FlareIsNotOccluded = flareIsNotOccluded;
            ProceduralVisible = proceduralVisible;
            TexturedSize = texturedSize;
            TexturedSeed = texturedSeed;
            TexturedSecondaryCount = texturedSecondaryCount;
            TexturedAutoDepthTest = texturedAutoDepthTest;
            TexturedVisible = texturedVisible;
            GlowScale = glowScale;
            GlowSecondaryScale = glowSecondaryScale;
            RaysScale = raysScale;
            RingScale = ringScale;
            RingMultiplier = ringMultiplier;
            SecondariesScale = secondariesScale;
            Secondaries = secondaries;
            Textured = textured;
            InterpolationTime = interpolationTime;
        }

        public bool AutoDepthTest { get; }

        public bool FlareIsNotOccluded { get; }

        public bool ProceduralVisible { get; }

        public int TexturedSize { get; }

        public int TexturedSeed { get; }

        public int TexturedSecondaryCount { get; }

        public bool TexturedAutoDepthTest { get; }

        public bool TexturedVisible { get; }

        public Vector2 GlowScale { get; }

        public Vector2 GlowSecondaryScale { get; }

        public Vector2 RaysScale { get; }

        public Vector2 RingScale { get; }

        public Vector2 RingMultiplier { get; }

        public Vector2 SecondariesScale { get; }

        public IReadOnlyList<C3MapLensFlareSecondary> Secondaries { get; }

        public bool Textured { get; }

        public int InterpolationTime { get; }
    }

    public sealed class C3MapMoonLensFlare
    {
        internal C3MapMoonLensFlare(
            int texturedSize,
            int texturedSeed,
            int texturedSecondaryCount,
            bool texturedAutoDepthTest,
            bool texturedVisible)
        {
            TexturedSize = texturedSize;
            TexturedSeed = texturedSeed;
            TexturedSecondaryCount = texturedSecondaryCount;
            TexturedAutoDepthTest = texturedAutoDepthTest;
            TexturedVisible = texturedVisible;
        }

        public int TexturedSize { get; }

        public int TexturedSeed { get; }

        public int TexturedSecondaryCount { get; }

        public bool TexturedAutoDepthTest { get; }

        public bool TexturedVisible { get; }
    }

    public sealed class C3MapAir
    {
        internal C3MapAir(bool active, int weather, Vector4 wind, int precipitation = 0)
        {
            Active = active;
            Weather = weather;
            Wind = wind;
            Precipitation = precipitation;
        }

        public bool Active { get; }

        public int Weather { get; }

        public Vector4 Wind { get; }

        // Precipitation strength (C3WorldEdit.MaximumPrecipitation); the
        // original has none, so its maps hold zero.
        public int Precipitation { get; }
    }

    public sealed class C3MapClouds
    {
        internal C3MapClouds(
            bool visible,
            bool active,
            float horizon,
            float height,
            float speedFactor,
            IReadOnlyList<C3MapCloud> clouds)
        {
            Visible = visible;
            Active = active;
            Horizon = horizon;
            Height = height;
            SpeedFactor = speedFactor;
            Clouds = clouds;
        }

        public bool Visible { get; }

        public bool Active { get; }

        public float Horizon { get; }

        public float Height { get; }

        public float SpeedFactor { get; }

        public IReadOnlyList<C3MapCloud> Clouds { get; }
    }

    public sealed class C3MapCloud
    {
        internal C3MapCloud(
            bool visible,
            bool active,
            float heightDispersion,
            float billboardFactor,
            float alphaLerpDistance,
            float speedFactor,
            float height,
            float width,
            float pitchAngle,
            Vector4 coordinates,
            string materialName)
        {
            Visible = visible;
            Active = active;
            HeightDispersion = heightDispersion;
            BillboardFactor = billboardFactor;
            AlphaLerpDistance = alphaLerpDistance;
            SpeedFactor = speedFactor;
            Height = height;
            Width = width;
            PitchAngle = pitchAngle;
            Coordinates = coordinates;
            MaterialName = materialName;
        }

        public bool Visible { get; }

        public bool Active { get; }

        public float HeightDispersion { get; }

        public float BillboardFactor { get; }

        public float AlphaLerpDistance { get; }

        public float SpeedFactor { get; }

        public float Height { get; }

        public float Width { get; }

        public float PitchAngle { get; }

        public Vector4 Coordinates { get; }

        public string MaterialName { get; }
    }

    [Serializable]
    public sealed class C3EnvironmentLight
    {
        internal C3EnvironmentLight(
            Vector4 ambient,
            float constantAttenuation,
            Vector4 diffuse,
            float linearAttenuation,
            float quadraticAttenuation,
            byte lightStyle,
            bool shining,
            Vector4 specular,
            float spotCutoff,
            Vector4 position,
            Vector4 spotDirection,
            float spotExponent,
            string name)
        {
            Ambient = ambient;
            ConstantAttenuation = constantAttenuation;
            Diffuse = diffuse;
            LinearAttenuation = linearAttenuation;
            QuadraticAttenuation = quadraticAttenuation;
            LightStyle = lightStyle;
            Shining = shining;
            Specular = specular;
            SpotCutoff = spotCutoff;
            Position = position;
            SpotDirection = spotDirection;
            SpotExponent = spotExponent;
            Name = name;
        }

        [field: SerializeField]
        public Vector4 Ambient { get; private set; }

        [field: SerializeField]
        public float ConstantAttenuation { get; private set; }

        [field: SerializeField]
        public Vector4 Diffuse { get; private set; }

        [field: SerializeField]
        public float LinearAttenuation { get; private set; }

        [field: SerializeField]
        public float QuadraticAttenuation { get; private set; }

        [field: SerializeField]
        public byte LightStyle { get; private set; }

        [field: SerializeField]
        public bool Shining { get; private set; }

        [field: SerializeField]
        public Vector4 Specular { get; private set; }

        [field: SerializeField]
        public float SpotCutoff { get; private set; }

        [field: SerializeField]
        public Vector4 Position { get; private set; }

        [field: SerializeField]
        public Vector4 SpotDirection { get; private set; }

        [field: SerializeField]
        public float SpotExponent { get; private set; }

        [field: SerializeField]
        public string Name { get; private set; }
    }

}
