// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Rendering;
using Unity.Mathematics;

namespace C3World
{
    // Map-level state owned by C3MapEditor and shared by reference across every
    // server swap via C3ServerOptions.Map.
    internal sealed class C3MapState
    {
        public string? Description;
        public string? Author;
        public C3WorldSky Sky { get; private set; }
        public C3MapViews? Views;
        internal readonly Dictionary<PlayerSlotId, float2> Starts = new();
        public readonly Dictionary<PlayerSlotId, C3StartingSetMode> StartingSets = new();
        private bool seeded, skySeeded, rulesApplied;
        // The map editor's: the sky it saves into the map stays as authored,
        // and the environment rules leave it alone.
        internal bool Authoring;

        // A staged match can repeat the wind and storm over the same map.
        internal uint? WeatherSeed;

        internal int Revision { get; private set; }
        internal bool TerrainModified { get; private set; }
        internal event Action<bool>? Edited;
        internal event Action? TerrainChanged;

        internal void Edit(bool state = true)
        {
            Revision++;
            Edited?.Invoke(state);
        }

        internal void MarkTerrainEdited() => TerrainModified = true;

        internal void TerrainEdited()
        {
            TerrainModified = true;
            TerrainChanged?.Invoke();
        }

        internal void ApplySky(in C3WorldEdit change, ulong tick, int ticksPerSecond, double initialHour) =>
            Sky = Sky.With(change, tick, ticksPerSecond, initialHour);

        // Keeps HourTick at or before a restored server's tick so rewinding
        // (Stop or opening an earlier history entry) resets the clock anchor
        // to the map's own hour and never runs the sky backwards.
        // A failed server swap puts back the sky it rebased.
        internal void RestoreSky(in C3WorldSky sky) => Sky = sky;

        internal void RebaseSky(ulong tick)
        {
            if (Sky.HourTick > tick)
                Sky = C3WorldSky.From(Sky.Wind, Sky.Weather, Sky.Precipitation, Sky.Cycle, Sky.ClockSpeed, Sky.Hour, tick, Sky.Hour)
                    .WithWeatherOf(Sky);
        }

        // Merges the opened map's territory starts on first server start so
        // pre-populated generated spawns keep priority while extra starts join.
        internal void Seed(IEnumerable<C3TerritoryStart> starts)
        {
            if (seeded) return;
            seeded = true;
            foreach (C3TerritoryStart start in starts)
            {
                Starts.TryAdd(start.Owner, start.Position);
                StartingSets.TryAdd(start.Owner, start.StartingSet);
            }
        }

        internal void SeedSky(IWorldSource source, WorldBootstrap bootstrap)
        {
            if (skySeeded) return;
            C3MapEnvironment? environment;
            try { environment = C3MatchWorld.Capture(source, bootstrap).Scene.Environment; }
            catch (ArgumentException) { environment = null; }
            SeedSky(environment, bootstrap.Blueprint.Environment);
        }

        internal void SeedSky(C3MapEnvironment? environment, WorldEnvironmentBlueprint blueprint)
        {
            if (skySeeded) return;
            skySeeded = true;
            Sky = C3WorldSky.From(
                OwnWind(environment),
                environment?.Air.Weather ?? 0,
                environment?.Air.Precipitation ?? 0,
                environment?.DateTime.Enabled ?? blueprint.ClockEnabled,
                environment?.DateTime.SpeedFactor ?? blueprint.ClockRate,
                blueprint.Hour,
                anchorHour: blueprint.Hour);
        }

        // The environment rules over the seeded sky, once a match: the weather's seed, a wind for a map without
        // its own, and the hour, day cycle and weather the rules set.
        // initialHour: the map's start hour, which a cycle without an hour of
        // the map's own runs from.
        internal void ApplyRules(C3MatchRules rules, uint seed, double initialHour)
        {
            if (rulesApplied || Authoring) return;
            rulesApplied = true;
            C3WorldSky sky = Sky;
            sky.Seed = seed;
            if (math.lengthsq(sky.Wind) <= 0f) sky.Wind = C3Weather.StartWind(seed);
            if (C3Weather.Hour(rules.TimeOfDay) is { } hour) (sky.Hour, sky.AnchorHour, sky.HourTick) = (hour, hour, 0);
            if (C3Weather.ClockSpeed(rules.DayCycle) is { } speed)
            {
                sky.Cycle = speed > 0f;
                if (sky.Cycle) sky.ClockSpeed = speed;
                if (sky.Cycle && sky.Hour == null)
                    (sky.Hour, sky.AnchorHour, sky.HourTick) = ((float)initialHour, (float)initialHour, 0);
            }
            switch (rules.Weather)
            {
                case C3WeatherRule.Off:
                    (sky.Weather, sky.Precipitation, sky.Drawn) = (0, 0, null);
                    break;
                case C3WeatherRule.On:
                    sky.Drawn = rules.WeatherStrength;
                    break;
            }
            Sky = C3WorldSky.From(sky.Wind, sky.Weather, sky.Precipitation, sky.Cycle, sky.ClockSpeed, sky.Hour,
                sky.HourTick, sky.AnchorHour).WithWeatherOf(sky);
        }

        internal C3MapEnvironment Fold(C3MapEnvironment environment)
        {
            C3MapDateTime date = environment.DateTime;
            C3MapAir air = environment.Air;
            bool windy = !Sky.Wind.Equals(OwnWind(environment));
            return new C3MapEnvironment(environment.Core,
                new C3MapDateTime(date.Year, date.Month, date.Day, date.Hour, date.Minute, date.Second,
                    Sky.ClockSpeed, date.NormalSpeedFactor, Sky.Cycle),
                environment.Skydome,
                new C3MapAir(air.Active || windy, Sky.Weather, windy
                    ? new UnityEngine.Vector4(Sky.Wind.x, air.Wind.y, Sky.Wind.y, air.Wind.w) : air.Wind,
                    Sky.Precipitation),
                environment.Clouds, environment.LensFlare, environment.MoonLensFlare, environment.Lights,
                environment.MainLight, environment.LensFlareConfiguration, environment.SpawnProceduralCloudsAtStartup);
        }

        private static float2 OwnWind(C3MapEnvironment? environment) =>
            environment is { Air: { Active: true } air } ? new float2(air.Wind.x, air.Wind.z) : float2.zero;

        internal void Restore(IReadOnlyDictionary<PlayerSlotId, float2> starts,
            IReadOnlyDictionary<PlayerSlotId, C3StartingSetMode> startingSets)
        {
            seeded = true;
            var copiedStarts = new List<KeyValuePair<PlayerSlotId, float2>>(starts);
            var copiedSets = new List<KeyValuePair<PlayerSlotId, C3StartingSetMode>>(startingSets);
            Starts.Clear();
            foreach ((PlayerSlotId side, float2 at) in copiedStarts) Starts[side] = at;
            StartingSets.Clear();
            foreach ((PlayerSlotId side, C3StartingSetMode mode) in copiedSets) StartingSets[side] = mode;
        }
    }
}
