// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3Objects;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateAfter(typeof(C3ConstructionSystem))]
    public partial class C3MillSeedingSystem : SystemBase
    {
        private const float CollisionCellSize = 0.5f;
        // No ground a mill sows lies farther from it than this: the far
        // corner of the grid's far patch (FieldPatches, Collision), and the
        // grid's origin, which snaps less than a grid step from the mill.
        public static float FieldReach(in C3SowingRule sowing) =>
            math.SQRT2 * ((sowing.Rows - 0.5f) * sowing.Spacing * 0.5f + 2f * CollisionCellSize + sowing.Spacing);
        // The resource index's own cell: any size finds the same resources.
        private const float ResourceCellSize = 4.5f;
        private NativeParallelMultiHashMap<int2, MillResource> resources;
        private int indexedResourceCount = -1;
        private int indexedResourceOrderVersion = -1;
        private readonly List<(Entity Mill, C3ProductionOption Field)> pending = new();
        private readonly List<(float2 Position, bool Sowable)> patches = new();
        private EntityQuery mills;
        private EntityQuery environmentResources;
        private EntityQuery navigationMaps;
        private EntityQuery terrains;
        private EntityQuery entityIdSequences;

        protected override void OnCreate()
        {
            resources = new NativeParallelMultiHashMap<int2, MillResource>(1, Allocator.Persistent);
            mills = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MillSeedRequest>()
                .WithAll<C3MillState, C3ConstructionSite, C3LifeState,
                    LocalTransform>()
                .WithAll<C3ProductionOrder, WorldEntityOwner, C3NationUnitIndex>()
                .Build(this);
            environmentResources = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3EnvironmentResource, LocalTransform>()
                .Build(this);
            navigationMaps = GetEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>());
            terrains = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            entityIdSequences = C3ObjectSpawner.IdSequence(EntityManager);
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnDestroy() => resources.Dispose();

        protected override void OnUpdate()
        {
            if (mills.IsEmpty) return;
            using NativeArray<Entity> millEntities = mills.ToEntityArray(Allocator.Temp);
            Seed(millEntities);
        }

        // Sows this mill's fields now, as a tick would on its seed request:
        // the editor's placement, whose match is paused.
        public void Seed(Entity mill)
        {
            var one = new NativeArray<Entity>(1, Allocator.Temp) { [0] = mill };
            Seed(one);
            one.Dispose();
        }

        private void Seed(NativeArray<Entity> millEntities)
        {
            if (navigationMaps.CalculateEntityCount() != 1 ||
                terrains.CalculateEntityCount() != 1 ||
                entityIdSequences.CalculateEntityCount() != 1)
            {
                return;
            }

            C3NavigationObstacleSystem obstacleSystem = World
                .GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (obstacleSystem == null) return;

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            // The editor sows for free: its balances stay as authored.
            bool free = SystemAPI.TryGetSingleton(out C3MatchTime time) && time.IsEditing != 0;
            pending.Clear();
            foreach (Entity mill in millEntities)
            {
                EntityManager.GetBuffer<C3MillSeedRequest>(mill).Clear();
                EntityManager.SetComponentEnabled<C3MillSeedRequest>(mill, false);
                if (EntityManager.GetComponentData<C3ConstructionSite>(mill).Status != C3ConstructionStatus.Complete ||
                    !EntityManager.GetComponentData<C3LifeState>(mill).IsAlive)
                    continue;

                C3ProductionOption? field = FieldOption(catalogs, C3WorldCatalogAccess.IdOf(EntityManager, mill));
                if (field == null) continue;

                var queue = EntityManager.GetBuffer<C3ProductionOrder>(mill);
                var state = EntityManager.GetComponentData<C3MillState>(mill);
                C3NationUnitIndex fieldIndex = C3WorldCatalogAccess.Get(EntityManager).Match.Index(field.Product);
                if (state.InitialOrderQueued == 0)
                {
                    queue.Add(new C3ProductionOrder
                    {
                        Product = fieldIndex,
                        Amount = 1,
                        PaidByPlayerSlot = EntityManager.GetComponentData<WorldEntityOwner>(mill).SlotId.Value
                    });
                    state.InitialOrderQueued = 1;
                    EntityManager.SetComponentData(mill, state);
                    MarkProductionDirty(mill, clock.Tick);
                }
                if (queue.Length == 0 || queue[0].Product.Value != fieldIndex.Value ||
                    EntityManager.HasComponent<C3ResearchHostState>(mill) &&
                    EntityManager.GetComponentData<C3ResearchHostState>(mill).IsWorking)
                    continue;
                pending.Add((mill, field));
            }
            if (pending.Count == 0) return;

            NamedIdCatalog named = C3WorldCatalogAccess.NamedIds(EntityManager);
            if (!named.TryResolve(catalogs.Construction.Scenery.FieldContent, out ContentId fieldContent))
                throw new InvalidOperationException("The field content entry is unavailable.");

            int resourceCount = environmentResources.CalculateEntityCount();
            int resourceOrderVersion = EntityManager.GetComponentOrderVersion<C3EnvironmentResource>();
            C3SowingRule sowing = catalogs.Rules.Sowing;
            resources.Capacity = math.max(resources.Capacity, resourceCount + pending.Count * sowing.Rows * sowing.Rows);
            if (resourceCount != indexedResourceCount || resourceOrderVersion != indexedResourceOrderVersion)
            {
                resources.Clear();
                new BuildResourceIndexJob
                {
                    Resources = resources,
                    Deposits = GetComponentLookup<C3ResourceDeposit>(true)
                }.Run(environmentResources);
            }

            C3NavigationMap navigation = navigationMaps.GetSingleton<C3NavigationMap>();
            C3CombatTerrain terrain = terrains.GetSingleton<C3CombatTerrain>();
            foreach (var (mill, field) in pending)
            {
                uint owner = EntityManager.GetComponentData<WorldEntityOwner>(mill).SlotId.Value;
                if (!C3EconomyAuthority.TryGetPlayer(EntityManager, owner, out Entity player, out _)) continue;
                var ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(player);
                int planted = SeedFields(sowing, EntityManager.GetComponentData<LocalTransform>(mill).Position.xz,
                    C3BuildingTurn.Of(EntityManager, mill), fieldContent, free ? Array.Empty<C3ResourceCost>() : field.Costs, ref ledger,
                    ref navigation.Blob.Value, obstacleSystem.DynamicTags, ref terrain.Blob.Value);
                if (planted > 0)
                {
                    var statistics = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, player).Statistics;
                    foreach (C3ResourceCost cost in field.Costs)
                        statistics.ChangeResource(C3ResourceStatistic.Buildings, cost.Kind, (long)cost.Amount * planted);
                    EntityManager.SetComponentData(player, ledger);
                    C3EconomyAuthority.MarkResourcesDirty(EntityManager, player, clock.Tick);
                }
                // The original's sowing consumes the whole order, including repeat and batch amounts.
                EntityManager.GetBuffer<C3ProductionOrder>(mill).RemoveAt(0);
                MarkProductionDirty(mill, clock.Tick);
            }
            indexedResourceCount = environmentResources.CalculateEntityCount();
            indexedResourceOrderVersion = EntityManager.GetComponentOrderVersion<C3EnvironmentResource>();
        }

        // The option a mill sows its fields with; null for other buildings.
        public static C3ProductionOption? FieldOption(C3WorldCatalogs catalogs, C3NationUnitId building)
        {
            if (!catalogs.Production.TryGetMenu(building, out var menu)) return null;
            foreach (var option in menu)
                if (option.Kind == C3ProductionKind.Field) return option;
            return null;
        }

        private void MarkProductionDirty(Entity mill, ulong tick)
        {
            C3ProductionReplication.Mark(EntityManager, mill, tick, queueChanged: true);
        }

        private static readonly ComponentType[] FieldTypes =
        {
            typeof(C3Environment), typeof(C3EnvironmentResource), typeof(C3SurfaceResource),
            typeof(C3SurfaceResourceReplication), typeof(C3FieldGrowth), typeof(C3FieldGrowthReplication)
        };

        private int SeedFields(
            in C3SowingRule sowing,
            float2 millPosition,
            int quarters,
            ContentId fieldContent,
            IReadOnlyList<C3ResourceCost> costs,
            ref C3PlayerResourceLedger ledger,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain)
        {
            int planted = 0;
            patches.Clear();
            FieldPatches(sowing, millPosition, quarters, ref navigation, dynamicTags, resources, null, patches);
            using NativeList<ComponentType> fieldTypes = C3ObjectSpawner.Types(Allocator.Temp);
            C3ObjectSpawner.Include(fieldTypes, FieldTypes);
            foreach ((float2 position, bool sowable) in patches)
            {
                if (!sowable) continue;
                if (!ledger.CanAfford(costs)) break;
                ledger.Debit(costs);
                float height = C3ConstructionPlacement.TerrainHeight(
                    ref terrain,
                    position);
                Entity field = C3ObjectSpawner.Create(EntityManager, fieldTypes, C3ObjectSpawner.AllocateId(entityIdSequences),
                    fieldContent, WorldObjectKind.Environment, LocalTransform.FromPositionRotation(
                        new float3(position.x, height, position.y),
                        quaternion.RotateY(math.radians(FieldYaw(sowing, quarters)))));
                EntityManager.SetComponentData(
                    field,
                    new C3SurfaceResource
                     {
                         Kind = C3ResourceKind.Food,
                         HitPoints = 0,
                         Available = 0
                     });
                EntityManager.SetComponentEnabled<C3SurfaceResourceReplication>(
                    field,
                    false);
                EntityManager.SetComponentData(
                    field,
                    new C3FieldGrowth
                    {
                        VisualStage = C3FieldVisualStage.Sprouting
                    });
                EntityManager.SetComponentEnabled<C3FieldGrowthReplication>(
                    field,
                    false);
                EntityManager.SetName(field, "C3 Mill Field");
                AddResource(resources, position, deposit: false);
                planted++;
            }
            return planted;
        }

        // A field's yaw under a mill turned by quarters (C3BuildingTurn).
        public static float FieldYaw(in C3SowingRule sowing, int quarters) => sowing.Yaw + 90f * (quarters & 3);

        // Every patch of a mill at millPosition in sowing order, and whether it
        // can be sown now, before the price. The placement ghost passes the
        // unbuilt mill's cells as occupied: the patches on them are left out.
        // A turned mill (C3BuildingTurn) turns its square about the square's
        // centre: on the 45° lattice a quarter turn lands each patch on a
        // patch's place, so only the sowing order and the mill's own cells change.
        public static void FieldPatches(
            in C3SowingRule sowing,
            float2 millPosition,
            int quarters,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            NativeParallelMultiHashMap<int2, MillResource> resources,
            HashSet<int>? occupied,
            List<(float2 Position, bool Sowable)> patches)
        {
            int rows = sowing.Rows;
            float spacing = sowing.Spacing;
            float gridSize = math.sqrt(2f) * spacing;
            float2 origin = new(
                math.floor((millPosition.x + spacing) / gridSize) * gridSize,
                -math.floor((-millPosition.y + spacing * 0.5f) /
                    gridSize) * gridSize);
            float sine = math.SQRT2 * 0.5f;
            float cosine = sine;
            float resourceRadius = spacing * 0.9f * 3f;
            float first = -((rows - 0.5f) * spacing * 0.5f);
            float2 centre = origin + RotateGrid45ToWorld(new float2(first + (rows - 1) * spacing * 0.5f), sine, cosine);
            for (int index = 0; index < rows * rows; index++)
            {
                float2 offset = new(
                    first + index % rows * spacing,
                    first + index / rows * spacing);
                float2 position = centre + C3BuildingTurn.Turn(origin + RotateGrid45ToWorld(
                    offset,
                    sine,
                    cosine) - centre, quarters);
                int collision = Collision(position, ref navigation, dynamicTags, occupied, sine, cosine);
                if (collision == OnOccupied) continue;
                patches.Add((position, collision == Free && !NearResource(resources, position, resourceRadius)));
            }
        }

        public static void AddResource(NativeParallelMultiHashMap<int2, MillResource> resources, float2 position,
            bool deposit) =>
            resources.Add((int2)math.floor(position / ResourceCellSize),
                new MillResource { Position = position, Deposit = deposit });

        private const int Free = 0, Blocked = 1, OnOccupied = 2;

        private static int Collision(
            float2 position,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            HashSet<int>? occupied,
            float sine,
            float cosine)
        {
            int result = Free;
            for (int index = 0; index < 25; index++)
            {
                float2 sampleOffset = new(
                    (-2 + index / 5) * CollisionCellSize,
                    (-2 + index % 5) * CollisionCellSize);
                float2 sample = position + RotateGrid45ToWorld(
                    sampleOffset,
                    sine,
                    cosine);
                if (!C3NavigationMapQueries.TryWorldToCell(
                        ref navigation,
                        new float3(sample.x, 0f, sample.y),
                        out C3NavigationCell cell))
                    result = Blocked;
                else if (occupied != null && occupied.Contains(cell.Row * navigation.Width + cell.Column))
                    return OnOccupied;
                // Any tag blocks a patch, bridges included.
                else if (C3NavigationMapQueries.GetTag(ref navigation, dynamicTags, cell) > 0)
                    result = Blocked;
            }

            return result;
        }

        public struct MillResource
        {
            public float2 Position;
            public bool Deposit;
        }

        [BurstCompile]
        private partial struct BuildResourceIndexJob : IJobEntity
        {
            public NativeParallelMultiHashMap<int2, MillResource> Resources;
            [ReadOnly] public ComponentLookup<C3ResourceDeposit> Deposits;

            private void Execute(Entity entity, in LocalTransform transform)
            {
                AddResource(Resources, transform.Position.xz, Deposits.HasComponent(entity));
            }
        }

        private static bool NearResource(NativeParallelMultiHashMap<int2, MillResource> resources, float2 position,
            float radius)
        {
            int2 minimum = (int2)math.floor((position - radius) / ResourceCellSize);
            int2 maximum = (int2)math.floor((position + radius) / ResourceCellSize);
            for (int row = minimum.y; row <= maximum.y; row++)
            for (int column = minimum.x; column <= maximum.x; column++)
            {
                if (!resources.TryGetFirstValue(new int2(column, row), out MillResource resource, out var iterator))
                    continue;
                do
                {
                    float allowed = resource.Deposit ? radius : radius / 3f;
                    if (math.distancesq(position, resource.Position) < allowed * allowed) return true;
                } while (resources.TryGetNextValue(out resource, ref iterator));
            }
            return false;
        }

        private static float2 RotateGrid45ToWorld(
            float2 value,
            float sine,
            float cosine) => new(
            value.x * cosine + value.y * sine,
            value.x * sine - value.y * cosine);
    }

}
