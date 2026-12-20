// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3Objects;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    internal struct C3ScheduledConstructionCommand : IComponentData
    {
        public uint PlayerSlot;
        public C3NationUnitIndex Definition;
        public C3ConstructionTargetKind TargetKind;
        public C3OrderQueueMode QueueMode;
        public float2 TargetPosition;
        public ulong TargetEntityId;
    }

    [InternalBufferCapacity(16)]
    internal struct C3ConstructionCommandBuilder : IBufferElementData
    {
        public ulong EntityId;
    }

    // The Unity cells of a laid wall, in order.
    [InternalBufferCapacity(0)]
    internal struct C3ConstructionCommandWallCell : IBufferElementData
    {
        public int2 Cell;
    }

    // The ground positions of planned sites, in the order they are laid.
    [InternalBufferCapacity(0)]
    internal struct C3ConstructionCommandSite : IBufferElementData
    {
        public float2 Position;
    }

    // A site laid with others in one command: its builders move on to the
    // batch's next site when it is done.
    public struct C3ConstructionBatch : IComponentData
    {
        // The id of the batch's first site.
        public ulong Id;
    }

    internal static class C3AuthorityConstructionIngress
    {
        public static bool TryEnqueue(
            EntityManager entityManager,
            uint playerSlot,
            IReadOnlyList<WorldEntityId> builders,
            C3NationUnitId definition,
            C3ConstructionTargetKind targetKind,
            float2 targetPosition,
            ulong targetEntityId,
            ulong tick,
            ref C3AuthorityCommandSequence sequence, C3ReplyAddress reply = default,
            C3OrderQueueMode queueMode = C3OrderQueueMode.Replace,
            IReadOnlyList<int2>? wallCells = null,
            IReadOnlyList<float2>? sites = null)
        {
            if (builders == null || builders.Count == 0 ||
                builders.Count > C3ConstructBuildingCommandCodec
                    .MaximumCommandBuilderCount ||
                !definition.IsValid ||
                !Enum.IsDefined(typeof(C3ConstructionTargetKind), targetKind) ||
                (targetKind == C3ConstructionTargetKind.Ground &&
                 !math.all(math.isfinite(targetPosition))) ||
                (targetKind == C3ConstructionTargetKind.WallLine &&
                 (wallCells == null || wallCells.Count == 0 ||
                  wallCells.Count > C3ConstructBuildingCommandCodec.MaximumWallCellCount)) ||
                (targetKind == C3ConstructionTargetKind.Sites &&
                 (sites == null || sites.Count == 0 ||
                  sites.Count > C3ConstructBuildingCommandCodec.MaximumSiteCount)) ||
                (targetKind is C3ConstructionTargetKind.ResourceDeposit or
                     C3ConstructionTargetKind.ExistingBuilding &&
                 targetEntityId == 0))
            {
                return false;
            }

            Entity entity = C3ScheduledCommands.Enqueue(
                entityManager,
                tick,
                ref sequence,
                C3AuthorityCommandKind.Construction,
                new C3ScheduledConstructionCommand
                {
                    PlayerSlot = playerSlot,
                    Definition = C3WorldCatalogAccess.Get(entityManager).Match.IndexOrNone(definition),
                    TargetKind = targetKind,
                    QueueMode = queueMode,
                    TargetPosition = targetPosition,
                    TargetEntityId = targetEntityId
                },
                builders,
                id => new C3ConstructionCommandBuilder { EntityId = id }, reply: reply);

            if (targetKind == C3ConstructionTargetKind.WallLine)
            {
                DynamicBuffer<C3ConstructionCommandWallCell> cells =
                    entityManager.AddBuffer<C3ConstructionCommandWallCell>(entity);
                foreach (int2 cell in wallCells!)
                    cells.Add(new C3ConstructionCommandWallCell { Cell = cell });
            }

            if (targetKind == C3ConstructionTargetKind.Sites)
            {
                DynamicBuffer<C3ConstructionCommandSite> positions =
                    entityManager.AddBuffer<C3ConstructionCommandSite>(entity);
                foreach (float2 site in sites!)
                    positions.Add(new C3ConstructionCommandSite { Position = site });
            }

            return true;
        }
    }

    internal static class C3ConstructionSites
    {
        // A new site's hit points, which building it raises with its progress
        // to its maximum.
        internal static int InitialHitPoints(int maximum) => math.min(10, maximum);

        // The hit points and stage building a site to progress leaves it with.
        internal static int HitPointsAt(int maximum, float progress) =>
            (int)math.round(math.lerp(InitialHitPoints(maximum), maximum, progress));

        internal static byte StageAt(float progress) => (byte)math.min(3, (int)math.floor(progress * 4f));

        // The building as an unfinished site that far along, no builder at it,
        // its stage and hit points where building it there leaves them.
        internal static void Unfinish(EntityManager entities, Entity building, float progress)
        {
            C3ConstructionSite site = entities.GetComponentData<C3ConstructionSite>(building);
            site.Status = C3ConstructionStatus.Unfinished;
            site.Progress = progress;
            site.VisualStage = StageAt(progress);
            site.RepairProgress = 0f;
            site.ActiveBuilderCount = 0;
            entities.SetComponentData(building, site);
            C3Health health = entities.GetComponentData<C3Health>(building);
            health.CurrentHitPoints = HitPointsAt(health.MaximumHitPoints, progress);
            entities.SetComponentData(building, health);
        }

        internal static IReadOnlyList<float2> BuilderPoints(EntityManager entities, Entity site,
            C3ConstructionDefinition definition)
        {
            if (entities.HasComponent<C3WallPiece>(site))
                return definition.Wall!.Piece(entities.GetComponentData<C3WallPiece>(site).Sprite).BuilderPoints;
            IReadOnlyList<float2> points = definition.BuilderPoints(definition.MaximumBuilderCount);
            int quarters = C3BuildingTurn.Of(entities, site);
            return quarters == 0 ? points : C3BuildingTurn.Turn(points, quarters);
        }

        // A new unfinished building of the side's at 10 HP of the maximum
        // its research gives it. It is destroyed again if it cannot stand.
        public static Entity Spawn(EntityManager entities, WorldEntityId siteId,
            C3NationUnitId id,
            ContentKey content,
            float durationSeconds,
            IReadOnlyList<int2> footprint,
            int obstaclePriority,
            C3MineDefinition? mine,
            C3WallPieceDefinition? wallPiece,
            float2 position,
            float height,
            ulong boundDeposit,
            uint playerSlot)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            if (!catalogs.NationUnits.TryResolve(
                    id,
                    out C3NationUnitIndex gameplayIndex,
                    out var gameplayDefinition))
            {
                throw new InvalidOperationException(
                    $"Gameplay definition '{id}' is unavailable.");
            }

            bool produces = catalogs.Production.TryGetMenu(id, out _);
            bool mill = gameplayDefinition.Definition.Usage == C3ObjectUsage.Mill;
            using NativeList<ComponentType> types = C3ObjectSpawner.Types(Allocator.Temp);
            C3ObjectSpawner.OwnTypes(types, selectable: true);
            if (wallPiece != null) C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3WallPiece>());
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3Building>());
            if (produces)
            {
                C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3ProductionOrder>());
                C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3ProductionReplication>());
            }
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3ConstructionSite>());
            if (mill)
            {
                C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3MillState>());
                C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3MillSeedRequest>());
            }
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3ConstructionReplication>());
            Entity site = C3ObjectSpawner.Create(entities, types, siteId, C3WorldCatalogAccess.NamedIds(entities).Resolve(content),
                WorldObjectKind.Building, LocalTransform.FromPosition(new float3(position.x, height, position.y)));
            try
            {
                if (wallPiece != null)
                    entities.SetComponentData(site, new C3WallPiece { Sprite = (byte)wallPiece.Sprite });
                C3ObjectSpawner.Own(entities, site, new PlayerSlotId(playerSlot), gameplayIndex, gameplayDefinition);
                C3Health health = entities.GetComponentData<C3Health>(site);
                health.CurrentHitPoints = InitialHitPoints(health.MaximumHitPoints);
                entities.SetComponentData(site, health);
                if (produces)
                    entities.SetComponentEnabled<C3ProductionReplication>(
                        site,
                        false);
                if (gameplayDefinition.Definition.Combat.HasRuntimeCombat)
                    C3UnitEntityComponents.AddStaticCombat(entities, site);
                entities.SetComponentData(site, new C3ConstructionSite
                {
                    DurationSeconds = durationSeconds,
                    BoundDepositEntityId = boundDeposit,
                    Status = C3ConstructionStatus.Unfinished
                });
                if (mine != null)
                {
                    C3MineAuthority.AddMineComponents(
                        entities,
                        site,
                        mine);
                }
                if (mill)
                    entities.GetBuffer<C3MillSeedRequest>(site).Add(default);
                entities.SetComponentEnabled<C3ConstructionReplication>(
                    site,
                    false);
                if (C3NavigationObstacleCommands.Stamp(
                        entities,
                        site,
                        obstaclePriority,
                        footprint,
                        siteId.Value) != C3NavigationObstacleCommandResult.Queued)
                {
                    throw new InvalidOperationException(
                        "Could not stamp a construction footprint.");
                }

                entities.SetName(site, $"C3 Construction Site: {id}");
                return site;
            }
            catch
            {
                entities.DestroyEntity(site);
                throw;
            }
        }

    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(C3AuthorityCommandExecutionSystem))]
    [UpdateBefore(typeof(C3UnitSimulationGroup))]
    public partial class C3ConstructionPlacementSystem : SystemBase
    {
        private static readonly ProfilerMarker ApplyMarker = new("C3.Construction.Apply");
        private static readonly ProfilerMarker ValidateBuildersMarker = new("C3.Construction.ValidateBuilders");
        private static readonly ProfilerMarker GatherBlockersMarker = new("C3.Construction.GatherBlockers");
        private static readonly ProfilerMarker SynchronizeEntityIndexMarker = new("C3.Construction.SynchronizeEntityIndex");
        private static readonly ProfilerMarker TryAssignBuilderPointsMarker = new("C3.Construction.TryAssignBuilderPoints");
        private static readonly ProfilerMarker SpawnSiteMarker = new("C3.Construction.SpawnSite");
        private static readonly ProfilerMarker ClearEnvironmentInsideFootprintMarker = new("C3.Construction.ClearEnvironmentInsideFootprint");
        private static readonly ProfilerMarker SortBuildersForBuildMarker = new("C3.Construction.SortBuildersForBuild");
        private static readonly ProfilerMarker ValidateFootprintMarker = new("C3.Construction.ValidateFootprint");
        private static readonly ProfilerMarker EconomyAndCommitMarker = new("C3.Construction.EconomyAndCommit");

        private readonly C3WorldEntityLookup entitiesById = new();
        private readonly List<(ulong Id, Entity Entity)> builders = new();
        private readonly List<(int Orders, float Distance, ulong Id, Entity Entity)> builderKeys = new();
        private readonly HashSet<ulong> builderIds = new();
        private readonly HashSet<ulong> assignedBuilderIds = new();
        private readonly List<(ulong Id, float2 Point)> assignedBuilders = new();
        private readonly HashSet<int> assignedBuilderPoints = new();
        private readonly List<(Entity Builder, float2 Destination)>
            builderAssignments = new();
        private readonly List<float2> builderPositions = new();
        private readonly C3ConstructionBuilderPoints builderPoints = new();
        private readonly List<C3ConstructionPlacementBlocker> blockers = new();
        private readonly List<C3ConstructionPlacementBlocker> ownBlockers = new();
        private readonly List<C3ConstructionPlacementBlocker> resourceBlockers = new();
        private readonly List<C3ResourceCost> price = new(6);
        private readonly List<int2> wallCells = new();
        private readonly List<float2> batchSites = new();
        private readonly List<(ulong Id, Entity Entity)> batchBuilders = new();
        private readonly List<(ulong Id, Entity Entity)> batchPool = new();
        private readonly HashSet<int> batchCells = new();
        private readonly List<LaidSite> laidSites = new();
        private readonly List<(ulong Id, Entity Entity)> freeBuilders = new();
        private const int MaximumSitesPerTick = 64;
        private readonly Dictionary<uint, int> sitesThisTick = new();
        private ulong sitesTick = ulong.MaxValue;
        private readonly List<int> wallSprites = new();
        private readonly List<(ulong Id, int Sprite, int2 Cell)> wallSites = new();
        private readonly List<C3ConstructionPlacementResult> wallResults = new();
        private readonly List<(ulong Id, float2 Position, IReadOnlyList<float2> Points)> wallQueue = new();
        private readonly Dictionary<int2, Entity> wallByCell = new();
        private readonly Queue<int2> wallFrontier = new();
        private readonly List<(ulong Id, Entity Entity)> wallSurplus = new();
        private readonly C3WallPlacementContext wallContext = new();
        private EntityQuery wallPieces;
        private EntityQuery entityIds;
        private EntityQuery obstacleBuildings;
        private EntityQuery ownObstacles;
        private readonly HashSet<int2> ownObstacleCells = new();
        // The known-map fill (UnreachableOnKnownMap) works in a square of
        // this many navigation cells either side of the site.
        private const int KnownMapRadius = 128;
        private const int KnownMapSide = 2 * KnownMapRadius + 1;
        // How far an obstacle's cells may lie from its anchor.
        private const int KnownMapObstacleReach = 32;
        private bool[] staticLandBlocked = Array.Empty<bool>();
        private BlobAssetReference<C3NavigationMapBlob> staticLandBlockedMap;
        private readonly int[] knownMapMarks = new int[KnownMapSide * KnownMapSide];
        private readonly int[] knownMapFrontier = new int[KnownMapSide * KnownMapSide];
        private int knownMapGeneration;
        private readonly C3SurfaceResourceIndex environmentIndex = new();
        private readonly C3SurfaceResourceIndex decorIndex = new();
        private EntityQuery decor;
        private int indexedDecorCount = -1;
        private int indexedDecorOrderVersion = -1;
        private readonly HashSet<Entity> placementCandidates = new();
        private EntityQuery identities;
        private EntityQuery builderOrders;
        private EntityQuery environmentResources;
        private EntityQuery topologyMaps;
        private EntityQuery navigationMaps;
        private EntityQuery terrains;
        private C3UnitSpatialIndexSystem unitIndex = null!;
        private int indexedEnvironmentResourceCount = -1;
        private int indexedEnvironmentResourceOrderVersion = -1;

        private C3WorldCatalogs Catalogs => C3WorldCatalogAccess.Get(EntityManager);

        private C3ConstructionCatalog ConstructionCatalog =>
            Catalogs.Construction;

        protected override void OnCreate()
        {
            entityIds = C3ObjectSpawner.IdSequence(EntityManager);
            // Every accepted builder or target has one of these components.
            // Environment blockers are looked up separately by rectangle.
            identities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform>()
                .WithAny<C3Unit, C3ConstructionSite, C3ResourceDeposit>()
                .Build(this);
            builderOrders = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3UnitOrder>()
                .WithAny<C3Unit, C3ConstructionSite, C3ResourceDeposit>()
                .Build(this);
            environmentResources = GetEntityQuery(
                ComponentType.ReadOnly<C3EnvironmentResource>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            decor = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Environment, WorldEntityIdentity, LocalTransform>()
                .WithNone<C3EnvironmentResource>()
                .Build(this);
            topologyMaps = GetEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>(),
                ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
            navigationMaps = GetEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>());
            terrains = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            wallPieces = GetEntityQuery(ComponentType.ReadOnly<C3WallPiece>(),
                ComponentType.ReadOnly<WorldEntityOwner>(), ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<C3LifeState>());
            ownObstacles = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NavigationObstacleCell, WorldEntityOwner, LocalTransform>()
                .Build(this);
            obstacleBuildings = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Building, C3NavigationObstacleCell, LocalTransform>()
                .WithNone<C3WallPiece>()
                .Build(this);
            unitIndex = World.GetOrCreateSystemManaged<C3UnitSpatialIndexSystem>();
        }

        protected override void OnDestroy()
        {
            entitiesById.Dispose();
            environmentIndex.Dispose();
            decorIndex.Dispose();
            placementCandidates.Clear();
            builderPoints.Dispose();
        }

        protected override void OnUpdate()
        {
            // The identity index only serves Apply, which synchronizes it on
            // demand; rebuilding it here cost a full unit scan on every
            // structural change, i.e. every tick of a battle.
            RefreshEnvironmentIndex();
        }

        internal C3EconomyBlockReason Apply(Entity commandEntity, C3ScheduledConstructionCommand command, ulong tick,
            out C3ConstructionPlacementResult placement)
        {
            using var profile = ApplyMarker.Auto();
            placement = C3ConstructionPlacementResult.Valid;
            if (navigationMaps.CalculateEntityCount() != 1 || terrains.CalculateEntityCount() != 1)
                return C3EconomyBlockReason.InvalidConstruction;
            using (SynchronizeEntityIndexMarker.Auto())
            {
                SynchronizeEntityIndex();
                unitIndex.Refresh();
                RefreshEnvironmentIndex();
            }
            var obstacles = World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (obstacles == null) return C3EconomyBlockReason.InvalidConstruction;
            var navigation = navigationMaps.GetSingleton<C3NavigationMap>();
            var terrain = terrains.GetSingleton<C3CombatTerrain>();
            wallCells.Clear();
            if (EntityManager.HasBuffer<C3ConstructionCommandWallCell>(commandEntity))
                foreach (C3ConstructionCommandWallCell cell in
                         EntityManager.GetBuffer<C3ConstructionCommandWallCell>(commandEntity))
                    wallCells.Add(C3WallLayout.FromUnityCell(cell.Cell));
            batchSites.Clear();
            if (EntityManager.HasBuffer<C3ConstructionCommandSite>(commandEntity))
                foreach (C3ConstructionCommandSite site in EntityManager.GetBuffer<C3ConstructionCommandSite>(commandEntity))
                    batchSites.Add(site.Position);
            return TryExecute(command, tick, EntityManager.GetBuffer<C3ConstructionCommandBuilder>(commandEntity),
                ref navigation.Blob.Value, obstacles.DynamicTags, ref terrain.Blob.Value, out placement);
        }

        private C3EconomyBlockReason TryExecute(
            in C3ScheduledConstructionCommand command,
            ulong tick,
            DynamicBuffer<C3ConstructionCommandBuilder> commandBuilders,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            out C3ConstructionPlacementResult placement)
        {
            placement = C3ConstructionPlacementResult.Valid;
            builders.Clear();
            C3ConstructionCatalog constructionCatalog = ConstructionCatalog;
            if (!constructionCatalog.TryGetDefinition(
                    C3WorldCatalogAccess.Get(EntityManager).Match.IdOrNone(command.Definition),
                    out var requested) ||
                !ValidateBuilders(command, commandBuilders, requested))
            {
                return C3EconomyBlockReason.InvalidConstruction;
            }

            C3ConstructionDefinition definition = requested;
            if (requested.Wall != null &&
                command.TargetKind != C3ConstructionTargetKind.ExistingBuilding)
            {
                return command.TargetKind == C3ConstructionTargetKind.WallLine
                    ? TryExecuteWall(command, requested, tick, ref navigation, dynamicTags, ref terrain, out placement)
                    : C3EconomyBlockReason.InvalidConstruction;
            }

            if (command.TargetKind == C3ConstructionTargetKind.ExistingBuilding)
            {
                return TryAssignExistingBuilding(
                    command,
                    requested,
                    ref navigation,
                    dynamicTags,
                    out placement) ? C3EconomyBlockReason.None : C3EconomyBlockReason.InvalidConstruction;
            }

            if (command.TargetKind == C3ConstructionTargetKind.Sites)
            {
                return requested.PlacementKind == C3ConstructionPlacementKind.Ground
                    ? TryExecuteSites(command, requested, tick, ref navigation, dynamicTags, ref terrain, out placement)
                    : C3EconomyBlockReason.InvalidConstruction;
            }

            float2 position;
            float siteHeight;
            ulong boundDeposit = 0;
            if (requested.PlacementKind ==
                C3ConstructionPlacementKind.ResourceDeposit)
            {
                if (command.TargetKind !=
                    C3ConstructionTargetKind.ResourceDeposit ||
                    !entitiesById.TryGetValue(command.TargetEntityId,
                        out Entity deposit) ||
                    !EntityManager.HasComponent<C3ResourceDeposit>(deposit))
                {
                    return C3EconomyBlockReason.InvalidConstruction;
                }

                C3ResourceDeposit resource = EntityManager.GetComponentData<
                    C3ResourceDeposit>(deposit);
                if (resource.ClaimedByEntityId != 0)
                {
                    return C3EconomyBlockReason.InvalidConstruction;
                }

                definition = constructionCatalog.MineVariant(
                    requested.Id.NationSid.ToString(),
                    resource.Kind);
                LocalTransform depositTransform = EntityManager
                    .GetComponentData<LocalTransform>(deposit);
                position = depositTransform.Position.xz;
                siteHeight = depositTransform.Position.y;
                boundDeposit = command.TargetEntityId;
            }
            else
            {
                if (command.TargetKind != C3ConstructionTargetKind.Ground)
                {
                    return C3EconomyBlockReason.InvalidConstruction;
                }

                position = C3ConstructionPlacement.SnapGround(
                    command.TargetPosition);
                siteHeight = C3ConstructionPlacement.GroundHeight(
                    ref terrain,
                    ref navigation,
                    position);
            }

            C3EconomyBlockReason result = PlaceSite(command, definition, position, siteHeight, boundDeposit, tick,
                definition.MaximumBuilderCount, null, ref navigation, dynamicTags, ref terrain, out placement,
                out _, out ulong siteId);
            if (result != C3EconomyBlockReason.None) return result;
            foreach ((Entity builder, float2 destination) in builderAssignments)
            {
                C3OrderCommands.Build(
                    EntityManager,
                    builder,
                    siteId,
                    destination,
                    command.PlayerSlot,
                    targetDirection: math.normalizesafe(
                        position - destination,
                        new float2(0f, 1f)), queueMode: command.QueueMode);
            }

            return C3EconomyBlockReason.None;
        }

        // Validates and lays one site, charging its price, with the first
        // builderLimit of the builders list (fewest orders, then nearest)
        // given builder points in builderAssignments. occupied: map cells of
        // sites this command already laid, which the dynamic layer does not
        // hold until the obstacle system runs.
        private C3EconomyBlockReason PlaceSite(
            in C3ScheduledConstructionCommand command,
            C3ConstructionDefinition definition,
            float2 position,
            float siteHeight,
            ulong boundDeposit,
            ulong tick,
            int builderLimit,
            HashSet<int>? occupied,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            out C3ConstructionPlacementResult placement,
            out Entity site,
            out ulong siteId)
        {
            placement = C3ConstructionPlacementResult.Valid;
            site = Entity.Null;
            siteId = 0;
            float2 footprintMinimum = position;
            float2 footprintMaximum = position;
            foreach (int2 offset in definition.Footprint)
            {
                float2 cell = position + new float2(
                    offset.x * C3ConstructionPlacement.NavigationCellSize,
                    -offset.y * C3ConstructionPlacement.NavigationCellSize);
                footprintMinimum = math.min(footprintMinimum, cell);
                footprintMaximum = math.max(footprintMaximum, cell);
            }

            GatherBlockers(footprintMinimum, footprintMaximum);
            // The original checks terrain/height, resource clearance and unit
            // bodies in this order. Only the broad-phase candidates change;
            // Validate retains those rules.
            using (ValidateFootprintMarker.Auto())
            placement =
                C3ConstructionPlacement.Validate(
                    definition,
                    position,
                    boundDeposit,
                    ref navigation,
                    dynamicTags,
                    ref terrain,
                    blockers,
                    occupied: occupied);
            if (placement != C3ConstructionPlacementResult.Valid)
            {
                placement = placement == C3ConstructionPlacementResult.UnitCollision &&
                    SplitOwnUnits(command.PlayerSlot) &&
                    C3ConstructionPlacement.Validate(definition, position, boundDeposit, ref navigation, dynamicTags,
                        ref terrain, ownBlockers) == C3ConstructionPlacementResult.UnitCollision &&
                    C3ConstructionPlacement.Validate(definition, position, boundDeposit, ref navigation, dynamicTags,
                        ref terrain, resourceBlockers) == C3ConstructionPlacementResult.Valid
                        ? placement
                        : Disclosed(placement, definition.Footprint, position, command.PlayerSlot, ref navigation);
                return C3EconomyBlockReason.InvalidConstruction;
            }

            SortBuildersForBuild(position);
            int builderCount = math.min(builderLimit, definition.MaximumBuilderCount);
            if (builders.Count > builderCount)
            {
                builders.RemoveRange(
                    builderCount,
                    builders.Count - builderCount);
            }

            assignedBuilderPoints.Clear();
            // The original lays a site no builder can reach, and they stand
            // still; Unreachable construction set to Forbidden refuses it.
            if (!TryAssignBuilderPoints(definition, position, ref navigation, dynamicTags) &&
                SystemAPI.TryGetSingleton(out C3MatchRuleSet rules) && rules.Rules.UnreachableConstructionForbidden)
            {
                placement = UnreachableOnKnownMap(definition.BuilderPoints(definition.MaximumBuilderCount), position,
                    command.PlayerSlot, ref navigation)
                    ? C3ConstructionPlacementResult.Unreachable
                    : C3ConstructionPlacementResult.Blocked;
                return C3EconomyBlockReason.InvalidConstruction;
            }

            using var economyProfile = EconomyAndCommitMarker.Auto();
            C3WorldCatalogs catalogs = Catalogs;
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, command.PlayerSlot, out Entity playerEntity,
                    out C3PlayerEconomyState economy))
                return C3EconomyBlockReason.InvalidConstruction;
            C3EconomyBlockReason access = C3EconomyRules.ObjectAccess(economy, catalogs, definition.Id,
                definition.UnitLockId, definition.UnitLockCount);
            if (access != C3EconomyBlockReason.None) return access;
            if (C3EconomyAuthority.TotalObjects(EntityManager) >= SystemAPI.GetSingleton<C3WorldLimits>().ObjectLimit)
                return C3EconomyBlockReason.WorldObjectLimit;
            C3EconomyRules.CurrentPrice(economy, catalogs, definition.Id,
                price);
            C3PlayerResourceLedger ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(playerEntity);
            if (!ledger.CanAfford(price)) return C3EconomyBlockReason.InsufficientResources;
            WorldEntityId newSite = C3ObjectSpawner.AllocateId(entityIds);
            siteId = newSite.Value;
            site = SpawnSite(newSite, definition, position, boundDeposit, command.PlayerSlot, siteHeight);
            ComputeBuilderPoints(site, definition, ref navigation, dynamicTags);

            ledger.Debit(price);
            foreach (C3ResourceCost cost in price)
                economy.Statistics.ChangeResource(C3ResourceStatistic.Buildings, cost.Kind, cost.Amount);
            EntityManager.SetComponentData(playerEntity, ledger);
            C3EconomyAuthority.MarkResourcesDirty(EntityManager, playerEntity, tick);
            C3EconomyAuthority.Created(EntityManager, site, playerEntity,
                economy, catalogs.NationUnits, tick);

            ClearEnvironmentInsideFootprint(definition.Footprint, position);

            if (boundDeposit != 0)
            {
                Entity deposit = entitiesById[boundDeposit];
                C3ResourceDeposit resource = EntityManager.GetComponentData<
                    C3ResourceDeposit>(deposit);
                resource.ClaimedByEntityId = siteId;
                EntityManager.SetComponentData(deposit, resource);
            }

            return C3EconomyBlockReason.None;
        }

        // Planned sites, laid in order as one command, are a queue: each takes
        // as many of the builders still free as it has builder points, fewest
        // orders then nearest first, as the original orders a shift-laid row;
        // sites past the builders get none, and a builder whose site is done
        // moves on to the batch's first unfinished one (C3ConstructionSystem).
        // A shortage stops the batch and the sites laid so far stay; builders
        // a refused or unlaid site left free join the laid ones. A player lays
        // at most MaximumSitesPerTick planned sites a tick: one command carries
        // as many sites as the per-peer command budget
        // (C3NetworkTransportSystem) admits commands.
        private C3EconomyBlockReason TryExecuteSites(
            in C3ScheduledConstructionCommand command,
            C3ConstructionDefinition definition,
            ulong tick,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            out C3ConstructionPlacementResult placement)
        {
            placement = C3ConstructionPlacementResult.Valid;
            if (batchSites.Count == 0) return C3EconomyBlockReason.InvalidConstruction;
            if (sitesTick != tick)
            {
                sitesTick = tick;
                sitesThisTick.Clear();
            }

            sitesThisTick.TryGetValue(command.PlayerSlot, out int placed);
            if (placed + batchSites.Count > MaximumSitesPerTick) return C3EconomyBlockReason.Rejected;
            sitesThisTick[command.PlayerSlot] = placed + batchSites.Count;
            batchBuilders.Clear();
            batchBuilders.AddRange(builders);
            batchPool.Clear();
            batchPool.AddRange(builders);
            batchCells.Clear();
            laidSites.Clear();
            IReadOnlyList<float2> points = definition.BuilderPoints(definition.MaximumBuilderCount);
            C3ConstructionPlacementResult refused = C3ConstructionPlacementResult.Valid;
            C3EconomyBlockReason stopped = C3EconomyBlockReason.None;
            for (int index = 0; index < batchSites.Count; index++)
            {
                int share = batchPool.Count > 0 ? definition.MaximumBuilderCount : 0;
                builders.Clear();
                // When Unreachable construction is Forbidden, a site past the builders
                // still needs one that can reach it.
                builders.AddRange(share > 0 ? batchPool : batchBuilders);
                float2 position = C3ConstructionPlacement.SnapGround(batchSites[index]);
                C3EconomyBlockReason result = PlaceSite(command, definition, position,
                    C3ConstructionPlacement.GroundHeight(ref terrain, ref navigation, position), 0, tick, math.max(1, share),
                    batchCells, ref navigation, dynamicTags, ref terrain, out C3ConstructionPlacementResult sitePlacement,
                    out Entity site, out ulong siteId);
                if (result == C3EconomyBlockReason.InvalidConstruction)
                {
                    refused = sitePlacement;
                    continue;
                }

                if (result != C3EconomyBlockReason.None)
                {
                    stopped = result;
                    break;
                }

                EntityManager.AddComponentData(site, new C3ConstructionBatch
                {
                    Id = laidSites.Count == 0 ? siteId : laidSites[0].Id
                });
                C3ConstructionPlacement.AddFootprintCells(definition.Footprint, position, ref navigation, batchCells);
                var laid = new LaidSite(siteId, position);
                laidSites.Add(laid);
                if (share == 0) continue;
                foreach ((Entity builder, float2 destination) in builderAssignments)
                    OrderBatchBuilder(command, builder, laid, destination, points);
            }

            if (laidSites.Count > 0) AssignFreeBuilders(command, definition, points, ref navigation, dynamicTags);
            if (stopped != C3EconomyBlockReason.None) return stopped;
            if (laidSites.Count > 0) return C3EconomyBlockReason.None;
            placement = refused;
            return C3EconomyBlockReason.InvalidConstruction;
        }

        private sealed class LaidSite
        {
            public LaidSite(ulong id, float2 position)
            {
                Id = id;
                Position = position;
            }

            public ulong Id { get; }
            public float2 Position { get; }
            public int Builders { get; set; }
            // Its builder points with a builder.
            public HashSet<int> Points { get; } = new();
        }

        private void OrderBatchBuilder(in C3ScheduledConstructionCommand command, Entity builder, LaidSite site,
            float2 destination, IReadOnlyList<float2> points)
        {
            C3OrderCommands.Build(EntityManager, builder, site.Id, destination, command.PlayerSlot,
                targetDirection: math.normalizesafe(site.Position - destination, new float2(0f, 1f)),
                queueMode: command.QueueMode);
            site.Builders++;
            int point = FindBuilderPoint(points, site.Position, destination);
            if (point >= 0) site.Points.Add(point);
            batchPool.RemoveAll(free => free.Entity == builder);
        }

        // Builders still free join the first laid site with a builder point
        // free.
        private void AssignFreeBuilders(in C3ScheduledConstructionCommand command,
            C3ConstructionDefinition definition, IReadOnlyList<float2> points,
            ref C3NavigationMapBlob navigation, in C3NavigationDynamicTags dynamicTags)
        {
            freeBuilders.Clear();
            freeBuilders.AddRange(batchPool);
            foreach ((ulong id, Entity builder) in freeBuilders)
            {
                foreach (LaidSite site in laidSites)
                {
                    if (site.Builders >= definition.MaximumBuilderCount) continue;
                    builders.Clear();
                    builders.Add((id, builder));
                    assignedBuilderPoints.Clear();
                    assignedBuilderPoints.UnionWith(site.Points);
                    if (!TryAssignBuilderPoints(definition, site.Position, ref navigation, dynamicTags)) continue;
                    OrderBatchBuilder(command, builder, site, builderAssignments[0].Destination, points);
                    break;
                }
            }
        }

        // A laid wall: every cell that still validates becomes its own
        // unfinished piece at 10 HP; an invalid cell leaves a gap. The original
        // charges nothing here: the build menu only requires one piece's price
        // to enter wall mode; completed pieces then count toward upkeep like
        // any building. The Paid walls rule charges each piece as it is laid
        // and stops at the first one the player cannot afford. The Reachable
        // sites rule refuses a piece none of the builders can walk to.
        private C3EconomyBlockReason TryExecuteWall(
            in C3ScheduledConstructionCommand command,
            C3ConstructionDefinition definition,
            ulong tick,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            out C3ConstructionPlacementResult placement)
        {
            placement = C3ConstructionPlacementResult.Valid;
            if (wallCells.Count == 0) return C3EconomyBlockReason.InvalidConstruction;
            for (int index = 1; index < wallCells.Count; index++)
                if (!C3WallLayout.AreAdjacent(wallCells[index - 1], wallCells[index]))
                    return C3EconomyBlockReason.InvalidConstruction;

            C3WorldCatalogs catalogs = Catalogs;
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, command.PlayerSlot, out Entity playerEntity,
                    out C3PlayerEconomyState economy))
                return C3EconomyBlockReason.InvalidConstruction;
            C3EconomyBlockReason access = C3EconomyRules.ObjectAccess(economy, catalogs, definition.Id,
                definition.UnitLockId, definition.UnitLockCount);
            if (access != C3EconomyBlockReason.None) return access;
            C3EconomyRules.CurrentPrice(economy, catalogs, definition.Id, price);
            if (!EntityManager.GetComponentData<C3PlayerResourceLedger>(playerEntity).CanAfford(price))
                return C3EconomyBlockReason.InsufficientResources;

            C3WallLayout.CreateSprites(wallCells, wallSprites);
            float2 minimum = float.MaxValue, maximum = float.MinValue;
            foreach (int2 cell in wallCells)
            {
                minimum = math.min(minimum, C3WallLayout.UnityCenter(cell));
                maximum = math.max(maximum, C3WallLayout.UnityCenter(cell));
            }

            GatherWallContext(minimum - 4f, maximum + 4f);
            GatherBlockers(minimum - 2f, maximum + 2f);
            C3ConstructionPlacement.ValidateWallLine(definition.Wall!, wallCells, wallSprites, command.PlayerSlot,
                wallContext, ref navigation, dynamicTags, ref terrain, blockers, wallResults);
            bool hasRules = SystemAPI.TryGetSingleton(out C3MatchRuleSet rules);
            if (hasRules && rules.Rules.UnreachableConstructionForbidden && TryGetTopology(out C3NavigationTopologySnapshot topology))
            {
                builderPositions.Clear();
                foreach ((_, Entity builder) in builders)
                    builderPositions.Add(EntityManager.GetComponentData<LocalTransform>(builder).Position.xz);
                for (int index = 0; index < wallCells.Count; index++)
                {
                    if (wallResults[index] != C3ConstructionPlacementResult.Valid) continue;
                    assignedBuilderPoints.Clear();
                    if (!builderPoints.TryAssign(definition.Wall!.Piece(wallSprites[index]).BuilderPoints,
                            C3WallLayout.UnityCenter(wallCells[index]), builderPositions, assignedBuilderPoints,
                            ref navigation, topology, dynamicTags, any: true))
                        wallResults[index] = C3ConstructionPlacementResult.Unreachable;
                }
            }

            int refused = LayWallPieces(definition, command.PlayerSlot, playerEntity, economy, tick, ref terrain,
                complete: false, paid: hasRules && rules.Rules.PaidWalls);
            if (wallSites.Count == 0)
            {
                if (refused >= 0)
                {
                    C3WallPieceDefinition piece = definition.Wall!.Piece(wallSprites[refused]);
                    if (wallResults[refused] == C3ConstructionPlacementResult.Unreachable &&
                        !UnreachableOnKnownMap(piece.BuilderPoints, C3WallLayout.UnityCenter(wallCells[refused]),
                            command.PlayerSlot, ref navigation))
                        wallResults[refused] = C3ConstructionPlacementResult.Blocked;
                    placement = wallResults[refused] == C3ConstructionPlacementResult.UnitCollision &&
                        SplitOwnUnits(command.PlayerSlot) &&
                        C3ConstructionPlacement.ValidateWallPiece(piece, wallCells[refused], command.PlayerSlot,
                            wallContext, ref navigation, dynamicTags, ref terrain, ownBlockers) ==
                        C3ConstructionPlacementResult.UnitCollision &&
                        C3ConstructionPlacement.ValidateWallPiece(piece, wallCells[refused], command.PlayerSlot,
                            wallContext, ref navigation, dynamicTags, ref terrain, resourceBlockers) ==
                        C3ConstructionPlacementResult.Valid
                            ? wallResults[refused]
                            : Disclosed(wallResults[refused], piece.Footprint, C3WallLayout.UnityCenter(wallCells[refused]),
                                command.PlayerSlot, ref navigation);
                }

                return C3EconomyBlockReason.InvalidConstruction;
            }

            // The original orders every builder to every piece and spreads
            // idle builders along the cluster. Each builder here starts at its
            // share of the line and works outward from there. Queued
            // destinations are approach hints; construction reserves a point
            // when the head runs.
            SortBuildersForBuild(C3WallLayout.UnityCenter(wallCells[0]));
            for (int builderIndex = 0; builderIndex < builders.Count; builderIndex++)
            {
                int start = builderIndex * wallSites.Count / builders.Count;
                for (int step = 0; step < wallSites.Count; step++)
                {
                    int index = step < wallSites.Count - start ? start + step : wallSites.Count - 1 - step;
                    (ulong siteId, int sprite, int2 cell) = wallSites[index];
                    float2 position = C3WallLayout.UnityCenter(cell);
                    IReadOnlyList<float2> points = definition.Wall!.Piece(sprite).BuilderPoints;
                    float2 from = EntityManager.GetComponentData<LocalTransform>(builders[builderIndex].Entity).Position.xz;
                    float2 destination = position + points[0];
                    foreach (float2 point in points)
                        if (math.distancesq(from, position + point) < math.distancesq(from, destination))
                            destination = position + point;
                    C3OrderCommands.Build(EntityManager, builders[builderIndex].Entity, siteId,
                        destination, command.PlayerSlot,
                        targetDirection: math.normalizesafe(position - destination, new float2(0f, 1f)),
                        queueMode: step == 0 ? command.QueueMode : C3OrderQueueMode.Append);
                }
            }

            return C3EconomyBlockReason.None;
        }

        // Lays every valid cell of wallCells as its own piece into wallSites;
        // a complete piece starts finished at full health. Returns the last
        // refused cell, or -1.
        private int LayWallPieces(C3ConstructionDefinition definition, uint slot, Entity playerEntity,
            C3PlayerEconomyState economy, ulong tick, ref C3CombatTerrainBlob terrain, bool complete, bool paid = false)
        {
            C3PlayerResourceLedger ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(playerEntity);
            C3WorldCatalogs catalogs = Catalogs;
            int objectLimit = SystemAPI.GetSingleton<C3WorldLimits>().ObjectLimit;
            int objects = C3EconomyAuthority.TotalObjects(EntityManager);
            wallSites.Clear();
            int refused = -1;
            for (int index = 0; index < wallCells.Count && objects < objectLimit; index++)
            {
                if (wallResults[index] != C3ConstructionPlacementResult.Valid)
                {
                    if (wallResults[index] != C3ConstructionPlacementResult.WallExists) refused = index;
                    continue;
                }

                if (paid)
                {
                    if (!ledger.CanAfford(price)) break;
                    ledger.Debit(price);
                    foreach (C3ResourceCost cost in price)
                        economy.Statistics.ChangeResource(C3ResourceStatistic.Buildings, cost.Kind, cost.Amount);
                }

                C3WallPieceDefinition piece = definition.Wall!.Piece(wallSprites[index]);

                float2 position = C3WallLayout.UnityCenter(wallCells[index]);
                WorldEntityId newSite = C3ObjectSpawner.AllocateId(entityIds);
                ulong siteId = newSite.Value;
                Entity site = SpawnSite(newSite, definition, position, 0, slot,
                    C3ConstructionPlacement.TerrainHeight(ref terrain, position), piece);

                if (complete)
                {
                    C3ConstructionSite construction = EntityManager.GetComponentData<C3ConstructionSite>(site);
                    construction.Progress = 1f;
                    construction.VisualStage = 3;
                    construction.Status = C3ConstructionStatus.Complete;
                    EntityManager.SetComponentData(site, construction);
                    C3Health health = EntityManager.GetComponentData<C3Health>(site);
                    health.CurrentHitPoints = health.MaximumHitPoints;
                    EntityManager.SetComponentData(site, health);
                }

                C3EconomyAuthority.Created(EntityManager, site, playerEntity,
                    economy, catalogs.NationUnits, tick);
                ClearEnvironmentInsideFootprint(piece.Footprint, position);
                wallSites.Add((siteId, piece.Sprite, wallCells[index]));
                objects++;
            }

            if (paid && wallSites.Count != 0)
            {
                EntityManager.SetComponentData(playerEntity, ledger);
                C3EconomyAuthority.MarkResourcesDirty(EntityManager, playerEntity, tick);
            }
            return refused;
        }

        // Cheat buildings at snapped ground positions: the build command's
        // placement rules (terrain, a port's coast, resources, unit bodies).
        // The indexes refresh once: the batch's buildings add no unit or
        // resource to them.
        public bool[] ValidateGround(C3NationUnitId id, float2[] positions, int quarters = 0)
        {
            var valid = new bool[positions.Length];
            if (navigationMaps.CalculateEntityCount() != 1 || terrains.CalculateEntityCount() != 1 ||
                !ConstructionCatalog.TryGetDefinition(id, out var definition))
                return valid;
            SynchronizeEntityIndex();
            unitIndex.Refresh();
            RefreshEnvironmentIndex();
            var obstacles = World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            var navigation = navigationMaps.GetSingleton<C3NavigationMap>();
            var terrain = terrains.GetSingleton<C3CombatTerrain>();
            int2[] footprint = C3BuildingTurn.Turn(definition.Footprint, quarters);
            for (int index = 0; index < positions.Length; index++)
            {
                float2 position = positions[index];
                float2 minimum = position, maximum = position;
                foreach (int2 offset in footprint)
                {
                    float2 cell = position + new float2(offset.x, -offset.y) * C3ConstructionPlacement.NavigationCellSize;
                    minimum = math.min(minimum, cell);
                    maximum = math.max(maximum, cell);
                }
                GatherBlockers(minimum, maximum);
                valid[index] = C3ConstructionPlacement.Validate(definition, position, 0, ref navigation.Blob.Value,
                    obstacles.DynamicTags, ref terrain.Blob.Value, blockers, quarters: quarters) == C3ConstructionPlacementResult.Valid;
            }
            return valid;
        }

        // A cheat wall: the same line validation as a
        // laid wall, without builders or price, every piece already finished.
        public C3ConstructionPlacementResult PlaceCompleteWall(uint slot, C3NationUnitId id,
            IReadOnlyList<int2> unityCells, ulong tick, out ulong[] ids)
        {
            ids = Array.Empty<ulong>();
            if (navigationMaps.CalculateEntityCount() != 1 || terrains.CalculateEntityCount() != 1 ||
                unityCells.Count == 0 || !ConstructionCatalog.TryGetDefinition(id, out var definition) ||
                definition.Wall == null || !C3EconomyAuthority.TryGetPlayer(EntityManager, slot, out Entity playerEntity, out var economy))
                return C3ConstructionPlacementResult.Blocked;
            SynchronizeEntityIndex();
            unitIndex.Refresh();
            RefreshEnvironmentIndex();
            var obstacles = World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            var navigation = navigationMaps.GetSingleton<C3NavigationMap>();
            var terrain = terrains.GetSingleton<C3CombatTerrain>();
            wallCells.Clear();
            foreach (int2 cell in unityCells) wallCells.Add(C3WallLayout.FromUnityCell(cell));
            for (int index = 1; index < wallCells.Count; index++)
                if (!C3WallLayout.AreAdjacent(wallCells[index - 1], wallCells[index]))
                    return C3ConstructionPlacementResult.Blocked;
            C3WallLayout.CreateSprites(wallCells, wallSprites);
            float2 minimum = float.MaxValue, maximum = float.MinValue;
            foreach (int2 cell in wallCells)
            {
                minimum = math.min(minimum, C3WallLayout.UnityCenter(cell));
                maximum = math.max(maximum, C3WallLayout.UnityCenter(cell));
            }
            GatherWallContext(minimum - 4f, maximum + 4f);
            GatherBlockers(minimum - 2f, maximum + 2f);
            C3ConstructionPlacement.ValidateWallLine(definition.Wall, wallCells, wallSprites, slot, wallContext,
                ref navigation.Blob.Value, obstacles.DynamicTags, ref terrain.Blob.Value, blockers, wallResults);
            LayWallPieces(definition, slot, playerEntity, economy, tick, ref terrain.Blob.Value, complete: true);
            if (wallSites.Count == 0) return C3ConstructionPlacementResult.Blocked;
            ids = wallSites.ConvertAll(site => site.Id).ToArray();
            return C3ConstructionPlacementResult.Valid;
        }

        // What a refusal may name: the sender sees the terrain, the map's
        // edge, its own sites and its own builders. Any other cause (a
        // building or wall in its fog, a unit, a resource) answers Blocked,
        // so probing places never reveals what the sender cannot see.
        private C3ConstructionPlacementResult Disclosed(C3ConstructionPlacementResult result,
            IReadOnlyList<int2> footprint, float2 position, uint playerSlot, ref C3NavigationMapBlob navigation)
        {
            switch (result)
            {
                case C3ConstructionPlacementResult.Valid:
                case C3ConstructionPlacementResult.OutsideMap:
                case C3ConstructionPlacementResult.UnevenTerrain:
                case C3ConstructionPlacementResult.Unreachable:
                // Water is static map data every client holds.
                case C3ConstructionPlacementResult.NoWater:
                // Only the sender's own walls and the static map decide a
                // gap: another player's wall within its reach answers
                // EnemyWall first.
                case C3ConstructionPlacementResult.WallGap:
                    return result;
                case C3ConstructionPlacementResult.BlockedTerrain:
                case C3ConstructionPlacementResult.BuildingNearby:
                    break;
                default:
                    return C3ConstructionPlacementResult.Blocked;
            }

            ownObstacleCells.Clear();
            using NativeArray<Entity> obstacles = ownObstacles.ToEntityArray(Allocator.Temp);
            foreach (Entity obstacle in obstacles)
            {
                if (EntityManager.GetComponentData<WorldEntityOwner>(obstacle).SlotId.Value != playerSlot) continue;
                float2 at = EntityManager.GetComponentData<LocalTransform>(obstacle).Position.xz;
                if (math.distancesq(at, position) > 32f * 32f) continue;
                int2 anchor = HalfCell(at);
                foreach (C3NavigationObstacleCell cell in EntityManager.GetBuffer<C3NavigationObstacleCell>(obstacle, true))
                    ownObstacleCells.Add(anchor + cell.Offset);
            }

            int2 site = HalfCell(position);
            if (result == C3ConstructionPlacementResult.BuildingNearby)
            {
                int clearance = C3WorldCatalogAccess.Get(EntityManager).Construction.Placement.BuildingClearanceCells;
                foreach (int2 offset in footprint)
                    for (int i = -clearance; i <= clearance; i++)
                        for (int j = -clearance; j <= clearance; j++)
                            if (ownObstacleCells.Contains(site + offset + new int2(i, j)))
                                return C3ConstructionPlacementResult.BuildingNearby;
                return C3ConstructionPlacementResult.Blocked;
            }

            foreach (int2 offset in footprint)
            {
                float2 cellPosition = position + new float2(offset.x * C3ConstructionPlacement.NavigationCellSize,
                    -offset.y * C3ConstructionPlacement.NavigationCellSize);
                if (ownObstacleCells.Contains(site + offset) ||
                    C3NavigationMapQueries.TryWorldToCell(ref navigation,
                        new float3(cellPosition.x, 0f, cellPosition.y), out C3NavigationCell cell) &&
                    C3NavigationMapQueries.IsBlocked(ref navigation, cell, C3NavigationTraversalProfiles.Land))
                {
                    return C3ConstructionPlacementResult.BlockedTerrain;
                }
            }

            return C3ConstructionPlacementResult.Blocked;
        }

        // Whether a kept builder has no way to any builder point over what the
        // sender knows: static terrain and its own obstacles. The builder
        // point search also routes around hidden walls and buildings, so its
        // failure alone would tell a prober where they stand. Refusals cost
        // the sender nothing, so the fill stays inside a fixed square around
        // the site; a builder outside it, or a flood that reaches its edge,
        // answers Blocked.
        private bool UnreachableOnKnownMap(IReadOnlyList<float2> points, float2 position, uint playerSlot,
            ref C3NavigationMapBlob navigation)
        {
            const int Own = 1, Visited = 2, Builder = 4;
            BlobAssetReference<C3NavigationMapBlob> map = navigationMaps.GetSingleton<C3NavigationMap>().Blob;
            if (!staticLandBlockedMap.Equals(map))
            {
                // Static tags never change for a map.
                staticLandBlocked = new bool[navigation.Tags.Length];
                for (int index = 0; index < staticLandBlocked.Length; index++)
                    staticLandBlocked[index] = !C3NavigationTraversalProfiles.Land.CanEnterTag(navigation.Tags[index]);
                staticLandBlockedMap = map;
            }

            if (!C3NavigationMapQueries.TryWorldToCell(ref navigation, new float3(position.x, 0f, position.y),
                    out C3NavigationCell siteCell))
            {
                return false;
            }

            if (++knownMapGeneration > int.MaxValue >> 3)
            {
                Array.Clear(knownMapMarks, 0, knownMapMarks.Length);
                knownMapGeneration = 1;
            }

            int stamp = knownMapGeneration << 3;
            int width = navigation.Width;
            int height = navigation.Height;
            int2 site = new(siteCell.Column, siteCell.Row);
            int2 origin = site - KnownMapRadius;

            using NativeArray<Entity> obstacles = ownObstacles.ToEntityArray(Allocator.Temp);
            foreach (Entity obstacle in obstacles)
            {
                if (EntityManager.GetComponentData<WorldEntityOwner>(obstacle).SlotId.Value != playerSlot ||
                    !C3NavigationMapQueries.TryWorldToCell(ref navigation,
                        EntityManager.GetComponentData<LocalTransform>(obstacle).Position, out C3NavigationCell anchor))
                {
                    continue;
                }

                int2 anchorCell = new(anchor.Column, anchor.Row);
                if (math.any(math.abs(anchorCell - site) > KnownMapRadius + KnownMapObstacleReach)) continue;
                foreach (C3NavigationObstacleCell cell in EntityManager.GetBuffer<C3NavigationObstacleCell>(obstacle, true))
                {
                    int local = Local(anchorCell + cell.Offset);
                    if (local >= 0) Mark(local, Own);
                }
            }

            int unreached = 0;
            foreach ((_, Entity builder) in builders)
            {
                if (!C3NavigationMapQueries.TryWorldToCell(ref navigation,
                        EntityManager.GetComponentData<LocalTransform>(builder).Position, out C3NavigationCell cell))
                {
                    return false;
                }

                int local = Local(new int2(cell.Column, cell.Row));
                if (local < 0) return false;
                if ((Flags(local) & Builder) == 0) unreached++;
                Mark(local, Builder);
            }

            int head = 0, tail = 0;
            foreach (float2 point in points)
            {
                float2 at = position + point;
                if (!C3NavigationMapQueries.TryWorldToCell(ref navigation, new float3(at.x, 0f, at.y),
                        out C3NavigationCell cell))
                {
                    continue;
                }

                int local = Local(new int2(cell.Column, cell.Row));
                if (local < 0 || Blocked(local) || (Flags(local) & Visited) != 0) continue;
                Mark(local, Visited);
                knownMapFrontier[tail++] = local;
            }

            // Flooding from the builder points, a builder counts as reached
            // when the flood touches its cell, whatever stands there.
            bool clipped = false;
            while (head < tail && unreached > 0)
            {
                int local = knownMapFrontier[head++];
                if ((Flags(local) & Builder) != 0) unreached--;
                int column = local % KnownMapSide;
                int row = local / KnownMapSide;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int x = column + dx;
                        int y = row + dy;
                        if ((uint)x >= KnownMapSide || (uint)y >= KnownMapSide)
                        {
                            clipped |= IsValidMapCell(origin + new int2(x, y));
                            continue;
                        }

                        int next = y * KnownMapSide + x;
                        if ((Flags(next) & Visited) != 0) continue;
                        if ((Flags(next) & Builder) != 0)
                        {
                            Mark(next, Visited);
                            unreached--;
                            continue;
                        }

                        // No corner cutting past a blocked cell.
                        if (Blocked(next) || Blocked(row * KnownMapSide + x) || Blocked(y * KnownMapSide + column))
                            continue;
                        Mark(next, Visited);
                        knownMapFrontier[tail++] = next;
                    }
                }
            }

            return unreached > 0 && !clipped;

            bool IsValidMapCell(int2 cell) => (uint)cell.x < (uint)width && (uint)cell.y < (uint)height;

            int Local(int2 cell)
            {
                int2 local = cell - origin;
                return (uint)local.x < KnownMapSide && (uint)local.y < KnownMapSide && IsValidMapCell(cell)
                    ? local.y * KnownMapSide + local.x
                    : -1;
            }

            int Flags(int local) => (knownMapMarks[local] & ~7) == stamp ? knownMapMarks[local] & 7 : 0;

            void Mark(int local, int flag) => knownMapMarks[local] = stamp | Flags(local) | flag;

            bool Blocked(int local)
            {
                if ((Flags(local) & Own) != 0) return true;
                int2 cell = origin + new int2(local % KnownMapSide, local / KnownMapSide);
                return !IsValidMapCell(cell) || staticLandBlocked[cell.y * width + cell.x];
            }
        }

        // The sender sees its own units, so one of them in the way may be
        // named, but only when its own units refuse the place and nothing
        // else that is not a unit would: then no hidden unit is revealed,
        // whatever order the blockers came in.
        private bool SplitOwnUnits(uint playerSlot)
        {
            ownBlockers.Clear();
            resourceBlockers.Clear();
            foreach (C3ConstructionPlacementBlocker blocker in blockers)
            {
                if (blocker.IsResource)
                {
                    resourceBlockers.Add(blocker);
                }
                else if (entitiesById.TryGetValue(blocker.EntityId, out Entity unit) &&
                         EntityManager.HasComponent<WorldEntityOwner>(unit) &&
                         EntityManager.GetComponentData<WorldEntityOwner>(unit).SlotId.Value == playerSlot)
                {
                    ownBlockers.Add(blocker);
                }
            }

            return ownBlockers.Count != 0;
        }

        // The original's half-cell an obstacle anchors at (C3WallPlacementContext.AddBuilding).
        private static int2 HalfCell(float2 position) => new(
            (int)math.floor(position.x / C3ConstructionPlacement.NavigationCellSize),
            (int)math.floor(-position.y / C3ConstructionPlacement.NavigationCellSize));

        private void GatherWallContext(float2 minimum, float2 maximum)
        {
            wallContext.Clear();
            using NativeArray<Entity> pieces = wallPieces.ToEntityArray(Allocator.Temp);
            foreach (Entity piece in pieces)
            {
                if (!EntityManager.GetComponentData<C3LifeState>(piece).IsAlive) continue;
                float2 position = EntityManager.GetComponentData<LocalTransform>(piece).Position.xz;
                if (math.any(position < minimum) || math.any(position > maximum)) continue;
                wallContext.Walls[C3WallLayout.WallCellAt(position)] = (
                    EntityManager.GetComponentData<WorldEntityOwner>(piece).SlotId.Value,
                    EntityManager.GetComponentData<C3WallPiece>(piece).Sprite,
                    EntityManager.HasComponent<C3Gate>(piece));
            }

            using NativeArray<Entity> buildings = obstacleBuildings.ToEntityArray(Allocator.Temp);
            foreach (Entity building in buildings)
            {
                float2 position = EntityManager.GetComponentData<LocalTransform>(building).Position.xz;
                if (math.distance(math.clamp(position, minimum, maximum), position) > 8f) continue;
                int2 anchor = new((int)math.floor(position.x / C3ConstructionPlacement.NavigationCellSize),
                    (int)math.floor(-position.y / C3ConstructionPlacement.NavigationCellSize));
                foreach (C3NavigationObstacleCell cell in
                         EntityManager.GetBuffer<C3NavigationObstacleCell>(building, true))
                    wallContext.BuildingCells.Add(anchor + cell.Offset);
            }
        }

        // The first builders sent to a building of a nation's kind without
        // authored builder points compute its points for the match: the
        // outline's points, each nudged a hair onto open ground at this
        // site, then shifted outward. Attackers walk to them as well.
        private void ComputeBuilderPoints(Entity site, C3ConstructionDefinition definition,
            ref C3NavigationMapBlob navigation, in C3NavigationDynamicTags dynamicTags)
        {
            C3CombatDecisionSystem? combat = World.GetExistingSystemManaged<C3CombatDecisionSystem>();
            C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(site);
            if (combat == null || definition.HasAuthoredBuilderPoints || EntityManager.HasComponent<C3WallPiece>(site) ||
                combat.HasComputedBuilderPoints(index))
                return;
            const float nudge = 0.001f;
            float2 position = EntityManager.GetComponentData<LocalTransform>(site).Position.xz;
            int quarters = C3BuildingTurn.Of(EntityManager, site);
            int2 mask = (quarters & 1) == 0 ? definition.CollisionMaskSize : definition.CollisionMaskSize.yx;
            float2 aligned = AlignedPosition(position, mask);
            IReadOnlyList<float2> contour = definition.ContourBuilderPoints;
            float2[] points = new float2[contour.Count];
            for (int point = 0; point < points.Length; point++)
            {
                float2 local = C3BuildingTurn.Turn(contour[point], quarters);
                float2 nudged = local;
                // The original tries its own axes' corners in this order; its
                // Z is Unity's reflected. A footprint without cells gets a
                // ring of points, which stay as they are.
                for (int corner = 0; corner < 4 && definition.Footprint.Count > 0; corner++)
                {
                    float2 candidate = local + nudge * new float2(2 * (corner >> 1) - 1, 1 - 2 * (corner & 1));
                    if (!OpenAround(aligned + candidate, position, definition, quarters, ref navigation, dynamicTags))
                        continue;
                    nudged = candidate;
                    break;
                }
                points[point] = C3BuildingTurn.Turn(C3ConstructionDefinition.ShiftBuilderPoint(nudged), 4 - quarters);
            }
            combat.SetComputedBuilderPoints(index, points);
        }

        // Where the original measures a building's mask from: its position
        // snapped to the half-cell grid, a cell's centre along an axis the
        // mask is odd along. Its Z is Unity's reflected.
        internal static float2 AlignedPosition(float2 position, int2 mask)
        {
            float x = math.floor(position.x * 2f) / 2f + (mask.x % 2 == 1 ? 0.25f : 0f);
            float z = math.floor(-position.y * 2f) / 2f + (mask.y % 2 == 1 ? 0.25f : 0f);
            return new float2(x, -z);
        }

        // Open ground the new site's own footprint does not cover either:
        // the site may not be on the navigation map yet.
        private static bool OpenAround(float2 point, float2 site, C3ConstructionDefinition definition, int quarters,
            ref C3NavigationMapBlob navigation, in C3NavigationDynamicTags dynamicTags)
        {
            if (!C3NavigationMapQueries.TryWorldToCell(ref navigation, new float3(point.x, 0f, point.y), out C3NavigationCell cell) ||
                C3NavigationMapQueries.IsBlocked(ref navigation, dynamicTags, cell, C3NavigationTraversalProfiles.Land))
                return false;
            foreach (int2 offset in definition.Footprint)
            {
                int2 turned = C3BuildingTurn.Turn(offset, quarters);
                float2 centre = site + new float2(turned.x, -turned.y) * C3ConstructionPlacement.NavigationCellSize;
                if (math.all(math.abs(point - centre) < C3ConstructionPlacement.NavigationCellSize * 0.5f)) return false;
            }
            return true;
        }

        private bool TryAssignExistingBuilding(
            in C3ScheduledConstructionCommand command,
            C3ConstructionDefinition definition,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            out C3ConstructionPlacementResult placement)
        {
            placement = C3ConstructionPlacementResult.Valid;
            if (!entitiesById.TryGetValue(command.TargetEntityId, out Entity site) ||
                !EntityManager.HasComponent<C3ConstructionSite>(site) ||
                !EntityManager.HasComponent<C3Health>(site) ||
                !EntityManager.HasComponent<C3LifeState>(site) ||
                !EntityManager.GetComponentData<C3LifeState>(site).IsAlive ||
                !EntityManager.HasComponent<WorldEntityOwner>(site) ||
                EntityManager.GetComponentData<WorldEntityOwner>(site)
                    .SlotId.Value != command.PlayerSlot ||
                !EntityManager.HasComponent<C3NationUnitIndex>(site) ||
                !C3WorldCatalogAccess.IdOf(EntityManager, site).Equals(definition.Id))
            {
                return false;
            }

            C3ConstructionSite construction = EntityManager.GetComponentData<
                C3ConstructionSite>(site);
            C3Health durability = EntityManager.GetComponentData<
                C3Health>(site);
            bool repair = construction.Status == C3ConstructionStatus.Complete;
            if (repair && durability.CurrentHitPoints >=
                durability.MaximumHitPoints)
            {
                return false;
            }

            float2 position = EntityManager.GetComponentData<LocalTransform>(site)
                .Position.xz;
            IReadOnlyList<float2> points = C3ConstructionSites.BuilderPoints(EntityManager, site, definition);
            ComputeBuilderPoints(site, definition, ref navigation, dynamicTags);
            assignedBuilderPoints.Clear();
            assignedBuilderIds.Clear();
            assignedBuilders.Clear();
            using NativeList<Entity> activeBuilders = C3UnitWorkQuery.Orders(
                EntityManager, builderOrders, C3UnitOrderKind.Build, command.TargetEntityId);
            foreach (Entity entity in activeBuilders)
            {
                ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
                C3UnitOrder order = EntityManager.GetBuffer<C3UnitOrder>(entity, true)[0];
                assignedBuilders.Add((id, order.BuilderPoint));
            }

            assignedBuilders.Sort((left, right) => left.Id.CompareTo(right.Id));
            foreach ((ulong id, float2 point) in assignedBuilders)
            {
                assignedBuilderIds.Add(id);
                int pointIndex = FindBuilderPoint(
                    points,
                    position,
                    point);
                if (pointIndex >= 0)
                {
                    assignedBuilderPoints.Add(pointIndex);
                }
            }

            for (int index = builders.Count - 1; index >= 0; index--)
            {
                if (assignedBuilderIds.Contains(builders[index].Id))
                {
                    builders.RemoveAt(index);
                }
            }

            int available = math.min(points.Count, C3ConstructionDefinition.BuilderCountLimit) -
                assignedBuilderIds.Count;
            CollectWallQueue(site, definition, repair);
            // An order that sends nobody new tells its sender there is no
            // room: every sent worker already builds here, or the places left
            // are taken or out of reach while others build. One that sends
            // somebody says nothing, and the workers left over keep what
            // they were doing, unless the site is a piece of an unfinished
            // wall: they go on along it.
            if (builders.Count == 0 || available <= 0)
            {
                placement = C3ConstructionPlacementResult.SiteFull;
                if (builders.Count > 0 && wallQueue.Count > 0)
                {
                    placement = C3ConstructionPlacementResult.Valid;
                    foreach ((_, Entity builder) in builders)
                        QueueAlongWall(builder, command.PlayerSlot, command.QueueMode);
                }
                return true;
            }

            SortBuildersForBuild(position);
            wallSurplus.Clear();
            if (builders.Count > available)
            {
                if (wallQueue.Count > 0)
                    wallSurplus.AddRange(builders.GetRange(available, builders.Count - available));
                builders.RemoveRange(available, builders.Count - available);
            }

            if (!TryAssignBuilderPoints(definition, position, ref navigation, dynamicTags, points))
            {
                if (assignedBuilderIds.Count > 0)
                {
                    placement = C3ConstructionPlacementResult.SiteFull;
                    return true;
                }
                placement = C3ConstructionPlacementResult.Unreachable;
                return false;
            }

            if (builderAssignments.Count == 0)
                placement = C3ConstructionPlacementResult.SiteFull;

            foreach ((Entity builder, float2 destination) in builderAssignments)
            {
                C3OrderCommands.Build(
                    EntityManager,
                    builder,
                    command.TargetEntityId,
                    destination,
                    command.PlayerSlot,
                    repair,
                    targetDirection: math.normalizesafe(
                        position - destination,
                        new float2(0f, 1f)), queueMode: command.QueueMode);
                QueueAlongWall(builder, command.PlayerSlot, C3OrderQueueMode.Append);
            }
            foreach ((_, Entity builder) in wallSurplus)
                QueueAlongWall(builder, command.PlayerSlot, command.QueueMode);

            return true;
        }

        // A piece of a wall being built: the original sends the builders a
        // piece has no room for to the next unfinished pieces of the same
        // wall, nearest along it first, and a builder done with a piece goes
        // on to the next one. Here they queue those pieces after this one,
        // as a laid wall's builders do; a queued piece with no free point
        // left is skipped when its turn comes.
        private void CollectWallQueue(Entity site, C3ConstructionDefinition definition, bool repair)
        {
            wallQueue.Clear();
            if (repair || !EntityManager.HasComponent<C3WallPiece>(site) || definition.Wall == null) return;
            uint owner = EntityManager.GetComponentData<WorldEntityOwner>(site).SlotId.Value;
            wallByCell.Clear();
            using (NativeArray<Entity> pieces = wallPieces.ToEntityArray(Allocator.Temp))
                foreach (Entity piece in pieces)
                    if (EntityManager.GetComponentData<C3LifeState>(piece).IsAlive &&
                        EntityManager.GetComponentData<WorldEntityOwner>(piece).SlotId.Value == owner)
                        wallByCell[C3WallLayout.WallCellAt(EntityManager.GetComponentData<LocalTransform>(piece).Position.xz)] = piece;
            int2 start = C3WallLayout.WallCellAt(EntityManager.GetComponentData<LocalTransform>(site).Position.xz);
            wallFrontier.Clear();
            wallFrontier.Enqueue(start);
            wallByCell.Remove(start);
            while (wallFrontier.Count > 0)
            {
                int2 cell = wallFrontier.Dequeue();
                for (int direction = 0; direction < 8; direction++)
                {
                    int2 next = cell + C3WallLayout.Delta(direction);
                    if (!wallByCell.Remove(next, out Entity piece)) continue;
                    wallFrontier.Enqueue(next);
                    if (!EntityManager.HasComponent<C3ConstructionSite>(piece) ||
                        EntityManager.GetComponentData<C3ConstructionSite>(piece).Status == C3ConstructionStatus.Complete ||
                        !C3WorldCatalogAccess.IdOf(EntityManager, piece).Equals(definition.Id))
                        continue;
                    wallQueue.Add((EntityManager.GetComponentData<WorldEntityIdentity>(piece).Id.Value,
                        EntityManager.GetComponentData<LocalTransform>(piece).Position.xz,
                        C3ConstructionSites.BuilderPoints(EntityManager, piece, definition)));
                }
            }
        }

        private void QueueAlongWall(Entity builder, uint slot, C3OrderQueueMode first)
        {
            float2 from = EntityManager.GetComponentData<LocalTransform>(builder).Position.xz;
            for (int index = 0; index < wallQueue.Count; index++)
            {
                (ulong id, float2 position, IReadOnlyList<float2> points) = wallQueue[index];
                float2 destination = position + points[0];
                foreach (float2 point in points)
                    if (math.distancesq(from, position + point) < math.distancesq(from, destination))
                        destination = position + point;
                C3OrderCommands.Build(EntityManager, builder, id, destination, slot,
                    targetDirection: math.normalizesafe(position - destination, new float2(0f, 1f)),
                    queueMode: index == 0 ? first : C3OrderQueueMode.Append);
            }
        }

        private void SortBuildersForBuild(float2 position)
        {
            using var profile = SortBuildersForBuildMarker.Auto();
            // Fewest orders, then nearest, then lowest id: each key read once.
            builderKeys.Clear();
            foreach ((ulong id, Entity entity) in builders)
                builderKeys.Add((QueuedOrders(entity),
                    math.distancesq(EntityManager.GetComponentData<LocalTransform>(entity).Position.xz, position),
                    id, entity));
            builderKeys.Sort(BuilderKeyOrder);
            for (int index = 0; index < builderKeys.Count; index++)
                builders[index] = (builderKeys[index].Id, builderKeys[index].Entity);
        }

        // Orders still waiting to apply count too, so commands in one tick
        // pick as they would a tick apart. A builder reserved to go inside
        // a container never runs a later order, so it comes last.
        private int QueuedOrders(Entity builder)
        {
            int orders = EntityManager.GetBuffer<C3UnitOrder>(builder).Length;
            foreach (C3OrderRequest request in EntityManager.GetBuffer<C3OrderRequest>(builder))
                if (request.Kind == C3OrderRequestKind.Apply) orders++;
            return C3InsideReservation.Count(EntityManager, entitiesById, builder) > 0 ? orders + (1 << 16) : orders;
        }

        private static readonly Comparison<(int Orders, float Distance, ulong Id, Entity Entity)> BuilderKeyOrder =
            (left, right) =>
            {
                int orders = left.Orders.CompareTo(right.Orders);
                if (orders != 0) return orders;
                int distance = left.Distance.CompareTo(right.Distance);
                return distance != 0 ? distance : left.Id.CompareTo(right.Id);
            };

        private bool TryAssignBuilderPoints(
            C3ConstructionDefinition definition,
            float2 position,
            ref C3NavigationMapBlob navigation,
            in C3NavigationDynamicTags dynamicTags,
            IReadOnlyList<float2>? points = null)
        {
            using var profile = TryAssignBuilderPointsMarker.Auto();
            builderAssignments.Clear();
            if (!TryGetTopology(out C3NavigationTopologySnapshot topology))
            {
                return false;
            }

            builderPositions.Clear();
            foreach ((_, Entity builder) in builders)
                builderPositions.Add(EntityManager.GetComponentData<LocalTransform>(builder).Position.xz);
            if (!builderPoints.TryAssign(points ?? definition.BuilderPoints(definition.MaximumBuilderCount), position,
                    builderPositions, assignedBuilderPoints, ref navigation, topology, dynamicTags))
            {
                return false;
            }

            foreach ((int builder, float2 point) in builderPoints.Assignments)
                builderAssignments.Add((builders[builder].Entity, point));
            return true;
        }

        private static int FindBuilderPoint(
            IReadOnlyList<float2> points,
            float2 buildingPosition,
            float2 assignedPosition)
        {
            for (int index = 0; index < points.Count; index++)
            {
                if (math.distancesq(
                        buildingPosition + points[index],
                        assignedPosition) < 0.000001f)
                {
                    return index;
                }
            }

            return -1;
        }

        private bool ValidateBuilders(
            in C3ScheduledConstructionCommand command,
            DynamicBuffer<C3ConstructionCommandBuilder> commandBuilders,
            C3ConstructionDefinition requested)
        {
            using var profile = ValidateBuildersMarker.Auto();
            if (commandBuilders.Length == 0 ||
                commandBuilders.Length > C3ConstructBuildingCommandCodec
                    .MaximumCommandBuilderCount)
            {
                return false;
            }

            builderIds.Clear();
            for (int index = 0; index < commandBuilders.Length; index++)
            {
                ulong id = commandBuilders[index].EntityId;
                if (!builderIds.Add(id) ||
                    !entitiesById.TryGetValue(id, out Entity entity) ||
                    !EntityManager.HasComponent<C3Unit>(entity) ||
                    !EntityManager.HasBuffer<C3UnitOrder>(entity) ||
                    !EntityManager.HasComponent<C3LifeState>(entity) ||
                    !EntityManager.GetComponentData<C3LifeState>(entity)
                        .IsAlive ||
                    !EntityManager.HasComponent<WorldEntityOwner>(entity) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(entity)
                        .SlotId.Value != command.PlayerSlot ||
                    !EntityManager.HasComponent<C3NationUnitIndex>(entity))
                {
                    return false;
                }

                // Any builder may continue or repair an existing site, like
                // the original's build order; only a new placement needs the
                // building in the builder's own menu.
                C3NationUnitId builderDefinition = C3WorldCatalogAccess.IdOf(EntityManager, entity);
                if (!ConstructionCatalog.TryGetMenu(
                        builderDefinition,
                        out var menu) ||
                    (command.TargetKind != C3ConstructionTargetKind.ExistingBuilding &&
                     !MenuContains(menu, requested.Id)))
                {
                    return false;
                }

                builders.Add((id, entity));
            }

            return true;
        }

        private static bool MenuContains(
            IReadOnlyList<C3ConstructionMenuSlot> menu,
            C3NationUnitId id)
        {
            for (int index = 0; index < menu.Count; index++)
            {
                if (menu[index].Definition.Id.Equals(id))
                {
                    return true;
                }
            }

            return false;
        }

        private Entity SpawnSite(WorldEntityId siteId,
            C3ConstructionDefinition definition,
            float2 position,
            ulong boundDeposit,
            uint playerSlot,
            float height,
            C3WallPieceDefinition? wallPiece = null)
        {
            using var profile = SpawnSiteMarker.Auto();
            return C3ConstructionSites.Spawn(EntityManager, siteId, definition.Id,
                wallPiece?.ContentKey ?? definition.ContentKey, definition.DurationSeconds,
                wallPiece?.Footprint ?? definition.Footprint, wallPiece?.Priority ?? 80,
                definition.Mine, wallPiece, position, height, boundDeposit, playerSlot);
        }

        // A building placed whole, without a site, clears its ground as a site does.
        internal void ClearGround(C3ConstructionDefinition definition, float2 position)
        {
            RefreshEnvironmentIndex();
            ClearEnvironmentInsideFootprint(definition.Footprint, position);
        }

        private void ClearEnvironmentInsideFootprint(
            IReadOnlyList<int2> footprint,
            float2 position)
        {
            using var profile = ClearEnvironmentInsideFootprintMarker.Auto();
            // The original's site and wall placement destroy decor and wood or
            // untyped resources within strict abs(dx), abs(dz) < 0.75 of
            // collision-mask cells. Of those, only gatherable wood is a
            // resource here (C3CanonicalWorldMaterializer); the rest is decor.
            float2 minimum = position;
            float2 maximum = position;
            foreach (int2 offset in footprint)
            {
                float2 cell = position + new float2(
                    offset.x * C3ConstructionPlacement.NavigationCellSize,
                    -offset.y * C3ConstructionPlacement.NavigationCellSize);
                minimum = math.min(minimum, cell);
                maximum = math.max(maximum, cell);
            }

            placementCandidates.Clear();
            environmentIndex.CollectRectangle(
                minimum - 0.75f,
                maximum + 0.75f,
                placementCandidates);
            bool removedWood = false;
            C3SurfaceResourceIndexSystem surfaceResources = World
                .GetExistingSystemManaged<C3SurfaceResourceIndexSystem>();
            foreach (Entity entity in placementCandidates)
            {
                if (!EntityManager.Exists(entity) ||
                    !EntityManager.HasComponent<C3SurfaceResource>(entity) ||
                    EntityManager.GetComponentData<C3SurfaceResource>(entity)
                        .Kind != C3ResourceKind.Wood)
                {
                    continue;
                }

                float2 resourcePosition = EntityManager.GetComponentData<
                    LocalTransform>(entity).Position.xz;
                foreach (int2 offset in footprint)
                {
                    float2 cell = position + new float2(
                        offset.x * C3ConstructionPlacement.NavigationCellSize,
                        -offset.y * C3ConstructionPlacement.NavigationCellSize);
                    if (math.all(math.abs(resourcePosition - cell) < 0.75f))
                    {
                        ulong resourceId = EntityManager.GetComponentData<
                            WorldEntityIdentity>(entity).Id.Value;
                        environmentIndex.Remove(
                            entity,
                            resourceId,
                            resourcePosition);
                        surfaceResources.Destroy(entity);
                        removedWood = true;
                        break;
                    }
                }
            }

            if (removedWood)
            {
                indexedEnvironmentResourceCount = environmentResources
                    .CalculateEntityCount();
                indexedEnvironmentResourceOrderVersion = EntityManager
                    .GetComponentOrderVersion<C3EnvironmentResource>();
            }

            RefreshDecorIndex();
            placementCandidates.Clear();
            decorIndex.CollectRectangle(minimum - 0.75f, maximum + 0.75f, placementCandidates);
            foreach (Entity entity in placementCandidates)
            {
                float2 decorPosition = EntityManager.GetComponentData<LocalTransform>(entity).Position.xz;
                foreach (int2 offset in footprint)
                {
                    float2 cell = position + new float2(
                        offset.x * C3ConstructionPlacement.NavigationCellSize,
                        -offset.y * C3ConstructionPlacement.NavigationCellSize);
                    if (!math.all(math.abs(decorPosition - cell) < 0.75f)) continue;
                    decorIndex.Remove(entity,
                        EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value, decorPosition);
                    EntityManager.DestroyEntity(entity);
                    indexedDecorCount--;
                    break;
                }
            }

            indexedDecorOrderVersion = EntityManager.GetComponentOrderVersion<C3Environment>();
        }

        private void RefreshDecorIndex()
        {
            int count = decor.CalculateEntityCount();
            int orderVersion = EntityManager.GetComponentOrderVersion<C3Environment>();
            if (count == indexedDecorCount && orderVersion == indexedDecorOrderVersion) return;
            decorIndex.Rebuild(EntityManager, decor);
            indexedDecorCount = count;
            indexedDecorOrderVersion = orderVersion;
        }

        private void SynchronizeEntityIndex()
        {
            entitiesById.Synchronize(EntityManager, identities);
        }

        private void GatherBlockers(float2 footprintMinimum,
            float2 footprintMaximum)
        {
            using var profile = GatherBlockersMarker.Auto();
            blockers.Clear();
            NamedIdCatalog namedIds = C3WorldCatalogAccess.NamedIds(EntityManager);
            C3PlacementRules placement = C3WorldCatalogAccess.Get(EntityManager).Construction.Placement;
            float unitSearchMargin =
                C3ConstructionPlacement.NavigationCellSize * 0.5f +
                placement.UnitClearance;
            float environmentSearchMargin =
                placement.DepositClearance +
                C3ConstructionPlacement.NavigationCellSize * 0.5f;
            placementCandidates.Clear();
            environmentIndex.CollectRectangle(
                footprintMinimum - environmentSearchMargin,
                footprintMaximum + environmentSearchMargin,
                placementCandidates);
            unitIndex.Index.CollectRectangle(
                footprintMinimum - unitSearchMargin,
                footprintMaximum + unitSearchMargin,
                placementCandidates);
            foreach (Entity entity in placementCandidates)
            {
                if (!EntityManager.Exists(entity))
                {
                    continue;
                }

                LocalTransform transform = EntityManager.GetComponentData<
                    LocalTransform>(entity);
                ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(
                    entity).Id.Value;
                if (EntityManager.HasComponent<C3UnitCollisionBody>(entity))
                {
                    // The original's builders have no collision radius while building.
                    if (EntityManager.GetComponentData<C3UnitActivity>(entity).Kind ==
                        C3UnitActivityKind.Building)
                    {
                        continue;
                    }

                    C3UnitCollisionBody collision = EntityManager.GetComponentData<
                        C3UnitCollisionBody>(entity);
                    blockers.Add(new C3ConstructionPlacementBlocker(
                        transform.Position.xz,
                        collision.Radius,
                        id,
                        null));
                }
                else if (EntityManager.HasComponent<C3EnvironmentResource>(
                             entity))
                {
                    C3ResourceKind? resourceKind = EntityManager.HasComponent<
                            C3SurfaceResource>(entity)
                        ? EntityManager.GetComponentData<C3SurfaceResource>(
                            entity).Kind
                        : EntityManager.HasComponent<WorldContentReference>(
                                entity) &&
                            C3ConstructionPlacement.TryEnvironmentResourceKind(
                                C3WorldCatalogAccess.Get(EntityManager).Construction.Scenery, namedIds.Content(EntityManager.GetComponentData<
                                    WorldContentReference>(entity).Id),
                                out C3ResourceKind placementResource)
                            ? placementResource
                            : null;
                    if (!resourceKind.HasValue)
                    {
                        continue;
                    }

                    blockers.Add(C3ConstructionPlacement.ResourceBlocker(transform.Position.xz, id, resourceKind.Value));
                }
            }
        }

        private bool TryGetTopology(
            out C3NavigationTopologySnapshot topology)
        {
            if (topologyMaps.CalculateEntityCount() != 1)
            {
                topology = default;
                return false;
            }

            C3NavigationTopologyRuntime runtime = EntityManager
                .GetComponentData<C3NavigationTopologyRuntime>(
                    topologyMaps.GetSingletonEntity());
            topology = runtime.Snapshot;
            return topology.IsCreated;
        }

        private void RefreshEnvironmentIndex()
        {
            int count = environmentResources.CalculateEntityCount();
            // Static resource membership is unaffected by new buildings that
            // also carry identities and transforms.
            int orderVersion = EntityManager
                .GetComponentOrderVersion<C3EnvironmentResource>();
            if (count == indexedEnvironmentResourceCount &&
                orderVersion == indexedEnvironmentResourceOrderVersion)
            {
                return;
            }

            environmentIndex.Rebuild(EntityManager, environmentResources);
            indexedEnvironmentResourceCount = count;
            indexedEnvironmentResourceOrderVersion = orderVersion;
        }

    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateAfter(typeof(C3UnitSystem))]
    public partial class C3ConstructionSystem : SystemBase
    {
        // The rules' progress per construct hit is seconds of a site's
        // authored duration; progress is not continuous per builder: a
        // builder adds it only on the tick its construct cycle completes.
        private C3RuleCatalog Rules => C3WorldCatalogAccess.Get(EntityManager).Rules;
        private readonly C3WorldEntityLookup sitesById = new();
        private readonly C3WorldEntityLookup depositsById = new();
        private readonly Dictionary<Entity, int> contributions = new();
        private readonly Dictionary<Entity, int> constructCallbacks = new();
        // Rebuilt from live order heads, so stopped, dead and captured builders
        // release their points without a separate persistent owner to restore.
        private readonly Dictionary<Entity, uint> reservedPoints = new();
        private readonly HashSet<Entity> reservedBuilders = new();
        private readonly C3ConstructionBuilderPoints builderPoints = new();
        private readonly List<float2> builderPosition = new(1);
        private readonly HashSet<int> takenPoints = new();
        // Indexed once an update, when a batch site is done.
        private bool batchesIndexed;
        private readonly Dictionary<ulong, List<Entity>> batchSitesById = new();
        private readonly Dictionary<ulong, List<float2>> siteBuilderPoints = new();
        private EntityQuery sites;
        private EntityQuery builders;
        private EntityQuery deposits;

        private C3NationUnitCatalog GameplayCatalog =>
            C3WorldCatalogAccess.Get(EntityManager).NationUnits;

        protected override void OnCreate()
        {
            sites = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3ConstructionSite,
                    C3Health, C3LifeState, LocalTransform>()
                .Build(this);
            builders = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3UnitOrder, C3UnitActivity,
                    C3UnitOrderRevision, LocalTransform, C3LifeState>()
                .Build(this);
            deposits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, C3ResourceDeposit>()
                .Build(this);
            RequireForUpdate<C3GameplayEventQueue>();
        }

        protected override void OnDestroy()
        {
            sitesById.Dispose();
            depositsById.Dispose();
            builderPoints.Dispose();
        }

        protected override void OnUpdate()
        {
            DynamicBuffer<C3GameplayEvent> gameplayEvents = EntityManager
                .GetBuffer<C3GameplayEvent>(SystemAPI.GetSingletonEntity<
                    C3GameplayEventQueue>());
            sitesById.Synchronize(EntityManager, sites);
            depositsById.Synchronize(EntityManager, deposits);
            batchesIndexed = false;
            using NativeArray<Entity> siteEntities = sites.ToEntityArray(
                Allocator.Temp);

            contributions.Clear();
            constructCallbacks.Clear();
            using NativeList<Entity> builderEntities = C3UnitWorkQuery.Orders(
                EntityManager, builders, C3UnitOrderKind.Build);
            ReserveBuilderPoints(builderEntities);
            foreach (Entity builder in builderEntities)
            {
                if (!C3UnitOrderAccess.IsActive(
                        EntityManager,
                        builder,
                        C3UnitOrderKind.Build,
                        out C3UnitOrder order))
                {
                    continue;
                }

                if (!EntityManager.GetComponentData<C3LifeState>(builder)
                        .IsAlive)
                {
                    continue;
                }

                // A captured site leaves its old owner's builders: orders
                // are only ever issued for the builder's own sites.
                if (!sitesById.TryGetValue(order.TargetEntityId, out Entity site) ||
                    !EntityManager.GetComponentData<C3LifeState>(site).IsAlive ||
                    EntityManager.GetComponentData<WorldEntityOwner>(site).SlotId.Value !=
                    EntityManager.GetComponentData<WorldEntityOwner>(builder).SlotId.Value)
                {
                    C3OrderCommands.RequestClear(EntityManager, builder);
                    continue;
                }

                C3ConstructionSite construction = EntityManager.GetComponentData<
                    C3ConstructionSite>(site);
                if (construction.Status == C3ConstructionStatus.Complete)
                {
                    if ((order.Flags & C3UnitOrderFlags.Repair) == 0)
                    {
                        if (!EntityManager.HasComponent<C3MineRuntime>(site) ||
                            !C3MineAuthority.TryQueueAdmission(
                                EntityManager,
                                site,
                                builder,
                                EntityManager.GetComponentData<WorldEntityOwner>(
                                    site).SlotId.Value,
                                GameplayCatalog))
                        {
                            C3OrderCommands.RequestCompleteHead(EntityManager, builder);
                            DropFinishedQueuedBuilds(builder);
                            MoveOnInBatch(builder, site, siteEntities, builderEntities);
                        }
                        continue;
                    }

                    C3Health durability = EntityManager
                        .GetComponentData<C3Health>(site);
                    if (durability.CurrentHitPoints >=
                        durability.MaximumHitPoints)
                    {
                        C3OrderCommands.RequestCompleteHead(EntityManager, builder);
                        continue;
                    }
                }

                if (!reservedBuilders.Contains(builder))
                {
                    ReassignBuilderPoint(builder, site, order);
                    continue;
                }

                C3NavigationGoal goal = EntityManager.GetComponentData<
                    C3NavigationGoal>(builder);
                C3NavigationCompletion completion = EntityManager.GetComponentData<
                    C3NavigationCompletion>(builder);
                bool arrived = goal.Kind == C3NavigationGoalKind.BuildApproach &&
                    completion.Revision == goal.Revision &&
                    completion.Outcome == C3NavigationOutcome.Reached;
                // The original starts work after movement reaches idle.
                // Navigation can repair a blocked slot; the original slot is
                // retained by the order, but is not an arrival-distance gate.
                if (arrived)
                {
                    LocalTransform builderTransform = EntityManager.GetComponentData<LocalTransform>(builder);
                    float2 facing = math.normalizesafe(
                        EntityManager.GetComponentData<LocalTransform>(site).Position.xz - builderTransform.Position.xz,
                        new float2(0f, 1f));
                    if (!C3PoseCommands.AlignFacing(EntityManager, builder, builderTransform.Rotation, facing, SystemAPI.Time.DeltaTime))
                    {
                        C3UnitActivityCommands.SetKind(EntityManager, builder, C3UnitActivityKind.Turning);
                        continue;
                    }
                    contributions.TryGetValue(site, out int count);
                    contributions[site] = count + 1;
                    C3PoseCommands.Face(EntityManager, builder, facing);
                    C3UnitActivityCommands.SetKind(
                        EntityManager,
                        builder,
                        C3UnitActivityKind.Building);
                    if (ConstructCallback(builder))
                    {
                        constructCallbacks.TryGetValue(
                            site,
                            out int callbackCount);
                        constructCallbacks[site] = callbackCount + 1;
                    }
                }
            }

            SystemAPI.TryGetSingleton(out C3ResearchStatsTable researchTable);
            NativeParallelHashMap<ulong, C3DefinitionResearch> researchStats = researchTable.Stats;
            foreach (Entity site in siteEntities)
            {
                C3ConstructionSite construction = EntityManager.GetComponentData<
                    C3ConstructionSite>(site);
                if (!EntityManager.GetComponentData<C3LifeState>(site).IsAlive)
                {
                    construction.ActiveBuilderCount = 0;
                    EntityManager.SetComponentData(site, construction);
                    if (construction.BoundDepositEntityId != 0 &&
                        depositsById.TryGetValue(
                            construction.BoundDepositEntityId,
                            out Entity deposit))
                    {
                        C3ResourceDeposit resource = EntityManager
                            .GetComponentData<C3ResourceDeposit>(deposit);
                        ulong siteId = EntityManager.GetComponentData<
                            WorldEntityIdentity>(site).Id.Value;
                        if (resource.ClaimedByEntityId == siteId)
                        {
                            resource.ClaimedByEntityId = 0;
                            EntityManager.SetComponentData(deposit, resource);
                        }
                    }
                    continue;
                }

                if (construction.Status == C3ConstructionStatus.Complete)
                {
                    contributions.TryGetValue(site, out int repairerCount);
                    // An idle completed building has no construction state to
                    // update or replicate. Mines also publish their occupancy here,
                    // including the transition when their last worker leaves.
                    if (repairerCount == 0 && construction.ActiveBuilderCount == 0 &&
                        !EntityManager.HasComponent<C3MineRuntime>(site))
                    {
                        continue;
                    }

                    construction.ActiveBuilderCount = checked((byte)repairerCount);
                    constructCallbacks.TryGetValue(
                        site,
                        out int repairCallbackCount);
                    C3Health repairDurability = EntityManager
                        .GetComponentData<
                        C3Health>(site);
                    if (repairerCount > 0 &&
                        repairDurability.CurrentHitPoints <
                        repairDurability.MaximumHitPoints)
                    {
                        construction.RepairProgress +=
                            repairCallbackCount *
                            Rules.RepairHitPoints;
                        int repairedHitPoints = (int)math.floor(
                            construction.RepairProgress);
                        int repairedCurrentHitPoints = math.min(
                            repairDurability.MaximumHitPoints,
                            repairDurability.CurrentHitPoints +
                            repairedHitPoints);
                        construction.RepairProgress -= repairedHitPoints;
                        if (repairedCurrentHitPoints ==
                            repairDurability.MaximumHitPoints)
                        {
                            construction.RepairProgress = 0f;
                        }
                        QueueHealth(site, repairedCurrentHitPoints);
                    }

                    EntityManager.SetComponentData(site, construction);
                    MarkReplication(site);
                    continue;
                }

                contributions.TryGetValue(site, out int builderCount);
                construction.ActiveBuilderCount = checked((byte)builderCount);
                constructCallbacks.TryGetValue(site, out int callbackCount);
                float progressSeconds =
                    Rules.ProgressPerConstructHit * callbackCount;
                // A site builds and repairs to its researched maximum.
                C3Health siteHealth = EntityManager.GetComponentData<C3Health>(site);
                int maximumHitPoints = siteHealth.MaximumHitPoints;
                int constructionHitPoints = siteHealth.CurrentHitPoints;
                if (progressSeconds > 0f)
                {
                    // Build time research applies to unfinished sites too: the
                    // original reads the player's buildtime on every construct hit.
                    float buildTimeFactor = EntityManager.HasComponent<WorldEntityOwner>(site)
                        ? C3ResearchStatsTable.Get(
                            researchStats,
                            EntityManager.GetComponentData<WorldEntityOwner>(site).SlotId.Value,
                            EntityManager.GetComponentData<C3NationUnitIndex>(site)).BuildTimeFactor
                        : 1f;
                    float progressDelta = progressSeconds / (construction.DurationSeconds * buildTimeFactor);
                    int addedHitPoints;
                    if (construction.Progress < 1f)
                    {
                        float previousProgress = construction.Progress;
                        construction.Progress = math.min(1f, previousProgress + progressDelta);
                        // Quantize cumulative work so sub-HP strikes are not lost.
                        addedHitPoints = C3ConstructionSites.HitPointsAt(maximumHitPoints, construction.Progress) -
                            C3ConstructionSites.HitPointsAt(maximumHitPoints, previousProgress);
                    }
                    else
                    {
                        // Work beyond full progress replaces damage, including fractional HP.
                        construction.RepairProgress += maximumHitPoints * progressDelta;
                        addedHitPoints = (int)math.floor(construction.RepairProgress);
                        construction.RepairProgress -= addedHitPoints;
                    }
                    constructionHitPoints = math.min(maximumHitPoints,
                        constructionHitPoints + addedHitPoints);
                    QueueHealth(site, constructionHitPoints);
                }
                construction.VisualStage = C3ConstructionSites.StageAt(construction.Progress);
                if (construction.Progress >= 1f && constructionHitPoints >= maximumHitPoints)
                {
                    ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
                    construction.Status = C3ConstructionStatus.Complete;
                    construction.Progress = 1f;
                    construction.RepairProgress = 0f;
                    C3MillSeedRequest.Enqueue(EntityManager, site);
                    construction.VisualStage = 3;
                    construction.ActiveBuilderCount = 0;
                    C3EconomyAuthority.CompletedBuilding(EntityManager, site,
                        tick);
                    gameplayEvents.Add(new C3GameplayEvent
                    {
                        Tick = tick,
                        Kind = C3GameplayEventKind.ConstructionCompleted,
                        EntityId = EntityManager.GetComponentData<
                            WorldEntityIdentity>(site).Id.Value,
                        Position = EntityManager.GetComponentData<
                            LocalTransform>(site).Position,
                        OwnerSlot = EntityManager.GetComponentData<
                            WorldEntityOwner>(site).SlotId.Value,
                        Subject = EntityManager.GetComponentData<C3NationUnitIndex>(site)
                    });
                }

                EntityManager.SetComponentData(site, construction);
                MarkReplication(site);
            }
        }

        private IReadOnlyList<float2> WorkPoints(Entity site)
        {
            C3ConstructionCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Construction;
            if (!catalog.TryGetDefinition(C3WorldCatalogAccess.IdOf(EntityManager, site), out var definition))
                throw new InvalidOperationException("A construction site has no construction definition.");
            return C3ConstructionSites.BuilderPoints(EntityManager, site, definition);
        }

        private void ReserveBuilderPoints(NativeList<Entity> builderEntities)
        {
            reservedPoints.Clear();
            reservedBuilders.Clear();
            // Preserve workers already building before assigning approaching
            // workers. Future queued orders do not occupy a site's points.
            for (int pass = 0; pass < 2; pass++)
                foreach (Entity builder in builderEntities)
                {
                    bool working = EntityManager.GetComponentData<C3UnitActivity>(builder).Kind == C3UnitActivityKind.Building;
                    if (working != (pass == 0) ||
                        !EntityManager.GetComponentData<C3LifeState>(builder).IsAlive ||
                        !C3UnitOrderAccess.IsActive(EntityManager, builder, C3UnitOrderKind.Build, out var order) ||
                        !sitesById.TryGetValue(order.TargetEntityId, out Entity site) ||
                        !EntityManager.GetComponentData<C3LifeState>(site).IsAlive ||
                        EntityManager.GetComponentData<WorldEntityOwner>(site).SlotId.Value !=
                        EntityManager.GetComponentData<WorldEntityOwner>(builder).SlotId.Value)
                        continue;
                    C3NavigationGoal goal = EntityManager.GetComponentData<C3NavigationGoal>(builder);
                    C3NavigationCompletion completion = EntityManager.GetComponentData<C3NavigationCompletion>(builder);
                    if (completion.Revision == goal.Revision && completion.Outcome == C3NavigationOutcome.Unreachable)
                        continue;
                    IReadOnlyList<float2> points = WorkPoints(site);
                    float2 position = EntityManager.GetComponentData<LocalTransform>(site).Position.xz;
                    reservedPoints.TryGetValue(site, out uint taken);
                    for (int index = 0; index < math.min(points.Count, C3ConstructionDefinition.BuilderCountLimit); index++)
                    {
                        if (math.distancesq(position + points[index], order.BuilderPoint) >= 0.000001f)
                            continue;
                        if ((taken & (1u << index)) != 0) break;
                        reservedPoints[site] = taken | (1u << index);
                        reservedBuilders.Add(builder);
                        break;
                    }
                }
        }

        private void ReassignBuilderPoint(Entity builder, Entity site, in C3UnitOrder order)
        {
            IReadOnlyList<float2> points = WorkPoints(site);
            int capacity = math.min(points.Count, C3ConstructionDefinition.BuilderCountLimit);
            reservedPoints.TryGetValue(site, out uint taken);
            C3NavigationGoal goal = EntityManager.GetComponentData<C3NavigationGoal>(builder);
            C3NavigationCompletion completion = EntityManager.GetComponentData<C3NavigationCompletion>(builder);
            bool unreachable = completion.Revision == goal.Revision && completion.Outcome == C3NavigationOutcome.Unreachable;
            float2 position = EntityManager.GetComponentData<LocalTransform>(site).Position.xz;
            takenPoints.Clear();
            for (int index = 0; index < points.Count; index++)
                if (index >= capacity || (taken & (1u << index)) != 0 ||
                    unreachable && math.distancesq(position + points[index], order.BuilderPoint) < 0.000001f)
                    takenPoints.Add(index);
            if (takenPoints.Count < points.Count)
            {
                if (!SystemAPI.TryGetSingleton(out C3NavigationMap map) ||
                    !SystemAPI.TryGetSingleton(out C3NavigationTopologyRuntime topology) || !topology.Snapshot.IsCreated)
                    return;
                builderPosition.Clear();
                builderPosition.Add(EntityManager.GetComponentData<LocalTransform>(builder).Position.xz);
                C3NavigationDynamicTags tags = World.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags;
                if (builderPoints.TryAssign(points, position, builderPosition, takenPoints,
                        ref map.Blob.Value, topology.Snapshot, tags))
                {
                    float2 point = builderPoints.Assignments[0].Point;
                    for (int index = 0; index < capacity; index++)
                        if (math.distancesq(position + points[index], point) < 0.000001f)
                            reservedPoints[site] = taken | (1u << index);
                    C3OrderCommands.RequestBuilderPoint(EntityManager, builder, order, point,
                        math.normalizesafe(position - point, new float2(0f, 1f)));
                    C3UnitActivityCommands.SetKind(EntityManager, builder, C3UnitActivityKind.Idle);
                    return;
                }
            }
            // The build step removes only this head when no free point can be
            // reached, allowing an excess wall worker to try the next piece.
            C3OrderCommands.RequestCompleteHead(EntityManager, builder);
            C3UnitActivityCommands.SetKind(EntityManager, builder, C3UnitActivityKind.Idle);
        }

        // A builder done with its piece of a wall holds a build order for
        // each piece after it, most of them finished by others by then. They
        // go with the head in the same tick: dropped one a tick, each would
        // set a goal for a tick, and the builder would stand walking on the
        // spot for as many ticks as the wall has finished pieces.
        private void DropFinishedQueuedBuilds(Entity builder)
        {
            DynamicBuffer<C3UnitOrder> orders = EntityManager.GetBuffer<C3UnitOrder>(builder);
            var slot = EntityManager.GetComponentData<WorldEntityOwner>(builder).SlotId.Value;
            for (int index = 1; index < orders.Length; index++)
            {
                C3UnitOrder order = orders[index];
                if (order.Kind != C3UnitOrderKind.Build || (order.Flags & C3UnitOrderFlags.Repair) != 0 ||
                    !sitesById.TryGetValue(order.TargetEntityId, out Entity site) ||
                    !EntityManager.GetComponentData<C3LifeState>(site).IsAlive ||
                    EntityManager.GetComponentData<WorldEntityOwner>(site).SlotId.Value != slot ||
                    EntityManager.GetComponentData<C3ConstructionSite>(site).Status != C3ConstructionStatus.Complete ||
                    EntityManager.HasComponent<C3MineRuntime>(site))
                    return;
                C3OrderCommands.RequestCompleteHead(EntityManager, builder);
            }
        }

        // A builder done with a batch site takes the batch's first unfinished
        // site in the order laid (ids rise with it) with a builder point
        // free, ahead of the orders queued after it, so the row is built site
        // by site before the work queued behind it. The
        // batch's sites were reachable for its builders when laid, so the
        // order skips the path search a command makes; navigation repairs a
        // blocked point as for any build order.
        private void MoveOnInBatch(Entity builder, Entity finished, NativeArray<Entity> siteEntities,
            NativeList<Entity> builderEntities)
        {
            if (!EntityManager.HasComponent<C3ConstructionBatch>(finished))
                return;
            if (!batchesIndexed)
            {
                // Once an update, and only when a batch site is done.
                batchesIndexed = true;
                batchSitesById.Clear();
                foreach (Entity site in siteEntities)
                {
                    if (!EntityManager.HasComponent<C3ConstructionBatch>(site)) continue;
                    ulong id = EntityManager.GetComponentData<C3ConstructionBatch>(site).Id;
                    if (!batchSitesById.TryGetValue(id, out List<Entity>? sites))
                        batchSitesById.Add(id, sites = new List<Entity>());
                    sites.Add(site);
                }

                siteBuilderPoints.Clear();
                foreach (Entity other in builderEntities)
                    foreach (C3UnitOrder order in EntityManager.GetBuffer<C3UnitOrder>(other))
                    {
                        if (order.Kind != C3UnitOrderKind.Build) continue;
                        if (!siteBuilderPoints.TryGetValue(order.TargetEntityId, out List<float2>? taken))
                            siteBuilderPoints.Add(order.TargetEntityId, taken = new List<float2>());
                        taken.Add(order.BuilderPoint);
                    }
            }

            if (!batchSitesById.TryGetValue(EntityManager.GetComponentData<C3ConstructionBatch>(finished).Id,
                    out List<Entity>? batch))
                return;
            C3ConstructionCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Construction;
            float2 from = EntityManager.GetComponentData<LocalTransform>(builder).Position.xz;
            Entity best = Entity.Null;
            ulong bestId = 0;
            C3ConstructionDefinition? bestDefinition = null;
            foreach (Entity site in batch)
            {
                if (!EntityManager.Exists(site) || !EntityManager.GetComponentData<C3LifeState>(site).IsAlive ||
                    EntityManager.GetComponentData<C3ConstructionSite>(site).Status == C3ConstructionStatus.Complete ||
                    !catalog.TryGetDefinition(C3WorldCatalogAccess.IdOf(EntityManager, site),
                        out C3ConstructionDefinition? definition))
                    continue;
                ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(site).Id.Value;
                int builders = siteBuilderPoints.TryGetValue(id, out List<float2>? taken) ? taken.Count : 0;
                if (builders >= definition!.MaximumBuilderCount || best != Entity.Null && id >= bestId) continue;
                best = site;
                bestId = id;
                bestDefinition = definition;
            }

            if (best == Entity.Null) return;
            float2 position = EntityManager.GetComponentData<LocalTransform>(best).Position.xz;
            siteBuilderPoints.TryGetValue(bestId, out List<float2>? used);
            float2 point = default;
            float pointDistance = float.MaxValue;
            foreach (float2 offset in bestDefinition!.BuilderPoints(bestDefinition.MaximumBuilderCount))
            {
                float2 candidate = position + offset;
                if (used != null && used.Exists(other => math.distancesq(other, candidate) < 0.000001f)) continue;
                float candidateDistance = math.distancesq(from, candidate);
                if (candidateDistance >= pointDistance) continue;
                point = candidate;
                pointDistance = candidateDistance;
            }

            if (pointDistance == float.MaxValue) return;
            C3OrderCommands.Build(EntityManager, builder, bestId, point,
                EntityManager.GetComponentData<WorldEntityOwner>(best).SlotId.Value,
                targetDirection: math.normalizesafe(position - point, new float2(0f, 1f)),
                queueMode: C3OrderQueueMode.Prepend);
            if (used == null) siteBuilderPoints.Add(bestId, used = new List<float2>());
            used.Add(point);
        }

        // The construct cycle's callback this tick (peasant.acl: construct
        // from construct plays construct, then OnAclAnimationReachedConstruct).
        private bool ConstructCallback(Entity builder)
        {
            if (!EntityManager.HasComponent<C3AnimationRuntime>(builder))
                throw new InvalidOperationException("A builder has no ACL runtime.");
            C3AnimationRuntime animationCycles = EntityManager.GetComponentData<C3AnimationRuntime>(builder);
            return animationCycles.Cursor.State == C3AnimationCycleState.Construct && (animationCycles.Events & C3AnimationEvents.Construct) != 0;
        }

        private void MarkReplication(Entity site)
        {
            if (!EntityManager.HasComponent<C3ConstructionReplication>(site))
            {
                return;
            }

            EntityManager.SetComponentEnabled<C3ConstructionReplication>(
                site,
                true);
        }

        private void QueueHealth(Entity site, int currentHitPoints)
        {
            if (!EntityManager.HasBuffer<C3HealthRequest>(site))
            {
                return;
            }

            EntityManager.GetBuffer<C3HealthRequest>(site).Add(
                new C3HealthRequest
                {
                    CurrentHitPoints = currentHitPoints,
                    IsAbsolute = 1
                });
        }
    }

}
