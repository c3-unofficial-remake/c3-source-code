// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3Objects;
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
    internal struct C3SurfaceResourceEntry
    {
        public Entity Entity;
        public ulong EntityId;
        public float2 Position;
        public C3ResourceKind Kind;
    }

    internal struct C3DeliveryEntry
    {
        public Entity Entity;
        public ulong EntityId;
        public uint Owner;
        public float2 Position;
        // A bit per resource kind it takes (C3GameplayDefinition.Accepts).
        public uint Accepted;

        public bool Accepts(C3ResourceKind kind) => (Accepted & (1u << (int)kind)) != 0;

        public static uint Mask(IReadOnlyList<C3ResourceKind> kinds)
        {
            uint mask = 0;
            foreach (C3ResourceKind kind in kinds) mask |= 1u << (int)kind;
            return mask;
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(C3UnitSimulationGroup))]
    public partial class C3SurfaceResourceIndexSystem : SystemBase
    {
        internal const float GatherCellSize = 4f;
        private readonly C3SurfaceResourceIndex index = new();
        private NativeParallelHashMap<ulong, Entity> entitiesById;
        private NativeParallelMultiHashMap<long, C3SurfaceResourceEntry> gatherCells;
        private EntityQuery resources;
        private int indexedCount = -1;
        private int indexedOrderVersion = -1;

        // Resources die mid-tick (exhausted fields, trees under a new
        // building) and readers run anywhere in the tick, so every access
        // revalidates: a Burst read of a destroyed entity crashes a player.
        internal C3SurfaceResourceIndex Index
        {
            get
            {
                Refresh();
                return index;
            }
        }

        internal NativeParallelHashMap<ulong, Entity> EntitiesById
        {
            get
            {
                Refresh();
                return entitiesById;
            }
        }

        internal NativeParallelMultiHashMap<long, C3SurfaceResourceEntry> GatherCells
        {
            get
            {
                Refresh();
                return gatherCells;
            }
        }

        internal static int2 GatherCell(float2 position) => (int2)math.floor(position / GatherCellSize);
        internal static long GatherCellKey(int2 cell) => ((long)cell.x << 32) ^ (uint)cell.y;

        protected override void OnCreate()
        {
            entitiesById = new NativeParallelHashMap<ulong, Entity>(1, Allocator.Persistent);
            gatherCells = new NativeParallelMultiHashMap<long, C3SurfaceResourceEntry>(1, Allocator.Persistent);
            resources = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3SurfaceResource,
                    LocalTransform>()
                .Build(this);
        }

        protected override void OnDestroy()
        {
            index.Dispose();
            entitiesById.Dispose();
            gatherCells.Dispose();
        }

        protected override void OnUpdate() => Refresh();

        // Destroys a resource and removes it from the index without a rebuild.
        internal void Destroy(Entity entity)
        {
            Refresh();
            ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
            float2 position = EntityManager.GetComponentData<LocalTransform>(entity).Position.xz;
            EntityManager.DestroyEntity(entity);
            index.Remove(entity, id, position);
            entitiesById.Remove(id);
            long cellKey = GatherCellKey(GatherCell(position));
            if (gatherCells.TryGetFirstValue(cellKey, out var entry, out var iterator))
            {
                do
                {
                    if (entry.Entity != entity) continue;
                    gatherCells.Remove(iterator);
                    break;
                } while (gatherCells.TryGetNextValue(out entry, ref iterator));
            }
            indexedCount--;
            indexedOrderVersion = EntityManager
                .GetComponentOrderVersion<C3SurfaceResource>();
        }

        private void Refresh()
        {
            int count = resources.CalculateEntityCount();
            int orderVersion = EntityManager
                .GetComponentOrderVersion<C3SurfaceResource>();
            if (count == indexedCount && orderVersion == indexedOrderVersion)
            {
                return;
            }

            resources.CompleteDependency();
            index.Rebuild(EntityManager, resources);
            entitiesById.Clear();
            entitiesById.Capacity = math.max(entitiesById.Capacity, count);
            gatherCells.Clear();
            gatherCells.Capacity = math.max(gatherCells.Capacity, count);
            new IndexResources
            {
                Entities = EntityManager.GetEntityTypeHandle(),
                Identities = EntityManager.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Transforms = EntityManager.GetComponentTypeHandle<LocalTransform>(true),
                Surfaces = EntityManager.GetComponentTypeHandle<C3SurfaceResource>(true),
                EntitiesById = entitiesById,
                Cells = gatherCells
            }.Run(resources);
            indexedCount = count;
            indexedOrderVersion = orderVersion;
        }

        [BurstCompile]
        private struct IndexResources : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3SurfaceResource> Surfaces;
            public NativeParallelHashMap<ulong, Entity> EntitiesById;
            public NativeParallelMultiHashMap<long, C3SurfaceResourceEntry> Cells;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3SurfaceResource> surfaces = chunk.GetNativeArray(ref Surfaces);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    Entity entity = entities[index];
                    ulong id = identities[index].Id.Value;
                    float2 position = transforms[index].Position.xz;
                    EntitiesById.Add(id, entity);
                    Cells.Add(GatherCellKey(GatherCell(position)), new C3SurfaceResourceEntry
                    {
                        Entity = entity,
                        EntityId = id,
                        Position = position,
                        Kind = surfaces[index].Kind
                    });
                }
            }
        }
    }

    // A whole map's scenery is indexed (a colossal map holds about 176k
    // pieces), and a mill sowing fields or any other resource created or
    // removed outside Remove rebuilds it: the rebuild reads chunks in Burst.
    internal sealed class C3SurfaceResourceIndex : IDisposable
    {
        private const float CellSize = 4f;
        private NativeParallelMultiHashMap<long, Entity> cells;
        private NativeParallelHashMap<ulong, Entity> entitiesById;

        public void Dispose()
        {
            if (cells.IsCreated) cells.Dispose();
            if (entitiesById.IsCreated) entitiesById.Dispose();
        }

        public void Rebuild(EntityManager entityManager, EntityQuery query)
        {
            query.CompleteDependency();
            int count = query.CalculateEntityCount();
            if (!cells.IsCreated)
            {
                cells = new NativeParallelMultiHashMap<long, Entity>(math.max(count, 1), Allocator.Persistent);
                entitiesById = new NativeParallelHashMap<ulong, Entity>(math.max(count, 1), Allocator.Persistent);
            }

            cells.Clear();
            entitiesById.Clear();
            cells.Capacity = math.max(cells.Capacity, count);
            entitiesById.Capacity = math.max(entitiesById.Capacity, count);
            new Fill
            {
                Entities = entityManager.GetEntityTypeHandle(),
                Identities = entityManager.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Transforms = entityManager.GetComponentTypeHandle<LocalTransform>(true),
                Cells = cells,
                EntitiesById = entitiesById
            }.Run(query);
        }

        public bool TryGet(ulong entityId, out Entity entity)
        {
            entity = Entity.Null;
            return entitiesById.IsCreated && entitiesById.TryGetValue(entityId, out entity);
        }

        public void Remove(Entity entity, ulong entityId, float2 position)
        {
            if (!cells.IsCreated) return;
            entitiesById.Remove(entityId);
            long key = CellKey(Cell(position));
            if (!cells.TryGetFirstValue(key, out Entity indexed, out NativeParallelMultiHashMapIterator<long> iterator))
                return;
            do
            {
                if (indexed != entity) continue;
                cells.Remove(iterator);
                return;
            } while (cells.TryGetNextValue(out indexed, ref iterator));
        }

        public void CollectCircle(
            float2 center,
            float radius,
            HashSet<Entity> result)
        {
            result.Clear();
            CollectRectangle(center - radius, center + radius, result);
        }

        public void CollectRectangle(
            float2 minimum,
            float2 maximum,
            HashSet<Entity> result)
        {
            if (!cells.IsCreated) return;
            int2 minimumCell = Cell(minimum);
            int2 maximumCell = Cell(maximum);
            for (int row = minimumCell.y; row <= maximumCell.y; row++)
            {
                for (int column = minimumCell.x;
                     column <= maximumCell.x;
                     column++)
                {
                    if (!cells.TryGetFirstValue(CellKey(new int2(column, row)), out Entity entity,
                            out NativeParallelMultiHashMapIterator<long> iterator))
                    {
                        continue;
                    }

                    do
                    {
                        result.Add(entity);
                    } while (cells.TryGetNextValue(out entity, ref iterator));
                }
            }
        }

        private static int2 Cell(float2 position) =>
            (int2)math.floor(position / CellSize);

        private static long CellKey(int2 cell) =>
            ((long)cell.x << 32) ^ (uint)cell.y;

        [BurstCompile]
        private struct Fill : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            public NativeParallelMultiHashMap<long, Entity> Cells;
            public NativeParallelHashMap<ulong, Entity> EntitiesById;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    EntitiesById.Add(identities[index].Id.Value, entities[index]);
                    Cells.Add(CellKey(Cell(transforms[index].Position.xz)), entities[index]);
                }
            }
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(C3UnitSimulationGroup))]
    public partial class C3ResourceDeliveryIndexSystem : SystemBase
    {
        private NativeList<C3DeliveryEntry> deliveryEntries;
        private NativeParallelHashMap<ulong, C3DeliveryEntry> deliveryById;
        private EntityQuery buildings;
        private ulong indexedSignature = ulong.MaxValue;

        internal NativeList<C3DeliveryEntry> DeliveryEntries => deliveryEntries;
        internal NativeParallelHashMap<ulong, C3DeliveryEntry> DeliveryById => deliveryById;

        protected override void OnCreate()
        {
            deliveryEntries = new NativeList<C3DeliveryEntry>(32, Allocator.Persistent);
            deliveryById = new NativeParallelHashMap<ulong, C3DeliveryEntry>(32, Allocator.Persistent);
            buildings = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Building, WorldEntityIdentity, WorldEntityOwner,
                    C3NationUnitIndex, C3LifeState, LocalTransform>()
                .Build(this);
        }

        protected override void OnDestroy()
        {
            deliveryEntries.Dispose();
            deliveryById.Dispose();
        }

        protected override void OnUpdate()
        {
            ulong signature = C3UnitWorkQuery.MembershipSignature(buildings);
            if (signature == indexedSignature)
            {
                return;
            }

            Rebuild(signature);
        }

        // An owner change writes WorldEntityOwner in place, which the chunk
        // order signature does not see. Re-file the building at once so the
        // old owner loses it and the new owner gains it the same tick.
        internal void OwnerChanged() => Rebuild(C3UnitWorkQuery.MembershipSignature(buildings));

        private void Rebuild(ulong signature)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            deliveryEntries.Clear();
            deliveryById.Clear();
            using NativeArray<Entity> list = buildings.ToEntityArray(Allocator.Temp);
            foreach (Entity building in list)
            {
                C3NationUnitId id = C3WorldCatalogAccess.IdOf(EntityManager, building);
                if (!catalogs.NationUnits.TryGet(id, out C3NationUnit? definition) ||
                    definition.Definition.Accepts.Count == 0)
                {
                    continue;
                }

                float2 origin = EntityManager.GetComponentData<LocalTransform>(building).Position.xz;
                catalogs.Objects.TryGetResourcePoint(id.ObjectSid.ToString(), out float2 resourcePoint);
                var entry = new C3DeliveryEntry
                {
                    Entity = building,
                    EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(building).Id.Value,
                    Owner = EntityManager.GetComponentData<WorldEntityOwner>(building).SlotId.Value,
                    Position = origin + C3BuildingTurn.Turn(resourcePoint, C3BuildingTurn.Of(EntityManager, building)),
                    Accepted = C3DeliveryEntry.Mask(definition.Definition.Accepts)
                };
                deliveryEntries.Add(entry);
                if (deliveryEntries.Length > deliveryById.Capacity)
                    deliveryById.Capacity = math.max(deliveryEntries.Length, deliveryById.Capacity * 2);
                deliveryById.Add(entry.EntityId, entry);
            }

            indexedSignature = signature;
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3UnitSystem))]
    public partial class C3SurfaceGatherDecisionSystem : SystemBase
    {
        private static readonly ProfilerMarker UpdateMarker = new("C3.SurfaceGather");
        private NativeList<WorkerEntry> workers;
        private readonly HashSet<Entity> candidateSet = new();
        private readonly List<ResourceEntry> candidates = new();
        private NativeList<NativeResourceCandidate> nativeCandidates;
        private NativeList<PendingDelivery> pendingDeliveries;
        private NativeList<NowhereToCarryCandidate> nowhereToCarry;
        // The tick each player last heard their gatherers have nowhere to
        // carry a resource.
        private readonly Dictionary<(uint Owner, C3ResourceKind Kind), ulong> nowhereToCarryNotices = new();
        private NativeList<Entity> exhaustedFields;
        private NativeParallelHashMap<ulong, int> activeExtractors;
        private NativeParallelHashMap<ulong, int> targeters;
        private NativeParallelHashMap<uint, int> foodDamageByOwner;
        private ulong rallyContentionTick = ulong.MaxValue;
        private EntityQuery gatherers;
        private EntityQuery fieldsQuery;
        private C3PlayerResourceSystem resourceSystem = null!;

        private ComponentLookup<C3SurfaceGatherRuntime> runtimeLookup;
        private ComponentLookup<C3SurfaceWorkerCargo> cargoLookup;
        private ComponentLookup<C3SurfaceResource> surfaceLookup;
        private ComponentLookup<C3LifeState> lifeLookup;
        private ComponentLookup<C3UnitOrderRevision> revisionLookup;
        private ComponentLookup<C3NavigationCompletion> completionLookup;
        private ComponentLookup<C3UnitActivity> activityLookup;
        private ComponentLookup<LocalTransform> transformLookup;
        private ComponentLookup<C3SurfaceGatherer> gathererLookup;
        private ComponentLookup<WorldEntityIdentity> identityLookup;
        private ComponentLookup<WorldEntityOwner> ownerLookup;
        private ComponentLookup<C3UnitLocomotion> locomotionLookup;
        private ComponentLookup<C3NavigationGoal> goalLookup;
        private ComponentLookup<C3ConstructionSite> siteLookup;
        private ComponentLookup<C3CargoReplication> cargoReplicationLookup;
        private ComponentLookup<C3SurfaceResourceReplication> surfaceReplicationLookup;
        private BufferLookup<C3UnitOrder> orderLookup;
        private BufferLookup<C3OrderRequest> orderRequestLookup;
        private BufferLookup<C3PoseFacingRequest> poseRequestLookup;
        // Decisions write requests through lookups, not EntityManager calls:
        // the loop makes no structural changes, and a call per request costs
        // more than the decision around it.
        private BufferLookup<C3NavigationRequest> navigationRequestLookup;
        private BufferLookup<C3ActivityRequest> activityRequestLookup;
        private BlobAssetReference<C3NavigationMapBlob> navigationMap;
        private C3NavigationDynamicTags navigationTags;
        private EntityTypeHandle entitiesHandle;
        private ComponentTypeHandle<WorldEntityIdentity> identitiesHandle;
        private BufferTypeHandle<C3UnitOrder> ordersHandle;
        private ComponentTypeHandle<C3SurfaceGatherRuntime> runtimesHandle;
        private ComponentTypeHandle<C3UnitOrderRevision> revisionsHandle;
        private ComponentTypeHandle<C3NavigationCompletion> completionsHandle;
        private ComponentTypeHandle<C3UnitActivity> activitiesHandle;
        private ComponentTypeHandle<C3LifeState> lifeHandle;
        private ComponentTypeHandle<C3AnimationRuntime> animationHandle;
        private ComponentTypeHandle<C3FieldGrowth> fieldsHandle;
        private ComponentTypeHandle<C3SurfaceResource> surfaceResourcesHandle;
        private ComponentTypeHandle<C3SurfaceResourceReplication> surfaceRepHandle;
        private ComponentTypeHandle<C3FieldGrowthReplication> fieldRepHandle;

        protected override void OnCreate()
        {
            workers = new NativeList<WorkerEntry>(Allocator.Persistent);
            nativeCandidates = new NativeList<NativeResourceCandidate>(64, Allocator.Persistent);
            pendingDeliveries = new NativeList<PendingDelivery>(64, Allocator.Persistent);
            nowhereToCarry = new NativeList<NowhereToCarryCandidate>(16, Allocator.Persistent);
            exhaustedFields = new NativeList<Entity>(16, Allocator.Persistent);
            activeExtractors = new NativeParallelHashMap<ulong, int>(1, Allocator.Persistent);
            targeters = new NativeParallelHashMap<ulong, int>(1, Allocator.Persistent);
            foodDamageByOwner = new NativeParallelHashMap<uint, int>(8, Allocator.Persistent);
            gatherers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3SurfaceGatherer,
                    C3SurfaceGatherRuntime, C3UnitOrder,
                    C3UnitOrderRevision, C3UnitActivity>()
                .WithPresent<C3SurfaceWorkerCargo>()
                .WithAll<C3LifeState>()
                .WithAll<WorldEntityIdentity, WorldEntityOwner, LocalTransform>()
                .Build(this);
            fieldsQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3FieldGrowth, C3SurfaceResource>()
                .WithAll<WorldEntityIdentity>()
                .Build(this);
            resourceSystem = World.GetOrCreateSystemManaged<
                C3PlayerResourceSystem>();
            runtimeLookup = GetComponentLookup<C3SurfaceGatherRuntime>(false);
            cargoLookup = GetComponentLookup<C3SurfaceWorkerCargo>(false);
            surfaceLookup = GetComponentLookup<C3SurfaceResource>(false);
            lifeLookup = GetComponentLookup<C3LifeState>(true);
            revisionLookup = GetComponentLookup<C3UnitOrderRevision>(true);
            completionLookup = GetComponentLookup<C3NavigationCompletion>(true);
            activityLookup = GetComponentLookup<C3UnitActivity>(true);
            transformLookup = GetComponentLookup<LocalTransform>(true);
            gathererLookup = GetComponentLookup<C3SurfaceGatherer>(true);
            identityLookup = GetComponentLookup<WorldEntityIdentity>(true);
            ownerLookup = GetComponentLookup<WorldEntityOwner>(true);
            locomotionLookup = GetComponentLookup<C3UnitLocomotion>(true);
            goalLookup = GetComponentLookup<C3NavigationGoal>(true);
            siteLookup = GetComponentLookup<C3ConstructionSite>(true);
            cargoReplicationLookup = GetComponentLookup<C3CargoReplication>(false);
            surfaceReplicationLookup = GetComponentLookup<C3SurfaceResourceReplication>(false);
            orderLookup = GetBufferLookup<C3UnitOrder>(true);
            orderRequestLookup = GetBufferLookup<C3OrderRequest>(false);
            poseRequestLookup = GetBufferLookup<C3PoseFacingRequest>(false);
            navigationRequestLookup = GetBufferLookup<C3NavigationRequest>(false);
            activityRequestLookup = GetBufferLookup<C3ActivityRequest>(false);
            entitiesHandle = GetEntityTypeHandle();
            identitiesHandle = GetComponentTypeHandle<WorldEntityIdentity>(true);
            ordersHandle = GetBufferTypeHandle<C3UnitOrder>(true);
            runtimesHandle = GetComponentTypeHandle<C3SurfaceGatherRuntime>(true);
            revisionsHandle = GetComponentTypeHandle<C3UnitOrderRevision>(true);
            completionsHandle = GetComponentTypeHandle<C3NavigationCompletion>(true);
            activitiesHandle = GetComponentTypeHandle<C3UnitActivity>(true);
            lifeHandle = GetComponentTypeHandle<C3LifeState>(true);
            animationHandle = GetComponentTypeHandle<C3AnimationRuntime>(true);
            fieldsHandle = GetComponentTypeHandle<C3FieldGrowth>(false);
            surfaceResourcesHandle = GetComponentTypeHandle<C3SurfaceResource>(false);
            surfaceRepHandle = GetComponentTypeHandle<C3SurfaceResourceReplication>(false);
            fieldRepHandle = GetComponentTypeHandle<C3FieldGrowthReplication>(false);
        }

        protected override void OnDestroy()
        {
            workers.Dispose();
            nativeCandidates.Dispose();
            pendingDeliveries.Dispose();
            nowhereToCarry.Dispose();
            exhaustedFields.Dispose();
            candidateSet.Clear();
            candidates.Clear();
            activeExtractors.Dispose();
            targeters.Dispose();
            foodDamageByOwner.Dispose();
        }

        protected override void OnUpdate()
        {
            using var updateScope = UpdateMarker.Auto();
            RefreshLookups();
            GrowFields();
            C3SurfaceResourceIndexSystem resources = World
                .GetExistingSystemManaged<C3SurfaceResourceIndexSystem>();
            C3ResourceDeliveryIndexSystem delivery = World
                .GetExistingSystemManaged<C3ResourceDeliveryIndexSystem>();
            GatherWorkers();
            BuildContention();
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            pendingDeliveries.Clear();
            nowhereToCarry.Clear();
            if (!workers.IsEmpty)
            {
                new ProcessWorkersJob
                {
                    Workers = workers.AsArray(),
                    ResourcesById = resources.EntitiesById,
                    ResourceCells = resources.GatherCells,
                    DeliveryEntries = delivery.DeliveryEntries.AsArray(),
                    DeliveryById = delivery.DeliveryById,
                    ActiveExtractors = activeExtractors,
                    Targeters = targeters,
                    Candidates = nativeCandidates,
                    PendingDeliveries = pendingDeliveries,
                    NowhereToCarry = nowhereToCarry,
                    Gathering = Gathering,
                    Clock = clock,
                    DeltaTime = SystemAPI.Time.DeltaTime,
                    NavigationMap = navigationMap,
                    NavigationTags = navigationTags,
                    Runtimes = runtimeLookup,
                    Cargo = cargoLookup,
                    Surfaces = surfaceLookup,
                    Life = lifeLookup,
                    Revisions = revisionLookup,
                    Completions = completionLookup,
                    Activities = activityLookup,
                    Transforms = transformLookup,
                    Gatherers = gathererLookup,
                    Identities = identityLookup,
                    Owners = ownerLookup,
                    Locomotion = locomotionLookup,
                    Goals = goalLookup,
                    Sites = siteLookup,
                    CargoReplication = cargoReplicationLookup,
                    Orders = orderLookup,
                    OrderRequests = orderRequestLookup,
                    PoseRequests = poseRequestLookup,
                    NavigationRequests = navigationRequestLookup,
                    ActivityRequests = activityRequestLookup
                }.Run();
                ApplyPendingDeliveries();
                NoticeNowhereToCarry(delivery, clock);
            }
            HarvestWorkers();
            foreach (Entity field in exhaustedFields) resources.Destroy(field);
        }

        private void ApplyPendingDeliveries()
        {
            if (pendingDeliveries.Length == 0) return;
            C3GatheringRules gathering = Gathering;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3PlayerEconomies economies = C3PlayerEconomies.Of(EntityManager);
            int defaultEfficiency = catalogs.Research.ResearchEfficiencyDefaultPercent;
            for (int index = 0; index < pendingDeliveries.Length; index++)
            {
                PendingDelivery delivery = pendingDeliveries[index];
                if (!resourceSystem.TryGetLedger(delivery.Owner, out Entity ledgerEntity))
                {
                    throw new InvalidOperationException(
                        $"Player {delivery.Owner} has no authoritative resource ledger.");
                }

                int delivered = gathering.Of(delivery.Kind).Portion;
                C3PlayerEconomyState economy = economies.Get(EntityManager, ledgerEntity);
                string country = C3WorldCatalogAccess.IdOf(EntityManager, delivery.Worker).NationSid.ToString();
                int efficiency = economy.ResourceEfficiency(country, delivery.Kind, defaultEfficiency);
                delivered = checked(delivered * efficiency) / 100;
                EntityManager.GetBuffer<C3ResourceDeliveryRequest>(ledgerEntity)
                    .Add(new C3ResourceDeliveryRequest
                    {
                        Source = C3ResourceStatistic.Gathered,
                        Kind = delivery.Kind,
                        Amount = delivered
                    });
            }
        }

        // Tells a player at most once a cooldown that their gatherers have nowhere
        // to carry a resource: a loaded worker that found no drop-off, or a
        // fresh order with no drop-off of the owner's in the worker's
        // region. The original's gatherers idle with their load in silence.
        private void NoticeNowhereToCarry(C3ResourceDeliveryIndexSystem delivery, C3SimulationClock clock)
        {
            if (nowhereToCarry.IsEmpty) return;
            ulong cooldown = (ulong)C3SurfaceGathering.NowhereToCarryNoticeSeconds * clock.TicksPerSecond;
            C3NavigationTopologySnapshot topology = navigationMap.IsCreated &&
                SystemAPI.TryGetSingletonEntity<C3NavigationMap>(out Entity map) &&
                EntityManager.HasComponent<C3NavigationTopologyRuntime>(map)
                    ? EntityManager.GetComponentData<C3NavigationTopologyRuntime>(map).Snapshot
                    : default;
            foreach (NowhereToCarryCandidate candidate in nowhereToCarry)
            {
                (uint, C3ResourceKind) key = (candidate.Owner, candidate.Kind);
                if (nowhereToCarryNotices.TryGetValue(key, out ulong last) && clock.Tick - last < cooldown) continue;
                if (!candidate.Loaded && Reaches(candidate, delivery.DeliveryEntries, topology))
                    continue;
                nowhereToCarryNotices[key] = clock.Tick;
                C3GameplayEventQueueCommands.Emit(EntityManager, new C3GameplayEvent
                {
                    Tick = clock.Tick,
                    Kind = C3GameplayEventKind.NowhereToCarry,
                    EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(candidate.Worker).Id.Value,
                    Position = transformLookup[candidate.Worker].Position,
                    OwnerSlot = candidate.Owner,
                    Resource = candidate.Kind
                });
            }
        }

        private bool Reaches(in NowhereToCarryCandidate candidate, NativeList<C3DeliveryEntry> deliveries,
            C3NavigationTopologySnapshot topology)
        {
            float3 position = transformLookup[candidate.Worker].Position;
            foreach (C3DeliveryEntry entry in deliveries)
            {
                if (entry.Owner != candidate.Owner || !entry.Accepts(candidate.Kind) ||
                    !lifeLookup.TryGetComponent(entry.Entity, out C3LifeState life) || !life.IsAlive ||
                    !ownerLookup.TryGetComponent(entry.Entity, out WorldEntityOwner owner) ||
                    owner.SlotId.Value != candidate.Owner ||
                    siteLookup.TryGetComponent(entry.Entity, out C3ConstructionSite site) &&
                    site.Status != C3ConstructionStatus.Complete)
                    continue;
                if (!topology.IsCreated || topology.SameRegion(ref navigationMap.Value,
                        position, new float3(entry.Position.x, 0f, entry.Position.y)))
                    return true;
            }
            return false;
        }

        private void RefreshLookups()
        {
            CompleteDependency();
            runtimeLookup.Update(this);
            cargoLookup.Update(this);
            surfaceLookup.Update(this);
            lifeLookup.Update(this);
            revisionLookup.Update(this);
            completionLookup.Update(this);
            activityLookup.Update(this);
            transformLookup.Update(this);
            gathererLookup.Update(this);
            identityLookup.Update(this);
            ownerLookup.Update(this);
            locomotionLookup.Update(this);
            goalLookup.Update(this);
            siteLookup.Update(this);
            cargoReplicationLookup.Update(this);
            surfaceReplicationLookup.Update(this);
            orderLookup.Update(this);
            orderRequestLookup.Update(this);
            poseRequestLookup.Update(this);
            navigationRequestLookup.Update(this);
            activityRequestLookup.Update(this);
            navigationMap = SystemAPI.TryGetSingleton(out C3NavigationMap map) ? map.Blob : default;
            navigationTags = World.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags;
            entitiesHandle.Update(this);
            identitiesHandle.Update(this);
            ordersHandle.Update(this);
            runtimesHandle.Update(this);
            revisionsHandle.Update(this);
            completionsHandle.Update(this);
            activitiesHandle.Update(this);
            lifeHandle.Update(this);
            animationHandle.Update(this);
            fieldsHandle.Update(this);
            surfaceResourcesHandle.Update(this);
            surfaceRepHandle.Update(this);
            fieldRepHandle.Update(this);
        }

        internal bool TryRallyGather(Entity worker, float2 rally)
        {
            RefreshLookups();
            C3SurfaceResourceIndex index = World
                .GetExistingSystemManaged<C3SurfaceResourceIndexSystem>().Index;
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            if (rallyContentionTick != tick)
            {
                GatherWorkers();
                BuildContention();
                rallyContentionTick = tick;
            }
            C3SurfaceGatherRuntime runtime = runtimeLookup[worker];
            if (!TrySearch(index, worker, rally, C3SurfaceGathering.NearbySearchRadius, null,
                    Entity.Null, C3SurfaceGathering.NearbySearchWaitProbability, false, ref runtime, out Entity resource) &&
                !TrySearch(index, worker, rally, 2.25f, null,
                    Entity.Null, C3SurfaceGathering.NearbySearchWaitProbability, true, ref runtime, out resource))
            {
                runtimeLookup[worker] = runtime;
                return false;
            }

            runtimeLookup[worker] = runtime;
            C3ResourceKind kind = surfaceLookup[resource].Kind;
            uint slot = ownerLookup[worker].SlotId.Value;
            bool applied = C3OrderCommands.GatherSurface(EntityManager, worker, kind, rally,
                C3OrderQueueMode.Replace, slot, ResourceId(resource)) == C3UnitCommandResult.Applied;
            if (applied) Increment(targeters, ResourceId(resource));
            return applied;
        }

        private C3GatheringRules Gathering => C3WorldCatalogAccess.Get(EntityManager).Rules.Gathering;

        private void GrowFields()
        {
            exhaustedFields.Clear();
            // Fields come from catalogs: a world without them has none.
            if (!C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? catalogs) ||
                fieldsQuery.IsEmpty)
            {
                return;
            }
            int fieldCount = fieldsQuery.CalculateEntityCount();
            if (fieldCount == 0) return;
            exhaustedFields.Capacity = math.max(exhaustedFields.Capacity, fieldCount);
            int fullCrop = catalogs.Rules.FieldHitPoints;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            C3SowingRule sowing = catalogs.Rules.Sowing;
            ulong stageDuration = C3FieldGrowthTiming.StageDurationTicks(sowing.StageSeconds, clock.TicksPerSecond);
            ulong replenishDuration = (ulong)math.floor((double)sowing.RegrowSeconds * clock.TicksPerSecond);
            var grow = new GrowFieldsJob
            {
                Entities = entitiesHandle,
                Identities = identitiesHandle,
                Fields = fieldsHandle,
                Resources = surfaceResourcesHandle,
                SurfaceReplication = surfaceRepHandle,
                FieldReplication = fieldRepHandle,
                FullCrop = fullCrop,
                Tick = clock.Tick,
                StageDuration = stageDuration,
                ReplenishDuration = replenishDuration,
                ExhaustedFields = exhaustedFields.AsParallelWriter()
            };
            if (C3SimulationDeterminism.ForceSequential(EntityManager)) grow.Run(fieldsQuery);
            else grow.ScheduleParallel(fieldsQuery, Dependency).Complete();
        }

        private void HarvestWorkers()
        {
            if (workers.IsEmpty) return;
            foodDamageByOwner.Clear();
            IList<C3PlayerEconomyState> economies = C3PlayerEconomies.Of(EntityManager).All;
            foodDamageByOwner.Capacity = math.max(foodDamageByOwner.Capacity, economies.Count);
            foreach (C3PlayerEconomyState economy in economies)
            {
                if (!resourceSystem.TryGetLedger(economy.PlayerSlot, out _)) continue;
                int fieldLife = C3WorldCatalogAccess.Get(EntityManager).Research.FieldLifeDefaultPercent +
                    economy.FieldLifeBonusPercent;
                foodDamageByOwner.Add(economy.PlayerSlot,
                    math.max(1, (int)math.floor(100f / (1f + fieldLife / 100f))));
            }

            CompleteDependency();
            new HarvestWorkersJob
            {
                Workers = workers.AsArray(),
                Resources = World.GetExistingSystemManaged<C3SurfaceResourceIndexSystem>().EntitiesById,
                FoodDamageByOwner = foodDamageByOwner,
                Gathering = Gathering,
                Runtimes = runtimeLookup,
                Cargo = cargoLookup,
                Surfaces = surfaceLookup,
                Life = lifeLookup,
                Orders = orderLookup,
                AnimationCycles = GetComponentLookup<C3AnimationRuntime>(true),
                Owners = ownerLookup,
                Identities = identityLookup,
                SurfaceReplication = surfaceReplicationLookup,
                CargoReplication = cargoReplicationLookup,
                Tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick
            }.Run();
        }

        private void GatherWorkers()
        {
            workers.Clear();
            workers.Capacity = math.max(workers.Capacity, gatherers.CalculateEntityCount());
            // Contention sorts the workers by id, so gathering order is free.
            var gather = new GatherWorkersJob
            {
                Entities = entitiesHandle,
                Identities = identitiesHandle,
                Orders = ordersHandle,
                Runtimes = runtimesHandle,
                Revisions = revisionsHandle,
                Completions = completionsHandle,
                Activities = activitiesHandle,
                Life = lifeHandle,
                AnimationCycles = animationHandle,
                Resources = World.GetExistingSystemManaged<C3SurfaceResourceIndexSystem>().EntitiesById,
                Surfaces = GetComponentLookup<C3SurfaceResource>(true),
                Tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick,
                Workers = workers.AsParallelWriter()
            };
            if (C3SimulationDeterminism.ForceSequential(EntityManager)) gather.Run(gatherers);
            else gather.ScheduleParallel(gatherers, default).Complete();
        }

        private void BuildContention()
        {
            activeExtractors.Clear();
            targeters.Clear();
            activeExtractors.Capacity = math.max(activeExtractors.Capacity, workers.Length);
            targeters.Capacity = math.max(targeters.Capacity, workers.Length);
            new BuildContentionJob
            {
                Workers = workers.AsArray(),
                ActiveExtractors = activeExtractors,
                Targeters = targeters
            }.Run();
        }

        private static bool IsWaiting(C3SurfaceGatherRuntime runtime, C3UnitOrderRevision revision,
            C3LifeState life, C3NavigationCompletion completion, ulong tick, out bool endpoint)
        {
            endpoint = completion.Revision != runtime.LastNavigationCompletionRevision &&
                completion.Outcome is C3NavigationOutcome.Reached or C3NavigationOutcome.Unreachable;
            return runtime.NextDecisionTick > tick && runtime.DecisionPending == 0 && !endpoint &&
                runtime.OrderRevision == revision.Value && life.IsAlive;
        }

        private bool TrySearch(
            C3SurfaceResourceIndex resourceIndex,
            Entity worker,
            float2 anchor,
            float radius,
            C3ResourceKind? kind,
            Entity current,
            float waitProbability,
            bool fallback,
            ref C3SurfaceGatherRuntime runtime,
            out Entity result)
        {
            result = Entity.Null;
            if (runtime.StandTime > C3SurfaceGathering.SearchWaitStandTime &&
                NextFloat(ref runtime.RandomState) >= waitProbability)
            {
                return false;
            }

            resourceIndex.CollectCircle(anchor, radius, candidateSet);
            candidates.Clear();
            float radiusSquared = radius * radius;
            foreach (Entity entity in candidateSet)
            {
                C3SurfaceResource resource = surfaceLookup[entity];
                float2 position = transformLookup[entity].Position.xz;
                if ((resource.Kind == kind || kind == null &&
                        resource.Kind is C3ResourceKind.Food or C3ResourceKind.Wood or C3ResourceKind.Stone) && resource.IsAvailable &&
                    math.distancesq(position, anchor) <= radiusSquared &&
                    ResourceId(entity) != runtime.AvoidedResourceEntityId)
                {
                    candidates.Add(new ResourceEntry(
                        entity,
                        ResourceId(entity),
                        position));
                }
            }

            if (candidates.Count == 0)
            {
                return false;
            }

            candidates.Sort(static (left, right) =>
                left.EntityId.CompareTo(right.EntityId));
            int start = (int)(NextUInt(ref runtime.RandomState) %
                (uint)candidates.Count);
            bool skipChecks = NextFloat(ref runtime.RandomState) > 0.75f;
            C3GatheringRules gathering = Gathering;
            float2 workerPosition = transformLookup[worker].Position.xz;
            float bestScore = float.PositiveInfinity;
            Entity fallbackTarget = Entity.Null;
            float attackerFactor = 0f;
            float targeterFactor = 0f;
            for (int offset = 0; offset < candidates.Count; offset++)
            {
                ResourceEntry candidate = candidates[(start + offset) %
                    candidates.Count];
                int attackers = Count(activeExtractors, candidate.EntityId);
                int candidateTargeters = candidate.Entity == current
                    ? 0
                    : Count(targeters, candidate.EntityId);
                if (attackers >= 1)
                {
                    attackerFactor = 1f + 1.5f * attackers;
                }

                if (candidateTargeters >= 1)
                {
                    targeterFactor = 1f + 1.5f * candidateTargeters;
                }

                float score =
                    (1f + math.distance(workerPosition, candidate.Position) / 5f) *
                    (1f + math.distance(anchor, candidate.Position) / 4f) *
                    (1f + targeterFactor) * (1f + attackerFactor);
                int activeLimit = kind switch
                {
                    null => gathering.OtherWorkers,
                    C3ResourceKind.Food or C3ResourceKind.Wood => gathering.Of(kind.Value).Workers,
                    _ => gathering.Stone.Workers
                };
                int targeterLimit = kind switch
                {
                    null => gathering.OtherTargeters,
                    C3ResourceKind.Food or C3ResourceKind.Wood => gathering.Of(kind.Value).Targeters,
                    _ => gathering.Stone.Targeters
                };
                bool limits = attackers < activeLimit &&
                    candidateTargeters < targeterLimit;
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

            if (result == Entity.Null)
            {
                result = fallbackTarget;
            }

            return result != Entity.Null;
        }

        private const int ApproachRings = 4;
        private const int ApproachSides = 16;

        private static bool HoldsExtractorSlot(C3SurfaceGatherRuntime runtime) =>
            runtime.ExtractorResourceEntityId != 0 &&
            runtime.ExtractorResourceEntityId == runtime.CurrentResourceEntityId &&
            runtime.Phase != C3SurfaceGatherPhase.Returning;

        private static void Increment(NativeParallelHashMap<ulong, int> counts, ulong id)
        {
            counts.TryGetValue(id, out int count);
            counts[id] = count + 1;
        }

        private static void Decrement(NativeParallelHashMap<ulong, int> counts, ulong id)
        {
            if (!counts.TryGetValue(id, out int count))
            {
                return;
            }

            if (count <= 1)
            {
                counts.Remove(id);
            }
            else
            {
                counts[id] = count - 1;
            }
        }

        private static int Count(NativeParallelHashMap<ulong, int> counts, ulong id) =>
            counts.TryGetValue(id, out int count) ? count : 0;

        private ulong ResourceId(Entity resource) => identityLookup[resource].Id.Value;

        private static uint NextUInt(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            if (state == 0)
            {
                state = 1;
            }

            return state;
        }

        private static float NextFloat(ref uint state) =>
            NextUInt(ref state) / 4294967296f;

        // A felled tree's stump roll, 0..99, from its id (C3GatheringRules.Stump).
        private static uint StumpRoll(ulong entityId)
        {
            uint value = (uint)(entityId ^ entityId >> 32);
            value ^= value >> 16;
            value *= 0x7feb352du;
            value ^= value >> 15;
            return value % 100u;
        }

        private readonly struct WorkerEntry : IComparable<WorkerEntry>
        {
            public WorkerEntry(Entity entity, ulong entityId, ulong availableResourceId,
                bool holdsExtractorSlot, bool needsDecision, bool needsHarvest)
            {
                Entity = entity;
                EntityId = entityId;
                AvailableResourceId = availableResourceId;
                HoldsExtractorSlot = holdsExtractorSlot;
                NeedsDecision = needsDecision;
                NeedsHarvest = needsHarvest;
            }

            public Entity Entity { get; }
            public ulong EntityId { get; }
            public ulong AvailableResourceId { get; }
            public bool HoldsExtractorSlot { get; }
            public bool NeedsDecision { get; }
            public bool NeedsHarvest { get; }

            public int CompareTo(WorkerEntry other) => EntityId.CompareTo(other.EntityId);
        }

        private readonly struct ResourceEntry
        {
            public ResourceEntry(Entity entity, ulong entityId, float2 position)
            {
                Entity = entity;
                EntityId = entityId;
                Position = position;
            }

            public Entity Entity { get; }
            public ulong EntityId { get; }
            public float2 Position { get; }
        }
    }

}
