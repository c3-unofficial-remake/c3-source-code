// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Decals;
using C3Lobby;
using C3EdgeWorld;
using C3LensFlares;
using C3MapGenerator;
using C3Navigation;
using C3Objects;
using C3Presentation;
using C3Rendering;
using C3Replication;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Screens.UnitControl;
using C3Water;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.Mathematics;
using UnityEngine.UIElements;

namespace C3World
{
    public enum C3PresentationState : byte
    {
        Prepared,
        Active,
        Disposed
    }

    public sealed class C3PresentationAttachment : IAsyncDisposable
    {
        private string? gameRoot;
        private string? mapPath;
        private GameObject? root;
        private C3MapSceneInstance? mapScene;
        private C3GeneratedMapPresentationInstance? generatedMap;
        private C3GeneratedWorldSource? generatedSource;
        private C3RenderPipelineInstance? rendering;
        private C3LensFlareInstance? lensFlare;
        private C3TerrainInstance? terrain;
        private C3DecalInstance? decals;
        private C3WaterInstance? water;
        private C3EdgeWorldInstance? edgeWorld;
        private readonly CancellationTokenSource edgeLifetime = new();
        private Task? edgeUpdate;
        private C3EdgeWorldInstance? pendingEdge;
        private int edgeRevision;
        private float edgeEditedAt;
        internal bool EdgeIsBuilding { get; private set; }
        internal Task? EdgeUpdate => edgeUpdate;
        internal C3EdgeWorldInstance? EdgeWorld => edgeWorld;
        // The surface this match's shaders read (its water's).
        internal C3TerrainSurface? TerrainSurface => water?.Surface;
        internal IReadOnlyList<Mesh> WaterReflectionSurfaces => water == null ? Array.Empty<Mesh>() : ReflectionSurfaces(water);
        // The map's water with the edge world's, one list so the reflection
        // keeps its mask while the edge world shows.
        private IReadOnlyList<Mesh>? edgeReflectionSurfaces;
        private C3EntitiesGraphicsWorldPresentation? worldPresentation;
        private UnitControlView? unitControl;
        private C3MatchNotices? matchNotices;
        private C3MinimapPresentation? minimap;
        private C3MissionBlueprint? mission;
        private C3MissionPresentation? missionPresentation;
        private C3TerrainPatchPresentation? terrainPatches;
        private Camera? targetCamera;
        private C3TerrainCameraController? cameraController;
        private C3TerrainCameraController? hudCameraController;
        private Func<Vector2, bool>? previousCameraInputBlocker;
        private Func<bool>? previousCameraKeyboardBlocker;
        private Vector3 previousCameraPosition;
        private Quaternion previousCameraRotation;
        private bool previousOrthographic;
        private float previousFieldOfView;
        private float previousOrthographicSize;
        private float previousNearClipPlane;
        private float previousFarClipPlane;
        private bool previousFocalProjectionEnabled;
        private float previousProjectionFocalLength;
        private float previousProjectionDepthOfView;
        private bool cameraStateCaptured;
        private bool cameraApplied;
        private bool waitForGpuUploads;
        private readonly C3ClientSession client;
        private readonly C3Process process;
        // The session whose interface the HUD joins; none outside one.
        private readonly C3Session? session;
        internal C3UI.C3SessionUi? Ui => session?.Ui;
        // The session's text; outside one, its own, which goes with it.
        private readonly C3UI.Localization.C3UiText text;
        private readonly C3UI.Localization.C3UiText? ownText;

        private C3PresentationAttachment(C3Process process, C3Session? session, C3ClientSession client,
            C3UI.Localization.C3UiText text, C3UI.Localization.C3UiText? ownText)
        {
            this.process = process;
            this.session = session;
            this.text = text;
            this.ownText = ownText;
            this.client = client;
        }

        public C3PresentationState State { get; private set; } =
            C3PresentationState.Prepared;

        // The match's HUD. It lives on a hide-flagged generated object, which
        // FindFirstObjectByType never returns.
        public UnitControlView? UnitControl => unitControl;
        internal C3MatchNotices? Notices => matchNotices;
        internal C3MissionPresentation? Mission => missionPresentation;
        // What turns the player's pointer and keys into orders, while presented.
        internal C3FormationCommandController? Orders => worldPresentation?.Orders;

        // What a script runtime reaches of this presentation, once it is active.
        internal C3Scripting.C3ClientView? ScriptView { get; private set; }
        internal C3TerrainInstance? Terrain => terrain;

        // The rules the match started with and the presets that name them,
        // which the game menu shows.
        public C3World.C3MatchRules? StartRules { get; private set; }
        public C3World.C3MatchPresets? Presets { get; private set; }
        // The map it was played on, which the game menu shows over the rules.
        public C3UI.Screens.Menu.C3MatchMapView? Map { get; private set; }

        // A generated match's settings come with its world: the setup the
        // room generated it from, or the setup list its world file keeps.
        // The lobby's presets name them; the match's bring no generators.
        private static Task<C3UI.Screens.Menu.C3MatchMapView> MapOfAsync(C3Process process, C3GeneratedWorldSource source,
            WorldBootstrap bootstrap, CancellationToken cancellation) =>
            GeneratedMapAsync(process, Path.GetFileNameWithoutExtension(source.Generated.MaskName),
                source.Setup?.Map ?? source.Generated.Parameters, Seasons(bootstrap, source.Generated.Season), bootstrap.StartRules, cancellation);

        private static async Task<C3UI.Screens.Menu.C3MatchMapView> MapOfAsync(C3Process process, C3MatchWorldSource source,
            WorldBootstrap bootstrap, CancellationToken cancellation) =>
            source.Setup.Length != 0
                ? await GeneratedMapAsync(process, source.Name, C3MatchSetup.FromArguments(source.Setup).Map,
                    Seasons(bootstrap, source.World.Scene.Season), bootstrap.StartRules, cancellation)
                : new(C3UI.Screens.Menu.C3MissionFiles.MissionOrBattleName(
                    source.GameRoot, process.Settings.Current.Locale, source.Name) ?? source.Name,
                    null, new[] { source.World.Scene.Season });

        // The choices' labels come from the addons the match's generator
        // came with: a Workshop mod's own text the base game lacks.
        internal static C3UI.Screens.Menu.C3MatchMapView GeneratedMap(C3Process process, string name, MapParameters parameters,
            IReadOnlyList<int> seasons, C3MatchRules rules) =>
            GeneratedMapAsync(process, name, parameters, seasons, rules, CancellationToken.None).GetAwaiter().GetResult();

        private static async Task<C3UI.Screens.Menu.C3MatchMapView> GeneratedMapAsync(C3Process process, string name,
            MapParameters parameters, IReadOnlyList<int> seasons, C3MatchRules rules, CancellationToken cancellation)
        {
            var readLabels = C3RoomOptions.LabelReader(process.Install, rules, cancellation);
            C3MatchPresets presets = await C3WorldCatalogLoader.SummaryPresetsAsync(process.Install, rules,
                cancellationToken: cancellation).ConfigureAwait(false);
            var labels = await readLabels().ConfigureAwait(false);
            C3LobbyMap map = C3RoomOptions.Fit(presets, C3LobbyMap.FromMap(C3MapSettings.ToMap(parameters)));
            C3RoomOptions options = C3RoomOptions.Build(presets, map, continuing: true).WithLabels(labels);
            return new(name, parameters, seasons, presets, options.Labels);
        }


        // A mixed map gives every cell a season of its own: the seasons its
        // cells show, in order. Any other map shows its own, the cells the
        // editor's brush painted aside.
        private static IReadOnlyList<int> Seasons(WorldBootstrap bootstrap, int season)
        {
            WorldTerrainBlueprint terrain = bootstrap.Blueprint.Terrain;
            var shown = new SortedSet<int>();
            for (int x = 0; x < terrain.Width; x++)
            for (int y = 0; y < terrain.Height; y++)
            {
                C3CellSeason cell = terrain.GetCell(x, y).Season;
                if (cell == C3CellSeason.Map) return new[] { season };
                shown.Add((int)cell - 1);
            }
            return shown.Count != 0 ? new List<int>(shown) : new[] { season };
        }

        internal void ResetGameplayControls() => worldPresentation?.ResetGameplayControls();

        internal void SetEditorReplayPlayers(IReadOnlyList<C3MatchFilePlayer>? players) => minimap?.SetEditorReplayPlayers(players);

        internal event Action? TimelineRestarted;

        private void ResetTimeline()
        {
            worldPresentation?.ResetTimeline();
            matchNotices?.ResetTimeline();
            unitControl?.ResetTimeline();
            minimap?.ResetTimeline();
            TimelineRestarted?.Invoke();
        }


        internal static async ValueTask<C3PresentationAttachment> PrepareAsync(
            C3Process process,
            C3GeneratedWorldSource source,
            C3PresentationBuildInput input)
        {
            return await PrepareAsync(
                process,
                source.GameRoot,
                input,
                await MapOfAsync(process, source, input.Bootstrap, input.CancellationToken),
                (attachment, objectCatalog) =>
                    attachment.BuildGeneratedAsync(
                        source,
                        input,
                        objectCatalog));
        }

        internal static async ValueTask<C3PresentationAttachment> PrepareAsync(
            C3Process process,
            C3MatchWorldSource source,
            C3PresentationBuildInput input)
        {
            return await PrepareAsync(
                process,
                source.GameRoot,
                input,
                await MapOfAsync(process, source, input.Bootstrap, input.CancellationToken),
                (attachment, objectCatalog) =>
                    attachment.BuildMatchWorldAsync(
                        source,
                        input,
                        objectCatalog));
        }

        // A room's world: generated from its setup, or the save it continues.
        internal static ValueTask<C3PresentationAttachment> PrepareAsync(
            C3Process process,
            IWorldSource source,
            C3PresentationBuildInput input) => source switch
        {
            C3GeneratedWorldSource generated => PrepareAsync(process, generated, input),
            C3MatchWorldSource match => PrepareAsync(process, match, input),
            _ => throw new ArgumentException($"A match has no presentation for {source.GetType().Name}.", nameof(source))
        };

        internal bool PrepareInitialReplicas(double maximumMilliseconds)
        {
            if (worldPresentation == null)
            {
                throw new ObjectDisposedException(nameof(C3PresentationAttachment));
            }

            return worldPresentation.PrepareInitialReplicas(maximumMilliseconds);
        }

        // The first presentation passes run behind the loading screen, the
        // world updating between them so the server's ticks never pile up.
        internal async ValueTask PrepareFirstFramesAsync(Action update, C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            C3EntitiesGraphicsWorldPresentation worldPresentation = this.worldPresentation ??
                throw new ObjectDisposedException(nameof(C3PresentationAttachment));
            using (C3LoadProfiler.Measure(budget.Progress, "presentation/first frames"))
            {
                for (int pass = 0; pass < FirstFramePasses; pass++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    update();
                    worldPresentation.UpdatePrepared();
                    await budget.YieldAsync(cancellationToken);
                }
            }
        }

        // The first pass does the work; the second settles what it started.
        private const int FirstFramePasses = 2;

        internal async ValueTask WaitForInitialGpuUploadsAsync(
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            if (waitForGpuUploads)
            {
                using (C3LoadProfiler.Measure(budget.Progress, "presentation/GPU uploads"))
                {
                    await WaitForGpuUploadsAsync(budget, cancellationToken);
                }
            }
        }

        internal void Activate()
        {
            if (State != C3PresentationState.Prepared)
            {
                throw new InvalidOperationException(
                    $"Cannot activate presentation in state {State}.");
            }

            GameObject? rootObject = this.root;
            if (rootObject == null)
            {
                throw new InvalidOperationException(
                    "The presentation has no root object.");
            }

            GameObject root = rootObject;
            C3RenderPipelineInstance rendering = this.rendering ??
                throw new InvalidOperationException(
                    "The presentation has no render pipeline.");
            C3EntitiesGraphicsWorldPresentation worldPresentation =
                this.worldPresentation ?? throw new InvalidOperationException(
                    "The presentation has no world presentation.");
            C3LensFlareInstance lensFlare = this.lensFlare ??
                throw new InvalidOperationException(
                    "The presentation has no lens flare.");

            if (mapScene != null)
            {
                mapScene.ApplyMainCamera();
            }
            else
            {
                ApplyGeneratedCamera();
            }

            if (targetCamera != null && client.Players.InitialCamera is { } camera) ApplyPlayerCamera(targetCamera, camera);
            if (client.Players.InitialView is { } view)
            {
                C3SelectionUiSystem? selectionUi = client.World.GetExistingSystemManaged<C3SelectionUiSystem>();
                if (view.Has(C3PlayerViewFields.Market)) selectionUi?.RestoreMarket(view.Market);
                C3RecordedPlayerView restored = new();
                restored.Apply(view);
                if (restored.FormationChoice is { } formation) selectionUi?.RestoreFormation(formation);
                if (view.Has(C3PlayerViewFields.Plans)) selectionUi?.RestorePlans(restored.Plans);
                client.World.GetExistingSystemManaged<C3SelectionSystem>()?.Restore(restored.Selection, restored.ControlGroups);
            }

            if (terrain != null) rendering.SetShadowGround(terrain.Heightmap.MinHeight);
            rendering.Apply();
            worldPresentation.Activate(rendering, lensFlare);
            // The HUD reads the match's interface data from its first frame,
            // never the menu's, whose addons may need a load of their own.
            if (C3WorldCatalogAccess.TryGet(client.World.EntityManager, out C3WorldCatalogs? catalogs))
                text.UseContent(((C3ObjectCatalog)catalogs.Objects).Assets.Addons);
            root.SetActive(true);
            worldPresentation.WarmInitialBuilderPanel();
            if (gameRoot != null)
            {
                GameObject missionObject = new("[C3 Mission Presentation]");
                missionObject.transform.SetParent(root.transform, false);
                C3GeneratedObject.Mark(missionObject);
                missionPresentation = missionObject.AddComponent<C3MissionPresentation>();
                missionPresentation.Initialize(process, client, terrain, unitControl, minimap, hudCameraController,
                    gameRoot, worldPresentation.VisualResolver, worldPresentation.Pointer, matchNotices, mission);
            }
            ScriptView = new C3Scripting.C3ClientView
            {
                Rig = () => hudCameraController != null ? hudCameraController : cameraController, Hud = () => unitControl, Orders = () => worldPresentation?.Orders,
                Spectator = () => UnityEngine.Object.FindFirstObjectByType<C3UIHost>(FindObjectsInactive.Include)?.SpectatorControls,
                Screen = () => (hudCameraController != null ? hudCameraController : cameraController) is { } rig ? rig.GetComponent<Camera>() : null
            };
            client.Scripts = C3Scripting.C3ClientScripts.Create(process, client, ScriptView);
            State = C3PresentationState.Active;
        }

        public ValueTask DisposeAsync()
        {
            if (State == C3PresentationState.Disposed)
            {
                return default;
            }

            State = C3PresentationState.Disposed;
            if (client.State != WorldSessionState.Disposed)
                client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().TimelineRestarted -= ResetTimeline;

            try
            {
                client.Scripts?.Dispose();
                client.Scripts = null;
                edgeLifetime.Cancel();
                pendingEdge?.Destroy();
                pendingEdge = null;
                DisposePresentation();
            }
            finally
            {
                State = C3PresentationState.Disposed;
                edgeLifetime.Dispose();
                ownText?.Dispose();
            }
            return default;
        }

        private static async ValueTask ThrowAfterTeardownAsync(
            C3PresentationAttachment attachment,
            Exception buildFailure)
        {
            try
            {
                await attachment.DisposeAsync();
            }
            catch (Exception teardownFailure)
            {
                throw new AggregateException(
                    "Map presentation build and teardown both failed.",
                    buildFailure,
                    teardownFailure);
            }
        }

        private static async ValueTask<C3PresentationAttachment> PrepareAsync(
            C3Process process,
            string gameRoot,
            C3PresentationBuildInput input,
            C3UI.Screens.Menu.C3MatchMapView map,
            Func<
                C3PresentationAttachment,
                C3ObjectCatalog,
                ValueTask> build)
        {
            C3UI.Localization.C3UiText? ownText = input.Session == null ? C3UI.Localization.C3UiText.Create(process) : null;
            C3PresentationAttachment attachment = new(process, input.Session, input.Client,
                input.Session?.Text ?? ownText!, ownText)
            {
                StartRules = input.Bootstrap.StartRules,
                Presets = input.Bootstrap.Catalogs.Presets,
                Map = map,
                mission = input.Bootstrap.Mission
            };
            input.Client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>().TimelineRestarted +=
                attachment.ResetTimeline;
            input.Client.Editing.StateChanged += attachment.OnCameraRulesChanged;
            try
            {
                C3ObjectCatalog objectCatalog = input.Bootstrap.Catalogs
                    .Objects as C3ObjectCatalog ??
                    throw new InvalidDataException(
                        "Presentation requires the world object catalog.");
                input.CancellationToken.ThrowIfCancellationRequested();
                await build(attachment, objectCatalog);
                return attachment;
            }
            catch (Exception buildFailure)
            {
                await ThrowAfterTeardownAsync(attachment, buildFailure);
                throw;
            }
        }


        private async ValueTask BuildGeneratedAsync(
            C3GeneratedWorldSource source,
            C3PresentationBuildInput input,
            C3ObjectCatalog objectCatalog)
        {
            string gameRoot = source.GameRoot;
            string mapPath = source.Generated.MaskName;
            this.gameRoot = gameRoot;
            this.mapPath = mapPath;
            generatedSource = source;
            Camera targetCamera = Camera.main;
            if (targetCamera == null)
            {
                throw new InvalidOperationException(
                    "The scene has no Main Camera for generated map presentation.");
            }

            C3GeneratedMapPresentationInstance generatedMap =
                C3GeneratedMapPresentationBuilder.Build(process,
                gameRoot,
                source.Generated,
                source.ObjectRecords,
                objectCatalog,
                FindShader("C3/Terrain Layers"),
                FindShader("C3/Water"),
                input.Bootstrap.Blueprint.Terrain.WaterSurfaceOffset);
            this.generatedMap = generatedMap;
            root = generatedMap.Root;
            terrain = generatedMap.Terrain;
            water = generatedMap.Water;
            this.targetCamera = targetCamera;
            GameObject? rootObject = root;
            if (rootObject == null)
            {
                throw new InvalidOperationException(
                    "Generated map presentation has no root object.");
            }

            C3TerrainInstance terrainInstance = terrain ?? throw new InvalidOperationException(
                "Generated map presentation has no terrain.");
            C3WaterInstance waterInstance = water ?? throw new InvalidOperationException(
                "Generated map presentation has no water.");
            Light mainLight = C3MapSceneBuilder.BuildLight(
                rootObject.transform,
                source.Environment.MainLight ?? throw new InvalidDataException(
                    "Generated world environment has no main light."),
                0);
            C3RenderPipelineInstance rendering = C3RenderPipelineBuilder.Build(process,
                gameRoot,
                mapPath,
                source.Environment,
                source.RenderSelection,
                targetCamera,
                importedLight: mainLight,
                apply: false);
            this.rendering = rendering;

            lensFlare = C3LensFlareBuilder.Build(
                gameRoot,
                mapPath,
                source.Environment,
                mainLight);
            BuildUnitControl();
            C3FrameBudget budget = C3FrameBudget.ForLoading(input.Session?.Load);
            await BuildWorldPresentationAsync(
                generatedMap.ObjectRecords,
                source.Environment,
                C3ObjectSeasons.OfMap(source.Generated.Season),
                objectCatalog,
                input,
                budget);
            decals = await C3DecalBuilder.BuildAsync(process,
                gameRoot,
                mapPath,
                generatedMap.ObjectRecords,
                source.Generated.DecalSeason,
                terrainInstance.Heightmap,
                FindShader("C3/Decal"),
                budget,
                input.CancellationToken,
                nonEnvironment: NonEnvironment(objectCatalog),
                seasonAt: C3EntitiesGraphicsWorldPresentation.DecalSeasons(terrainInstance.Heightmap,
                    source.Generated.DecalSeason),
                addons: objectCatalog.Assets.Addons);
            await BuildEdgeWorldAsync(terrainInstance, waterInstance, budget, input.CancellationToken);
            BindWaterReflectionPlane(waterInstance, rendering);
            C3EntitiesGraphicsWorldPresentation builtWorldPresentation =
                worldPresentation ?? throw new InvalidOperationException(
                    "World presentation failed to build.");
            builtWorldPresentation.AttachStaticGeometry(
                terrainInstance,
                decals,
                water: waterInstance);
            builtWorldPresentation.AttachEdgeScenery(edgeWorld!, TerrainEdited);
            BuildMinimap(input, terrainInstance, targetCamera, objectCatalog.Assets.Addons);
            C3SeasonLookBlend.Attach(rootObject, terrainInstance.Heightmap, rendering);
            C3GeneratedObject.MarkHierarchy(rootObject);
            waitForGpuUploads = true;
        }

        // A world file: terrain and water from its blueprint,
        // the rest from its scene. A world without a camera block takes the
        // game's default camera and one main light, as a generated map does.
        private async ValueTask BuildMatchWorldAsync(
            C3MatchWorldSource source,
            C3PresentationBuildInput input,
            C3ObjectCatalog objectCatalog)
        {
            string gameRoot = source.GameRoot;
            string mapPath = source.Name;
            this.gameRoot = gameRoot;
            this.mapPath = mapPath;
            C3MatchWorldScene scene = source.World.Scene;
            C3FrameBudget budget = C3FrameBudget.ForLoading(input.Session?.Load);
            Camera mainCamera = Camera.main ?? throw new InvalidOperationException(
                "The scene has no Main Camera for map presentation.");
            targetCamera = mainCamera;
            GameObject root = new($"[C3 Runtime Map] {mapPath}");
            this.root = root;
            root.SetActive(false);
            Light mainLight;
            if (scene.Cameras is { } cameras)
            {
                C3MapSceneInstance mapScene = C3MapSceneBuilder.Build(process, root.transform, mapPath, cameras,
                    scene.Environment, mainCamera, applyTargetCamera: false);
                this.mapScene = mapScene;
                mainLight = mapScene.MainLight;
            }
            else
            {
                mainLight = C3MapSceneBuilder.BuildLight(root.transform,
                    scene.Environment.MainLight ?? throw new InvalidDataException(
                        "The world has no main light."), 0);
            }

            C3RenderPipelineInstance rendering = C3RenderPipelineBuilder.Build(process, gameRoot, mapPath,
                scene.Environment, scene.RenderSelection, mainCamera, importedLight: mainLight, apply: false);
            this.rendering = rendering;
            lensFlare = C3LensFlareBuilder.Build(gameRoot, mapPath, scene.Environment, mainLight);
            await budget.YieldIfExceededAsync(input.CancellationToken);

            WorldTerrainBlueprint blueprint = input.Bootstrap.Blueprint.Terrain;
            C3TerrainMap worldTerrain = TerrainMap(blueprint);
            C3CellSeason season = (C3CellSeason)(scene.Season + 1);
            worldTerrain.Heightmap.MapSeason = season;
            C3TerrainInstance builtTerrain = await C3TerrainBuilder.BuildAsync(process, gameRoot, objectCatalog.Assets.Addons, mapPath,
                worldTerrain, C3TerrainMaterialRegistry.PaletteOf(season),
                FindShader("C3/Terrain Layers"), budget, input.CancellationToken);
            terrain = builtTerrain;
            BuildUnitControl();
            await BuildWorldPresentationAsync(scene.Objects, scene.Environment,
                C3ObjectSeasons.Of(season), objectCatalog, input, budget);
            decals = await C3DecalBuilder.BuildAsync(process, gameRoot, mapPath, scene.Objects, scene.DecalSeason,
                builtTerrain.Heightmap, FindShader("C3/Decal"), budget, input.CancellationToken,
                nonEnvironment: NonEnvironment(objectCatalog),
                seasonAt: C3EntitiesGraphicsWorldPresentation.DecalSeasons(builtTerrain.Heightmap, scene.DecalSeason),
                addons: objectCatalog.Assets.Addons);
            C3WaterInstance builtWater = await C3WaterBuilder.BuildAsync(process, gameRoot, mapPath, WaterMap(blueprint),
                builtTerrain.Heightmap, FindShader("C3/Water"), budget, input.CancellationToken,
                surfaceOffset: blueprint.WaterSurfaceOffset);
            water = builtWater;
            await BuildEdgeWorldAsync(builtTerrain, builtWater, budget, input.CancellationToken);
            BindWaterReflectionPlane(builtWater, rendering);
            C3EntitiesGraphicsWorldPresentation builtWorldPresentation =
                worldPresentation ?? throw new InvalidOperationException(
                    "World presentation failed to build.");
            builtWorldPresentation.AttachStaticGeometry(builtTerrain, decals, builtWater);
            builtWorldPresentation.AttachEdgeScenery(edgeWorld!, TerrainEdited);
            BuildMinimap(input, builtTerrain, mainCamera, objectCatalog.Assets.Addons);
            C3SeasonLookBlend.Attach(root, builtTerrain.Heightmap, rendering);
            C3GeneratedObject.MarkHierarchy(root);
            await budget.YieldIfExceededAsync(input.CancellationToken);
            waitForGpuUploads = true;
        }

        internal static C3TerrainMap TerrainMap(WorldTerrainBlueprint terrain)
        {
            float[] heights = new float[(terrain.Width + 1) * (terrain.Height + 1)];
            for (int x = 0, at = 0; x <= terrain.Width; x++)
            {
                for (int y = 0; y <= terrain.Height; y++, at++) heights[at] = terrain.GetHeight(x, y);
            }

            C3TerrainCell[] cells = new C3TerrainCell[terrain.Width * terrain.Height];
            for (int x = 0, at = 0; x < terrain.Width; x++)
            {
                for (int y = 0; y < terrain.Height; y++, at++)
                {
                    WorldTerrainCell cell = terrain.GetCell(x, y);
                    cells[at] = cell.Terrain();
                }
            }

            int[] tags = new int[terrain.NavigationWidth * terrain.NavigationHeight];
            for (int row = 0, at = 0; row < terrain.NavigationHeight; row++)
            {
                for (int column = 0; column < terrain.NavigationWidth; column++, at++)
                {
                    tags[at] = terrain.GetNavigationTag(column, row);
                }
            }

            C3NavigationGrid grid = new(terrain.NavigationWidth, terrain.NavigationHeight,
                terrain.NavigationCellSize,
                terrain.NavigationRowDirection == WorldNavigationRowDirection.NegativeZ
                    ? C3NavigationGridRowDirection.NegativeZ
                    : C3NavigationGridRowDirection.PositiveZ,
                tags);
            // Presentation never reads the world's own resolution; it only
            // has to be a square.
            int resolution = Mathf.Max(1, Mathf.RoundToInt(1f / terrain.NavigationCellSize));
            return C3TerrainMap.Create(C3Heightmap.Create(terrain.Width, terrain.Height, heights, cells), grid,
                resolution * resolution, terrain.NavigationCellSize);
        }

        // The inverse of the water import in C3MapWorldSource.
        private static C3WaterMap WaterMap(WorldTerrainBlueprint terrain) =>
            new(currentWaterIndex: -1, waterFieldsVersion: 0, WaterFields(terrain.WaterFields));

        internal static List<C3WaterField> WaterFields(IReadOnlyList<WorldWaterField> water)
        {
            List<C3WaterField> fields = new(water.Count);
            for (int index = 0; index < water.Count; index++)
            {
                WorldWaterField field = water[index];
                float4 bounds = field.Bounds;
                fields.Add(new C3WaterField($"water {index}", bounds.w - bounds.y, bounds.z - bounds.x, field.Height,
                    (bounds.x + bounds.z) * 0.5f, -(bounds.y + bounds.w) * 0.5f));
            }
            return fields;
        }

        private async ValueTask BuildWorldPresentationAsync(
            IReadOnlyList<C3MapObjectRecord> objects,
            C3MapEnvironment environment,
            C3ObjectSeason objectSeason,
            C3ObjectCatalog objectCatalog,
            C3PresentationBuildInput input,
            C3FrameBudget budget)
        {
            GameObject? rootObject = this.root;
            if (rootObject == null)
            {
                throw new InvalidOperationException(
                    "The presentation has no root object.");
            }

            GameObject root = rootObject;
            string gameRoot = this.gameRoot ?? throw new InvalidOperationException(
                "The presentation has no game root.");
            string mapPath = this.mapPath ?? throw new InvalidOperationException(
                "The presentation has no map path.");
            C3TerrainInstance terrain = this.terrain ??
                throw new InvalidOperationException(
                    "The presentation has no terrain.");
            UnitControlView? unitControlObject = this.unitControl;
            if (unitControlObject == null)
            {
                throw new InvalidOperationException(
                    "The presentation has no unit control.");
            }

            UnitControlView unitControl = unitControlObject;

            worldPresentation = await C3EntitiesGraphicsWorldPresentation.CreateAsync(
                new C3EntitiesGraphicsWorldPresentationBuildInput(process,
                    root.transform,
                    gameRoot,
                    mapPath,
                    objects,
                    input.Bootstrap,
                    objectCatalog,
                    objectSeason,
                    FindShader("C3/Map Object"),
                    environment,
                    FindShader("C3/Sky"),
                    FindShader("C3/Star"),
                    FindShader("C3/Cloud"),
                    input.Client,
                    terrain,
                    unitControl,
                    matchNotices ?? throw new InvalidOperationException("The presentation has no match notices."),
                    budget,
                    input.CancellationToken));

        }

        private void DisposePresentation()
        {
            client.Editing.StateChanged -= OnCameraRulesChanged;
            if (root != null)
            {
                root.SetActive(false);
            }

            if (hudCameraController != null)
            {
                hudCameraController.IsInputBlocked = previousCameraInputBlocker;
                hudCameraController.IsKeyboardBlocked = previousCameraKeyboardBlocker;
                hudCameraController.Interface = null;
                hudCameraController.Ground = null;
                hudCameraController.FocusBounds = null;
                hudCameraController.Unrestricted = false;
                hudCameraController = null;
                previousCameraInputBlocker = null;
                previousCameraKeyboardBlocker = null;
            }
            matchNotices?.Dispose();
            matchNotices = null;
            missionPresentation?.Dispose();
            missionPresentation = null;
            unitControl?.Dispose();
            terrainPatches?.Dispose();
            terrainPatches = null;
            minimap?.Dispose();
            minimap = null;
            RestoreGeneratedCamera();
            worldPresentation?.Dispose();
            worldPresentation = null;
            if (water != null)
            {
                water.ReflectionChanged -= ApplyWaterReflectionPlane;
            }

            if (edgeWorld != null)
            {
                edgeWorld.VisibilityChanged -= ApplyWaterReflectionPlane;
                edgeWorld.Destroy();
                edgeWorld = null;
                edgeReflectionSurfaces = null;
            }
            if (generatedMap != null)
            {
                DestroyLensFlare();
                DestroyRendering();
                generatedMap.Destroy();
                generatedMap = null;
                generatedSource = null;
                terrain = null;
                water = null;
                root = null;
            }
            else
            {
                DestroyRendering();
                DestroyLensFlare();
                water?.Destroy();
                water = null;
                decals?.Destroy();
                decals = null;
                terrain?.Destroy();
                terrain = null;
                mapScene?.Destroy();
                mapScene = null;
                C3GeneratedObject.Destroy(root);
                root = null;
            }

            targetCamera = null;
            unitControl = null;
        }

        private void DestroyRendering()
        {
            rendering?.Destroy();
            rendering = null;
        }

        private void DestroyLensFlare()
        {
            lensFlare?.Destroy();
            lensFlare = null;
        }

        private void BindWaterReflectionPlane(
            C3WaterInstance waterInstance,
            C3RenderPipelineInstance renderPipeline)
        {
            // The editor can paint water onto a map without any: the plane follows it.
            waterInstance.ReflectionChanged += ApplyWaterReflectionPlane;
            if (edgeWorld != null) edgeWorld.VisibilityChanged += ApplyWaterReflectionPlane;
            if (!waterInstance.HasWater) return;
            renderPipeline.SetWaterReflectionPlane(
                waterInstance.ReflectionHeight,
                waterInstance.ReflectionSampleMargin,
                ReflectionSurfaces(waterInstance));
        }

        private void ApplyWaterReflectionPlane()
        {
            if (water?.HasWater == true && rendering != null)
            {
                rendering.SetWaterReflectionPlane(
                    water.ReflectionHeight,
                    water.ReflectionSampleMargin,
                    ReflectionSurfaces(water));
            }
        }

        private IReadOnlyList<Mesh> ReflectionSurfaces(C3WaterInstance waterInstance)
        {
            if (edgeWorld is not { Visible: true } || edgeWorld.WaterMeshes.Count == 0)
            {
                return waterInstance.Meshes!;
            }

            if (edgeReflectionSurfaces == null)
            {
                List<Mesh> surfaces = new(waterInstance.Meshes!);
                surfaces.AddRange(edgeWorld.WaterMeshes);
                edgeReflectionSurfaces = surfaces;
            }

            return edgeReflectionSurfaces;
        }

        // Client presentation only, from the map as it is: the same map
        // always gives the same edge.
        private async ValueTask BuildEdgeWorldAsync(
            C3TerrainInstance terrainInstance,
            C3WaterInstance waterInstance,
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            GameObject parent = root ?? throw new InvalidOperationException(
                "The presentation has no root object.");
            edgeWorld = await C3EdgeWorldBuilder.BuildAsync(process.Settings,
                parent.transform,
                terrainInstance,
                waterInstance,
                worldPresentation?.EdgeStampedVertices(terrainInstance.Heightmap),
                budget,
                cancellationToken);
        }

        private void TerrainEdited()
        {
            if (State == C3PresentationState.Disposed) return;
            edgeRevision++;
            edgeEditedAt = Time.realtimeSinceStartup;
            if (edgeUpdate == null || edgeUpdate.IsCompleted) edgeUpdate = RebuildEditedEdgeAsync();
        }

        private async Task RebuildEditedEdgeAsync()
        {
            CancellationToken token = edgeLifetime.Token;
            C3EdgeWorldInstance? pending = null;
            try
            {
                while (true)
                {
                    // A held brush produces many patches; rebuild its settled result.
                    while (Time.realtimeSinceStartup - edgeEditedAt < .2f)
                        await Awaitable.NextFrameAsync(token);
                    token.ThrowIfCancellationRequested();
                    int revision = edgeRevision;
                    if (terrain == null || water == null || root == null || worldPresentation == null) return;
                    // Reload/quit disposes synchronously. Keep rebuild suspension on
                    // pure worker data; never yield after creating Unity resources.
                    EdgeIsBuilding = true;
                    pending = await C3EdgeWorldBuilder.BuildAsync(process.Settings, root.transform, terrain, water,
                        worldPresentation.EdgeStampedVertices(terrain.Heightmap), null, token, activate: false,
                        prepared: value => pendingEdge = value);
                    EdgeIsBuilding = false;
                    token.ThrowIfCancellationRequested();
                    if (revision != edgeRevision)
                    {
                        pending.Destroy();
                        pending = null;
                        pendingEdge = null;
                        continue;
                    }
                    worldPresentation.AttachEdgeScenery(pending, TerrainEdited);
                    C3EdgeWorldInstance? previous = edgeWorld;
                    if (previous != null) previous.VisibilityChanged -= ApplyWaterReflectionPlane;
                    edgeWorld = pending;
                    pending = null;
                    pendingEdge = null;
                    edgeReflectionSurfaces = null;
                    edgeWorld.VisibilityChanged += ApplyWaterReflectionPlane;
                    previous?.Destroy();
                    edgeWorld.Activate();
                    ApplyWaterReflectionPlane();
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { Debug.LogException(error); }
            finally
            {
                EdgeIsBuilding = false;
                pending?.Destroy();
                pendingEdge = null;
            }
        }

        private static async ValueTask WaitForGpuUploadsAsync(
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Polling an async-queue fence requires both capabilities.
            if (!SystemInfo.supportsGraphicsFence || !SystemInfo.supportsAsyncCompute)
            {
                return;
            }

            CommandBuffer commands = new()
            {
                name = "C3 Candidate Upload Barrier"
            };
            GraphicsFence fence;
            try
            {
                fence = commands.CreateGraphicsFence(
                    GraphicsFenceType.AsyncQueueSynchronisation,
                    SynchronisationStageFlags.AllGPUOperations);
                Graphics.ExecuteCommandBuffer(commands);
            }
            finally
            {
                commands.Release();
            }

            while (!fence.passed)
            {
                await budget.YieldAsync(cancellationToken);
            }
        }

        // Owned as the world import decides (units and buildings with live
        // gameplay), or named for a player other than env.
        private static Func<C3MapObjectRecord, bool> NonEnvironment(C3ObjectCatalog catalog) =>
            record => C3MinimapTerrainCapture.NamesNonEnvironmentPlayer(record) ||
                record.TryGetKind(out C3MapObjectKind kind) &&
                kind is (C3MapObjectKind.Unit or C3MapObjectKind.Building) &&
                !catalog.IsGameplayStateInactive(kind, record.BaseName);

        private void BuildMinimap(
            C3PresentationBuildInput input,
            C3TerrainInstance terrain,
            Camera camera,
            C3AddonSet addons)
        {
            GameObject parent = root ?? throw new InvalidOperationException(
                "The presentation has no root object.");
            UnitControlView view = unitControl ?? throw new InvalidOperationException(
                "The presentation has no unit control.");
            hudCameraController = camera.GetComponent<C3TerrainCameraController>();
            if (hudCameraController != null)
            {
                previousCameraInputBlocker = hudCameraController.IsInputBlocked;
                hudCameraController.IsInputBlocked = view.IsWorldInputBlocked;
                previousCameraKeyboardBlocker = hudCameraController.IsKeyboardBlocked;
                hudCameraController.IsKeyboardBlocked = () => view.IsKeyboardInputBlocked;
                hudCameraController.Interface = session?.Ui;
                hudCameraController.Ground = new C3GroundProjection(terrain.Heightmap);
                hudCameraController.FocusBounds = new Rect(
                    -terrain.Heightmap.Width * 0.5f, -terrain.Heightmap.Height * 0.5f,
                    terrain.Heightmap.Width, terrain.Heightmap.Height);
                // The free camera may look from anywhere over the edge world.
                hudCameraController.FreeFocusMargin = edgeWorld != null ? C3EdgeWorldBuilder.Reach : 0f;
                hudCameraController.Unrestricted = false;
            }
            minimap = parent.AddComponent<C3MinimapPresentation>();
            C3MinimapState state = minimap.Initialize(process, text, input.Client, terrain, camera,
                input.Bootstrap.Blueprint.Participants,
                gameRoot ?? throw new InvalidOperationException(
                    "The presentation has no game root."), addons);
            state.Winter = terrain.Season == C3TerrainSeason.Winter;
            minimap.Daylight = () => rendering?.Daylight();
            view.ConfigureMinimap(state);
            if (worldPresentation != null)
                terrainPatches = new C3TerrainPatchPresentation(input.Client.World.EntityManager, terrain, worldPresentation,
                    minimap, TerrainEdited, water);
        }

        private void OnCameraRulesChanged()
        {
            C3TerrainCameraController? controller = hudCameraController ?? cameraController;
            if (controller != null && !C3FreeCamera.Allowed(client) && !client.Players.WatchesAsSpectator)
                controller.Unrestricted = false;
        }

        private void BuildUnitControl()
        {
            GameObject? rootObject = this.root;
            if (rootObject == null)
            {
                throw new InvalidOperationException(
                    "The presentation has no root object.");
            }

            GameObject root = rootObject;
            string gameRoot = this.gameRoot ?? throw new InvalidOperationException(
                "The presentation has no game root.");
            ThemeStyleSheet theme =
                Resources.Load<ThemeStyleSheet>("C3RuntimeTheme");
            if (theme == null)
            {
                throw new InvalidDataException(
                    "Required UnitControl presentation assets are unavailable.");
            }

            unitControl = C3UnitControlBuilder.Build(process,
                session,
                text,
                root.transform,
                gameRoot,
                theme);
            matchNotices = new C3MatchNotices(text, process, client, new C3MatchNoticeHud(process, client, unitControl))
            {
                Ui = session?.Ui
            };
            root.AddComponent<C3MatchNoticesRuntime>().Notices = matchNotices;
        }

        // The camera's view as a player's: what a save restores and a map's
        // start view keeps.
        internal static C3PlayerCamera PlayerCamera(Camera camera)
        {
            var controller = camera.GetComponent<C3TerrainCameraController>();
            bool focal = controller != null && controller.FocalProjectionEnabled;
            return new C3PlayerCamera(camera.transform.position, camera.transform.rotation, camera.fieldOfView,
                camera.orthographic, camera.orthographicSize, focal ? controller!.ProjectionFocalLength : 0,
                focal ? controller!.ProjectionDepthOfView : 0, camera.nearClipPlane, camera.farClipPlane);
        }

        internal static void ApplyPlayerCamera(Camera target, C3PlayerCamera camera)
        {
            target.transform.SetPositionAndRotation(camera.Position, camera.Rotation);
            target.orthographic = camera.Orthographic;
            target.fieldOfView = camera.FieldOfView;
            target.orthographicSize = camera.OrthographicSize;
            target.nearClipPlane = camera.NearClipPlane;
            target.farClipPlane = camera.FarClipPlane;
            var controller = target.GetComponent<C3TerrainCameraController>();
            if (controller != null)
            {
                controller.RestoreFocalProjection(camera.FocalLength > 0, camera.FocalLength, camera.DepthOfView);
                controller.SyncTransform();
            }
        }

        private void ApplyGeneratedCamera()
        {
            Camera? targetCamera = this.targetCamera;
            if (targetCamera == null || cameraApplied)
            {
                return;
            }

            C3MapMainCamera main = C3MapCameraReader.ReadDefault(
                gameRoot ?? throw new InvalidOperationException(
                    "The presentation has no game root."));
            Vector3 sourcePosition = main.Target + main.Position;
            Vector3 position = new(
                sourcePosition.x, sourcePosition.y, -sourcePosition.z);
            Vector3 forward = new(
                -main.Position.x, -main.Position.y, main.Position.z);
            Vector3 up = new(main.Up.x, main.Up.y, -main.Up.z);
            CaptureGeneratedCameraState();
            targetCamera.transform.SetPositionAndRotation(
                position, Quaternion.LookRotation(forward, up));
            targetCamera.orthographic = false;
            cameraController = targetCamera.GetComponent<
                C3TerrainCameraController>();
            if (cameraController == null)
            {
                cameraController = targetCamera.gameObject.AddComponent<
                    C3TerrainCameraController>();
            }

            cameraController.Initialize(process);
            cameraController.SetFocalProjection(
                main.FocalLength, main.DepthOfView);
            cameraController.SyncTransform();
            cameraController.CaptureDefaultView();
            cameraApplied = true;
        }

        private void CaptureGeneratedCameraState()
        {
            if (cameraStateCaptured)
            {
                return;
            }

            Camera targetCamera = this.targetCamera ?? throw new InvalidOperationException(
                "The generated world has no target camera.");
            previousCameraPosition = targetCamera.transform.position;
            previousCameraRotation = targetCamera.transform.rotation;
            previousOrthographic = targetCamera.orthographic;
            previousFieldOfView = targetCamera.fieldOfView;
            previousOrthographicSize = targetCamera.orthographicSize;
            previousNearClipPlane = targetCamera.nearClipPlane;
            previousFarClipPlane = targetCamera.farClipPlane;
            C3TerrainCameraController existingController =
                targetCamera.GetComponent<C3TerrainCameraController>();
            if (existingController != null)
            {
                previousFocalProjectionEnabled =
                    existingController.FocalProjectionEnabled;
                previousProjectionFocalLength =
                    existingController.ProjectionFocalLength;
                previousProjectionDepthOfView =
                    existingController.ProjectionDepthOfView;
            }

            cameraStateCaptured = true;
        }

        private void RestoreGeneratedCamera()
        {
            Camera? targetCamera = this.targetCamera;
            if (!cameraApplied || targetCamera == null)
            {
                return;
            }

            targetCamera.transform.SetPositionAndRotation(
                previousCameraPosition,
                previousCameraRotation);
            targetCamera.orthographic = previousOrthographic;
            targetCamera.fieldOfView = previousFieldOfView;
            targetCamera.orthographicSize = previousOrthographicSize;
            targetCamera.nearClipPlane = previousNearClipPlane;
            targetCamera.farClipPlane = previousFarClipPlane;
            C3TerrainCameraController? cameraController = this.cameraController;
            if (cameraController != null)
            {
                cameraController.RestoreFocalProjection(
                    previousFocalProjectionEnabled,
                    previousProjectionFocalLength,
                    previousProjectionDepthOfView);
                cameraController.SyncTransform();
            }

            cameraController = null;
            cameraStateCaptured = false;
            cameraApplied = false;
        }

        private static Shader FindShader(string name)
        {
            Shader shader = Shader.Find(name);
            return shader != null
                ? shader
                : throw new InvalidOperationException(
                    $"Shader {name} is not available.");
        }
    }
}
