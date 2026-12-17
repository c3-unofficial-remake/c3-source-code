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
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3SurfaceGatherDecisionSystem
    {
        private struct PendingDelivery
        {
            public Entity Worker;
            public uint Owner;
            public C3ResourceKind Kind;
        }

        // A worker given a gather order, which may have nowhere to carry
        // its resource, or a loaded one that found nowhere.
        private struct NowhereToCarryCandidate
        {
            public Entity Worker;
            public uint Owner;
            public C3ResourceKind Kind;
            public bool Loaded;
        }

        private readonly struct NativeResourceCandidate : IComparable<NativeResourceCandidate>
        {
            public readonly Entity Entity;
            public readonly ulong EntityId;
            public readonly float2 Position;

            public NativeResourceCandidate(Entity entity, ulong entityId, float2 position)
            {
                Entity = entity;
                EntityId = entityId;
                Position = position;
            }

            public int CompareTo(NativeResourceCandidate other) => EntityId.CompareTo(other.EntityId);
        }

        [BurstCompile]
        private struct GrowFieldsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            public ComponentTypeHandle<C3FieldGrowth> Fields;
            public ComponentTypeHandle<C3SurfaceResource> Resources;
            public ComponentTypeHandle<C3SurfaceResourceReplication> SurfaceReplication;
            public ComponentTypeHandle<C3FieldGrowthReplication> FieldReplication;
            public int FullCrop;
            public ulong Tick;
            public ulong StageDuration;
            public ulong ReplenishDuration;
            public NativeList<Entity>.ParallelWriter ExhaustedFields;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                NativeArray<C3FieldGrowth> fields = chunk.GetNativeArray(ref Fields);
                NativeArray<C3SurfaceResource> resources = chunk.GetNativeArray(ref Resources);
                bool hasSurfaceRep = chunk.Has(ref SurfaceReplication);
                bool hasFieldRep = chunk.Has(ref FieldReplication);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    C3FieldGrowth value = fields[index];
                    C3SurfaceResource resource = resources[index];
                    C3FieldVisualStage previous = value.VisualStage;
                    if (value.VisualStage >= C3FieldVisualStage.Mature)
                    {
                        if (resource.HitPoints < 0)
                        {
                            resource.Available = 0;
                            resource.HitPoints = 0;
                            resources[index] = resource;
                            if (value.RegrowthsUsed != 0)
                            {
                                ExhaustedFields.AddNoResize(entities[index]);
                                continue;
                            }
                            value.RegrowthsUsed = 1;
                            value.VisualStage = C3FieldVisualStage.Resting;
                            value.NextStageTick = Tick + StageDuration;
                            if (hasSurfaceRep) chunk.SetComponentEnabled(ref SurfaceReplication, index, true);
                        }
                        else
                        {
                            value.VisualStage = resource.HitPoints < 5000
                                ? C3FieldVisualStage.NearlyDepleted
                                : resource.HitPoints < 13000
                                    ? C3FieldVisualStage.Harvested
                                    : C3FieldVisualStage.Mature;
                            if (value.VisualStage != previous) value.LastReplenishmentTick = Tick;
                            if (value.VisualStage == C3FieldVisualStage.Mature &&
                                resource.HitPoints < FullCrop &&
                                Tick - value.LastReplenishmentTick > ReplenishDuration)
                            {
                                ulong id = identities[index].Id.Value;
                                uint seed = math.hash(new uint4((uint)id, (uint)(id >> 32),
                                    (uint)Tick, (uint)(Tick >> 32)));
                                var random = new Unity.Mathematics.Random(seed == 0 ? 1u : seed);
                                // Up to a tenth of a full crop.
                                resource.HitPoints = math.min(FullCrop,
                                    resource.HitPoints + (int)math.floor(FullCrop * 0.1f * random.NextFloat()));
                                resources[index] = resource;
                                value.LastReplenishmentTick = Tick;
                                if (hasSurfaceRep) chunk.SetComponentEnabled(ref SurfaceReplication, index, true);
                            }
                        }
                    }
                    else if (value.NextStageTick == 0)
                    {
                        value.NextStageTick = Tick + StageDuration;
                    }
                    else
                    {
                        while (Tick > value.NextStageTick && value.VisualStage < C3FieldVisualStage.Mature)
                        {
                            if (value.VisualStage == C3FieldVisualStage.Resting)
                            {
                                value.VisualStage = C3FieldVisualStage.Growing;
                            }
                            else value.VisualStage++;
                            value.NextStageTick = value.VisualStage == C3FieldVisualStage.Mature
                                ? 0 : value.NextStageTick + StageDuration;
                        }
                        if (value.VisualStage == C3FieldVisualStage.Mature)
                        {
                            resource.HitPoints = FullCrop;
                            resource.Available = 1;
                            resources[index] = resource;
                            value.LastReplenishmentTick = Tick;
                            if (hasSurfaceRep) chunk.SetComponentEnabled(ref SurfaceReplication, index, true);
                        }
                    }
                    fields[index] = value;
                    if (value.VisualStage != previous && hasFieldRep)
                        chunk.SetComponentEnabled(ref FieldReplication, index, true);
                }
            }
        }

        [BurstCompile]
        private struct GatherWorkersJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            [ReadOnly] public ComponentTypeHandle<C3SurfaceGatherRuntime> Runtimes;
            [ReadOnly] public ComponentTypeHandle<C3UnitOrderRevision> Revisions;
            [ReadOnly] public ComponentTypeHandle<C3NavigationCompletion> Completions;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Life;
            [ReadOnly] public ComponentTypeHandle<C3AnimationRuntime> AnimationCycles;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> Resources;
            [ReadOnly] public ComponentLookup<C3SurfaceResource> Surfaces;
            public ulong Tick;
            public NativeList<WorkerEntry>.ParallelWriter Workers;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                var orders = chunk.GetBufferAccessorRO(ref Orders);
                NativeArray<C3SurfaceGatherRuntime> runtimes = chunk.GetNativeArray(ref Runtimes);
                NativeArray<C3UnitOrderRevision> revisions = chunk.GetNativeArray(ref Revisions);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                NativeArray<C3LifeState> life = chunk.GetNativeArray(ref Life);
                bool hasCompletions = chunk.Has(ref Completions);
                NativeArray<C3NavigationCompletion> completions = hasCompletions ? chunk.GetNativeArray(ref Completions) : default;
                bool hasAnimationCycles = chunk.Has(ref AnimationCycles);
                NativeArray<C3AnimationRuntime> acls = hasAnimationCycles ? chunk.GetNativeArray(ref AnimationCycles) : default;
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    if (!C3UnitOrderAccess.TryGet(orders[index], out C3UnitOrder order) ||
                        order.Kind != C3UnitOrderKind.Gather || order.IsSurfaceGather == 0)
                        continue;

                    C3SurfaceGatherRuntime runtime = runtimes[index];
                    C3LifeState lifeState = life[index];
                    C3NavigationCompletion completion = hasCompletions ? completions[index] : default;
                    bool waiting = IsWaiting(runtime, revisions[index], lifeState, completion, Tick, out _);
                    bool needsDecision = !waiting ||
                        runtime.Phase == C3SurfaceGatherPhase.ApproachingResource &&
                        activities[index].Kind == C3UnitActivityKind.Turning;

                    ulong availableResourceId = 0;
                    bool resourceMatchesOrder = false;
                    if (runtime.CurrentResourceEntityId != 0 &&
                        Resources.TryGetValue(runtime.CurrentResourceEntityId, out Entity resource) &&
                        Surfaces.TryGetComponent(resource, out C3SurfaceResource surface) &&
                        surface.IsAvailable)
                    {
                        availableResourceId = runtime.CurrentResourceEntityId;
                        resourceMatchesOrder = surface.Kind == order.GatherResourceKind;
                    }

                    bool needsHarvest = false;
                    if (runtime.Phase == C3SurfaceGatherPhase.Working && lifeState.IsAlive)
                    {
                        needsHarvest = availableResourceId == 0 || !resourceMatchesOrder ||
                            (hasAnimationCycles && (acls[index].Events & C3AnimationEvents.Work) != 0);
                    }

                    Workers.AddNoResize(new WorkerEntry(
                        entities[index],
                        identities[index].Id.Value,
                        availableResourceId,
                        availableResourceId != 0 && HoldsExtractorSlot(runtime),
                        needsDecision,
                        needsHarvest));
                }
            }
        }

        [BurstCompile]
        private struct ProcessWorkersJob : IJob
        {
            [ReadOnly] public NativeArray<WorkerEntry> Workers;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> ResourcesById;
            [ReadOnly] public NativeParallelMultiHashMap<long, C3SurfaceResourceEntry> ResourceCells;
            [ReadOnly] public NativeArray<C3DeliveryEntry> DeliveryEntries;
            [ReadOnly] public NativeParallelHashMap<ulong, C3DeliveryEntry> DeliveryById;
            public NativeParallelHashMap<ulong, int> ActiveExtractors;
            public NativeParallelHashMap<ulong, int> Targeters;
            public NativeList<NativeResourceCandidate> Candidates;
            public NativeList<PendingDelivery> PendingDeliveries;
            public NativeList<NowhereToCarryCandidate> NowhereToCarry;
            public C3GatheringRules Gathering;
            public C3SimulationClock Clock;
            public float DeltaTime;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> NavigationMap;
            [ReadOnly] public C3NavigationDynamicTags NavigationTags;
            public ComponentLookup<C3SurfaceGatherRuntime> Runtimes;
            public ComponentLookup<C3SurfaceWorkerCargo> Cargo;
            [ReadOnly] public ComponentLookup<C3SurfaceResource> Surfaces;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<C3UnitOrderRevision> Revisions;
            [ReadOnly] public ComponentLookup<C3NavigationCompletion> Completions;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3SurfaceGatherer> Gatherers;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3UnitLocomotion> Locomotion;
            [ReadOnly] public ComponentLookup<C3NavigationGoal> Goals;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> Sites;
            public ComponentLookup<C3CargoReplication> CargoReplication;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            public BufferLookup<C3OrderRequest> OrderRequests;
            public BufferLookup<C3PoseFacingRequest> PoseRequests;
            public BufferLookup<C3NavigationRequest> NavigationRequests;
            public BufferLookup<C3ActivityRequest> ActivityRequests;

            public void Execute()
            {
                for (int index = 0; index < Workers.Length; index++)
                {
                    WorkerEntry entry = Workers[index];
                    if (!entry.NeedsDecision) continue;
                    ProcessWorker(entry.Entity);
                }
            }

            private void ProcessWorker(Entity worker)
            {
                C3SurfaceGatherRuntime runtime = Runtimes[worker];
                C3UnitOrderRevision revision = Revisions[worker];
                C3LifeState life = Life[worker];
                C3NavigationCompletion completion = Completions[worker];
                bool waiting = IsWaiting(runtime, revision, life, completion, Clock.Tick, out bool endpoint);
                if (waiting && (runtime.Phase != C3SurfaceGatherPhase.ApproachingResource ||
                        Activities[worker].Kind != C3UnitActivityKind.Turning))
                    return;
                C3UnitOrder order = Orders[worker][0];
                if (life.IsAlive && runtime.OrderRevision == revision.Value &&
                    runtime.Phase == C3SurfaceGatherPhase.ApproachingResource &&
                    Activities[worker].Kind == C3UnitActivityKind.Turning &&
                    TryCurrentResource(runtime, order.GatherResourceKind, out Entity facingResource))
                {
                    LocalTransform pose = Transforms[worker];
                    float2 direction = math.normalizesafe(
                        Transforms[facingResource].Position.xz - pose.Position.xz,
                        new float2(0f, 1f));
                    AlignFacing(worker, pose.Rotation, direction);
                }
                if (waiting) return;

                double period = Gatherers[worker].DecisionIntervalMilliseconds *
                    (double)Clock.TicksPerSecond / 1000;
                if (runtime.NextDecisionTick == 0)
                    runtime.NextDecisionTick = Clock.Tick + period;
                else if (runtime.NextDecisionTick <= Clock.Tick)
                    runtime.NextDecisionTick += (math.floor((Clock.Tick - runtime.NextDecisionTick) / period) + 1) * period;
                runtime.LastNavigationCompletionRevision = completion.Revision;
                runtime.DecisionPending = 0;
                if (runtime.LastDecisionTick != 0 &&
                    Activities[worker].Kind is C3UnitActivityKind.Idle or C3UnitActivityKind.Turning)
                    runtime.StandTime += (float)(Clock.Tick - runtime.LastDecisionTick) / Clock.TicksPerSecond;
                runtime.LastDecisionTick = Clock.Tick;
                C3SurfaceWorkerCargo cargo = Cargo[worker];
                ulong previousResource = runtime.CurrentResourceEntityId;
                if (runtime.CurrentResourceEntityId != 0)
                    Decrement(Targeters, runtime.CurrentResourceEntityId);

                if (!life.IsAlive ||
                    order.GatherResourceKind is not (C3ResourceKind.Food or C3ResourceKind.Wood or C3ResourceKind.Stone))
                {
                    Invalidate(worker, ref runtime);
                    return;
                }

                if (runtime.OrderRevision != revision.Value)
                {
                    runtime.Phase = C3SurfaceGatherPhase.Seeking;
                    runtime.CurrentResourceEntityId = order.TargetEntityId;
                    runtime.DeliveryEntityId = 0;
                    runtime.OrderRevision = revision.Value;
                    runtime.StandTime = 0;
                    runtime.PostDeliveryMiss = 0;
                    runtime.FailedApproaches = 0;
                    runtime.AvoidedResourceEntityId = 0;
                    NowhereToCarry.Add(new NowhereToCarryCandidate
                    {
                        Worker = worker, Owner = Owners[worker].SlotId.Value, Kind = order.GatherResourceKind
                    });
                }

                if (runtime.CurrentResourceEntityId != 0 &&
                    !ResourcesById.TryGetValue(runtime.CurrentResourceEntityId, out _))
                {
                    Invalidate(worker, ref runtime, clearOrder: false);
                    RequestCompleteHead(worker);
                    return;
                }

                if (!cargo.IsEmpty && cargo.Kind != order.GatherResourceKind)
                {
                    // Changing resource abandons the old load, even without a drop-off.
                    cargo = default;
                    Cargo[worker] = cargo;
                    Cargo.SetComponentEnabled(worker, false);
                    if (CargoReplication.HasComponent(worker))
                        CargoReplication.SetComponentEnabled(worker, true);
                }

                int capacity = Gathering.Of(order.GatherResourceKind).Hits;
                if (!cargo.IsEmpty && cargo.Kind == order.GatherResourceKind &&
                    cargo.Hits >= capacity)
                {
                    cargo.Hits = capacity;
                    ReturnCargo(worker, order, ref runtime, ref cargo);
                    Cargo[worker] = cargo;
                    Runtimes[worker] = runtime;
                    return;
                }

                if (!TryCurrentResource(runtime, order.GatherResourceKind, out Entity resource))
                {
                    runtime.CurrentResourceEntityId = 0;
                    if (!TrySearch(worker, order.Destination, C3SurfaceGathering.InitialSearchRadius,
                            order.GatherResourceKind, Entity.Null, 1f, false, ref runtime, out resource) &&
                        !TrySearch(worker, order.Destination, C3SurfaceGathering.FallbackSearchRadius,
                            order.GatherResourceKind, Entity.Null, 1f, true, ref runtime, out resource))
                    {
                        Invalidate(worker, ref runtime);
                        return;
                    }

                    runtime.CurrentResourceEntityId = Identities[resource].Id.Value;
                }

                WorkOrApproach(worker, order, resource, previousResource, endpoint, ref runtime);
                Runtimes[worker] = runtime;
            }

            private void AlignFacing(Entity worker, quaternion rotation, float2 direction)
            {
                float2 facing = C3UnitKinematics.Facing(rotation, direction);
                float angle = math.atan2(facing.y * direction.x - facing.x * direction.y,
                    math.dot(facing, direction));
                if (math.abs(angle) <= 0.001f) return;
                float maximumRadians = Locomotion[worker].TurnSpeedRadians * DeltaTime;
                if (!PoseRequests.HasBuffer(worker) ||
                    !math.all(math.isfinite(direction)) ||
                    math.lengthsq(direction) <= 0.000001f ||
                    !math.isfinite(maximumRadians) || maximumRadians < 0f)
                    return;
                PoseRequests[worker].Add(new C3PoseFacingRequest
                {
                    Direction = math.normalize(direction),
                    LimitTurn = 1,
                    MaximumRadians = maximumRadians
                });
            }

            private void ReturnCargo(Entity worker, C3UnitOrder order, ref C3SurfaceGatherRuntime runtime,
                ref C3SurfaceWorkerCargo cargo)
            {
                uint owner = Owners[worker].SlotId.Value;
                if (runtime.Phase == C3SurfaceGatherPhase.Returning &&
                    NavigationFailed(worker, C3NavigationGoalKind.SurfaceDelivery))
                {
                    NowhereToCarry.Add(new NowhereToCarryCandidate
                        { Worker = worker, Owner = owner, Kind = cargo.Kind, Loaded = true });
                    Invalidate(worker, ref runtime);
                    return;
                }

                float2 workerPosition = Transforms[worker].Position.xz;
                if (!TryGetValidDelivery(runtime.DeliveryEntityId, owner, cargo.Kind, out C3DeliveryEntry delivery) &&
                    !TryFindNearestDelivery(owner, workerPosition, cargo.Kind, out delivery))
                {
                    NowhereToCarry.Add(new NowhereToCarryCandidate
                        { Worker = worker, Owner = owner, Kind = cargo.Kind, Loaded = true });
                    Invalidate(worker, ref runtime);
                    return;
                }

                runtime.DeliveryEntityId = delivery.EntityId;
                runtime.Phase = C3SurfaceGatherPhase.Returning;
                runtime.ExtractorResourceEntityId = 0;
                if (math.distancesq(workerPosition, delivery.Position) >= C3SurfaceGathering.UnloadDistanceSquared)
                {
                    Navigate(worker, C3NavigationGoalKind.SurfaceDelivery, delivery.Position);
                    return;
                }

                PendingDeliveries.Add(new PendingDelivery { Worker = worker, Owner = owner, Kind = cargo.Kind });
                cargo = default;
                Cargo[worker] = cargo;
                Cargo.SetComponentEnabled(worker, false);
                if (CargoReplication.HasComponent(worker))
                    CargoReplication.SetComponentEnabled(worker, true);
                runtime.DeliveryEntityId = 0;
                StopNavigation(worker);

                if (TryCurrentResource(runtime, order.GatherResourceKind, out _))
                {
                    runtime.Phase = C3SurfaceGatherPhase.WaitingForResource;
                    runtime.StandTime = 0;
                    runtime.PostDeliveryMiss = 0;
                    SetActivity(worker, C3UnitActivityKind.Idle);
                    return;
                }

                runtime.Phase = C3SurfaceGatherPhase.Seeking;
                runtime.CurrentResourceEntityId = 0;
                if (!TrySearch(worker, order.Destination, C3SurfaceGathering.InitialSearchRadius,
                        order.GatherResourceKind, Entity.Null, 1f, false, ref runtime, out Entity resource))
                {
                    runtime.PostDeliveryMiss = 1;
                    SetActivity(worker, C3UnitActivityKind.Idle);
                    return;
                }

                runtime.PostDeliveryMiss = 0;
                runtime.CurrentResourceEntityId = Identities[resource].Id.Value;
                Increment(Targeters, runtime.CurrentResourceEntityId);
                float2 resourcePosition = Transforms[resource].Position.xz;
                RequestGatherAnchor(worker, resourcePosition);
                Navigate(worker, C3NavigationGoalKind.GatherApproach, resourcePosition);
            }

            private void WorkOrApproach(Entity worker, C3UnitOrder order, Entity resource, ulong previousResource,
                bool endpoint, ref C3SurfaceGatherRuntime runtime)
            {
                if (runtime.CurrentResourceEntityId != previousResource) runtime.FailedApproaches = 0;
                if (runtime.Phase == C3SurfaceGatherPhase.ApproachingResource &&
                    NavigationFailed(worker, C3NavigationGoalKind.GatherApproach))
                {
                    Invalidate(worker, ref runtime);
                    return;
                }

                LocalTransform workerTransform = Transforms[worker];
                float2 workerPosition = workerTransform.Position.xz;
                float2 resourcePosition = Transforms[resource].Position.xz;
                float workRadius = Gathering.Of(order.GatherResourceKind is C3ResourceKind.Food or C3ResourceKind.Wood
                    ? order.GatherResourceKind : C3ResourceKind.Stone).WorkRadius;
                float workRadiusSquared = workRadius * workRadius;
                if (order.GatherResourceKind == C3ResourceKind.Food &&
                    Activities.HasComponent(worker) &&
                    Activities[worker].Kind == C3UnitActivityKind.Navigating)
                    workRadiusSquared *= NextFloat(ref runtime.RandomState);
                if (math.distancesq(workerPosition, resourcePosition) > workRadiusSquared)
                {
                    if (endpoint && runtime.Phase == C3SurfaceGatherPhase.ApproachingResource &&
                        ++runtime.FailedApproaches >= C3SurfaceGathering.MaximumFailedApproaches)
                    {
                        ulong avoided = runtime.CurrentResourceEntityId;
                        Invalidate(worker, ref runtime, clearOrder: false);
                        runtime.AvoidedResourceEntityId = avoided;
                        SetActivity(worker, C3UnitActivityKind.Idle);
                        return;
                    }
                    runtime.Phase = C3SurfaceGatherPhase.ApproachingResource;
                    runtime.StandTime = 0;
                    Increment(Targeters, runtime.CurrentResourceEntityId);
                    Navigate(worker, C3NavigationGoalKind.GatherApproach,
                        ApproachPoint(worker, workerPosition, resourcePosition, workRadius));
                    return;
                }

                if (runtime.Phase != C3SurfaceGatherPhase.Working)
                {
                    float nearbyRadius = C3SurfaceGathering.NearbySearchRadius;
                    if (runtime.StandTime >= C3SurfaceGathering.ExpandedSearchStandTime ||
                        NextFloat(ref runtime.RandomState) > 0.9f)
                    {
                        nearbyRadius = math.min(
                            C3SurfaceGathering.MaximumExpandedSearchRadius,
                            6f * (0.3f + runtime.StandTime / 5f));
                    }

                    if (TrySearch(worker, resourcePosition, nearbyRadius, order.GatherResourceKind, resource,
                            C3SurfaceGathering.NearbySearchWaitProbability, false, ref runtime, out Entity replacement))
                    {
                        resource = replacement;
                        runtime.CurrentResourceEntityId = Identities[resource].Id.Value;
                        resourcePosition = Transforms[resource].Position.xz;
                        if (math.distancesq(workerPosition, resourcePosition) > workRadius * workRadius)
                        {
                            runtime.Phase = C3SurfaceGatherPhase.ApproachingResource;
                            runtime.StandTime = 0;
                            Increment(Targeters, runtime.CurrentResourceEntityId);
                            Navigate(worker, C3NavigationGoalKind.GatherApproach,
                                ApproachPoint(worker, workerPosition, resourcePosition, workRadius));
                            return;
                        }
                    }
                    else
                    {
                        if (runtime.StandTime > C3SurfaceGathering.AbandonSearchStandTime)
                        {
                            Invalidate(worker, ref runtime);
                            return;
                        }
                        Increment(Targeters, runtime.CurrentResourceEntityId);
                        StopNavigation(worker);
                        runtime.Phase = C3SurfaceGatherPhase.WaitingForResource;
                        SetActivity(worker, C3UnitActivityKind.Idle);
                        return;
                    }
                }

                bool turnFirst = runtime.CurrentResourceEntityId != previousResource ||
                    Activities[worker].Kind != C3UnitActivityKind.Navigating;
                if (runtime.Phase != C3SurfaceGatherPhase.Working && turnFirst &&
                    math.dot(C3UnitKinematics.Facing(workerTransform.Rotation, new float2(0f, 1f)),
                        math.normalizesafe(resourcePosition - workerPosition, new float2(0f, 1f))) <
                    Locomotion[worker].DirectionSnapCosineThreshold)
                {
                    Increment(Targeters, runtime.CurrentResourceEntityId);
                    StopNavigation(worker);
                    runtime.Phase = C3SurfaceGatherPhase.ApproachingResource;
                    SetActivity(worker, C3UnitActivityKind.Turning);
                    return;
                }

                Increment(Targeters, runtime.CurrentResourceEntityId);
                int active = Count(ActiveExtractors, runtime.CurrentResourceEntityId);
                int limit = Gathering.Of(order.GatherResourceKind is C3ResourceKind.Food or C3ResourceKind.Wood
                    ? order.GatherResourceKind : C3ResourceKind.Stone).Workers;
                StopNavigation(worker);
                bool holder = HoldsExtractorSlot(runtime);
                if (runtime.Phase == C3SurfaceGatherPhase.Working || active - (holder ? 1 : 0) < limit)
                {
                    if (!holder)
                        Increment(ActiveExtractors, runtime.CurrentResourceEntityId);
                    runtime.ExtractorResourceEntityId = runtime.CurrentResourceEntityId;
                    runtime.Phase = C3SurfaceGatherPhase.Working;
                    runtime.StandTime = 0;
                    runtime.FailedApproaches = 0;
                    runtime.AvoidedResourceEntityId = 0;
                    SetActivity(worker, order.GatherResourceKind switch
                    {
                        C3ResourceKind.Wood => C3UnitActivityKind.GatheringWood,
                        C3ResourceKind.Stone => C3UnitActivityKind.GatheringStone,
                        _ => C3UnitActivityKind.GatheringFood
                    });
                }
                else
                {
                    runtime.Phase = C3SurfaceGatherPhase.WaitingForResource;
                    SetActivity(worker, C3UnitActivityKind.Idle);
                }
            }

            private bool TrySearch(Entity worker, float2 anchor, float radius, C3ResourceKind kind,
                Entity current, float waitProbability, bool fallback, ref C3SurfaceGatherRuntime runtime,
                out Entity result)
            {
                result = Entity.Null;
                if (runtime.StandTime > C3SurfaceGathering.SearchWaitStandTime &&
                    NextFloat(ref runtime.RandomState) >= waitProbability)
                    return false;

                Candidates.Clear();
                float radiusSquared = radius * radius;
                int2 minCell = C3SurfaceResourceIndexSystem.GatherCell(anchor - radius);
                int2 maxCell = C3SurfaceResourceIndexSystem.GatherCell(anchor + radius);
                for (int row = minCell.y; row <= maxCell.y; row++)
                {
                    for (int column = minCell.x; column <= maxCell.x; column++)
                    {
                        long key = C3SurfaceResourceIndexSystem.GatherCellKey(new int2(column, row));
                        if (!ResourceCells.TryGetFirstValue(key, out C3SurfaceResourceEntry entry, out var iterator))
                            continue;
                        do
                        {
                            if (entry.Kind != kind || entry.EntityId == runtime.AvoidedResourceEntityId) continue;
                            if (math.distancesq(entry.Position, anchor) > radiusSquared) continue;
                            if (!Surfaces.TryGetComponent(entry.Entity, out C3SurfaceResource state) || !state.IsAvailable)
                                continue;
                            Candidates.Add(new NativeResourceCandidate(entry.Entity, entry.EntityId, entry.Position));
                        } while (ResourceCells.TryGetNextValue(out entry, ref iterator));
                    }
                }

                if (Candidates.Length == 0) return false;
                Candidates.Sort();
                int count = Candidates.Length;
                int start = (int)(NextUInt(ref runtime.RandomState) % (uint)count);
                bool skipChecks = NextFloat(ref runtime.RandomState) > 0.75f;
                float2 workerPosition = Transforms[worker].Position.xz;
                float bestScore = float.PositiveInfinity;
                Entity fallbackTarget = Entity.Null;
                float attackerFactor = 0f;
                float targeterFactor = 0f;
                int activeLimit = kind is C3ResourceKind.Food or C3ResourceKind.Wood
                    ? Gathering.Of(kind).Workers
                    : Gathering.Stone.Workers;
                int targeterLimit = kind is C3ResourceKind.Food or C3ResourceKind.Wood
                    ? Gathering.Of(kind).Targeters
                    : Gathering.Stone.Targeters;
                for (int offset = 0; offset < count; offset++)
                {
                    int idx = start + offset;
                    if (idx >= count) idx -= count;
                    NativeResourceCandidate candidate = Candidates[idx];
                    int attackers = Count(ActiveExtractors, candidate.EntityId);
                    int candidateTargeters = candidate.Entity == current
                        ? 0
                        : Count(Targeters, candidate.EntityId);
                    if (attackers >= 1) attackerFactor = 1f + 1.5f * attackers;
                    if (candidateTargeters >= 1) targeterFactor = 1f + 1.5f * candidateTargeters;

                    float score =
                        (1f + math.distance(workerPosition, candidate.Position) / 5f) *
                        (1f + math.distance(anchor, candidate.Position) / 4f) *
                        (1f + targeterFactor) * (1f + attackerFactor);
                    bool limits = attackers < activeLimit && candidateTargeters < targeterLimit;
                    if (skipChecks || limits && score < bestScore)
                    {
                        result = candidate.Entity;
                        bestScore = score;
                    }
                    else if (fallback && fallbackTarget == Entity.Null)
                    {
                        fallbackTarget = candidate.Entity;
                    }
                }

                if (result == Entity.Null) result = fallbackTarget;
                return result != Entity.Null;
            }

            private bool TryCurrentResource(in C3SurfaceGatherRuntime runtime, C3ResourceKind kind, out Entity resource)
            {
                if (!ResourcesById.TryGetValue(runtime.CurrentResourceEntityId, out resource))
                    return false;
                if (!Surfaces.TryGetComponent(resource, out C3SurfaceResource state))
                    return false;
                return state.Kind == kind && state.IsAvailable;
            }

            private bool IsValidDelivery(in C3DeliveryEntry entry, uint owner)
            {
                if (entry.Owner != owner ||
                    !Life.HasComponent(entry.Entity) || !Life[entry.Entity].IsAlive ||
                    !Owners.HasComponent(entry.Entity) || Owners[entry.Entity].SlotId.Value != owner)
                    return false;
                return !Sites.HasComponent(entry.Entity) ||
                    Sites[entry.Entity].Status == C3ConstructionStatus.Complete;
            }

            private bool TryGetValidDelivery(ulong entityId, uint owner, C3ResourceKind kind,
                out C3DeliveryEntry entry) =>
                DeliveryById.TryGetValue(entityId, out entry) &&
                entry.Owner == owner && entry.Accepts(kind) && IsValidDelivery(in entry, owner);

            private bool TryFindNearestDelivery(uint owner, float2 position, C3ResourceKind kind,
                out C3DeliveryEntry result)
            {
                result = default;
                float bestDistanceSquared = float.PositiveInfinity;
                bool found = false;
                for (int index = 0; index < DeliveryEntries.Length; index++)
                {
                    C3DeliveryEntry entry = DeliveryEntries[index];
                    if (entry.Owner != owner || !entry.Accepts(kind)) continue;
                    float distanceSquared = math.distancesq(position, entry.Position);
                    if (distanceSquared >= bestDistanceSquared) continue;
                    if (!IsValidDelivery(in entry, owner)) continue;
                    bestDistanceSquared = distanceSquared;
                    result = entry;
                    found = true;
                }
                return found;
            }

            private void Invalidate(Entity worker, ref C3SurfaceGatherRuntime runtime, bool clearOrder = true)
            {
                runtime.Phase = C3SurfaceGatherPhase.Seeking;
                runtime.CurrentResourceEntityId = 0;
                runtime.DeliveryEntityId = 0;
                runtime.StandTime = 0;
                runtime.ExtractorResourceEntityId = 0;
                runtime.PostDeliveryMiss = 0;
                Runtimes[worker] = runtime;
                if (clearOrder) RequestClear(worker);
            }

            private void RequestCompleteHead(Entity worker)
            {
                if (!Orders.HasBuffer(worker) || !Revisions.HasComponent(worker) ||
                    Orders[worker].Length == 0 || !OrderRequests.HasBuffer(worker))
                    return;
                OrderRequests[worker].Add(new C3OrderRequest { Kind = C3OrderRequestKind.CompleteHead });
            }

            private void RequestClear(Entity worker)
            {
                if (!Orders.HasBuffer(worker) || !OrderRequests.HasBuffer(worker)) return;
                DynamicBuffer<C3OrderRequest> requests = OrderRequests[worker];
                for (int index = 0; index < requests.Length; index++)
                    if (requests[index].Kind != C3OrderRequestKind.Apply) return;
                requests.Add(new C3OrderRequest { Kind = C3OrderRequestKind.Clear });
            }

            private void RequestGatherAnchor(Entity worker, float2 anchor)
            {
                if (!OrderRequests.HasBuffer(worker) || !math.all(math.isfinite(anchor))) return;
                OrderRequests[worker].Add(new C3OrderRequest
                {
                    Kind = C3OrderRequestKind.UpdateGatherAnchor,
                    GatherAnchor = anchor
                });
            }

            private float2 ApproachPoint(Entity worker, float2 workerPosition, float2 resource, float workRadius)
            {
                if (!NavigationMap.IsCreated) return resource;
                C3NavigationDynamicTags tags = NavigationTags;
                ref C3NavigationMapBlob blob = ref NavigationMap.Value;
                float arrival = Locomotion[worker].ArrivalDistance;
                float inner = math.max(workRadius - arrival, workRadius * .5f);
                C3NavigationGoal goal = Goals[worker];
                if (Goals.IsComponentEnabled(worker) &&
                    goal.Kind == C3NavigationGoalKind.GatherApproach &&
                    math.distance(goal.Destination, resource) <= inner + .001f &&
                    C3IdleDisperseGrid.IsOpen(ref blob, tags, goal.Destination))
                    return goal.Destination;
                if (C3IdleDisperseGrid.IsOpen(ref blob, tags, resource) &&
                    math.distance(workerPosition, resource) > workRadius)
                    return resource;
                for (int ring = 0; ring < ApproachRings; ring++)
                {
                    float radius = math.lerp(inner * .6f, workRadius * .95f, ring / (ApproachRings - 1f));
                    float2 best = default;
                    float bestDistance = float.PositiveInfinity;
                    for (int side = 0; side < ApproachSides; side++)
                    {
                        math.sincos(2f * math.PI * side / ApproachSides, out float sine, out float cosine);
                        float2 point = resource + new float2(sine, cosine) * radius;
                        float distance = math.distancesq(point, workerPosition);
                        if (distance < bestDistance && C3IdleDisperseGrid.IsOpen(ref blob, tags, point))
                        {
                            best = point;
                            bestDistance = distance;
                        }
                    }
                    if (bestDistance < float.PositiveInfinity) return best;
                }
                return resource;
            }

            private void Navigate(Entity worker, C3NavigationGoalKind kind, float2 destination)
            {
                C3NavigationGoal current = Goals[worker];
                if (Goals.IsComponentEnabled(worker) &&
                    current.Kind == kind &&
                    math.distancesq(current.Destination, destination) < 0.000001f)
                    return;
                uint goalRevision = current.Revision == uint.MaxValue ? 1u : current.Revision + 1u;
                C3NavigationCommands.SetGoal(NavigationRequests, worker, new C3NavigationGoal
                {
                    Kind = kind,
                    Destination = destination,
                    TargetDirection = default,
                    Revision = goalRevision
                });
                SetActivity(worker, C3UnitActivityKind.Navigating);
            }

            private void StopNavigation(Entity worker) => C3NavigationCommands.ClearGoal(NavigationRequests, worker);

            private bool NavigationFailed(Entity worker, C3NavigationGoalKind kind)
            {
                C3NavigationGoal goal = Goals[worker];
                C3NavigationCompletion completion = Completions[worker];
                return goal.Kind == kind &&
                    completion.Revision == goal.Revision &&
                    completion.Outcome == C3NavigationOutcome.Unreachable;
            }

            private void SetActivity(Entity worker, C3UnitActivityKind kind)
            {
                if (ActivityRequests.HasBuffer(worker))
                    ActivityRequests[worker].Add(new C3ActivityRequest { Kind = kind });
            }
        }

        [BurstCompile]
        private struct BuildContentionJob : IJob
        {
            public NativeArray<WorkerEntry> Workers;
            public NativeParallelHashMap<ulong, int> ActiveExtractors;
            public NativeParallelHashMap<ulong, int> Targeters;

            public void Execute()
            {
                Workers.Sort();
                foreach (WorkerEntry worker in Workers)
                {
                    if (worker.AvailableResourceId == 0) continue;
                    Increment(Targeters, worker.AvailableResourceId);
                    if (worker.HoldsExtractorSlot)
                        Increment(ActiveExtractors, worker.AvailableResourceId);
                }
            }
        }

        // Shared resource hit points must advance in the same worker order as
        // decisions: an earlier food hit can exhaust the field for the next worker.
        [BurstCompile]
        private struct HarvestWorkersJob : IJob
        {
            [ReadOnly] public NativeArray<WorkerEntry> Workers;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> Resources;
            [ReadOnly] public NativeParallelHashMap<uint, int> FoodDamageByOwner;
            public C3GatheringRules Gathering;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [ReadOnly] public ComponentLookup<C3AnimationRuntime> AnimationCycles;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            public ComponentLookup<C3SurfaceGatherRuntime> Runtimes;
            public ComponentLookup<C3SurfaceWorkerCargo> Cargo;
            public ComponentLookup<C3SurfaceResource> Surfaces;
            public ComponentLookup<C3SurfaceResourceReplication> SurfaceReplication;
            public ComponentLookup<C3CargoReplication> CargoReplication;
            public ulong Tick;

            public void Execute()
            {
                bool anyFoodDepleted = false;
                foreach (WorkerEntry entry in Workers)
                {
                    if (!entry.NeedsHarvest && !entry.NeedsDecision && !anyFoodDepleted) continue;
                    Entity worker = entry.Entity;
                    C3SurfaceGatherRuntime runtime = Runtimes[worker];
                    if (runtime.Phase != C3SurfaceGatherPhase.Working ||
                        !Life[worker].IsAlive ||
                        !Resources.TryGetValue(runtime.CurrentResourceEntityId, out Entity resource) ||
                        // Backstop for membership changes the index has not seen.
                        !Surfaces.HasComponent(resource))
                        continue;

                    if (!C3UnitOrderAccess.TryGet(Orders[worker], out C3UnitOrder order))
                        continue;
                    C3SurfaceResource resourceState = Surfaces[resource];
                    if (order.Kind != C3UnitOrderKind.Gather || order.IsSurfaceGather == 0 ||
                        resourceState.Kind != order.GatherResourceKind || !resourceState.IsAvailable)
                    {
                        runtime.Phase = C3SurfaceGatherPhase.Seeking;
                        runtime.CurrentResourceEntityId = 0;
                        runtime.DecisionPending = 1;
                        Runtimes[worker] = runtime;
                        continue;
                    }

                    // A hit lands on the work cycle's callback (peasant.acl:
                    // workwood from workwood plays workwood, then
                    // OnAclAnimationReachedWork).
                    C3AnimationCycleState work = order.GatherResourceKind switch
                    {
                        C3ResourceKind.Wood => C3AnimationCycleState.WorkWood,
                        C3ResourceKind.Stone => C3AnimationCycleState.WorkStone,
                        _ => C3AnimationCycleState.WorkFood
                    };
                    if (!AnimationCycles.TryGetComponent(worker, out C3AnimationRuntime animationCycles) || animationCycles.Cursor.State != work ||
                        (animationCycles.Events & C3AnimationEvents.Work) == 0)
                        continue;

                    C3SurfaceWorkerCargo cargo = Cargo[worker];
                    int damage = 1;
                    if (resourceState.Kind == C3ResourceKind.Food &&
                        !FoodDamageByOwner.TryGetValue(Owners[worker].SlotId.Value, out damage))
                        continue;
                    resourceState.HitPoints -= damage;
                    if (resourceState.Kind == C3ResourceKind.Food && resourceState.HitPoints < 0)
                        anyFoodDepleted = true;
                    cargo.Kind = resourceState.Kind;
                    cargo.Hits++;
                    if (resourceState.Kind == C3ResourceKind.Wood && resourceState.HitPoints == 0)
                        resourceState.StumpVariant = Gathering.Stump(StumpRoll(Identities[resource].Id.Value));
                    if (cargo.Hits >= Gathering.Of(cargo.Kind).Hits)
                    {
                        runtime.Phase = C3SurfaceGatherPhase.Returning;
                        runtime.ExtractorResourceEntityId = 0;
                        runtime.DecisionPending = 1;
                    }

                    Surfaces[resource] = resourceState;
                    if (SurfaceReplication.HasComponent(resource))
                    {
                        SurfaceReplication.SetComponentEnabled(resource, true);
                    }
                    Cargo[worker] = cargo;
                    Cargo.SetComponentEnabled(worker, true);
                    if (CargoReplication.HasComponent(worker))
                    {
                        CargoReplication.SetComponentEnabled(worker, true);
                    }
                    Runtimes[worker] = runtime;
                }
            }
        }
    }
}
