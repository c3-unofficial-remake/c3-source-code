// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3CombatProjectileSystem))]
    [UpdateBefore(typeof(C3ServerSettleSystemGroup))]
    public partial class C3CombatDamageResolutionSystem : SystemBase
    {
        private NativeList<C3DamageRequest> requests;
        private NativeHashMap<Entity, C3Health> projectedHealth;
        private NativeReference<ResolveStop> stop;
        private NativeParallelHashMap<ulong, C3DefinitionResearch> noResearch;
        private EntityQuery catalogs;
        private EntityQuery outboxes;
        private EntityQuery peacePeriods;
        private EntityQuery territories;
        private EntityQuery wallPieces;

        private EntityQuery diplomacyMasks;
        private C3DiplomacySnapshot diplomacy;

        protected override void OnCreate()
        {
            requests = new NativeList<C3DamageRequest>(256, Allocator.Persistent);
            projectedHealth = new NativeHashMap<Entity, C3Health>(256, Allocator.Persistent);
            stop = new NativeReference<ResolveStop>(Allocator.Persistent);
            noResearch = new NativeParallelHashMap<ulong, C3DefinitionResearch>(0, Allocator.Persistent);
            CreateEmptyTopology();
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            navigationMaps = GetEntityQuery(ComponentType.ReadOnly<C3NavigationMap>(),
                ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
            catalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            outboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            peacePeriods = GetEntityQuery(ComponentType.ReadOnly<C3PeacePeriod>());
            territories = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerritoryGrid>());
            wallPieces = GetEntityQuery(ComponentType.ReadOnly<C3WallPiece>(),
                ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3LifeState>());
            RequireForUpdate(outboxes);
        }

        protected override void OnDestroy()
        {
            requests.Dispose();
            projectedHealth.Dispose();
            stop.Dispose();
            noResearch.Dispose();
            DestroyEmptyTopology();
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

            Entity outbox = outboxes.GetSingletonEntity();
            DynamicBuffer<C3DamageRequest> pending = EntityManager.GetBuffer<
                C3DamageRequest>(outbox);
            if (pending.Length == 0)
            {
                return;
            }

            ReadRetaliationRegions();

            // Projection is only for folding multiple hits in this pass. It
            // must never leak a previous tick's health into a new batch.
            projectedHealth.Clear();
            requests.Clear();
            requests.AddRange(pending.AsNativeArray());
            pending.Clear();
            requests.Sort(new DamageOrder());
            NativeParallelHashMap<ulong, C3DefinitionResearch> research =
                SystemAPI.TryGetSingleton(out C3ResearchStatsTable researchTable) && researchTable.Stats.IsCreated
                    ? researchTable.Stats
                    : noResearch;
            C3UnitSpatialIndex spatialIndex = World
                .GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;
            bool peace = !peacePeriods.IsEmpty && !territories.IsEmpty;
            C3PeacePeriod peacePeriod = peace ? peacePeriods.GetSingleton<C3PeacePeriod>() : default;

            // Burst resolves the batch in order. It hands a request back
            // only for what needs managed state (the peace territory, a wall
            // breach) and resumes after it, so the order stays the same.
            int next = 0;
            bool peaceDecided = false;
            while (next < requests.Length)
            {
                new ResolveJob
                {
                    Requests = requests.AsArray(),
                    Start = next,
                    PeaceDecided = peaceDecided,
                    Peace = peace,
                    PeacePeriod = peacePeriod,
                    Stop = stop,
                    ProjectedHealth = projectedHealth,
                    Catalog = catalog.Blob,
                    EntitiesById = spatialIndex.EntitiesById,
                    Projection = new C3CombatDamageProjection
                    {
                        Owners = GetComponentLookup<WorldEntityOwner>(true),
                        Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                        Construction = GetComponentLookup<C3ConstructionSite>(true),
                        Activities = GetComponentLookup<C3UnitActivity>(true),
                        Squads = GetComponentLookup<C3SquadRuntime>(true),
                        Random = GetComponentLookup<C3CombatRandom>(true),
                        Research = research
                    },
                    Diplomacy = diplomacy,
                    HasTopology = hasRetaliationTopology,
                    RetaliationMap = retaliationMap.Blob,
                    RetaliationTopology = retaliationTopology,
                    Health = GetComponentLookup<C3Health>(true),
                    Life = GetComponentLookup<C3LifeState>(true),
                    Writer = CreateWriter(),
                    Owners = GetComponentLookup<WorldEntityOwner>(true),
                    KillCounts = GetComponentLookup<C3UnitKillCount>(),
                    CombatReplication = GetComponentLookup<C3CombatReplication>(),
                    WallPieces = GetComponentLookup<C3WallPiece>(true),
                    Policies = GetComponentLookup<C3CombatPolicy>(true),
                    Transforms = GetComponentLookup<LocalTransform>(true),
                    Recipients = C3OrderCommands.RecipientLookups.Create(ref CheckedStateRef)
                }.Run();

                ResolveStop result = stop.Value;
                if (result.Kind == ResolveStopKind.Done) break;
                C3DamageRequest request = requests[result.Index];
                spatialIndex.TryGetEntity(request.TargetEntityId, out Entity target);
                if (result.Kind == ResolveStopKind.Peace)
                {
                    Entity source = Entity.Null;
                    if (request.SourceEntityId != 0)
                        spatialIndex.TryGetEntity(request.SourceEntityId, out source);
                    peaceDecided = !ApplyPeaceBoundary(request, source, target, ref catalog.Blob.Value);
                    next = peaceDecided ? result.Index : result.Index + 1;
                    continue;
                }

                Breach(target, request, ref catalog.Blob.Value);
                next = result.Index + 1;
                peaceDecided = false;
            }

            NoteBurners(spatialIndex, ref catalog.Blob.Value);
        }

        // Who set an enemy building burning: the last enemy that hit it,
        // which a burn-out credits; a fire arrow that brings one down counts
        // for its shooter at once.
        private void NoteBurners(C3UnitSpatialIndex spatialIndex, ref C3NationUnitCatalogBlob catalog)
        {
            C3AchievementFactSystem? facts = World.GetExistingSystemManaged<C3AchievementFactSystem>();
            if (facts == null) return;
            foreach (C3DamageRequest request in requests)
            {
                if (request.SourceEntityId == 0 ||
                    !spatialIndex.TryGetEntity(request.TargetEntityId, out Entity target) ||
                    !spatialIndex.TryGetEntity(request.SourceEntityId, out Entity source) ||
                    !EntityManager.HasComponent<WorldEntityOwner>(source) ||
                    !EntityManager.HasComponent<WorldEntityOwner>(target) ||
                    !EntityManager.HasComponent<C3NationUnitIndex>(target)) continue;
                C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(target);
                if (!index.IsResolved || index.BlobArrayIndex >= catalog.NationUnits.Length ||
                    (catalog.DefinitionAt(index.BlobArrayIndex).Capabilities & C3GameplayCapabilityFlags.Building) == 0) continue;
                uint attacker = EntityManager.GetComponentData<WorldEntityOwner>(source).SlotId.Value;
                if (!diplomacy.IsHostile(attacker, EntityManager.GetComponentData<WorldEntityOwner>(target).SlotId.Value)) continue;
                ulong building = request.TargetEntityId;
                bool killed = EntityManager.HasBuffer<C3LifeRequest>(target) &&
                    EntityManager.GetBuffer<C3LifeRequest>(target, true) is { Length: > 0 } deaths &&
                    deaths[0].SourceEntityId == request.SourceEntityId;
                if (killed && request.WeaponKind == C3WeaponKind.FireArrow)
                {
                    facts.Forget(building);
                    facts.Report(new PlayerSlotId(attacker), new C3AchievementFact(C3AchievementFactKind.BuildingBurnt));
                }
                else if (!killed) facts.Hit(building, attacker);
            }
        }

        private enum ResolveStopKind : byte
        {
            Done,
            Peace,
            Breach
        }

        private struct ResolveStop
        {
            public int Index;
            public ResolveStopKind Kind;
        }

        // Stable world IDs define same-tick order independently of ECS chunk
        // iteration and projectile traversal. Exact ties have identical effects.
        private struct DamageOrder : IComparer<C3DamageRequest>
        {
            public int Compare(C3DamageRequest left, C3DamageRequest right)
            {
                int order = left.Tick.CompareTo(right.Tick);
                if (order != 0) return order;
                order = left.SourceEntityId.CompareTo(right.SourceEntityId);
                if (order != 0) return order;
                order = left.ProjectileEntityId.CompareTo(right.ProjectileEntityId);
                if (order != 0) return order;
                order = left.TargetEntityId.CompareTo(right.TargetEntityId);
                if (order != 0) return order;
                order = ((int)left.WeaponKind).CompareTo((int)right.WeaponKind);
                return order != 0 ? order : left.RawDamage.CompareTo(right.RawDamage);
            }
        }

        [BurstCompile]
        private partial struct ResolveJob : IJob
        {
            [ReadOnly] public NativeArray<C3DamageRequest> Requests;
            public int Start;
            // The managed side found that the peace boundary lets the
            // request at Start through.
            public bool PeaceDecided;
            public bool Peace;
            public C3PeacePeriod PeacePeriod;
            public NativeReference<ResolveStop> Stop;
            public NativeHashMap<Entity, C3Health> ProjectedHealth;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            public C3CombatDamageProjection Projection;
            [ReadOnly] public C3DiplomacySnapshot Diplomacy;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            public DamageWriter Writer;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            public ComponentLookup<C3UnitKillCount> KillCounts;
            public ComponentLookup<C3CombatReplication> CombatReplication;
            [ReadOnly] public ComponentLookup<C3WallPiece> WallPieces;

            public void Execute()
            {
                ref C3NationUnitCatalogBlob catalog = ref Catalog.Value;
                for (int index = Start; index < Requests.Length; index++)
                {
                    C3DamageRequest request = Requests[index];
                    if (!EntitiesById.TryGetValue(request.TargetEntityId, out Entity target) ||
                        !Health.HasComponent(target) ||
                        !Life[target].IsAlive ||
                        Writer.HasPendingDeath(target))
                    {
                        continue;
                    }

                    Entity source = Entity.Null;
                    if (request.SourceEntityId != 0)
                        EntitiesById.TryGetValue(request.SourceEntityId, out source);

                    if (Peace && PeacePeriod.IsActive(request.Tick) && !(index == Start && PeaceDecided))
                    {
                        Stop.Value = new ResolveStop { Index = index, Kind = ResolveStopKind.Peace };
                        return;
                    }

                    ref C3GameplayDefinitionBlob definition = ref Writer.Definition(target, ref catalog);
                    C3Health durability = ProjectedHealth.TryGetValue(target, out C3Health previous)
                        ? previous
                        : Health[target].ApplyRequests(Writer.HealthRequests[target]);
                    int damage = Projection.Resolve(request, source, target, durability, ref catalog);
                    int nextHitPoints = math.max(0, durability.CurrentHitPoints - damage);
                    durability.CurrentHitPoints = nextHitPoints;
                    ProjectedHealth[target] = durability;
                    Writer.QueueHealthDelta(target, -damage);
                    if (nextHitPoints > 0)
                    {
                        Retaliate(request, source, target, ref definition, ref catalog);
                        continue;
                    }

                    // Sourced lethal damage counts once, including buildings and
                    // friendly splash, before OnDeath, as in the original.
                    if (source != Entity.Null && KillCounts.HasComponent(source))
                    {
                        C3UnitKillCount kills = KillCounts[source];
                        kills.Value = checked(kills.Value + 1);
                        KillCounts[source] = kills;
                        CombatReplication.SetComponentEnabled(source, true);
                    }

                    Writer.Kill(target, request.Tick, request.SourceEntityId, ref definition);
                    if (WallPieces.HasComponent(target))
                    {
                        Stop.Value = new ResolveStop { Index = index, Kind = ResolveStopKind.Breach };
                        return;
                    }
                }

                Stop.Value = new ResolveStop { Index = Requests.Length, Kind = ResolveStopKind.Done };
            }
        }

        private DamageWriter CreateWriter() => new()
        {
            Death = catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value.Death,
            Identities = GetComponentLookup<WorldEntityIdentity>(true),
            Definitions = GetComponentLookup<C3NationUnitIndex>(true),
            ConstructionSites = GetComponentLookup<C3ConstructionSite>(true),
            Mines = GetComponentLookup<C3MineRuntime>(true),
            HealthRequests = GetBufferLookup<C3HealthRequest>(),
            LifeRequests = GetBufferLookup<C3LifeRequest>()
        };

        // The health and life requests damage queues, shared by the Burst
        // pass and the managed peace and breach handling.
        private struct DamageWriter
        {
            public C3DeathRules Death;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> ConstructionSites;
            [ReadOnly] public ComponentLookup<C3MineRuntime> Mines;
            public BufferLookup<C3HealthRequest> HealthRequests;
            public BufferLookup<C3LifeRequest> LifeRequests;

            public void Kill(Entity entity, ulong tick, ulong sourceEntityId,
                ref C3GameplayDefinitionBlob definition)
            {
                uint seed = C3CombatMath.Seed(Identities[entity].Id.Value ^ tick);
                if (!LifeRequests.HasBuffer(entity) || HasPendingDeath(entity))
                {
                    return;
                }

                LifeRequests[entity].Add(new C3LifeRequest
                {
                    Kind = C3LifeRequestKind.Kill,
                    Tick = tick,
                    SourceEntityId = sourceEntityId,
                    DespawnTick = tick + C3EntityDeletion.CorpseLifetimeTicks(
                        definition.CorpseProfile,
                        seed,
                        in Death,
                        ConstructionSites.HasComponent(entity) &&
                            ConstructionSites[entity].Status != C3ConstructionStatus.Complete,
                        Mines.HasComponent(entity)),
                    CorpseSeed = seed,
                    Activity = C3UnitActivityKind.Idle
                });
            }

            public bool HasPendingDeath(Entity entity) =>
                LifeRequests.HasBuffer(entity) && !LifeRequests[entity].IsEmpty;

            public ref C3GameplayDefinitionBlob Definition(Entity entity,
                ref C3NationUnitCatalogBlob catalog)
            {
                C3NationUnitIndex index = Definitions[entity];
                if (!index.IsResolved || index.BlobArrayIndex >= catalog.NationUnits.Length)
                {
                    throw new InvalidOperationException(
                        "A combat entity has an invalid gameplay definition.");
                }

                return ref catalog.DefinitionAt(index.BlobArrayIndex);
            }

            public void QueueHealthDelta(Entity entity, int deltaHitPoints)
            {
                if (!HealthRequests.HasBuffer(entity)) return;
                HealthRequests[entity].Add(new C3HealthRequest { DeltaHitPoints = deltaHitPoints });
            }
        }

        // A wall piece killed by a hit takes down every wall and gate piece
        // within the rules' breach radius (C3WallAuthority.BreachRadius); they die without
        // a kill award, as the original's OnDeath does.
        private void Breach(Entity piece, in C3DamageRequest request,
            ref C3NationUnitCatalogBlob catalog)
        {
            float2 position = EntityManager.GetComponentData<LocalTransform>(piece).Position.xz;
            DamageWriter writer = CreateWriter();
            float breach = C3WallAuthority.BreachRadius(EntityManager);
            using NativeArray<Entity> pieces = wallPieces.ToEntityArray(Allocator.Temp);
            foreach (Entity neighbor in pieces)
            {
                if (neighbor == piece ||
                    !EntityManager.GetComponentData<C3LifeState>(neighbor).IsAlive ||
                    math.distance(EntityManager.GetComponentData<LocalTransform>(neighbor).Position.xz,
                        position) >= breach)
                {
                    continue;
                }

                writer.QueueHealthDelta(neighbor, -EntityManager.GetComponentData<C3Health>(neighbor).CurrentHitPoints);
                writer.Kill(neighbor, request.Tick, 0, ref writer.Definition(neighbor, ref catalog));
            }
        }

        // Called only for a request inside the peace period; true drops it.
        private bool ApplyPeaceBoundary(
            in C3DamageRequest request,
            Entity source,
            Entity target,
            ref C3NationUnitCatalogBlob catalog)
        {
            // During the peace period environmental damage is suppressed too;
            // only a source and territory ownership can establish an intrusion.
            if (source == Entity.Null ||
                !EntityManager.HasComponent<WorldEntityOwner>(source) ||
                !EntityManager.HasComponent<WorldEntityOwner>(target))
            {
                return true;
            }

            ref C3CombatTerritoryBlob territory =
                ref territories.GetSingleton<C3CombatTerritoryGrid>().Blob.Value;
            uint sourceOwner = EntityManager.GetComponentData<WorldEntityOwner>(
                source).SlotId.Value;
            uint targetOwner = EntityManager.GetComponentData<WorldEntityOwner>(
                target).SlotId.Value;
            float2 sourcePosition = EntityManager.GetComponentData<LocalTransform>(
                source).Position.xz;
            float2 targetPosition = EntityManager.GetComponentData<LocalTransform>(
                target).Position.xz;
            var disposition = C3CombatPeaceRules.Decide(true, diplomacy.IsHostile(sourceOwner, targetOwner),
                territory.IsForeign(sourcePosition, sourceOwner), territory.IsForeign(targetPosition, targetOwner));
            if (disposition == C3PeaceDamageDisposition.Suppress) return true;
            if (disposition == C3PeaceDamageDisposition.Apply) return false;
            Entity intruder = disposition == C3PeaceDamageDisposition.KillSource ? source : target;
            DamageWriter writer = CreateWriter();
            if (!EntityManager.GetComponentData<C3LifeState>(intruder).IsAlive ||
                writer.HasPendingDeath(intruder))
            {
                return true;
            }

            C3Health health = EntityManager.GetComponentData<C3Health>(intruder);
            writer.QueueHealthDelta(intruder, -health.CurrentHitPoints);
            // The original's peace enforcement bypasses combat kill and score awards.
            writer.Kill(intruder, request.Tick, 0, ref writer.Definition(intruder, ref catalog));

            return true;
        }
    }

}
