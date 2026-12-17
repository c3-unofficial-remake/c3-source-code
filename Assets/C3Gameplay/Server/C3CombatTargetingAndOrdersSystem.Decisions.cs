// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatDecisionSystem
    {
        // Takes due work in due order, checking eligibility while compacting
        // rather than scheduling a separate pass over these same entities.
        [BurstCompile]
        private struct PrepareDecisionsJob : IJob
        {
            public DecideJob Decisions;
            public EntityQueryMask Candidates;
            public void Execute() => Decisions.Prepare(Candidates);
        }

        // Every decision and its rescheduling write only its own unit's
        // components and request buffers, and read shared state that nothing
        // writes during the pass.
        [BurstCompile]
        private struct DecideParallelJob : IJobParallelFor
        {
            public DecideJob Decisions;
            public void Execute(int index) => Decisions.DecideAt(index);
        }

        // The due heap and outbox work lists are shared; they take each
        // decision's rescheduling in processing order.
        [BurstCompile]
        private struct ScheduleDecisionsJob : IJob
        {
            public DecideJob Decisions;
            public void Execute() => Decisions.ScheduleAll();
        }

        // An idle unit searches every uniqrnd * 0.15 + 0.3 seconds, which
        // staggers units by their own random fraction.
        internal static ulong IdleScanPeriodTicks(uint seed) =>
            C3AuthoredTime.MillisecondsToAuthorityTicksCeiling(
                300 + (int)(150f * C3CombatMath.UnitFraction(seed)));

        // A building searches on every building progress, every 33 ms:
        // about one authority tick.
        internal static ulong IdleScanPeriodTicks(uint seed, ref C3GameplayDefinitionBlob definition) =>
            (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0 ? 1UL : IdleScanPeriodTicks(seed);

        private readonly struct ArmedScan : IComparable<ArmedScan>
        {
            public readonly int ChunkIndex;
            public readonly int EntityIndex;
            public readonly Entity Entity;
            public readonly ulong DueTick;

            public ArmedScan(int chunkIndex, int entityIndex, Entity entity, ulong dueTick)
            {
                ChunkIndex = chunkIndex;
                EntityIndex = entityIndex;
                Entity = entity;
                DueTick = dueTick;
            }

            public int CompareTo(ArmedScan other) => ChunkIndex != other.ChunkIndex
                ? ChunkIndex.CompareTo(other.ChunkIndex)
                : EntityIndex.CompareTo(other.EntityIndex);
        }

        // Starts the idle scan of units nothing has scheduled: new units, and
        // units a decision left without a scan. Their first scan is spread over
        // one period.
        [BurstCompile]
        private struct ArmIdleScansJob : IJobChunk
        {
            public ulong Tick;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            [ReadOnly] public BufferTypeHandle<C3OrderRequest> OrderRequests;
            [ReadOnly] public ComponentTypeHandle<C3CombatPolicy> Policies;
            [ReadOnly] public ComponentTypeHandle<C3CombatRandom> Randoms;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3ConstructionSite> ConstructionSites;
            public ComponentTypeHandle<C3CombatDecisionSchedule> Schedules;
            [ReadOnly] public ComponentTypeHandle<C3CombatDecisionQueued> Queued;
            public NativeList<ArmedScan>.ParallelWriter Armed;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<C3CombatDecisionSchedule> schedules = chunk.GetNativeArray(ref Schedules);
                bool hasCandidate = false;
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (schedules[index].NextTick <= Tick)
                    {
                        hasCandidate = true;
                        break;
                    }
                }
                if (!hasCandidate) return;

                BufferAccessor<C3UnitOrder> orders = chunk.GetBufferAccessorRO(ref Orders);
                BufferAccessor<C3OrderRequest> requests = chunk.GetBufferAccessorRO(ref OrderRequests);
                NativeArray<C3CombatPolicy> policies = chunk.GetNativeArray(ref Policies);
                NativeArray<C3CombatRandom> randoms = chunk.GetNativeArray(ref Randoms);
                NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Lives);
                bool hasSites = chunk.Has(ref ConstructionSites);
                NativeArray<C3ConstructionSite> sites = hasSites ? chunk.GetNativeArray(ref ConstructionSites) : default;
                EnabledMask queued = chunk.GetEnabledMask(ref Queued);
                NativeArray<Entity> entities = default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    C3CombatDecisionSchedule schedule = schedules[index];
                    if (schedule.NextTick > Tick || orders[index].Length != 0 || queued.GetBit(index) ||
                        !lives[index].IsAlive ||
                        hasSites && sites[index].Status != C3ConstructionStatus.Complete) continue;
                    C3NationUnitIndex definition = definitions[index];
                    if (!definition.IsResolved || definition.BlobArrayIndex >= Catalog.Value.NationUnits.Length ||
                        !DecideJob.ScansWhenIdle(policies[index].Flags, ref Catalog.Value.DefinitionAt(definition.BlobArrayIndex)))
                        continue;
                    bool pending = false;
                    foreach (C3OrderRequest request in requests[index])
                        pending |= request.Kind == C3OrderRequestKind.Apply;
                    if (pending) continue;
                    uint seed = randoms[index].Seed;
                    schedule.NextTick = Tick + 1 + seed % IdleScanPeriodTicks(seed, ref Catalog.Value.DefinitionAt(definition.BlobArrayIndex));
                    schedules[index] = schedule;
                    if (!entities.IsCreated) entities = chunk.GetNativeArray(Entities);
                    Armed.AddNoResize(new ArmedScan(unfilteredChunkIndex, index, entities[index], schedule.NextTick));
                }
            }
        }

        [BurstCompile]
        private struct EnqueueArmedScansJob : IJob
        {
            public NativeList<ArmedScan> Armed;
            public C3CombatDueQueue Scheduled;

            public void Execute()
            {
                Armed.Sort();
                for (int index = 0; index < Armed.Length; index++)
                {
                    ArmedScan scan = Armed[index];
                    Scheduled.Enqueue(scan.Entity, scan.DueTick);
                }
            }
        }

        private enum ScheduleKind : byte
        {
            None,
            Turn,
            Release,
            Decision
        }

        private struct ScheduleAction
        {
            public ScheduleKind Kind;
            public ulong Due;
        }

        private partial struct DecideJob
        {
            private static readonly ProfilerMarker ValidateTargetsMarker = new("C3.Combat.ValidateTargets");
            [ReadOnly] public NativeArray<Entity> Due;
            [ReadOnly] public NativeArray<bool> DueScheduled;
            [NativeDisableParallelForRestriction] public NativeList<Entity> Processed;
            [NativeDisableParallelForRestriction] public NativeList<bool> ProcessedScheduled;
            public ulong Tick;
            public Entity Outbox;
            public C3SimulationClock Clock;
            [ReadOnly] public C3UnitSpatialTargetCells TargetCells;
            [ReadOnly] public C3UnitSpatialTargetCells HullCells;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> NavigationMap;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;
            [ReadOnly] public NativeParallelHashMap<int2, C3UnitSpatialIndex.C3UnitSpatialTargetOwners> TargetCellOwners;
            public TargetSearch TargetSearch;
            [NativeDisableParallelForRestriction] public BufferLookup<C3OrderRequest> OrderRequests;
            [NativeDisableParallelForRestriction] public BufferLookup<C3ActivityRequest> ActivityRequests;
            [NativeDisableParallelForRestriction] public BufferLookup<C3NavigationRequest> NavigationRequests;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatDecisionQueued> QueuedDecisions;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatDecisionSchedule> DecisionSchedules;
            [ReadOnly] public ComponentLookup<C3CombatPolicy> Policies;
            [ReadOnly] public ComponentLookup<C3CombatRandom> Randoms;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatReplication> CombatReplication;
            [ReadOnly] public BufferLookup<C3UnitOrder> OrdersByEntity;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatRuntime> Runtimes;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<C3NavigationGoal> Navigation;
            [ReadOnly] public ComponentLookup<C3NavigationCompletion> NavigationCompletions;
            [ReadOnly] public ComponentLookup<C3NavigationWaypointCursor> WaypointCursors;
            [ReadOnly] public BufferLookup<C3NavigationWaypoint> Waypoints;
            public bool Multiplayer;
            [ReadOnly] public ComponentLookup<C3StaticAttacker> StaticAttackers;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> ConstructionSites;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<C3UnitAttackCooldown> Cooldowns;
            [ReadOnly] public ComponentLookup<C3UnitCollisionBody> CollisionBodies;
            [ReadOnly] public ComponentLookup<C3UnitLocomotion> LocomotionByEntity;
            [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;
            [ReadOnly] public ComponentLookup<C3UnitOrderRevision> OrderRevisions;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [NativeDisableParallelForRestriction] public C3CombatDueQueue Scheduled;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatTurnQueued> TurnQueued;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatReleaseQueued> ReleaseQueued;
            [NativeDisableParallelForRestriction] public BufferLookup<C3CombatTurnWork> TurnWork;
            [NativeDisableParallelForRestriction] public BufferLookup<C3CombatReleaseWork> ReleaseWork;
            [NativeDisableParallelForRestriction] public NativeList<ScheduleAction> Actions;
            [NativeDisableParallelForRestriction] public NativeList<C3SquadSystem.SquadAggression> Aggressions;
            [ReadOnly] public NativeParallelHashMap<GivenUpPair, FailedApproach> FailedApproaches;
            public bool AnyGivenUp;
            public NativeQueue<FailedApproach>.ParallelWriter Failures;
            [ReadOnly] public ComponentLookup<C3SquadRuntime> SquadRuntimes;
            [ReadOnly] public NativeHashMap<ulong, C3SquadSystem.SquadStatus> Squads;
            [ReadOnly] public NativeParallelMultiHashMap<ulong, Entity> SquadAttackers;

            // The first occurrence of a queued unit takes the work, as before;
            // duplicates in the due list are dropped here so the parallel pass
            // sees every unit at most once.
            public void Prepare(EntityQueryMask candidates)
            {
                for (int index = 0; index < Due.Length; index++)
                {
                    Entity entity = Due[index];
                    if (!Life.HasComponent(entity) || !candidates.MatchesIgnoreFilter(entity) || !Life[entity].IsAlive)
                    {
                        // Draining consumed this work even when a corridor temporarily excludes the unit.
                        if (QueuedDecisions.HasComponent(entity)) QueuedDecisions.SetComponentEnabled(entity, false);
                        continue;
                    }
                    if (!QueuedDecisions.IsComponentEnabled(entity)) continue;
                    QueuedDecisions.SetComponentEnabled(entity, false);
                    Processed.Add(entity);
                    ProcessedScheduled.Add(DueScheduled[index]);
                }
                Actions.ResizeUninitialized(Processed.Length);
                Aggressions.Clear();
                Aggressions.Resize(Processed.Length, NativeArrayOptions.ClearMemory);
            }

            public void DecideAt(int index)
            {
                Entity entity = Processed[index];
                Decide(new C3CombatEntity(Identities[entity].Id.Value, entity), Tick, ProcessedScheduled[index],
                    index, ref Catalog.Value);
                Actions[index] = ScheduleNext(entity, ref Catalog.Value);
            }

            public void ScheduleAll()
            {
                for (int index = 0; index < Processed.Length; index++)
                {
                    Entity entity = Processed[index];
                    ScheduleAction action = Actions[index];
                    if (action.Kind == ScheduleKind.Turn) TurnWork[Outbox].Add(new C3CombatTurnWork { Entity = entity });
                    else if (action.Kind == ScheduleKind.Release) ReleaseWork[Outbox].Add(new C3CombatReleaseWork { Entity = entity });
                    else if (action.Kind == ScheduleKind.Decision) Scheduled.Enqueue(entity, action.Due);
                }
            }

            private ScheduleAction ScheduleNext(Entity entity, ref C3NationUnitCatalogBlob catalog)
            {
                if (!OrdersByEntity.HasBuffer(entity))
                {
                    return default;
                }

                C3CombatRuntime runtime = Runtimes[entity];
                if (runtime.Phase == C3CombatPhase.Turning)
                {
                    if (TurnQueued.HasComponent(entity) && !TurnQueued.IsComponentEnabled(entity))
                    {
                        TurnQueued.SetComponentEnabled(entity, true);
                        return new ScheduleAction { Kind = ScheduleKind.Turn };
                    }
                    return default;
                }

                if (runtime.Phase == C3CombatPhase.WindingUp ||
                    (runtime.Phase == C3CombatPhase.Recovering &&
                     runtime.AnimationSequenceComplete == 0))
                {
                    if (ReleaseQueued.HasComponent(entity) && !ReleaseQueued.IsComponentEnabled(entity))
                    {
                        ReleaseQueued.SetComponentEnabled(entity, true);
                        return new ScheduleAction { Kind = ScheduleKind.Release };
                    }
                    return default;
                }

                DynamicBuffer<C3UnitOrder> orders = OrdersByEntity[entity];
                if (orders.Length == 0)
                {
                    // An idle unit keeps scanning, unless the attack order of
                    // a target it just found is waiting to be applied.
                    if (!ScansWhenIdle(entity, ref catalog) || Unfinished(entity) || HasPendingOrder(entity))
                    {
                        return default;
                    }

                    C3CombatDecisionSchedule idle = DecisionSchedules[entity];
                    idle.NextTick = Tick + IdleScanPeriodTicks(Randoms[entity].Seed, ref Definition(entity, ref catalog));
                    DecisionSchedules[entity] = idle;
                    QueuedDecisions.SetComponentEnabled(entity, false);
                    return new ScheduleAction { Kind = ScheduleKind.Decision, Due = idle.NextTick };
                }

                C3UnitOrder head = orders[0];
                if (SmartMove(entity, head, ref catalog))
                {
                    if (!ScansWhenIdle(entity, ref catalog) || HasPendingOrder(entity)) return default;
                    return new ScheduleAction { Kind = ScheduleKind.Decision, Due = DecisionSchedules[entity].NextTick };
                }
                if (head.Kind != C3UnitOrderKind.Attack &&
                    head.Kind != C3UnitOrderKind.AttackPoint &&
                    head.Kind != C3UnitOrderKind.Guard &&
                    head.Kind != C3UnitOrderKind.Patrol &&
                    (head.Kind != C3UnitOrderKind.Move ||
                     (head.Flags & C3UnitOrderFlags.AttackMove) == 0))
                {
                    return default;
                }

                C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
                // A reloading unit also rechecks its target's range before
                // the pause ends.
                ulong due = runtime.Phase == C3CombatPhase.Recovering
                    ? math.min(Cooldowns[entity].ReadyTick, schedule.NextTick)
                    : schedule.NextTick;
                if (due <= Tick)
                {
                    due = Tick + 1;
                }
                schedule.NextTick = due;
                DecisionSchedules[entity] = schedule;
                QueuedDecisions.SetComponentEnabled(entity, false);
                return new ScheduleAction { Kind = ScheduleKind.Decision, Due = due };
            }

            private void Decide(
                C3CombatEntity attacker,
                ulong tick,
                bool scheduled,
                int index,
                ref C3NationUnitCatalogBlob catalog)
            {
                Entity entity = attacker.Entity;
                DynamicBuffer<C3UnitOrder> orders = OrdersByEntity[entity];
                // A building fights only once it is complete.
                if (Unfinished(entity))
                {
                    if (orders.Length != 0) ClearOrder(entity);
                    if (Runtimes[entity].Phase != C3CombatPhase.Idle) SetIdle(entity, Runtimes[entity]);
                    return;
                }

                if (orders.Length == 0)
                {
                    // Cancellation deliberately clears the active ACL sequence but
                    // retains the original's actor-frame credit for the next attack. A
                    // scheduled idle scan leaves an idle unit untouched.
                    if (!scheduled)
                    {
                        SetIdle(entity, Runtimes[entity]);
                    }

                    AcquireIdleTarget(attacker, index, ref catalog);
                    return;
                }

                C3UnitOrder head = orders[0];
                if (SmartMove(entity, head, ref catalog))
                {
                    SearchEnemyInFront(entity, tick, ref catalog);
                    return;
                }
                if (head.Kind == C3UnitOrderKind.Guard)
                {
                    DecideGuard(attacker, head, index, ref catalog);
                    return;
                }

                if (head.Kind == C3UnitOrderKind.Patrol || head.Kind == C3UnitOrderKind.Move &&
                    (head.Flags & C3UnitOrderFlags.AttackMove) != 0)
                {
                    // Past the search its order starts with, an attack-move
                    // searches on the unit's own staggered scan phase, so a
                    // front that comes into reach at once does not pick its
                    // targets in one tick, before any attacker counts.
                    uint moveSeed = Randoms[entity].Seed;
                    ulong period = IdleScanPeriodTicks(moveSeed);
                    C3CombatDecisionSchedule moveSchedule = DecisionSchedules[entity];
                    moveSchedule.NextTick = tick + period - (tick + moveSeed) % period;
                    DecisionSchedules[entity] = moveSchedule;
                    C3CombatPolicyFlags movePolicy = Policies[entity].Flags;
                    if ((movePolicy & C3CombatPolicyFlags.AutoAcquire) == 0)
                    {
                        return;
                    }

                    ref C3GameplayDefinitionBlob moveDefinition = ref Definition(
                        entity,
                        ref catalog);
                    C3CombatEntity nearest = SearchVictim(attacker, index, MovingSearchRadius(entity,
                            moveDefinition.SearchRadius, MinimumAttackRadius(ref moveDefinition), ref catalog.Combat),
                        ref moveDefinition, ref catalog);
                    if (nearest.Entity != Entity.Null)
                    {
                        AutoAttack(entity,
                            nearest.Id);
                        // The attack decision this order queues must not
                        // wait for the next scan.
                        moveSchedule.NextTick = tick;
                        DecisionSchedules[entity] = moveSchedule;
                    }

                    return;
                }

                if (head.Kind != C3UnitOrderKind.Attack &&
                    head.Kind != C3UnitOrderKind.AttackPoint)
                {
                    return;
                }

                C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
                C3CombatRuntime runtime = Runtimes[entity];
                ulong chasedTarget = runtime.TargetEntityId;
                if (runtime.Phase == C3CombatPhase.WindingUp) return;
                if (runtime.Phase == C3CombatPhase.Recovering && runtime.AnimationSequenceComplete == 0)
                {
                    // A killing hit's clip plays out unless the original gives
                    // the next target beside the body at once, which cuts it.
                    if (head.Kind != C3UnitOrderKind.Attack || schedule.NextTick > tick) return;
                    ref C3GameplayDefinitionBlob tailDefinition = ref Definition(entity, ref catalog);
                    schedule.NextTick = tick + C3AuthoredTime.MillisecondsToAuthorityTicksCeiling(
                        tailDefinition.DecisionIntervalMilliseconds);
                    DecisionSchedules[entity] = schedule;
                    if (ResolveTarget(attacker, head, ref tailDefinition, ref catalog).Entity != Entity.Null ||
                        Retarget(attacker, head, runtime, ref tailDefinition, ref catalog).Entity == Entity.Null)
                        return;
                    schedule.NextTick = tick;
                }

                // The attack pause holds back only the next shot: a reloading
                // unit still chases a target out of range and steps back from
                // one too close.
                bool reloading = Cooldowns[entity].ReadyTick > tick;
                if (runtime.Phase == C3CombatPhase.Recovering)
                {
                    runtime.Phase = C3CombatPhase.Idle;
                    runtime.ReleaseState = C3CombatReleaseState.None;
                    runtime.StartTick = 0;
                    runtime.ReleaseTick = 0;
                    runtime.EndTick = 0;
                    runtime.AnimationReleaseReached = 0;
                    runtime.AnimationSequenceComplete = 1;
                    // A unit that keeps reloading in range stays Recovering
                    // (UpdateAttackPosition); anything else leaves it now.
                    if (!reloading)
                    {
                        Runtimes[entity] = runtime;
                        SetActivity(entity, C3UnitActivityKind.Idle);
                        MarkCombatReplication(entity, tick);
                    }
                }

                if (runtime.Phase == C3CombatPhase.Retreating)
                {
                    foreach (C3NavigationRequest request in NavigationRequests[entity])
                    {
                        if (request.Kind == C3NavigationRequestKind.CompleteGoal &&
                            request.Goal.Kind == C3NavigationGoalKind.AttackRetreat &&
                            request.Goal.Revision == Navigation[entity].Revision)
                        {
                            // The original returns failed moves to idle; only a
                            // reached step with progress can continue immediately.
                            bool progressed = request.Outcome == C3NavigationOutcome.Reached &&
                                math.distancesq(Transforms[entity].Position.xz, runtime.RetreatOrigin) >= 0.25f * 0.25f;
                            SetIdle(entity, runtime);
                            if (!progressed) return;
                            runtime = Runtimes[entity];
                            schedule.NextTick = tick;
                            break;
                        }
                    }
                }

                if (schedule.NextTick > tick)
                {
                    return;
                }

                ref C3GameplayDefinitionBlob definition = ref Definition(
                    entity,
                    ref catalog);
                if (definition.WeaponCount == 0)
                {
                    if (head.Kind == C3UnitOrderKind.AttackPoint)
                        CompleteHead(entity);
                    SetIdle(entity, runtime);
                    return;
                }

                bool healer = definition.IsHealer;

                schedule.NextTick = tick + C3AuthoredTime
                    .MillisecondsToAuthorityTicksCeiling(
                        definition.DecisionIntervalMilliseconds);
                DecisionSchedules[entity] = schedule;

                if (head.Kind == C3UnitOrderKind.AttackPoint)
                {
                    DecideAttackPoint(entity, head, tick, runtime, reloading, ref catalog);
                    return;
                }

                // Hold fire only stops new searches: the current target is
                // still fought.
                C3CombatPolicyFlags policy = Policies[entity].Flags;
                C3CombatEntity target = ResolveTarget(
                    attacker,
                    head,
                    ref definition,
                    ref catalog);
                if (target.Entity == Entity.Null && !healer)
                {
                    target = Retarget(attacker, head, runtime, ref definition, ref catalog);
                    if (target.Entity != Entity.Null)
                    {
                        // The next target takes an automatic order.
                        head.TargetEntityId = target.Id;
                        head.Flags = (head.Flags & ~(C3UnitOrderFlags.LockedTarget | C3UnitOrderFlags.Retaliation)) |
                            C3UnitOrderFlags.AutoAcquired;
                        UpdateAttackTarget(entity,
                            head.TargetEntityId,
                            head.Flags);
                    }
                }

                // A member of an aggressive squad whose own target is gone
                // takes a squad-mate's, as the original's idle search does
                // after the dead target's order ends.
                if (target.Entity == Entity.Null && !healer &&
                    (head.Flags & (C3UnitOrderFlags.LockedTarget | C3UnitOrderFlags.Retaliation)) == 0 &&
                    TryGetSquad(entity, out ulong squadId, out C3SquadSystem.SquadStatus squad) && squad.Aggressive)
                {
                    target = SquadTarget(entity, squadId, ref catalog);
                    Aggressions[index] = new C3SquadSystem.SquadAggression
                        { SquadId = squadId, Aggressive = target.Entity != Entity.Null };
                }

                if (target.Entity == Entity.Null)
                {
                    // An attack without a victim ends, as the original ends the
                    // dead target's order: the unit stops where its chase left
                    // it instead of walking on to the target's last point, and
                    // a patrol resumes its route.
                    CompleteAttack(entity, orders);
                    SetIdle(entity, runtime);
                    return;
                }

                ref C3GameplayDefinitionBlob targetDefinition = ref Definition(
                    target.Entity,
                    ref catalog);
                LocalTransform sourceTransform = Transforms[entity];
                LocalTransform targetTransform = Transforms[target.Entity];
                C3UnitActivity activity = Activities[entity];
                C3CombatRandom random = Randoms[entity];
                if (!C3CombatDefinitions.TrySelectWeapon(
                        ref definition,
                        ref targetDefinition,
                        C3CombatMath.HorizontalDistance(sourceTransform.Position, targetTransform.Position),
                        activity.Kind == C3UnitActivityKind.Idle,
                        random.Seed,
                        TargetSearch.ResearchOf(entity),
                        out byte weaponSlot,
                        out float distance,
                        out float maximumRange,
                        sourceTransform.Position.y - targetTransform.Position.y,
                        random.StandingSeconds,
                        preferLongRange: definition.Medium == C3ObjectMedium.Water &&
                            (head.Flags & C3UnitOrderFlags.PreferLongRange) != 0))
                {
                    // No weapon reaches the target.
                    CompleteAttack(entity, orders);
                    SetIdle(entity, runtime);
                    return;
                }

                ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(
                    ref definition,
                    weaponSlot);
                // The point the chase was planned to (the original's STP): a
                // new target's position, planned anew once the target moves
                // off it.
                float2 targetPosition = targetTransform.Position.xz;
                float2 chasePoint = chasedTarget == target.Id ? runtime.TargetPoint : targetPosition;
                if (distance > maximumRange && !FixedPosition(entity))
                {
                    float chaseDistance = math.distance(sourceTransform.Position.xz, targetPosition);
                    if (math.distance(chasePoint, targetPosition) > ChasePointTolerance(chaseDistance))
                    {
                        if (OutOfLeash(orders, head, chaseDistance, ref definition, in Catalog.Value.Combat))
                        {
                            CompleteHead(entity);
                            SetIdle(entity, runtime);
                            return;
                        }
                        chasePoint = targetPosition;
                    }
                }

                UpdateAttackTarget(entity,
                    target.Id,
                    head.Flags);
                runtime.WeaponSlot = weaponSlot;
                runtime.TargetEntityId = target.Id;
                runtime.TargetPoint = chasePoint;
                runtime.OrderRevision = OrderRevisions[entity].Value;
                // Another target, the unit's own pick included, chooses its
                // spot afresh.
                if (runtime.ApproachTargetEntityId != target.Id)
                {
                    runtime.ApproachTargetEntityId = 0;
                    runtime.ApproachPoint = default;
                }

                UpdateAttackPosition(
                    entity,
                    runtime,
                    sourceTransform.Position.xz,
                    targetTransform.Position.xz,
                    distance,
                    ref weapon,
                    maximumRange,
                    policy,
                    tick,
                    reloading,
                    target.Entity,
                    head);
            }

            // The next target of an attack whose target is gone. A dead or
            // removed target: a soldier takes the nearest enemy within a scan
            // cell of the body, or within the retarget distance of it for an
            // ordered attack; artillery, buildings and ships take none. A
            // live target the unit may no longer attack (hidden, garrisoned,
            // no longer hostile): a unit that searches takes one for an
            // ordered attack only, within the retarget distance of the
            // target, or within reach of itself while holding ground. Under
            // hold fire it takes none.
            private C3CombatEntity Retarget(C3CombatEntity attacker, C3UnitOrder head, C3CombatRuntime runtime,
                ref C3GameplayDefinitionBlob definition, ref C3NationUnitCatalogBlob catalog)
            {
                if (head.TargetEntityId == 0 ||
                    (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0)
                    return default;
                Entity entity = attacker.Entity;
                bool known = EntitiesById.TryGetValue(head.TargetEntityId, out Entity gone) && Transforms.HasComponent(gone);
                bool locked = (head.Flags & C3UnitOrderFlags.LockedTarget) != 0;
                if (!known || !Life.HasComponent(gone) || !Life[gone].IsAlive)
                {
                    if ((definition.MaterialMask & 1 << catalog.Combat.BodyMaterial) == 0) return default;
                    float2 body;
                    if (known) body = Transforms[gone].Position.xz;
                    else if (runtime.TargetEntityId == head.TargetEntityId) body = runtime.TargetPoint;
                    else return default;
                    return Find(entity, body, locked ? catalog.Combat.VictimAtTargetRadius : ScanCellSize - 0.25f, 0f);
                }

                if (!locked || !ScansWhenIdle(entity, ref catalog)) return default;
                if ((Policies[entity].Flags & C3CombatPolicyFlags.HoldGround) != 0)
                    return Find(entity, Transforms[entity].Position.xz, math.min(definition.SearchRadius,
                        MaximumWeaponRadius(ref definition, TargetSearch.ResearchOf(entity))), 0f);
                return Find(entity, Transforms[gone].Position.xz, catalog.Combat.VictimAtTargetRadius, 0f);
            }

            // The original's idle search: a unit without orders that may search
            // for enemies (bsearchenemy: AutoAcquire and not Peace) takes the
            // nearest target it can kill within its search radius; holding
            // ground (bstandground) limits the search to its maximum attack
            // range, so it never chases. Finding nobody, a unit whose weapons
            // all keep a minimum range steps back from an enemy inside it.
            private void AcquireIdleTarget(C3CombatEntity attacker, int index, ref C3NationUnitCatalogBlob catalog)
            {
                Entity entity = attacker.Entity;
                // The activity this decision leaves: SetIdle only queues it.
                if (!ScansWhenIdle(entity, ref catalog) ||
                    PendingActivity(entity) != C3UnitActivityKind.Idle)
                {
                    return;
                }

                ref C3GameplayDefinitionBlob definition = ref Definition(entity, ref catalog);
                float radius = definition.SearchRadius;
                if (FixedPosition(entity))
                {
                    radius = math.min(radius, MaximumAttackRange(ref definition, Randoms[entity].Seed,
                        TargetSearch.ResearchOf(entity), Randoms[entity].StandingSeconds) +
                        FixedPositionSearchMargin);
                }

                if (radius > 3.5f) radius += math.max(Transforms[entity].Position.y, 0f) * 2f;
                C3CombatEntity target = SearchVictim(attacker, index, radius, ref definition, ref catalog,
                    out C3CombatEntity tooClose);
                if (target.Entity == Entity.Null) target = CloseEnemy(entity, tooClose, ref definition, ref catalog);
                if (target.Entity == Entity.Null)
                {
                    return;
                }

                AutoAttack(entity, target.Id);
                // The attack decision this order queues must not wait for the
                // next scan.
                C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
                schedule.NextTick = Tick;
                DecisionSchedules[entity] = schedule;
            }

            // The nearest enemy inside the minimum range of every weapon, found
            // by the main scan. The attack decision then steps back from it
            // before it fires. A unit that has stood still only briefly stays
            // (standtime = 0 or above the run-away delay); the original also
            // lets every human player at normal or easier difficulty step
            // back at once, which has no counterpart here.
            private C3CombatEntity CloseEnemy(Entity entity, C3CombatEntity enemy,
                ref C3GameplayDefinitionBlob definition, ref C3NationUnitCatalogBlob catalog)
            {
                float standing = Randoms[entity].RetreatStandingSeconds;
                if (enemy.Entity == Entity.Null || MinimumAttackRadius(ref definition) <= 0f || FixedPosition(entity) ||
                    standing > 0f && standing <= catalog.Combat.RunAwayDelaySeconds) return default;
                // Only a target a weapon is chosen for leads to a retreat.
                LocalTransform source = Transforms[entity];
                LocalTransform target = Transforms[enemy.Entity];
                C3CombatRandom random = Randoms[entity];
                return C3CombatDefinitions.TrySelectWeapon(ref definition, ref Definition(enemy.Entity, ref catalog),
                    C3CombatMath.HorizontalDistance(source.Position, target.Position), true, random.Seed,
                    TargetSearch.ResearchOf(entity), out _, out _, out _, source.Position.y - target.Position.y,
                    random.StandingSeconds)
                    ? enemy
                    : default;
            }

            private bool SmartMove(Entity entity, C3UnitOrder head, ref C3NationUnitCatalogBlob catalog) =>
                head.Kind == C3UnitOrderKind.Move && head.Flags == C3UnitOrderFlags.None &&
                !Multiplayer && Definition(entity, ref catalog).Medium != C3ObjectMedium.Water;

            private void SearchEnemyInFront(Entity entity, ulong tick, ref C3NationUnitCatalogBlob catalog)
            {
                C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
                if (schedule.NextTick > tick) return;
                uint seed = Randoms[entity].Seed;
                // The original revisits the search timer on its state machine's
                // progress steps, even when that step skips smart search. Round
                // to that clock before converting to authority ticks.
                ulong progressMilliseconds = (ulong)math.max(1, Definition(entity, ref catalog).DecisionIntervalMilliseconds);
                ulong progress = tick * 1000 / (32 * progressMilliseconds);
                ulong delaySteps = (ulong)math.ceil((300f + 150f * C3CombatMath.UnitFraction(seed)) / progressMilliseconds);
                schedule.NextTick = ((progress + delaySteps) * progressMilliseconds * 32 + 999) / 1000;
                DecisionSchedules[entity] = schedule;
                if (!ScansWhenIdle(entity, ref catalog) || !Navigation.HasComponent(entity) ||
                    !Navigation.IsComponentEnabled(entity) || !Waypoints.HasBuffer(entity) ||
                    !WaypointCursors.HasComponent(entity)) return;

                // The original gates smart search by every third state-machine
                // progress, in addition to the usual staggered search timer.
                if ((progress + seed % 32) % 3 != 0) return;
                DynamicBuffer<C3NavigationWaypoint> path = Waypoints[entity];
                int cursor = WaypointCursors[entity].Index;
                if (cursor >= path.Length) return;

                ref C3GameplayDefinitionBlob definition = ref Definition(entity, ref catalog);
                float minimum = MinimumAttackRadius(ref definition);
                float height = math.max(Transforms[entity].Position.y, 0f);
                bool healer = definition.IsHealer;
                if (healer) return;
                C3CombatEntity target = default;
                // DoSearchVictim first tries the melee contact ring, then
                // SearchVictimOnProgress. This bypasses the squad contact gate.
                ref C3CombatRules rules = ref catalog.Combat;
                if (minimum < rules.MeleeAttackRadius)
                {
                    float contact = minimum + 0.375f;
                    if (contact > rules.MeleeAttackRadius) contact += height * 2f;
                    target = Find(entity, Transforms[entity].Position.xz, contact, minimum, strictRadius: true);
                }
                if (target.Entity == Entity.Null)
                {
                    float radius = definition.SearchRadius;
                    if (minimum > rules.MeleeAttackRadius) radius += height * 2f;
                    target = Find(entity, Transforms[entity].Position.xz, MovingSearchRadius(entity, radius, minimum, ref rules),
                        minimum, strictRadius: true);
                }
                if (target.Entity == Entity.Null) return;

                float2 position = Transforms[entity].Position.xz;
                float2 direction = path[cursor].Position - position;
                float2 enemy = Transforms[target.Entity].Position.xz - position;
                // DoSearchVictim selects first, then checks the current track
                // point's strict 30-degree cone, rather than filtering the scan.
                if (math.dot(math.normalizesafe(direction), math.normalizesafe(enemy)) <= math.cos(math.radians(30f))) return;
                AutoAttack(entity, target.Id);
                schedule.NextTick = tick;
                DecisionSchedules[entity] = schedule;
            }

            // A squad member that finds a victim while its squad stands makes
            // the squad aggressive. A moving squad only looks within weapon
            // range and attacks on a later scan. An aggressive member that finds
            // nobody takes the nearest target among its squad's attack orders,
            // and with none left the aggression ends.
            private C3CombatEntity SearchVictim(
                C3CombatEntity attacker,
                int index,
                float radius,
                ref C3GameplayDefinitionBlob definition,
                ref C3NationUnitCatalogBlob catalog) =>
                SearchVictim(attacker, index, radius, ref definition, ref catalog, out _);

            private C3CombatEntity SearchVictim(
                C3CombatEntity attacker,
                int index,
                float radius,
                ref C3GameplayDefinitionBlob definition,
                ref C3NationUnitCatalogBlob catalog,
                out C3CombatEntity tooClose)
            {
                Entity entity = attacker.Entity;
                float2 position = Transforms[entity].Position.xz;
                float minimumRadius = MinimumAttackRadius(ref definition);
                tooClose = default;
                if (!TryGetSquad(entity, out ulong squadId, out C3SquadSystem.SquadStatus squad))
                    return Find(entity, position, radius, minimumRadius, out tooClose);
                if (!squad.Aggressive)
                {
                    C3CombatEntity found = squad.Moving
                        ? Find(entity, position, MovingSearchRadius(entity,
                            MaximumWeaponRadius(ref definition, TargetSearch.ResearchOf(entity)), minimumRadius,
                            ref catalog.Combat, scanCellsAtAnyRadius: true), 0f)
                        : Find(entity, position, radius, minimumRadius, out tooClose);
                    if (found.Entity != Entity.Null)
                        Aggressions[index] = new C3SquadSystem.SquadAggression { SquadId = squadId, Aggressive = true };
                    return squad.Moving ? default : found;
                }

                C3CombatEntity target = Find(entity, position, radius, minimumRadius, out tooClose);
                if (target.Entity == Entity.Null) target = SquadTarget(entity, squadId, ref catalog);
                // A member that attacks keeps the squad aggressive against a
                // mate's request in the same wave to end it.
                Aggressions[index] = new C3SquadSystem.SquadAggression
                    { SquadId = squadId, Aggressive = target.Entity != Entity.Null };
                return target;
            }

            // A shooter on the move, standing for no longer than the
            // original's quarter second, searches up to the attack radius
            // dispersion short, by its own fraction, as it fires short of its
            // range; a melee searcher keeps the whole radius, and so does a
            // wider search, which samples cells at long range, unless it scans
            // every cell as a marching squad's does.
            private float MovingSearchRadius(Entity entity, float radius, float minimumRadius, ref C3CombatRules rules,
                bool scanCellsAtAnyRadius = false) =>
                minimumRadius >= rules.MeleeAttackRadius && Randoms[entity].StandingSeconds <= 0.25f &&
                (scanCellsAtAnyRadius || (int)math.floor(radius / ScanCellSize) + 1 <= MaximumScanCellRadius)
                    ? radius - rules.AttackRadiusDispersion * C3CombatMath.UnitFraction(Randoms[entity].Seed)
                    : radius;

            private C3CombatEntity Find(Entity entity, float2 position, float radius, float minimumRadius,
                bool strictRadius = false) =>
                Find(entity, position, radius, minimumRadius, out _, strictRadius);

            private C3CombatEntity Find(Entity entity, float2 position, float radius, float minimumRadius,
                out C3CombatEntity tooClose, bool strictRadius = false)
            {
                using (ValidateTargetsMarker.Auto())
                    return FindSpatialTarget(in TargetSearch, entity, TargetCells, HullCells, TargetCellOwners, position, radius,
                        minimumRadius, out tooClose, inWeaponRange: FixedPosition(entity), strictRadius: strictRadius,
                        givenUp: AnyGivenUp ? FailedApproaches : default);
            }

            private bool TryGetSquad(Entity entity, out ulong squadId, out C3SquadSystem.SquadStatus squad)
            {
                squadId = SquadRuntimes.HasComponent(entity) ? SquadRuntimes[entity].SquadId : 0;
                squad = default;
                return squadId != 0 && Squads.TryGetValue(squadId, out squad);
            }

            // The target of the nearest attack order among the squad's
            // non-healers.
            private C3CombatEntity SquadTarget(Entity entity, ulong squadId, ref C3NationUnitCatalogBlob catalog)
            {
                float2 position = Transforms[entity].Position.xz;
                float nearest = float.MaxValue;
                C3CombatEntity best = default;
                if (!SquadAttackers.TryGetFirstValue(squadId, out Entity member, out var iterator)) return best;
                do
                {
                    if (!OrdersByEntity.HasBuffer(member) || !DefinitionIndices.HasComponent(member)) continue;
                    DynamicBuffer<C3UnitOrder> orders = OrdersByEntity[member];
                    if (orders.Length == 0 || orders[0].Kind != C3UnitOrderKind.Attack ||
                        Definition(member, ref catalog).IsHealer ||
                        !EntitiesById.TryGetValue(orders[0].TargetEntityId, out Entity target) ||
                        !Life.HasComponent(target) || !Life[target].IsAlive ||
                        AnyGivenUp && TargetSearch.StillGivenUp(in FailedApproaches, entity, target,
                            ref Definition(entity, ref catalog), ref catalog)) continue;
                    float distance = math.distancesq(position, Transforms[target].Position.xz);
                    if (distance >= nearest) continue;
                    nearest = distance;
                    best = new C3CombatEntity(orders[0].TargetEntityId, target);
                } while (SquadAttackers.TryGetNextValue(out member, ref iterator));
                return best;
            }

            // When a chased target has moved off the chase point, a unit gives
            // the target up instead of planning a new chase if it was not
            // ordered to lock the target and the target is beyond its search
            // radius (a melee guard's: 1.5 x its search limit). An aggressive
            // squad's member too: the original reads its squad's aggression
            // there but drops the order anyway, and its next scan finds a
            // target again.
            private static bool OutOfLeash(
                DynamicBuffer<C3UnitOrder> orders,
                C3UnitOrder head,
                float distance,
                ref C3GameplayDefinitionBlob definition,
                in C3CombatRules rules)
            {
                if ((head.Flags & C3UnitOrderFlags.LockedTarget) != 0) return false;
                float leash = definition.SearchRadius;
                if (MinimumAttackRadius(ref definition) < rules.MeleeAttackRadius &&
                    orders.Length > 1 && orders[1].Kind == C3UnitOrderKind.Guard)
                    leash = math.min(leash, rules.MeleeGuardSearchRadius * 1.5f);
                return distance > leash;
            }

            // How far a chased target moves off the chase point before the
            // chase is planned anew.
            private static float ChasePointTolerance(float distance) => math.min(4f,
                distance > 10f ? distance / 5f :
                distance > 5f ? distance / 4f :
                distance > 3f ? distance / 7f :
                0.5f);

            private const float FixedPositionSearchMargin = 2f;

            // A unit that never walks to a target: a static attacker, or one
            // holding ground.
            private bool FixedPosition(Entity entity) =>
                StaticAttackers.HasComponent(entity) ||
                (Policies[entity].Flags & C3CombatPolicyFlags.HoldGround) != 0;

            private bool Unfinished(Entity entity) =>
                ConstructionSites.HasComponent(entity) &&
                ConstructionSites[entity].Status != C3ConstructionStatus.Complete;

            private C3UnitActivityKind PendingActivity(Entity entity)
            {
                if (ActivityRequests.HasBuffer(entity))
                {
                    DynamicBuffer<C3ActivityRequest> requests = ActivityRequests[entity];
                    if (requests.Length != 0) return requests[requests.Length - 1].Kind;
                }

                return Activities[entity].Kind;
            }

            private bool ScansWhenIdle(Entity entity, ref C3NationUnitCatalogBlob catalog) =>
                ScansWhenIdle(Policies[entity].Flags, ref Definition(entity, ref catalog));

            internal static bool ScansWhenIdle(C3CombatPolicyFlags policy, ref C3GameplayDefinitionBlob definition) =>
                (policy & C3CombatPolicyFlags.AutoAcquire) != 0 &&
                (policy & C3CombatPolicyFlags.Peace) == 0 &&
                definition.WeaponCount != 0;

            private bool HasPendingOrder(Entity entity)
            {
                if (!OrderRequests.HasBuffer(entity)) return false;
                foreach (C3OrderRequest request in OrderRequests[entity])
                    if (request.Kind == C3OrderRequestKind.Apply) return true;
                return false;
            }

            private static float MaximumAttackRange(ref C3GameplayDefinitionBlob definition, uint seed,
                in C3DefinitionResearch research, float standingSeconds)
            {
                float range = 0f;
                for (byte index = 0; index < definition.WeaponCount; index++)
                {
                    ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAtPhysical(ref definition, index);
                    range = math.max(range, C3CombatDefinitions.EffectiveMaximumRange(
                        ref weapon.Definition.Value, true, seed, research.Weapon(weapon.SourceSlot).RangeFactor,
                        artillery: (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0,
                        standingSeconds: standingSeconds,
                        building: (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0));
                }
                return range;
            }

            private void UpdateAttackPosition(
                Entity entity,
                C3CombatRuntime runtime,
                float2 sourcePoint,
                float2 targetPoint,
                float distance,
                ref C3WeaponMountBlob weapon,
                float maximumRange,
                C3CombatPolicyFlags policy,
                ulong tick,
                bool reloading,
                Entity target,
                C3UnitOrder head)
            {
                bool isStatic = StaticAttackers.HasComponent(entity);
                if (distance > maximumRange)
                {
                    if (isStatic ||
                        (policy & C3CombatPolicyFlags.HoldGround) != 0)
                    {
                        // A unit that cannot walk to its target drops the
                        // order, whoever gave it, and scans again; a building
                        // clears all its orders.
                        DropUnreachable(entity, isStatic);
                        SetIdle(entity, runtime);
                        return;
                    }

                    float2 destination = targetPoint;
                    float range = weapon.Definition.Value.MaximumRange *
                        TargetSearch.ResearchOf(entity).Weapon(weapon.SourceSlot).RangeFactor;
                    bool crossMedium = target != Entity.Null &&
                        Definition(entity, ref Catalog.Value).Medium == C3ObjectMedium.Water !=
                        (Definition(target, ref Catalog.Value).Medium == C3ObjectMedium.Water);
                    // FindSTP's `allow`: across media or for artillery the spot
                    // must be in weapon range; otherwise it may lie up to six
                    // beyond it.
                    bool allow = crossMedium ||
                        (Definition(entity, ref Catalog.Value).Capabilities & C3GameplayCapabilityFlags.Artillery) != 0;
                    // The spot a building is approached from is chosen once
                    // per target and kept until a new order, whatever the
                    // attacker does meanwhile and even where something put
                    // up or pulled down later blocks it, cuts it off or opens
                    // a nearer one.
                    bool building = target != Entity.Null &&
                        (Definition(target, ref Catalog.Value).Capabilities & C3GameplayCapabilityFlags.Building) != 0;
                    bool chosen = building && runtime.ApproachTargetEntityId != 0 &&
                        runtime.ApproachTargetEntityId == runtime.TargetEntityId;
                    if (chosen) destination = runtime.ApproachPoint;
                    // A melee attacker too: its path straight at a target in
                    // another region fails, and it would plan it again at
                    // every decision, running in place.
                    // A target whose ground is in no region (a building or a
                    // wall stands on blocked cells, a unit may stand on them)
                    // counts as elsewhere: the attacker walks to the builder
                    // point of a building nearest to itself in its own
                    // region, else to the nearest spot of its region by the
                    // target.
                    if (!chosen && target != Entity.Null && NavigationMap.IsCreated &&
                        (crossMedium || !TargetInOwnRegion(sourcePoint, targetPoint)))
                    {
                        if (!TryBuilderPoint(entity, target, sourcePoint, targetPoint, out destination) &&
                            !TryAttackPosition(entity, sourcePoint, targetPoint, allow ? range : math.floor(range) + 6f,
                                out destination))
                        {
                            if (Automatic(head)) RememberGivenUp(entity, target);
                            DropUnreachable(entity, false);
                            SetIdle(entity, runtime);
                            return;
                        }
                        chosen = true;
                        if (building)
                        {
                            runtime.ApproachTargetEntityId = runtime.TargetEntityId;
                            runtime.ApproachPoint = destination;
                            C3CombatRuntime chosenRuntime = Runtimes[entity];
                            chosenRuntime.ApproachTargetEntityId = runtime.ApproachTargetEntityId;
                            chosenRuntime.ApproachPoint = destination;
                            Runtimes[entity] = chosenRuntime;
                        }
                    }

                    if (chosen)
                    {
                        // Where it can get no closer, it stands and keeps
                        // an ordered target, in case the target comes out.
                        if (math.distancesq(sourcePoint, destination) <= ArrivalTolerance(entity) * ArrivalTolerance(entity))
                        {
                            if (GiveUpUnreachable(entity, runtime, target, head)) return;
                            if (Navigation.IsComponentEnabled(entity)) ClearGoal(entity);
                            if (runtime.Phase != C3CombatPhase.Idle) SetIdle(entity, runtime);
                            else if (PendingActivity(entity) != C3UnitActivityKind.Idle) SetActivity(entity, C3UnitActivityKind.Idle);
                            return;
                        }
                    }

                    // Its last approach to this same point found no way there
                    // (the target stands where no region holds it, or past
                    // a wall the regions miss): the unit stands where it is
                    // and keeps the order, planning again only once the point
                    // moves or a new order comes, never at every decision.
                    if (ApproachFailed(entity, runtime, destination))
                    {
                        if (GiveUpUnreachable(entity, runtime, target, head)) return;
                        if (PendingActivity(entity) != C3UnitActivityKind.Idle) SetActivity(entity, C3UnitActivityKind.Idle);
                        return;
                    }
                    SetNavigationGoal(
                        entity,
                        C3NavigationGoalKind.AttackApproach,
                        destination,
                        math.normalizesafe(
                            targetPoint - sourcePoint,
                            new float2(0f, 1f)));
                    runtime.Phase = C3CombatPhase.Approaching;
                    C3CombatReadyStance.Charge(ref runtime, ref weapon, ref Definition(entity, ref Catalog.Value).AnimationCycles,
                        Clock);
                    Runtimes[entity] = runtime;
                    MarkCombatReplication(entity, tick);
                    return;
                }

                if (distance < weapon.Definition.Value.MinimumRange)
                {
                    if (isStatic || (policy & C3CombatPolicyFlags.HoldGround) != 0)
                    {
                        DropUnreachable(entity, isStatic);
                        SetIdle(entity, runtime);
                        return;
                    }

                    float2 away = math.normalizesafe(
                        sourcePoint - targetPoint,
                        new float2(0f, 1f));
                    // Only a short positive standing time holds a shooter;
                    // moving shooters run away without an idle delay.
                    if (Navigation.IsComponentEnabled(entity) &&
                        Navigation[entity].Kind == C3NavigationGoalKind.AttackRetreat &&
                        PendingActivity(entity) is C3UnitActivityKind.Navigating or C3UnitActivityKind.Turning)
                    {
                        return;
                    }
                    float standingSeconds = Randoms[entity].RetreatStandingSeconds;
                    if (standingSeconds > 0f && standingSeconds <= Catalog.Value.Combat.RunAwayDelaySeconds)
                    {
                        ClearGoal(entity);
                        SetIdle(entity, runtime);
                        return;
                    }
                    float minimumRadius = MinimumAttackRadius(ref Definition(entity, ref Catalog.Value));
                    float retreatDistance = minimumRadius > 3.5f ? 3.5f :
                        math.clamp(minimumRadius - distance, 0.75f, 3.5f);
                    float2 destination = sourcePoint + away * retreatDistance;
                    if (Terrain.IsCreated)
                        destination = math.clamp(destination, -new float2(Terrain.Value.Width, Terrain.Value.Height) * 0.5f + 0.25f,
                            new float2(Terrain.Value.Width, Terrain.Value.Height) * 0.5f - 0.25f);
                    SetNavigationGoal(
                        entity,
                        C3NavigationGoalKind.AttackRetreat,
                        destination,
                        away);
                    runtime.Phase = C3CombatPhase.Retreating;
                    runtime.RetreatOrigin = sourcePoint;
                    Runtimes[entity] = runtime;
                    MarkCombatReplication(entity, tick);
                    return;
                }

                C3CombatRuntime stored = Runtimes[entity];
                bool continuingTurn = stored.Phase == C3CombatPhase.Turning && stored.AimTurnSpeedRadians > 0f &&
                    stored.OrderRevision == runtime.OrderRevision && stored.TargetEntityId == runtime.TargetEntityId &&
                    (runtime.TargetEntityId != 0 || math.all(stored.TargetPoint == runtime.TargetPoint));
                if (reloading && (isStatic || !continuingTurn && FacesTarget(entity, sourcePoint, targetPoint)))
                {
                    HoldReload(entity, runtime, distance, maximumRange, weapon.Definition.Value.MinimumRange, target, tick, isStatic);
                    return;
                }

                // A reloading unit turns to its target first; the turn ends
                // Recovering until the pause is over.
                if (!isStatic)
                {
                    ClearGoal(entity);
                }
                if (!continuingTurn) runtime.AimTurnSpeedRadians = 0f;
                runtime.Phase = C3CombatPhase.Turning;
                Runtimes[entity] = runtime;
                MarkCombatReplication(entity, tick);
                if (isStatic) SetActivity(entity, C3UnitActivityKind.Turning);
            }

            // Unlike the shared-region test, a target on ground no region
            // holds, a building's or a unit's, is not in the attacker's
            // region; an attacker on such ground counts every target as in
            // its region.
            private bool TargetInOwnRegion(float2 source, float2 centre)
            {
                C3NavigationTopologySnapshot topology = TargetSearch.Topology;
                if (!topology.IsCreated) return true;
                ref C3NavigationMapBlob map = ref NavigationMap.Value;
                int region = topology.RegionAt(ref map, new float3(source.x, 0, source.y));
                return region < 0 || topology.RegionAt(ref map, new float3(centre.x, 0, centre.y)) == region;
            }

            // The builder point of a building or wall piece nearest to the
            // attacker among those in its region. A wall piece's points are
            // its variation's, always there; a building's are its authored
            // ones, or else those computed for its kind the first time
            // builders were sent to one, and none before that.
            private bool TryBuilderPoint(Entity entity, Entity target, float2 source, float2 centre,
                out float2 destination)
            {
                destination = default;
                ref C3GameplayDefinitionBlob definition = ref Definition(target, ref Catalog.Value);
                if ((definition.Capabilities & C3GameplayCapabilityFlags.Building) == 0) return false;
                C3NavigationTopologySnapshot topology = TargetSearch.Topology;
                if (!topology.IsCreated) return false;
                ref C3NavigationMapBlob map = ref NavigationMap.Value;
                ref BlobArray<float2> points = ref definition.AuthoredBuilderPoints;
                int2 computed = default;
                int quarters = 0;
                if ((definition.Capabilities & C3GameplayCapabilityFlags.Wall) != 0)
                {
                    int sprite = TargetSearch.WallPieces.TryGetComponent(target, out C3WallPiece piece) ? piece.Sprite : -1;
                    if (sprite < 0 || sprite >= definition.WallBuilderPoints.Length) return false;
                    points = ref definition.WallBuilderPoints[sprite].Points;
                }
                else
                {
                    if (points.Length == 0 &&
                        !TargetSearch.ComputedBuilderPointRanges.TryGetValue(TargetSearch.DefinitionIndices[target].Value,
                            out computed))
                        return false;
                    if (TargetSearch.Turns.TryGetComponent(target, out C3BuildingTurn turn)) quarters = turn.Quarters;
                }
                int region = topology.RegionAt(ref map, new float3(source.x, 0, source.y));
                float nearest = float.MaxValue;
                bool found = false;
                int count = points.Length > 0 ? points.Length : computed.y;
                for (int index = 0; index < count; index++)
                {
                    float2 offset = points.Length > 0 ? points[index] : TargetSearch.ComputedBuilderPoints[computed.x + index];
                    float2 point = centre + C3BuildingTurn.Turn(offset, quarters);
                    if (topology.RegionAt(ref map, new float3(point.x, 0, point.y)) != region) continue;
                    float distance = math.distancesq(source, point);
                    if (distance >= nearest) continue;
                    nearest = distance;
                    destination = point;
                    found = true;
                }
                return found;
            }

            // An attacker across media, or a ranged one whose target is in
            // another region, approaches a point in its own region, and drops
            // the target if that region cannot reach it.
            private bool TryAttackPosition(Entity entity, float2 source, float2 target, float range,
                out float2 destination)
            {
                ref C3NavigationMapBlob map = ref NavigationMap.Value;
                C3NavigationTopologySnapshot topology = TargetSearch.Topology;
                C3NavigationTraversalProfile profile = Traversals.HasComponent(entity)
                    ? C3NavigationTraversalProfileResolver.Resolve(Traversals[entity].Kind)
                    : C3NavigationTraversalProfiles.Land;
                C3NavigationGoal current = Navigation[entity];
                destination = current.Destination;
                // Keep a valid approach so stationary targets do not repeat
                // the search, also once the unit has reached it.
                if (current.Kind == C3NavigationGoalKind.AttackApproach &&
                    math.distancesq(destination, target) <= range * range &&
                    C3NavigationMapQueries.TryWorldToCell(ref map, new float3(destination.x, 0, destination.y), out var previous) &&
                    !C3NavigationMapQueries.IsBlocked(ref map, DynamicTags, previous, profile) &&
                    topology.SameRegion(ref map, new float3(source.x, 0, source.y), new float3(destination.x, 0, destination.y)))
                    return true;

                C3NavigationMapQueries.TryWorldToCell(ref map, new float3(target.x, 0, target.y), out var centre);
                int radius = (int)math.ceil(range / map.CellSize);
                int region = topology.RegionAt(ref map, new float3(source.x, 0, source.y));
                float nearest = range * range;
                bool found = false;
                for (int row = math.max(0, centre.Row - radius); row <= math.min(map.Height - 1, centre.Row + radius); row++)
                    for (int column = math.max(0, centre.Column - radius); column <= math.min(map.Width - 1, centre.Column + radius); column++)
                    {
                        C3NavigationCell cell = new(column, row);
                        float3 point = C3NavigationMapQueries.CellToWorld(ref map, cell);
                        float distance = math.distancesq(point.xz, target);
                        if (distance > nearest ||
                            C3NavigationMapQueries.IsBlocked(ref map, DynamicTags, cell, profile) ||
                            region >= 0 && topology.RegionAt(ref map, point) != region) continue;
                        nearest = distance;
                        destination = point.xz;
                        found = true;
                    }
                return found;
            }

            // An order applied in the same tick replaces the unreachable one
            // and must survive it.
            private void DropUnreachable(Entity entity, bool isStatic)
            {
                if (HasPendingOrder(entity)) return;
                if (!isStatic) CompleteHead(entity);
                else if (OrderRequests.HasBuffer(entity))
                    OrderRequests[entity].Add(new C3OrderRequest { Kind = C3OrderRequestKind.Clear });
            }

            // Whether the unit already aims at the target as a turn would
            // leave it, give or take a small angle.
            private bool FacesTarget(Entity entity, float2 sourcePoint, float2 targetPoint)
            {
                float2 bearing = math.normalizesafe(targetPoint - sourcePoint, new float2(0f, 1f));
                float2 facing = C3CombatMath.Facing(Transforms[entity].Rotation, bearing);
                float2 direction = C3CombatAim.Facing(Definition(entity, ref Catalog.Value).ShotSides, facing, bearing);
                return C3UnitKinematics.WithinStationaryTurnTolerance(C3UnitKinematics.SignedTurnAngle(facing, direction),
                    LocomotionByEntity[entity].DirectionSnapCosineThreshold);
            }

            // In range while the pause runs: wait, and look again once a moving
            // target could have left the range.
            private void HoldReload(Entity entity, C3CombatRuntime runtime, float distance, float maximumRange,
                float minimumRange, Entity target, ulong tick, bool isStatic)
            {
                ulong ready = Cooldowns[entity].ReadyTick;
                C3CombatRuntime stored = Runtimes[entity];
                runtime.Phase = C3CombatPhase.Recovering;
                runtime.EndTick = ready;
                if (!isStatic && Navigation.IsComponentEnabled(entity)) ClearGoal(entity);
                if (stored.Phase != runtime.Phase || stored.EndTick != runtime.EndTick ||
                    stored.TargetEntityId != runtime.TargetEntityId || stored.WeaponSlot != runtime.WeaponSlot ||
                    math.any(stored.TargetPoint != runtime.TargetPoint))
                {
                    Runtimes[entity] = runtime;
                    MarkCombatReplication(entity, tick);
                }
                if (PendingActivity(entity) != C3UnitActivityKind.Idle) SetActivity(entity, C3UnitActivityKind.Idle);

                C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
                float speed = target != Entity.Null && LocomotionByEntity.HasComponent(target) &&
                    Navigation.HasComponent(target) && Navigation.IsComponentEnabled(target)
                        ? LocomotionByEntity[target].MoveSpeed
                        : 0f;
                float slack = math.max(math.min(maximumRange - distance, distance - minimumRange), 0f);
                // A target on the range edge has no slack; re-check on the next tick.
                ulong wait = speed > 0f
                    ? C3AuthoredTime.MillisecondsToAuthorityTicksCeiling((int)math.clamp(slack / speed * 1000f, 1f, 60000f))
                    : ready - tick;
                schedule.NextTick = math.max(schedule.NextTick, tick + wait);
                DecisionSchedules[entity] = schedule;
            }

            private void DecideGuard(
                C3CombatEntity guard,
                C3UnitOrder order,
                int index,
                ref C3NationUnitCatalogBlob catalog)
            {
                Entity entity = guard.Entity;
                if (!EntitiesById.TryGetValue(order.TargetEntityId,
                        out Entity protectedEntity) ||
                    !Life.HasComponent(protectedEntity) ||
                    !Life[protectedEntity].IsAlive)
                {
                    ClearOrder(entity);
                    return;
                }

                C3CombatPolicyFlags policy = Policies[entity].Flags;
                ref C3GameplayDefinitionBlob definition = ref Definition(
                    entity,
                    ref catalog);
                if ((policy & C3CombatPolicyFlags.AutoAcquire) != 0)
                {
                    // A melee guard searches no farther than its search limit.
                    float radius = MinimumAttackRadius(ref definition) <= catalog.Combat.MeleeAttackRadius
                        ? math.min(definition.SearchRadius, catalog.Combat.MeleeGuardSearchRadius)
                        : definition.SearchRadius;
                    C3CombatEntity nearest = SearchVictim(guard, index, radius, ref definition, ref catalog);
                    if (nearest.Entity != Entity.Null)
                    {
                        AutoAttack(entity,
                            nearest.Id);
                        return;
                    }
                }

                ComputeGuardFollow(
                    entity,
                    protectedEntity,
                    ref catalog,
                    in NavigationMap,
                    in DynamicTags,
                    in Transforms,
                    in DefinitionIndices,
                    in Traversals,
                    out float2 destination,
                    out float2 delta,
                    out float distance,
                    out float settle,
                    out float follow);

                if (distance > follow)
                {
                    SetNavigationGoal(
                        entity,
                        C3NavigationGoalKind.GuardFollow,
                        destination,
                        math.normalizesafe(delta, new float2(0f, 1f)));
                    SetActivity(entity,
                        C3UnitActivityKind.Navigating);
                }
                else if (distance <= settle ||
                    Navigation.IsComponentEnabled(entity) &&
                    Navigation[entity].Kind != C3NavigationGoalKind.GuardFollow)
                {
                    ClearGoal(entity);
                    SetActivity(entity,
                        C3UnitActivityKind.Idle);
                }
            }

            // A building's centre lies in its collision, so its guard keeps
            // to where the line from the centre to the guard leaves it;
            // between settle and follow the guard is left alone. A unit's
            // guard is never stopped: within follow it walks on to the point
            // beside the unit, though a chase it returns from ends.
            internal static void ComputeGuardFollow(
                Entity entity,
                Entity protectedEntity,
                ref C3NationUnitCatalogBlob catalog,
                in BlobAssetReference<C3NavigationMapBlob> navigationMap,
                in C3NavigationDynamicTags dynamicTags,
                in ComponentLookup<LocalTransform> transforms,
                in ComponentLookup<C3NationUnitIndex> definitions,
                in ComponentLookup<C3UnitNavigationTraversal> traversals,
                out float2 destination,
                out float2 delta,
                out float distance,
                out float settle,
                out float follow)
            {
                float2 position = transforms[entity].Position.xz;
                float2 protectedPosition = transforms[protectedEntity].Position.xz;
                delta = protectedPosition - position;
                C3NationUnitIndex protectedIndex = definitions[protectedEntity];
                bool isBuilding = protectedIndex.IsResolved &&
                    protectedIndex.BlobArrayIndex < catalog.NationUnits.Length &&
                    (catalog.DefinitionAt(protectedIndex.BlobArrayIndex).Capabilities &
                        C3GameplayCapabilityFlags.Building) != 0;
                if (isBuilding)
                {
                    C3NavigationTraversalProfile profile = traversals.HasComponent(entity)
                        ? C3NavigationTraversalProfileResolver.Resolve(traversals[entity].Kind)
                        : C3NavigationTraversalProfiles.Land;
                    if (navigationMap.IsCreated &&
                        C3NavigationMapQueries.TryWorldToCell(
                            ref navigationMap.Value,
                            new float3(protectedPosition.x, 0f, protectedPosition.y),
                            out C3NavigationCell centre) &&
                        C3NavigationMapQueries.IsBlocked(ref navigationMap.Value, dynamicTags, centre, profile))
                    {
                        destination = C3NavigationLineTrace.TraceFirstBlockedRun(
                            ref navigationMap.Value,
                            dynamicTags,
                            protectedPosition,
                            position,
                            profile).CollisionEnd;
                        settle = 1f;
                        follow = 1.5f;
                    }
                    else
                    {
                        destination = protectedPosition;
                        settle = 2f;
                        follow = 3f;
                    }

                    distance = math.distance(position, destination);
                }
                else
                {
                    destination = protectedPosition - 0.5f * math.normalizesafe(delta);
                    distance = math.length(delta);
                    settle = 0f;
                    follow = 1.5f;
                }
            }

            private void DecideAttackPoint(
                Entity entity,
                C3UnitOrder order,
                ulong tick,
                C3CombatRuntime runtime,
                bool reloading,
                ref C3NationUnitCatalogBlob catalog)
            {
                ref C3GameplayDefinitionBlob definition = ref Definition(entity, ref catalog);
                LocalTransform source = Transforms[entity];
                float distance = math.distance(source.Position.xz, order.Destination);
                if (!C3CombatDefinitions.TrySelectPointWeapon(
                        ref definition,
                        distance,
                        Activities[entity].Kind == C3UnitActivityKind.Idle,
                        Randoms[entity].Seed,
                        TargetSearch.ResearchOf(entity),
                        out byte weaponSlot,
                        out float maximumRange,
                        source.Position.y - (Terrain.IsCreated
                            ? C3CombatMath.SurfaceHeight(ref Terrain.Value, NavigationMap, order.Destination) : source.Position.y),
                        Randoms[entity].StandingSeconds))
                {
                    CompleteHead(entity);
                    SetIdle(entity, runtime);
                    return;
                }

                ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(ref definition, weaponSlot);
                runtime.TargetEntityId = 0;
                runtime.TargetPoint = order.Destination;
                runtime.WeaponSlot = weaponSlot;
                runtime.OrderRevision = OrderRevisions[entity].Value;
                UpdateAttackPosition(
                    entity,
                    runtime,
                    source.Position.xz,
                    order.Destination,
                    distance,
                    ref weapon,
                    maximumRange,
                    C3CombatPolicyFlags.None,
                    tick,
                    reloading,
                    Entity.Null,
                    order);
            }

            private void MarkCombatReplication(Entity entity, ulong tick)
            {
                if (!CombatReplication.HasComponent(entity))
                {
                    return;
                }

                CombatReplication.SetComponentEnabled(entity, true);
            }

            // The unit was already approaching this target, and its approach
            // goal to the same point ended unreachable.
            private bool ApproachFailed(Entity entity, C3CombatRuntime runtime, float2 destination)
            {
                C3CombatRuntime chase = Runtimes[entity];
                C3NavigationGoal last = Navigation[entity];
                if (chase.Phase != C3CombatPhase.Approaching || chase.TargetEntityId != runtime.TargetEntityId ||
                    Navigation.IsComponentEnabled(entity) || last.Kind != C3NavigationGoalKind.AttackApproach ||
                    !NavigationCompletions.TryGetComponent(entity, out C3NavigationCompletion completion) ||
                    completion.Revision != last.Revision || completion.Outcome != C3NavigationOutcome.Unreachable)
                    return false;
                float tolerance = ArrivalTolerance(entity);
                return math.distancesq(last.Destination, destination) <= tolerance * tolerance;
            }

            // A target the unit took up by itself and cannot reach gives way
            // to an enemy it can hit from where it stands, as the original
            // drops a target it may not chase and its next search takes one
            // in reach. With none in reach the unit drops the target and goes
            // back to the order beneath, a march or its squad's cell, or
            // stands for its next search, so a squad whose members share the
            // target does not stand idle with it. A target a player or a bot
            // ordered it at stays.
            // The head is the order as this decision left it: a target it
            // took in place of a vanished one is automatic, whatever the
            // buffered order still says.
            private bool GiveUpUnreachable(Entity entity, C3CombatRuntime runtime, Entity unreachable, C3UnitOrder head)
            {
                if (unreachable == Entity.Null || !Automatic(head)) return false;
                RememberGivenUp(entity, unreachable);
                if (TakeTargetInReach(entity, unreachable, head.Flags)) return true;
                DropUnreachable(entity, false);
                SetIdle(entity, runtime);
                return true;
            }

            private void RememberGivenUp(Entity entity, Entity target) => Failures.Enqueue(new FailedApproach
            {
                Pair = new GivenUpPair { Attacker = entity, TargetId = Identities[target].Id.Value },
                TargetPosition = Transforms[target].Position.xz,
                TopologyRevision = TargetSearch.Topology.IsCreated ? TargetSearch.Topology.Revision : 0,
                Tick = Tick
            });

            private static bool Automatic(C3UnitOrder head) =>
                head.Kind == C3UnitOrderKind.Attack && (head.Flags & C3UnitOrderFlags.LockedTarget) == 0;

            private bool TakeTargetInReach(Entity entity, Entity unreachable, C3UnitOrderFlags flags)
            {
                ref C3GameplayDefinitionBlob definition = ref Definition(entity, ref Catalog.Value);
                C3CombatEntity next = FindSpatialTarget(in TargetSearch, entity, TargetCells, HullCells, TargetCellOwners,
                    Transforms[entity].Position.xz, MaximumWeaponRadius(ref definition, TargetSearch.ResearchOf(entity)), 0f,
                    out _, inWeaponRange: true);
                if (next.Entity == Entity.Null || next.Entity == unreachable) return false;
                UpdateAttackTarget(entity, next.Id, flags);
                return true;
            }

            private float ArrivalTolerance(Entity entity) => math.max(
                LocomotionByEntity[entity].ArrivalDistance,
                CollisionBodies[entity].StuckMovementEpsilon);

            private void SetNavigationGoal(
                Entity entity,
                C3NavigationGoalKind kind,
                float2 destination,
                float2 targetDirection)
            {
                C3NavigationGoal previous = Navigation[entity];
                float destinationTolerance = ArrivalTolerance(entity);
                if (Navigation.IsComponentEnabled(entity) &&
                    previous.Kind == kind &&
                    math.distancesq(previous.Destination, destination) <=
                    destinationTolerance * destinationTolerance)
                {
                    return;
                }

                uint revision = previous.Revision == uint.MaxValue
                    ? throw new InvalidOperationException(
                        "The Navigation goal revision space is exhausted.")
                    : previous.Revision + 1;
                RequestGoal(entity, new C3NavigationGoal
                {
                    Kind = kind,
                    Destination = destination,
                    TargetDirection = targetDirection,
                    Revision = revision
                });
            }

            private ref C3GameplayDefinitionBlob Definition(
                Entity entity,
                ref C3NationUnitCatalogBlob catalog)
            {
                C3NationUnitIndex index = DefinitionIndices[entity];
                if (!index.IsResolved || index.BlobArrayIndex >=
                    catalog.NationUnits.Length)
                {
                    throw new InvalidOperationException(
                        "A combat entity has an invalid gameplay definition.");
                }

                return ref catalog.DefinitionAt(index.BlobArrayIndex);
            }
            private C3CombatEntity ResolveTarget(
                C3CombatEntity attacker,
                C3UnitOrder order,
                ref C3GameplayDefinitionBlob definition,
                ref C3NationUnitCatalogBlob catalog)
            {
                if (order.TargetEntityId != 0 &&
                    EntitiesById.TryGetValue(order.TargetEntityId, out Entity target) &&
                    TargetSearch.IsValidTarget(attacker.Entity, target, ref definition, ref catalog,
                        (order.Flags & C3UnitOrderFlags.Retaliation) != 0,
                        (order.Flags & C3UnitOrderFlags.LockedTarget) != 0))
                {
                    return new C3CombatEntity(order.TargetEntityId, target);
                }

                return default;
            }


            private void AutoAttack(Entity entity, ulong target)
            {
                OrderRequests[entity].Add(new C3OrderRequest
                {
                    Kind = C3OrderRequestKind.Apply,
                    Order = new C3UnitOrder { Kind = C3UnitOrderKind.Attack, Flags = C3UnitOrderFlags.AutoAcquired, TargetEntityId = target },
                    QueueMode = C3OrderQueueMode.Prepend,
                    CancelCombat = 1
                });
            }
            private void CompleteHead(Entity entity)
            {
                if (OrdersByEntity.HasBuffer(entity) && OrderRevisions.HasComponent(entity) &&
                    OrdersByEntity[entity].Length != 0 && OrderRequests.HasBuffer(entity))
                    OrderRequests[entity].Add(new C3OrderRequest { Kind = C3OrderRequestKind.CompleteHead });
            }
            private void ClearOrder(Entity entity)
            {
                if (!OrdersByEntity.HasBuffer(entity) || !OrderRequests.HasBuffer(entity)) return;
                var requests = OrderRequests[entity];
                foreach (var request in requests) if (request.Kind != C3OrderRequestKind.Apply) return;
                requests.Add(new C3OrderRequest { Kind = C3OrderRequestKind.Clear });
            }
            private void UpdateAttackTarget(Entity entity, ulong target, C3UnitOrderFlags flags)
            {
                if (OrderRequests.HasBuffer(entity)) OrderRequests[entity].Add(new C3OrderRequest
                { Kind = C3OrderRequestKind.UpdateAttackTarget, AttackTargetEntityId = target, AttackFlags = flags });
            }
            private void SetActivity(Entity entity, C3UnitActivityKind kind)
            {
                if (ActivityRequests.HasBuffer(entity)) ActivityRequests[entity].Add(new C3ActivityRequest { Kind = kind });
            }
            private void ClearGoal(Entity entity)
            {
                if (NavigationRequests.HasBuffer(entity)) NavigationRequests[entity].Add(new C3NavigationRequest { Kind = C3NavigationRequestKind.ClearGoal });
            }
            private void RequestGoal(Entity entity, C3NavigationGoal goal)
            {
                if (NavigationRequests.HasBuffer(entity)) NavigationRequests[entity].Add(new C3NavigationRequest { Kind = C3NavigationRequestKind.SetGoal, Goal = goal });
            }
        }

        // Unarmed units lack combat runtime and decision schedules; they still
        // follow a guarded target and drop the order when the target dies.
        private void UpdateUnarmedGuards(C3NationUnitCatalogReference catalog)
        {
            if (unarmedGuards.IsEmptyIgnoreFilter) return;
            C3UnitSpatialIndexSystem spatialSystem = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>();
            if (spatialSystem == null) return;
            new UnarmedGuardJob
            {
                Entities = GetEntityTypeHandle(),
                Orders = GetBufferTypeHandle<C3UnitOrder>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Navigation = GetComponentTypeHandle<C3NavigationGoal>(true),
                Locomotion = GetComponentTypeHandle<C3UnitLocomotion>(true),
                CollisionBodies = GetComponentTypeHandle<C3UnitCollisionBody>(true),
                Activities = GetComponentTypeHandle<C3UnitActivity>(true),
                OrderRequests = GetBufferTypeHandle<C3OrderRequest>(),
                NavigationRequests = GetBufferTypeHandle<C3NavigationRequest>(),
                ActivityRequests = GetBufferTypeHandle<C3ActivityRequest>(),
                EntitiesById = spatialSystem.Index.EntitiesById,
                Catalog = catalog.Blob,
                NavigationMap = SystemAPI.TryGetSingleton(out C3NavigationMap navigationMap) ? navigationMap.Blob : default,
                DynamicTags = World.GetExistingSystemManaged<C3NavigationObstacleSystem>()?.DynamicTags ?? default,
                LifeLookup = life,
                Transforms = transforms,
                Definitions = definitionIndices,
                Traversals = traversals
            }.Run(unarmedGuards);
        }

        [BurstCompile]
        private struct UnarmedGuardJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3NavigationGoal> Navigation;
            [ReadOnly] public ComponentTypeHandle<C3UnitLocomotion> Locomotion;
            [ReadOnly] public ComponentTypeHandle<C3UnitCollisionBody> CollisionBodies;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            public BufferTypeHandle<C3OrderRequest> OrderRequests;
            public BufferTypeHandle<C3NavigationRequest> NavigationRequests;
            public BufferTypeHandle<C3ActivityRequest> ActivityRequests;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> NavigationMap;
            [ReadOnly] public C3NavigationDynamicTags DynamicTags;
            [ReadOnly] public ComponentLookup<C3LifeState> LifeLookup;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                BufferAccessor<C3UnitOrder> orders = chunk.GetBufferAccessorRO(ref Orders);
                bool anyGuard = false;
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (orders[index].Length != 0 && orders[index][0].Kind == C3UnitOrderKind.Guard)
                    {
                        anyGuard = true;
                        break;
                    }
                }
                if (!anyGuard) return;

                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Lives);
                NativeArray<C3NavigationGoal> navigation = chunk.GetNativeArray(ref Navigation);
                EnabledMask navEnabled = chunk.GetEnabledMask(ref Navigation);
                NativeArray<C3UnitLocomotion> locomotion = chunk.GetNativeArray(ref Locomotion);
                NativeArray<C3UnitCollisionBody> bodies = chunk.GetNativeArray(ref CollisionBodies);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                BufferAccessor<C3OrderRequest> orderRequests = chunk.GetBufferAccessor(ref OrderRequests);
                BufferAccessor<C3NavigationRequest> navRequests = chunk.GetBufferAccessor(ref NavigationRequests);
                BufferAccessor<C3ActivityRequest> activityRequests = chunk.GetBufferAccessor(ref ActivityRequests);

                for (int index = 0; index < chunk.Count; index++)
                {
                    if (!lives[index].IsAlive) continue;
                    DynamicBuffer<C3UnitOrder> unitOrders = orders[index];
                    if (unitOrders.Length == 0 || unitOrders[0].Kind != C3UnitOrderKind.Guard) continue;

                    Entity entity = entities[index];
                    C3UnitOrder order = unitOrders[0];
                    if (!EntitiesById.TryGetValue(order.TargetEntityId, out Entity protectedEntity) ||
                        !LifeLookup.HasComponent(protectedEntity) ||
                        !LifeLookup[protectedEntity].IsAlive)
                    {
                        DynamicBuffer<C3OrderRequest> requests = orderRequests[index];
                        bool hasClear = false;
                        for (int r = 0; r < requests.Length; r++)
                            if (requests[r].Kind != C3OrderRequestKind.Apply) { hasClear = true; break; }
                        if (!hasClear) requests.Add(new C3OrderRequest { Kind = C3OrderRequestKind.Clear });
                        continue;
                    }

                    DecideJob.ComputeGuardFollow(
                        entity,
                        protectedEntity,
                        ref Catalog.Value,
                        in NavigationMap,
                        in DynamicTags,
                        in Transforms,
                        in Definitions,
                        in Traversals,
                        out float2 destination,
                        out float2 delta,
                        out float distance,
                        out float settle,
                        out float follow);

                    bool goalActive = navEnabled.GetBit(index);
                    C3NavigationGoal previous = navigation[index];
                    if (distance > follow)
                    {
                        float tolerance = math.max(locomotion[index].ArrivalDistance, bodies[index].StuckMovementEpsilon);
                        if (!goalActive || previous.Kind != C3NavigationGoalKind.GuardFollow ||
                            math.distancesq(previous.Destination, destination) > tolerance * tolerance)
                        {
                            uint revision = previous.Revision == uint.MaxValue
                                ? throw new InvalidOperationException("The Navigation goal revision space is exhausted.")
                                : previous.Revision + 1;
                            navRequests[index].Add(new C3NavigationRequest
                            {
                                Kind = C3NavigationRequestKind.SetGoal,
                                Goal = new C3NavigationGoal
                                {
                                    Kind = C3NavigationGoalKind.GuardFollow,
                                    Destination = destination,
                                    TargetDirection = math.normalizesafe(delta, new float2(0f, 1f)),
                                    Revision = revision
                                }
                            });
                        }
                        if (activities[index].Kind != C3UnitActivityKind.Navigating)
                            activityRequests[index].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Navigating });
                    }
                    else if (distance <= settle || goalActive && previous.Kind != C3NavigationGoalKind.GuardFollow)
                    {
                        if (goalActive) navRequests[index].Add(new C3NavigationRequest { Kind = C3NavigationRequestKind.ClearGoal });
                        if (activities[index].Kind != C3UnitActivityKind.Idle)
                            activityRequests[index].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Idle });
                    }
                }
            }
        }
    }
}
