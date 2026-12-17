// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3World;
using C3Presentation;
using C3Runtime;
using C3Terrain;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using C3Replication;

namespace C3Objects
{
    internal sealed class C3SelectionHighlightRenderer : IDisposable
    {
        private const float TextureSize = 64f;
        private const float UnitSize = 0.7f;

        // The side of the ring drawn under a unit; clicks take its disc too
        // (C3SelectionPicker).
        internal float UnitRingSide { get; private set; } = UnitSize;

        // The world's, from its selection's highlights once they load.
        internal static float UnitRingSideOf(World world) =>
            world.GetExistingSystemManaged<C3SelectionSystem>()?.highlights?.UnitRingSide ?? UnitSize;
        private const float BuildingSize = 0.7f;
        private const float TerrainSurfaceOffset = 0.005f;
        // Markers belong to the opaque ground pass. Rendering them after all
        // world geometry made the footprint leak onto building walls and unit
        // legs. Depth testing now lets terrain show the marker while objects
        // naturally occlude it.
        private const int BuildingRenderQueue = (int)RenderQueue.Geometry;
        private const int UnitRenderQueue = (int)RenderQueue.Transparent - 9;
        // A ship's marker drapes on the water's surface, so it draws after the water (C3WaterBuilder).
        private const int ShipRenderQueue = (int)RenderQueue.Transparent + 1;
        private readonly Dictionary<MarkerStyle, Material> shipMaterials = new();
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        // The original draws a relation marker under every living unit,
        // selected or not (friend, ally or enemy; walls and the mission
        // country excepted), so every unit keeps one. Unit markers are
        // instanced quads kept per style in native lists and maintained in
        // Burst; building selections share subdivided geometry and batch
        // instance transforms per style.
        internal NativeList<float4x4> selectionFriendShipMatrices = new(Allocator.Persistent);
        private NativeList<Entity> selectionFriendShipEntities = new(Allocator.Persistent);
        internal NativeList<float4x4> selectionFriendMatrices = new(Allocator.Persistent);
        private NativeList<float4x4> relationFriendShipMatrices = new(Allocator.Persistent);
        private NativeList<Entity> relationFriendShipEntities = new(Allocator.Persistent);
        private NativeList<float4x4> relationFriendMatrices = new(Allocator.Persistent);
        private NativeList<float4x4> relationAllyShipMatrices = new(Allocator.Persistent);
        private NativeList<Entity> relationAllyShipEntities = new(Allocator.Persistent);
        private NativeList<float4x4> relationAllyMatrices = new(Allocator.Persistent);
        private NativeList<float4x4> relationEnemyShipMatrices = new(Allocator.Persistent);
        private NativeList<Entity> relationEnemyShipEntities = new(Allocator.Persistent);
        private NativeList<float4x4> relationEnemyMatrices = new(Allocator.Persistent);
        private NativeList<Entity> selectionFriendEntities = new(Allocator.Persistent);
        private NativeList<Entity> relationFriendEntities = new(Allocator.Persistent);
        private NativeList<Entity> relationAllyEntities = new(Allocator.Persistent);
        private NativeList<Entity> relationEnemyEntities = new(Allocator.Persistent);
        private NativeParallelHashMap<Entity, int> instanceLocations = new(1024, Allocator.Persistent);
        private NativeParallelHashMap<Entity, float3> terrainPositions = new(1024, Allocator.Persistent);
        private NativeParallelHashSet<Entity> terrainEntities = new(16, Allocator.Persistent);
        private NativeList<Entity> managedWork = new(Allocator.Persistent);
        private readonly List<TerrainMarker> terrainMarkers = new();
        private readonly List<Matrix4x4>[] buildingInstances = { new(), new(), new(), new() };
        private readonly Dictionary<Entity, int> terrainLocations = new();
        private FixedList32Bytes<float> instanceSides;
        private readonly C3Runtime.C3Process? process;
        private readonly string? configuredGameRoot;
        private readonly C3Heightmap? configuredHeightmap;
        private NativeReference<float> maximumShipSide = new(Allocator.Persistent);
        private Mesh? shipQuad;
        private float shipQuadScale;
        private Mesh? quad;
        private Mesh? buildingQuad;
        private Texture2D? selectionFriendTexture;
        private Texture2D? relationFriendTexture;
        private Texture2D? relationAllyTexture;
        private Texture2D? relationEnemyTexture;
        private Texture2D? smallBuildingTexture;
        private Texture2D? largeBuildingTexture;
        private Material? selectionFriendMaterial;
        private Material? editorSelectionMaterial;
        private Material? relationFriendMaterial;
        private Material? relationAllyMaterial;
        private Material? relationEnemyMaterial;
        private Material? smallSoftMaterial;
        private Material? smallStrongMaterial;
        private Material? largeSoftMaterial;
        private Material? largeStrongMaterial;
        private bool initializationFailed;
        private C3SelectionHighlightCatalog? assetCatalog;

        // Unconfigured: draws nothing until a configured one replaces it.
        public C3SelectionHighlightRenderer()
        {
        }

        public C3SelectionHighlightRenderer(
            C3Runtime.C3Process process,
            string gameRoot,
            C3Heightmap heightmap)
        {
            this.process = process;
            configuredGameRoot = gameRoot;
            configuredHeightmap = heightmap;
            process.Install.Overrides.Changed += ApplyAssetOverrides;
        }

        private C3Runtime.C3Process Process => process ?? throw new InvalidOperationException(
            "The selection highlights are not configured");

        public void Synchronize(
            SystemBase system,
            NativeArray<Entity> entities,
            int interfacePlayerIndex)
        {
            ClearMarkers();

            if (entities.Length == 0 || !EnsureResources())
            {
                return;
            }

            Refresh(system, entities, interfacePlayerIndex);
        }

        // Re-evaluates each entity's marker: selection, owner, health and pose.
        public void Refresh(
            SystemBase system,
            NativeArray<Entity> entities,
            int interfacePlayerIndex)
        {
            if (entities.Length == 0 || !EnsureResources())
            {
                return;
            }

            managedWork.Clear();
            EntityManager entityManager = system.EntityManager;
            bool hasMissingTransform = false;
            for (int index = 0; index < entities.Length; index++)
            {
                Entity entity = entities[index];
                if (entityManager.Exists(entity) && !entityManager.HasComponent<LocalTransform>(entity))
                {
                    hasMissingTransform = true;
                    break;
                }
            }

            if (hasMissingTransform)
            {
                new RefreshWithWorldTransformsJob
                {
                    Markers = Markers(),
                    Entities = entities,
                    InterfacePlayerIndex = interfacePlayerIndex,
                    Storage = system.GetEntityStorageInfoLookup(),
                    Selectables = system.GetComponentLookup<C3Selectable>(true),
                    Selected = system.GetComponentLookup<C3Selected>(true),
                    Health = system.GetComponentLookup<C3Health>(true),
                    Activities = system.GetComponentLookup<C3UnitActivity>(true),
                    Owners = system.GetComponentLookup<C3Owner>(true),
                    Slots = system.GetComponentLookup<WorldEntityOwner>(true),
                    HostileSlots = HostileSlots,
                    Transforms = system.GetComponentLookup<LocalTransform>(true),
                    Bindings = system.GetComponentLookup<C3EntitiesGraphicsBinding>(true),
                    WorldTransforms = system.GetComponentLookup<LocalToWorld>(true)
                }.Run();
            }
            else
            {
                new RefreshJob
                {
                    Markers = Markers(),
                    Entities = entities,
                    InterfacePlayerIndex = interfacePlayerIndex,
                    Storage = system.GetEntityStorageInfoLookup(),
                    Selectables = system.GetComponentLookup<C3Selectable>(true),
                    Selected = system.GetComponentLookup<C3Selected>(true),
                    Health = system.GetComponentLookup<C3Health>(true),
                    Activities = system.GetComponentLookup<C3UnitActivity>(true),
                    Owners = system.GetComponentLookup<C3Owner>(true),
                    Slots = system.GetComponentLookup<WorldEntityOwner>(true),
                    HostileSlots = HostileSlots,
                    Transforms = system.GetComponentLookup<LocalTransform>(true),
                    Bindings = system.GetComponentLookup<C3EntitiesGraphicsBinding>(true)
                }.Run();
            }
            RefreshTerrainMarkers(entityManager);
        }

        public void Refresh(
            SystemBase system,
            Entity entity,
            int interfacePlayerIndex)
        {
            NativeArray<Entity> entities = new(1, Allocator.TempJob);
            entities[0] = entity;
            Refresh(system, entities, interfacePlayerIndex);
            entities.Dispose();
        }

        // Moves the markers of entities whose pose changed; a move never
        // changes a marker's presence.
        public JobHandle ScheduleRefreshTransforms(
            SystemBase system,
            EntityQuery changedTransforms,
            JobHandle dependency)
        {
            if (instanceLocations.IsEmpty && terrainPositions.IsEmpty || !EnsureResources())
            {
                return dependency;
            }

            managedWork.Clear();
            managedWork.Capacity = math.max(managedWork.Capacity, terrainPositions.Count());
            return new MoveJob
            {
                Locations = instanceLocations,
                TerrainPositions = terrainPositions,
                SelectionFriend = selectionFriendMatrices.AsArray(),
                RelationFriend = relationFriendMatrices.AsArray(),
                RelationAlly = relationAllyMatrices.AsArray(),
                RelationEnemy = relationEnemyMatrices.AsArray(),
                SelectionFriendShip = selectionFriendShipMatrices.AsArray(),
                RelationFriendShip = relationFriendShipMatrices.AsArray(),
                RelationAllyShip = relationAllyShipMatrices.AsArray(),
                RelationEnemyShip = relationEnemyShipMatrices.AsArray(),
                ManagedWork = managedWork.AsParallelWriter(),
                Entities = system.GetEntityTypeHandle(),
                Transforms = system.GetComponentTypeHandle<LocalTransform>(true),
                Bindings = system.GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true)
            }.ScheduleParallel(changedTransforms, dependency);
        }

        public void CompleteRefreshTransforms(EntityManager entityManager, JobHandle moveHandle)
        {
            moveHandle.Complete();
            if (managedWork.Length > 0) RefreshTerrainMarkers(entityManager);
        }

        // Whether a health change can add or drop the entity's marker: a
        // death, a revival or a move inside. Only these need a refresh.
        public void CollectPresenceChanges(EntityManager entityManager, EntityQuery changedHealth,
            NativeList<Entity> output)
        {
            output.Clear();
            new CollectPresenceChangesJob
            {
                Locations = instanceLocations,
                TerrainPositions = terrainPositions,
                Entities = entityManager.GetEntityTypeHandle(),
                Health = entityManager.GetComponentTypeHandle<C3Health>(true),
                Activities = entityManager.GetComponentTypeHandle<C3UnitActivity>(true),
                Output = output
            }.Run(changedHealth);
        }

        public void Remove(NativeArray<Entity> entities)
        {
            MarkerLists markers = Markers();
            foreach (Entity entity in entities)
            {
                markers.RemoveInstance(entity);
                RemoveTerrainMarker(entity);
            }
        }

        // The editor's selection (C3EditorObjectTool): any object, scenery
        // included, ringed as a selected unit is.
        internal readonly List<Matrix4x4> EditorMarkers = new();

        // Whether the entity has a ring or a building marker now.
        internal bool Marks(Entity entity) =>
            instanceLocations.ContainsKey(entity) || terrainPositions.ContainsKey(entity);

        // The ring the entity has now: "friend", "ally" or "enemy" for
        // another unit's relation, "selected" for a selection, else null.
        internal string? RingOf(Entity entity)
        {
            if (!instanceLocations.TryGetValue(entity, out int location)) return null;
            return ((location >> 24) % 4) switch
            {
                (int)MarkerStyle.SelectionFriend => "selected",
                (int)MarkerStyle.RelationFriend => "friend",
                (int)MarkerStyle.RelationAlly => "ally",
                _ => "enemy"
            };
        }

        // The slots whose objects take the enemy ring, bit slot - 1; any
        // other side's take the ally ring.
        internal ulong HostileSlots { get; set; } = ulong.MaxValue;

        public void Draw()
        {
            if (!EnsureResources())
            {
                return;
            }

            if (EditorMarkers.Count != 0)
                C3TerrainIndicator.DrawInstances(editorSelectionMaterial!, buildingQuad!, EditorMarkers);

            DrawInstances(MarkerStyle.SelectionFriend, selectionFriendMatrices);
            DrawShipInstances(MarkerStyle.SelectionFriend, selectionFriendShipMatrices);
            DrawInstances(MarkerStyle.RelationFriend, relationFriendMatrices);
            DrawShipInstances(MarkerStyle.RelationFriend, relationFriendShipMatrices);
            DrawInstances(MarkerStyle.RelationAlly, relationAllyMatrices);
            DrawShipInstances(MarkerStyle.RelationAlly, relationAllyShipMatrices);
            DrawInstances(MarkerStyle.RelationEnemy, relationEnemyMatrices);
            DrawShipInstances(MarkerStyle.RelationEnemy, relationEnemyShipMatrices);
            foreach (List<Matrix4x4> instances in buildingInstances) instances.Clear();
            foreach (TerrainMarker marker in terrainMarkers)
                buildingInstances[(int)marker.Style - InstanceStyleCount].Add(marker.Matrix);
            for (int index = 0; index < buildingInstances.Length; index++)
                C3TerrainIndicator.DrawInstances(Material((MarkerStyle)(index + InstanceStyleCount)),
                    buildingQuad!, buildingInstances[index]);
        }

        public void Dispose()
        {
            if (process != null) process.Install.Overrides.Changed -= ApplyAssetOverrides;
            DestroyResources();
            ClearMarkers();
            selectionFriendShipMatrices.Dispose();
            selectionFriendShipEntities.Dispose();
            selectionFriendMatrices.Dispose();
            relationFriendShipMatrices.Dispose();
            relationFriendShipEntities.Dispose();
            relationFriendMatrices.Dispose();
            relationAllyShipMatrices.Dispose();
            relationAllyShipEntities.Dispose();
            relationAllyMatrices.Dispose();
            relationEnemyShipMatrices.Dispose();
            relationEnemyShipEntities.Dispose();
            relationEnemyMatrices.Dispose();
            selectionFriendEntities.Dispose();
            relationFriendEntities.Dispose();
            relationAllyEntities.Dispose();
            relationEnemyEntities.Dispose();
            instanceLocations.Dispose();
            terrainPositions.Dispose();
            terrainEntities.Dispose();
            managedWork.Dispose();
            maximumShipSide.Dispose();
        }

        private void DestroyResources()
        {
            if (quad != null) C3GeneratedObject.Destroy(quad);
            if (shipQuad != null) C3GeneratedObject.Destroy(shipQuad);
            foreach (Material material in shipMaterials.Values) C3GeneratedObject.Destroy(material);
            shipMaterials.Clear();
            if (buildingQuad != null) C3GeneratedObject.Destroy(buildingQuad);
            if (selectionFriendMaterial != null) C3GeneratedObject.Destroy(selectionFriendMaterial);
            if (editorSelectionMaterial != null) C3GeneratedObject.Destroy(editorSelectionMaterial);
            if (relationFriendMaterial != null) C3GeneratedObject.Destroy(relationFriendMaterial);
            if (relationAllyMaterial != null) C3GeneratedObject.Destroy(relationAllyMaterial);
            if (relationEnemyMaterial != null) C3GeneratedObject.Destroy(relationEnemyMaterial);
            if (smallSoftMaterial != null) C3GeneratedObject.Destroy(smallSoftMaterial);
            if (smallStrongMaterial != null) C3GeneratedObject.Destroy(smallStrongMaterial);
            if (largeSoftMaterial != null) C3GeneratedObject.Destroy(largeSoftMaterial);
            if (largeStrongMaterial != null) C3GeneratedObject.Destroy(largeStrongMaterial);
            if (selectionFriendTexture != null) C3GeneratedObject.Destroy(selectionFriendTexture);
            if (relationFriendTexture != null) C3GeneratedObject.Destroy(relationFriendTexture);
            if (relationAllyTexture != null) C3GeneratedObject.Destroy(relationAllyTexture);
            if (relationEnemyTexture != null) C3GeneratedObject.Destroy(relationEnemyTexture);
            if (smallBuildingTexture != null) C3GeneratedObject.Destroy(smallBuildingTexture);
            if (largeBuildingTexture != null) C3GeneratedObject.Destroy(largeBuildingTexture);
            quad = null;
            shipQuad = null;
            buildingQuad = null;
            selectionFriendMaterial = null;
            editorSelectionMaterial = null;
            relationFriendMaterial = null;
            relationAllyMaterial = null;
            relationEnemyMaterial = null;
            smallSoftMaterial = null;
            smallStrongMaterial = null;
            largeSoftMaterial = null;
            largeStrongMaterial = null;
            selectionFriendTexture = null;
            relationFriendTexture = null;
            relationAllyTexture = null;
            relationEnemyTexture = null;
            smallBuildingTexture = null;
            largeBuildingTexture = null;
        }

        private bool EnsureResources()
        {
            if (quad != null)
            {
                return true;
            }

            if (initializationFailed || process == null)
            {
                return false;
            }

            try
            {
                Shader shader = Shader.Find("C3/Selection Highlight");
                if (shader == null)
                {
                    throw new InvalidOperationException(
                        "The C3 selection-highlight shader is unavailable");
                }

                string gameRoot = !string.IsNullOrWhiteSpace(configuredGameRoot)
                    ? configuredGameRoot
                    : process.Install.ResolveGameRoot();
                C3SelectionHighlightCatalog catalog = new(process, gameRoot);
                assetCatalog = catalog;
                C3SelectionHighlightMaterialDefinition selectionFriend =
                    catalog.Resolve("selection.friend");
                C3SelectionHighlightMaterialDefinition relationFriend =
                    catalog.Resolve("highlight.friend");
                C3SelectionHighlightMaterialDefinition relationAlly =
                    catalog.Resolve("highlight.ally");
                C3SelectionHighlightMaterialDefinition relationEnemy =
                    catalog.Resolve("highlight.enemy");
                C3SelectionHighlightMaterialDefinition buildingSmallSoft =
                    catalog.Resolve("selection.building.0");
                C3SelectionHighlightMaterialDefinition buildingSmallStrong =
                    catalog.Resolve("selection.building.1");
                C3SelectionHighlightMaterialDefinition buildingLargeSoft =
                    catalog.Resolve("selection.building.2");
                C3SelectionHighlightMaterialDefinition buildingLargeStrong =
                    catalog.Resolve("selection.building.3");
                selectionFriendTexture = LoadTexture(catalog, selectionFriend);
                relationFriendTexture = LoadTexture(catalog, relationFriend);
                relationAllyTexture = LoadTexture(catalog, relationAlly);
                relationEnemyTexture = LoadTexture(catalog, relationEnemy);
                smallBuildingTexture = LoadTexture(catalog, buildingSmallSoft);
                largeBuildingTexture = LoadTexture(catalog, buildingLargeSoft);
                selectionFriendMaterial = CreateMaterial(
                    shader,
                    selectionFriend,
                    selectionFriendTexture,
                    "C3 Selected Friend", UnitRenderQueue);
                editorSelectionMaterial = CreateMaterial(
                    shader, selectionFriend, selectionFriendTexture, "C3 Editor Selection", UnitRenderQueue);
                relationFriendMaterial = CreateMaterial(
                    shader,
                    relationFriend,
                    relationFriendTexture,
                    "C3 Friend Highlight");
                relationAllyMaterial = CreateMaterial(
                    shader,
                    relationAlly,
                    relationAllyTexture,
                    "C3 Ally Highlight");
                relationEnemyMaterial = CreateMaterial(
                    shader,
                    relationEnemy,
                    relationEnemyTexture,
                    "C3 Enemy Highlight");
                smallSoftMaterial = CreateMaterial(
                    shader,
                    buildingSmallSoft,
                    smallBuildingTexture,
                    "C3 Small Building Selection 65");
                smallStrongMaterial = CreateMaterial(
                    shader,
                    buildingSmallStrong,
                    smallBuildingTexture,
                    "C3 Small Building Selection 85");
                largeSoftMaterial = CreateMaterial(
                    shader,
                    buildingLargeSoft,
                    largeBuildingTexture,
                    "C3 Large Building Selection 65");
                largeStrongMaterial = CreateMaterial(
                    shader,
                    buildingLargeStrong,
                    largeBuildingTexture,
                    "C3 Large Building Selection 85");
                quad = C3TerrainIndicator.Quad("C3 Unit Selection", Mathf.Max(Side(MarkerStyle.SelectionFriend),
                    Side(MarkerStyle.RelationFriend), Side(MarkerStyle.RelationAlly), Side(MarkerStyle.RelationEnemy)));
                // Building markers span several terrain cells. Their triangles must
                // follow terrain cells instead of stretching one quad.
                Mesh footprint = C3TerrainIndicator.Quad("C3 Building Selection");
                try
                {
                    buildingQuad = C3TerrainIndicator.TerrainGrid(footprint,
                        smallSoftMaterial, smallStrongMaterial, largeSoftMaterial, largeStrongMaterial,
                        editorSelectionMaterial);
                }
                finally { C3GeneratedObject.Destroy(footprint); }
                instanceSides.Clear();
                for (int style = 0; style < InstanceStyleCount; style++)
                {
                    instanceSides.Add(Side((MarkerStyle)style));
                }
                UnitRingSide = Mathf.Max(Side(MarkerStyle.SelectionFriend), Side(MarkerStyle.RelationFriend),
                    Side(MarkerStyle.RelationAlly), Side(MarkerStyle.RelationEnemy));

                return true;
            }
            catch (Exception exception)
            {
                initializationFailed = true;
                Debug.LogWarning(
                    "C3 selection highlights are unavailable: " +
                    exception.Message);
                DestroyResources();
                return false;
            }
        }

        private void ApplyAssetOverrides()
        {
            if (assetCatalog == null || !assetCatalog.HasAssetChanges())
            {
                return;
            }

            DestroyResources();
            assetCatalog = null;
            initializationFailed = false;
        }

        private void DrawInstances(MarkerStyle style, NativeList<float4x4> matrices)
        {
            C3TerrainIndicator.DrawInstances(Material(style), RequireQuad(),
                matrices.AsArray().Reinterpret<Matrix4x4>());
        }
        private void DrawShipInstances(MarkerStyle style, NativeList<float4x4> matrices)
        {
            if (matrices.Length == 0) return;
            if (shipQuad == null || !Mathf.Approximately(maximumShipSide.Value, shipQuadScale))
            {
                C3GeneratedObject.Destroy(shipQuad);
                shipQuadScale = maximumShipSide.Value;
                shipQuad = C3TerrainIndicator.Quad("C3 Ship Selection", shipQuadScale);
            }
            if (!shipMaterials.TryGetValue(style, out Material? material))
                shipMaterials[style] = material = C3GeneratedObject.Mark(new Material(Material(style))
                    { renderQueue = ShipRenderQueue });
            C3TerrainIndicator.DrawInstances(material, shipQuad, matrices.AsArray().Reinterpret<Matrix4x4>());
        }
        private Material Material(MarkerStyle style)
        {
            return style switch
            {
                MarkerStyle.SelectionFriend => RequireMaterial(
                    selectionFriendMaterial),
                MarkerStyle.RelationFriend => RequireMaterial(
                    relationFriendMaterial),
                MarkerStyle.RelationAlly => RequireMaterial(
                    relationAllyMaterial),
                MarkerStyle.RelationEnemy => RequireMaterial(
                    relationEnemyMaterial),
                MarkerStyle.BuildingSmallSoft => RequireMaterial(
                    smallSoftMaterial),
                MarkerStyle.BuildingSmallStrong => RequireMaterial(
                    smallStrongMaterial),
                MarkerStyle.BuildingLargeSoft => RequireMaterial(
                    largeSoftMaterial),
                MarkerStyle.BuildingLargeStrong => RequireMaterial(
                    largeStrongMaterial),
                _ => throw new ArgumentOutOfRangeException(
                    nameof(style),
                    style,
                    null)
            };
        }

        private Mesh RequireQuad() =>
            quad ?? throw new InvalidOperationException(
                "Selection highlight resources are unavailable.");

        private static Material RequireMaterial(Material? material) =>
            material ?? throw new InvalidOperationException(
                "Selection highlight resources are unavailable.");

        private MarkerLists Markers() => new()
        {
            SelectionFriendShipMatrices = selectionFriendShipMatrices,
            SelectionFriendShipEntities = selectionFriendShipEntities,
            SelectionFriendMatrices = selectionFriendMatrices,
            RelationFriendShipMatrices = relationFriendShipMatrices,
            RelationFriendShipEntities = relationFriendShipEntities,
            RelationFriendMatrices = relationFriendMatrices,
            RelationAllyShipMatrices = relationAllyShipMatrices,
            RelationAllyShipEntities = relationAllyShipEntities,
            RelationAllyMatrices = relationAllyMatrices,
            RelationEnemyShipMatrices = relationEnemyShipMatrices,
            RelationEnemyShipEntities = relationEnemyShipEntities,
            RelationEnemyMatrices = relationEnemyMatrices,
            SelectionFriendEntities = selectionFriendEntities,
            RelationFriendEntities = relationFriendEntities,
            RelationAllyEntities = relationAllyEntities,
            RelationEnemyEntities = relationEnemyEntities,
            Locations = instanceLocations,
            TerrainEntities = terrainEntities,
            ManagedWork = managedWork,
            MaximumShipSide = maximumShipSide,
            Sides = instanceSides
        };

        // Building markers follow the terrain with their own mesh; the Burst
        // passes hand these entities over.
        private void RefreshTerrainMarkers(EntityManager entityManager)
        {
            foreach (Entity entity in managedWork)
            {
                RemoveTerrainMarker(entity);
                if (!entityManager.Exists(entity) ||
                    !entityManager.HasComponent<C3Selectable>(entity) ||
                    !entityManager.HasComponent<C3Selected>(entity) ||
                    entityManager.HasComponent<C3Health>(entity) &&
                    entityManager.GetComponentData<C3Health>(entity).CurrentHitPoints <= 0 ||
                    !entityManager.IsComponentEnabled<C3Selected>(entity) ||
                    !TrySelectedStyle(entityManager.GetComponentData<C3Selectable>(entity).HighlightStyle,
                        out MarkerStyle style) ||
                    !IsTerrainFollowing(style) || configuredHeightmap == null ||
                    !TryGetPosition(entityManager, entity, out Vector3 position))
                {
                    continue;
                }

                terrainPositions[entity] = position;
                terrainEntities.Add(entity);
                terrainLocations.Add(entity, terrainMarkers.Count);
                terrainMarkers.Add(new TerrainMarker(entity, Matrix4x4.TRS(new Vector3(position.x, 0, position.z),
                    Quaternion.identity, new Vector3(Side(style), 1, Side(style))), style));
            }
        }

        private void RemoveTerrainMarker(Entity entity)
        {
            if (!terrainLocations.Remove(entity, out int index))
            {
                return;
            }

            terrainEntities.Remove(entity);
            terrainPositions.Remove(entity);
            TerrainMarker removed = terrainMarkers[index];
            int lastIndex = terrainMarkers.Count - 1;
            if (index != lastIndex)
            {
                TerrainMarker moved = terrainMarkers[lastIndex];
                terrainMarkers[index] = moved;
                terrainLocations[moved.Entity] = index;
            }

            terrainMarkers.RemoveAt(lastIndex);

        }

        private void ClearMarkers()
        {
            maximumShipSide.Value = 0;

            terrainMarkers.Clear();

            terrainLocations.Clear();
            if (!instanceLocations.IsCreated) return;
            selectionFriendShipMatrices.Clear();
            selectionFriendShipEntities.Clear();
            selectionFriendMatrices.Clear();
            relationFriendShipMatrices.Clear();
            relationFriendShipEntities.Clear();
            relationFriendMatrices.Clear();
            relationAllyShipMatrices.Clear();
            relationAllyShipEntities.Clear();
            relationAllyMatrices.Clear();
            relationEnemyShipMatrices.Clear();
            relationEnemyShipEntities.Clear();
            relationEnemyMatrices.Clear();
            selectionFriendEntities.Clear();
            relationFriendEntities.Clear();
            relationAllyEntities.Clear();
            relationEnemyEntities.Clear();
            instanceLocations.Clear();
            terrainPositions.Clear();
            terrainEntities.Clear();
        }

        private static bool IsTerrainFollowing(MarkerStyle style)
        {
            return style is MarkerStyle.BuildingSmallSoft or
                MarkerStyle.BuildingSmallStrong or
                MarkerStyle.BuildingLargeSoft or
                MarkerStyle.BuildingLargeStrong;
        }

        private static bool TrySelectedStyle(
            C3SelectionHighlightStyle selectionStyle,
            out MarkerStyle style)
        {
            style = selectionStyle switch
            {
                C3SelectionHighlightStyle.Unit => MarkerStyle.SelectionFriend,
                C3SelectionHighlightStyle.BuildingSmallSoft =>
                    MarkerStyle.BuildingSmallSoft,
                C3SelectionHighlightStyle.BuildingSmallStrong =>
                    MarkerStyle.BuildingSmallStrong,
                C3SelectionHighlightStyle.BuildingLargeSoft =>
                    MarkerStyle.BuildingLargeSoft,
                C3SelectionHighlightStyle.BuildingLargeStrong =>
                    MarkerStyle.BuildingLargeStrong,
                _ => default
            };
            return selectionStyle != C3SelectionHighlightStyle.Hidden;
        }

        private float Side(MarkerStyle style)
        {
            Texture2D texture = (style switch
            {
                MarkerStyle.SelectionFriend => selectionFriendTexture,
                MarkerStyle.RelationFriend => relationFriendTexture,
                MarkerStyle.RelationAlly => relationAllyTexture,
                MarkerStyle.RelationEnemy => relationEnemyTexture,
                MarkerStyle.BuildingSmallSoft or
                    MarkerStyle.BuildingSmallStrong => smallBuildingTexture,
                MarkerStyle.BuildingLargeSoft or
                    MarkerStyle.BuildingLargeStrong => largeBuildingTexture,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(style),
                    style,
                    null)
            }) ?? throw new InvalidOperationException(
                "Selection highlight resources are unavailable.");
            float textureScale = Mathf.Max(
                1f,
                Mathf.Max(texture.width, texture.height) / TextureSize);
            return textureScale * (IsTerrainFollowing(style)
                ? BuildingSize
                : UnitSize);
        }

        private static bool TryGetPosition(
            EntityManager entityManager,
            Entity entity,
            out Vector3 position)
        {
            if (entityManager.HasComponent<LocalTransform>(entity))
            {
                LocalTransform transform = entityManager.GetComponentData<
                    LocalTransform>(entity);
                position = transform.Position;
                if (entityManager.HasComponent<C3EntitiesGraphicsBinding>(entity))
                {
                    C3EntitiesGraphicsBinding binding = entityManager
                        .GetComponentData<C3EntitiesGraphicsBinding>(entity);
                    position = binding.GroundedTransform(transform).Position;
                }

                return true;
            }

            if (entityManager.HasComponent<LocalToWorld>(entity))
            {
                position = entityManager.GetComponentData<LocalToWorld>(entity)
                    .Position;
                return true;
            }

            position = default;
            return false;
        }

        private Texture2D LoadTexture(
            C3SelectionHighlightCatalog catalog,
            C3SelectionHighlightMaterialDefinition definition)
        {
            return C3GeneratedObject.Mark(C3ObjectTextureReader.Read(
                Process.Settings.Current,
                catalog.ResolveTexturePath(definition),
                TextureWrapMode.Clamp,
                definition.FilterMode,
                ignoreDetailLevel: true));
        }

        internal static Material CreateMaterial(
            Shader shader,
            C3SelectionHighlightMaterialDefinition definition,
            Texture texture,
            string name,
            int renderQueue = BuildingRenderQueue)
        {
            Material material = C3GeneratedObject.Mark(new Material(shader)
            {
                name = name,
                renderQueue = renderQueue,
                enableInstancing = true
            });
            C3TerrainIndicator.Enable(material, TerrainSurfaceOffset);
            material.SetTexture(BaseMapId, texture);
            material.SetVector(BaseColorId, definition.Color);
            return material;
        }

        private const int InstanceStyleCount = 4;

        // The first InstanceStyleCount styles are instanced unit markers.
        private enum MarkerStyle : byte
        {
            SelectionFriend,
            RelationFriend,
            RelationAlly,
            RelationEnemy,
            BuildingSmallSoft,
            BuildingSmallStrong,
            BuildingLargeSoft,
            BuildingLargeStrong,
            Count
        }

        private readonly struct TerrainMarker
        {
            public TerrainMarker(Entity entity, Matrix4x4 matrix, MarkerStyle style)
            {
                Entity = entity;
                Matrix = matrix;
                Style = style;
            }

            public Entity Entity { get; }
            public Matrix4x4 Matrix { get; }
            public MarkerStyle Style { get; }
        }

        // The native marker state a Burst pass edits. A location packs the
        // style in the top byte and the index in the rest.
        private struct MarkerLists
        {
            public NativeList<float4x4> SelectionFriendShipMatrices;
            public NativeList<Entity> SelectionFriendShipEntities;
            public NativeList<float4x4> SelectionFriendMatrices;
            public NativeList<float4x4> RelationFriendShipMatrices;
            public NativeList<Entity> RelationFriendShipEntities;
            public NativeList<float4x4> RelationFriendMatrices;
            public NativeList<float4x4> RelationAllyShipMatrices;
            public NativeList<Entity> RelationAllyShipEntities;
            public NativeList<float4x4> RelationAllyMatrices;
            public NativeList<float4x4> RelationEnemyShipMatrices;
            public NativeList<Entity> RelationEnemyShipEntities;
            public NativeList<float4x4> RelationEnemyMatrices;
            public NativeList<Entity> SelectionFriendEntities;
            public NativeList<Entity> RelationFriendEntities;
            public NativeList<Entity> RelationAllyEntities;
            public NativeList<Entity> RelationEnemyEntities;
            public NativeParallelHashMap<Entity, int> Locations;
            [ReadOnly] public NativeParallelHashSet<Entity> TerrainEntities;
            public NativeList<Entity> ManagedWork;
            public NativeReference<float> MaximumShipSide;
            public FixedList32Bytes<float> Sides;

            private NativeList<float4x4> Matrices(int style) => style switch
            {
                0 => SelectionFriendMatrices,
                1 => RelationFriendMatrices,
                2 => RelationAllyMatrices,
                3 => RelationEnemyMatrices,
                4 => SelectionFriendShipMatrices,
                5 => RelationFriendShipMatrices,
                6 => RelationAllyShipMatrices,
                _ => RelationEnemyShipMatrices
            };

            private NativeList<Entity> Owners(int style) => style switch
            {
                0 => SelectionFriendEntities,
                1 => RelationFriendEntities,
                2 => RelationAllyEntities,
                3 => RelationEnemyEntities,
                4 => SelectionFriendShipEntities,
                5 => RelationFriendShipEntities,
                6 => RelationAllyShipEntities,
                _ => RelationEnemyShipEntities
            };

            public void AddInstance(Entity entity, int style, float3 position, float side, float2 slope = default)
            {
                if (style >= 4) MaximumShipSide.Value = math.max(MaximumShipSide.Value, side);
                NativeList<Entity> owners = Owners(style);
                Locations.Add(entity, style << 24 | owners.Length);
                owners.Add(entity);
                Matrices(style).Add(Tilted(float4x4.TRS(
                    position + new float3(0f, TerrainSurfaceOffset, 0f), quaternion.identity,
                    new float3(side, 1f, side)), slope));
            }

            // A ring on a walkway lies along its slope: sheared, so its
            // footprint stays the same (C3SelectionHighlight.shader).
            public static float4x4 Tilted(float4x4 matrix, float2 slope)
            {
                matrix.c0.y = slope.x * matrix.c0.x;
                matrix.c2.y = slope.y * matrix.c2.z;
                return matrix;
            }

            public void RemoveInstance(Entity entity)
            {
                if (!Locations.TryGetValue(entity, out int location))
                {
                    return;
                }

                Locations.Remove(entity);
                int style = location >> 24, index = location & 0xffffff;
                NativeList<Entity> owners = Owners(style);
                int last = owners.Length - 1;
                if (index != last) Locations[owners[last]] = style << 24 | index;
                owners.RemoveAtSwapBack(index);
                Matrices(style).RemoveAtSwapBack(index);
            }
        }

        // Own objects take the friend ring, a side the interface player is
        // hostile to the enemy ring, any other side the ally ring.
        private static int Relation(bool own, in ComponentLookup<WorldEntityOwner> slots, Entity entity, ulong hostileSlots)
        {
            if (own) return (int)MarkerStyle.RelationFriend;
            uint slot = slots.HasComponent(entity) ? slots[entity].SlotId.Value : 0;
            bool hostile = slot is < 1 or > 64 || (hostileSlots & (1UL << (int)(slot - 1))) != 0;
            return hostile ? (int)MarkerStyle.RelationEnemy : (int)MarkerStyle.RelationAlly;
        }

        [BurstCompile]
        private struct RefreshJob : IJob
        {
            public MarkerLists Markers;
            [ReadOnly] public NativeArray<Entity> Entities;
            public int InterfacePlayerIndex;
            [ReadOnly] public EntityStorageInfoLookup Storage;
            [ReadOnly] public ComponentLookup<C3Selectable> Selectables;
            [ReadOnly] public ComponentLookup<C3Selected> Selected;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<C3Owner> Owners;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Slots;
            public ulong HostileSlots;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3EntitiesGraphicsBinding> Bindings;

            public void Execute()
            {
                foreach (Entity entity in Entities)
                {
                    Markers.RemoveInstance(entity);
                    bool terrain = Markers.TerrainEntities.Contains(entity);
                    if (terrain) Markers.ManagedWork.Add(entity);
                    // A unit inside a mine or aboard a ferry has no marker.
                    if (!Storage.Exists(entity) || !Selectables.HasComponent(entity) ||
                        !Selected.HasComponent(entity) ||
                        Health.HasComponent(entity) && Health[entity].CurrentHitPoints <= 0 ||
                        Activities.HasComponent(entity) && Activities[entity].Kind == C3UnitActivityKind.Interior)
                    {
                        continue;
                    }

                    C3Selectable selectable = Selectables[entity];
                    int style;
                    if (Selected.IsComponentEnabled(entity))
                    {
                        if (selectable.HighlightStyle == C3SelectionHighlightStyle.Hidden) continue;
                        if (selectable.HighlightStyle != C3SelectionHighlightStyle.Unit)
                        {
                            if (!terrain) Markers.ManagedWork.Add(entity);
                            continue;
                        }

                        style = (int)MarkerStyle.SelectionFriend;
                    }
                    else
                    {
                        if (selectable.IsWall != 0 || selectable.Group == C3SelectionGroup.Building ||
                            !Owners.HasComponent(entity)) continue;
                        style = Relation(Owners[entity].PlayerIndex == InterfacePlayerIndex, Slots, entity, HostileSlots);
                    }

                    if (!Transforms.HasComponent(entity)) continue;
                    LocalTransform transform = Transforms[entity];
                    float3 position = Bindings.HasComponent(entity)
                        ? Bindings[entity].GroundedTransform(transform).Position
                        : transform.Position;
                    float2 slope = Bindings.HasComponent(entity) ? Bindings[entity].VisualGroundSlope : default;
                    float side = Markers.Sides[style];
                    if (selectable.Group == C3SelectionGroup.Ship)
                        side = math.max(side, 2f * math.cmax(selectable.LocalBoundsExtents.xz));
                    Markers.AddInstance(entity, selectable.Group == C3SelectionGroup.Ship ? style + 4 : style, position, side, slope);
                }
            }
        }

        [BurstCompile]
        private struct RefreshWithWorldTransformsJob : IJob
        {
            public MarkerLists Markers;
            [ReadOnly] public NativeArray<Entity> Entities;
            public int InterfacePlayerIndex;
            [ReadOnly] public EntityStorageInfoLookup Storage;
            [ReadOnly] public ComponentLookup<C3Selectable> Selectables;
            [ReadOnly] public ComponentLookup<C3Selected> Selected;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<C3Owner> Owners;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Slots;
            public ulong HostileSlots;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3EntitiesGraphicsBinding> Bindings;
            [ReadOnly] public ComponentLookup<LocalToWorld> WorldTransforms;

            public void Execute()
            {
                foreach (Entity entity in Entities)
                {
                    Markers.RemoveInstance(entity);
                    bool terrain = Markers.TerrainEntities.Contains(entity);
                    if (terrain) Markers.ManagedWork.Add(entity);
                    if (!Storage.Exists(entity) || !Selectables.HasComponent(entity) ||
                        !Selected.HasComponent(entity) ||
                        Health.HasComponent(entity) && Health[entity].CurrentHitPoints <= 0 ||
                        Activities.HasComponent(entity) && Activities[entity].Kind == C3UnitActivityKind.Interior)
                    {
                        continue;
                    }

                    C3Selectable selectable = Selectables[entity];
                    int style;
                    if (Selected.IsComponentEnabled(entity))
                    {
                        if (selectable.HighlightStyle == C3SelectionHighlightStyle.Hidden) continue;
                        if (selectable.HighlightStyle != C3SelectionHighlightStyle.Unit)
                        {
                            if (!terrain) Markers.ManagedWork.Add(entity);
                            continue;
                        }

                        style = (int)MarkerStyle.SelectionFriend;
                    }
                    else
                    {
                        if (selectable.IsWall != 0 || selectable.Group == C3SelectionGroup.Building ||
                            !Owners.HasComponent(entity)) continue;
                        style = Relation(Owners[entity].PlayerIndex == InterfacePlayerIndex, Slots, entity, HostileSlots);
                    }

                    float3 position;
                    float2 slope = default;
                    if (Transforms.HasComponent(entity))
                    {
                        LocalTransform transform = Transforms[entity];
                        position = Bindings.HasComponent(entity)
                            ? Bindings[entity].GroundedTransform(transform).Position
                            : transform.Position;
                        if (Bindings.HasComponent(entity)) slope = Bindings[entity].VisualGroundSlope;
                    }
                    else if (WorldTransforms.HasComponent(entity)) position = WorldTransforms[entity].Position;
                    else continue;
                    // A ship gets the same unit ring, as the original leaves
                    // selection.ship unused; the engine sizes it, so here it
                    // spans the hull.
                    float side = Markers.Sides[style];
                    if (selectable.Group == C3SelectionGroup.Ship)
                        side = math.max(side, 2f * math.cmax(selectable.LocalBoundsExtents.xz));
                    Markers.AddInstance(entity, selectable.Group == C3SelectionGroup.Ship ? style + 4 : style, position, side, slope);
                }
            }
        }

        // Each instanced marker has its own matrix slot, so chunks move
        // theirs in parallel; terrain markers go to the managed pass.
        [BurstCompile]
        private struct MoveJob : IJobChunk
        {
            [ReadOnly] public NativeParallelHashMap<Entity, int> Locations;
            [ReadOnly] public NativeParallelHashMap<Entity, float3> TerrainPositions;
            [NativeDisableParallelForRestriction] public NativeArray<float4x4> SelectionFriend, RelationFriend,
                RelationAlly, RelationEnemy, SelectionFriendShip, RelationFriendShip, RelationAllyShip, RelationEnemyShip;
            public NativeList<Entity>.ParallelWriter ManagedWork;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3EntitiesGraphicsBinding> Bindings;

            private NativeArray<float4x4> Matrices(int style) => style switch
            {
                0 => SelectionFriend,
                1 => RelationFriend,
                2 => RelationAlly,
                3 => RelationEnemy,
                4 => SelectionFriendShip,
                5 => RelationFriendShip,
                6 => RelationAllyShip,
                _ => RelationEnemyShip
            };

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3EntitiesGraphicsBinding> bindings = chunk.GetNativeArray(ref Bindings);
                for (int index = 0; index < entities.Length; index++)
                {
                    Entity entity = entities[index];
                    bool instanced = Locations.TryGetValue(entity, out int location);
                    float3 previous = default;
                    if (!instanced && !TerrainPositions.TryGetValue(entity, out previous)) continue;
                    float3 position = bindings.IsCreated
                        ? bindings[index].GroundedTransform(transforms[index]).Position
                        : transforms[index].Position;
                    if (!instanced)
                    {
                        if (math.any(position != previous)) ManagedWork.AddNoResize(entity);
                        continue;
                    }

                    NativeArray<float4x4> matrices = Matrices(location >> 24);
                    int slot = location & 0xffffff;
                    float4x4 matrix = matrices[slot];
                    float4 moved = new(position.x, position.y + TerrainSurfaceOffset, position.z, 1f);
                    if (math.all(matrix.c3 == moved)) continue;
                    matrix.c3 = moved;
                    matrices[slot] = MarkerLists.Tilted(matrix,
                        bindings.IsCreated ? bindings[index].VisualGroundSlope : default);
                }
            }
        }

        [BurstCompile]
        private struct CollectPresenceChangesJob : IJobChunk
        {
            [ReadOnly] public NativeParallelHashMap<Entity, int> Locations;
            [ReadOnly] public NativeParallelHashMap<Entity, float3> TerrainPositions;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3Health> Health;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            public NativeList<Entity> Output;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3Health> health = chunk.GetNativeArray(ref Health);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                for (int index = 0; index < entities.Length; index++)
                {
                    Entity entity = entities[index];
                    bool shown = health[index].CurrentHitPoints > 0 &&
                        !(activities.IsCreated && activities[index].Kind == C3UnitActivityKind.Interior);
                    bool marked = Locations.ContainsKey(entity) || TerrainPositions.ContainsKey(entity);
                    if (shown != marked) Output.Add(entity);
                }
            }
        }
    }
}
