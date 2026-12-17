// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3MapGenerator;
using C3Runtime;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;
using C3Replication;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace C3Presentation
{
    // The process's performance measurement, one per process: the player
    // entry starts it (C3ProcessEntry).
    [Preserve]
    internal sealed class C3PlayerPerformanceHost
    {
        private CancellationTokenSource? shutdown;
        private bool teardownComplete;
        private int exitCode;

        // Null when this process measures nothing.
        internal static C3PlayerPerformanceHost? Start(C3Process process)
        {
#if UNITY_EDITOR
            return null;
#else
            if (process.Settings.StartupFailed || !process.Config.Dev.PlayerPerformanceHost)
            {
                return null;
            }

            C3PlayerPerformanceOptions options;
            try
            {
                options = C3PlayerPerformanceOptions.Read(process.Config.Sources, process.UserData);
            }
            catch (C3CommandLineException exception)
            {
                Debug.LogError($"C3 player performance host: {exception.Message}");
                Application.Quit(2);
                return null;
            }

            try
            {
                EnsureRuntime();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                Application.Quit(2);
                return null;
            }

            C3PlayerPerformanceHost host = new();
            Application.runInBackground = true;
            host.shutdown = CancellationTokenSource.CreateLinkedTokenSource(
                process.Lifetime);
            Application.wantsToQuit += host.WantsToQuit;
            AppDomain.CurrentDomain.DomainUnload += host.DomainUnload;
            _ = host.RunAsync(process, options, host.shutdown.Token);
            return host;
#endif
        }

        // The menu the input flows play through, once the process entry
        // opens it.
        private readonly TaskCompletionSource<C3UIHost> menu = new();

        internal void MenuOpened(C3UIHost opened) => menu.TrySetResult(opened);

        // Lets go of Unity's quit hooks when the process entry ends.
        internal void End()
        {
            Application.wantsToQuit -= WantsToQuit;
            AppDomain.CurrentDomain.DomainUnload -= DomainUnload;
            shutdown?.Cancel();
            shutdown?.Dispose();
            shutdown = null;
        }

        private static void EnsureRuntime()
        {
            // C3EcsBootstrap ran.
            if (World.DefaultGameObjectInjectionWorld != null)
            {
                return;
            }

            if (World.All.Count != 0)
            {
                throw new InvalidOperationException(
                    "The C3 player host cannot initialize beside an existing ECS world.");
            }

            new C3EcsBootstrap().Initialize("C3 Player Process Infrastructure");
        }

        private async Task RunAsync(
            C3Process process,
            C3PlayerPerformanceOptions options,
            CancellationToken cancellationToken)
        {
            C3PlayerFrameSampler? sampler = null;
            IDisposable? settingsOverride = null;
            C3SettingsValues previousSettings = process.Settings.Current;
            bool keepMatchRunning = false;
            bool binaryProfileStarted = false;
            bool failureReported = false;
            C3Terrain.C3TerrainCameraController? profilingCamera = null;
            Func<Vector2, bool>? previousInputBlocked = null;
            Func<bool>? previousKeyboardBlocked = null;
            Stopwatch launchClock = Stopwatch.StartNew();
            // The game it measures in, left running with a match it keeps
            // running; the input flows play in the menu's.
            var session = C3Session.Create(process);
            if (!options.InputFlows) process.DebugWindow?.Attach(session);
            try
            {
                C3SettingsValues settings = options.SettingsPath.Length != 0
                    ? C3Settings.ApplyDisplayCommandLine(
                        process.Settings.Decode(File.ReadAllText(options.SettingsPath)), process.Config.CommandLine)
                    : previousSettings;
                if (options.RenderScaleSpecified)
                    settings.RenderScalePercent = options.RenderScalePercent;
                options.RenderScalePercent = settings.RenderScalePercent;
                settingsOverride = process.Settings.OverrideInMemory(settings, notifyChanges: true);
                process.Graphics.ApplyCurrent();
                if (options.SettingsPath.Length != 0)
                {
                    Vector2Int resolution = settings.RequestedResolution;
                    Screen.SetResolution(resolution.x, resolution.y, settings.ScreenMode);
                    await Awaitable.NextFrameAsync(cancellationToken);
                }
                var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as
                    UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset;
                if (pipeline == null && (options.RenderScalePercent != 100 || options.RenderPhases))
                {
                    throw new InvalidOperationException("Render scaling requires the URP pipeline.");
                }
                Debug.Log("C3 player performance host: launch started.");
                if (Profiler.supported)
                {
                    Profiler.enabled = false;
                }


                if (options.MatchScenario.Length != 0)
                {
                    await C3PlayerMatchMeasurement.RunAsync(session, options, cancellationToken);
                    return;
                }


                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = options.Uncapped ? -1 : 60;
                OfflineMatchLaunch launch = options.SyntheticCrossing
                    ? C3PresentationLaunch.CreateOffline(process,
                        new C3GeneratedWorldSource(
                            options.GameRoot,
                            process.Install,
                            CreateSyntheticCrossingMap()), record: false)
                    : throw new NotSupportedException("This build opens no original .map files.");
                if (options.Idle)
                {
                    launch = new OfflineMatchLaunch(
                        launch.Source,
                        launch.PresentationBuilder!,
                        server => DisableCombatForIdleCapture(server.World.EntityManager))
                    {
                        ServerOptions = launch.ServerOptions
                    };
                }
                C3Match match = await session.Match.LaunchAsync(
                    launch,
                    cancellationToken);
                launchClock.Stop();
                Debug.Log(
                    "C3 player performance host: match active after " +
                    $"{launchClock.Elapsed.TotalMilliseconds:F0} ms.");
                if (match.State != C3MatchState.Active)
                {
                    throw new InvalidOperationException(
                        $"The player match did not become active: {match.State}.");
                }

                if (options.Idle)
                {
                    profilingCamera = Camera.main?.GetComponent<C3Terrain.C3TerrainCameraController>();
                    if (profilingCamera != null)
                    {
                        previousInputBlocked = profilingCamera.IsInputBlocked;
                        previousKeyboardBlocked = profilingCamera.IsKeyboardBlocked;
                        profilingCamera.IsInputBlocked = static _ => true;
                        profilingCamera.IsKeyboardBlocked = static () => true;
                    }
                }

                GameObject samplerObject = new("C3 Player Frame Sampler");
                UnityEngine.Object.DontDestroyOnLoad(samplerObject);
                sampler = samplerObject.AddComponent<C3PlayerFrameSampler>();
                Camera samplingCamera = Camera.main ?? throw new InvalidOperationException("No profiling camera.");
                Vector3 cameraOrigin = samplingCamera.transform.position;
                Vector3 expectedCameraPosition = cameraOrigin;
                sampler.SamplingCamera = samplingCamera;
                if (options.CameraPan)
                    sampler.FrameSetup = (index, count) =>
                    {
                        float angle = index * (Mathf.PI * 2f / count);
                        expectedCameraPosition = cameraOrigin + new Vector3(
                            Mathf.Sin(angle) * 1.5f, 0f, (Mathf.Cos(angle) - 1f) * 1.5f);
                        samplingCamera.transform.position = expectedCameraPosition;
                    };
                OfflineMatch offlineMatch = (OfflineMatch)match;
                using EntityQuery authorityUnits = offlineMatch.Server.World.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3Unit>());
                using EntityQuery replicaUnits = offlineMatch.Client.World.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3Unit>());
                using EntityQuery renderEntities = offlineMatch.Client.World.EntityManager.CreateEntityQuery(
                    ComponentType.ReadOnly<C3PresentationRenderEntity>(),
                    ComponentType.ReadOnly<Unity.Rendering.MaterialMeshInfo>());
                int movedUnitCount = 0;
                Entity[] profiledUnits = Array.Empty<Entity>();
                float2[] initialPositions = Array.Empty<float2>();
                string[] phases = options.RenderPhases
                    ? new[] { "", "full-ssao", "no-ssao", "no-shadows", "no-reflection", "repeat" }
                    : new[] { "" };
                Action? validatePhaseCohort = null;
                foreach (string phase in phases)
                {
                    process.Graphics.FullResolutionSsao = phase == "full-ssao";
                    process.Graphics.SkipWaterReflection = phase == "no-reflection";
                    if (phase == "no-reflection")
                    {
                        Shader.SetGlobalTexture("_C3WaterReflectionTexture", Texture2D.blackTexture);
                    }
                    C3SettingsValues phaseValues = process.Settings.Current;
                    if (phase == "no-shadows")
                    {
                        phaseValues.ShadowSampling = C3ShadowSamplingStyle.Default;
                        phaseValues.ShadowQuality = C3ShadowQuality.Off;
                    }
                    if (phase == "no-ssao")
                        phaseValues.ScreenSpaceAmbientOcclusion = false;
                    using IDisposable? phaseSettings = options.RenderPhases
                        ? process.Settings.OverrideInMemory(phaseValues, notifyChanges: true)
                        : null;
                    var phaseCamera = Camera.main?.GetComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();
                    bool previousPostProcessing = phaseCamera != null && phaseCamera.renderPostProcessing;
                    bool previousStopNaN = phaseCamera != null && phaseCamera.stopNaN;
                    if (phaseCamera != null && phase == "no-urp-post")
                        phaseCamera.renderPostProcessing = false;
                    if (phaseCamera != null && phase == "no-nan")
                        phaseCamera.stopNaN = false;
                    try
                    {
                        Debug.Log($"C3 player performance host: starting phase '{phase}'.");
                        C3PlayerFrameSample[] frames = await sampler.CaptureAsync(
                            options.WarmupFrames,
                            options.SampleFrames,
                            () =>
                            {
                                if (options.CameraPan)
                                {
                                    expectedCameraPosition = cameraOrigin;
                                    samplingCamera.transform.position = cameraOrigin;
                                }
                                if (options.Idle)
                                {
                                    int authorityCount = authorityUnits.CalculateEntityCount();
                                    int replicaCount = replicaUnits.CalculateEntityCount();
                                    int renderCount = renderEntities.CalculateEntityCount();
                                    Camera camera = Camera.main ?? throw new InvalidOperationException("No profiling camera.");
                                    Vector3 cameraPosition = camera.transform.position;
                                    Quaternion cameraRotation = camera.transform.rotation;
                                    Matrix4x4 cameraProjection = camera.projectionMatrix;
                                    Debug.Log($"C3 player workload: phase={phase} authorityUnits={authorityCount} replicaUnits={replicaCount} " +
                                        $"renderEntities={renderCount} camera={cameraPosition} rotation={cameraRotation} " +
                                        $"fieldOfView={camera.fieldOfView:F5} renderScale={pipeline?.renderScale:F2}.");
                                    validatePhaseCohort?.Invoke();
                                    sampler.SampleValidation = () =>
                                    {
                                        int currentAuthorityCount = authorityUnits.CalculateEntityCount();
                                        int currentReplicaCount = replicaUnits.CalculateEntityCount();
                                        int currentRenderCount = renderEntities.CalculateEntityCount();
                                        if (currentAuthorityCount != authorityCount ||
                                            currentReplicaCount != replicaCount ||
                                            currentRenderCount != renderCount ||
                                            camera.transform.position != (options.CameraPan ? expectedCameraPosition : cameraPosition) ||
                                            camera.transform.rotation != cameraRotation ||
                                            camera.projectionMatrix != cameraProjection)
                                            throw new InvalidOperationException(
                                                $"The idle profiling workload or camera changed during capture: " +
                                                $"authorityUnits={authorityCount}->{currentAuthorityCount}, " +
                                                $"replicaUnits={replicaCount}->{currentReplicaCount}, " +
                                                $"renderEntities={renderCount}->{currentRenderCount}, " +
                                                $"camera={cameraPosition.ToString("F5")}->{camera.transform.position.ToString("F5")}, " +
                                                $"rotation={cameraRotation.ToString("F5")}->{camera.transform.rotation.ToString("F5")}.");
                                    };
                                }
                                validatePhaseCohort ??= sampler.SampleValidation;
                                binaryProfileStarted = BeginBinaryProfile(
                                    string.IsNullOrEmpty(phase) || string.IsNullOrEmpty(options.ProfilerLogPath)
                                        ? options.ProfilerLogPath
                                        : Path.ChangeExtension(options.ProfilerLogPath, phase + ".raw"));
                                movedUnitCount = options.SyntheticCrossing
                                    ? QueueSyntheticCrossing(
                                        (OfflineMatch)match,
                                        out profiledUnits,
                                        out initialPositions)
                                : options.Idle
                                    ? 0
                                    : QueueProfileMove(
                                        (OfflineMatch)match,
                                        options.ProfileOwner,
                                        out profiledUnits,
                                        out initialPositions);
                            },
                            cancellationToken);
                        Debug.Log("C3 player performance host: frame capture complete.");
                        EndBinaryProfile(binaryProfileStarted);
                        binaryProfileStarted = false;
                        if (((OfflineMatch)match).Client.World
                                .GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.IsReady != true)
                        {
                            throw new InvalidOperationException(
                                "The profiling client disconnected during frame capture.");
                        }
                        int positionChangedUnitCount = CountPositionChanges(
                            ((OfflineMatch)match).Server.World.EntityManager,
                            profiledUnits,
                            initialPositions);
                        C3PlayerPerformanceReport.WriteSuccess(process.Settings.Current,
                            options,
                            launchClock.Elapsed.TotalMilliseconds,
                            movedUnitCount,
                            positionChangedUnitCount,
                            frames,
                            phase);
                        Debug.Log(
                            $"C3 player frame report: {options.OutputPath} " +
                            $"({frames.Length} rendered frames, phase={phase}).");
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        C3PlayerPerformanceReport.WriteFailure(process.Settings.Current, options, exception, phase);
                        failureReported = true;
                        throw;
                    }
                    finally
                    {
                        if (phaseCamera != null)
                        {
                            phaseCamera.renderPostProcessing = previousPostProcessing;
                            phaseCamera.stopNaN = previousStopNaN;
                        }
                    }
                }

                if (!options.QuitAfterReport)
                {
                    keepMatchRunning = true;
                    return;
                }
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                exitCode = 1;
                Debug.LogException(exception);
                if (!failureReported)
                    C3PlayerPerformanceReport.WriteFailure(process.Settings.Current, options, exception);
            }
            finally
            {
                EndBinaryProfile(binaryProfileStarted);
                process.Graphics.FullResolutionSsao = false;
                process.Graphics.SkipWaterReflection = false;
                if (profilingCamera != null)
                {
                    profilingCamera.IsInputBlocked = previousInputBlocked;
                    profilingCamera.IsKeyboardBlocked = previousKeyboardBlocked;
                }
                if (sampler != null)
                {
                    UnityEngine.Object.Destroy(sampler.gameObject);
                }

                if (keepMatchRunning)
                {
                    DetachShutdownHandlers();
                }
                else
                {
                    try
                    {
                        C3MatchRuntime runtime = options.InputFlows && menu.Task.IsCompletedSuccessfully
                            ? menu.Task.Result.Session.Match
                            : session.Match;
                        await runtime.UnloadAsync();
                        session.Dispose();
                    }
                    catch (Exception exception)
                    {
                        exitCode = 1;
                        Debug.LogException(exception);
                    }

                    teardownComplete = true;
                    DetachShutdownHandlers();
                    settingsOverride?.Dispose();
                    process.Graphics.ApplyCurrent();
                    Application.Quit(exitCode);
                }
            }
        }

        internal static bool BeginBinaryProfile(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            if (!Profiler.supported)
            {
                throw new InvalidOperationException(
                    "The player does not support profiler capture.");
            }

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            Profiler.logFile = path;
            Profiler.enableBinaryLog = true;
            Profiler.enabled = true;
            return true;
        }

        internal static void EndBinaryProfile(bool started)
        {
            if (!started)
            {
                return;
            }

            Profiler.enabled = false;
            Profiler.enableBinaryLog = false;
            Profiler.logFile = string.Empty;
        }

        private static int QueueProfileMove(
            OfflineMatch match,
            int profileOwner,
            out Entity[] profiledUnits,
            out float2[] initialPositions)
        {
            EntityManager entityManager = match.Server.World.EntityManager;
            using EntityQuery query = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Unit>(),
                ComponentType.ReadOnly<C3UnitLocomotion>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> entities = query.ToEntityArray(
                Allocator.Temp);

            List<WorldEntityId> unitIds = new(entities.Length);
            List<Entity> selectedEntities = new(entities.Length);
            List<float2> selectedPositions = new(entities.Length);
            float2 center = float2.zero;
            uint? fallbackOwner = null;
            foreach (Entity entity in entities)
            {
                WorldEntityOwner owner = entityManager.GetComponentData<
                    WorldEntityOwner>(entity);
                fallbackOwner ??= owner.SlotId.Value;
                if (owner.SlotId.Value != (uint)profileOwner)
                {
                    continue;
                }

                unitIds.Add(entityManager.GetComponentData<
                    WorldEntityIdentity>(entity).Id);
                float2 position = entityManager.GetComponentData<
                    LocalTransform>(entity).Position.xz;
                selectedEntities.Add(entity);
                selectedPositions.Add(position);
                center += position;
            }

            if (unitIds.Count == 0)
            {
                if (!fallbackOwner.HasValue)
                {
                    throw new InvalidOperationException(
                        "The map contains no movable units.");
                }

                profileOwner = checked((int)fallbackOwner.Value);
                foreach (Entity entity in entities)
                {
                    WorldEntityOwner owner = entityManager.GetComponentData<
                        WorldEntityOwner>(entity);
                    if (owner.SlotId.Value != fallbackOwner.Value)
                        continue;
                    unitIds.Add(entityManager.GetComponentData<
                        WorldEntityIdentity>(entity).Id);
                    float2 position = entityManager.GetComponentData<
                        LocalTransform>(entity).Position.xz;
                    selectedEntities.Add(entity);
                    selectedPositions.Add(position);
                    center += position;
                }
            }

            center /= unitIds.Count;
            profiledUnits = selectedEntities.ToArray();
            initialPositions = selectedPositions.ToArray();
            // Drive benchmark units as a server-side scenario, just like the
            // synthetic crossing. Changing the connected player's identity
            // invalidates its economy/resource stream and disconnects it.
            using EntityQuery timeQuery = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3SimulationClock>());
            ulong commandTick = timeQuery.GetSingleton<C3SimulationClock>().Tick + 1UL;
            if (!C3AuthorityCommandQueue.TryEnqueueFormation(
                    entityManager,
                    (uint)profileOwner,
                    unitIds,
                    center + new float2(35f, 0f),
                    new float2(1f, 0f),
                    commandTick))
            {
                throw new InvalidOperationException(
                    "Profile move command was rejected.");
            }

            Debug.Log(
                $"C3 player performance host queued {unitIds.Count} units " +
                $"owned by player {profileOwner}.");
            return unitIds.Count;
        }

        private static void DisableCombatForIdleCapture(EntityManager entities)
        {
            using EntityQuery query = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3CombatPolicy>());
            using NativeArray<Entity> units = query.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in units)
            {
                C3OrderCommands.SetCombatPolicy(entities, unit, C3CombatPolicyFlags.Peace);
                C3OrderCommands.Stop(entities, unit);
                if (entities.HasBuffer<C3CombatStateRequest>(unit))
                {
                    // Genesis can queue EnableAttack; the owner applies this after it.
                    entities.GetBuffer<C3CombatStateRequest>(unit).Add(new C3CombatStateRequest
                    {
                        Kind = C3CombatStateRequestKind.DisableAttack
                    });
                }
            }
        }

        private static GeneratedMap CreateSyntheticCrossingMap()
        {
            const int sideLength = 100;
            const float spacing = 0.75f;
            const float innerX = 40.75f;
            const float minimumZ = -37.125f;
            MapParameters parameters = new(MapParameters.DefaultSeed, 2);
            const int cells = 256;
            List<GeneratedStartingUnit> units = new(sideLength * sideLength * 2);
            for (int row = 0; row < sideLength; row++)
            {
                float z = minimumZ + row * spacing;
                for (int column = 0; column < sideLength; column++)
                {
                    float offset = column * spacing;
                    units.Add(new GeneratedStartingUnit(
                        1,
                        "peaukr",
                        -innerX - offset,
                        0f,
                        z));
                    units.Add(new GeneratedStartingUnit(
                        2,
                        "peaukr",
                        innerX + offset,
                        0f,
                        z));
                }
            }

            return new GeneratedMap
            {
                Parameters = parameters,
                Width = cells,
                Height = cells,
                MaskName = "synthetic-crossing",
                PlayerSpawns = new[]
                {
                    new GeneratorVector2(-77.875f, 0f),
                    new GeneratorVector2(77.875f, 0f)
                },
                Heights = new float[
                    cells + 1,
                    cells + 1],
                Tiles = new TileRecord[
                    cells,
                    cells],
                StartingUnits = units,
                EnvironmentObjects = new[]
                {
                    new GeneratedEnvironmentObject(
                        "buildings",
                        "ukrcen",
                        0f,
                        0f,
                        0f,
                        -1f,
                        0f,
                        0.5f,
                        0.5f,
                        0.5f)
                },
                Collision = new byte[
                    cells * 2,
                    cells * 2]
            };
        }

        private static int QueueSyntheticCrossing(
            OfflineMatch match,
            out Entity[] profiledUnits,
            out float2[] initialPositions)
        {
            EntityManager entityManager = match.Server.World.EntityManager;
            using EntityQuery query = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Unit>(),
                ComponentType.ReadOnly<C3UnitLocomotion>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> entities = query.ToEntityArray(
                Allocator.Temp);

            List<WorldEntityId> leftIds = new(10000);
            List<WorldEntityId> rightIds = new(10000);
            List<Entity> selectedEntities = new(20000);
            List<float2> selectedPositions = new(20000);
            foreach (Entity entity in entities)
            {
                uint owner = entityManager.GetComponentData<WorldEntityOwner>(
                    entity).SlotId.Value;
                List<WorldEntityId>? ids = owner switch
                {
                    1 => leftIds,
                    2 => rightIds,
                    _ => null
                };
                if (ids == null)
                {
                    continue;
                }

                ids.Add(entityManager.GetComponentData<WorldEntityIdentity>(
                    entity).Id);
                selectedEntities.Add(entity);
                selectedPositions.Add(entityManager.GetComponentData<
                    LocalTransform>(entity).Position.xz);
            }

            if (leftIds.Count != 10000 || rightIds.Count != 10000)
            {
                throw new InvalidOperationException(
                    "Synthetic crossing expected 10,000 movable units per " +
                    $"side, found {leftIds.Count} and {rightIds.Count}.");
            }

            using EntityQuery timeQuery = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3SimulationClock>());
            ulong commandTick = timeQuery.GetSingleton<C3SimulationClock>().Tick +
                1UL;

            bool leftAccepted = C3AuthorityCommandQueue.TryEnqueueFormation(
                entityManager,
                1,
                leftIds,
                new float2(77.875f, 0f),
                new float2(1f, 0f),
                commandTick);
            bool rightAccepted = C3AuthorityCommandQueue.TryEnqueueFormation(
                entityManager,
                2,
                rightIds,
                new float2(-77.875f, 0f),
                new float2(-1f, 0f),
                commandTick);
            if (!leftAccepted || !rightAccepted)
            {
                throw new InvalidOperationException(
                    "Synthetic crossing formation command was rejected.");
            }

            profiledUnits = selectedEntities.ToArray();
            initialPositions = selectedPositions.ToArray();
            Debug.Log(
                "C3 player performance host queued synthetic crossing for " +
                "10,000 units per side.");
            return profiledUnits.Length;
        }

        private static int CountPositionChanges(
            EntityManager entityManager,
            Entity[] entities,
            float2[] initialPositions)
        {
            int changed = 0;
            for (int index = 0; index < entities.Length; index++)
            {
                Entity entity = entities[index];
                if (!entityManager.Exists(entity))
                {
                    continue;
                }

                float2 position = entityManager.GetComponentData<
                    LocalTransform>(entity).Position.xz;
                if (math.distancesq(position, initialPositions[index]) >
                    0.000001f)
                {
                    changed++;
                }
            }

            return changed;
        }

        private void DetachShutdownHandlers()
        {
            Application.wantsToQuit -= WantsToQuit;
            AppDomain.CurrentDomain.DomainUnload -= DomainUnload;
            shutdown?.Dispose();
            shutdown = null;
        }

        private bool WantsToQuit()
        {
            if (teardownComplete)
            {
                return true;
            }

            shutdown?.Cancel();
            return false;
        }

        private void DomainUnload(object sender, EventArgs eventArgs)
        {
            shutdown?.Cancel();
        }
    }

    internal sealed class C3PlayerPerformanceOptions
    {
        public string GameRoot { get; private set; } = string.Empty;
        public string MapPath { get; private set; } = string.Empty;
        public string OutputPath { get; private set; } = string.Empty;
        public string ProfilerLogPath { get; private set; } = string.Empty;
        public string SettingsPath { get; private set; } = string.Empty;
        public int RenderScalePercent { get; internal set; }
        public bool RenderScaleSpecified { get; private set; }
        public int WarmupFrames { get; private set; }
        public int SampleFrames { get; private set; }
        public int ProfileOwner { get; private set; }
        public bool SyntheticCrossing { get; private set; }
        public bool Idle { get; private set; }
        public bool RenderPhases { get; private set; }
        public bool CameraPan { get; private set; }
        public bool QuitAfterReport { get; private set; }

        // Whole-army battle4-style melee driven through the client gateway.
        public bool Melee { get; private set; }

        // A saved match continued on the child server under a scripted
        // workload and camera (C3PlayerMatchMeasurement).
        public string MatchScenario { get; private set; } = string.Empty;
        public string CameraScript { get; private set; } = string.Empty;
        public string MatchFile { get; private set; } = string.Empty;
        public ulong? ContinueTick { get; private set; }
        public string Speed { get; private set; } = string.Empty;
        public float2? MeleeTarget { get; private set; }
        public float2? CameraFocus { get; private set; }

        // The child server executable for -c3-melee; empty runs in-process.
        public string ServerExecutable { get; private set; } = string.Empty;
        public int FixtureSupply { get; private set; }
        public int MeasureSeconds { get; private set; }
        public string ScreenshotPath { get; private set; } = string.Empty;

        // Selection and command flows through the Input System on -c3-map.
        public bool InputFlows { get; private set; }
        public int FlowSeconds { get; private set; }

        // The flows to report, comma separated; empty reports every flow.
        public string[] Flows { get; private set; } = Array.Empty<string>();

        // Input flows run at the default settings' frame cap unless uncapped.
        public bool Uncapped { get; private set; }

        private static float2? Point(string value, string argument, string name)
        {
            if (value.Length == 0) return null;
            string[] coordinates = value.Split(',');
            if (coordinates.Length != 2 ||
                !float.TryParse(coordinates[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(coordinates[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) ||
                !math.isfinite(x) || !math.isfinite(z))
                throw new C3CommandLineException(argument, $"{name} must be finite world coordinates x,z.");
            return new float2(x, z);
        }

        public static C3PlayerPerformanceOptions Read(C3ConfigSources sources, C3UserData userData)
        {
            C3DevFlags dev = C3Config.Bind<C3DevFlags>(sources);
            string gameRoot = C3Config.Bind<C3ServerConfig>(sources).GameRoot;
            C3MatchInput matchInput = C3Config.Bind<C3MatchInput>(sources);
            string mapFile = matchInput.MapFile;
            // A match server script (-c3-script) plays the match in place of a scenario's orders.
            string scenario = dev.MatchScenario.Length == 0 && dev.Script.Length != 0 ? "script" : dev.MatchScenario;
            bool otherModes = dev.SyntheticCrossing || dev.Melee || dev.InputFlows || scenario.Length != 0;
            if (dev.CameraPan && (!dev.Idle || otherModes))
                throw new C3CommandLineException("-c3-camera-pan",
                    "-c3-camera-pan requires -c3-idle without other measurement modes.");
            if (dev.RenderPhases && (!dev.Idle || otherModes))
                throw new C3CommandLineException("-c3-render-phases",
                    "-c3-render-phases requires -c3-idle without other measurement modes.");
            if (gameRoot.Length == 0)
                throw new C3CommandLineException("-c3-game-root", "The performance host needs a game root.");
            if (scenario.Length != 0 && (matchInput.MatchFile.Length == 0 || dev.ServerProcess.Length == 0))
                throw new C3CommandLineException("-c3-match-scenario",
                    "-c3-match-scenario needs -c3-match and -c3-server-process.");
            if (!dev.SyntheticCrossing && scenario.Length == 0 && mapFile.Length == 0)
                throw new C3CommandLineException("-c3-map-file", "The performance host needs a map file.");
            float2? meleeTarget = Point(dev.MeleeTarget, "-c3-melee-target", "The melee target");
            float2? cameraFocus = Point(dev.CameraFocus, "-c3-camera-focus", "The camera focus");
            int renderScale = dev.RenderScalePercent ?? 100;
            if (renderScale % 5 != 0)
                throw new C3CommandLineException("-c3-render-scale-percent", "Render scale must use 5 percent steps.");
            string output = dev.FrameReport.Length != 0 ? dev.FrameReport
                : dev.Output.Length != 0 ? dev.Output
                : userData.FrameReport;
            return new C3PlayerPerformanceOptions
            {
                GameRoot = gameRoot,
                RenderScalePercent = renderScale,
                RenderScaleSpecified = dev.RenderScalePercent != null,
                SettingsPath = dev.SettingsFile,
                MapPath = dev.SyntheticCrossing ? "synthetic-crossing" : mapFile,
                OutputPath = Path.GetFullPath(output),
                ProfilerLogPath = dev.ProfilerLogFile,
                WarmupFrames = dev.WarmupFrames,
                SampleFrames = dev.SampleFrames,
                ProfileOwner = dev.ProfileOwner,
                SyntheticCrossing = dev.SyntheticCrossing,
                Idle = dev.Idle,
                RenderPhases = dev.RenderPhases,
                CameraPan = dev.CameraPan,
                QuitAfterReport = dev.PlayerQuit,
                Melee = dev.Melee,
                MatchScenario = scenario,
                CameraScript = dev.CameraScript,
                MatchFile = matchInput.MatchFile.Length == 0 ? string.Empty : Path.GetFullPath(matchInput.MatchFile),
                ContinueTick = matchInput.ContinueTick is { } tick ? (ulong)tick : null,
                Speed = dev.Speed,
                MeleeTarget = meleeTarget,
                CameraFocus = cameraFocus,
                // "self" is this player's own executable.
                ServerExecutable = dev.ServerProcess.Equals("self", StringComparison.OrdinalIgnoreCase)
                    ? sources.CommandLine.Executable
                    : dev.ServerProcess.Length == 0 ? string.Empty : Path.GetFullPath(dev.ServerProcess),
                FixtureSupply = dev.FixtureSupply ?? 1000000,
                MeasureSeconds = dev.MeasureSeconds,
                ScreenshotPath = dev.Screenshot.Length == 0 ? string.Empty : Path.GetFullPath(dev.Screenshot),
                InputFlows = dev.InputFlows,
                FlowSeconds = dev.FlowSeconds,
                Flows = dev.Flows.Split(',', StringSplitOptions.RemoveEmptyEntries),
                Uncapped = dev.Uncapped
            };
        }
    }

    internal sealed class C3PlayerFrameSampler : MonoBehaviour
    {
        private readonly FrameTiming[] timing = new FrameTiming[1];
        private TaskCompletionSource<C3PlayerFrameSample[]>? completion;
        private CancellationToken cancellationToken;
        private int warmupFrames;
        private int sampleFrames;
        private Action? afterWarmup;
        public Action? SampleValidation { get; set; }
        public Action<int, int>? FrameSetup { get; set; }
        public Camera? SamplingCamera { get; set; }

        public Task<C3PlayerFrameSample[]> CaptureAsync(
            int requestedWarmupFrames,
            int requestedSampleFrames,
            Action requestedAfterWarmup,
            CancellationToken requestedCancellationToken)
        {
            if (completion != null)
            {
                throw new InvalidOperationException(
                    "Frame capture is already running.");
            }

            warmupFrames = requestedWarmupFrames;
            sampleFrames = requestedSampleFrames;
            afterWarmup = requestedAfterWarmup;
            cancellationToken = requestedCancellationToken;
            completion = new TaskCompletionSource<C3PlayerFrameSample[]>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            StartCoroutine(Capture());
            return completion.Task;
        }

        private IEnumerator Capture()
        {
            TaskCompletionSource<C3PlayerFrameSample[]>? capture = completion;
            if (capture is null)
            {
                yield break;
            }

            for (int index = 0; index < warmupFrames; index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    capture.TrySetCanceled(cancellationToken);
                    yield break;
                }

                try { FrameSetup?.Invoke(index, warmupFrames); }
                catch (Exception exception)
                {
                    capture.TrySetException(exception);
                    yield break;
                }
                yield return null;
            }

            try
            {
                afterWarmup?.Invoke();
            }
            catch (Exception exception)
            {
                capture.TrySetException(exception);
                yield break;
            }

            C3PlayerFrameSample[] samples = new C3PlayerFrameSample[sampleFrames];
            for (int index = 0; index < samples.Length; index++)
            {
                try { FrameSetup?.Invoke(index, samples.Length); }
                catch (Exception exception)
                {
                    capture.TrySetException(exception);
                    yield break;
                }
                FrameTimingManager.CaptureFrameTimings();
                // Read the completed frame on the next update, including in
                // batch editors where WaitForEndOfFrame never resumes.
                yield return null;
                if (cancellationToken.IsCancellationRequested)
                {
                    capture.TrySetCanceled(cancellationToken);
                    yield break;
                }

                try
                {
                    Profiler.BeginSample("C3 Player Workload Validation");
                    SampleValidation?.Invoke();
                }
                catch (Exception exception)
                {
                    capture.TrySetException(exception);
                    yield break;
                }
                finally
                {
                    Profiler.EndSample();
                }
                uint timingCount = FrameTimingManager.GetLatestTimings(
                    1,
                    timing);
                samples[index] = new C3PlayerFrameSample
                {
                    frameDeltaMilliseconds = Time.unscaledDeltaTime * 1000f,
                    hasFrameTiming = timingCount != 0,
                    cameraPosition = SamplingCamera != null ? SamplingCamera.transform.position : Vector3.zero,
                    cpuFrameMilliseconds = timingCount == 0
                        ? 0f
                        : (float)timing[0].cpuFrameTime,
                    mainThreadMilliseconds = timingCount == 0
                        ? 0f
                        : (float)timing[0].cpuMainThreadFrameTime,
                    mainThreadPresentWaitMilliseconds = timingCount == 0
                        ? 0f
                        : (float)timing[0].cpuMainThreadPresentWaitTime,
                    renderThreadMilliseconds = timingCount == 0
                        ? 0f
                        : (float)timing[0].cpuRenderThreadFrameTime,
                    gpuFrameMilliseconds = timingCount == 0
                        ? 0f
                        : (float)timing[0].gpuFrameTime
                };
            }

            completion = null;
            capture.TrySetResult(samples);
        }
    }

    [Serializable]
    internal sealed class C3PlayerFrameSample
    {
        public float frameDeltaMilliseconds;
        public bool hasFrameTiming;
        public Vector3 cameraPosition;
        public float cpuFrameMilliseconds;
        public float mainThreadMilliseconds;
        public float mainThreadPresentWaitMilliseconds;
        public float renderThreadMilliseconds;
        public float gpuFrameMilliseconds;
    }

    [Serializable]
    internal sealed class C3PlayerTimingSummary
    {
        public int sampleCount;
        public int availableFrameTimingCount;
        public float meanMilliseconds;
        public float medianMilliseconds;
        public float p90Milliseconds;
        public float p95Milliseconds;
        public float maxMilliseconds;
    }

    [Serializable]
    internal sealed class C3PlayerPerformanceReport
    {
        public string status = string.Empty;
        public string failure = string.Empty;
        public string gameRoot = string.Empty;
        public string mapPath = string.Empty;
        public double launchMilliseconds;
        public bool initialReplicaBindingComplete;
        public bool gpuUploadBarrierComplete;
        public int warmupFrames;
        public int sampleFrames;
        public int profileOwner;
        public int movedUnitCount;
        public int positionChangedUnitCount;
        public int screenWidth;
        public int screenHeight;
        public string screenMode = string.Empty;
        public string phase = string.Empty;
        public bool cameraPan;
        public bool screenSpaceAmbientOcclusion;
        public bool fastApproximateAntiAliasing;
        public int renderScalePercent;
        public bool developmentBuild;
        public string unityVersion = string.Empty;
        public string productName = string.Empty;
        public string applicationVersion = string.Empty;
        public string operatingSystem = string.Empty;
        public string graphicsDevice = string.Empty;
        public string graphicsDeviceType = string.Empty;
        public string processor = string.Empty;
        public C3PlayerTimingSummary frameDelta = new();
        public C3PlayerTimingSummary cpuFrame = new();
        public C3PlayerTimingSummary mainThread = new();
        public C3PlayerTimingSummary mainThreadPresentWait = new();
        public C3PlayerTimingSummary renderThread = new();
        public C3PlayerTimingSummary gpuFrame = new();
        public C3PlayerFrameSample[] frames = Array.Empty<C3PlayerFrameSample>();

        public static void WriteSuccess(
            C3SettingsValues settings,
            C3PlayerPerformanceOptions options,
            double launchMilliseconds,
            int movedUnitCount,
            int positionChangedUnitCount,
            C3PlayerFrameSample[] frames,
            string phase = "")
        {
            C3PlayerPerformanceReport report = Create(settings, options);
            report.status = "success";
            report.phase = phase;
            report.launchMilliseconds = launchMilliseconds;
            report.movedUnitCount = movedUnitCount;
            report.positionChangedUnitCount = positionChangedUnitCount;
            report.initialReplicaBindingComplete = true;
            report.gpuUploadBarrierComplete = true;
            report.frames = frames;
            report.frameDelta = Summarize(frames, sample =>
                sample.frameDeltaMilliseconds, frames.Length);
            report.cpuFrame = Summarize(frames, sample =>
                sample.cpuFrameMilliseconds, CountAvailable(frames));
            report.mainThread = Summarize(frames, sample =>
                sample.mainThreadMilliseconds, CountAvailable(frames));
            report.mainThreadPresentWait = Summarize(frames, sample =>
                sample.mainThreadPresentWaitMilliseconds, CountAvailable(frames));
            report.renderThread = Summarize(frames, sample =>
                sample.renderThreadMilliseconds, CountAvailable(frames));
            C3PlayerFrameSample[] gpuFrames = Array.FindAll(frames,
                sample => sample.hasFrameTiming && sample.gpuFrameMilliseconds > 0f);
            report.gpuFrame = Summarize(gpuFrames, sample =>
                sample.gpuFrameMilliseconds, gpuFrames.Length);
            Write(string.IsNullOrEmpty(phase)
                ? options.OutputPath
                : Path.ChangeExtension(options.OutputPath, phase + ".json"), report);
        }

        public static void WriteFailure(
            C3SettingsValues settings,
            C3PlayerPerformanceOptions options,
            Exception exception,
            string phase = "")
        {
            if (options == null)
            {
                return;
            }

            C3PlayerPerformanceReport report = Create(settings, options);
            report.phase = phase;
            report.status = "failure";
            report.failure = exception.ToString();
            Write(string.IsNullOrEmpty(phase)
                ? options.OutputPath
                : Path.ChangeExtension(options.OutputPath, phase + ".json"), report);
        }

        private static C3PlayerPerformanceReport Create(
            C3SettingsValues settings,
            C3PlayerPerformanceOptions options) =>
            new()
            {
                gameRoot = options.GameRoot,
                mapPath = options.MapPath,
                warmupFrames = options.WarmupFrames,
                sampleFrames = options.SampleFrames,
                profileOwner = options.ProfileOwner,
                cameraPan = options.CameraPan,
                screenWidth = Screen.width,
                screenHeight = Screen.height,
                screenMode = Screen.fullScreenMode.ToString(),
                renderScalePercent = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline is
                    UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset pipeline
                        ? Mathf.RoundToInt(pipeline.renderScale * 100)
                        : options.RenderScalePercent,
                screenSpaceAmbientOcclusion = settings.ScreenSpaceAmbientOcclusion,
                fastApproximateAntiAliasing = settings.FastApproximateAntiAliasing,
                developmentBuild = Debug.isDebugBuild,
                unityVersion = Application.unityVersion,
                productName = Application.productName,
                applicationVersion = Application.version,
                operatingSystem = SystemInfo.operatingSystem,
                graphicsDevice = SystemInfo.graphicsDeviceName,
                graphicsDeviceType = SystemInfo.graphicsDeviceType.ToString(),
                processor = SystemInfo.processorType
            };

        private static int CountAvailable(C3PlayerFrameSample[] frames)
        {
            int count = 0;
            foreach (C3PlayerFrameSample frame in frames)
            {
                if (frame.hasFrameTiming)
                {
                    count++;
                }
            }

            return count;
        }

        private static C3PlayerTimingSummary Summarize(
            C3PlayerFrameSample[] frames,
            Func<C3PlayerFrameSample, float> selector,
            int availableCount)
        {
            List<float> values = new(frames.Length);
            foreach (C3PlayerFrameSample frame in frames)
            {
                if (availableCount == frames.Length || frame.hasFrameTiming)
                {
                    values.Add(selector(frame));
                }
            }

            values.Sort();
            float total = 0f;
            foreach (float value in values)
            {
                total += value;
            }

            return new C3PlayerTimingSummary
            {
                sampleCount = values.Count,
                availableFrameTimingCount = availableCount,
                meanMilliseconds = values.Count == 0 ? 0f : total / values.Count,
                medianMilliseconds = Percentile(values, 0.5f),
                p90Milliseconds = Percentile(values, 0.9f),
                p95Milliseconds = values.Count == 0
                    ? 0f
                    : values[Mathf.CeilToInt((values.Count - 1) * 0.95f)],
                maxMilliseconds = values.Count == 0 ? 0f : values[^1]
            };
        }

        private static float Percentile(List<float> values, float percentile) =>
            values.Count == 0
                ? 0f
                : values[Mathf.CeilToInt((values.Count - 1) * percentile)];

        private static void Write(string outputPath, C3PlayerPerformanceReport report)
        {
            string directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(outputPath, JsonUtility.ToJson(report, true));
        }
    }
}
