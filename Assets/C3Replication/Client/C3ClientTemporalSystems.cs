// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Navigation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    // A site's last construction record as curves: its progress, hit points
    // and production progress from SampleTick, changing by their rates per
    // tick. Enabled while any changes.
    public struct C3ConstructionCurve : IComponentData, IEnableableComponent
    {
        public ulong SampleTick;
        public float Progress;
        public float ProgressRate;
        public float HitPoints;
        public float HitPointRate;
        public float ProductionRatio;
        public float ProductionRate;
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3ClientReplicationReceiveSystem))]
    public partial class C3ClientReplicaClockSystem : SystemBase
    {
        private const double ReceiptLagRelaxTicksPerSecond = 0.1;
        private const double ReceiptLagCatchUpTicksPerSecond = 2;
        private const double ReceiptLagSnapTicks = 2;
        // The pace closes the view's distance to where it should be within
        // about this long: slower reacts to a slowing server too late to keep
        // the buffer, faster sways with network jitter.
        private const double PlaybackSettleSeconds = 0.35;
        private const double MaximumPlaybackRate = 1.5;
        private const double PlaybackRateChangePerSecond = 2;
        private const double SnapTicks = 64;

        protected override void OnCreate()
        {
            RequireForUpdate<C3ReplicaClock>();
        }

        public ulong DrainToTick { get; set; }

        // A recorded feed has an exact playhead. While filming, there is no
        // network jitter to smooth or packet arrival rate to estimate.
        internal double? RecordedTick { get; set; }

        internal static void FollowRecording(ref C3ReplicaClock clock, double tick, double elapsed)
        {
            clock.EstimatedServerTick = tick;
            clock.ViewTick = math.max(0d, tick - math.max(1, (int)clock.PresentationDelayTicks));
            clock.ViewElapsedSeconds = elapsed;
            clock.PlaybackRate = clock.SettledPlaybackRate = 1;
        }

        protected override void OnUpdate()
        {
            RefRW<C3ReplicaClock> clock =
                SystemAPI.GetSingletonRW<C3ReplicaClock>();
            if (clock.ValueRO.IsSynchronized == 0)
            {
                return;
            }

            if (RecordedTick is double recorded)
            {
                FollowRecording(ref clock.ValueRW, recorded, SystemAPI.Time.ElapsedTime);
                return;
            }

            double elapsedSinceReceipt = math.max(
                0d,
                SystemAPI.Time.ElapsedTime -
                    clock.ValueRO.ReceiptElapsedSeconds);
            double estimatedServerTick = math.max(
                clock.ValueRO.EstimatedServerTick,
                clock.ValueRO.ServerTickAtReceipt +
                    elapsedSinceReceipt * clock.ValueRO.TicksPerSecond);
            clock.ValueRW.EstimatedServerTick = estimatedServerTick;
            Advance(ref clock.ValueRW, SystemAPI.Time.ElapsedTime, DrainToTick);
            if (DrainToTick > 0 && clock.ValueRO.ViewTick + 0.05 >= DrainToTick)
            {
                DrainToTick = 0;
            }
        }

        // A server frame for tick arrived.
        internal static void Receive(ref C3ReplicaClock clock, ulong tick, double transitTicks, double elapsedTime)
        {
            clock.LatestServerTick = tick;
            clock.ServerTickAtReceipt = tick + transitTicks;
            double lag = elapsedTime * clock.TicksPerSecond - tick;
            // Each frame arrives up to a rendered frame late; the view runs on
            // the earliest so it advances evenly. An earlier frame pulls it
            // forward gradually; lateness beyond the misalignment is the
            // server's and is followed at once.
            double sinceReceipt = elapsedTime - clock.ReceiptElapsedSeconds;
            double earliest = clock.ReceiptLagTicks;
            clock.ReceiptLagTicks = clock.IsSynchronized == 0 || math.abs(lag - earliest) > ReceiptLagSnapTicks
                ? lag
                : lag < earliest
                    ? math.max(lag, earliest - sinceReceipt * ReceiptLagCatchUpTicksPerSecond)
                    : math.min(lag, earliest + sinceReceipt * ReceiptLagRelaxTicksPerSecond);
            clock.ReceiptElapsedSeconds = elapsedTime;
            if (clock.IsSynchronized == 0)
            {
                clock.EstimatedServerTick = clock.ServerTickAtReceipt;
                clock.ViewTick = math.max(
                    0d,
                    clock.EstimatedServerTick -
                        clock.PresentationDelayTicks);
                // Read before the sampling system's first update: never tick 0.
                clock.PresentedTick = clock.ViewTick;
                clock.PlaybackRate = 1;
                clock.SettledPlaybackRate = 1;
                clock.ViewElapsedSeconds = elapsedTime;
                clock.IsSynchronized = 1;
            }
        }

        // The view trails what arrived, not the server's estimated now: the
        // whole presentation delay is a jitter buffer whatever the latency,
        // so a late frame is absorbed rather than waited for. Its pace
        // follows how fast ticks arrive, so a server behind its rate plays in
        // smooth slow motion with the buffer kept rather than in stops and
        // catch-ups. It never goes backwards.
        internal static void Advance(ref C3ReplicaClock clock, double elapsedTime, ulong drainToTick = 0)
        {
            double seconds = elapsedTime - clock.ViewElapsedSeconds;
            // A clock set without a receipt (or world time set back) starts
            // its pace afresh from the view it has.
            if (clock.PlaybackRate == 0 && clock.ViewElapsedSeconds == 0 || seconds < 0)
            {
                clock.PlaybackRate = 1;
                clock.SettledPlaybackRate = 1;
                clock.ViewElapsedSeconds = elapsedTime;
                return;
            }
            if (seconds == 0 || clock.TicksPerSecond == 0)
            {
                return;
            }
            clock.ViewElapsedSeconds = elapsedTime;

            // Where the view should be: the presentation delay behind the
            // frames' average lateness, and no further than a frame period
            // past the newest frame, so a server that falls behind slows the
            // view before its buffer drains.
            double sinceReceipt = math.max(0d, elapsedTime - clock.ReceiptElapsedSeconds);
            double sinceReceiptTicks = sinceReceipt * clock.TicksPerSecond;
            double latestLag = clock.ReceiptElapsedSeconds * clock.TicksPerSecond - clock.LatestServerTick;
            double target = clock.LatestServerTick - (double)clock.PresentationDelayTicks + math.min(
                sinceReceiptTicks + math.min(0d, latestLag - clock.ReceiptLagTicks),
                clock.FramePeriodTicks);
            bool draining = drainToTick > 0 && clock.ViewTick < drainToTick;
            if (draining)
            {
                double drainTarget = math.min((double)clock.LatestServerTick, (double)drainToTick);
                if (drainTarget > target) target = drainTarget;
            }
            double error = math.max(0d, target) - clock.ViewTick;
            if (error > SnapTicks)
            {
                clock.ViewTick = target;
                clock.PlaybackRate = 1;
                clock.SettledPlaybackRate = 1;
                return;
            }

            // A proportional-integral pace: the settled rate integrates the
            // error into the rate ticks arrive at, the error on top closes
            // the distance; changes are bounded so the pace never jerks.
            double settleTicks = PlaybackSettleSeconds * clock.TicksPerSecond;
            clock.SettledPlaybackRate = math.clamp(
                clock.SettledPlaybackRate + error / settleTicks * seconds / PlaybackSettleSeconds,
                0d, MaximumPlaybackRate);
            double wanted = math.clamp(clock.SettledPlaybackRate + error / settleTicks, 0d, MaximumPlaybackRate);
            if (draining && error > 0d) wanted = math.max(wanted, 1d);
            double change = PlaybackRateChangePerSecond * seconds;
            clock.PlaybackRate = math.clamp(wanted, clock.PlaybackRate - change, clock.PlaybackRate + change);
            // A long frame carries the view no further than the server has
            // told: the presentation holds there, and a view past it brakes
            // while the presentation crawls back to it.
            double told = clock.LatestServerTick + math.max(0d, clock.FramePeriodTicks - 1d);
            clock.ViewTick = math.max(clock.ViewTick,
                math.min(clock.ViewTick + clock.PlaybackRate * seconds * clock.TicksPerSecond, told));
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3ClientReplicaClockSystem))]
    public partial class C3ClientReplicationPlaybackSystem : SystemBase
    {
        private C3ClientReplicationReceiveSystem? receiver;

        protected override void OnCreate()
        {
            receiver = World.GetExistingSystemManaged<
                C3ClientReplicationReceiveSystem>();
            RequireForUpdate<C3ReplicaClock>();
        }

        protected override void OnUpdate()
        {
            C3ReplicaClock clock = SystemAPI.GetSingleton<C3ReplicaClock>();
            if (clock.IsSynchronized != 0 && receiver != null)
            {
                // A paused match that still simulates (the editor's Edit
                // mode, a client loading into a pause) gets no more ticks:
                // what the server sends between them applies at once.
                bool paused = SystemAPI.TryGetSingleton(out C3MatchTime time) && time.IsPaused != 0;
                receiver.ApplyPendingStateRecords(paused ? math.max(clock.ViewTick, clock.LatestServerTick) : clock.ViewTick);
            }
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    // Replication playback is simulation-owned; sampling is presentation-
    // owned and therefore runs once per rendered frame instead of once per
    // fixed simulation tick.
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    public partial class C3ClientTemporalSamplingSystem : SystemBase
    {
        // A stall past the jitter buffer (a lost packet retransmitted) holds
        // the evaluation at what the server has told; afterwards it catches
        // up at CatchUpRate times the view's pace instead of jumping, unless
        // it is more than SnapTicks behind.
        private const double CatchUpRate = 1.5;
        private const double SnapTicks = 64;

        private NativeList<Entity> activityFallback;
        private double presentedTick;
        private double lastViewTick;
        // The evaluation was held behind the view by what the server has
        // told, and has not caught up since.
        private bool behind;
        private EntityQuery activeMovementSampling;
        private EntityQuery projectiles;
        private EntityQuery pendingActivitySampling;
        private EntityQuery constructionCurves;
        private C3ClientReplicationReceiveSystem? receiver;

        protected override void OnCreate()
        {
            activityFallback = new NativeList<Entity>(Allocator.Persistent);
            // Only the walkers still sampling: a pass over every chunk would
            // mark every resting replica's pose changed each frame.
            activeMovementSampling = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3MovementSample, C3NetworkPose>()
                .WithAllRW<LocalTransform>()
                .WithAllRW<C3MovementKeyElement, C3MovementPathPoint>()
                .WithAll<C3UnitLocomotion>()
                .WithAllRW<C3MovementSamplingActive>()
                .Build(this);
            projectiles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ReplicaProjectile, C3ProjectileFlightSample>()
                .Build(this);
            pendingActivitySampling = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ActivitySamplingActive>()
                .Build(this);
            constructionCurves = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ConstructionCurve, C3ConstructionSite, C3Health>()
                .Build(this);
            receiver = World.GetExistingSystemManaged<
                C3ClientReplicationReceiveSystem>();
            RequireForUpdate<C3ReplicaClock>();
        }

        protected override void OnDestroy()
        {
            Dependency.Complete();
            activityFallback.Dispose();
        }

        // Terrain patches apply before the first tick they stamp is
        // evaluated, so keys run on the static map the server ran them on
        // (C3TerrainPatch). Returns the tick a patch still waits for.
        private ulong? ApplyTerrainPatches(ulong next)
        {
            if (World.GetExistingSystemManaged<C3TerrainPatchQueue>() is not { } queue || queue.Pending.Count == 0)
                return null;
            // A joiner's patches wait for its terrain and map.
            if (!SystemAPI.TryGetSingleton(out C3CombatTerrain terrain) || !SystemAPI.TryGetSingleton(out C3NavigationMap map))
                return queue.Pending.Peek().Tick;
            while (queue.Pending.Count > 0 && queue.Pending.Peek().Tick <= next)
            {
                C3TerrainPatch patch = queue.Pending.Dequeue();
                EntityManager.CompleteAllTrackedJobs();
                if (patch.ShiftsGround)
                {
                    using (NativeList<C3TerrainPatching.HeightShift> shifts = C3TerrainPatching.GroundShifts(
                               EntityManager, ref terrain.Blob.Value, patch))
                    {
                        foreach (C3TerrainPatching.HeightShift shift in shifts)
                        {
                            Entity entity = shift.Entity;
                            LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(entity);
                            pose.Position.y += shift.Delta;
                            EntityManager.SetComponentData(entity, pose);
                            if (EntityManager.HasComponent<C3NetworkPose>(entity))
                            {
                                C3NetworkPose network = EntityManager.GetComponentData<C3NetworkPose>(entity);
                                network.Position.y += shift.Delta;
                                EntityManager.SetComponentData(entity, network);
                            }
                            if (EntityManager.HasComponent<C3MovementSample>(entity))
                            {
                                C3MovementSample sample = EntityManager.GetComponentData<C3MovementSample>(entity);
                                sample.Current.Position.y += shift.Delta;
                                sample.Next.Position.y += shift.Delta;
                                EntityManager.SetComponentData(entity, sample);
                            }
                            if (EntityManager.HasBuffer<C3MovementKeyElement>(entity))
                            {
                                DynamicBuffer<C3MovementKeyElement> keys = EntityManager.GetBuffer<C3MovementKeyElement>(entity);
                                for (int index = 0; index < keys.Length; index++)
                                {
                                    C3MovementKeyElement key = keys[index];
                                    key.Key.State.Position.y += shift.Delta;
                                    keys[index] = key;
                                }
                            }
                        }
                    }
                }
                C3TerrainPatching.ApplyHeights(ref terrain.Blob.Value, patch);
                if (patch.Water != null)
                {
                    C3CombatTerrainWaterBuilder.Replace(EntityManager, patch.Water);
                    terrain = SystemAPI.GetSingleton<C3CombatTerrain>();
                }
                if (patch.Water != null || (patch.ShiftsGround && patch.Heights.Length != 0))
                    C3ClientMovement.SurfacePatched(EntityManager);
                C3TerrainPatching.ApplyTags(ref map.Blob.Value, patch);
                World.GetExistingSystemManaged<C3NavigationObstacleSystem>()?.StaticTagsChanged(ref map.Blob.Value, patch.Cells);
                queue.RaiseApplied(patch);
            }
            return queue.Pending.Count > 0 ? queue.Pending.Peek().Tick : null;
        }

        // Applies every queued terrain patch immediately (before an in-process
        // server swap so the client matches the retired server's terrain).
        internal void FlushTerrainPatches() => ApplyTerrainPatches(ulong.MaxValue);

        // A replay seeks: presentation follows the new clock from its start.
        internal void ResetClock()
        {
            presentedTick = 0;
            lastViewTick = 0;
            behind = false;
        }

        protected override void OnUpdate()
        {
            C3ReplicaClock clock = SystemAPI.GetSingleton<C3ReplicaClock>();
            if (clock.IsSynchronized == 0 || receiver == null)
            {
                return;
            }

            // Keys and flights are evaluated no further than the server has
            // told: the newest tick it completed, and the ticks up to its next
            // frame, which changed no state or would have had a frame.
            // Rendered frames can outnumber simulation updates; each draws the
            // view at its own time.
            // A paused match (the editor's Edit) gets no more ticks: its patches apply at once.
            bool paused = SystemAPI.TryGetSingleton(out C3MatchTime matchTime) && matchTime.IsPaused != 0;
            ulong? patchTick = ApplyTerrainPatches(paused ? ulong.MaxValue : (ulong)math.floor(presentedTick) + 1);
            RefRW<C3ReplicaClock> advanced = SystemAPI.GetSingletonRW<C3ReplicaClock>();
            C3ClientReplicaClockSystem.Advance(ref advanced.ValueRW, SystemAPI.Time.ElapsedTime);
            double viewTick = advanced.ValueRO.ViewTick;
            double known = clock.LatestServerTick + (double)math.max(0, clock.FramePeriodTicks - 1);
            double advance = math.max(0d, viewTick - lastViewTick);
            lastViewTick = viewTick;
            presentedTick = behind && viewTick - presentedTick <= SnapTicks
                ? presentedTick + advance * CatchUpRate
                : viewTick;
            presentedTick = math.min(presentedTick, math.min(viewTick, known));
            if (patchTick is ulong waiting) presentedTick = math.min(presentedTick, waiting - 0.001);
            behind = presentedTick < viewTick - 0.25;
            double evaluatedTick = presentedTick;
            SystemAPI.GetSingletonRW<C3ReplicaClock>().ValueRW.PresentedTick = presentedTick;
            float deltaTime = clock.TicksPerSecond == 0 ? 0f : 1f / clock.TicksPerSecond;
            if (!pendingActivitySampling.IsEmpty)
            {
                // Run activity sampling before parallel movement jobs so any
                // structural fallback completes nothing from this frame.
                activityFallback.Clear();
                Dependency.Complete();
                new SampleActivityJob
                {
                    ViewTick = viewTick,
                    Entities = SystemAPI.GetEntityTypeHandle(),
                    Histories = SystemAPI.GetBufferTypeHandle<C3UnitActivityHistoryElement>(),
                    Activities = SystemAPI.GetComponentLookup<C3UnitActivity>(),
                    Steps = SystemAPI.GetComponentLookup<C3ReplicatedUnitActivityStep>(),
                    Interiors = SystemAPI.GetComponentLookup<C3Interior>(true),
                    RampWalkers = SystemAPI.GetComponentLookup<C3TransportRampWalker>(true),
                    Boardings = SystemAPI.GetComponentLookup<C3TransportBoarding>(true),
                    MineCollisions = SystemAPI.GetComponentLookup<C3MineReplicaCollisionState>(true),
                    Shapes = SystemAPI.GetComponentLookup<C3ReplicatedCollisionShape>(true),
                    Lives = SystemAPI.GetComponentLookup<C3LifeState>(true),
                    Runtimes = SystemAPI.GetComponentLookup<C3CombatRuntime>(true),
                    Cues = SystemAPI.GetComponentLookup<C3CombatPresentationCue>(true),
                    Cargoes = SystemAPI.GetComponentLookup<C3SurfaceWorkerCargo>(true),
                    AnimationDirty = SystemAPI.GetComponentLookup<C3AnimationStateDirty>(),
                    Sampling = SystemAPI.GetComponentLookup<C3ActivitySamplingActive>(),
                    Queue = C3PresentationDirtyQueueCommands.TryGetQueue(World, out Entity queue) ? queue : Entity.Null,
                    AnimationQueue = SystemAPI.GetBufferLookup<C3PresentationAnimationDirtyEntity>(),
                    Fallback = activityFallback
                }.Run(pendingActivitySampling);
                foreach (Entity entity in activityFallback)
                    receiver.SampleActivity(entity, EntityManager.GetBuffer<C3UnitActivityHistoryElement>(entity),
                        viewTick);
            }

            JobHandle movement = Dependency;
            if (!activeMovementSampling.IsEmpty)
            {
                movement = new SampleMovementJob
                {
                    ViewTick = evaluatedTick,
                    DeltaTime = deltaTime,
                    FrameSeconds = SystemAPI.Time.DeltaTime,
                    NavigationMap = SystemAPI.TryGetSingleton(out C3NavigationMap map) ? map.Blob : default,
                    Ground = SystemAPI.TryGetSingleton(out C3CombatTerrain ground) ? ground.Blob : default,
                    Traversals = SystemAPI.GetComponentLookup<C3UnitNavigationTraversal>(true),
                    Lives = SystemAPI.GetComponentLookup<C3LifeState>(true),
                    Entities = SystemAPI.GetEntityTypeHandle(),
                    Samples = SystemAPI.GetComponentTypeHandle<C3MovementSample>(),
                    Keys = SystemAPI.GetBufferTypeHandle<C3MovementKeyElement>(),
                    Points = SystemAPI.GetBufferTypeHandle<C3MovementPathPoint>(),
                    Locomotions = SystemAPI.GetComponentTypeHandle<C3UnitLocomotion>(true),
                    NetworkPoses = SystemAPI.GetComponentTypeHandle<C3NetworkPose>(),
                    Transforms = SystemAPI.GetComponentTypeHandle<LocalTransform>(),
                    Active = SystemAPI.GetComponentTypeHandle<C3MovementSamplingActive>(),
                    TransformDirty = SystemAPI.GetComponentTypeHandle<C3PresentationTransformDirty>()
                }.ScheduleParallel(activeMovementSampling, movement);
            }

            if (!projectiles.IsEmpty)
            {
                movement = new FlyProjectilesJob
                {
                    ViewTick = evaluatedTick,
                    DeltaTime = deltaTime
                }.ScheduleParallel(movement);
            }

            JobHandle construction = Dependency;
            if (!constructionCurves.IsEmpty)
            {
                construction = new ExtrapolateConstructionJob
                {
                    ViewTick = evaluatedTick,
                    MaximumTicks = 4d * clock.TicksPerSecond,
                    Production = SystemAPI.GetComponentLookup<C3ProductionReplicaState>()
                }.Schedule(construction);
            }

            Dependency = JobHandle.CombineDependencies(movement, construction);
        }

        // C3ClientReplicaStateApplier.SampleActivity for a step that adds or
        // removes nothing: no interior, ferry ramp, boarding or mine collision change,
        // and no transform to requeue.
        [BurstCompile]
        private struct SampleActivityJob : IJobChunk
        {
            public double ViewTick;
            [ReadOnly] public EntityTypeHandle Entities;
            public BufferTypeHandle<C3UnitActivityHistoryElement> Histories;
            public ComponentLookup<C3UnitActivity> Activities;
            public ComponentLookup<C3ReplicatedUnitActivityStep> Steps;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3TransportRampWalker> RampWalkers;
            [ReadOnly] public ComponentLookup<C3TransportBoarding> Boardings;
            [ReadOnly] public ComponentLookup<C3MineReplicaCollisionState> MineCollisions;
            [ReadOnly] public ComponentLookup<C3ReplicatedCollisionShape> Shapes;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtimes;
            [ReadOnly] public ComponentLookup<C3CombatPresentationCue> Cues;
            [ReadOnly] public ComponentLookup<C3SurfaceWorkerCargo> Cargoes;
            public ComponentLookup<C3AnimationStateDirty> AnimationDirty;
            public ComponentLookup<C3ActivitySamplingActive> Sampling;
            public Entity Queue;
            public BufferLookup<C3PresentationAnimationDirtyEntity> AnimationQueue;
            public NativeList<Entity> Fallback;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                BufferAccessor<C3UnitActivityHistoryElement> histories = chunk.GetBufferAccessor(ref Histories);
                var iterator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (iterator.NextEntityIndex(out int index))
                {
                    Entity entity = entities[index];
                    DynamicBuffer<C3UnitActivityHistoryElement> history = histories[index];
                    if (!C3ClientGameplayReplicaStateApplier.TrySampleActivity(history, ViewTick,
                            out C3ReplicatedUnitActivityStep step)) continue;
                    if (!Activities.HasComponent(entity) || !Steps.HasComponent(entity) ||
                        !MineCollisions.HasComponent(entity) || Interiors.HasComponent(entity) ||
                        RampWalkers.HasComponent(entity) || step.HostEntityId != 0 ||
                        Boardings.HasComponent(entity) || step.BoardingEntityId != 0 || Unavailable(step.Kind) ||
                        Unavailable(Activities[entity].Kind) ||
                        MineCollisions[entity].HasCollision != 0 && !Shapes.HasComponent(entity) &&
                        (!Lives.HasComponent(entity) || Lives[entity].IsAlive))
                    {
                        Fallback.Add(entity);
                        continue;
                    }

                    C3UnitActivity activity = Activities[entity];
                    C3RenderedAnimationKind previous = AnimationKindLookup.Resolve(entity, true, activity.Kind,
                        in Cues, in Cargoes, in Lives, in Runtimes);
                    activity.Kind = step.Kind;
                    Activities[entity] = activity;
                    Steps[entity] = step;
                    C3ClientGameplayReplicaStateApplier.PruneActivityHistory(history, ViewTick);
                    Sampling.SetComponentEnabled(entity,
                        C3ClientGameplayReplicaStateApplier.HasLaterActivity(history, ViewTick));
                    if (Queue == Entity.Null || !AnimationDirty.HasComponent(entity) ||
                        AnimationDirty.IsComponentEnabled(entity) ||
                        AnimationKindLookup.Resolve(entity, true, activity.Kind, in Cues, in Cargoes, in Lives,
                            in Runtimes) == previous) continue;
                    AnimationDirty.SetComponentEnabled(entity, true);
                    AnimationQueue[Queue].Add(new C3PresentationAnimationDirtyEntity { Value = entity });
                }
            }

            private static bool Unavailable(C3UnitActivityKind activity) =>
                activity is C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior;
        }

        // A site's progress and its production's at the view tick, from its
        // last record on, no further than the server's refresh could be late.
        [BurstCompile]
        private partial struct ExtrapolateConstructionJob : IJobEntity
        {
            public double ViewTick;
            public double MaximumTicks;
            public ComponentLookup<C3ProductionReplicaState> Production;

            private void Execute(Entity entity, ref C3ConstructionSite site, ref C3Health health,
                in C3ConstructionCurve curve)
            {
                // A join snapshot can carry a sample ahead of the delayed view.
                // Evaluate that same line backwards instead of holding its future value.
                float elapsed = (float)math.clamp(ViewTick - curve.SampleTick, -MaximumTicks, MaximumTicks);
                if (curve.ProgressRate != 0f)
                    site.Progress = math.saturate(curve.Progress + curve.ProgressRate * elapsed);
                if (curve.HitPointRate != 0f)
                    health.CurrentHitPoints = math.clamp((int)math.round(curve.HitPoints + curve.HitPointRate * elapsed),
                        0, health.MaximumHitPoints);
                if (curve.ProductionRate != 0f && Production.HasComponent(entity))
                {
                    C3ProductionReplicaState production = Production[entity];
                    production.ProgressRatio = math.saturate(curve.ProductionRatio + curve.ProductionRate * elapsed);
                    Production[entity] = production;
                }
            }
        }

        // A replica projectile at the view tick: its replicated state flown
        // frame by frame to the ticks around it, interpolated.
        [BurstCompile]
        private partial struct FlyProjectilesJob : IJobEntity
        {
            public double ViewTick;
            public float DeltaTime;

            private void Execute(
                ref C3ProjectileFlightSample sample,
                ref C3ProjectileState state,
                ref C3NetworkPose networkPose,
                ref LocalTransform transform,
                in C3ReplicatedProjectileState flight)
            {
                ulong tick = (ulong)math.max(0d, math.floor(ViewTick));
                if (!sample.Valid || sample.KeyTick != flight.Tick || tick < sample.Tick)
                {
                    sample.Valid = true;
                    sample.KeyTick = flight.Tick;
                    sample.Tick = flight.Tick;
                    sample.Position = flight.Position;
                    sample.Velocity = flight.Value.Velocity;
                    sample.Remainder = flight.Value.ProgressRemainder;
                    Next(ref sample, flight);
                }

                while (sample.Tick + 1 <= tick)
                {
                    sample.Tick++;
                    sample.Position = sample.NextPosition;
                    sample.Velocity = sample.NextVelocity;
                    sample.Remainder = sample.NextRemainder;
                    Next(ref sample, flight);
                }

                float alpha = (float)math.clamp(ViewTick - sample.Tick, 0d, 1d);
                float3 velocity = math.lerp(sample.Velocity, sample.NextVelocity, alpha);
                float3 position = math.lerp(sample.Position, sample.NextPosition, alpha);
                quaternion rotation = C3ProjectileFlight.Rotation(velocity);
                state.Velocity = velocity;
                networkPose.Position = transform.Position = position;
                networkPose.Rotation = transform.Rotation = rotation;
            }

            private void Next(ref C3ProjectileFlightSample sample, in C3ReplicatedProjectileState flight)
            {
                sample.NextPosition = sample.Position;
                sample.NextVelocity = sample.Velocity;
                sample.NextRemainder = sample.Remainder;
                if (flight.Value.Landed == 0)
                {
                    C3ProjectileFlight.Advance(ref sample.NextPosition, ref sample.NextVelocity,
                        ref sample.NextRemainder, flight.Value.Gravity, DeltaTime);
                }
            }
        }
    }
}
