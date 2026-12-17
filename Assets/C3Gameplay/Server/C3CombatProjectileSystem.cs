// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using Unity.Burst;
using C3World;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3CombatReleaseSystem))]
    [UpdateBefore(typeof(C3CombatDamageResolutionSystem))]
    public partial class C3CombatProjectileSystem : SystemBase, IC3SnapshotSection
    {
        private static readonly ProfilerMarker AreaHitMarker = new("C3.Projectile.AreaHit");
        private static readonly ProfilerMarker UpdateMarker = new("C3.Projectile.Update");
        private C3NationUnitCatalogReference gameplayCatalog;
        private NativeReference<float> maximumTargetScale;
        private readonly HashSet<Entity> impactCandidates = new();
        private readonly List<C3CombatEntity> areaTargets = new();
        // The research mirror, read at impact; refreshed at the start of each update.
        private NativeParallelHashMap<ulong, C3DefinitionResearch> researchStats;
        private EntityQuery projectiles;
        private EntityQuery terrains;
        private EntityQuery navigation;
        private EntityQuery outboxes;
        private int collisionBuilding, collisionWall, collisionTerrain;
        private bool collisionTagsReady;
        private EntityArchetype graphArchetype;
        private EntityArchetype fragmentArchetype;
        private EntityArchetype simulatedArchetype;
        private EntityQuery simulatedPoints;
        private EntityQuery fragmentPeacePeriods;
        private EntityQuery fragmentTerritories;
        private EntityQuery fragments;
        private EntityQuery entityIds;

        private EntityQuery diplomacyMasks;
        private C3DiplomacySnapshot diplomacy;

        public string SnapshotSection => "combat-explosions";

        // Life runs after projectile work, leaving death emissions for the next tick.
        // All other flight work drains within the projectile update.
        public void WriteSnapshot(C3SnapshotWriter writer) => writer.Rows("fragment-launches", fragmentLaunches);

        public void ReadSnapshot(C3SnapshotReader reader) => reader.Rows("fragment-launches", fragmentLaunches);

        protected override void OnCreate()
        {
            maximumTargetScale = new NativeReference<float>(1f, Allocator.Persistent);
            graphArchetype = EntityManager.CreateArchetype(typeof(WorldEntityIdentity), typeof(LocalTransform),
                typeof(C3NavigationObstacleOwnerIdentity), typeof(C3ProjectileState), typeof(C3ProjectileGraphRuntime),
                typeof(C3ProjectileReplication), typeof(C3ReplicatedProjectileState));
            fragmentArchetype = EntityManager.CreateArchetype(typeof(WorldEntityIdentity), typeof(LocalTransform),
                typeof(C3ProjectileState), typeof(C3ProjectileGraphRuntime), typeof(C3ExplosionFlight));
            simulatedArchetype = EntityManager.CreateArchetype(typeof(WorldEntityIdentity), typeof(LocalTransform),
                typeof(C3ProjectileState), typeof(C3ProjectileGraphRuntime), typeof(C3ExplosionFlight), typeof(C3SimulatedPoint));
            simulatedPoints = GetEntityQuery(typeof(C3SimulatedPoint));
            fragmentPeacePeriods = GetEntityQuery(typeof(C3PeacePeriod));
            fragmentTerritories = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerritoryGrid>());
            fragments = GetEntityQuery(typeof(C3ExplosionFlight), typeof(C3ProjectileState), typeof(LocalTransform));
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            entityIds = C3ObjectSpawner.IdSequence(EntityManager);
            projectiles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3ProjectileState>()
                .WithNone<C3ExplosionFlight>()
                .Build(this);
            terrains = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            navigation = GetEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            outboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            RequireForUpdate(outboxes);
            RequireForUpdate(terrains);
        }

        protected override void OnDestroy()
        {
            maximumTargetScale.Dispose();
            fragmentImpacts.Dispose();
            fragmentTouched.Dispose();
            fragmentCandidates.Dispose();
            fragmentLaunches.Dispose();
            overflowFragments.Dispose();
            fragmentEvents.Dispose();
            fragmentDamage.Dispose();
            fragmentHealth.Dispose();
            emptyFragmentResearch.Dispose();
            impactCandidates.Clear();
            areaTargets.Clear();
            graphWork.Clear();
        }

        protected override void OnUpdate()
        {
            using var update = UpdateMarker.Auto();
            gameplayCatalog = SystemAPI.GetSingleton<C3NationUnitCatalogReference>();
            // A conservative high-water mark, refreshed only from changed chunks.
            new TargetScaleJob { Maximum = maximumTargetScale }.Run();
            if (!collisionTagsReady && C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? content))
            {
                collisionBuilding = content.CollisionTags.Building;
                collisionWall = content.CollisionTags.Wall;
                collisionTerrain = content.CollisionTags.Terrain;
                collisionTagsReady = true;
            }
            diplomacy = diplomacyMasks.IsEmpty
                ? default
                : new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(
                    diplomacyMasks.GetSingletonEntity(), true));
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            float deltaTime = SystemAPI.Time.DeltaTime;
            SystemAPI.TryGetSingleton(out C3ResearchStatsTable researchTable);
            researchStats = researchTable.Stats;
            Entity outbox = outboxes.GetSingletonEntity();
            C3CombatTerrain terrain = terrains.GetSingleton<C3CombatTerrain>();
            if (!terrain.Blob.IsCreated)
            {
                throw new InvalidOperationException(
                    "The authority combat terrain is unavailable.");
            }

            C3UnitSpatialIndex spatialIndex = World
                .GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;
            if (EntityManager.HasBuffer<C3ProjectileLaunchRequest>(outbox))
            {
                var launches = EntityManager.GetBuffer<C3ProjectileLaunchRequest>(outbox);
                foreach (C3ProjectileLaunchRequest launch in launches)
                    graphWork.Enqueue(new GraphWork { Launch = launch });
                launches.Clear();
            }
            DrainGraphWork(tick, outbox, spatialIndex);
            FlushFragments(tick, terrain, outbox, spatialIndex);
            AdvanceFragments(tick, deltaTime, terrain, outbox, spatialIndex);
            FlyProjectiles(tick, deltaTime, terrain, outbox, spatialIndex);
            DrainGraphWork(tick, outbox, spatialIndex);
            while (FlushFragments(tick, terrain, outbox, spatialIndex))
                AdvanceFragments(tick, 0, terrain, outbox, spatialIndex);
            DynamicBuffer<C3DeferredDestruction> destruction = EntityManager.GetBuffer<C3DeferredDestruction>(outbox);
            using NativeArray<C3DeferredDestruction> pending = destruction.ToNativeArray(Allocator.Temp);
            destruction.Clear();
            using var destroyed = new NativeArray<Entity>(pending.Length, Allocator.Temp);
            var destroyedStorage = destroyed;
            for (int index = 0; index < pending.Length; index++) destroyedStorage[index] = pending[index].Entity;
            EntityManager.DestroyEntity(destroyed);
        }

        [BurstCompile]
        [WithAll(typeof(C3NationUnitIndex))]
        [WithChangeFilter(typeof(LocalTransform))]
        private partial struct TargetScaleJob : IJobEntity
        {
            public NativeReference<float> Maximum;

            private void Execute(in LocalTransform pose) =>
                Maximum.Value = math.max(Maximum.Value, math.abs(pose.Scale));
        }

        // Flight and hit tests run in parallel; nothing one projectile does
        // in flight reaches another's. What lands or explodes is then
        // resolved in stable ID order: chunk layout changes with structural
        // updates, and stable IDs define same-tick impact order and the order
        // in which children receive IDs.
        private void FlyProjectiles(ulong tick, float deltaTime, C3CombatTerrain terrain, Entity outbox,
            C3UnitSpatialIndex spatialIndex)
        {
            using NativeArray<Entity> entities = projectiles.ToEntityArray(Allocator.TempJob);
            if (entities.Length == 0) return;
            using var flights = new NativeArray<ProjectileFlight>(entities.Length, Allocator.TempJob);
            using var outcomes = new NativeList<FlightOutcome>(entities.Length, Allocator.TempJob);
            JobHandle flight = new ProjectileFlightJob
            {
                Entities = entities, Flights = flights, Outcomes = outcomes.AsParallelWriter(),
                Tick = tick, DeltaTime = deltaTime,
                TargetReach = gameplayCatalog.Blob.Value.MaximumHitRadius * maximumTargetScale.Value,
                Catalog = gameplayCatalog.Blob, Terrain = terrain.Blob,
                Walkways = navigation.TryGetSingleton(out C3NavigationMap walkways) ? walkways.Blob : default,
                TargetCells = spatialIndex.TargetCells, Entries = spatialIndex.Grid.entries,
                EntitiesById = spatialIndex.EntitiesById, Diplomacy = diplomacy,
                States = GetComponentLookup<C3ProjectileState>(true), Poses = GetComponentLookup<LocalTransform>(true),
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Graphs = GetComponentLookup<C3ProjectileGraphRuntime>(true),
                Definitions = GetComponentLookup<C3NationUnitIndex>(true), Owners = GetComponentLookup<WorldEntityOwner>(true),
                Health = GetComponentLookup<C3Health>(true), Lives = GetComponentLookup<C3LifeState>(true),
                Walls = GetComponentLookup<C3WallPiece>(true), Bodies = GetComponentLookup<C3UnitCollisionBody>(true)
            }.Schedule(entities.Length, 16, Dependency);
            JobHandle commit = new CommitProjectileFlightsJob
            {
                Entities = entities, Flights = flights,
                States = GetComponentLookup<C3ProjectileState>(), Poses = GetComponentLookup<LocalTransform>()
            }.Schedule(entities.Length, 64, flight);
            JobHandle order = new OrderFlightOutcomesJob { Outcomes = outcomes }.Schedule(flight);
            JobHandle.CombineDependencies(commit, order).Complete();

            foreach (FlightOutcome outcome in outcomes)
            {
                // A replica flies the projectile from its last replicated
                // state; only a landing changes the flight.
                if (outcome.Landed != 0)
                {
                    if (EntityManager.HasComponent<C3ProjectileReplication>(outcome.Entity))
                        EntityManager.SetComponentEnabled<C3ProjectileReplication>(outcome.Entity, true);
                    continue;
                }
                ExplodeProjectile(outcome.Entity, outcome.Id, outcome.State, outcome.TargetId, outcome.Direct != 0,
                    outcome.Position, tick, outbox, spatialIndex);
                EntityManager.GetBuffer<C3DeferredDestruction>(outbox).Add(new C3DeferredDestruction
                {
                    Entity = outcome.Entity
                });
            }
        }

        private struct ProjectileFlight
        {
            public C3ProjectileState State;
            public LocalTransform Pose;
            public byte Flown;
        }

        // A projectile that exploded or landed this tick.
        private struct FlightOutcome
        {
            public ulong Id;
            public Entity Entity;
            // The state it explodes with, before its destruction is requested.
            public C3ProjectileState State;
            public ulong TargetId;
            public float3 Position;
            public byte Direct;
            public byte Landed;
        }

        private struct FlightOutcomeOrder : IComparer<FlightOutcome>
        {
            public int Compare(FlightOutcome left, FlightOutcome right) => left.Id.CompareTo(right.Id);
        }

        [BurstCompile]
        private struct OrderFlightOutcomesJob : IJob
        {
            public NativeList<FlightOutcome> Outcomes;

            public void Execute() => Outcomes.Sort(new FlightOutcomeOrder());
        }

        [BurstCompile]
        private struct CommitProjectileFlightsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [ReadOnly] public NativeArray<ProjectileFlight> Flights;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3ProjectileState> States;
            [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Poses;

            public void Execute(int index)
            {
                ProjectileFlight flight = Flights[index];
                if (flight.Flown == 0) return;
                States[Entities[index]] = flight.State;
                Poses[Entities[index]] = flight.Pose;
            }
        }

        [BurstCompile]
        private struct ProjectileFlightJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            [WriteOnly] public NativeArray<ProjectileFlight> Flights;
            public NativeList<FlightOutcome>.ParallelWriter Outcomes;
            public ulong Tick;
            public float DeltaTime;
            // The widest hull a target can carry, at the largest scale seen.
            public float TargetReach;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Walkways;
            [ReadOnly] public C3UnitSpatialTargetCells TargetCells;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialIndex.C3UnitSpatialEntry> Entries;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            [ReadOnly] public C3DiplomacySnapshot Diplomacy;
            [ReadOnly] public ComponentLookup<C3ProjectileState> States;
            [ReadOnly] public ComponentLookup<LocalTransform> Poses;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3ProjectileGraphRuntime> Graphs;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<C3WallPiece> Walls;
            [ReadOnly] public ComponentLookup<C3UnitCollisionBody> Bodies;

            public void Execute(int index)
            {
                Entity projectile = Entities[index];
                C3ProjectileState state = States[projectile];
                if (state.PendingDestroy != 0)
                {
                    Flights[index] = default;
                    return;
                }
                LocalTransform transform = Poses[projectile];
                byte landed = state.Landed;
                // Hull-sweep scratch, created on a projectile's first sweep.
                var candidates = default(NativeList<Entity>);
                var testedTriangles = default(UnsafeHashSet<int>);
                Advance(projectile, ref state, ref transform, ref candidates, ref testedTriangles);
                if (candidates.IsCreated) candidates.Dispose();
                if (testedTriangles.IsCreated) testedTriangles.Dispose();
                if (state.PendingDestroy == 0 && landed != state.Landed)
                {
                    Outcomes.AddNoResize(new FlightOutcome
                    {
                        Id = Identities[projectile].Id.Value, Entity = projectile, Landed = 1
                    });
                }
                Flights[index] = new ProjectileFlight { State = state, Pose = transform, Flown = 1 };
            }

            private void Advance(Entity projectile, ref C3ProjectileState state, ref LocalTransform transform,
                ref NativeList<Entity> candidates, ref UnsafeHashSet<int> testedTriangles)
            {
                const float quantum = C3ProjectileFlight.Quantum;
                if (state.Landed != 0)
                {
                    if (state.ExpirationTick == ulong.MaxValue || Tick >= state.ExpirationTick)
                    {
                        Explode(projectile, ref state, state.TargetEntityId,
                            state.TargetEntityId != 0, transform.Position);
                    }
                    return;
                }
                // The authority tick is constant across all movement quanta in
                // this update. Expiry takes precedence over every swept collision.
                if (Tick >= state.ExpirationTick)
                {
                    ulong damageTarget = GroundImpactTarget(state);
                    Explode(projectile, ref state, damageTarget, damageTarget != 0, transform.Position);
                    return;
                }
                state.ProgressRemainder += math.max(DeltaTime, 0f);
                while (state.ProgressRemainder + 0.000001f >= quantum)
                {
                    state.ProgressRemainder = math.max(
                        0f,
                        state.ProgressRemainder - quantum);
                    float3 start = transform.Position;
                    float3 velocity = state.Velocity;
                    float3 end = C3ProjectileFlight.Step(start, ref state.Velocity, state.Gravity);
                    bool hasTargetHit = TryFindImpactTarget(
                        state,
                        start,
                        end,
                        ref candidates,
                        ref testedTriangles,
                        out C3CombatEntity target,
                        out float targetProgress,
                        out bool targetHarmed);
                    bool hasTerrainHit = C3CombatMath.TryTerrainImpact(
                        ref Terrain.Value,
                        start,
                        velocity,
                        state.Gravity,
                        state.CollisionRadius,
                        out float terrainProgress,
                        out float3 terrainPosition);
                    // A bridge stops every shot as the ground does, even one that
                    // passes through objects, and takes no damage. It is struck
                    // where the step first passes below its walkway over its deck
                    // or ramp cells (C3Bridge.Stand).
                    float bridgeProgress = 0f;
                    bool hasBridgeHit = Walkways.IsCreated &&
                        C3CombatMath.TryWalkwayImpact(ref Terrain.Value, ref Walkways.Value, start, end,
                            state.CollisionRadius, out bridgeProgress) &&
                        (!hasTerrainHit || bridgeProgress < terrainProgress);
                    if (hasBridgeHit)
                    {
                        hasTerrainHit = true;
                        terrainProgress = bridgeProgress;
                        terrainPosition = math.lerp(start, end, bridgeProgress);
                    }
                    if (hasTargetHit || hasTerrainHit)
                    {
                        bool hitTarget = hasTargetHit &&
                            (!hasTerrainHit || targetProgress <= terrainProgress);
                        float3 impactPosition = hitTarget
                            ? math.lerp(start, end, targetProgress)
                            : terrainPosition;
                        ulong damageTarget = hitTarget ? targetHarmed ? target.Id : 0 :
                            hasBridgeHit ? 0 : GroundImpactTarget(state);
                        transform.Position = impactPosition;
                        if (!hitTarget && Graphs.HasComponent(projectile))
                        {
                            // The original's throws remain as landed projectiles. Infinite
                            // throws dispatch OnStopEvent on the next progress;
                            // finite throws wait for their authored lifetime.
                            state.Landed = 1;
                            state.TargetEntityId = damageTarget;
                            state.Velocity = float3.zero;
                            state.Gravity = 0;
                            state.CollisionPolicy = C3ProjectileCollisionPolicy.None;
                        }
                        else
                        {
                            Explode(projectile, ref state, damageTarget, damageTarget != 0, impactPosition);
                        }
                        return;
                    }

                    transform.Position = end;
                    transform.Rotation = C3ProjectileFlight.Rotation(state.Velocity);
                }
            }

            // The explosion itself waits for the ordered pass; the projectile
            // is destroyed after it.
            private void Explode(Entity projectile, ref C3ProjectileState state, ulong targetId, bool direct,
                float3 position)
            {
                Outcomes.AddNoResize(new FlightOutcome
                {
                    Id = Identities[projectile].Id.Value, Entity = projectile, State = state,
                    TargetId = targetId, Position = position, Direct = (byte)(direct ? 1 : 0)
                });
                state.PendingDestroy = 1;
            }

            private bool TryFindImpactTarget(
                in C3ProjectileState state,
                float3 start,
                float3 end,
                ref NativeList<Entity> candidates,
                ref UnsafeHashSet<int> testedTriangles,
                out C3CombatEntity hit,
                out float hitProgress,
                out bool harms)
            {
                hit = default;
                harms = false;
                hitProgress = float.MaxValue;
                if (state.CollisionPolicy == C3ProjectileCollisionPolicy.None)
                {
                    return false;
                }

                ref C3NationUnitCatalogBlob catalog = ref Catalog.Value;
                if (!candidates.IsCreated) candidates = new NativeList<Entity>(Allocator.Temp);
                C3HullSweep.Collect(start, end, math.max(state.CollisionRadius, TargetReach),
                    TargetCells, Entries, ref Definitions, ref catalog, ref candidates);
                bool sourceTower = EntitiesById.TryGetValue(state.SourceEntityId, out Entity source) &&
                    Definitions.TryGetComponent(source, out var sourceIndex) && sourceIndex.IsResolved &&
                    catalog.DefinitionAt(sourceIndex.BlobArrayIndex).Usage == C3ObjectUsage.Tower;
                foreach (Entity entity in candidates)
                {
                    if (!Entries.TryGetValue(entity, out C3UnitSpatialIndex.C3UnitSpatialEntry entry))
                    {
                        continue;
                    }

                    // What a shot meets is its mesh; health and owner only decide
                    // what takes the damage (an ownerless or unhurt one takes none).
                    C3CombatEntity candidate = new(entry.Id, entity);
                    if (candidate.Id == state.SourceEntityId ||
                        Lives.TryGetComponent(entity, out var life) && !life.IsAlive ||
                        (candidate.Id != state.TargetEntityId && state.TargetEntityId != 0 && state.UseOwnerDamage != 0) ||
                        !Definitions.TryGetComponent(entity, out var definitionIndex) || !definitionIndex.IsResolved)
                        continue;
                    ref C3GameplayDefinitionBlob definition = ref catalog.DefinitionAt(definitionIndex.BlobArrayIndex);
                    bool owned = Owners.TryGetComponent(entity, out var owner);
                    bool friendly = owned && !C3Diplomacy.IsHostile(in Diplomacy, state.SourceOwnerSlot, owner.SlotId.Value);
                    bool building = (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0;
                    bool ship = definition.CorpseProfile == C3CorpseProfile.Ship;
                    if (!building && (!ship || (friendly && candidate.Id != state.TargetEntityId))) continue;
                    if (friendly && sourceTower && (definition.Capabilities & C3GameplayCapabilityFlags.Wall) != 0) continue;
                    LocalTransform pose = Poses[entity];
                    if (!testedTriangles.IsCreated) testedTriangles = new UnsafeHashSet<int>(64, Allocator.Temp);
                    if (!C3CombatMath.TrySegmentMeshHit(start, end, pose, ref definition, out float progress,
                            ref testedTriangles, Walls.TryGetComponent(entity, out var wall) ? wall.Sprite : -1,
                            state.CollisionRadius + (Bodies.TryGetComponent(entity, out var body) ? body.Radius : 0.5f)))
                    {
                        continue;
                    }

                    if (progress < hitProgress ||
                        (progress == hitProgress && candidate.Id < hit.Id))
                    {
                        hit = candidate;
                        hitProgress = progress;
                        harms = owned && Health.HasComponent(entity) && Lives.HasComponent(entity);
                    }
                }

                return hit.Entity != Entity.Null;
            }

            private ulong GroundImpactTarget(in C3ProjectileState state)
            {
                if (!EntitiesById.TryGetValue(state.TargetEntityId, out Entity target) ||
                    !Definitions.TryGetComponent(target, out C3NationUnitIndex index)) return 0;
                ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(index.BlobArrayIndex);
                return state.UseOwnerDamage != 0 &&
                    (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0
                    ? state.TargetEntityId : 0;
            }
        }

        private byte ApplyImpact(
            ulong projectileId,
            in C3ProjectileState state,
            ulong impactTargetId,
            bool hasDirectHit,
            float3 position,
            ulong tick,
            Entity outbox,
            C3UnitSpatialIndex spatialIndex)
        {
            // The original resolves the projectile's stored owner ID back to a
            // handle at impact. A despawned owner becomes source-less damage.
            ulong sourceId = state.SourceEntityId;
            C3ExplosionMedium explosionMaterial = C3ExplosionMedium.Default;
            if (state.Damage > 0 && state.AreaDamagePolicy == C3AreaDamagePolicy.Full)
            {
                impactCandidates.Clear();
                bool arrow = C3WeaponKinds.IsArrow(state.WeaponKind);
                C3NationUnitCatalogReference catalog = SystemAPI.GetSingleton<C3NationUnitCatalogReference>();
                spatialIndex.CollectCircle(position.xz,
                    state.Radius + (arrow ? 0 : catalog.Blob.Value.MaximumExplosionRadius), impactCandidates);
                areaTargets.Clear();
                foreach (Entity entity in impactCandidates)
                {
                    if (!spatialIndex.TryGetEntry(entity, out C3UnitSpatialIndex.C3UnitSpatialEntry entry) ||
                        entry.Id == sourceId ||
                        !EntityManager.HasComponent<C3Health>(entity) ||
                        !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive) continue;
                    C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
                    ref C3GameplayDefinitionBlob definition = ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex);
                    if ((definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0) continue;
                    float distance = math.distance(EntityManager.GetComponentData<LocalTransform>(entity).Position.xz, position.xz);
                    if (distance >= state.Radius + (arrow ? 0f : definition.ExplosionRadius)) continue;
                    areaTargets.Add(new C3CombatEntity(entry.Id, entity));
                }
                areaTargets.Sort((left, right) => right.Id.CompareTo(left.Id));
                int limit = (int)math.floor(1 + math.square(state.Radius / 0.35f));
                int damaged = 0;
                for (int index = 0; index < areaTargets.Count && damaged < limit; index++)
                {
                    using var areaHit = AreaHitMarker.Auto();
                    var targetIndex = EntityManager.GetComponentData<C3NationUnitIndex>(areaTargets[index].Entity);
                    C3ExplosionMedium medium = catalog.Blob.Value.DefinitionAt(targetIndex.BlobArrayIndex).ExplosionMedium;
                    if (!arrow && medium != C3ExplosionMedium.Default) explosionMaterial = medium;
                    if (areaTargets[index].Id == impactTargetId && hasDirectHit) continue;
                    C3CombatOutbox.QueueDamage(EntityManager, outbox, tick, sourceId,
                        projectileId, areaTargets[index].Id, state.WeaponKind, state.Damage, position);
                    damaged++;
                }
            }
            if (state.Damage > 0)
            {
                if (hasDirectHit && spatialIndex.TryGetEntity(
                        impactTargetId,
                        out Entity target) &&
                    EntityManager.GetComponentData<C3LifeState>(target).IsAlive)
                {
                    C3CombatOutbox.QueueDamage(
                        EntityManager,
                        outbox,
                        tick,
                        sourceId,
                        projectileId,
                        impactTargetId,
                        state.WeaponKind,
                        state.Damage,
                        position);
                }
            }

            if (explosionMaterial == C3ExplosionMedium.Default &&
                spatialIndex.TryGetEntity(impactTargetId, out Entity impacted))
            {
                var index = EntityManager.GetComponentData<C3NationUnitIndex>(impacted);
                explosionMaterial = SystemAPI.GetSingleton<C3NationUnitCatalogReference>()
                    .Blob.Value.DefinitionAt(index.BlobArrayIndex).ExplosionMedium;
            }
            ref C3CombatTerrainBlob impactTerrain = ref terrains.GetSingleton<C3CombatTerrain>().Blob.Value;
            bool waterContact = C3CombatMath.TouchesWater(ref impactTerrain, position, state.CollisionRadius);
            int collisionTag = 0;
            if (SystemAPI.TryGetSingleton(out C3NavigationMap map) &&
                C3NavigationMapQueries.TryWorldToCell(ref map.Blob.Value, position, out C3NavigationCell cell))
            {
                var obstacles = World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
                collisionTag = C3NavigationMapQueries.GetTag(ref map.Blob.Value,
                    obstacles == null ? default : obstacles.DynamicTags, cell);
            }
            if (explosionMaterial == C3ExplosionMedium.Default)
                explosionMaterial = waterContact ? C3ExplosionMedium.Water :
                    collisionTagsReady && (collisionTag == collisionBuilding || collisionTag == collisionWall)
                        ? C3ExplosionMedium.Building : C3ExplosionMedium.Grass;
            bool terrainContact = !waterContact && (collisionTagsReady ? collisionTag == collisionTerrain :
                position.y <= C3CombatMath.SurfaceHeight(ref impactTerrain,
                    navigation.TryGetSingleton(out C3NavigationMap walkways) ? walkways.Blob : default, position.xz) +
                state.CollisionRadius + 0.0025f);
            C3CombatOutbox.Emit(
                EntityManager,
                outbox,
                tick,
                C3CombatEventKind.Impact,
                state.SourceEntityId,
                impactTargetId,
                position,
                state.WeaponSlot,
                (uint)explosionMaterial | (terrainContact ? 0x100u : 0u), state.Seed);
            return (byte)explosionMaterial;
        }
    }

}
