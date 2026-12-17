// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3Replication;
using C3Runtime;
using C3Terrain;
using C3UI.Controls.Hud;
using C3UI.Screens.Menu;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // Connects C3MissionClient to the HUD (C3MissionDialog,
    // C3MissionObjectivesWindow), client fog reveals, minimap markers,
    // 3D world markers, scripted camera moves and scripted selection.
    public sealed class C3MissionPresentation : MonoBehaviour, IDisposable
    {
        private C3Process? process;
        private C3ClientSession? client;
        private C3TerrainInstance? terrain;
        private UnitControlView? unitControl;
        private C3MinimapPresentation? minimap;
        private C3MatchNotices? matchNotices;
        private C3MissionBlueprint? mission;
        private C3TerrainCameraController? cameraController;
        private C3ObjectVisualResolver? visualResolver;
        private C3GroundProjection? groundProjection;
        private string? gameRoot;
        private string defaultLangTable = string.Empty;
        private C3MissionFiles.TextResolver? textResolver;
        private string resolverLocale = string.Empty;
        private bool sideNamesApplied;
        private const float PendingDialogMaxWaitSeconds = 0.75f;

        private C3MissionObjectivesWindow? objectivesWindow;
        private C3MissionDialog? activeDialog;
        private C3MissionDialogMessage? activeMessage;
        private C3MissionDialogMessage? pendingDialog;
        private float pendingDialogQueuedAt;
        private bool pendingDialogTickReached;
        private readonly List<C3MissionMarkerView> activeMarkers = new();
        private readonly HashSet<ulong> unplayableEntityIds = new();
        private readonly HashSet<Entity> taggedUnplayableEntities = new();
        private readonly List<Entity> staleUnplayableEntities = new();
        private C3ObjectRenderResources? markerResources;
        private readonly Dictionary<string, MarkerModel?> markerModels = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<UnityEngine.Object> ownedMarkerAssets = new();
        private bool disposed;

        private readonly struct MarkerModel
        {
            public MarkerModel(C3ObjectBasis basis, (Mesh Mesh, Material Material)[] parts, bool draped, bool billboard)
            {
                Basis = basis;
                Parts = parts;
                Draped = draped;
                Billboard = billboard;
            }

            public C3ObjectBasis Basis { get; }
            public (Mesh Mesh, Material Material)[] Parts { get; }
            public bool Draped { get; }
            public bool Billboard { get; }
        }


        internal void Initialize(
            C3Process targetProcess,
            C3ClientSession targetClient,
            C3TerrainInstance? targetTerrain,
            UnitControlView? targetUnitControl,
            C3MinimapPresentation? targetMinimap,
            C3TerrainCameraController? targetCameraController,
            string sourceGameRoot,
            C3ObjectVisualResolver? targetVisualResolver = null,
            C3GroundProjection? targetGroundProjection = null,
            C3MatchNotices? targetNotices = null,
            C3MissionBlueprint? targetMission = null)
        {
            process = targetProcess;
            client = targetClient;
            terrain = targetTerrain;
            unitControl = targetUnitControl;
            minimap = targetMinimap;
            matchNotices = targetNotices;
            mission = targetMission;
            cameraController = targetCameraController;
            visualResolver = targetVisualResolver;
            groundProjection = targetGroundProjection;
            gameRoot = sourceGameRoot;

            if (unitControl != null)
            {
                objectivesWindow = new C3MissionObjectivesWindow();
                unitControl.ShowWindow(objectivesWindow);
                if (unitControl.hud != null)
                {
                    unitControl.hud.Status.ObjectivesClicked += OnObjectivesToggleClicked;
                    UpdateObjectivesToggle();
                    unitControl.hud.SyncMissionObjectivesPosition();
                }
            }

            client.Mission.StateChanged += OnStateChanged;
            client.Mission.DialogChanged += OnDialogChanged;
            client.Mission.CameraMoveRequested += OnCameraMoveRequested;
            client.Mission.SelectionRequested += OnSelectionRequested;
            process.Settings.Changed += FollowLocale;

            ApplyMissionSideNames();
            if (client.Mission.State is { } initialState)
            {
                OnStateChanged(initialState);
            }
            if (client.Mission.Dialog is { Open: true } initialDialog)
            {
                OnDialogChanged(initialDialog);
            }
        }

        private void ApplyMissionSideNames()
        {
            if (sideNamesApplied) return;
            if (mission == null || mission.IsBattle) return;
            C3MissionFiles.TextResolver? resolver = GetTextResolver(defaultLangTable);
            if (resolver == null) return;

            string missionKey = !string.IsNullOrWhiteSpace(mission.MissionName)
                ? System.IO.Path.GetFileNameWithoutExtension(mission.MissionName.Trim())
                : System.IO.Path.GetFileNameWithoutExtension(mission.LangTable.Trim());
            if (string.IsNullOrEmpty(missionKey)) return;

            // Single-player missions resolve localized faction names from the mission
            // players table and hide unnamed internal scenario slots above the minimap.
            var names = new Dictionary<uint, string>();
            bool anyLocalized = false;
            for (int i = 0; i < mission.Players.Count; i++)
            {
                C3MissionPlayer player = mission.Players[i];
                if (!player.SlotId.IsValid) continue;
                string key = $"{missionKey}.player{player.Index}";
                if (resolver.TryResolve("missionplayers", key, out string localized) && !string.IsNullOrWhiteSpace(localized))
                {
                    names[player.SlotId.Value] = localized;
                    anyLocalized = true;
                }
                else if (player.Index == 0)
                {
                    names[player.SlotId.Value] = string.Empty;
                }
            }

            if (!anyLocalized) return;
            sideNamesApplied = true;
            minimap?.SetMissionSideNames(names);
            matchNotices?.SetMissionSideNames(names);
        }

        private C3MissionFiles.TextResolver? GetTextResolver(string fallbackTable)
        {
            if (string.IsNullOrWhiteSpace(gameRoot) || process == null) return null;
            string locale = process.Settings.Current.Locale;
            if (textResolver == null || resolverLocale != locale ||
                !string.Equals(defaultLangTable, fallbackTable, StringComparison.OrdinalIgnoreCase))
            {
                defaultLangTable = fallbackTable ?? string.Empty;
                resolverLocale = locale;
                textResolver = C3MissionFiles.CreateTextResolver(gameRoot, locale, defaultLangTable);
            }
            return textResolver;
        }

        // A language change shows the mission's names, objectives and open
        // dialog in the new language at once, as the rest of the HUD does.
        private void FollowLocale()
        {
            if (disposed || process == null || client == null || resolverLocale == process.Settings.Current.Locale) return;
            textResolver = null;
            sideNamesApplied = false;
            ApplyMissionSideNames();
            if (client.Mission.State is { } state) OnStateChanged(state);
            if (activeDialog != null && activeMessage is { } shown)
            {
                CloseDialog();
                OpenDialogNow(shown);
            }
        }

        private string ResolveText(string langTable, string langKey)
        {
            C3MissionFiles.TextResolver? resolver = GetTextResolver(defaultLangTable);
            string resolved = resolver == null ? langKey : resolver.Resolve(langTable, langKey);
            return HotkeyPlaceholder.Replace(resolved, match =>
                process.Hotkeys.Hint(HotkeyOf(match.Groups[1].Value)) is { Length: > 0 } keys ? $"\"{keys}\"" : match.Value);
        }

        // A mission text names a unit command's key by the original's command
        // name; the player's own binding of our command shows instead.
        private static readonly System.Text.RegularExpressions.Regex HotkeyPlaceholder =
            new(@"%hotkey\|unit\|([a-z]+)%", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private static string HotkeyOf(string command) => command.ToLowerInvariant() switch
        {
            "standground" => "unit:hold",
            "nostandground" => "unit:release",
            "attack" => "unit:attackmove",
            var other => "unit:" + other
        };

        private void OnStateChanged(C3MissionStateMessage state)
        {
            if (disposed) return;
            if (!string.IsNullOrWhiteSpace(state.DefaultLangTable))
            {
                GetTextResolver(state.DefaultLangTable);
            }
            ApplyMissionSideNames();

            if (objectivesWindow != null)
            {
                List<(string Text, bool Done)> rows = new(state.Objectives.Count);
                for (int i = 0; i < state.Objectives.Count; i++)
                {
                    C3MissionObjectiveView obj = state.Objectives[i];
                    string text = ResolveText(obj.LangTable, obj.LangKey);
                    rows.Add((text, obj.Done));
                }
                objectivesWindow.SetObjectives(rows);
                UpdateObjectivesToggle();
            }

            activeMarkers.Clear();
            for (int i = 0; i < state.Markers.Count; i++)
            {
                activeMarkers.Add(state.Markers[i]);
            }
            minimap?.SetMissionMarkers(activeMarkers);

            if (client?.World is { IsCreated: true } world)
            {
                world.GetExistingSystemManaged<C3ClientFogSystem>()?.SetMissionReveals(state.Reveals);
            }

            unplayableEntityIds.Clear();
            for (int i = 0; i < state.UnplayableEntities.Count; i++)
                unplayableEntityIds.Add(state.UnplayableEntities[i].Value);
            SyncUnplayableTags();
        }

        private void OnDialogChanged(C3MissionDialogMessage message)
        {
            if (disposed) return;
            CloseDialog();
            // A spectator answers no mission's dialog.
            if (!message.Open || unitControl?.hud == null || client?.Players.IsSpectator == true) return;

            // Delay opening until the replica presentation catches up to the
            // server tick that fired the trigger (e.g. finished construction).
            if (message.ServerTick > 0 && ShouldWaitForTick(message.ServerTick))
            {
                pendingDialog = message;
                pendingDialogQueuedAt = Time.unscaledTime;
                pendingDialogTickReached = false;
                SetClockDrainToTick(message.ServerTick);
                return;
            }

            OpenDialogNow(message);
        }

        private void OpenDialogNow(C3MissionDialogMessage message)
        {
            if (disposed || !message.Open || unitControl?.hud == null) return;

            string body = ResolveText(message.LangTable, message.LangKey);
            List<(int ResultIndex, string Text, bool Enabled)> answers = new(message.Answers.Count);
            for (int i = 0; i < message.Answers.Count; i++)
            {
                C3MissionDialogAnswer answer = message.Answers[i];
                answers.Add((answer.ResultIndex, ResolveText(answer.LangTable, answer.LangKey), answer.Enabled));
            }

            C3MissionDialog dialog = new(message.QueryIndex, body, message.PortraitMaterial, answers)
            {
                PassThrough = () => unitControl?.GameMenuAnchors?.MenuButton ?? Rect.zero
            };
            dialog.Answered += OnDialogAnswered;
            activeDialog = dialog;
            activeMessage = message;
            dialog.Open(unitControl.hud);
        }

        private bool ShouldWaitForTick(ulong serverTick)
        {
            if (client?.World is not { IsCreated: true } world) return false;
            EntityManager em = world.EntityManager;
            using EntityQuery clockQuery = em.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            if (!clockQuery.TryGetSingleton(out C3ReplicaClock clock) || clock.IsSynchronized == 0)
                return false;
            if (clock.LatestServerTick < serverTick) return true;
            using EntityQuery timeQuery = em.CreateEntityQuery(ComponentType.ReadOnly<C3MatchTime>());
            bool paused = timeQuery.TryGetSingleton(out C3MatchTime matchTime) && matchTime.IsPaused != 0;
            return !paused && clock.ViewTick + 0.05 < serverTick;
        }

        private void UpdatePendingDialog()
        {
            if (pendingDialog == null) return;
            if (Time.unscaledTime - pendingDialogQueuedAt >= PendingDialogMaxWaitSeconds)
            {
                C3MissionDialogMessage ready = pendingDialog;
                pendingDialog = null;
                pendingDialogTickReached = false;
                SetClockDrainToTick(0);
                OpenDialogNow(ready);
                return;
            }
            if (ShouldWaitForTick(pendingDialog.ServerTick))
            {
                pendingDialogTickReached = false;
                return;
            }
            // Wait one extra frame after the tick is applied so presentation
            // systems render the updated building/unit before the modal opens.
            if (!pendingDialogTickReached)
            {
                pendingDialogTickReached = true;
                return;
            }
            C3MissionDialogMessage message = pendingDialog;
            pendingDialog = null;
            pendingDialogTickReached = false;
            SetClockDrainToTick(0);
            OpenDialogNow(message);
        }

        private void SetClockDrainToTick(ulong tick)
        {
            if (client?.World is not { IsCreated: true } world) return;
            C3ClientReplicaClockSystem? clockSystem = world.GetExistingSystemManaged<C3ClientReplicaClockSystem>();
            if (clockSystem != null) clockSystem.DrainToTick = tick;
        }

        private void SyncUnplayableTags()
        {
            if (unplayableEntityIds.Count == 0 && taggedUnplayableEntities.Count == 0) return;
            if (client?.World is not { IsCreated: true } world) return;
            C3ClientReplicationReceiveSystem? replication = world.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (replication == null) return;
            EntityManager em = world.EntityManager;

            staleUnplayableEntities.Clear();
            foreach (Entity entity in taggedUnplayableEntities)
            {
                if (!em.Exists(entity))
                {
                    staleUnplayableEntities.Add(entity);
                    continue;
                }
                ulong id = em.HasComponent<WorldEntityIdentity>(entity)
                    ? em.GetComponentData<WorldEntityIdentity>(entity).Id.Value
                    : 0;
                if (!unplayableEntityIds.Contains(id))
                {
                    if (em.HasComponent<C3MissionUnplayable>(entity))
                        em.RemoveComponent<C3MissionUnplayable>(entity);
                    staleUnplayableEntities.Add(entity);
                }
            }
            for (int i = 0; i < staleUnplayableEntities.Count; i++)
                taggedUnplayableEntities.Remove(staleUnplayableEntities[i]);

            foreach (ulong id in unplayableEntityIds)
            {
                if (!replication.TryGetReplicaEntity(id, out Entity entity) || !em.Exists(entity)) continue;
                if (!em.HasComponent<C3MissionUnplayable>(entity))
                    em.AddComponent<C3MissionUnplayable>(entity);
                taggedUnplayableEntities.Add(entity);
            }
        }

        private void OnDialogAnswered(int queryIndex, int resultIndex)
        {
            client?.Mission.ReplyToDialog(queryIndex, resultIndex);
        }

        private void CloseDialog()
        {
            pendingDialog = null;
            pendingDialogTickReached = false;
            SetClockDrainToTick(0);
            if (activeDialog == null) return;
            activeDialog.Answered -= OnDialogAnswered;
            activeDialog.Close();
            activeDialog = null;
            activeMessage = null;
        }

        private void OnCameraMoveRequested(C3MissionCameraMoveMessage message)
        {
            if (disposed || cameraController == null || terrain == null) return;
            float y = terrain.Heightmap.SampleHeight(message.TargetPosition.x, message.TargetPosition.y);
            cameraController.CenterOnWorldPoint(
                new Vector3(message.TargetPosition.x, y, message.TargetPosition.y),
                terrain.Heightmap.Width,
                terrain.Heightmap.Height,
                smooth: message.DurationSeconds > 0f, duration: message.DurationSeconds);
        }

        private void OnSelectionRequested(C3MissionSelectionMessage message)
        {
            if (disposed || client?.World is not { IsCreated: true } world) return;
            C3SelectionSystem? selection = world.GetExistingSystemManaged<C3SelectionSystem>();
            if (selection == null) return;
            selection.SelectById(message.Entities, append: !message.ClearFirst);
        }

        private void LateUpdate()
        {
            if (disposed) return;
            UpdatePendingDialog();
            SyncUnplayableTags();
            if (activeMarkers.Count == 0 || terrain == null || visualResolver == null) return;

            C3ClientReplicationReceiveSystem? replication = client?.World is { IsCreated: true } w
                ? w.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                : null;
            EntityManager manager = client?.World is { IsCreated: true } cw ? cw.EntityManager : default;

            Camera? cam = Camera.main;
            Vector2 billboard = Vector2.zero;
            if (cam != null)
            {
                Vector3 right = cam.transform.right;
                Vector2 flat = new(-right.z, -right.x);
                if (flat.sqrMagnitude > 1e-6f) billboard = flat.normalized;
            }

            bool hasWater = false;
            C3CombatTerrain combatTerrain = default;
            if (client?.World is { IsCreated: true } worldForWater)
            {
                using EntityQuery waterQuery = worldForWater.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3CombatTerrain>());
                if (waterQuery.TryGetSingleton(out combatTerrain)) hasWater = true;
            }

            // Mission markers render the original miscellaneous actor meshes without
            // shadows: flat rings drape flush onto the ground/water surface, and
            // upright markers face the active camera yaw.
            for (int i = 0; i < activeMarkers.Count; i++)
            {
                C3MissionMarkerView marker = activeMarkers[i];
                string propName = ResolveMarkerPropName(marker);
                if (string.IsNullOrEmpty(propName)) continue;
                MarkerModel? resolved = GetMarkerModel(propName);
                if (resolved is not { } model || model.Parts.Length == 0) continue;

                float2 xz = marker.Position;
                float groundY;
                bool onEntity = false;
                if (marker.EntityId.IsValid)
                {
                    if (replication == null || !replication.TryGetReplicaEntity(marker.EntityId.Value, out Entity entity) ||
                        !manager.Exists(entity) || !manager.HasComponent<LocalTransform>(entity) ||
                        manager.HasComponent<C3LifeState>(entity) && !manager.GetComponentData<C3LifeState>(entity).IsAlive) continue;
                    float3 pos = manager.GetComponentData<LocalTransform>(entity).Position;
                    xz = new float2(pos.x, pos.z);
                    groundY = pos.y;
                    onEntity = true;
                }
                else
                {
                    groundY = terrain.Heightmap.SampleHeight(xz.x, xz.y);
                    if (model.Basis.CollideWater && hasWater &&
                        C3CombatMath.TryWaterHeight(ref combatTerrain.Blob.Value, xz, out float waterLevel))
                    {
                        float waterOffset = groundProjection?.WaterOffset ?? 0f;
                        groundY = math.max(groundY, waterLevel + waterOffset);
                    }
                }

                Matrix4x4 matrix;
                if (model.Draped && !onEntity)
                {
                    matrix = Matrix4x4.Translate(new Vector3(xz.x, 0f, xz.y));
                }
                else
                {
                    Vector3 worldPosition = new Vector3(xz.x, groundY, xz.y) + model.Basis.Offset;
                    matrix = model.Billboard && billboard.sqrMagnitude > 0f
                        ? model.Basis.ModelToWorld(worldPosition, billboard)
                        : model.Basis.ModelToWorld(worldPosition);
                }

                for (int p = 0; p < model.Parts.Length; p++)
                {
                    (Mesh mesh, Material material) = model.Parts[p];
                    Graphics.DrawMesh(
                        mesh,
                        matrix,
                        material,
                        layer: 0,
                        camera: null,
                        submeshIndex: 0,
                        properties: null,
                        castShadows: ShadowCastingMode.Off,
                        receiveShadows: false);
                }
            }
        }

        private static bool IsGroundMarker(string propName) =>
            propName.Equals("misround", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("miscircle", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("rallypoint", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("movearrow", StringComparison.OrdinalIgnoreCase);

        private static bool IsBillboardMarker(string propName) =>
            propName.Equals("misattention", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("misarrowdown", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("misshield", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("misshield2", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("miscrown", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("miscrown2", StringComparison.OrdinalIgnoreCase) ||
            propName.Equals("misflag", StringComparison.OrdinalIgnoreCase);

        private MarkerModel? GetMarkerModel(string propName)
        {
            if (markerModels.TryGetValue(propName, out MarkerModel? cached)) return cached;
            if (process == null || visualResolver == null || string.IsNullOrWhiteSpace(gameRoot)) return null;

            try
            {
                if (markerResources == null)
                {
                    Shader objectShader = C3MapObjectBuilder.ResolveShader(null);
                    markerResources = new C3ObjectRenderResources(process, gameRoot, objectShader, new[] { Color.white });
                }

                C3ResolvedObject definition = visualResolver.Resolve(C3MapObjectKind.Miscellaneous, propName);
                bool draped = IsGroundMarker(propName);
                bool billboard = !draped && IsBillboardMarker(propName);
                var parts = new (Mesh Mesh, Material Material)[definition.Parts.Count];
                for (int index = 0; index < parts.Length; index++)
                {
                    C3ObjectRenderAsset asset = markerResources.Resolve(definition.Parts[index], playerIndex: 0);
                    if (draped)
                    {
                        var parsed = markerResources.Parse(definition.Parts[index]);
                        Matrix4x4 basisMatrix = definition.Basis.ModelToWorld(Vector3.zero);
                        basisMatrix.SetColumn(3, new Vector4(0f, 0f, 0f, 1f));
                        var positions = new Vector3[parsed.Vertices.Length];
                        for (int v = 0; v < positions.Length; v++)
                            positions[v] = basisMatrix.MultiplyPoint3x4(parsed.Vertices[v]);
                        int[] indices = (int[])parsed.Indices.Clone();
                        if (basisMatrix.determinant < 0f)
                        {
                            for (int t = 0; t < indices.Length; t += 3)
                                (indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);
                        }
                        Mesh drapedMesh = C3TerrainIndicator.CreateMesh($"C3 Mission Marker {propName}", positions, parsed.Uvs, indices);
                        Material drapedMaterial = C3GeneratedObject.Mark(new Material(markerResources.Materials[asset.MaterialIndex]));
                        C3TerrainIndicator.Enable(drapedMaterial, lift: 0.02f);
                        drapedMaterial.SetShaderPassEnabled("DepthNormals", false);
                        drapedMaterial.SetShaderPassEnabled("ShadowCaster", false);
                        drapedMaterial.SetFloat("_CastShadows", 0f);
                        drapedMaterial.SetFloat("_ReceiveShadows", 0f);
                        ownedMarkerAssets.Add(drapedMesh);
                        ownedMarkerAssets.Add(drapedMaterial);
                        parts[index] = (drapedMesh, drapedMaterial);
                    }
                    else
                    {
                        parts[index] = (markerResources.Meshes[asset.MeshIndex], markerResources.Materials[asset.MaterialIndex]);
                    }
                }
                markerResources.MarkGenerated();

                MarkerModel model = new(definition.Basis, parts, draped, billboard);
                markerModels[propName] = model;
                return model;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Mission marker '{propName}' could not be loaded; it shows nowhere.");
                Debug.LogException(exception);
                markerModels[propName] = null;
                return null;
            }
        }

        private static string ResolveMarkerPropName(C3MissionMarkerView marker)
        {
            if (!string.IsNullOrWhiteSpace(marker.MarkerProp)) return marker.MarkerProp;
            // Fallback from marker index when a marker record omitted its prop name.
            return marker.MarkerKind switch
            {
                1 => "misattention",
                2 => "misflag",
                3 => "miscrown",
                4 => "misround",
                5 => "misshield",
                6 => "miscircle",
                7 => "misarrowdown",
                8 => "bui",
                9 => "rallypoint",
                10 => "movearrow",
                11 => "misshield2",
                12 => "miscrown2",
                _ => string.Empty
            };
        }

        private void OnObjectivesToggleClicked()
        {
            if (objectivesWindow == null || objectivesWindow.ObjectiveCount == 0) return;
            objectivesWindow.Collapsed = !objectivesWindow.Collapsed;
            UpdateObjectivesToggle();
        }

        private void UpdateObjectivesToggle()
        {
            if (unitControl?.hud == null) return;
            bool hasObjectives = objectivesWindow is { ObjectiveCount: > 0 };
            bool active = mission != null || hasObjectives;
            bool visible = hasObjectives && !objectivesWindow!.Collapsed;
            string key = !hasObjectives
                ? "resourcepanel.showobjectivesdisabled"
                : visible
                    ? "resourcepanel.hideobjectives"
                    : "resourcepanel.showobjectives";
            string fallback = !hasObjectives ? "No objectives" : visible ? "Hide objectives" : "Show objectives";
            string tooltip = unitControl.Session?.Text.Key(key, fallback) ?? fallback;
            unitControl.hud.Status.SetMissionObjectivesState(active, hasObjectives, visible, tooltip);
        }

        private void OnDestroy() => Dispose();

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (client != null)
            {
                client.Mission.StateChanged -= OnStateChanged;
                client.Mission.DialogChanged -= OnDialogChanged;
                client.Mission.CameraMoveRequested -= OnCameraMoveRequested;
                client.Mission.SelectionRequested -= OnSelectionRequested;
            }
            if (process != null) process.Settings.Changed -= FollowLocale;
            CloseDialog();
            minimap?.SetMissionSideNames(null);
            matchNotices?.SetMissionSideNames(null);
            if (unitControl?.hud != null)
            {
                unitControl.hud.Status.ObjectivesClicked -= OnObjectivesToggleClicked;
                unitControl.hud.Status.SetMissionObjectivesState(active: false, hasObjectives: false, visible: false, string.Empty);
            }
            if (objectivesWindow != null && unitControl != null)
            {
                unitControl.HideWindow(objectivesWindow);
                objectivesWindow = null;
            }
            unplayableEntityIds.Clear();
            taggedUnplayableEntities.Clear();
            staleUnplayableEntities.Clear();
            markerModels.Clear();
            for (int i = 0; i < ownedMarkerAssets.Count; i++) C3GeneratedObject.Destroy(ownedMarkerAssets[i]);
            ownedMarkerAssets.Clear();
            markerResources?.Destroy();
            markerResources = null;
        }
    }
}
