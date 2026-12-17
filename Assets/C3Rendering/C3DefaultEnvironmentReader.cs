// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Materials;
using C3Lua;
using C3Assets;
using UnityEngine;

namespace C3Rendering
{
    public static class C3DefaultEnvironmentReader
    {
        public static C3MapEnvironment Read(string gameRoot)
        {
            C3DefaultEnvironmentRow environment = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("environment").Environment;
            C3DefaultDateTimeRow dateTime = environment.DateTime;
            C3DefaultSkydomeRow skydome = environment.Skydome;
            C3DefaultStarsRow stars = skydome.Stars;
            C3DefaultAirRow air = environment.Air;
            C3CloudConfigurationRow clouds = environment.Clouds;
            C3DefaultLensFlareRow lensFlare = environment.LensFlare;
            C3DefaultLightRow light = environment.Lights;
            string lensFlareConfiguration = environment.LensFlareConfiguration;

            C3EnvironmentLight mainLight = new(
                light.Ambient.Color,
                light.ConstantAttenuation,
                light.Diffuse.Color,
                light.LinearAttenuation,
                light.QuadraticAttenuation,
                (byte)light.LightStyle,
                light.Shining,
                light.Specular.Color,
                light.SpotCutoff,
                light.Position.Vector,
                light.SpotDirection.Vector,
                light.SpotExponent,
                light.Name);
            C3EnvironmentLight[] lights = { mainLight };

            return new C3MapEnvironment(
                new C3MapEnvironmentCore(
                    environment.Visible,
                    environment.Active,
                    new C3MapCelestialOrbit(
                        environment.SunriseHour,
                        environment.DawnHour,
                        environment.OrbitRadius,
                        environment.ZOffset,
                        environment.OrbitAngle),
                    new C3MapCelestialOrbit(
                        environment.MoonSunriseHour,
                        environment.MoonDawnHour,
                        environment.MoonOrbitRadius,
                        environment.MoonZOffset,
                        environment.MoonOrbitAngle)),
                new C3MapDateTime(
                    dateTime.Year,
                    dateTime.Month,
                    dateTime.Day,
                    dateTime.Hour,
                    dateTime.Minute,
                    dateTime.Second,
                    dateTime.SpeedFactor,
                    dateTime.NormalSpeedFactor,
                    enabled: false),
                new C3MapSkydome(
                    skydome.Visible,
                    skydome.Active,
                    MapBand(skydome.UpperBand),
                    MapBand(skydome.LowerBand),
                    new C3MapStars(
                        stars.Visible,
                        stars.Active,
                        stars.Twinkle,
                        stars.Radius,
                        stars.MaximumCount,
                        stars.StartHour,
                        stars.EndHour,
                        Array.Empty<C3MapStar>()),
                    skydome.MaterialName),
                new C3MapAir(air.Active, air.Weather, air.WindVector.Vector),
                new C3MapClouds(
                    clouds.Visible,
                    clouds.Active,
                    clouds.Horizon,
                    clouds.Height,
                    clouds.SpeedFactor,
                    Array.Empty<C3MapCloud>()),
                MapLensFlare(lensFlare),
                new C3MapMoonLensFlare(
                    texturedSize: 50,
                    texturedSeed: UnityEngine.Random.Range(0, 2000) + 0x1d1,
                    texturedSecondaryCount: 8,
                    texturedAutoDepthTest: true,
                    texturedVisible: true),
                lights,
                mainLight,
                lensFlareConfiguration,
                spawnProceduralCloudsAtStartup: true);
        }

        private static C3MapSkydomeBand MapBand(C3DefaultSkydomeBandRow source)
        {
            Color color = source.StartColor.Color;
            return new C3MapSkydomeBand(
                source.StartAngle,
                source.StopAngle,
                new Vector3(color.r, color.g, color.b),
                source.Slices,
                source.Stacks);
        }

        private static C3MapLensFlare MapLensFlare(
            C3DefaultLensFlareRow source)
        {
            C3MapLensFlareSecondary[] secondaries =
            {
                Secondary(source, 0),
                Secondary(source, 1),
                Secondary(source, 2),
                Secondary(source, 3),
                Secondary(source, 4),
                Secondary(source, 5)
            };
            return new C3MapLensFlare(
                source.AutoDepthTest,
                source.FlareIsNotOccluded,
                source.ProceduralVisible,
                source.TexturedSize,
                source.TexturedSeed,
                source.TexturedSecondaryCount,
                source.TexturedAutoDepthTest,
                source.TexturedVisible,
                new Vector2(source.GlowScaleX, source.GlowScaleY),
                new Vector2(source.GlowSecondaryScaleX, source.GlowSecondaryScaleY),
                new Vector2(source.RaysScaleX, source.RaysScaleY),
                new Vector2(source.RingScaleX, source.RingScaleY),
                new Vector2(source.RingMultiplierX, source.RingMultiplierY),
                new Vector2(source.SecondariesScaleX, source.SecondariesScaleY),
                secondaries,
                source.Textured,
                interpolationTime: 0);
        }

        private static C3MapLensFlareSecondary Secondary(
            C3DefaultLensFlareRow source,
            int index)
        {
            return index switch
            {
                0 => new C3MapLensFlareSecondary(
                    new Vector2(source.Secondary0ScaleX, source.Secondary0ScaleY),
                    new Vector2(
                        source.Secondary0MultiplierX,
                        source.Secondary0MultiplierY)),
                1 => new C3MapLensFlareSecondary(
                    new Vector2(source.Secondary1ScaleX, source.Secondary1ScaleY),
                    new Vector2(
                        source.Secondary1MultiplierX,
                        source.Secondary1MultiplierY)),
                2 => new C3MapLensFlareSecondary(
                    new Vector2(source.Secondary2ScaleX, source.Secondary2ScaleY),
                    new Vector2(
                        source.Secondary2MultiplierX,
                        source.Secondary2MultiplierY)),
                3 => new C3MapLensFlareSecondary(
                    new Vector2(source.Secondary3ScaleX, source.Secondary3ScaleY),
                    new Vector2(
                        source.Secondary3MultiplierX,
                        source.Secondary3MultiplierY)),
                4 => new C3MapLensFlareSecondary(
                    new Vector2(source.Secondary4ScaleX, source.Secondary4ScaleY),
                    new Vector2(
                        source.Secondary4MultiplierX,
                        source.Secondary4MultiplierY)),
                5 => new C3MapLensFlareSecondary(
                    new Vector2(source.Secondary5ScaleX, source.Secondary5ScaleY),
                    new Vector2(
                        source.Secondary5MultiplierX,
                        source.Secondary5MultiplierY)),
                _ => throw new ArgumentOutOfRangeException(nameof(index))
            };
        }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultEnvironmentRow
    {
        public bool Visible { get; set; }

        public bool Active { get; set; }

        public int SunriseHour { get; set; }

        public int DawnHour { get; set; }

        public float OrbitRadius { get; set; }

        public float ZOffset { get; set; }

        public float OrbitAngle { get; set; }

        public int MoonSunriseHour { get; set; }
        public int MoonDawnHour { get; set; }
        public float MoonOrbitRadius { get; set; }
        public float MoonZOffset { get; set; }

        public float MoonOrbitAngle { get; set; }

        public C3DefaultDateTimeRow DateTime { get; set; }
        public C3DefaultSkydomeRow Skydome { get; set; }
        public C3DefaultAirRow Air { get; set; }
        public C3CloudConfigurationRow Clouds { get; set; }
        public C3DefaultLensFlareRow LensFlare { get; set; }
        public C3DefaultLightRow Lights { get; set; }
        // The lens flare's configuration, the key a map names it by.
        public string LensFlareConfiguration { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultDateTimeRow
    {
        public int Year { get; set; }
        public int Month { get; set; }
        public int Day { get; set; }
        public int Hour { get; set; }
        public int Minute { get; set; }
        public int Second { get; set; }
        public float SpeedFactor { get; set; }
        public float NormalSpeedFactor { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultSkydomeRow
    {
        public bool Visible { get; set; }

        public bool Active { get; set; }

        public C3DefaultSkydomeBandRow UpperBand { get; set; }

        public C3DefaultSkydomeBandRow LowerBand { get; set; }

        public C3DefaultStarsRow Stars { get; set; }

        public string MaterialName { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultSkydomeBandRow
    {
        public float StartAngle { get; set; }
        public float StopAngle { get; set; }
        public C3Objects.C3MaterialColorRow StartColor { get; set; }
        public int Slices { get; set; }
        public int Stacks { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultStarsRow
    {
        public bool Visible { get; set; }

        public bool Active { get; set; }

        public bool Twinkle { get; set; }

        public float Radius { get; set; }

        public int MaximumCount { get; set; }

        public int StartHour { get; set; }
        public int EndHour { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultAirRow
    {
        public bool Active { get; set; }

        public int Weather { get; set; }
        public C3Vector4Row WindVector { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultLensFlareRow
    {
        public bool AutoDepthTest { get; set; }

        public bool FlareIsNotOccluded { get; set; }

        public bool ProceduralVisible { get; set; }

        public int TexturedSize { get; set; }
        public int TexturedSeed { get; set; }

        public int TexturedSecondaryCount { get; set; }

        public bool TexturedAutoDepthTest { get; set; }

        public bool TexturedVisible { get; set; }

        public bool Textured { get; set; }

        public float GlowScaleX { get; set; }
        public float GlowScaleY { get; set; }

        public float GlowSecondaryScaleX { get; set; }

        public float GlowSecondaryScaleY { get; set; }

        public float RaysScaleX { get; set; }
        public float RaysScaleY { get; set; }
        public float RingScaleX { get; set; }
        public float RingScaleY { get; set; }

        public float RingMultiplierX { get; set; }

        public float RingMultiplierY { get; set; }

        public float SecondariesScaleX { get; set; }
        public float SecondariesScaleY { get; set; }

        public float Secondary0ScaleX { get; set; }
        public float Secondary0ScaleY { get; set; }
        public float Secondary0MultiplierX { get; set; }
        public float Secondary0MultiplierY { get; set; }

        public float Secondary1ScaleX { get; set; }
        public float Secondary1ScaleY { get; set; }
        public float Secondary1MultiplierX { get; set; }
        public float Secondary1MultiplierY { get; set; }

        public float Secondary2ScaleX { get; set; }
        public float Secondary2ScaleY { get; set; }
        public float Secondary2MultiplierX { get; set; }
        public float Secondary2MultiplierY { get; set; }

        public float Secondary3ScaleX { get; set; }
        public float Secondary3ScaleY { get; set; }
        public float Secondary3MultiplierX { get; set; }
        public float Secondary3MultiplierY { get; set; }

        public float Secondary4ScaleX { get; set; }
        public float Secondary4ScaleY { get; set; }
        public float Secondary4MultiplierX { get; set; }
        public float Secondary4MultiplierY { get; set; }

        public float Secondary5ScaleX { get; set; }
        public float Secondary5ScaleY { get; set; }
        public float Secondary5MultiplierX { get; set; }
        public float Secondary5MultiplierY { get; set; }
    }
}
