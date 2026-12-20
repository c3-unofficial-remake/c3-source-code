// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Entities;
using C3Replication;

namespace C3World
{
    // Paces a replay: delivers what the server sent up to the tick its
    // clock has reached. The clock is the client world's, which match speed
    // scales and pause stops, so the replica presents as in a live match.
    // While a seek rebuilds the replica the clock holds, and the rebuild
    // takes a larger share of each frame than live snapshots do. A seek
    // while paused runs the simulation until the replica shows the target,
    // then pauses it again.
    [DisableAutoCreation]
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(C3ClientContentStreamingSystem))]
    public partial class C3ReplayPlaybackSystem : SystemBase
    {
        private const double RebuildMilliseconds = 25d;

        private C3ReplayPlayback? playback;
        private C3ClientReplicationReceiveSystem? receive;
        private double? playingBudget;
        private bool playing;
        private double startElapsed;
        private ulong startTick;
        private ulong seekFrom;
        private int recordingFps;
        private double recordingFrames;
        private ulong recordingStart;
        private bool paused;
        private bool seeking;
        internal event Action? SeekFinished;

        // A fixed-rate take advances by its accepted playback steps. Rebase
        // each window at its own seek, independent of how long the seek took.
        internal void RecordAt(int fps)
        {
            recordingFps = fps;
            recordingStart = Tick;
            recordingFrames = 0;
            World.GetExistingSystemManaged<C3ClientReplicaClockSystem>().RecordedTick = fps == 0 ? null : Tick;
            if (fps == 0)
            {
                startElapsed = World.Time.ElapsedTime;
                startTick = Tick;
            }
        }

        // The playback's position: everything sent before this server tick
        // has been delivered.
        public ulong Tick { get; private set; }

        // A seek is reading or rebuilding the replica, or settling the
        // replicas from before it.
        public bool Rebuilding => Failure == null && (playingBudget.HasValue || playback?.Seeking == true);

        public string? Failure { get; private set; }
        public event Action<string>? Failed;

        protected override void OnCreate()
        {
            receive = World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (receive != null) receive.CanRequestResync = false;
        }

        internal void Play(C3ReplayPlayback replay, ulong tick)
        {
            playback = replay;
            Tick = startTick = tick;
            if (recordingFps > 0) RecordAt(recordingFps);
            playing = false;
        }

        // A seek to `tick` from `from`; if it fails, playback goes on from
        // `from` and SeekFailed says why.
        internal void Seek(C3ReplayPlayback replay, ulong from, ulong tick)
        {
            seekFrom = from;
            seeking = true;
            Play(replay, tick);
            RunSimulation(true);
        }

        // The viewer's pause, which stops the simulation (C3WorldSession):
        // a seek runs it meanwhile.
        internal bool Paused
        {
            get => paused;
            set
            {
                paused = value;
                if (Failure != null)
                {
                    RunSimulation(false);
                    return;
                }
                if (paused && Rebuilding) RunSimulation(true);
            }
        }

        private void RunSimulation(bool running) =>
            World.GetExistingSystemManaged<SimulationSystemGroup>().Enabled = running;

        public event Action<string>? SeekFailed;

        protected override void OnUpdate()
        {
            if (playback == null || receive == null)
            {
                return;
            }

            if (Failure != null) return;
            playback.PollStream();
            if (receive.ProtocolFailure is { } failure)
            {
                Fail(failure);
                return;
            }

            bool pending;
            try
            {
                pending = playback.CompleteSeek();
            }
            catch (System.IO.InvalidDataException exception) when
                (exception.InnerException is System.IO.IOException)
            {
                UnityEngine.Debug.LogWarning("C3 " + exception.Message);
                Play(playback, seekFrom);
                FinishSeek();
                if (paused) RunSimulation(false);
                SeekFailed?.Invoke(exception.Message);
                return;
            }
            catch (Exception exception) when (exception is System.IO.InvalidDataException or C3WireFormatException)
            {
                Fail(exception.Message);
                return;
            }

            if (pending)
            {
                playing = false;
                return;
            }

            if (!receive.IsReady || receive.Settling)
            {
                playingBudget ??= receive.SnapshotMilliseconds;
                receive.SnapshotMilliseconds = RebuildMilliseconds;
                playing = false;
                return;
            }

            if (playingBudget is { } budget)
            {
                receive.SnapshotMilliseconds = budget;
                playingBudget = null;
            }

            // The clock starts with the first frame the replica is ready; the
            // frame before applied the target.
            if (!playing)
            {
                playing = true;
                FinishSeek();
                startTick = Tick;
                startElapsed = World.Time.ElapsedTime;
                if (paused) RunSimulation(false);
            }

            if (playback.WaitingForStream)
            {
                startTick = Tick;
                startElapsed = World.Time.ElapsedTime;
                return;
            }

            if (recordingFps > 0)
            {
                if (!paused && World.Time.DeltaTime > 0)
                    recordingFrames += SystemAPI.GetSingleton<C3MatchTime>().Speed;
                double position = Math.Min(playback.EndTick + 1,
                    recordingStart + recordingFrames * playback.TicksPerSecond / recordingFps);
                Tick = (ulong)position;
                World.GetExistingSystemManaged<C3ClientReplicaClockSystem>().RecordedTick = position;
            }
            else
            {
                double elapsed = Math.Max(0d, World.Time.ElapsedTime - startElapsed);
                Tick = Math.Min(playback.EndTick + 1, startTick + (ulong)(elapsed * playback.TicksPerSecond));
            }
            try
            {
                playback.DeliverUntil(Tick);
            }
            catch (Exception exception) when (exception is System.IO.InvalidDataException or
                System.IO.IOException or C3WireFormatException)
            {
                Fail("The replay cannot continue: " + exception.Message);
            }
        }

        private void FinishSeek()
        {
            if (!seeking) return;
            seeking = false;
            SeekFinished?.Invoke();
        }

        private void Fail(string message)
        {
            Failure = message;
            playing = false;
            playback!.CheckpointCache?.Cancel();
            if (playingBudget is { } budget)
            {
                receive!.SnapshotMilliseconds = budget;
                playingBudget = null;
            }
            RunSimulation(false);
            Failed?.Invoke(message);
        }
    }
}
