// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3Presentation;
using C3World;
using UnityEngine;

namespace C3Scripting
{
    // Where a replay or a watched match stands: the shown match time and
    // the length so far, in seconds; the playback speed; whether it is
    // paused or a seek is still being drawn; whose eyes it shows (0 for
    // everyone) and whether their fog shows; and whether it is a live
    // match being watched rather than a file.
    [C3LuaRecord]
    internal sealed class C3ScriptReplay
    {
        public double Seconds;
        public double Length;
        public double Speed;
        public bool Paused;
        public bool Seeking;
        public int Watched;
        public bool Fog;
        public bool Live;
    }

    // The sky replay.sky shows: the hour (0 to 24), the clouds and the
    // precipitation (0 up to the weather's most, as the editor's Environment
    // window sets them) and the wind, x and z; what it leaves out stays as
    // the replay has it.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptSky
    {
        public float? Hour;
        public int? Clouds;
        public int? Precipitation;
        public Unity.Mathematics.float2? Wind;
    }

    internal sealed partial class C3ClientScripts
    {
        // The sky replay.sky holds and the presentation it holds it on,
        // which a seek's rebuild replaces.
        private C3WorldSky? heldSky;
        private C3EnvironmentEntitiesGraphicsSystem? skyHeldOn;
        private C3SpectatorControlsPresenter Spectator => view.Spectator() is { } controls && controls.Client == client
            ? controls
            : throw new C3LuaException("This match is no replay and nobody watches it.");

        private ReplayMatch Playback => Spectator.Match as ReplayMatch
            ?? throw new C3LuaException("A match watched live has no playback to control.");

        [C3ScriptFunction("replay.state")]
        private C3ScriptReplay ReplayState()
        {
            C3SpectatorControlsPresenter controls = Spectator;
            ReplayMatch? replay = controls.Match as ReplayMatch;
            return new C3ScriptReplay
            {
                Seconds = replay != null ? replay.Tick / (double)replay.TicksPerSecond : Seconds(),
                Length = replay != null ? replay.EndTick / (double)replay.TicksPerSecond : Seconds(),
                Speed = replay?.Speed ?? Client.Control.Speed, Paused = controls.Paused, Seeking = controls.Seeking,
                Watched = (int)controls.Watched.Value, Fog = !controls.FogHidden, Live = replay is not { IsLiveSpectator: false }
            };
        }

        // Seeks to the match time in seconds and waits until it is drawn;
        // playback goes on paused or playing as it was.
        [C3ScriptFunction("replay.seek")]
        private async Task Seek(double seconds, CancellationToken cancellationToken)
        {
            Staged("replay.seek");
            ReplayMatch replay = Playback;
            C3SpectatorControlsPresenter controls = Spectator;
            controls.QueueSeek((ulong)System.Math.Max(0, System.Math.Round(seconds * replay.TicksPerSecond)));
            do await Awaitable.NextFrameAsync(cancellationToken);
            while (host is { IsDisposed: false } && (controls.SeekPending || controls.Seeking || replay.Rebuilding));
        }

        // The playback speed: 1 is the match's own.
        [C3ScriptFunction("replay.speed")]
        private void Speed(double speed)
        {
            Staged("replay.speed");
            if (!(speed > 0)) throw new C3LuaException("replay.speed takes a speed above 0.");
            Playback.SetSpeed((float)speed);
        }

        [C3ScriptFunction("replay.pause")]
        private void Pause(bool paused)
        {
            Staged("replay.pause");
            _ = Playback;
            Spectator.SetPaused(paused);
        }

        // Shows a country's eyes by its slot, or everyone's for 0.
        [C3ScriptFunction("replay.watch")]
        private void Watch(int slot)
        {
            Staged("replay.watch");
            if (slot < 0 || !Spectator.Watch(slot == 0 ? default : new PlayerSlotId((uint)slot)))
                throw new C3LuaException($"replay.watch: no country plays in slot {slot}.");
        }

        // Shows or hides the watched country's fog, as its key does.
        [C3ScriptFunction("replay.fog")]
        private void Fog(bool shown)
        {
            Staged("replay.fog");
            Spectator.HideFog(!shown);
        }

        // Shows a sky over the replay at once, and holds it until nil gives
        // the replay's own back: only what this game draws changes (the
        // light, the clouds, rain and snow, the wind in the trees), never the
        // replay. A script's end gives the replay's own back too.
        [C3ScriptFunction("replay.sky")]
        private void Sky(C3ScriptSky? sky)
        {
            Staged("replay.sky");
            ReplayMatch replay = Playback;
            C3EnvironmentEntitiesGraphicsSystem environment = Client.World.GetExistingSystemManaged<C3EnvironmentEntitiesGraphicsSystem>()
                ?? throw new C3LuaException("replay.sky: this replay draws no sky.");
            if (sky == null)
            {
                ReleaseSky();
                return;
            }
            C3WorldSky shown = Held(environment.Sent ?? environment.ShownSky, sky, replay.Tick / (double)replay.TicksPerSecond);
            if (!shown.IsValid)
                throw new C3LuaException($"replay.sky takes an hour from 0 to 24, clouds up to {C3WorldEdit.MaximumWeather}, " +
                    $"precipitation up to {C3WorldEdit.MaximumPrecipitation} and a wind up to {C3WorldEdit.MaximumWind} each way.");
            heldSky = shown;
            skyHeldOn = environment;
            environment.Hold(shown, (ulong)replay.Tick);
        }

        // The replay's sky with what the script gives over it: a fixed hour,
        // and clouds and precipitation shown at once rather than drawn or
        // eased, what it leaves of them as the replay draws them at seconds.
        internal static C3WorldSky Held(C3WorldSky own, C3ScriptSky sky, double seconds)
        {
            C3WorldSky shown = own;
            if (sky.Hour is { } hour)
            {
                shown.Hour = shown.AnchorHour = hour >= 24f ? 0f : hour;
                shown.HourTick = 0;
                shown.Cycle = false;
            }
            if (sky.Clouds.HasValue || sky.Precipitation.HasValue)
            {
                if (shown.Drawn != null)
                {
                    C3WeatherState now = C3Weather.Target(own, seconds);
                    shown.Weather = (int)Unity.Mathematics.math.round(now.Clouds);
                    shown.Precipitation = (int)Unity.Mathematics.math.round(now.Precipitation);
                    shown.Drawn = null;
                }
                shown.ChangeTick = null;
            }
            if (sky.Clouds is { } clouds) shown.Weather = clouds;
            if (sky.Precipitation is { } precipitation) shown.Precipitation = precipitation;
            if (sky.Wind is { } wind) shown.Wind = wind;
            return shown;
        }

        private void ReleaseSky()
        {
            if (skyHeldOn is { World: { IsCreated: true } }) skyHeldOn.Hold(null, 0);
            heldSky = null;
            skyHeldOn = null;
        }

        // A seek that rebuilt the replay's presentation shows the held sky again.
        private void KeepSky()
        {
            if (heldSky is not { } sky || client is not { State: not WorldSessionState.Disposed } session) return;
            if (session.World.GetExistingSystemManaged<C3EnvironmentEntitiesGraphicsSystem>() is not { } environment ||
                environment == skyHeldOn) return;
            skyHeldOn = environment;
            environment.Hold(sky, 0);
        }
    }
}
