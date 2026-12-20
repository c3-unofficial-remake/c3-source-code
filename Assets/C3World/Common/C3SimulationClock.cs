// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    public struct C3SimulationClock : IComponentData
    {
        public ulong Tick;
        public ushort TicksPerSecond;
        public ushort ReplicationTicksPerSecond;
    }

    // The match clock of one world: pause and speed. World time is match
    // time: it stands still while paused and runs Speed times faster than
    // real time, so the server's fixed-rate manager runs Speed times as many
    // ticks per real second while each tick still simulates 1/TicksPerSecond
    // seconds, and the client's replica clock, animation and effects follow
    // the same way. The
    // session owns it (C3WorldSession.SetPaused/SetSpeed).
    public struct C3MatchTime : IComponentData
    {
        public byte IsPaused;
        // Authoring grants sight independently of pause, cheats and the tools window.
        public byte IsEditing;
        public float Speed;

        public static C3MatchTime RealTime => new() { Speed = C3MatchSpeeds.RealTime };
    }

    // The match time elapsed: the world's, which a world snapshot saves,
    // where pause and speed (C3MatchTime) are the session's.
    public struct C3MatchElapsedTime : IComponentData
    {
        public double ElapsedTime;
    }

    [WorldSystemFilter(
        WorldSystemFilterFlags.ServerSimulation |
        WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderLast = true)]
    public partial class C3MatchTimeSystem : SystemBase
    {
        protected override void OnCreate()
        {
            RequireForUpdate<C3MatchTime>();
            RequireForUpdate<C3MatchElapsedTime>();
        }

        // Set for a match played in steps (C3ServerConsole): match time
        // advances one tick a frame while ticks are owed, never by the frame's
        // real time.
        public C3FixedRateManager? Stepper { get; set; }

        // UpdateWorldTimeSystem's first frame takes its delta back before
        // adding it: the world's time stands still while its delta reads the
        // frame's, and scaling that delta would move a fresh or restored
        // world's match time off where it starts.
        private bool starting;

        protected override void OnStartRunning() => starting = true;

        protected override void OnUpdate()
        {
            C3MatchTime time = SystemAPI.GetSingleton<C3MatchTime>();
            RefRW<C3MatchElapsedTime> elapsedTime = SystemAPI.GetSingletonRW<C3MatchElapsedTime>();
            bool first = starting;
            starting = false;
            if (time.IsPaused != 0)
            {
                World.SetTime(new TimeData(elapsedTime.ValueRO.ElapsedTime, 0f));
                return;
            }

            // UpdateWorldTimeSystem advanced world time by the real frame
            // delta (capped by MaximumDeltaTime); scale that step, within the
            // same cap.
            float realDelta = first ? 0f : World.Time.DeltaTime;
            float delta = math.min(realDelta * time.Speed, World.MaximumDeltaTime);
            double elapsed = first ? elapsedTime.ValueRO.ElapsedTime : World.Time.ElapsedTime - realDelta + delta;
            if (Stepper is { } stepper)
            {
                // From the kept time: adding and taking back the frame's
                // delta rounds differently every run.
                delta = stepper.Owed == 0 ? 0f : stepper.Timestep;
                elapsed = elapsedTime.ValueRO.ElapsedTime + delta;
            }

            World.SetTime(new TimeData(elapsed, delta));
            elapsedTime.ValueRW.ElapsedTime = elapsed;
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    public partial struct C3SimulationClockSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<C3SimulationClock>();
        }

        public void OnUpdate(ref SystemState state)
        {
            SystemAPI.GetSingletonRW<C3SimulationClock>().ValueRW.Tick++;
        }
    }
}
