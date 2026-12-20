// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Objects;
using C3Decals;
using C3LensFlares;
using C3Rendering;
using C3Runtime;
using C3Terrain;
using C3UI.Screens.UnitControl;
using C3Water;
using C3World;
using Unity.Entities;
using Unity.Rendering;
using UnityEngine;

namespace C3Presentation
{
    internal sealed class C3EntitiesGraphicsWorldPresentationBuildInput
    {
        public C3EntitiesGraphicsWorldPresentationBuildInput(
            C3Process process,
            Transform presentationRoot,
            string gameRoot,
            string mapPath,
            IReadOnlyList<C3MapObjectRecord> objects,
            WorldBootstrap bootstrap,
            C3ObjectCatalog objectCatalog,
            C3ObjectSeason objectSeason,
            Shader objectShader,
            C3MapEnvironment? mapEnvironment,
            Shader skyShader,
            Shader starShader,
            Shader cloudShader,
            C3ClientSession client,
            C3TerrainInstance terrain,
            UnitControlView unitControl,
            C3MatchNotices notices,
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            Process = process;
            PresentationRoot = presentationRoot;
            GameRoot = gameRoot;
            MapPath = mapPath;
            Objects = objects;
            Bootstrap = bootstrap;
            ObjectCatalog = objectCatalog;
            ObjectSeason = objectSeason;
            ObjectShader = objectShader;
            MapEnvironment = mapEnvironment;
            SkyShader = skyShader;
            StarShader = starShader;
            CloudShader = cloudShader;
            Client = client;
            Terrain = terrain;
            UnitControl = unitControl;
            Notices = notices;
            Budget = budget;
            CancellationToken = cancellationToken;
        }

        public C3Process Process { get; }
        public Transform PresentationRoot { get; }
        public string GameRoot { get; }
        public string MapPath { get; }
        public IReadOnlyList<C3MapObjectRecord> Objects { get; }
        public WorldBootstrap Bootstrap { get; }
        public C3ObjectCatalog ObjectCatalog { get; }
        public C3ObjectSeason ObjectSeason { get; }
        public Shader ObjectShader { get; }
        public C3MapEnvironment? MapEnvironment { get; }
        public Shader SkyShader { get; }
        public Shader StarShader { get; }
        public Shader CloudShader { get; }
        public C3ClientSession Client { get; }
        public C3TerrainInstance Terrain { get; }
        public UnitControlView UnitControl { get; }
        public C3MatchNotices Notices { get; }
        public C3FrameBudget Budget { get; }
        public CancellationToken CancellationToken { get; }
    }

    internal sealed class C3EntitiesGraphicsWorldPresentation : IDisposable
    {
        private C3ClientSession? client;
        // Selection and orders land on the water's surface; replicas stand on the ground.
        private C3GroundProjection? pointer;
        internal C3GroundProjection? Pointer => pointer;
        internal C3ObjectVisualResolver? VisualResolver { get; private set; }
        private C3ReplicaRenderCatalog? catalog;
        private C3ReplicaBindingSystem? binding;
        private C3ReplicaEntitiesGraphicsSystem? renderer;
        private C3AnimationCallbackSystem? animationCallbacks;
        private C3ReplicaCombatPresentationSystem? combat;
        private C3ShipWakeSystem? wakes;
        private C3ClientAudioPresentationSystem? audio;
        private C3ReplicaBuildingEffectsSystem? buildingEffects;
        private C3BuildingHealthBarSystem? buildingHealthBars;
        private C3ReplicaBuildingDeathEffectsSystem? buildingDeathEffects;
        private C3LightningSystem? lightning;
        private C3Audio.C3WeatherSoundSystem? weatherSounds;
        private C3PeaceBorderSystem? peaceBorders;
        private C3ClientFogSystem? fog;
        private C3ReplicaBalloonSystem? balloons;
        private C3ResourceIconSystem? resourceIcons;
        private C3ContactShadowSystem? contactShadows;
        private C3SelectionSystem? selection;
        private C3SelectionUiSystem? selectionUi;
        private bool initialBuilderPanelPrepared;
        private C3FormationCommandRuntime? commands;
        // What turns the player's pointer and keys into orders (C3ClientView).
        internal C3FormationCommandController? Orders => commands?.controller;
        private C3StaticEntitiesGraphicsPresentation? staticGeometry;
        private C3DecalInstance? decals;
        private C3ObjectSeason mapSeason;
        private C3EnvironmentEntitiesGraphicsSystem? environment;
        private C3PrecipitationSystem? precipitation;
        private C3DepositTerrainSystem? depositTerrain;

        private C3EntitiesGraphicsWorldPresentation()
        {
        }

        // The object season of the ground under a point (Unity metres), or
        // null on a map whose cells keep the map's season.
        internal static Func<Vector3, C3ObjectSeason>? ObjectSeasons(C3Heightmap heightmap, C3ObjectSeason mapSeason)
        {
            if (!heightmap.HasCellSeasons()) return null;
            return position => ObjectSeasonAt(heightmap, mapSeason, position.x, position.z);
        }

        // The object season of the ground under a point (Unity metres) as it
        // is now: winter on ground that shows winter (C3Heightmap.Shown).
        internal static C3ObjectSeason ObjectSeasonAt(C3Heightmap heightmap, C3ObjectSeason mapSeason, float x, float z) =>
            !heightmap.HasCellSeasons() ? mapSeason
            : C3ObjectSeasons.Of(heightmap.ShownAt(x, z));

        // The decal season (C3DecalCatalog.Resolve) of the ground under a
        // point, or null on a map whose cells keep the map's season.
        internal static Func<Vector3, int>? DecalSeasons(C3Heightmap heightmap, int mapSeason)
        {
            if (!heightmap.HasCellSeasons()) return null;
            return position => DecalSeasonAt(heightmap, mapSeason, position.x, position.z);
        }

        // The decals of the season the ground shows; desert's are summer's.
        private static int DecalSeasonAt(C3Heightmap heightmap, int mapSeason, float x, float z) =>
            heightmap.ShownAt(x, z) switch
            {
                C3CellSeason.Winter => 0,
                C3CellSeason.Spring => 1,
                C3CellSeason.Autumn => 3,
                _ => 2
            };

        public static async ValueTask<C3EntitiesGraphicsWorldPresentation> CreateAsync(
            C3EntitiesGraphicsWorldPresentationBuildInput input)
        {
            C3Process process = input.Process;
            Transform presentationRoot = input.PresentationRoot;
            string gameRoot = input.GameRoot;
            string mapPath = input.MapPath;
            IReadOnlyList<C3MapObjectRecord> objects = input.Objects;
            WorldBootstrap bootstrap = input.Bootstrap;
            C3ObjectCatalog objectCatalog = input.ObjectCatalog;
            C3ObjectSeason objectSeason = input.ObjectSeason;
            Shader objectShader = input.ObjectShader;
            C3MapEnvironment? mapEnvironment = input.MapEnvironment;
            Shader skyShader = input.SkyShader;
            Shader starShader = input.StarShader;
            Shader cloudShader = input.CloudShader;
            C3ClientSession client = input.Client;
            C3TerrainInstance terrain = input.Terrain;
            UnitControlView unitControl = input.UnitControl;
            C3FrameBudget budget = input.Budget;
            CancellationToken cancellationToken = input.CancellationToken;
            World world = client.World;
            if (presentationRoot == null)
            {
                throw new ArgumentNullException(nameof(presentationRoot));
            }

            if (!world.IsCreated)
            {
                throw new ArgumentException(
                    "The client world is not created.",
                    nameof(client));
            }

            if (unitControl == null)
            {
                throw new ArgumentNullException(nameof(unitControl));
            }
            unitControl.SetAddons(objectCatalog.Assets.Addons);

            C3EntitiesGraphicsWorldPresentation result = new();
            C3AudioProcessLease? audioLease = null;
            try
            {
                result.client = client;
                result.mapSeason = objectSeason;
                C3ObjectVisualResolver visualResolver = new(objectCatalog);
                result.VisualResolver = visualResolver;
                EntitiesGraphicsSystem graphics = world.GetExistingSystemManaged<
                    EntitiesGraphicsSystem>() ?? throw new InvalidOperationException(
                    "The client world has no Entities Graphics system.");
                C3GroundProjection ground = new(terrain.Heightmap);
                C3GroundProjection pointer = result.pointer = new(terrain.Heightmap)
                {
                    Water = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3Gameplay.C3CombatTerrain>()),
                    Walkways = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3Navigation.C3NavigationMap>())
                };
                // The sounds preload while the render catalog builds.
                audioLease = process.Audio.Acquire(gameRoot, budget.Progress);
                result.catalog = await C3ReplicaRenderCatalog.CreateAsync(
                    process,
                    presentationRoot.localToWorldMatrix,
                    gameRoot,
                    mapPath,
                    objects,
                    bootstrap,
                    objectCatalog,
                    visualResolver,
                    objectSeason,
                    objectShader,
                    graphics,
                    ground,
                    budget,
                    cancellationToken,
                    ObjectSeasons(terrain.Heightmap, objectSeason));
                PresentationSystemGroup group = world.GetExistingSystemManaged<
                    PresentationSystemGroup>() ?? throw new InvalidOperationException(
                    "The client world has no presentation system group.");

                // Prepared worlds are outside Unity's player loop. Keep every
                // presentation system enabled; activating the world controls
                // when its PresentationSystemGroup can execute.

                if (mapEnvironment != null)
                {
                    result.environment = world.CreateSystemManaged<
                        C3EnvironmentEntitiesGraphicsSystem>();
                    await result.environment.ConfigureAsync(
                        gameRoot,
                        mapPath,
                        mapEnvironment,
                        skyShader,
                        starShader,
                        cloudShader,
                        graphics,
                        budget,
                        cancellationToken,
                        input.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond);
                    group.AddSystemToUpdateList(result.environment);
                    client.Editing.Changed += result.environment.Apply;
                    client.Editing.SkyForgotten += result.environment.ForgetHour;
                    if (input.Bootstrap.Blueprint.Environment.Hour is { } hour) result.environment.StartHour(hour);
                    if (client.Editing.Sky is { } currentSky) result.environment.Apply(currentSky.Sky, currentSky.Tick);
                }
                if (result.environment != null)
                {
                    C3PrecipitationSystem precipitation = result.precipitation = world.CreateSystemManaged<C3PrecipitationSystem>();
                    precipitation.Configure(terrain.Heightmap, result.environment, process.Settings);
                    group.AddSystemToUpdateList(precipitation);
                    C3LightningSystem lightning = result.lightning = world.CreateSystemManaged<C3LightningSystem>();
                    lightning.Configure(terrain.Heightmap, result.environment, process.Settings);
                    group.AddSystemToUpdateList(lightning);
                    C3Audio.C3WeatherSoundSystem weatherSounds = result.weatherSounds = world.CreateSystemManaged<C3Audio.C3WeatherSoundSystem>();
                    weatherSounds.Configure(process.Settings, precipitation, lightning);
                    group.AddSystemToUpdateList(weatherSounds);
                }

                result.renderer = world.CreateSystemManaged<
                    C3ReplicaEntitiesGraphicsSystem>();
                result.renderer.Configure(
                    result.catalog,
                    client,
                    ground);
                result.binding = world.CreateSystemManaged<
                    C3ReplicaBindingSystem>();
                result.binding.Configure(result.renderer);
                group.AddSystemToUpdateList(result.binding);
                group.AddSystemToUpdateList(result.renderer);

                result.depositTerrain = world.CreateSystemManaged<C3DepositTerrainSystem>();
                result.depositTerrain.Configure(bootstrap.Catalog, bootstrap.Catalogs.Construction.Scenery, terrain, objects,
                    chunks => result.staticGeometry?.PatchTerrain(chunks, terrain.Meshes));
                group.AddSystemToUpdateList(result.depositTerrain);

                result.animationCallbacks = world.CreateSystemManaged<
                    C3AnimationCallbackSystem>();
                group.AddSystemToUpdateList(result.animationCallbacks);

                result.combat = world.CreateSystemManaged<
                    C3ReplicaCombatPresentationSystem>();
                await result.combat.ConfigureAsync(process, gameRoot, visualResolver, objectSeason, graphics, budget, cancellationToken, input.Bootstrap);
                group.AddSystemToUpdateList(result.combat);

                result.wakes = world.CreateSystemManaged<C3ShipWakeSystem>();
                result.wakes.Configure(process, input.Bootstrap.Catalogs.NationUnits, result.combat);
                group.AddSystemToUpdateList(result.wakes);

                await audioLease.WaitForPreloadAsync(cancellationToken);
                result.audio = world.CreateSystemManaged<
                    C3ClientAudioPresentationSystem>();
                result.audio.Configure(
                    audioLease,
                    bootstrap,
                    result.animationCallbacks,
                    result.combat,
                    unitControl);
                audioLease = null;
                group.AddSystemToUpdateList(result.audio);
                result.buildingEffects = world.CreateSystemManaged<C3ReplicaBuildingEffectsSystem>();
                await result.buildingEffects.ConfigureAsync(process, gameRoot, input.Bootstrap.Catalogs.NationUnits,
                    budget, cancellationToken);
                group.AddSystemToUpdateList(result.buildingEffects);

                result.buildingDeathEffects = world.CreateSystemManaged<
                    C3ReplicaBuildingDeathEffectsSystem>();
                await result.buildingDeathEffects.ConfigureAsync(
                    process,
                    gameRoot,
                    input.Bootstrap.Catalogs.Construction,
                    input.Bootstrap.Catalogs.NationUnits,
                    visualResolver,
                    objectSeason,
                    ground, budget, cancellationToken);
                result.buildingDeathEffects.SetPlayers(input.Client.Players);
                group.AddSystemToUpdateList(result.buildingDeathEffects);

                result.peaceBorders = world.CreateSystemManaged<C3PeaceBorderSystem>();
                await result.peaceBorders.ConfigureAsync(process, gameRoot, visualResolver, objectSeason, bootstrap, client,
                    terrain.Heightmap, budget, cancellationToken);
                group.AddSystemToUpdateList(result.peaceBorders);

                result.fog = world.CreateSystemManaged<C3ClientFogSystem>();
                group.AddSystemToUpdateList(result.fog);
                result.buildingHealthBars = world.CreateSystemManaged<C3BuildingHealthBarSystem>();
                group.AddSystemToUpdateList(result.buildingHealthBars);

                result.resourceIcons = world.CreateSystemManaged<C3ResourceIconSystem>();
                result.resourceIcons.Configure(process, gameRoot, terrain.Heightmap.Width, terrain.Heightmap.Height,
                    unitControl, bootstrap.Catalogs.Rules.Interface, client.PlayerView, objectCatalog.Assets.Addons);
                group.AddSystemToUpdateList(result.resourceIcons);

                result.contactShadows = world.CreateSystemManaged<C3ContactShadowSystem>();
                result.contactShadows.Configure(process.Settings);
                group.AddSystemToUpdateList(result.contactShadows);

                result.balloons = world.CreateSystemManaged<C3ReplicaBalloonSystem>();
                result.balloons.Configure(gameRoot, graphics);
                await result.balloons.PrepareAsync(cancellationToken);
                group.AddSystemToUpdateList(result.balloons);

                result.selection = world.CreateSystemManaged<C3SelectionSystem>();
                result.selection.Configure(
                    process,
                    gameRoot,
                    pointer,
                    allowAllOwners: false,
                    sourceUnitControl: unitControl);
                group.AddSystemToUpdateList(result.selection);

                result.selectionUi = world.CreateSystemManaged<C3SelectionUiSystem>();
                result.selectionUi.Configure(
                    process,
                    gameRoot,
                    unitControl, objectCatalog.Assets.Addons, () => client.PatrolEnabled);
                group.AddSystemToUpdateList(result.selectionUi);

                result.commands = presentationRoot.gameObject.AddComponent<
                    C3FormationCommandRuntime>();
                result.commands.Initialize(
                    process,
                    presentationRoot,
                    gameRoot,
                    client,
                    pointer,
                    visualResolver,
                    objectSeason,
                    unitControl,
                    input.Notices);
                return result;
            }
            catch
            {
                audioLease?.Dispose();
                result.Dispose();
                throw;
            }
        }

        public bool PrepareInitialReplicas(double maximumMilliseconds)
        {
            if (renderer == null || client == null)
            {
                throw new ObjectDisposedException(
                    nameof(C3EntitiesGraphicsWorldPresentation));
            }

            C3ReplicaBootstrap? bootstrap = client.Bootstrap;
            if (bootstrap == null)
            {
                return false;
            }

            // Replicas bind visible: enabling a big match's render parts
            // one by one on activation freezes it.
            renderer.SetPresentationActive(true);
            return renderer.PrepareInitialReplicas(bootstrap, maximumMilliseconds);
        }

        // One presentation pass behind the loading screen. The first over
        // every replica (animations, batches, deposits cutting their ground,
        // balloons, icons) would otherwise freeze the first shown frame.
        internal void UpdatePrepared()
        {
            if (client == null) throw new ObjectDisposedException(nameof(C3EntitiesGraphicsWorldPresentation));
            client.World.GetExistingSystemManaged<PresentationSystemGroup>()?.Update();
            client.World.EntityManager.CompleteAllTrackedJobs();
        }

        public void WarmInitialBuilderPanel()
        {
            if (initialBuilderPanelPrepared)
            {
                return;
            }

            selectionUi?.PrepareInitialBuilderPanel();
            initialBuilderPanelPrepared = true;
        }

        internal void ResetGameplayControls()
        {
            commands?.controller?.CancelNormalInteraction();
            selection?.ClearOnEscape();
            selectionUi?.Update();
        }

        internal void ResetTimeline()
        {
            combat?.ResetTimeline();
            wakes?.ClearWakes();
            buildingEffects?.ResetTimeline();
            buildingDeathEffects?.ResetTimeline();
        }

        public void Activate(
            C3RenderPipelineInstance rendering,
            C3LensFlareInstance lensFlare)
        {
            if (renderer == null)
            {
                throw new ObjectDisposedException(
                    nameof(C3EntitiesGraphicsWorldPresentation));
            }

            renderer.SetPresentationActive(true);
            audio?.SetPresentationActive(true);
            combat?.SetPresentationActive(true);
            wakes?.SetPresentationActive(true);
            buildingEffects?.SetPresentationActive(true);
            buildingHealthBars?.SetPresentationActive(true);
            buildingDeathEffects?.SetPresentationActive(true);
            lightning?.SetPresentationActive(true);
            weatherSounds?.SetPresentationActive(true);
            environment?.Activate(rendering, lensFlare);
        }

        public void AttachStaticGeometry(
            C3TerrainInstance terrain,
            C3DecalInstance? decals = null,
            C3WaterInstance? water = null)
        {
            if (staticGeometry != null)
            {
                throw new InvalidOperationException(
                    "Static world geometry is already attached.");
            }

            if (client?.World == null || !client.World.IsCreated)
            {
                throw new ObjectDisposedException(
                    nameof(C3EntitiesGraphicsWorldPresentation));
            }

            staticGeometry = new C3StaticEntitiesGraphicsPresentation(
                client.World.EntityManager,
                client.World.GetExistingSystemManaged<EntitiesGraphicsSystem>() ??
                    throw new InvalidOperationException(
                        "The client world has no Entities Graphics system."),
                terrain,
                decals,
                water);
            this.decals = decals;
            if (pointer != null && water != null) pointer.WaterOffset = water.SurfaceOffset;
            if (depositTerrain != null) depositTerrain.Water = water;
            balloons?.SetWater(water);
            buildingDeathEffects?.SetWater(water);
            peaceBorders?.SetWater(water);
            wakes?.SetWater(water);
        }

        // A terrain patch the client applied: the ground replicas stand on,
        // and the rebuilt terrain chunks' bounds.
        internal void WaterPatched(C3Water.C3WaterInstance water, IReadOnlyList<UnityEngine.Mesh> added) =>
            staticGeometry?.PatchWater(water, added);

        internal void TerrainPatched(in C3TerrainPatch patch, C3TerrainInstance terrain,
            IReadOnlyList<(int Chunk, UnityEngine.Mesh? Old)> chunks)
        {
            renderer?.TerrainPatched(patch);
            staticGeometry?.PatchTerrain(chunks, terrain.Meshes);
        }

        // The ground's season changed over a rectangle (Unity metres): the
        // objects and map decals on it take its new season, and so do their
        // copies past the edge.
        internal void SeasonsPatched(C3Heightmap heightmap, Unity.Mathematics.float2 low, Unity.Mathematics.float2 high)
        {
            renderer?.SeasonsPatched(low, high);
            foreach ((ulong id, EdgeObject item) in edgeObjects)
            {
                if (item.Origin.x < low.x || item.Origin.x > high.x || item.Origin.z < low.y || item.Origin.z > high.y) continue;
                edgeReseason.Add(id);
                edgeRetry = true;
            }
            if (decals == null || staticGeometry == null) return;
            int mapDecalSeason = C3ObjectSeasons.Decal(mapSeason);
            List<int> changed = decals.Reseason(position => DecalSeasonAt(heightmap, mapDecalSeason, position.x, position.z),
                low, high);
            if (changed.Count != 0) staticGeometry.PatchDecals(decals, changed);
        }

        // The map's terrain vertices whose stamps the edge world leaves out
        // with their objects (C3EdgeWorldScenery), as the map stands now.
        public bool[] EdgeStampedVertices(C3Heightmap heightmap)
        {
            SeedEdgeObjects();
            return C3EdgeWorld.C3EdgeWorldScenery.StampedVertices(catalog!.Scenery, edgeStamps.Values, heightmap);
        }

        // The map's scenery copied past its edge, drawn with its own templates.
        // Edits reach it through Refresh; a changed mine or stamp asks for a
        // new skirt, as a terrain edit does.
        public void AttachEdgeScenery(C3EdgeWorld.C3EdgeWorldInstance edge, Action stampsChanged)
        {
            SeedEdgeObjects();
            var scenery = new C3EdgeWorld.C3EdgeWorldScenery(edge.Shape);
            foreach ((ulong id, EdgeObject item) in edgeObjects)
                if (scenery.Near(item.Origin.x, item.Origin.z)) scenery.Set(id, item.Template, item.Origin, item.Yaw);
            edge.Scenery = scenery;
            edge.Refresh = () => RefreshEdgeScenery(scenery, stampsChanged);
            precipitation?.Follow(edge.Shape);
            Debug.Log($"Placed {scenery.Count} edge world scenery copies");
        }

        private readonly struct EdgeObject
        {
            public readonly C3ReplicaRenderTemplate Template;
            public readonly Vector3 Origin;
            public readonly float Yaw;

            public EdgeObject(C3ReplicaRenderTemplate template, Vector3 origin, float yaw)
            {
                Template = template;
                Origin = origin;
                Yaw = yaw;
            }
        }

        // The scenery and stamps the edge world follows, by entity: the map's
        // own objects until the replica says otherwise.
        private readonly Dictionary<ulong, EdgeObject> edgeObjects = new();
        private readonly Dictionary<ulong, (C3ReplicaRenderTemplate Template, Matrix4x4 Root)> edgeStamps = new();
        private readonly HashSet<ulong> edgeSeen = new();
        // Objects near a side the edge world leaves out, where they stood:
        // they resolve once, not on every scan.
        private readonly Dictionary<ulong, (Vector3 Origin, float Yaw)> edgeIgnored = new();
        // The last compare's objects and poses: a scan over the same ones
        // changes nothing, however the chunks around them changed.
        private Unity.Collections.NativeParallelHashMap<ulong, Unity.Transforms.LocalTransform> edgeLast;
        private readonly List<ulong> edgeGone = new();
        private bool edgeSeeded;
        private EntityQuery edgeQuery;
        private int edgeOrder = -1;
        private float edgeEditedAt = float.NegativeInfinity;
        private float edgeScannedAt;
        private bool edgeRetry;
        // Copies whose object's ground changed season: each takes the
        // object's template again once its new season's is prepared.
        private readonly HashSet<ulong> edgeReseason = new();
        private bool edgeReseasonWaiting;

        private void SeedEdgeObjects()
        {
            if (edgeSeeded) return;
            if (catalog == null) throw new ObjectDisposedException(nameof(C3EntitiesGraphicsWorldPresentation));
            edgeSeeded = true;
            foreach ((ulong id, C3ReplicaRenderTemplate template) in catalog.InitialTemplatesById)
            {
                Matrix4x4 root = template.Instance.RootMatrix;
                if (C3EdgeWorld.C3EdgeWorldScenery.Stamps(catalog!.Scenery, template)) edgeStamps[id] = (template, root);
                else if (C3EdgeWorld.C3EdgeWorldScenery.Copied(catalog!.Scenery, template, fromMap: true))
                    edgeObjects[id] = new EdgeObject(template, root.GetColumn(3), root.rotation.eulerAngles.y);
            }
            if (client != null) client.Editing.ObjectsEdited += OnObjectsEdited;
        }

        private void OnObjectsEdited(C3ObjectEditReply reply) => edgeEditedAt = Time.realtimeSinceStartup;

        // Compares the replica's scenery near the sides and its mines with what
        // the edge world copies, when objects came or went, or in Edit for a
        // while after an edit (moves keep their entities).
        private void RefreshEdgeScenery(C3EdgeWorld.C3EdgeWorldScenery scenery, Action stampsChanged)
        {
            if (client?.World is not { IsCreated: true } world || catalog == null ||
                client.Bootstrap is not C3ReplicaBootstrap bootstrap ||
                world.GetExistingSystemManaged<C3Replication.C3ClientReplicationReceiveSystem>()?.IsReady != true) return;
            EntityManager entities = world.EntityManager;
            // Scenery's own order: units spawning and dying in a fight change
            // every identity's each frame, which would rescan the whole world.
            int order = entities.GetComponentOrderVersion<C3Objects.C3Environment>();
            float now = Time.realtimeSinceStartup;
            bool editing = client.IsEditorMode && now - edgeEditedAt < 3f && now - edgeScannedAt > .25f;
            // Copies waiting for their new season look again at the editing pace, not every frame.
            bool reseasoning = edgeReseasonWaiting && now - edgeScannedAt > .25f;
            if (order == edgeOrder && !edgeRetry && !editing && !reseasoning) return;
            edgeOrder = order;
            edgeScannedAt = now;
            bool retry = edgeRetry || reseasoning;
            if (edgeQuery == default)
                edgeQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Objects.C3Environment>(),
                    ComponentType.ReadOnly<WorldEntityIdentity>(),
                    ComponentType.ReadOnly<WorldEntityType>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(),
                    ComponentType.ReadOnly<WorldContentReference>());
            edgeQuery.CompleteDependency();
            bool compared = edgeLast.IsCreated;
            if (!compared)
                edgeLast = new Unity.Collections.NativeParallelHashMap<ulong, Unity.Transforms.LocalTransform>(
                    1024, Unity.Collections.Allocator.Persistent);
            using var near = new Unity.Collections.NativeList<EdgeCandidate>(Unity.Collections.Allocator.TempJob);
            using var matched = new Unity.Collections.NativeReference<int>(Unity.Collections.Allocator.TempJob);
            new CollectEdgeCandidatesJob
            {
                Last = edgeLast,
                Matched = matched,
                Entities = entities.GetEntityTypeHandle(),
                Identities = entities.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Types = entities.GetComponentTypeHandle<WorldEntityType>(true),
                Poses = entities.GetComponentTypeHandle<Unity.Transforms.LocalTransform>(true),
                Deposits = entities.GetComponentTypeHandle<C3Gameplay.C3ResourceDeposit>(true),
                Inner = scenery.Inner,
                Candidates = near
            }.Run(edgeQuery);
            if (compared && !retry && !editing && matched.Value == near.Length && near.Length == edgeLast.Count()) return;
            edgeRetry = false;
            edgeReseasonWaiting = false;
            edgeLast.Clear();
            foreach (EdgeCandidate candidate in near) edgeLast[candidate.Id] = candidate.Pose;
            edgeSeen.Clear();
            bool stamps = false;
            foreach (EdgeCandidate candidate in near)
            {
                Vector3 origin = candidate.Pose.Position;
                ulong id = candidate.Id;
                edgeSeen.Add(id);
                Quaternion rotation = candidate.Pose.Rotation;
                float yaw = rotation.eulerAngles.y;
                if (edgeStamps.TryGetValue(id, out var stamp) ? Same(stamp.Root.GetColumn(3), yaw, ignoreYaw: true)
                    : edgeObjects.TryGetValue(id, out EdgeObject known) ? Same(known.Origin, known.Yaw) && !edgeReseason.Contains(id)
                    : edgeIgnored.TryGetValue(id, out var ignored) && Same(ignored.Origin, ignored.Yaw)) continue;
                // The map's player-owned records stay out, as at load.
                if (catalog.InitialTemplatesById.TryGetValue(id, out var initial) &&
                    C3MinimapTerrainCapture.NamesNonEnvironmentPlayer(initial.Instance.Record)) continue;
                // A copy to reseason waits for the map's object to take its
                // season: resolving it sooner would take it off the renderer's
                // list of objects to draw again.
                if (edgeReseason.Contains(id) && catalog.Provisional.Contains(candidate.Entity))
                {
                    edgeReseasonWaiting = true;
                    continue;
                }
                C3ReplicaRenderTemplate? template = catalog.Resolve(entities, candidate.Entity, bootstrap);
                if (template == null)
                {
                    edgeRetry = true;
                    continue;
                }
                edgeReseason.Remove(id);
                if (C3EdgeWorld.C3EdgeWorldScenery.Stamps(catalog!.Scenery, template))
                {
                    edgeStamps[id] = (template, Matrix4x4.TRS(origin, rotation, Vector3.one));
                    stamps = true;
                }
                else if (C3EdgeWorld.C3EdgeWorldScenery.Copied(catalog!.Scenery, template, fromMap: false))
                {
                    edgeObjects[id] = new EdgeObject(template, origin, yaw);
                    scenery.Set(id, template, origin, yaw);
                }
                else edgeIgnored[id] = (origin, yaw);

                // A stamp's footprint barely turns with it; the skirt rebuilds only for moves.
                bool Same(Vector3 at, float facing, bool ignoreYaw = false) =>
                    Mathf.Abs(at.x - origin.x) < .05f && Mathf.Abs(at.z - origin.z) < .05f &&
                    (ignoreYaw || Mathf.Abs(Mathf.DeltaAngle(facing, yaw)) < .5f);
            }

            edgeGone.Clear();
            foreach ((ulong id, EdgeObject item) in edgeObjects)
                if (!edgeSeen.Contains(id) && scenery.Near(item.Origin.x, item.Origin.z)) edgeGone.Add(id);
            foreach (ulong id in edgeGone)
            {
                edgeObjects.Remove(id);
                edgeReseason.Remove(id);
                scenery.Remove(id);
            }
            edgeGone.Clear();
            foreach ((ulong id, var stamp) in edgeStamps)
                if (!edgeSeen.Contains(id) && C3EdgeWorld.C3EdgeWorldScenery.Mine(catalog!.Scenery, stamp.Template))
                    edgeGone.Add(id);
            foreach (ulong id in edgeGone) edgeStamps.Remove(id);
            if (stamps || edgeGone.Count != 0) stampsChanged();
            edgeGone.Clear();
            foreach (ulong id in edgeIgnored.Keys)
                if (!edgeSeen.Contains(id)) edgeGone.Add(id);
            foreach (ulong id in edgeGone) edgeIgnored.Remove(id);
        }

        private struct EdgeCandidate
        {
            public Entity Entity;
            public ulong Id;
            public Unity.Transforms.LocalTransform Pose;
        }

        // The environment objects near a side, and every mine: the skirt
        // mirrors the whole map. In the query's order.
        [Unity.Burst.BurstCompile]
        private struct CollectEdgeCandidatesJob : IJobChunk
        {
            [Unity.Collections.ReadOnly] public EntityTypeHandle Entities;
            [Unity.Collections.ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [Unity.Collections.ReadOnly] public ComponentTypeHandle<WorldEntityType> Types;
            [Unity.Collections.ReadOnly] public ComponentTypeHandle<Unity.Transforms.LocalTransform> Poses;
            [Unity.Collections.ReadOnly] public ComponentTypeHandle<C3Gameplay.C3ResourceDeposit> Deposits;
            public Vector2 Inner;
            [Unity.Collections.ReadOnly] public Unity.Collections.NativeParallelHashMap<ulong, Unity.Transforms.LocalTransform> Last;
            // The candidates standing as they did at the last compare.
            public Unity.Collections.NativeReference<int> Matched;
            public Unity.Collections.NativeList<EdgeCandidate> Candidates;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var identities = chunk.GetNativeArray(ref Identities);
                var types = chunk.GetNativeArray(ref Types);
                var poses = chunk.GetNativeArray(ref Poses);
                bool mine = chunk.Has(ref Deposits);
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (types[index].Kind != WorldObjectKind.Environment) continue;
                    Vector3 origin = poses[index].Position;
                    if (!mine && !C3EdgeWorld.C3EdgeWorldScenery.Near(origin.x, origin.z, Inner)) continue;
                    ulong id = identities[index].Id.Value;
                    if (Last.TryGetValue(id, out Unity.Transforms.LocalTransform last) &&
                        Unity.Mathematics.math.all(last.Position == poses[index].Position) &&
                        last.Rotation.Equals(poses[index].Rotation))
                        Matched.Value++;
                    Candidates.Add(new EdgeCandidate { Entity = entities[index], Id = id, Pose = poses[index] });
                }
            }
        }

        public void Dispose()
        {
            if (edgeSeeded && client != null) client.Editing.ObjectsEdited -= OnObjectsEdited;
            if (edgeLast.IsCreated) edgeLast.Dispose();
            commands?.Shutdown();
            commands = null;
            staticGeometry?.Dispose();
            staticGeometry = null;
            if (client?.World != null && client.World.IsCreated)
            {
                if (depositTerrain != null) client.World.DestroySystemManaged(depositTerrain);
                renderer?.SetPresentationActive(false);
                renderer?.DestroyPresentationEntities();
                combat?.DestroyPresentation();
                if (audio != null)
                {
                    client.World.DestroySystemManaged(audio);
                }

                if (animationCallbacks != null)
                {
                    client.World.DestroySystemManaged(animationCallbacks);
                }

                if (buildingHealthBars != null) client.World.DestroySystemManaged(buildingHealthBars);
                if (buildingEffects != null)
                {
                    client.World.DestroySystemManaged(buildingEffects);
                }
                if (buildingDeathEffects != null)
                {
                    client.World.DestroySystemManaged(buildingDeathEffects);
                }
                if (peaceBorders != null) client.World.DestroySystemManaged(peaceBorders);
                if (environment != null)
                {
                    client.Editing.Changed -= environment.Apply;
                    client.Editing.SkyForgotten -= environment.ForgetHour;
                    client.World.DestroySystemManaged(environment);
                }

                if (selectionUi != null)
                {
                    client.World.DestroySystemManaged(selectionUi);
                }

                if (selection != null)
                {
                    client.World.DestroySystemManaged(selection);
                }

                if (fog != null)
                {
                    client.World.DestroySystemManaged(fog);
                }

                if (balloons != null)
                {
                    client.World.DestroySystemManaged(balloons);
                }

                if (resourceIcons != null)
                {
                    client.World.DestroySystemManaged(resourceIcons);
                }

                if (contactShadows != null)
                {
                    client.World.DestroySystemManaged(contactShadows);
                }

                if (binding != null)
                {
                    client.World.DestroySystemManaged(binding);
                }

                if (renderer != null)
                {
                    client.World.DestroySystemManaged(renderer);
                }

                if (wakes != null) client.World.DestroySystemManaged(wakes);
                if (combat != null)
                {
                    client.World.DestroySystemManaged(combat);
                }
            }

            selectionUi = null;
            selection = null;
            fog = null;
            balloons = null;
            resourceIcons = null;
            contactShadows = null;
            binding = null;
            renderer = null;
            animationCallbacks = null;
            combat = null;
            wakes = null;
            audio = null;
            buildingEffects = null;
            buildingHealthBars = null;
            buildingDeathEffects = null;
            peaceBorders = null;
            environment = null;
            catalog?.Dispose();
            catalog = null;
            client = null;
        }

    }
}
