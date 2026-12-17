// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using System.Collections.Generic;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatProjectileSystem
    {
        [C3SnapshotRow("combat-fragment-launch")]
        private struct FragmentLaunch
        {
            public C3ProjectileState State;
            public C3ProjectileGraphRuntime Graph;
            public float3 Position;
        }

        private struct FragmentFlight
        {
            public Entity Entity;
            public ulong Id;
            public C3ProjectileState State;
            public C3ProjectileGraphRuntime Graph;
            public LocalTransform Pose;
            public int StreamIndex;
            public byte Landed;
            public byte Force;
        }

        private ulong fragmentProjectionTick = ulong.MaxValue;
        private int fragmentProjectedDamageCount;
        private NativeList<Entity> fragmentImpacts = new(Allocator.Persistent);
        private NativeList<Entity> fragmentTouched = new(Allocator.Persistent);
        private NativeList<C3CombatEntity> fragmentCandidates = new(Allocator.Persistent);
        private NativeList<FragmentLaunch> fragmentLaunches = new(Allocator.Persistent);
        private NativeList<FragmentFlight> overflowFragments = new(Allocator.Persistent);
        private NativeList<C3CombatEvent> fragmentEvents = new(Allocator.Persistent);
        private NativeList<C3DamageRequest> fragmentDamage = new(Allocator.Persistent);
        private NativeParallelHashMap<Entity, C3Health> fragmentHealth = new(256, Allocator.Persistent);
        private NativeParallelHashMap<ulong, C3DefinitionResearch> emptyFragmentResearch = new(1, Allocator.Persistent);

        private bool FlushFragments(ulong tick, C3CombatTerrain terrain, Entity outbox, C3UnitSpatialIndex spatialIndex)
        {
            if (fragmentLaunches.IsEmpty) return false;
            using var pending = fragmentLaunches.ToArray(Allocator.Temp);
            fragmentLaunches.Clear();
            using var points = new NativeList<FragmentLaunch>(Allocator.Temp);
            using var other = new NativeList<FragmentLaunch>(Allocator.Temp);
            foreach (var launch in pending)
                if (gameplayCatalog.Blob.Value.Projectiles[launch.State.Node].Propagation == C3ProjectilePropagation.Simulated)
                    points.Add(launch);
                else other.Add(launch);
            int maximum = gameplayCatalog.Blob.Value.ExplosionParameters.MaximumSimulatedPoints;
            if (points.Length > 0 && maximum <= 0)
                throw new System.InvalidOperationException("The exported simulated-point limit is missing.");
            int active = simulatedPoints.CalculateEntityCount();
            int excess = math.max(0, active + points.Length - maximum);
            if (excess > 0 && active > 0)
            {
                using var oldest = simulatedPoints.ToEntityArray(Allocator.Temp);
                oldest.Sort(new EntityIdOrder { Identities = GetComponentLookup<WorldEntityIdentity>(true) });
                int forced = math.min(excess, active);
                for (int index = 0; index < forced; index++)
                {
                    var state = EntityManager.GetComponentData<C3ProjectileState>(oldest[index]);
                    state.ExpirationTick = tick;
                    EntityManager.SetComponentData(oldest[index], state);
                }
                // The original settles an occupied slot before overwriting it.
                AdvanceFragments(tick, 0, terrain, outbox, spatialIndex);
                excess -= forced;
            }
            for (int index = 0; index < excess; index++)
            {
                var launch = points[index];
                overflowFragments.Add(new FragmentFlight
                {
                    Id = AllocateProjectileId(), State = launch.State, Graph = launch.Graph,
                    Pose = LocalTransform.FromPosition(launch.Position), Force = 1
                });
            }
            CreateFragmentBatch(points.AsArray().GetSubArray(excess, points.Length - excess), simulatedArchetype);
            CreateFragmentBatch(other.AsArray(), fragmentArchetype);
            if (!overflowFragments.IsEmpty) return true;
            foreach (var launch in other)
                if (gameplayCatalog.Blob.Value.Projectiles[launch.State.Node].Propagation != C3ProjectilePropagation.Debris)
                    return true;
            return false;
        }

        private void CreateFragmentBatch(NativeArray<FragmentLaunch> launches, EntityArchetype archetype)
        {
            if (launches.Length == 0) return;
            using var entities = new NativeArray<Entity>(launches.Length, Allocator.Temp);
            EntityManager.CreateEntity(archetype, entities);
            for (int index = 0; index < launches.Length; index++)
            {
                var launch = launches[index];
                var propagation = gameplayCatalog.Blob.Value.Projectiles[launch.State.Node].Propagation;
                Entity entity = entities[index];
                EntityManager.SetComponentData(entity, new WorldEntityIdentity { Id = new WorldEntityId(AllocateProjectileId()) });
                EntityManager.SetComponentData(entity, launch.State);
                EntityManager.SetComponentData(entity, launch.Graph);
                EntityManager.SetComponentData(entity, LocalTransform.FromPositionRotation(launch.Position, C3ProjectileFlight.Rotation(launch.State.Velocity)));
                EntityManager.SetComponentData(entity, new C3ExplosionFlight
                {
                    Kind = propagation == C3ProjectilePropagation.Simulated ? C3DeathExplosionKind.Fragment :
                        propagation == C3ProjectilePropagation.Debris ? C3DeathExplosionKind.Debris : C3DeathExplosionKind.Blast
                });
            }
        }

        private struct EntityIdOrder : IComparer<Entity>
        {
            public ComponentLookup<WorldEntityIdentity> Identities;
            public int Compare(Entity left, Entity right) => Identities[left].Id.Value.CompareTo(Identities[right].Id.Value);
        }

        private void AdvanceFragments(ulong tick, float deltaTime,
            C3CombatTerrain terrain, Entity outbox, C3UnitSpatialIndex spatialIndex)
        {
            if (fragments.IsEmpty && overflowFragments.IsEmpty) return;
            using var entities = fragments.ToEntityArray(Allocator.TempJob);
            using var flights = new NativeArray<FragmentFlight>(entities.Length + overflowFragments.Length, Allocator.TempJob);
            var flightStorage = flights;
            for (int index = 0; index < overflowFragments.Length; index++) flightStorage[entities.Length + index] = overflowFragments[index];
            overflowFragments.Clear();
            using var candidates = new NativeStream(flights.Length, Allocator.TempJob);
            fragmentImpacts.Clear();
            fragmentDamage.Clear();
            fragmentEvents.Clear();
            // Removal costs only the entities touched by the previous fold.
            if (fragmentProjectionTick != tick)
            {
                foreach (Entity touched in fragmentTouched) fragmentHealth.Remove(touched);
                fragmentTouched.Clear();
                fragmentProjectionTick = tick;
                fragmentProjectedDamageCount = 0;
            }
            bool peace = !fragmentPeacePeriods.IsEmpty && !fragmentTerritories.IsEmpty &&
                fragmentPeacePeriods.GetSingleton<C3PeacePeriod>().IsActive(tick);
            BlobAssetReference<C3CombatTerritoryBlob> territory = peace
                ? fragmentTerritories.GetSingleton<C3CombatTerritoryGrid>().Blob
                : default;
            var projection = new C3CombatDamageProjection
            {
                Owners = GetComponentLookup<WorldEntityOwner>(true), Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Construction = GetComponentLookup<C3ConstructionSite>(true), Activities = GetComponentLookup<C3UnitActivity>(true),
                Squads = GetComponentLookup<C3SquadRuntime>(true), Random = GetComponentLookup<C3CombatRandom>(true),
                Research = researchStats.IsCreated ? researchStats : emptyFragmentResearch
            };
            var flight = new FragmentFlightJob
            {
                Entities = entities, Flights = flights, Tick = tick, DeltaTime = deltaTime,
                Catalog = gameplayCatalog.Blob, Terrain = terrain.Blob,
                Walkways = navigation.TryGetSingleton(out C3NavigationMap walkways) ? walkways.Blob : default,
                States = GetComponentLookup<C3ProjectileState>(true), Poses = GetComponentLookup<LocalTransform>(true),
                Graphs = GetComponentLookup<C3ProjectileGraphRuntime>(true), Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Definitions = projection.Definitions, Health = GetComponentLookup<C3Health>(true), Lives = GetComponentLookup<C3LifeState>(true),
                LifeRequests = GetBufferLookup<C3LifeRequest>(true), Cells = spatialIndex.Grid.cells, Entries = spatialIndex.Grid.entries,
                Candidates = candidates.AsWriter()
            }.Schedule(flights.Length, 32, Dependency);
            var queuedDamage = EntityManager.GetBuffer<C3DamageRequest>(outbox).AsNativeArray();
            new FragmentLandingJob
            {
                PendingDamage = queuedDamage.GetSubArray(fragmentProjectedDamageCount, queuedDamage.Length - fragmentProjectedDamageCount),
                Flights = flights, Candidates = candidates.AsReader(), Tick = tick, Catalog = gameplayCatalog.Blob, TerrainForEvents = terrain.Blob,
                Health = GetComponentLookup<C3Health>(true), HealthRequests = GetBufferLookup<C3HealthRequest>(true),
                Lives = GetComponentLookup<C3LifeState>(true), LifeRequests = GetBufferLookup<C3LifeRequest>(true),
                Poses = GetComponentLookup<LocalTransform>(true), Projection = projection,
                EntitiesById = spatialIndex.EntitiesById, Projected = fragmentHealth, Touched = fragmentTouched,
                SortedCandidates = fragmentCandidates, Impacts = fragmentImpacts, Damage = fragmentDamage,
                Children = fragmentLaunches, Events = fragmentEvents, Peace = peace,
                Territory = territory, Diplomacy = diplomacy
            }.Schedule(flight).Complete();
            // Flight integration and spatial queries are parallel. The ordered
            // fold only resolves the short candidate lists and pending health.
            new CommitFragmentFlightsJob
            {
                Flights = flights, States = GetComponentLookup<C3ProjectileState>(), Poses = GetComponentLookup<LocalTransform>()
            }.Schedule(flights.Length, 32).Complete();
            EntityManager.GetBuffer<C3DamageRequest>(outbox).AddRange(fragmentDamage.AsArray());
            fragmentProjectedDamageCount = EntityManager.GetBuffer<C3DamageRequest>(outbox).Length;
            EntityManager.GetBuffer<C3CombatEvent>(outbox).AddRange(fragmentEvents.AsArray());
            EntityManager.DestroyEntity(fragmentImpacts.AsArray());
        }

        [BurstCompile]
        private struct FragmentFlightJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Entities;
            public NativeArray<FragmentFlight> Flights;
            public ulong Tick;
            public float DeltaTime;
            public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            public BlobAssetReference<C3NavigationMapBlob> Walkways;
            [ReadOnly] public ComponentLookup<C3ProjectileState> States;
            [ReadOnly] public ComponentLookup<LocalTransform> Poses;
            [ReadOnly] public ComponentLookup<C3ProjectileGraphRuntime> Graphs;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public BufferLookup<C3LifeRequest> LifeRequests;
            [ReadOnly] public C3UnitSpatialCells Cells;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialIndex.C3UnitSpatialEntry> Entries;
            public NativeStream.Writer Candidates;

            public void Execute(int index)
            {
                FragmentFlight flight = index < Entities.Length ? new FragmentFlight
                {
                    Entity = Entities[index], Id = Identities[Entities[index]].Id.Value,
                    State = States[Entities[index]], Graph = Graphs[Entities[index]], Pose = Poses[Entities[index]]
                } : Flights[index];
                flight.StreamIndex = index;
                var state = flight.State;
                var pose = flight.Pose;
                var propagation = Catalog.Value.Projectiles[state.Node].Propagation;
                bool landed = false;
                if (propagation == C3ProjectilePropagation.Simulated)
                {
                    if (state.ProgressRemainder == 0)
                    {
                        pose.Position = C3SimulatedFragments.Landing(pose.Position, state.Seed, Catalog.Value.ExplosionParameters, out float delay);
                        pose.Position.y = C3CombatMath.SurfaceHeight(ref Terrain.Value, Walkways, pose.Position.xz);
                        if (state.ExpirationTick == ulong.MaxValue)
                            state.ExpirationTick = state.SpawnTick + (ulong)math.ceil(delay / C3ProjectileFlight.Quantum);
                        state.ProgressRemainder = 1;
                    }
                    landed = flight.Force != 0 || Tick >= state.ExpirationTick;
                }
                else if (propagation != C3ProjectilePropagation.Debris) landed = true;
                else
                {
                    state.ProgressRemainder += DeltaTime;
                    while (state.ProgressRemainder + 0.000001f >= C3ProjectileFlight.Quantum)
                    {
                        state.ProgressRemainder = math.max(0, state.ProgressRemainder - C3ProjectileFlight.Quantum);
                        float3 velocity = state.Velocity;
                        float3 end = C3ProjectileFlight.Step(pose.Position, ref state.Velocity, state.Gravity);
                        if (C3CombatMath.TryTerrainImpact(ref Terrain.Value, pose.Position, velocity,
                                state.Gravity, state.CollisionRadius, out _, out float3 impact))
                        {
                            pose.Position = impact;
                            landed = true;
                            break;
                        }
                        pose.Position = end;
                        pose.Rotation = C3ProjectileFlight.Rotation(state.Velocity);
                    }
                    landed |= Tick >= state.ExpirationTick;
                }
                flight.State = state;
                flight.Pose = pose;
                flight.Landed = landed ? (byte)1 : (byte)0;
                Flights[index] = flight;
                Candidates.BeginForEachIndex(index);
                if (landed && state.Damage > 0)
                {
                    float radius = state.Radius + (propagation == C3ProjectilePropagation.Simulated ? 0 : Catalog.Value.MaximumExplosionRadius);
                    var range = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(pose.Position.xz - radius, pose.Position.xz + radius);
                    for (int row = range.Minimum.y; row <= range.Maximum.y; row++)
                    for (int column = range.Minimum.x; column <= range.Maximum.x; column++)
                    {
                        if (!Cells.TryGetValue(C3UnitSpatialGrid.CellKey(new int2(column, row)), out var cell)) continue;
                        foreach (Entity candidate in cell)
                        {
                            ulong id = Entries[candidate].Id;
                            if (id == state.SourceEntityId || !Health.HasComponent(candidate) || !Lives[candidate].IsAlive ||
                                (LifeRequests.HasBuffer(candidate) && LifeRequests[candidate].Length > 0)) continue;
                            ref var definition = ref Catalog.Value.DefinitionAt(Definitions[candidate].BlobArrayIndex);
                            if ((definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0 ||
                                math.distance(Poses[candidate].Position.xz, pose.Position.xz) >= state.Radius + definition.ExplosionRadius) continue;
                            Candidates.Write(new C3CombatEntity(id, candidate));
                        }
                    }
                }
                Candidates.EndForEachIndex();
            }
        }

        [BurstCompile]
        private struct CommitFragmentFlightsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<FragmentFlight> Flights;
            // Every flight owns a distinct entity; synthetic overflow has none.
            [NativeDisableParallelForRestriction] public ComponentLookup<C3ProjectileState> States;
            [NativeDisableParallelForRestriction] public ComponentLookup<LocalTransform> Poses;
            public void Execute(int index)
            {
                var flight = Flights[index];
                if (flight.Entity == Entity.Null) return;
                States[flight.Entity] = flight.State;
                Poses[flight.Entity] = flight.Pose;
            }
        }

        [BurstCompile]
        private struct FragmentLandingJob : IJob
        {
            public NativeArray<FragmentFlight> Flights;
            public NativeStream.Reader Candidates;
            [ReadOnly] public NativeArray<C3DamageRequest> PendingDamage;
            public ulong Tick;
            public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public BufferLookup<C3HealthRequest> HealthRequests;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public BufferLookup<C3LifeRequest> LifeRequests;
            [ReadOnly] public ComponentLookup<LocalTransform> Poses;
            public C3CombatDamageProjection Projection;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            public BlobAssetReference<C3CombatTerritoryBlob> Territory;
            public bool Peace;
            public C3DiplomacySnapshot Diplomacy;
            public NativeParallelHashMap<Entity, C3Health> Projected;
            public NativeList<Entity> Touched;
            public NativeList<C3CombatEntity> SortedCandidates;
            public NativeList<Entity> Impacts;
            public NativeList<C3DamageRequest> Damage;
            public NativeList<FragmentLaunch> Children;
            public NativeList<C3CombatEvent> Events;

            public void Execute()
            {
                foreach (var request in PendingDamage)
                {
                    if (!EntitiesById.TryGetValue(request.TargetEntityId, out Entity target) ||
                        !Health.HasComponent(target) || !Lives[target].IsAlive ||
                        (LifeRequests.HasBuffer(target) && LifeRequests[target].Length > 0)) continue;
                    EntitiesById.TryGetValue(request.SourceEntityId, out Entity source);
                    ProjectDamage(request, source, target);
                }
                Flights.Sort(new FlightOrder());
                foreach (var flight in Flights)
                {
                    if (flight.Landed == 0) continue;
                    SortedCandidates.Clear();
                    int count = Candidates.BeginForEachIndex(flight.StreamIndex);
                    for (int index = 0; index < count; index++) SortedCandidates.Add(Candidates.Read<C3CombatEntity>());
                    Candidates.EndForEachIndex();
                    SortedCandidates.Sort(new CandidateOrder());
                    int limit = (int)math.floor(1 + math.square(flight.State.Radius / Catalog.Value.ExplosionParameters.TargetLimitRadius));
                    int hit = 0;
                    ulong previous = 0;
                    foreach (var candidate in SortedCandidates)
                    {
                        if (candidate.Id == previous) continue;
                        previous = candidate.Id;
                        if (hit >= limit) break;
                        C3Health health = Remaining(candidate.Entity);
                        if (health.CurrentHitPoints <= 0) continue;
                        var request = new C3DamageRequest
                        {
                            Tick = Tick, SourceEntityId = flight.State.SourceEntityId, ProjectileEntityId = flight.Id,
                            TargetEntityId = candidate.Id, WeaponKind = flight.State.WeaponKind,
                            RawDamage = flight.State.Damage, Position = flight.Pose.Position
                        };
                        EntitiesById.TryGetValue(request.SourceEntityId, out Entity source);
                        ProjectDamage(request, source, candidate.Entity);
                        Damage.Add(request);
                        hit++;
                    }
                    ref var node = ref Catalog.Value.Projectiles[flight.State.Node];
                    bool waterContact = C3CombatMath.TouchesWater(ref TerrainForEvents.Value,
                        flight.Pose.Position, flight.State.CollisionRadius);
                    if (node.Propagation != C3ProjectilePropagation.Simulated)
                    {
                        var random = new Random(flight.State.Seed);
                        for (int group = 0; group < 2; group++)
                        {
                            ref var children = ref (group == 0
                                ? ref node.CustomExplosions[(int)(waterContact ? C3ExplosionMedium.Water : C3ExplosionMedium.Grass)]
                                : ref node.Children);
                            if (children.Nodes.Length == 0) continue;
                            int childCount = random.NextInt(children.Minimum, children.Maximum + 1);
                            for (int index = 0; index < childCount; index++)
                            {
                                int childNode = children.Nodes[random.NextInt(children.Nodes.Length)];
                                var state = flight.State;
                                ref var child = ref Catalog.Value.Projectiles[childNode];
                                state.Node = childNode;
                                state.Seed = random.NextUInt(1, uint.MaxValue);
                                state.Damage = child.Damage;
                                state.Radius = child.Radius;
                                state.Gravity = child.Gravity;
                                state.Velocity = float3.zero;
                                state.ProgressRemainder = 0;
                                state.SpawnTick = Tick;
                                state.ExpirationTick = ulong.MaxValue;
                                state.TargetEntityId = 0;
                                if (child.Propagation == C3ProjectilePropagation.Simulated) state.WeaponKind = C3WeaponKind.None;
                                var graph = flight.Graph;
                                graph.NodeIndex = childNode;
                                Children.Add(new FragmentLaunch { State = state, Graph = graph, Position = flight.Pose.Position });
                            }
                        }
                    }
                    if (node.Propagation == C3ProjectilePropagation.Simulated)
                    {
                        // Invisible land points have no presentation event. Water
                        // landings carry one small splash, without graph traversal.
                        if (waterContact)
                            Events.Add(new C3CombatEvent
                            {
                                Tick = Tick, Kind = C3CombatEventKind.Impact, SourceEntityId = flight.State.SourceEntityId,
                                Position = flight.Pose.Position, WeaponSlot = flight.State.WeaponSlot,
                                Data = (uint)C3ExplosionMedium.Water | 0x200u, Seed = flight.State.Seed
                            });
                    }
                    if (flight.Entity != Entity.Null) Impacts.Add(flight.Entity);
                }
            }

            public BlobAssetReference<C3CombatTerrainBlob> TerrainForEvents;

            private void ProjectDamage(in C3DamageRequest request, Entity source, Entity target)
            {
                var health = Remaining(target);
                if (health.CurrentHitPoints <= 0) return;
                var disposition = PeaceDisposition(source, target);
                if (disposition == C3PeaceDamageDisposition.Apply)
                {
                    int damage = Projection.Resolve(request, source, target, health, ref Catalog.Value);
                    health.CurrentHitPoints = math.max(0, health.CurrentHitPoints - damage);
                    Store(target, health);
                }
                else if (disposition is C3PeaceDamageDisposition.KillSource or C3PeaceDamageDisposition.KillTarget)
                {
                    Entity intruder = disposition == C3PeaceDamageDisposition.KillSource ? source : target;
                    if (Lives[intruder].IsAlive && (!LifeRequests.HasBuffer(intruder) || LifeRequests[intruder].Length == 0))
                    {
                        var killed = Remaining(intruder);
                        killed.CurrentHitPoints = 0;
                        Store(intruder, killed);
                    }
                }
            }

            private C3Health Remaining(Entity entity)
            {
                if (Projected.TryGetValue(entity, out var value)) return value;
                var health = Health[entity];
                return HealthRequests.HasBuffer(entity) ? health.ApplyRequests(HealthRequests[entity]) : health;
            }

            private void Store(Entity entity, C3Health health)
            {
                if (!Projected.ContainsKey(entity))
                {
                    if (Touched.Length == Projected.Capacity) Projected.Capacity *= 2;
                    Touched.Add(entity);
                }
                Projected[entity] = health;
            }

            private C3PeaceDamageDisposition PeaceDisposition(Entity source, Entity target)
            {
                if (!Peace) return C3PeaceDamageDisposition.Apply;
                bool valid = source != Entity.Null && Projection.Owners.HasComponent(source) && Projection.Owners.HasComponent(target);
                if (!valid) return C3CombatPeaceRules.Decide(false, false, false, false);
                uint sourceOwner = Projection.Owners[source].SlotId.Value;
                uint targetOwner = Projection.Owners[target].SlotId.Value;
                return C3CombatPeaceRules.Decide(true, Diplomacy.IsHostile(sourceOwner, targetOwner),
                    Territory.Value.IsForeign(Poses[source].Position.xz, sourceOwner),
                    Territory.Value.IsForeign(Poses[target].Position.xz, targetOwner));
            }

            private struct FlightOrder : IComparer<FragmentFlight>
            {
                public int Compare(FragmentFlight left, FragmentFlight right)
                {
                    int order = left.State.SourceEntityId.CompareTo(right.State.SourceEntityId);
                    return order != 0 ? order : left.Id.CompareTo(right.Id);
                }
            }
            private struct CandidateOrder : IComparer<C3CombatEntity>
            {
                public int Compare(C3CombatEntity left, C3CombatEntity right) => right.Id.CompareTo(left.Id);
            }
        }
    }
}
