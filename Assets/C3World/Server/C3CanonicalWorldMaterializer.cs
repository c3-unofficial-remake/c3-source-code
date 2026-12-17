// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Objects;
using C3Navigation;
using C3Runtime;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    internal static class C3CanonicalWorldMaterializer
    {
        private const string GameplayDefinitionPrefix = "c3.country-unit:";
        public static async ValueTask<C3NavigationMapInstance>
            MaterializeServerAsync(
            World world,
            WorldBootstrap bootstrap,
            C3FrameBudget? budget,
            C3LoadProgress? progress,
            CancellationToken cancellationToken)
        {
            if (world == null || !world.IsCreated)
            {
                throw new ArgumentException(
                    "The server world is not created.",
                    nameof(world));
            }

            CanonicalWorldBlueprint blueprint = bootstrap.Blueprint;
            CanonicalWorldGenesis genesis = bootstrap.Baseline;

            C3NavigationMapInstance navigation;
            using (C3LoadProfiler.Measure(progress, "world/navigation materialization"))
            {
                C3NavigationGrid grid = NavigationGrid(blueprint.Terrain);
                grid.Bridge = bootstrap.Catalogs.Rules.BridgeWalkway;
                IReadOnlyList<C3NavigationObstacleBootstrapOwner>
                    initialObstacles = InitialNavigationObstacles(
                        grid,
                        genesis);
                navigation = budget == null
                    ? C3NavigationMapBuilder.Build(
                        world,
                        grid,
                        initialObstacles)
                    : await C3NavigationMapBuilder.BuildAsync(
                        world,
                        grid,
                        initialObstacles,
                        cancellationToken);
            }

            try
            {
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }

                using (C3LoadProfiler.Measure(progress, "world/entity materialization"))
                {
                    Entity authority = world.EntityManager.CreateEntity(
                        typeof(C3WorldEntityIdSequence));
                    world.EntityManager.SetComponentData(
                        authority,
                        new C3WorldEntityIdSequence
                        {
                            Next = genesis.NextEntityId.Value
                        });
                    C3WorldCatalogAccess.SetNamedIds(world, bootstrap.Catalog);
                    world.EntityManager.SetName(
                        authority,
                        "C3 Authoritative World State");
                    if (bootstrap.Territory != null)
                    {
                        world.EntityManager.AddComponentData(
                            authority,
                            new C3CombatTerritoryGrid { Blob = bootstrap.Territory.CreateBlob() });
                    }

                    world.EntityManager.AddComponentData(authority, C3MarketRates.Create(bootstrap.Catalogs.Market));
                    world.EntityManager.AddComponent<C3MarketReplication>(authority);
                    world.EntityManager.SetComponentEnabled<C3MarketReplication>(authority, false);
                    if (bootstrap.Elimination) world.EntityManager.AddComponent<C3EliminationRule>(authority);

                    MaterializeDiplomacy(
                        world.EntityManager,
                        authority,
                        blueprint.Participants);
                    MaterializeVisionTeams(
                        world.EntityManager,
                        authority,
                        blueprint.Participants);
                    MaterializePlayerResourceLedgers(
                        world.EntityManager,
                        blueprint.Participants, bootstrap.StartRules,
                        bootstrap.StartingGrants, bootstrap.StartingResources, bootstrap.StartingResearch, bootstrap.Catalogs);
                    C3RuleComponents.Write(world.EntityManager, authority, bootstrap.StartRules, bootstrap.Catalogs.Presets,
                        bootstrap.Catalogs.Rules, blueprint.Timing.SimulationTicksPerSecond);
                    C3Rules.SetObjectLimit(world.EntityManager, authority,
                        bootstrap.StartRules.WorldObjectLimit ?? C3MatchRules.MaximumWorldObjects);
                    MaterializeCombatTerrain(
                        world.EntityManager,
                        blueprint.Terrain);
                    await MaterializeEntitiesAsync(
                        world.EntityManager,
                        bootstrap.Catalog,
                        bootstrap.Catalogs.NationUnits,
                        bootstrap.Catalogs.Construction,
                        bootstrap.Catalogs.Production,
                        genesis,
                        blueprint.Terrain,
                        budget,
                        cancellationToken);
                    C3EconomyAuthority.InitializeCounts(world.EntityManager, bootstrap.Catalogs);
                }

                return navigation;
            }
            catch
            {
                navigation.Destroy();
                throw;
            }
        }

        internal static C3NavigationGrid NavigationGrid(
            WorldTerrainBlueprint terrain)
        {
            int[] tags = new int[checked(
                terrain.NavigationWidth * terrain.NavigationHeight)];
            for (int row = 0; row < terrain.NavigationHeight; row++)
            {
                int offset = row * terrain.NavigationWidth;
                for (int column = 0;
                     column < terrain.NavigationWidth;
                     column++)
                {
                    tags[offset + column] =
                        terrain.GetNavigationTag(column, row);
                }
            }

            C3NavigationGridRowDirection direction =
                terrain.NavigationRowDirection switch
                {
                    WorldNavigationRowDirection.NegativeZ =>
                        C3NavigationGridRowDirection.NegativeZ,
                    WorldNavigationRowDirection.PositiveZ =>
                        C3NavigationGridRowDirection.PositiveZ,
                    _ => throw new InvalidDataException(
                        "The canonical navigation row direction is unknown.")
                };
            return new C3NavigationGrid(
                terrain.NavigationWidth,
                terrain.NavigationHeight,
                terrain.NavigationCellSize,
                direction,
                tags);
        }

        private static void MaterializeCombatTerrain(
            EntityManager entityManager,
            WorldTerrainBlueprint terrain)
        {
            using BlobBuilder builder = new(Allocator.Temp);
            ref C3CombatTerrainBlob root = ref builder.ConstructRoot<
                C3CombatTerrainBlob>();
            root.Width = terrain.Width;
            root.Height = terrain.Height;
            BlobBuilderArray<float> heights = builder.Allocate(
                ref root.Heights,
                checked((terrain.Width + 1) * (terrain.Height + 1)));
            for (int x = 0; x <= terrain.Width; x++)
            {
                int offset = x * (terrain.Height + 1);
                for (int z = 0; z <= terrain.Height; z++)
                {
                    heights[offset + z] = terrain.GetHeight(x, z);
                }
            }

            root.WaterSurfaceOffset = terrain.WaterSurfaceOffset;
            C3CombatTerrainWaterBuilder.Write(builder, ref root, terrain.WaterFields);

            Entity entity = entityManager.CreateEntity(typeof(C3CombatTerrain));
            entityManager.SetComponentData(entity, new C3CombatTerrain
            {
                Blob = builder.CreateBlobAssetReference<C3CombatTerrainBlob>(
                    Allocator.Persistent)
            });
            entityManager.SetName(entity, "C3 Combat Terrain");
        }

        internal static IReadOnlyList<C3NavigationObstacleBootstrapOwner>
            InitialNavigationObstacles(
            C3NavigationGrid grid,
            CanonicalWorldGenesis genesis)
        {
            List<C3NavigationObstacleBootstrapOwner> owners = new();
            foreach (GenesisEntityDeclaration declaration in genesis.Entities)
            {
                if (declaration is not BuildingGenesisEntity building ||
                    building.NavigationObstacle == null)
                {
                    continue;
                }

                WorldNavigationObstacle obstacle =
                    building.NavigationObstacle;
                ValidateNavigationObstacleCellSize(
                    obstacle,
                    grid.CellSize);
                owners.Add(new C3NavigationObstacleBootstrapOwner(
                    declaration.EntityId.Value,
                    declaration.Pose.Position,
                    obstacle.Priority,
                    obstacle.CellOffsets));
            }

            return owners;
        }

        private static readonly Unity.Profiling.ProfilerMarker MaterializeMarker = new("C3.World.MaterializeEntity");
        private static async ValueTask MaterializeEntitiesAsync(
            EntityManager entityManager,
            NamedIdCatalog namedIds,
            C3NationUnitCatalog gameplayDefinitions,
            C3ConstructionCatalog constructionCatalog,
            C3ProductionCatalog productionCatalog,
            CanonicalWorldGenesis genesis,
            WorldTerrainBlueprint terrain,
            C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            C3ServerReplicaStateEncoder replicaEncoder = new(entityManager);
            using EntityQuery terrainQuery = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            BlobAssetReference<C3CombatTerrainBlob> ground = terrainQuery.GetSingleton<C3CombatTerrain>().Blob;

            // A unit inside a ferry or mine is made after every host.
            Dictionary<WorldEntityId, Entity> hosts = new();
            List<UnitGenesisEntity> inside = new();
            foreach (GenesisEntityDeclaration declaration in genesis.Entities)
            {
                if (declaration is UnitGenesisEntity { Host: { IsValid: true } } passenger)
                {
                    inside.Add(passenger);
                    continue;
                }
                using (MaterializeMarker.Auto())
                {
                    float? shipHeight = declaration is UnitGenesisEntity { Traversal: WorldUnitTraversal.Water }
                        ? ground.Value.ShipHeight(declaration.Pose.Position.xz) : null;
                    hosts.Add(declaration.EntityId, MaterializeEntity(entityManager, namedIds, gameplayDefinitions,
                        constructionCatalog, productionCatalog, declaration, terrain, replicaEncoder,
                        shipHeight: shipHeight));
                }
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            foreach (UnitGenesisEntity passenger in inside)
            {
                if (!hosts.TryGetValue(passenger.Host, out Entity host))
                    throw new InvalidDataException(
                        $"Unit {passenger.EntityId.Value} starts inside {passenger.Host.Value}, which the world lacks.");
                using (MaterializeMarker.Auto())
                {
                    MaterializeEntity(entityManager, namedIds, gameplayDefinitions, constructionCatalog,
                        productionCatalog, passenger, terrain, replicaEncoder, host: host);
                }
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            BindExistingMineDeposits(entityManager, constructionCatalog.Placement.DepositClearance);
        }

        internal static Entity MaterializeEntity(EntityManager entityManager, NamedIdCatalog namedIds,
            C3NationUnitCatalog gameplayDefinitions, C3ConstructionCatalog constructionCatalog,
            C3ProductionCatalog productionCatalog, GenesisEntityDeclaration declaration,
            WorldTerrainBlueprint terrain, C3ServerReplicaStateEncoder replicaEncoder, ulong tick = 0, float? shipHeight = null,
            Entity host = default)
        {
            float3 position = declaration.Pose.Position;
            if (shipHeight.HasValue) position.y = shipHeight.Value;
            using NativeList<ComponentType> types = C3ObjectSpawner.Types(Allocator.Temp);
            C3NationUnit? gameplayDefinition = null;
            C3NationUnitIndex gameplayIndex = default;
            if (declaration is OwnedGenesisEntityDeclaration owned)
            {
                gameplayDefinition = OwnedDefinition(namedIds, gameplayDefinitions, owned, out gameplayIndex);
                C3ObjectSpawner.OwnTypes(types, owned.Selectable);
            }
            if (Mobile(declaration) is { } mobile)
                C3ObjectSpawner.UnitTypes(types, gameplayDefinition, RuntimeCollision(mobile.Collision!), Water(mobile));
            Entity entity = C3ObjectSpawner.Create(entityManager, types, declaration.EntityId, declaration.ContentId,
                declaration.Kind, LocalTransform.FromPositionRotation(position, declaration.Pose.Rotation));
            if (declaration is OwnedGenesisEntityDeclaration ownedDeclaration)
                C3ObjectSpawner.Own(entityManager, entity, ownedDeclaration.Owner, gameplayIndex, gameplayDefinition!);

            AddObjectKind(
                entityManager,
                entity,
                namedIds,
                declaration,
                gameplayDefinition,
                constructionCatalog,
                productionCatalog,
                terrain);
            if (declaration is OwnedGenesisEntityDeclaration saved)
                StartAsSaved(entityManager, entity, saved);
            if (host != Entity.Null && Shelter(entityManager, entity, host))
            {
                entityManager.AddComponentData(entity,
                    replicaEncoder.CreateActivityState(entity, new C3TrackRevision(1), tick));
            }
            else if (entityManager.HasComponent<C3UnitActivity>(entity))
            {
                C3UnitActivity activity = entityManager.GetComponentData<
                    C3UnitActivity>(entity);
                entityManager.AddComponentData(
                    entity,
                    new C3ReplicatedUnitActivityStep
                    {
                        Revision = new C3TrackRevision(1),
                        EffectiveTick = tick,
                        Kind = activity.Kind,
                        OrderRevision = entityManager.HasComponent<
                            C3UnitOrderRevision>(entity)
                            ? entityManager.GetComponentData<
                                C3UnitOrderRevision>(entity).Value
                            : 0
                    });
            }

            C3ServerReplicaTrackInstaller.Install(
                entityManager,
                entity,
                replicaEncoder,
                tick: tick);

            // A mod may give an object a name longer than an entity's name holds.
            FixedString64Bytes name = default;
            name.CopyFromTruncated("C3 World Entity: " + namedIds.Content(declaration.ContentId).Value);
            entityManager.SetName(entity, name);
            return entity;
        }

        // A map's half-built building starts as its site that far along, a
        // unit standing its ground holds its position, any object starts with
        // the hit points it saved, and a host with its own upgrades.
        private static void StartAsSaved(EntityManager entityManager, Entity entity,
            OwnedGenesisEntityDeclaration declaration)
        {
            // Only a building with a construction definition is a site
            // builders can finish; anything else starts built.
            if (declaration is BuildingGenesisEntity { BuildProgress: < 1f } building &&
                entityManager.HasComponent<C3ConstructionSite>(entity))
            {
                C3ConstructionSites.Unfinish(entityManager, entity, building.BuildProgress);
                if (!entityManager.HasComponent<C3ConstructionReplication>(entity))
                {
                    entityManager.AddComponent<C3ConstructionReplication>(entity);
                    entityManager.SetComponentEnabled<C3ConstructionReplication>(entity, false);
                }
            }

            // A unit saved standing its ground fights only what comes to it,
            // never leaving its place to chase.
            if (declaration is UnitGenesisEntity { HoldGround: true } &&
                entityManager.HasBuffer<C3CombatStateRequest>(entity))
                entityManager.GetBuffer<C3CombatStateRequest>(entity).Add(new C3CombatStateRequest
                {
                    Kind = C3CombatStateRequestKind.HoldPosition
                });

            if (declaration.HitPoints > 0 && entityManager.HasComponent<C3Health>(entity))
            {
                C3Health health = entityManager.GetComponentData<C3Health>(entity);
                health.CurrentHitPoints = math.min(declaration.HitPoints, health.MaximumHitPoints);
                entityManager.SetComponentData(entity, health);
            }

            // Clients get the level with their side's first economy state.
            if (declaration.HostLevel > 0)
                C3ResearchHosts.SetLevel(entityManager, entity, C3WorldCatalogAccess.Get(entityManager).Research,
                    declaration.HostLevel);
        }

        // A unit the map saved inside a ferry or mine starts there, as one
        // that boarded or went in would be.
        private static bool Shelter(EntityManager entityManager, Entity unit, Entity host)
        {
            if (!entityManager.HasComponent<C3UnitActivity>(unit)) return false;
            ulong unitId = entityManager.GetComponentData<WorldEntityIdentity>(unit).Id.Value;
            if (entityManager.HasComponent<C3Transport>(host))
            {
                float3 hull = entityManager.GetComponentData<LocalTransform>(host).Position;
                LocalTransform pose = entityManager.GetComponentData<LocalTransform>(unit);
                pose.Position = hull;
                entityManager.SetComponentData(unit, pose);
                entityManager.GetBuffer<C3TransportPassenger>(host).Add(new C3TransportPassenger { UnitEntityId = unitId });
                C3Transport transport = entityManager.GetComponentData<C3Transport>(host);
                transport.PassengerAnchor = hull.xz;
                entityManager.SetComponentData(host, transport);
            }
            else if (entityManager.HasBuffer<C3MineOccupant>(host))
            {
                entityManager.GetBuffer<C3MineOccupant>(host).Add(new C3MineOccupant
                {
                    WorkerEntityId = unitId,
                    Definition = entityManager.GetComponentData<C3NationUnitIndex>(unit)
                });
            }
            else
            {
                UnityEngine.Debug.LogWarning(
                    $"Unit {unitId} starts inside {entityManager.GetName(host)}, which holds no units; it stands outside.");
                return false;
            }

            entityManager.AddComponentData(unit, new C3Interior
            {
                HostEntityId = entityManager.GetComponentData<WorldEntityIdentity>(host).Id.Value
            });
            entityManager.SetComponentData(unit, new C3UnitActivity { Kind = C3UnitActivityKind.Interior });
            return true;
        }

        private static C3NationUnit OwnedDefinition(
            NamedIdCatalog namedIds,
            C3NationUnitCatalog gameplayDefinitions,
            OwnedGenesisEntityDeclaration declaration,
            out C3NationUnitIndex gameplayIndex)
        {
            DefinitionKey definitionKey =
                namedIds.Definition(declaration.DefinitionId);
            C3NationUnitId gameplayId = GameplayDefinitionId(
                definitionKey);
            if (!gameplayDefinitions.TryResolve(
                    gameplayId,
                    out gameplayIndex,
                    out C3NationUnit? gameplayDefinition))
            {
                throw new InvalidDataException(
                    $"Gameplay definition '{definitionKey}' is unavailable.");
            }

            return gameplayDefinition;
        }

        // A unit the map gives motion; one it gives none never moves.
        private static UnitGenesisEntity? Mobile(GenesisEntityDeclaration declaration) =>
            declaration.Kind == WorldObjectKind.Unit &&
            declaration is UnitGenesisEntity { Locomotion: not null, Collision: not null } unit
                ? unit
                : null;

        private static bool Water(UnitGenesisEntity unit) => unit.Traversal switch
        {
            WorldUnitTraversal.Land => false,
            WorldUnitTraversal.Water => true,
            _ => throw new ArgumentOutOfRangeException()
        };

        private static C3NationUnitId GameplayDefinitionId(
            DefinitionKey key)
        {
            if (!key.Value.StartsWith(
                    GameplayDefinitionPrefix,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Definition key '{key}' is not a gameplay definition.");
            }

            ReadOnlySpan<char> value =
                key.Value.AsSpan(GameplayDefinitionPrefix.Length);
            int separator = value.IndexOf('/');
            if (separator <= 0 || separator == value.Length - 1 ||
                value[(separator + 1)..].IndexOf('/') >= 0)
            {
                throw new InvalidDataException(
                    $"Gameplay definition key '{key}' is malformed.");
            }

            return new C3NationUnitId(
                value[..separator].ToString(),
                value[(separator + 1)..].ToString());
        }

        private static void AddObjectKind(
            EntityManager entityManager,
            Entity entity,
            NamedIdCatalog namedIds,
            GenesisEntityDeclaration declaration,
            C3NationUnit? gameplayDefinition,
            C3ConstructionCatalog constructionCatalog,
            C3ProductionCatalog productionCatalog,
            WorldTerrainBlueprint terrain)
        {
            switch (declaration.Kind)
            {
                case WorldObjectKind.Unit:
                    if (Mobile(declaration) is { } unit)
                    {
                        C3ObjectSpawner.InitUnit(entityManager, entity, gameplayDefinition,
                            Motion(unit.Locomotion!), RuntimeCollision(unit.Collision!), Water(unit), tick: 0);
                        if (unit.Squad.SquadId != 0)
                        {
                            entityManager.GetBuffer<C3CombatStateRequest>(entity).Add(new C3CombatStateRequest
                            {
                                Kind = unit.Squad.SearchVictim ? C3CombatStateRequestKind.EnableAttack : C3CombatStateRequestKind.DisableAttack
                            });
                            entityManager.GetBuffer<C3SquadRequest>(entity).Add(new C3SquadRequest
                            {
                                Restore = 1,
                                Bonuses = unit.Squad.Bonuses,
                                RosterIndex = unit.Squad.RosterIndex,
                                GridWidth = unit.Squad.Width,
                                GridHeight = unit.Squad.Height,
                                Order = new C3UnitOrder
                                {
                                    FormationId = unit.Squad.SquadId,
                                    FormationDefinitionId = unit.Squad.FormationId,
                                    FormationSlotIndex = unit.Squad.SlotIndex,
                                    Destination = unit.Pose.Position.xz,
                                    TargetDirection = unit.Squad.Facing
                                }
                            });
                        }
                    }
                    else
                    {
                        // A unit a map gives no motion never moves.
                        entityManager.AddComponent<C3Unit>(entity);
                    }

                    break;
                case WorldObjectKind.Building:
                    entityManager.AddComponent<C3Building>(entity);
                    if (gameplayDefinition != null &&
                        productionCatalog.TryGetMenu(
                            gameplayDefinition.Id,
                            out _))
                    {
                        entityManager.AddBuffer<C3ProductionOrder>(entity);
                        entityManager.AddComponent<C3ProductionReplication>(entity);
                        entityManager.SetComponentEnabled<
                            C3ProductionReplication>(entity, false);
                    }
                    if (gameplayDefinition?.Definition.Combat.HasRuntimeCombat == true)
                    {
                        C3UnitEntityComponents.AddStaticCombat(
                            entityManager,
                            entity);
                    }
                    if (gameplayDefinition != null &&
                        constructionCatalog.TryGetDefinition(
                            gameplayDefinition.Id,
                            out C3ConstructionDefinition? construction))
                    {
                        entityManager.AddComponentData(entity, new C3ConstructionSite
                        {
                            Progress = 1f,
                            DurationSeconds = construction.DurationSeconds,
                            VisualStage = 3,
                            Status = C3ConstructionStatus.Complete
                        });
                        if (construction.Mine != null)
                        {
                            C3MineAuthority.AddMineComponents(
                                entityManager,
                                entity,
                                construction.Mine);
                        }
                        if (gameplayDefinition.Definition.Usage == C3ObjectUsage.Mill)
                        {
                            entityManager.AddComponent<C3MillState>(entity);
                            entityManager.AddBuffer<C3MillSeedRequest>(entity).Add(default);
                        }
                    }
                    string contentKey = namedIds.Content(declaration.ContentId).Value;
                    if (constructionCatalog.TryGetWallPiece(
                            contentKey[(contentKey.LastIndexOf('/') + 1)..],
                            out C3WallPieceDefinition? wallPiece))
                    {
                        entityManager.AddComponentData(entity, new C3WallPiece
                        {
                            Sprite = (byte)wallPiece.Sprite
                        });
                        // A gate is in no build menu but is a completed
                        // building its owner opens and closes.
                        if (wallPiece.IsGate)
                        {
                            entityManager.AddComponentData(entity, new C3Gate
                            {
                                Open = declaration is BuildingGenesisEntity { GateOpen: true }
                            });
                            if (gameplayDefinition != null &&
                                !entityManager.HasComponent<C3ConstructionSite>(entity))
                            {
                                entityManager.AddComponentData(entity, new C3ConstructionSite
                                {
                                    Progress = 1f,
                                    DurationSeconds = gameplayDefinition.Definition.BuildTimeSeconds,
                                    VisualStage = 3,
                                    Status = C3ConstructionStatus.Complete
                                });
                            }
                        }
                    }
                    if (declaration is BuildingGenesisEntity building &&
                        building.NavigationObstacle != null)
                    {
                        AddNavigationObstacle(
                            entityManager,
                            entity,
                            building.NavigationObstacle,
                            terrain.NavigationCellSize,
                            declaration.EntityId.Value);
                    }

                    break;
                case WorldObjectKind.Environment:
                    entityManager.AddComponent<C3Environment>(entity);
                    ContentKey content = namedIds.Content(
                        declaration.ContentId);
                    if (declaration is SceneryGenesisEntity scenery &&
                        scenery.IsResource)
                    {
                        bool gatherable = Gatherable(terrain, scenery.IsResource,
                            scenery.SurfaceResourceKind, declaration.Pose.Position);
                        // Construction clears wood and untyped resources
                        // like decor: only gatherable wood, stone and the
                        // deposits stay resources.
                        if (gatherable ||
                            scenery.SurfaceResourceKind == C3ResourceKind.Stone ||
                            C3ConstructionPlacement.TryEnvironmentResourceKind(
                                constructionCatalog.Scenery, content, out _))
                        {
                            entityManager.AddComponent<C3EnvironmentResource>(entity);
                        }

                        if (gatherable)
                        {
                            C3ResourceKind kind = scenery.SurfaceResourceKind.Value;
                            entityManager.AddComponentData(
                                entity,
                                new C3SurfaceResource
                                {
                                    Kind = kind,
                                    HitPoints = SurfaceHitPoints(entityManager, kind, scenery),
                                     Available = 1,
                                     StumpVariant = scenery.StumpVariant
                                 });
                            if (!entityManager.HasComponent<
                                    C3SurfaceResourceReplication>(entity))
                            {
                                entityManager.AddComponent<
                                    C3SurfaceResourceReplication>(entity);
                            }
                            entityManager.SetComponentEnabled<
                                C3SurfaceResourceReplication>(entity, false);
                        }
                    }

                    if (content.Value.Equals(
                            constructionCatalog.Scenery.FieldContent.Value,
                            StringComparison.Ordinal))
                    {
                        entityManager.AddComponentData(
                            entity,
                            new C3SurfaceResource
                            {
                                Kind = C3ResourceKind.Food,
                                HitPoints = 0,
                                Available = 0
                            });
                        entityManager.AddComponentData(
                         entity,
                         new C3FieldGrowth
                            {
                             VisualStage = C3FieldVisualStage.Sprouting
                         });
                        if (!entityManager.HasComponent<
                                C3SurfaceResourceReplication>(entity))
                        {
                            entityManager.AddComponent<
                                C3SurfaceResourceReplication>(entity);
                        }
                        entityManager.SetComponentEnabled<
                            C3SurfaceResourceReplication>(entity, false);
                    }
                    if (constructionCatalog.Scenery.TryDepositKind(
                            content,
                            out C3ResourceDepositKind depositKind))
                    {
                        entityManager.AddComponentData(
                            entity,
                            new C3ResourceDeposit { Kind = depositKind });
                    }
                    break;
                case WorldObjectKind.Miscellaneous:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(declaration));
            }
        }

        // A tree saved felled is spent and stays gatherable.
        private static int SurfaceHitPoints(EntityManager entityManager, C3ResourceKind kind, SceneryGenesisEntity scenery) =>
            kind == C3ResourceKind.Wood && scenery.StumpVariant != 0 ? 0
            : C3SurfaceGathering.InitialHitPoints(C3WorldCatalogAccess.Get(entityManager).Rules.InitialAmount(kind),
                scenery.EntityId.Value);

        // Scenery that is a resource gathered where it stands, on an open cell.
        internal static bool Gatherable(WorldTerrainBlueprint terrain, bool resource, C3ResourceKind? surface,
            float3 position) => resource && surface.HasValue && HasOpenResourceOrigin(terrain, position);

        // Each declaration as MaterializeEntity makes it, copied in one go
        // from prototype, an entity it made of the same kind: one content,
        // owner, footprint and gatherability, and no squad. Only what a
        // declaration's id and pose decide is set again; the copies are
        // left in copies.
        internal static void MaterializeCopies(EntityManager entityManager, Entity prototype,
            IReadOnlyList<GenesisEntityDeclaration> declarations, NativeArray<Entity> copies)
        {
            if (copies.Length == 0) return;
            entityManager.Instantiate(prototype, copies);
            // Instantiate leaves cleanup components out.
            C3UnitEntityComponents.CopyIdleCell(entityManager, prototype, copies);
            using (NativeArray<ComponentType> types = entityManager.GetComponentTypes(prototype, Allocator.Temp))
                foreach (ComponentType type in types)
                    if (type.IsCleanupComponent && !entityManager.HasComponent(copies[0], type))
                        throw new InvalidOperationException($"A copy would lack the cleanup component {type}.");
            var name = new FixedString64Bytes();
            name.CopyFromTruncated(entityManager.GetName(prototype));
            // Every copy has the prototype's components. Set chunk by chunk:
            // an entity's lookup searches its archetype's hundred-odd types.
            bool avoids = entityManager.HasComponent<C3UnitAvoidanceState>(prototype);
            bool fights = entityManager.HasComponent<C3CombatRandom>(prototype);
            bool gathers = entityManager.HasComponent<C3SurfaceGatherRuntime>(prototype);
            bool obstructs = entityManager.HasComponent<C3NavigationObstacle>(prototype);
            bool surface = entityManager.HasComponent<C3SurfaceResource>(prototype);
            EntityTypeHandle entityHandle = entityManager.GetEntityTypeHandle();
            var identityHandle = entityManager.GetComponentTypeHandle<WorldEntityIdentity>(false);
            var obstacleOwnerHandle = entityManager.GetComponentTypeHandle<C3NavigationObstacleOwnerIdentity>(false);
            var transformHandle = entityManager.GetComponentTypeHandle<LocalTransform>(false);
            var avoidanceHandle = entityManager.GetComponentTypeHandle<C3UnitAvoidanceState>(false);
            var randomHandle = entityManager.GetComponentTypeHandle<C3CombatRandom>(false);
            var gathererHandle = entityManager.GetComponentTypeHandle<C3SurfaceGatherRuntime>(false);
            var obstacleHandle = entityManager.GetComponentTypeHandle<C3NavigationObstacle>(false);
            var resourceHandle = entityManager.GetComponentTypeHandle<C3SurfaceResource>(false);
            var declared = new Dictionary<Entity, GenesisEntityDeclaration>(copies.Length);
            var chunks = new HashSet<ArchetypeChunk>();
            for (int index = 0; index < copies.Length; index++)
            {
                if (declarations[index] is UnitGenesisEntity { Squad: { SquadId: not 0 } })
                    throw new ArgumentException("A copy takes no squad.", nameof(declarations));
                declared.Add(copies[index], declarations[index]);
                chunks.Add(entityManager.GetChunk(copies[index]));
            }
            foreach (ArchetypeChunk chunk in chunks)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                Span<WorldEntityIdentity> identities = chunk.GetNativeArray(ref identityHandle).AsSpan();
                Span<C3NavigationObstacleOwnerIdentity> obstacleOwners = chunk.GetNativeArray(ref obstacleOwnerHandle).AsSpan();
                Span<LocalTransform> transforms = chunk.GetNativeArray(ref transformHandle).AsSpan();
                Span<C3UnitAvoidanceState> avoidance = avoids ? chunk.GetNativeArray(ref avoidanceHandle).AsSpan() : default;
                Span<C3CombatRandom> randoms = fights ? chunk.GetNativeArray(ref randomHandle).AsSpan() : default;
                Span<C3SurfaceGatherRuntime> gatherers = gathers ? chunk.GetNativeArray(ref gathererHandle).AsSpan() : default;
                Span<C3NavigationObstacle> obstacles = obstructs ? chunk.GetNativeArray(ref obstacleHandle).AsSpan() : default;
                Span<C3SurfaceResource> resources = surface ? chunk.GetNativeArray(ref resourceHandle).AsSpan() : default;
                for (int slot = 0; slot < chunk.Count; slot++)
                {
                    if (!declared.TryGetValue(entities[slot], out GenesisEntityDeclaration declaration)) continue;
                    ulong id = declaration.EntityId.Value;
                    uint seed = C3CombatMath.Seed(id);
                    identities[slot].Id = declaration.EntityId;
                    obstacleOwners[slot].StableId = id;
                    transforms[slot] = LocalTransform.FromPositionRotation(declaration.Pose.Position, declaration.Pose.Rotation);
                    if (avoids) avoidance[slot] = C3UnitEntityComponents.Avoidance(transforms[slot]);
                    if (fights) randoms[slot].Seed = seed;
                    if (gathers) gatherers[slot].RandomState = seed == 0 ? 1u : seed;
                    if (obstructs) obstacles[slot].StableOrder = id;
                    if (surface && declaration is SceneryGenesisEntity { IsResource: true, SurfaceResourceKind: { } kind } scenery)
                        resources[slot].HitPoints = SurfaceHitPoints(entityManager, kind, scenery);
                }
            }
            foreach (Entity entity in copies) entityManager.SetName(entity, name);
        }

        private static void AddNavigationObstacle(
            EntityManager entityManager,
            Entity entity,
            WorldNavigationObstacle obstacle,
            float navigationCellSize,
            ulong stableEntityId)
        {
            ValidateNavigationObstacleCellSize(
                obstacle,
                navigationCellSize);

            C3NavigationObstacleCommandResult result =
                C3NavigationObstacleCommands.Stamp(
                    entityManager,
                    entity,
                    obstacle.Priority,
                    obstacle.CellOffsets,
                    stableEntityId);
            if (result != C3NavigationObstacleCommandResult.Queued)
            {
                throw new InvalidDataException(
                    $"Could not stamp building navigation obstacle: {result}.");
            }
        }

        private static bool HasOpenResourceOrigin(
            WorldTerrainBlueprint terrain,
            float3 position)
        {
            float halfWidth = terrain.NavigationWidth *
                terrain.NavigationCellSize * 0.5f;
            float halfHeight = terrain.NavigationHeight *
                terrain.NavigationCellSize * 0.5f;
            int column = (int)math.floor(
                (position.x + halfWidth) / terrain.NavigationCellSize);
            int row = terrain.NavigationRowDirection ==
                    WorldNavigationRowDirection.NegativeZ
                ? (int)math.floor(
                    (halfHeight - position.z) / terrain.NavigationCellSize)
                : (int)math.floor(
                    (position.z + halfHeight) / terrain.NavigationCellSize);
            return (uint)column < (uint)terrain.NavigationWidth &&
                (uint)row < (uint)terrain.NavigationHeight &&
                terrain.GetNavigationTag(column, row) == 0;
        }

        private static void ValidateNavigationObstacleCellSize(
            WorldNavigationObstacle obstacle,
            float navigationCellSize)
        {
            if (MathF.Abs(obstacle.CellSize - navigationCellSize) > 0.000001f)
            {
                throw new InvalidDataException(
                    $"Building obstacle cell size {obstacle.CellSize} does not " +
                    $"match navigation cell size {navigationCellSize}.");
            }
        }

        private static C3UnitMotionDefinition Motion(WorldUnitLocomotion source) => new(
            source.MoveDistancePerStep, source.MoveStepIntervalMilliseconds, source.TurnRadiansPerStep,
            source.TurnStepIntervalMilliseconds, source.ArrivalDistance, source.DirectionSnapCosineThreshold);

        private static C3UnitCollisionBody RuntimeCollision(
            WorldUnitCollision source)
        {
            return new C3UnitCollisionBody
            {
                BroadphaseRadius = source.BroadphaseRadius,
                Radius = source.Radius,
                Mass = source.Mass,
                MaximumSeparationStep = source.MaximumSeparationStep,
                SeparationEpsilon = source.SeparationEpsilon,
                MaximumAvoidDistanceFactor = source.MaximumAvoidDistanceFactor,
                AvoidRotationStepRadians = source.AvoidRotationStepRadians,
                StuckDirectionCosineThreshold =
                    source.StuckDirectionCosineThreshold,
                RetryDirectionCosineThreshold =
                    source.RetryDirectionCosineThreshold,
                StuckMovementEpsilon = source.StuckMovementEpsilon,
                ExternalPointDistanceEpsilon =
                    source.ExternalPointDistanceEpsilon,
                AvoidPointCosineThreshold = source.AvoidPointCosineThreshold,
                MaximumCollideCounter = source.MaximumCollideCounter,
                Movable = source.Movable ? (byte)1 : (byte)0,
                FastAvoidMovableObjects = 1
            };
        }

        // depositClearance: the placement rules' (C3PlacementRules).
        internal static void BindExistingMineDeposits(EntityManager entityManager, float depositClearance,
            Entity onlyMine = default)
        {
            using EntityQuery mineQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3MineRuntime,
                    C3ConstructionSite>()
                .Build(entityManager);
            using EntityQuery depositQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3ResourceDeposit>()
                .Build(entityManager);
            using NativeArray<Entity> mines = onlyMine == Entity.Null
                ? mineQuery.ToEntityArray(Allocator.Temp)
                : new NativeArray<Entity>(new[] { onlyMine }, Allocator.Temp);
            using NativeArray<Entity> deposits = depositQuery.ToEntityArray(
                Allocator.Temp);
            float maximumDistanceSquared = depositClearance * depositClearance;
            foreach (Entity mine in mines)
            {
                C3ConstructionSite site = entityManager.GetComponentData<
                    C3ConstructionSite>(mine);
                if (site.BoundDepositEntityId != 0)
                {
                    continue;
                }

                C3MineRuntime runtime = entityManager.GetComponentData<
                    C3MineRuntime>(mine);
                float2 minePosition = entityManager.GetComponentData<
                    LocalTransform>(mine).Position.xz;
                Entity best = Entity.Null;
                float bestDistanceSquared = maximumDistanceSquared;
                ulong bestId = ulong.MaxValue;
                foreach (Entity deposit in deposits)
                {
                    C3ResourceDeposit resource = entityManager.GetComponentData<
                        C3ResourceDeposit>(deposit);
                    if (resource.Kind != runtime.ResourceKind ||
                        resource.ClaimedByEntityId != 0)
                    {
                        continue;
                    }

                    float distanceSquared = math.distancesq(
                        minePosition,
                        entityManager.GetComponentData<LocalTransform>(deposit)
                            .Position.xz);
                    ulong depositId = entityManager.GetComponentData<
                        WorldEntityIdentity>(deposit).Id.Value;
                    if (distanceSquared > bestDistanceSquared ||
                        distanceSquared == bestDistanceSquared &&
                        depositId >= bestId)
                    {
                        continue;
                    }

                    best = deposit;
                    bestDistanceSquared = distanceSquared;
                    bestId = depositId;
                }

                if (best == Entity.Null)
                {
                    continue;
                }

                ulong mineId = entityManager.GetComponentData<WorldEntityIdentity>(
                    mine).Id.Value;
                site.BoundDepositEntityId = bestId;
                entityManager.SetComponentData(mine, site);
                C3ResourceDeposit claimed = entityManager.GetComponentData<
                    C3ResourceDeposit>(best);
                claimed.ClaimedByEntityId = mineId;
                entityManager.SetComponentData(best, claimed);
            }
        }

        // One row per player: every other participant outside its team and
        // its friends is an enemy.
        private static void MaterializeDiplomacy(
            EntityManager entityManager,
            Entity authority,
            IReadOnlyList<WorldParticipant> participants)
        {
            entityManager.AddComponent<C3DiplomacyReplication>(authority);
            entityManager.SetComponentEnabled<C3DiplomacyReplication>(authority, false);
            DynamicBuffer<C3DiplomacyMask> masks =
                entityManager.AddBuffer<C3DiplomacyMask>(authority);
            foreach (WorldParticipant participant in participants)
            {
                if (participant.SlotId.Value > 64) continue;
                ulong enemies = 0;
                foreach (WorldParticipant other in participants)
                {
                    if (other.SlotId.Value > 64 || participant.IsAlly(other)) continue;
                    ulong bit = 1UL << (int)(other.SlotId.Value - 1);
                    if ((participant.Friends & bit) == 0) enemies |= bit;
                }

                masks.Add(new C3DiplomacyMask
                {
                    PlayerSlot = participant.SlotId.Value,
                    EnemyMask = enemies
                });
            }
        }

        // The balloon "With" rule gives every player a balloon, which lifts
        // the fog for all.
        private static void MaterializeVisionTeams(
            EntityManager entityManager,
            Entity authority,
            IReadOnlyList<WorldParticipant> participants)
        {
            DynamicBuffer<C3VisionTeam> teams =
                entityManager.AddBuffer<C3VisionTeam>(authority);
            foreach (C3VisionTeam team in C3VisionTeam.Assign(participants)) teams.Add(team);
        }

        private static void MaterializePlayerResourceLedgers(
            EntityManager entityManager,
            IReadOnlyList<WorldParticipant> participants, C3MatchRules rules,
            IReadOnlyList<C3StartingGrant> grants, IReadOnlyList<C3StartingLedger> startingResources,
            IReadOnlyList<C3StartingResearch> research, C3WorldCatalogs catalogs)
        {
            int presetAmount = catalogs.Presets.ResourceAmount(rules);
            foreach (WorldParticipant participant in participants)
            {
                if (participant.DisplayName.Equals(
                        "neutral",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Entity entity = entityManager.CreateEntity(
                    typeof(C3PlayerResourceLedger),
                    typeof(C3MineIncomeAccumulator));
                var economy = new C3PlayerEconomyState { PlayerSlot = participant.SlotId.Value };
                C3EconomyRules.ApplyRules(economy, catalogs, rules);
                C3PlayerEconomies.Of(entityManager).Add(economy);
                entityManager.AddComponent<C3EconomyReplication>(entity);
                entityManager.SetComponentEnabled<C3EconomyReplication>(entity, false);
                entityManager.AddBuffer<C3ResourceDeliveryRequest>(entity);
                entityManager.AddBuffer<C3KillAwardRequest>(entity);
                entityManager.AddBuffer<C3LossRequest>(entity);
                entityManager.AddBuffer<C3WeaponDebitRequest>(entity);
                entityManager.AddComponentData(entity, new C3ResourceTransferTeam { Team = participant.Team });
                var ledger = new C3PlayerResourceLedger
                {
                    PlayerSlot = participant.SlotId.Value,
                    Food = presetAmount,
                    Wood = presetAmount,
                    Stone = presetAmount,
                    Gold = presetAmount,
                    Iron = presetAmount,
                    Coal = presetAmount
                };
                foreach (C3StartingLedger resources in startingResources)
                {
                    if (resources.Player != participant.SlotId) continue;
                    ledger.Food = resources.Food;
                    ledger.Wood = resources.Wood;
                    ledger.Stone = resources.Stone;
                    ledger.Gold = resources.Gold;
                    ledger.Iron = resources.Iron;
                    ledger.Coal = resources.Coal;
                }
                foreach (C3StartingGrant grant in grants)
                    if (grant.Player == participant.SlotId) ledger.Credit(grant.Kind, grant.Amount);
                entityManager.SetComponentData(entity, ledger);
                // The research system grants it once the world's objects stand.
                foreach (C3StartingResearch granted in research)
                    if (granted.Player == participant.SlotId)
                    {
                        DynamicBuffer<C3StartingResearchRequest> requests = entityManager.HasBuffer<C3StartingResearchRequest>(entity)
                            ? entityManager.GetBuffer<C3StartingResearchRequest>(entity)
                            : entityManager.AddBuffer<C3StartingResearchRequest>(entity);
                        requests.Add(new C3StartingResearchRequest { Research = catalogs.Match.ResearchIndexOrNone(granted.Research) });
                    }
                entityManager.AddComponent<C3ResourceReplication>(entity);
                entityManager.SetComponentEnabled<C3ResourceReplication>(
                    entity,
                    false);
                if (!C3MercenaryPlayer.Is(participant))
                {
                    entityManager.AddComponentData(entity, new C3PlayerMatchState());
                    entityManager.AddComponent<C3SurrenderRequest>(entity);
                    entityManager.SetComponentEnabled<C3SurrenderRequest>(entity, false);
                }

                entityManager.SetName(
                    entity,
                    $"C3 Player {participant.SlotId.Value} Resources");
            }
        }
    }
}
