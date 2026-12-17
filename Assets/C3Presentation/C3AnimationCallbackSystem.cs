// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using C3Replication;

namespace C3Presentation
{
    internal readonly struct C3AnimationCallback
    {
        public C3AnimationCallback(
            C3UnitActivityKind activity,
            float3 position,
            uint definitionId)
        {
            Activity = activity;
            Position = position;
            DefinitionId = definitionId;
        }

        public C3UnitActivityKind Activity { get; }
        // The worker's match catalog index (C3NationUnitIndex); 0 for none.
        public uint DefinitionId { get; }
        public float3 Position { get; }
    }

    internal readonly struct C3AnimationCallbackSchedule :
        IEquatable<C3AnimationCallbackSchedule>
    {
        private const double BoundaryTolerance = 0.000001d;

        public C3AnimationCallbackSchedule(
            C3UnitActivityKind activity,
            double startTime,
            double frameInterval,
            int frameCount)
        {
            Activity = activity;
            StartTime = startTime;
            FrameInterval = frameInterval;
            FrameCount = frameCount;
        }

        public C3UnitActivityKind Activity { get; }
        public double StartTime { get; }
        public double FrameInterval { get; }
        public int FrameCount { get; }

        public ulong CallbackCount(double now)
        {
            double callbackTime = StartTime +
                FrameInterval * Math.Max(0, FrameCount - 1);
            if (FrameCount <= 0 || FrameInterval <= 0d ||
                now + BoundaryTolerance < callbackTime)
            {
                return 0;
            }

            double cycle = FrameInterval * FrameCount;
            return 1 + (ulong)Math.Floor(
                (now - callbackTime + BoundaryTolerance) / cycle);
        }

        // When the callback count first exceeds count.
        public double NextCallbackTime(ulong count) =>
            StartTime + FrameInterval * Math.Max(0, FrameCount - 1) +
            FrameInterval * FrameCount * count - BoundaryTolerance;

        public bool Equals(C3AnimationCallbackSchedule other) =>
            Activity == other.Activity &&
            StartTime.Equals(other.StartTime) &&
            FrameInterval.Equals(other.FrameInterval) &&
            FrameCount == other.FrameCount;

        public override bool Equals(object obj) =>
            obj is C3AnimationCallbackSchedule other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            Activity,
            StartTime,
            FrameInterval,
            FrameCount);
    }

    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ReplicaEntitiesGraphicsSystem))]
    [UpdateAfter(typeof(Unity.Rendering.UpdatePresentationSystemGroup))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    internal partial class C3AnimationCallbackSystem : SystemBase
    {
        private readonly Dictionary<Entity, ActiveSchedule> schedules = new();
        // The schedules' entities, for the Burst pass that finds what changed.
        private NativeParallelHashSet<Entity> scheduled;
        private NativeList<Entity> candidates;
        private NativeList<C3ObjectAnimationRuntime> candidateRuntimes;
        private readonly List<Entity> staleEntities = new();
        private EntityQuery changedAnimations;
        private EntityQuery animations;
        private uint eventRestarts;
        private double lastNow;

        public event Action<C3AnimationCallback>? Reached;

        protected override void OnCreate()
        {
            changedAnimations = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ObjectAnimationRuntime>()
                .Build(this);
            changedAnimations.SetChangedVersionFilter(
                ComponentType.ReadOnly<C3ObjectAnimationRuntime>());
            animations = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ObjectAnimationRuntime>()
                .Build(this);
            scheduled = new NativeParallelHashSet<Entity>(0, Allocator.Persistent);
            candidates = new NativeList<Entity>(Allocator.Persistent);
            candidateRuntimes = new NativeList<C3ObjectAnimationRuntime>(Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            scheduled.Dispose();
            candidates.Dispose();
            candidateRuntimes.Dispose();
        }

        protected override void OnUpdate()
        {
            // The clock the shader animates on, set this frame by
            // C3ReplicaEntitiesGraphicsSystem.
            double now = C3Objects.C3AnimationClock.Seconds(World);
            // A replay seek restarts the event track: every schedule is made
            // anew, for the replicas the seek kept as well.
            bool restarted = SystemAPI.TryGetSingleton(out C3ClientEventTrackState track) &&
                track.Restarts != eventRestarts;
            if (restarted)
            {
                eventRestarts = track.Restarts;
                schedules.Clear();
                scheduled.Clear();
            }

            RefreshSchedules(now, restarted ? animations : changedAnimations);
            // The clock jumped (a seek, or the replica clock settling after
            // one): callbacks count on from the new time, none fire for the
            // stretch skipped.
            if (math.abs(now - lastNow) > 2d)
            {
                foreach (ActiveSchedule active in schedules.Values)
                    active.LastCallbackCount = active.Schedule.CallbackCount(now);
            }

            lastNow = now;
            DispatchCallbacks(now);
        }

        private void RefreshSchedules(double now, EntityQuery query)
        {
            // In a fight thousands of animations change a frame and few are
            // work: Burst keeps those with an activity or a schedule.
            candidates.Clear();
            candidateRuntimes.Clear();
            new CollectCandidatesJob
            {
                Entities = GetEntityTypeHandle(),
                Runtimes = GetComponentTypeHandle<C3ObjectAnimationRuntime>(true),
                Scheduled = scheduled,
                Candidates = candidates,
                CandidateRuntimes = candidateRuntimes
            }.Run(query);
            for (int index = 0; index < candidates.Length; index++)
            {
                Entity entity = candidates[index];
                C3ObjectAnimationRuntime animation = candidateRuntimes[index];
                C3UnitActivityKind activity = Activity(
                    (C3RenderedAnimationKind)animation.RenderedKind);
                int frameCount = (int)animation.Current.w;
                if (activity == C3UnitActivityKind.Idle || frameCount <= 0 ||
                    animation.IntervalSeconds <= 0f)
                {
                    schedules.Remove(entity);
                    scheduled.Remove(entity);
                    continue;
                }

                // The clip's playback rate stretches its frames, as the shader
                // plays them.
                float rate = math.abs(animation.Current.z);
                C3AnimationCallbackSchedule schedule = new(
                    activity,
                    animation.Current.x,
                    rate > 0f ? animation.IntervalSeconds / rate : animation.IntervalSeconds,
                    frameCount);
                if (schedules.TryGetValue(entity, out ActiveSchedule current) &&
                    current.Schedule.Equals(schedule))
                {
                    continue;
                }

                schedules[entity] = new ActiveSchedule(
                    schedule,
                    schedule.CallbackCount(now));
                scheduled.Add(entity);
            }
        }

        private void DispatchCallbacks(double now)
        {
            staleEntities.Clear();
            foreach (KeyValuePair<Entity, ActiveSchedule> entry in schedules)
            {
                Entity entity = entry.Key;
                ActiveSchedule active = entry.Value;
                // Most schedules are mid-cycle: they wait without a lookup,
                // and one whose entity is gone goes at its next callback.
                if (now < active.NextTime)
                {
                    continue;
                }

                if (!EntityManager.Exists(entity) ||
                    !EntityManager.HasComponent<C3ObjectAnimationRuntime>(entity) ||
                    !EntityManager.HasComponent<LocalTransform>(entity))
                {
                    staleEntities.Add(entity);
                    continue;
                }

                ulong callbackCount = active.Schedule.CallbackCount(now);
                if (callbackCount <= active.LastCallbackCount)
                {
                    continue;
                }

                active.LastCallbackCount = callbackCount;
                float3 position = EntityManager.GetComponentData<LocalTransform>(
                    entity).Position;
                Reached?.Invoke(new C3AnimationCallback(
                    active.Schedule.Activity,
                    position,
                    EntityManager.HasComponent<C3NationUnitIndex>(entity)
                        ? EntityManager.GetComponentData<C3NationUnitIndex>(entity).Value
                        : 0u));
            }

            foreach (Entity entity in staleEntities)
            {
                schedules.Remove(entity);
                scheduled.Remove(entity);
            }
        }

        [BurstCompile]
        private struct CollectCandidatesJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3ObjectAnimationRuntime> Runtimes;
            [ReadOnly] public NativeParallelHashSet<Entity> Scheduled;
            public NativeList<Entity> Candidates;
            public NativeList<C3ObjectAnimationRuntime> CandidateRuntimes;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3ObjectAnimationRuntime> runtimes = chunk.GetNativeArray(ref Runtimes);
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (Activity((C3RenderedAnimationKind)runtimes[index].RenderedKind) == C3UnitActivityKind.Idle &&
                        !Scheduled.Contains(entities[index])) continue;
                    Candidates.Add(entities[index]);
                    CandidateRuntimes.Add(runtimes[index]);
                }
            }
        }

        private static C3UnitActivityKind Activity(
            C3RenderedAnimationKind rendered) => rendered switch
        {
            C3RenderedAnimationKind.Building => C3UnitActivityKind.Building,
            C3RenderedAnimationKind.GatheringWood =>
                C3UnitActivityKind.GatheringWood,
            C3RenderedAnimationKind.GatheringStone =>
                C3UnitActivityKind.GatheringStone,
            C3RenderedAnimationKind.GatheringFood =>
                C3UnitActivityKind.GatheringFood,
            _ => C3UnitActivityKind.Idle
        };

        private sealed class ActiveSchedule
        {
            public ActiveSchedule(
                C3AnimationCallbackSchedule schedule,
                ulong lastCallbackCount)
            {
                Schedule = schedule;
                LastCallbackCount = lastCallbackCount;
            }

            public C3AnimationCallbackSchedule Schedule { get; }

            public ulong LastCallbackCount
            {
                get => lastCallbackCount;
                set
                {
                    lastCallbackCount = value;
                    NextTime = Schedule.NextCallbackTime(value);
                }
            }

            public double NextTime { get; private set; }

            private ulong lastCallbackCount;
        }
    }
}
