// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Replication;
using C3World;
using Unity.Entities;
using UnityEngine;

namespace C3Runtime
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderFirst = true)]
    internal partial class C3ClientPerformanceSystem : SystemBase
    {
        private C3Match match = null!;
        private C3SystemTimings? systems;
        private C3PerformanceLog? log;
        private EntityQuery clock, matchTime;
        private double previous;
        private bool eligibleBefore;
        private readonly FrameTiming[] timing = new FrameTiming[1];
        private readonly C3TickHistogram gpu = new();
        private readonly C3TickHistogram gpuRun = new();
        private ulong gpuStamp;

        internal void Start(C3Match match)
        {
            this.match = match;
            clock = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            matchTime = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3MatchTime>());
            systems = new C3SystemTimings(World.GetExistingSystemManaged<SimulationSystemGroup>(),
                World.GetExistingSystemManaged<PresentationSystemGroup>());
            log = new C3PerformanceLog("client");
            previous = TimeNow;
            systems.BeginTick();
        }

        private static double TimeNow => UnityEngine.Time.realtimeSinceStartupAsDouble;

        protected override void OnUpdate()
        {
            if (log == null || systems == null) return;
            double now = TimeNow;
            double milliseconds = (now - previous) * 1000;
            previous = now;
            C3MatchTime time = matchTime.GetSingleton<C3MatchTime>();
            bool eligible = match.State == C3MatchState.Active && (Application.isBatchMode || Application.isFocused)
                && (time.IsPaused == 0 || time.IsEditing != 0)
                && World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().IsReady
                && match is not ReplayMatch { Rebuilding: true };
            int entities = EntityManager.UniversalQuery.CalculateEntityCount();
            C3ReplicaClock readout = clock.GetSingleton<C3ReplicaClock>();
            ulong tick = readout.LatestServerTick;
            systems.Tick = tick;
            bool hitch = log.Record(milliseconds, now, eligible && eligibleBefore, entities);
            systems.EndTick(log.SampleAccepted);
            if (hitch)
            {
                double botMs = match is OfflineMatch offline
                    ? (offline.Server.World.GetExistingSystemManaged<C3Bot.C3BotSystem>()?.LastFrameSeconds ?? 0) * 1000 : 0;
                log.Hitch(milliseconds, now, tick, entities, systems.LastTop(),
                    FormattableString.Invariant(
                        $"bot_frame={botMs:F2}ms view_lag={readout.LatestServerTick - readout.PresentedTick:F1}ticks typing={(match.Presentation?.Ui?.IsTyping == true ? 1 : 0)} sections=[{systems.LastSections()}]"));
            }
            if (eligible && FrameTimingManager.IsFeatureEnabled())
            {
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, timing) > 0 && timing[0].frameStartTimestamp != gpuStamp)
                {
                    gpuStamp = timing[0].frameStartTimestamp;
                    if (C3PerformanceLog.IsGpuFrameTime(timing[0].gpuFrameTime))
                    {
                        gpu.Add(timing[0].gpuFrameTime);
                        gpuRun.Add(timing[0].gpuFrameTime);
                    }
                }
            }
            if (log.ReportDue)
            {
                var transport = World.GetExistingSystemManaged<C3NetworkTransportSystem>();
                C3ReplicaRecovery recovery = World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().Recovery;
                log.Periodic(now, tick, entities, systems.Top(false, 5),
                    $"{C3PerformanceLog.Gpu(gpu)} ping={transport.ServerPingMilliseconds}ms server_tps={C3PerformanceEnvironment.Field(transport.TickStatistics?.Replace('\n', ' ') ?? "n/a")} replica_errors={recovery.Errors} resyncs={recovery.Requests} full_resyncs={recovery.FullResyncs} sections=[{systems.Sections(false)}]");
                systems.ResetWindow();
                systems.ResetSections();
                gpu.Clear();
            }
            eligibleBefore = eligible;
            systems.BeginTick();
        }

        internal void Finish()
        {
            if (log == null) return;
            systems!.EndTick(false);
            log.Summarize(systems.Top(true, 10), $"{C3PerformanceLog.Gpu(gpuRun)} sections=[{systems.Sections(true)}]");
            systems.Dispose();
            systems = null;
            log.Dispose();
            log = null;
        }

        protected override void OnDestroy() => Finish();
    }
}
