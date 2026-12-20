// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Burst;
using System.Collections.Generic;
using C3Navigation;
using C3Objects;
using C3World;
using Unity.Collections;
using Unity.Jobs;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3CombatReleaseSystem))]
    public partial class C3CombatTurnSystem : SystemBase, IC3SnapshotSection
    {
        private static readonly ProfilerCounterValue<int> ProcessedTurnCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Combat Turn Work Processed",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private NativeList<Entity> turns;
        private EntityQuery catalogs;
        private EntityQuery outboxes;
        private EntityQuery shotDiplomacy;
        private EntityQuery shotPlayers;

        protected override void OnCreate()
        {
            catalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            outboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            turns = new NativeList<Entity>(256, Allocator.Persistent);
            shotDiplomacy = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            shotPlayers = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            shotBlockers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityOwner, C3NationUnitIndex, C3LifeState, LocalTransform>()
                .WithAny<C3Building, C3Ship>().WithNone<C3Interior>().Build(this);
            RequireForUpdate(outboxes);
        }

        protected override void OnDestroy()
        {
            turns.Dispose();
            shotObstacles.Dispose();
            shotObstacleCells.Dispose();
            affordableWeapons.Dispose();
            gateStop.Dispose();
        }

        protected override void OnUpdate()
        {
            if (catalogs.CalculateEntityCount() != 1)
            {
                return;
            }

            C3NationUnitCatalogReference catalog = catalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                return;
            }

            Dependency.Complete();
            turns.Clear();
            using var held = new NativeParallelHashMap<Entity, byte>(256, Allocator.TempJob);
            CheckAttacks(catalog.Blob, outboxes.GetSingletonEntity(), held);
            new TurnJob
            {
                Tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick,
                DeltaTime = SystemAPI.Time.DeltaTime,
                Outbox = outboxes.GetSingletonEntity(),
                Catalog = catalog.Blob,
                EntitiesById = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index.EntitiesById,
                Turns = turns,
                Held = held,
                TurnWork = GetBufferLookup<C3CombatTurnWork>(),
                ReleaseWork = GetBufferLookup<C3CombatReleaseWork>(),
                DecisionWork = GetBufferLookup<C3CombatDecisionWork>(),
                Events = GetBufferLookup<C3CombatEvent>(),
                TurnQueued = GetComponentLookup<C3CombatTurnQueued>(),
                ReleaseQueued = GetComponentLookup<C3CombatReleaseQueued>(),
                DecisionQueued = GetComponentLookup<C3CombatDecisionQueued>(),
                DecisionSchedules = GetComponentLookup<C3CombatDecisionSchedule>(),
                Runtimes = GetComponentLookup<C3CombatRuntime>(),
                AnimationRuntimes = GetComponentLookup<C3AnimationRuntime>(),
                CombatReplication = GetComponentLookup<C3CombatReplication>(),
                Poses = GetBufferLookup<C3PoseFacingRequest>(),
                ActivityRequests = GetBufferLookup<C3ActivityRequest>(),
                Life = GetComponentLookup<C3LifeState>(true),
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Transforms = GetComponentLookup<LocalTransform>(true),
                StaticAttackers = GetComponentLookup<C3StaticAttacker>(true),
                Locomotion = GetComponentLookup<C3UnitLocomotion>(true),
                DefinitionIndices = GetComponentLookup<C3NationUnitIndex>(true),
                Cooldowns = GetComponentLookup<C3UnitAttackCooldown>(true)
            }.Run();
            ProcessedTurnCount.Value += turns.Length;
        }

        // One sequential pass: turns append to the same outbox work lists and
        // event buffer the next systems drain.
        [BurstCompile]
        private struct TurnJob : IJob
        {

            public ulong Tick;
            public float DeltaTime;
            public Entity Outbox;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            public NativeList<Entity> Turns;
            [ReadOnly] public NativeParallelHashMap<Entity, byte> Held;
            public BufferLookup<C3CombatTurnWork> TurnWork;
            public BufferLookup<C3CombatReleaseWork> ReleaseWork;
            public BufferLookup<C3CombatDecisionWork> DecisionWork;
            public BufferLookup<C3CombatEvent> Events;
            public ComponentLookup<C3CombatTurnQueued> TurnQueued;
            public ComponentLookup<C3CombatReleaseQueued> ReleaseQueued;
            public ComponentLookup<C3CombatDecisionQueued> DecisionQueued;
            public ComponentLookup<C3CombatDecisionSchedule> DecisionSchedules;
            public ComponentLookup<C3CombatRuntime> Runtimes;
            public ComponentLookup<C3AnimationRuntime> AnimationRuntimes;
            public ComponentLookup<C3CombatReplication> CombatReplication;
            public BufferLookup<C3PoseFacingRequest> Poses;
            public BufferLookup<C3ActivityRequest> ActivityRequests;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3StaticAttacker> StaticAttackers;
            [ReadOnly] public ComponentLookup<C3UnitLocomotion> Locomotion;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            [ReadOnly] public ComponentLookup<C3UnitAttackCooldown> Cooldowns;

            public void Execute()
            {
                DynamicBuffer<C3CombatTurnWork> queued = TurnWork[Outbox];
                foreach (C3CombatTurnWork work in queued)
                {
                    Entity entity = work.Entity;
                    if (!TurnQueued.HasComponent(entity) ||
                        !TurnQueued.IsComponentEnabled(entity))
                    {
                        continue;
                    }

                    // The list is cleared below, so a dropped entry must not
                    // stay marked: a unit whose turn ended before it ran (a
                    // shot held for friends in the way ends the attack) would
                    // otherwise never queue a turn again and stay turning.
                    TurnQueued.SetComponentEnabled(entity, false);
                    if (!Runtimes.HasComponent(entity) ||
                        !Life.HasComponent(entity) ||
                        !Identities.HasComponent(entity) ||
                        Runtimes[entity].Phase != C3CombatPhase.Turning ||
                        !Life[entity].IsAlive)
                    {
                        continue;
                    }

                    Turns.Add(entity);
                }

                queued.Clear();
                ref C3NationUnitCatalogBlob catalog = ref Catalog.Value;
                foreach (Entity entity in Turns)
                {
                    C3CombatRuntime runtime = Runtimes[entity];
                    Entity target = Entity.Null;
                    if (runtime.TargetEntityId != 0 &&
                        (!EntitiesById.TryGetValue(runtime.TargetEntityId, out target) ||
                         !Life[target].IsAlive))
                    {
                        SetIdle(entity, ref runtime, 0);
                        MarkDecision(entity);
                        continue;
                    }

                    LocalTransform source = Transforms[entity];
                    float2 targetPoint = runtime.TargetEntityId == 0
                        ? runtime.TargetPoint
                        : Transforms[target].Position.xz;
                    C3NationUnitIndex index = DefinitionIndices[entity];
                    if (!index.IsResolved || index.BlobArrayIndex >= catalog.NationUnits.Length)
                    {
                        throw new InvalidOperationException(
                            "A combat entity has an invalid gameplay definition.");
                    }

                    ref C3GameplayDefinitionBlob definition = ref catalog.DefinitionAt(index.BlobArrayIndex);
                    ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(
                        ref definition,
                        runtime.WeaponSlot);
                    if (StaticAttackers.HasComponent(entity))
                    {
                        if (!C3CombatShotPoints.HasCustomShotPoints(ref definition, ref weapon))
                        {
                            float2 staticDirection = math.normalizesafe(
                                targetPoint - source.Position.xz,
                                new float2(0f, 1f));
                            if (math.dot(
                                    C3CombatMath.Facing(source.Rotation, staticDirection),
                                    staticDirection) < 0.999f)
                            {
                                SetIdle(entity, ref runtime, 0);
                                SetActivity(entity, C3UnitActivityKind.Idle);
                                MarkDecision(entity);
                                continue;
                            }
                        }

                        StartWindingUp(entity, runtime, ref weapon, ref definition.AnimationCycles, source);
                        continue;
                    }

                    float2 bearing = math.normalizesafe(
                        targetPoint - source.Position.xz,
                        new float2(0f, 1f));
                    float2 facing = C3UnitKinematics.Facing(source.Rotation, bearing);
                    if (runtime.AimTurnSpeedRadians > 0f &&
                        math.abs(C3UnitKinematics.SignedTurnAngle(facing, runtime.AimDirection)) > 0.00001f)
                    {
                        StepTurn(entity, runtime, facing);
                        continue;
                    }

                    float2 direction = C3CombatAim.Facing(definition.ShotSides, facing, bearing);
                    float angle = C3UnitKinematics.SignedTurnAngle(facing, direction);
                    if (!C3UnitKinematics.WithinStationaryTurnTolerance(angle, Locomotion[entity].DirectionSnapCosineThreshold))
                    {
                        // Aim at the latest bearing after completing each stationary turn.
                        runtime.AimDirection = direction;
                        runtime.AimTurnSpeedRadians = C3UnitKinematics.StationaryTurnSpeedRadians(
                            angle, definition.AimTurnRadiansPerSecond);
                        Runtimes[entity] = runtime;
                        SetActivity(entity, C3UnitActivityKind.Turning);
                        StepTurn(entity, runtime, facing);
                        continue;
                    }

                    if (runtime.AimTurnSpeedRadians > 0f)
                    {
                        runtime.AimTurnSpeedRadians = 0f;
                        Runtimes[entity] = runtime;
                    }
                    StartWindingUp(entity, runtime, ref weapon, ref definition.AnimationCycles, source);
                }
            }

            private void StepTurn(Entity entity, in C3CombatRuntime runtime, float2 facing)
            {
                float maximumTurn = runtime.AimTurnSpeedRadians * DeltaTime;
                float remaining = math.abs(C3UnitKinematics.SignedTurnAngle(facing, runtime.AimDirection));
                RequestFacing(entity, runtime.AimDirection, (byte)(remaining > maximumTurn + 0.00001f ? 1 : 0), maximumTurn);
                MarkTurn(entity);
            }

            private void StartWindingUp(
                Entity entity,
                C3CombatRuntime runtime,
                ref C3WeaponMountBlob weapon,
                ref C3AnimationCyclesBlob animationCycles,
                in LocalTransform source)
            {
                if (Held.TryGetValue(entity, out byte reason))
                {
                    SetActivity(entity, C3UnitActivityKind.Idle);
                    if (reason == 1) MarkTurn(entity);
                    else
                    {
                        runtime.Phase = C3CombatPhase.Idle;
                        runtime.TargetEntityId = 0;
                        SetIdle(entity, ref runtime, 0);
                        MarkDecision(entity);
                    }
                    return;
                }
                C3UnitAttackCooldown existingCooldown = Cooldowns[entity];
                C3CombatReadyStance.FinishCharge(ref runtime, Tick);
                if (Tick < runtime.ChargeReadyTick)
                {
                    MarkTurn(entity);
                    return;
                }
                if (existingCooldown.ReadyTick > Tick)
                {
                    runtime.Phase = C3CombatPhase.Recovering;
                    SetIdle(entity, ref runtime, existingCooldown.ReadyTick);
                    SetActivity(entity, C3UnitActivityKind.Idle);
                    MarkDecision(entity);
                    return;
                }

                runtime.Phase = C3CombatPhase.WindingUp;
                runtime.ReleaseState = C3CombatReleaseState.Pending;
                // The ACL's attack{slot} cycle from the state playing: from
                // idle or walk it raises the weapon first (prepare{slot}), from
                // another weapon's stance it swaps (trans{from}{slot}), from
                // its own stance it releases at once (infantry.acl).
                bool ready = C3CombatReadyStance.Holds(runtime, runtime.WeaponSlot);
                runtime.PrepareFromSlot = ready ? (byte)0 : runtime.ReadySlot;
                runtime.PrepareAdvances = 0;
                if (weapon.ReleaseKind == C3WeaponReleaseKind.AnimationCallback && AnimationRuntimes.HasComponent(entity))
                {
                    C3AnimationRuntime animationRuntime = AnimationRuntimes[entity];
                    animationRuntime.Cursor = C3AnimationCycles.Start(ref animationCycles, C3AnimationCycles.Attack(weapon.SourceSlot), animationRuntime.Cursor.State);
                    if (animationRuntime.Cursor.Cycle >= 0 &&
                        animationCycles.Cycles[animationRuntime.Cursor.Cycle].From != animationCycles.Cycles[animationRuntime.Cursor.Cycle].Name)
                        runtime.PrepareAdvances = C3AnimationCycles.Frames(ref animationCycles, animationRuntime.Cursor.Cycle);
                    AnimationRuntimes[entity] = animationRuntime;
                }
                runtime.ChargeStartTick = 0;
                runtime.ChargeReadyTick = 0;
                runtime.StartTick = Tick;
                runtime.ReleaseTick = 0;
                runtime.EndTick = 0;
                runtime.AnimationReleaseReached = 0;
                runtime.AnimationSequenceComplete = weapon.ReleaseKind ==
                    C3WeaponReleaseKind.StateTransition ? (byte)1 : (byte)0;
                Runtimes[entity] = runtime;
                MarkCombatReplication(entity);
                SetActivity(entity, C3UnitActivityKind.Attacking);
                if (Events.HasBuffer(Outbox))
                {
                    Events[Outbox].Add(new C3CombatEvent
                    {
                        Tick = Tick,
                        Kind = C3CombatEventKind.AttackStarted,
                        SourceEntityId = Identities[entity].Id.Value,
                        TargetEntityId = runtime.TargetEntityId,
                        Position = source.Position,
                        WeaponSlot = runtime.WeaponSlot,
                        // The weapon kind keeps a heal from raising the
                        // client's alarm.
                        Data = (uint)weapon.Definition.Value.Kind
                    });
                }
                if (ReleaseQueued.HasComponent(entity) && !ReleaseQueued.IsComponentEnabled(entity))
                {
                    ReleaseQueued.SetComponentEnabled(entity, true);
                    ReleaseWork[Outbox].Add(new C3CombatReleaseWork { Entity = entity });
                }
            }

            // Idle keeps the phase already chosen by Recovering; every other
            // caller resets to Idle with no end tick.
            private void SetIdle(Entity entity, ref C3CombatRuntime runtime, ulong endTick)
            {
                if (runtime.Phase != C3CombatPhase.Recovering) runtime.Phase = C3CombatPhase.Idle;
                runtime.ReleaseState = C3CombatReleaseState.None;
                runtime.StartTick = 0;
                runtime.ReleaseTick = 0;
                runtime.EndTick = endTick;
                runtime.AnimationReleaseReached = 0;
                runtime.AnimationSequenceComplete = 1;
                Runtimes[entity] = runtime;
                MarkCombatReplication(entity);
            }

            private void RequestFacing(Entity entity, float2 direction, byte limitTurn, float maximumRadians)
            {
                if (!Poses.HasBuffer(entity) ||
                    !math.all(math.isfinite(direction)) ||
                    math.lengthsq(direction) <= 0.000001f ||
                    (limitTurn != 0 && (!math.isfinite(maximumRadians) || maximumRadians < 0f)))
                {
                    return;
                }

                Poses[entity].Add(new C3PoseFacingRequest
                {
                    Direction = math.normalize(direction),
                    LimitTurn = limitTurn,
                    MaximumRadians = maximumRadians
                });
            }

            private void SetActivity(Entity entity, C3UnitActivityKind kind)
            {
                if (ActivityRequests.HasBuffer(entity))
                    ActivityRequests[entity].Add(new C3ActivityRequest { Kind = kind });
            }

            private void MarkTurn(Entity entity)
            {
                if (!TurnQueued.HasComponent(entity) || TurnQueued.IsComponentEnabled(entity)) return;
                TurnQueued.SetComponentEnabled(entity, true);
                TurnWork[Outbox].Add(new C3CombatTurnWork { Entity = entity });
            }

            private void MarkDecision(Entity entity)
            {
                if (!DecisionQueued.HasComponent(entity) || DecisionQueued.IsComponentEnabled(entity)) return;
                C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
                schedule.NextTick = 0;
                DecisionSchedules[entity] = schedule;
                DecisionQueued.SetComponentEnabled(entity, true);
                DecisionWork[Outbox].Add(new C3CombatDecisionWork { Entity = entity });
            }

            private void MarkCombatReplication(Entity entity)
            {
                if (!CombatReplication.HasComponent(entity)) return;
                CombatReplication.SetComponentEnabled(entity, true);
            }
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3CombatTurnSystem))]
    [UpdateBefore(typeof(C3CombatProjectileSystem))]
    public partial class C3CombatReleaseSystem : SystemBase
    {
        private static readonly ProfilerCounterValue<int> ProcessedReleaseCount =
            new(
                ProfilerCategory.Scripts,
                "C3 Combat Release Work Processed",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);
        private NativeList<Entity> attackers;
        private NativeList<Entity> activeAttackers;
        private NativeList<C3CombatReleaseWork> continuing;
        private NativeList<byte> releaseReady;
        private NativeList<byte> queuedClasses;
        // Per entity index, the earliest queued item this tick
        // (ClassifyQueuedAnimationJob).
        private NativeList<long> claims;
        private int claimGeneration;
        // Collection's jobs still read their counts while the split sizes
        // its own, so the two never share a list.
        private NativeList<int> queuedCounts;
        private NativeList<int> readyCounts;
        private NativeList<int> continuingCounts;
        private EntityQuery catalogs;
        private EntityQuery outboxes;
        private EntityQuery players;
        private NativeHashMap<uint, Entity> playersBySlot;
        private NativeList<ReadyRelease> readyReleases;
        private NativeParallelHashMap<ulong, C3DefinitionResearch> noResearch;

        private EntityQuery diplomacyMasks;
        private C3DiplomacySnapshot diplomacy;

        protected override void OnCreate()
        {
            attackers = new NativeList<Entity>(128, Allocator.Persistent);
            activeAttackers = new NativeList<Entity>(128, Allocator.Persistent);
            continuing = new NativeList<C3CombatReleaseWork>(128, Allocator.Persistent);
            releaseReady = new NativeList<byte>(128, Allocator.Persistent);
            queuedClasses = new NativeList<byte>(128, Allocator.Persistent);
            claims = new NativeList<long>(1024, Allocator.Persistent);
            queuedCounts = new NativeList<int>(64, Allocator.Persistent);
            readyCounts = new NativeList<int>(64, Allocator.Persistent);
            continuingCounts = new NativeList<int>(64, Allocator.Persistent);
            playersBySlot = new NativeHashMap<uint, Entity>(8, Allocator.Persistent);
            readyReleases = new NativeList<ReadyRelease>(128, Allocator.Persistent);
            noResearch = new NativeParallelHashMap<ulong, C3DefinitionResearch>(0, Allocator.Persistent);
            players = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3WeaponDebitRequest>());
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            catalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            outboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            RequireForUpdate(outboxes);
        }

        protected override void OnDestroy()
        {
            attackers.Dispose();
            activeAttackers.Dispose();
            continuing.Dispose();
            releaseReady.Dispose();
            queuedClasses.Dispose();
            claims.Dispose();
            queuedCounts.Dispose();
            readyCounts.Dispose();
            continuingCounts.Dispose();
            playersBySlot.Dispose();
            readyReleases.Dispose();
            noResearch.Dispose();
        }

        protected override void OnUpdate()
        {
            diplomacy = diplomacyMasks.IsEmpty
                ? default
                : new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(
                    diplomacyMasks.GetSingletonEntity(), true));
            if (catalogs.CalculateEntityCount() != 1)
            {
                return;
            }

            C3NationUnitCatalogReference catalog = catalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                return;
            }

            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            ulong tick = clock.Tick;
            Entity outbox = outboxes.GetSingletonEntity();
            attackers.Clear();
            DynamicBuffer<C3CombatReleaseWork> queued = EntityManager.GetBuffer<
                C3CombatReleaseWork>(outbox);
            activeAttackers.Clear();
            continuing.Clear();
            if (queued.Length == 0) return;
            releaseReady.ResizeUninitialized(queued.Length);
            int batches = (queued.Length + CollectBatch - 1) / CollectBatch;
            // One batch costs less on this thread than scheduling its stages.
            bool serial = batches == 1;
            if (serial) Dependency.Complete();
            Dependency = CollectQueued(queued.AsNativeArray(), activeAttackers, Dependency);
            var advance = new AdvanceQueuedAnimationJob
            {
                Active = serial ? activeAttackers.AsArray() : activeAttackers.AsDeferredJobArray(),
                Catalog = catalog.Blob,
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Orders = GetBufferLookup<C3UnitOrder>(true),
                EntitiesById = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index.EntitiesById,
                Life = GetComponentLookup<C3LifeState>(true),
                Runtime = GetComponentLookup<C3CombatRuntime>(),
                AnimationRuntimes = GetComponentLookup<C3AnimationRuntime>(),
                Ready = releaseReady.AsArray(),
                Tick = tick
            };
            if (serial) advance.Run(activeAttackers.Length);
            else Dependency = advance.Schedule(activeAttackers, 128, Dependency);
            Dependency = SplitResults(activeAttackers, releaseReady.AsArray(), batches, attackers, continuing, Dependency);
            Dependency.Complete();
            ProcessedReleaseCount.Value += activeAttackers.Length;
            queued.Clear();
            queued.AddRange(continuing.AsArray());
            if (attackers.Length == 0) return;
            ExecuteReleases(attackers, catalog.Blob, outbox, clock);
        }

        // Each entity's first queued item that still holds its flag drops
        // the flag; the active ones among them land in Active in queue order.
        internal JobHandle CollectQueued(NativeArray<C3CombatReleaseWork> work, NativeList<Entity> active, JobHandle dependency)
        {
            int batches = (work.Length + CollectBatch - 1) / CollectBatch;
            bool serial = batches <= 1;
            active.Clear();
            active.Capacity = math.max(active.Capacity, work.Length);
            queuedClasses.ResizeUninitialized(work.Length);
            queuedCounts.ResizeUninitialized(batches);
            using (var highest = new NativeReference<int>(Allocator.TempJob))
            {
                new HighestEntityIndexJob { Work = work, Highest = highest }.Run();
                if (claims.Length <= highest.Value) claims.Resize(highest.Value + 1, NativeArrayOptions.ClearMemory);
            }
            if (++claimGeneration == int.MaxValue)
            {
                claimGeneration = 1;
                claims.Clear();
                claims.Resize(claims.Capacity, NativeArrayOptions.ClearMemory);
            }
            var classify = new ClassifyQueuedAnimationJob
            {
                Work = work,
                Life = GetComponentLookup<C3LifeState>(true),
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Queued = GetComponentLookup<C3CombatReleaseQueued>(true),
                Runtime = GetComponentLookup<C3CombatRuntime>(true),
                Classes = queuedClasses.AsArray(),
                Claims = claims.AsArray(),
                Generation = claimGeneration
            };
            var count = new CountQueuedAnimationJob
            {
                Work = work,
                Classes = queuedClasses.AsArray(),
                Claims = claims.AsArray(),
                Generation = claimGeneration,
                Queued = GetComponentLookup<C3CombatReleaseQueued>(),
                Counts = queuedCounts.AsArray()
            };
            var offsets = new OffsetQueuedAnimationJob { Counts = queuedCounts.AsArray(), Active = active };
            var write = new WriteQueuedAnimationJob
            {
                Work = work,
                Classes = queuedClasses.AsArray(),
                Offsets = queuedCounts.AsArray()
            };
            if (serial)
            {
                classify.Run(work.Length);
                count.Run(batches);
                offsets.Run();
                write.Active = active.AsArray();
                write.Run(batches);
                return dependency;
            }
            dependency = classify.Schedule(work.Length, 256, dependency);
            dependency = count.Schedule(batches, 1, dependency);
            dependency = offsets.Schedule(dependency);
            write.Active = active.AsDeferredJobArray();
            return write.Schedule(batches, 1, dependency);
        }

        // Ready attackers release; the rest take their flag back and queue
        // again. Both keep Active's order. Active holds at most batches
        // batches.
        internal JobHandle SplitResults(NativeList<Entity> active, NativeArray<byte> isReady, int batches,
            NativeList<Entity> ready, NativeList<C3CombatReleaseWork> continuing, JobHandle dependency)
        {
            bool serial = batches <= 1;
            ready.Clear();
            continuing.Clear();
            ready.Capacity = math.max(ready.Capacity, batches * CollectBatch);
            continuing.Capacity = math.max(continuing.Capacity, batches * CollectBatch);
            readyCounts.ResizeUninitialized(batches);
            continuingCounts.ResizeUninitialized(batches);
            var count = new CountAnimationResultsJob
            {
                IsReady = isReady,
                Queued = GetComponentLookup<C3CombatReleaseQueued>(),
                ReadyCounts = readyCounts.AsArray(),
                ContinuingCounts = continuingCounts.AsArray()
            };
            var offsets = new OffsetAnimationResultsJob
            {
                ReadyCounts = readyCounts.AsArray(),
                ContinuingCounts = continuingCounts.AsArray(),
                Ready = ready,
                Continuing = continuing
            };
            var write = new WriteAnimationResultsJob
            {
                IsReady = isReady,
                ReadyOffsets = readyCounts.AsArray(),
                ContinuingOffsets = continuingCounts.AsArray()
            };
            if (serial)
            {
                count.Active = active.AsArray();
                count.Run(batches);
                offsets.Run();
                write.Active = active.AsArray();
                write.Ready = ready.AsArray();
                write.Continuing = continuing.AsArray();
                write.Run(batches);
                return dependency;
            }
            count.Active = active.AsDeferredJobArray();
            dependency = count.Schedule(batches, 1, dependency);
            dependency = offsets.Schedule(dependency);
            write.Active = active.AsDeferredJobArray();
            write.Ready = ready.AsDeferredJobArray();
            write.Continuing = continuing.AsDeferredJobArray();
            return write.Schedule(batches, 1, dependency);
        }
    }

}
