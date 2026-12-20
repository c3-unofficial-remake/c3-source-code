// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI.Assets;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Jobs;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    public sealed class C3MinimapPresentation : MonoBehaviour, IDisposable
    {
        // The original's alarm expires at time+10 and toggles twice per
        // 0.4-second cycle. These are script-local literals.
        private const float AlarmSeconds = 10f;
        private const float AlarmBlinkSeconds = 0.4f / 2;
        private C3InterfaceAssetCatalog? interfaceAssets;
        // The match's addons, whose interface assets the minimap draws.
        private C3Runtime.C3AddonSet? addons;
        private string? gameRoot;
        private NativeList<C3MinimapObject> borderMarkers;
        private NativeList<C3MinimapObject> markers;
        private NativeList<C3MinimapObject> alarmMarkers;
        private readonly List<(Vector2 Position, float Raised)> alarms = new();
        private readonly List<C3MissionMarkerView> missionMarkers = new();
        private IReadOnlyDictionary<uint, string>? missionSideNames;
        private readonly Vector2[] cameraFrame = new Vector2[4];
        private NativeParallelHashMap<uint, int> participantColors;
        private World? world;
        private C3ClientSession? client;
        private IReadOnlyList<WorldParticipant> participants = Array.Empty<WorldParticipant>();
        private IReadOnlyList<WorldParticipant>? replayCountries;
        private EntityQuery entities;
        private C3Heightmap? heightmap;
        private float mapSize;
        private Camera? mapCamera;
        private C3MinimapState? state;
        private C3MinimapDeposits? deposits;
        internal C3MinimapState? State => state;
        // As in the original, the image is the map as loaded: gathering,
        // fields and construction never redraw it. Units and buildings are
        // live markers.
        private static readonly ProfilerMarker CaptureMarker = new("C3.Minimap.CaptureTerrain");
        private RenderTexture? terrainTarget;
        private Coroutine? capture;
        private bool dirty = true;
        // A failed capture retries once, after a short wait.
        private const float RetrySeconds = 2f;
        private bool retried;
        private float retryAt;
        private (C3TextureFiltering, C3TextureQuality, C3ShaderQuality, bool, C3LightingStyle, bool) capturedSettings;
        private float nextRefresh;
        private C3ClientFogSystem? fog;
        private Texture2D? fogOverlay;
        private C3PlayerScores? shownScores;
        private EntityQuery clockQuery;

        private C3Process? process;
        private C3UI.Localization.C3UiText? text;

        public C3MinimapState Initialize(
            C3Process process,
            C3UI.Localization.C3UiText text,
            C3ClientSession client,
            C3TerrainInstance terrain,
            Camera camera,
            IReadOnlyList<WorldParticipant> participants,
            string gameRoot,
            C3Runtime.C3AddonSet addons)
        {
            if (state != null)
            {
                throw new InvalidOperationException("The minimap is already initialized.");
            }

            World clientWorld = client.World;
            this.process = process;
            this.text = text;
            borderMarkers = new NativeList<C3MinimapObject>(Allocator.Persistent);
            markers = new NativeList<C3MinimapObject>(1024, Allocator.Persistent);
            alarmMarkers = new NativeList<C3MinimapObject>(4, Allocator.Persistent);
            participantColors = new NativeParallelHashMap<uint, int>(participants.Count, Allocator.Persistent);
            state = new C3MinimapState(Array.AsReadOnly(cameraFrame));
            heightmap = terrain.Heightmap;
            mapSize = math.max(heightmap.Width, heightmap.Height);
            mapCamera = camera;
            world = clientWorld;
            this.gameRoot = gameRoot;
            this.addons = addons;
            interfaceAssets = C3InterfaceAssetCatalog.Load(process!, gameRoot, addons);
            deposits = new C3MinimapDeposits(clientWorld, state, mapSize);
            entities = world.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<WorldEntityType>(),
                    ComponentType.ReadOnly<LocalTransform>(),
                    ComponentType.ReadOnly<WorldEntityOwner>(),
                    ComponentType.ReadOnly<WorldEntitySelectable>()
                },
                None = new[] { ComponentType.ReadOnly<C3Interior>(), ComponentType.ReadOnly<C3PredictedSite>() }
            });

            foreach (WorldParticipant participant in participants)
            {
                participantColors.Add(participant.SlotId.Value, participant.Color);
            }

            clockQuery = clientWorld.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            BindPlayers(process, text, state, client, participants);

            terrainTarget = C3MinimapTerrainCapture.CreateTarget(C3MinimapTerrainCapture.DetailedSize(interfaceAssets.ImageSize));
            Refresh();
            if (isActiveAndEnabled) Follow();
            return state;
        }

        private void OnEnable()
        {
            if (process != null) Follow();
        }

        private void Follow()
        {
            process!.Settings.Changed += OnSettingsChanged;
            process.Install.Overrides.Changed += RefreshAssets;
            // Settings may have changed while disabled, unheard.
            OnSettingsChanged();
            RefreshAssets();
        }

        private void RefreshAssets()
        {
            RefreshTerrain();
            if (gameRoot == null || addons == null || interfaceAssets == null ||
                !interfaceAssets.HasAssetChanges(process!, addons)) return;
            interfaceAssets = C3InterfaceAssetCatalog.Load(process!, gameRoot, addons);
            Vector2Int size = C3MinimapTerrainCapture.DetailedSize(interfaceAssets.ImageSize);
            if (terrainTarget == null || terrainTarget.width == size.x && terrainTarget.height == size.y) return;
            if (state!.Terrain != null)
            {
                state.Terrain = null;
                state.NotifyChanged(C3MinimapLayers.Terrain);
            }
            C3GeneratedObject.Destroy(terrainTarget);
            terrainTarget = C3MinimapTerrainCapture.CreateTarget(size);
        }

        // The settings a shadowless, unprocessed capture shows.
        private (C3TextureFiltering, C3TextureQuality, C3ShaderQuality, bool, C3LightingStyle, bool)
            ImageSettings()
        {
            C3SettingsValues settings = process!.Settings.Current;
            return (settings.TextureFiltering, settings.TextureQuality, settings.ShaderQuality,
                settings.HdTerrain, settings.LightingStyle, settings.DarkWater);
        }

        private void OnSettingsChanged()
        {
            if (ImageSettings() != capturedSettings) RefreshTerrain();
            else ShowPlayers();
        }

        // Image settings and asset overrides change the whole picture, as the
        // original's season change and resize do.
        private void RefreshTerrain()
        {
            dirty = true;
            retried = false;
            retryAt = 0f;
            ShowPlayers();
        }

        // A terrain edit: the picture follows once the edits pause.
        internal void TerrainEdited()
        {
            RefreshTerrain();
            retryAt = Time.unscaledTime + TerrainEditPause;
        }

        private const float TerrainEditPause = 0.5f;

        private void LateUpdate()
        {
            // A replay seek zeroes the clock and the scores until the target's
            // snapshot: the countdowns and scores hold as shown meanwhile.
            C3ReplicaClock? clock = world?.IsCreated == true && !clockQuery.IsEmptyIgnoreFilter
                ? clockQuery.GetSingleton<C3ReplicaClock>() : null;
            if (clock is { IsSynchronized: not 0 } synchronized && state != null && client?.Bootstrap is { } bootstrap)
            {
                int SecondsUntil(ulong tick) => synchronized.TicksPerSecond == 0 ? 0 :
                    (int)Math.Max(0, Math.Ceiling((tick - synchronized.PresentedTick) / synchronized.TicksPerSecond));
                state.SetCountdowns(SecondsUntil(bootstrap.PeaceEndTick), SecondsUntil(bootstrap.TimeLimitEndTick));
            }
            if (world?.IsCreated == true && clock is not { IsSynchronized: 0 })
            {
                C3PlayerScores? next = world
                    .GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.PlayerScores;
                if (next != shownScores)
                {
                    shownScores = next;
                    ShowPlayers();
                }
            }
            // After the camera moved: the frame and alarms follow every frame,
            // while markers and the camera report keep a fixed rate.
            RefreshOverlay();
            if (terrainTarget == null || capture != null) return;
            // A lost device or resize drops the contents of a render texture. A
            // target never rendered is not lost: a failed capture has its retry.
            if (state?.Terrain == terrainTarget && !terrainTarget.IsCreated()) RefreshTerrain();
            if (!dirty || Time.unscaledTime < retryAt) return;
            dirty = false;
            capturedSettings = ImageSettings();
            capture = StartCoroutine(CaptureAfterNextFrame());
        }

        // The first capture needs a complete frame after the request for the
        // world renderers to settle. Resume on the following update, which also
        // runs in batch editors where WaitForEndOfFrame never resumes. Two
        // frames after the match activates, the loading screen still covers it.
        // A scope that lights the world as at a clear noon while the terrain
        // is captured (C3RenderPipelineInstance.Daylight).
        internal Func<IDisposable?>? Daylight { get; set; }

        private IEnumerator CaptureAfterNextFrame()
        {
            yield return null;
            yield return null;
            capture = null;
            if (state == null || terrainTarget == null || heightmap == null || mapCamera == null) yield break;
            using (CaptureMarker.Auto())
            {
                try
                {
                    // The minimap keeps its picture through the night and the
                    // weather: it is taken in daylight.
                    using (Daylight?.Invoke()) C3MinimapTerrainCapture.Render(heightmap, mapCamera, terrainTarget);
                }
                catch (C3MinimapCaptureException exception)
                {
                    Debug.LogWarning($"Could not render minimap: {exception.Message}");
                    // Back to the background, and out of the lost-target check.
                    if (state.Terrain != null)
                    {
                        state.Terrain = null;
                        state.NotifyChanged(C3MinimapLayers.Terrain);
                    }
                    if (!retried)
                    {
                        retried = true;
                        dirty = true;
                        retryAt = Time.unscaledTime + RetrySeconds;
                    }
                    yield break;
                }
            }
            // Until the first capture the background shows, not undefined texels.
            if (state.Terrain != terrainTarget)
            {
                state.Terrain = terrainTarget;
                state.NotifyChanged(C3MinimapLayers.Terrain);
            }
        }

        private void Update()
        {
            if (fog == null && world?.IsCreated == true)
            {
                fog = world.GetExistingSystemManaged<C3ClientFogSystem>();
                if (fog != null)
                {
                    fog.Changed += RefreshFog;
                    // The view may already be settled: a static start, or a
                    // minimap enabled again.
                    RefreshFog();
                }
            }
            if (Time.time < nextRefresh) return;
            nextRefresh = Time.time + CameraReportSeconds;
            // 50k markers cost a collection and a mesh each time.
            if (Time.time >= nextMarkers)
            {
                nextMarkers = Time.time + MarkerSeconds;
                Refresh();
            }
            else if (world?.IsCreated == true && heightmap != null) ReportCameraView();
        }

        private const float CameraReportSeconds = 0.05f;
        private const float MarkerSeconds = 0.1f;
        private float nextMarkers;

        private void Refresh()
        {
            if (world == null || !world.IsCreated || heightmap == null)
            {
                return;
            }

            ReportCameraView();
            if (state == null)
            {
                return;
            }

            borderMarkers.Clear();
            if (world.GetExistingSystemManaged<C3PeaceBorderSystem>() is { Shown: true } borders)
            {
                borderMarkers.Capacity = math.max(borderMarkers.Capacity, borders.Markers.Count);
                foreach (C3BorderMarker border in borders.Markers)
                    borderMarkers.AddNoResize(new C3MinimapObject(math.saturate(
                        new float2(border.Position.x, border.Position.y) / mapSize + .5f)));
            }
            state.PeaceBorders = borderMarkers.AsArray().AsReadOnly();
            markers.Clear();
            // The editor's starts (C3WorldEditingClient.Starts), as buildings in
            // their side's colour, while its tools are out: a running world has none.
            if (client is { IsEditorMode: true } && client.Editing.Tools)
                foreach ((PlayerSlotId side, float2 at) in client.Editing.Starts)
                    if (participantColors.TryGetValue(side.Value, out int color))
                        markers.Add(new C3MinimapObject(math.saturate(at / mapSize + .5f), color, true));
            EntityManager manager = world.EntityManager;
            entities.CompleteDependency();
            manager.CompleteDependencyBeforeRO<C3LifeState>();
            manager.CompleteDependencyBeforeRO<C3UnitActivity>();
            manager.CompleteDependencyBeforeRO<C3Selected>();
            markers.Capacity = math.max(markers.Capacity, markers.Length + entities.CalculateEntityCount());
            new CollectMarkersJob
            {
                Kinds = manager.GetComponentTypeHandle<WorldEntityType>(true),
                Transforms = manager.GetComponentTypeHandle<LocalTransform>(true),
                Owners = manager.GetComponentTypeHandle<WorldEntityOwner>(true),
                Lives = manager.GetComponentTypeHandle<C3LifeState>(true),
                Activities = manager.GetComponentTypeHandle<C3UnitActivity>(true),
                Selected = manager.GetComponentTypeHandle<C3Selected>(true),
                Colors = participantColors,
                MapSize = mapSize,
                Markers = markers
            }.Run(entities);
            state.Objects = markers.AsArray().AsReadOnly();
            state.NotifyChanged(C3MinimapLayers.PeaceBorders | C3MinimapLayers.Objects);
            deposits!.Refresh();
        }

        private void RefreshOverlay()
        {
            if (state == null || heightmap == null)
            {
                return;
            }

            ShowAlarms();
            state.HasCameraFrame = mapCamera != null;
            if (mapCamera != null)
            {
                Plane ground = new(Vector3.up, Vector3.up * heightmap.MinHeight);
                for (int index = 0; index < cameraFrame.Length; index++)
                {
                    Vector3 viewport = index switch
                    {
                        0 => new Vector3(0f, 0f, 0f),
                        1 => new Vector3(1f, 0f, 0f),
                        2 => new Vector3(1f, 1f, 0f),
                        _ => new Vector3(0f, 1f, 0f)
                    };
                    Ray ray = mapCamera.ViewportPointToRay(viewport);
                    if (!ground.Raycast(ray, out float distance))
                    {
                        state.HasCameraFrame = false;
                        break;
                    }
                    // Unclamped: the minimap clips a view that reaches past the map edge.
                    Vector3 point = ray.GetPoint(distance);
                    cameraFrame[index] = new Vector2(point.x / mapSize + 0.5f, point.z / mapSize + 0.5f);
                }
            }
            state.NotifyChanged(C3MinimapLayers.Alarms | C3MinimapLayers.CameraFrame);
        }

        public void SetMissionMarkers(IReadOnlyList<C3MissionMarkerView> activeMarkers)
        {
            missionMarkers.Clear();
            if (activeMarkers == null) return;
            for (int i = 0; i < activeMarkers.Count; i++)
            {
                missionMarkers.Add(activeMarkers[i]);
            }
        }

        private void ShowAlarms()
        {
            float now = Time.time;
            foreach (Vector2 raised in state!.RaisedAlarms) alarms.Add((raised, now));
            state.RaisedAlarms.Clear();
            if (alarms.Count == 0 && missionMarkers.Count == 0 && state.Preview == null)
            {
                state.Alarms = default;
                return;
            }

            for (int index = alarms.Count - 1; index >= 0; index--)
                if (now - alarms[index].Raised >= AlarmSeconds) alarms.RemoveAt(index);
            alarmMarkers.Clear();
            foreach ((Vector2 position, float raised) in alarms)
            {
                if ((int)((now - raised) / AlarmBlinkSeconds) % 2 != 0) continue;
                alarmMarkers.Add(new C3MinimapObject(math.saturate(new float2(position.x, position.y) / mapSize + .5f)));
            }
            if (missionMarkers.Count > 0)
            {
                C3ClientReplicationReceiveSystem? replication = world?.IsCreated == true
                    ? world.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                    : null;
                EntityManager manager = world?.IsCreated == true ? world.EntityManager : default;
                for (int i = 0; i < missionMarkers.Count; i++)
                {
                    C3MissionMarkerView marker = missionMarkers[i];
                    float2 pos = marker.Position;
                    if (marker.EntityId.IsValid)
                    {
                        if (replication == null || !replication.TryGetReplicaEntity(marker.EntityId.Value, out Entity entity) ||
                            !manager.Exists(entity) || !manager.HasComponent<LocalTransform>(entity) ||
                            manager.HasComponent<C3LifeState>(entity) && !manager.GetComponentData<C3LifeState>(entity).IsAlive) continue;
                        float3 t = manager.GetComponentData<LocalTransform>(entity).Position;
                        pos = new float2(t.x, t.z);
                    }
                    alarmMarkers.Add(new C3MinimapObject(math.saturate(pos / mapSize + .5f)));
                }
            }
            if (state.Preview is Vector2 preview)
                alarmMarkers.Add(new C3MinimapObject(math.saturate(new float2(preview.x, preview.y) / mapSize + .5f)));

            state.Alarms = alarmMarkers.AsArray().AsReadOnly();
        }

        internal void ResetTimeline()
        {
            alarms.Clear();
            if (alarmMarkers.IsCreated) alarmMarkers.Clear();
            if (state == null) return;
            state.RaisedAlarms.Clear();
            state.Alarms = default;
        }

        // The ground under the camera and the camera's pose
        // (C3ClientCameraView).
        private void ReportCameraView()
        {
            if (mapCamera == null || client?.Players.IsJoined != true)
            {
                return;
            }

            C3ClientCameraView.Footprint(mapCamera, heightmap!.MinHeight, heightmap.MaxHeight,
                out float2 center, out float2 halfExtents);
            C3ClientCameraView.Report(world!, center, halfExtents, C3PresentationAttachment.PlayerCamera(mapCamera),
                Time.timeAsDouble);
        }

        [BurstCompile]
        internal struct CollectMarkersJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<WorldEntityType> Kinds;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<C3Selected> Selected;
            [ReadOnly] public NativeParallelHashMap<uint, int> Colors;
            public float MapSize;
            public NativeList<C3MinimapObject> Markers;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var kinds = chunk.GetNativeArray(ref Kinds);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var owners = chunk.GetNativeArray(ref Owners);
                var lives = chunk.GetNativeArray(ref Lives);
                var activities = chunk.GetNativeArray(ref Activities);
                bool hasSelection = chunk.Has(ref Selected);
                EnabledMask selected = hasSelection ? chunk.GetEnabledMask(ref Selected) : default;
                // A chunk's objects mostly share one owner.
                uint colorOwner = uint.MaxValue;
                int color = 0;
                for (int index = 0; index < chunk.Count; index++)
                {
                    WorldObjectKind kind = kinds[index].Kind;
                    if (kind is not (WorldObjectKind.Unit or WorldObjectKind.Building) ||
                        lives.Length != 0 && !lives[index].IsAlive ||
                        activities.Length != 0 && activities[index].Kind == C3UnitActivityKind.Interior) continue;
                    // Markers of everything held are drawn; the fog is
                    // drawn over them, as the original does.
                    uint owner = owners[index].SlotId.Value;
                    float3 position = transforms[index].Position;
                    if (owner != colorOwner)
                    {
                        colorOwner = owner;
                        color = Colors.TryGetValue(owner, out int playerColor) ? playerColor : C3MinimapObject.UnlistedColor(owner);
                    }
                    Markers.AddNoResize(new C3MinimapObject(new Vector2(math.saturate(position.x / MapSize + .5f),
                        math.saturate(position.z / MapSize + .5f)), color, kind == WorldObjectKind.Building,
                        hasSelection && selected.GetBit(index)));
                }
            }
        }

        internal static Texture2D? LoadMarkerAtlas(string texturePath)
        {
            try
            {
                Texture2D atlas = C3UiBitmapReader.Read(texturePath);
                atlas.filterMode = FilterMode.Point;
                atlas.wrapMode = TextureWrapMode.Clamp;
                return atlas;
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or UnityException)
            {
                Debug.LogWarning($"Could not load minimap markers: {exception.Message}");
                return null;
            }
        }

        // The original draws the minimap's fog as opaque black quads over the
        // fogged cell runs of the same one-unit grid, straight from the
        // published grid: no fade, no filtering. A point-sampled texel per
        // cell is the same picture.
        internal static Texture2D CreateFogOverlay(int columns, int rows) =>
            C3GeneratedObject.Mark(new Texture2D(columns, rows, TextureFormat.Alpha8, false, true)
            {
                name = "C3 Minimap Fog",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            });

        internal static void PaintFog(Texture2D overlay, NativeArray<byte> visible)
        {
            NativeArray<byte> alpha = overlay.GetPixelData<byte>(0);
            for (int index = 0; index < alpha.Length; index++) alpha[index] = visible[index] != 0 ? (byte)0 : (byte)255;
            overlay.Apply(false, false);
        }

        // The fog overlay changes only when the fog view does.
        private void RefreshFog()
        {
            if (state == null || fog == null)
            {
                return;
            }

            // A replay switched whose eyes it watches through: the new view
            // repaints whole.
            if (!fog.Pixels.IsCreated)
            {
                if (fogOverlay != null)
                {
                    C3GeneratedObject.Destroy(fogOverlay);
                    fogOverlay = null;
                    state.Fog = null;
                    state.NotifyChanged(C3MinimapLayers.Fog);
                }

                return;
            }

            if (!fog.Active)
            {
                state.Fog = null;
                state.NotifyChanged(C3MinimapLayers.Fog);
                return;
            }

            if (fogOverlay == null)
            {
                fogOverlay = CreateFogOverlay(fog.Columns, fog.Rows);
                float2 low = Normalize3(fog.Origin);
                float2 high = Normalize3(fog.Origin + new float2(fog.Columns, fog.Rows) * fog.CellSize);
                state.FogBounds = Rect.MinMaxRect(low.x, low.y, high.x, high.y);
                state.Fog = fogOverlay;
                PaintFog(fogOverlay, fog.Pixels);
            }
            else
            {
                // Only the cells that flipped since the last change.
                NativeArray<byte> alpha = fogOverlay.GetPixelData<byte>(0);
                foreach (C3VisionFlip flip in fog.Flips)
                    alpha[flip.Cell] = flip.Visible ? (byte)0 : (byte)255;
                fogOverlay.Apply(false, false);
            }

            state.NotifyChanged(C3MinimapLayers.Fog);
        }

        private float2 Normalize3(float2 position) => position / mapSize + 0.5f;

        private void OnDisable()
        {
            if (fog != null)
            {
                fog.Changed -= RefreshFog;
                fog = null;
            }
            if (process != null)
            {
                process.Settings.Changed -= OnSettingsChanged;
                process.Install.Overrides.Changed -= RefreshAssets;
            }
            if (capture != null)
            {
                StopCoroutine(capture);
                capture = null;
                dirty = true;
            }
        }

        private void OnDestroy() => Dispose();

        internal void BindPlayers(C3Process process, C3UI.Localization.C3UiText text, C3MinimapState target,
            C3ClientSession session, IReadOnlyList<WorldParticipant> countries)
        {
            this.process = process;
            this.text = text;
            state = target;
            client = session;
            participants = countries;
            client.Players.RosterChanged += ShowPlayers;
            client.Players.ResultsChanged += ShowPlayers;
            ShowPlayers();
        }

        internal void SetMissionSideNames(IReadOnlyDictionary<uint, string>? sideNames)
        {
            missionSideNames = sideNames;
            ShowPlayers();
        }

        internal void SetEditorReplayPlayers(IReadOnlyList<C3MatchFilePlayer>? players)
        {
            if (players == null) replayCountries = null;
            else
            {
                var slots = players.Select(player => (uint)player.slot).ToHashSet();
                replayCountries = participants.Where(country => slots.Contains(country.SlotId.Value)).ToArray();
            }
            ShowPlayers();
        }

        private void ShowPlayers()
        {
            if (state == null || client == null) return;
            state.OwnColor = null;
            C3InterfaceData match = C3InterfaceData.Of(process!, client.World.EntityManager);
            state.Palette = match.PlayerColors;
            state.PaletteNames = match.PlayerColorNames;
            foreach (WorldParticipant participant in participants)
                if (participant.SlotId == client.Players.PrimarySlot) state.OwnColor = participant.Color;
            state.SetPlayers(PlayerRows(text!, replayCountries ?? participants, client.Roster, client.Players.Results, shownScores,
                process!.Settings.Current, missionSideNames));
        }

        internal static IReadOnlyList<C3MinimapPlayer> PlayerRows(C3UI.Localization.C3UiText text, IReadOnlyList<WorldParticipant> participants,
            C3RosterView roster, IReadOnlyList<C3PlayerResultEntry> results, C3PlayerScores? scores,
            C3SettingsValues settings, IReadOnlyDictionary<uint, string>? missionSideNames = null)
        {
            var players = new List<C3MinimapPlayer>(participants.Count);
            // The original marks the host online only.
            bool online = roster.Players.Count(player => player.Kind == C3PlayerKind.Human) > 1;
            foreach (WorldParticipant participant in participants)
            {
                if (C3MatchRoster.IsNeutral(participant)) continue;
                string? missionName = null;
                if (missionSideNames != null && !missionSideNames.TryGetValue(participant.SlotId.Value, out missionName))
                    continue;
                string name = !string.IsNullOrEmpty(missionName)
                    ? missionName
                    : text.PlayerName(roster, participant.SlotId, participant.DisplayName, settings);
                int controllers = 0;
                bool connected = false;
                bool host = false;
                foreach (C3RosterPlayer controller in roster.ControllersOf(participant.SlotId))
                {
                    controllers++;
                    connected |= controller.Connected && !C3MatchNotices.IsDropped(controller);
                    host |= controller.IsHost;
                }
                C3PlayerResult result = C3PlayerResults.Of(results, participant.SlotId);
                bool defeated = result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered;
                int? score = scores != null && scores.Values.TryGetValue(participant.SlotId.Value, out int value)
                    ? value : null;
                // An AI country whose bot does not run shows as a dropped player,
                // except scripted campaign factions which run from triggers without a skirmish bot.
                bool disconnected = controllers != 0
                    ? !connected
                    : missionSideNames == null && roster.IdleBots.Contains(participant.SlotId);
                string? bot = missionSideNames != null ? null : text.BotLabel(roster, participant.SlotId);
                players.Add(new C3MinimapPlayer(name, participant.Color + 1,
                    disconnected, score, defeated: defeated,
                    team: participant.Team, slot: participant.SlotId.Value, host: online && host,
                    bot: bot));
            }
            return players;
        }

        public void Dispose()
        {
            OnDisable();
            if (state == null)
            {
                return;
            }
            if (client != null)
            {
                client.Players.RosterChanged -= ShowPlayers;
                client.Players.ResultsChanged -= ShowPlayers;
                client = null;
            }
            deposits?.Dispose();
            deposits = null;
            if (world?.IsCreated == true)
            {
                entities.Dispose();
                clockQuery.Dispose();
            }
            C3GeneratedObject.Destroy(terrainTarget);
            terrainTarget = null;
            C3GeneratedObject.Destroy(fogOverlay);
            fogOverlay = null;
            state.Fog = null;
            state.Terrain = null;
            state.PeaceBorders = default;
            state.Objects = default;
            state.Alarms = default;
            if (borderMarkers.IsCreated) borderMarkers.Dispose();
            if (markers.IsCreated) markers.Dispose();
            if (alarmMarkers.IsCreated) alarmMarkers.Dispose();
            alarms.Clear();
            state.HasCameraFrame = false;
            state.NotifyChanged(C3MinimapLayers.All);
            state = null;
            dirty = false;
            world = null;
            heightmap = null;
            mapCamera = null;
            if (participantColors.IsCreated) participantColors.Dispose();
        }
    }
}
