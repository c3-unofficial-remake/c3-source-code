// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Clouds;
using C3LensFlares;
using C3Rendering;
using C3Runtime;
using C3Sky;
using C3Stars;
using Unity.Burst;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using Random = Unity.Mathematics.Random;

namespace C3Presentation
{
    internal struct C3EnvironmentClock : IComponentData
    {
        public long InitialDateTimeTicks;
        public long DateTimeTicks;
        // The clock runs from this date at this match time, in simulation
        // seconds: the map's start at the match's start until a world edit.
        public long AnchorDateTimeTicks;
        public double AnchorSeconds;
        public float SpeedFactor;
        public byte EnvironmentActive;
        public byte ClockEnabled;
        // The map's own start hour (WorldEnvironmentBlueprint.Hour), which
        // the sky takes over MGraphics' fixed hour.
        public byte HourSet;
        public float Hour;
        // The clock anchor (C3WorldSky.AnchorHour and HourTick), kept apart
        // from Hour so cycle or speed edits never alter the map's own hour.
        public byte AnchorHourSet;
        public float AnchorHour;
        public ulong HourTick;
    }

    internal struct C3StarRuntimeState : IComponentData
    {
        public C3StarState Value;
    }

    internal struct C3InitialStarState : IComponentData
    {
        public C3StarState Value;
    }

    [MaterialProperty("_C3StarDirection")]
    internal struct C3StarDirection : IComponentData
    {
        public float4 Value;
    }

    [MaterialProperty("_C3StarColor")]
    internal struct C3StarColor : IComponentData
    {
        public float4 Value;
    }

    [MaterialProperty("_C3StarSeed")]
    internal struct C3StarSeed : IComponentData
    {
        public float4 Value;
    }

    internal struct C3CloudRuntimeEntityState : IComponentData
    {
        public C3CloudState Value;
    }

    [MaterialProperty("_C3CloudCenter")]
    internal struct C3CloudCenter : IComponentData
    {
        public float4 Value;
    }

    [MaterialProperty("_C3CloudShape")]
    internal struct C3CloudShape : IComponentData
    {
        public float4 Value;
    }

    [MaterialProperty("_C3CloudMotion")]
    internal struct C3CloudMotion : IComponentData
    {
        public float4 Value;
    }

    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(C3Replication.C3ClientTemporalSamplingSystem))]
    public sealed partial class C3EnvironmentEntitiesGraphicsSystem : SystemBase
    {
        private const float HoursPerDay = 24f;
        private const float SecondsPerHour = 60f * 60f;
        private static readonly int CloudDriftId = Shader.PropertyToID("_C3CloudDrift");

        private readonly List<Entity> renderEntities = new();
        private readonly List<Entity> starEntities = new();
        private readonly List<Entity> cloudEntities = new();
        private readonly List<BatchMaterialID> materialIds = new();
        private readonly List<BatchMeshID> meshIds = new();
        private EntitiesGraphicsSystem? graphics;
        private C3MapEnvironment? environment;
        private C3SkyInstance? sky;
        private C3StarInstance? stars;
        private C3CloudInstance? clouds;
        private C3FogClouds? fogClouds;
        private Mesh? starMesh;
        private Mesh? cloudMesh;
        private Entity clockEntity;
        private Entity skyEntity;
        private MaterialMeshInfo starBinding;
        private MaterialMeshInfo[]? cloudBindings;
        private C3CloudSpawnDefinition[]? cloudSpawnDefinitions;
        private C3RenderPipelineInstance? rendering;
        private Light? sunFlareSource;
        private Light? moonFlareSource;
        private Random starRandom;
        private int activeStarCount;
        private C3CloudSchedule? schedule;
        private int occupiedClouds;
        private bool configured;
        private bool presentationActive;
        private double frameSeconds;
        private readonly C3WindTravel cloudWind = new();
        private readonly C3WindTravel fogWind = new(fog: true);

        public bool EnvironmentActive
        {
            get
            {
                if (!configured || !EntityManager.Exists(clockEntity))
                {
                    return false;
                }

                return EntityManager.GetComponentData<C3EnvironmentClock>(
                    clockEntity).EnvironmentActive != 0;
            }
        }

        // The original's wind X and Z as the sky shows it now (C3Weather);
        // zero while the map's air is off and no sky came.
        public float2 Wind { get; private set; }
        // The gust the wind carries now, a factor of its force.
        public float Gust { get; private set; } = 1f;

        // The day/night cycle, its speed in game seconds a second, and the
        // original's weather, 0 to 99.
        public bool CycleEnabled => Clock().ClockEnabled != 0;
        public float ClockSpeed => Clock().SpeedFactor;
        public float? Hour => Clock() is { HourSet: not 0 } clock ? clock.Hour : null;
        public int Weather => clouds?.Weather ?? environment?.Air.Weather ?? 0;
        // The sky's precipitation strength (C3WorldEdit.MaximumPrecipitation),
        // and the strength it shows now, eased and drawn (C3Weather).
        public int Precipitation { get; private set; }
        public float ShownPrecipitation { get; private set; }
        // The cloud level the sky shows now, eased (C3Weather).
        private float shownClouds = -1f;
        // The storm's strikes, whose flash the light takes.
        internal C3LightningSystem? Lightning { get; set; }

        private int ticksPerSecond;
        private bool skyApplied;
        // The server's sky, which the weather shown is drawn from each frame.
        private C3World.C3WorldSky? weatherSky;
        // The sky the weather shown comes from: the server's, or the map's
        // until it comes.
        internal C3World.C3WorldSky ShownSky => weatherSky ??
            new C3World.C3WorldSky { Wind = Wind, Weather = Weather, Precipitation = Precipitation };
        internal int TicksPerSecond => ticksPerSecond;

        // The sky the match sends, and the one a script holds over it until
        // it lets go. The held one shows again whenever the match's comes,
        // so one held before the clock exists shows once it does.
        private (C3World.C3WorldSky Sky, ulong Tick)? sent, held;

        public void Apply(C3World.C3WorldSky sky, ulong tick)
        {
            sent = (sky, tick);
            (C3World.C3WorldSky Sky, ulong Tick) shown = held ?? (sky, tick);
            Show(shown.Sky, shown.Tick);
        }

        // Shows the sky instead of the one the match sends, a replay's
        // script's for its film: only what this client draws changes. Null
        // lets go, and the match's own shows again.
        internal void Hold(C3World.C3WorldSky? sky, ulong tick)
        {
            held = sky is { } holding ? (holding, tick) : null;
            if (held is { } shown) Show(shown.Sky, shown.Tick);
            else if (sent is { } own) Show(own.Sky, own.Tick);
        }

        // The sky the match sent last, held or not.
        internal C3World.C3WorldSky? Sent => sent?.Sky;

        private void Show(C3World.C3WorldSky sky, ulong tick)
        {
            weatherSky = sky;
            Precipitation = sky.Precipitation;
            UpdateWeather();
            if (!configured || !EntityManager.Exists(clockEntity)) return;
            C3EnvironmentClock clock = Clock();
            bool ownHour = sky.Hour is { } set ? clock.HourSet == 0 || clock.Hour != set : clock.HourSet != 0;
            bool anchor = clock.HourTick != sky.HourTick ||
                (sky.AnchorHour is { } anchored ? clock.AnchorHourSet == 0 || clock.AnchorHour != anchored : clock.AnchorHourSet != 0);
            if (!ownHour && !anchor && (clock.ClockEnabled != 0) == sky.Cycle && clock.SpeedFactor == sky.ClockSpeed) return;
            double seconds = Seconds(anchor ? Math.Min(sky.HourTick, tick) : tick);
            clock.AnchorDateTimeTicks = DateTimeAt(clock, seconds);
            clock.AnchorSeconds = seconds;
            if (anchor)
            {
                DateTime day = new DateTime(clock.AnchorDateTimeTicks).Date;
                clock.AnchorDateTimeTicks = sky.AnchorHour is { } hours
                    ? day.AddHours(WrapHours(hours)).Ticks
                    : day.Add(new DateTime(clock.InitialDateTimeTicks).TimeOfDay).Ticks;
                clock.AnchorHourSet = sky.AnchorHour.HasValue ? (byte)1 : (byte)0;
                if (sky.AnchorHour is { } a) clock.AnchorHour = a;
                clock.HourTick = sky.HourTick;
            }
            if (ownHour)
            {
                clock.HourSet = sky.Hour.HasValue ? (byte)1 : (byte)0;
                if (sky.Hour is { } h) clock.Hour = h;
            }
            clock.ClockEnabled = sky.Cycle ? (byte)1 : (byte)0;
            clock.SpeedFactor = sky.ClockSpeed;
            skyApplied = true;
            EntityManager.SetComponentData(clockEntity, clock);
            if (presentationActive) UpdateClock(true);
        }

        // The next sky sets its hour again, as the first from a new source.
        public void ForgetHour()
        {
            if (!configured || !EntityManager.Exists(clockEntity)) return;
            C3EnvironmentClock clock = Clock();
            clock.HourTick = ulong.MaxValue;
            EntityManager.SetComponentData(clockEntity, clock);
        }

        public void StartHour(float hour)
        {
            if (!configured || !EntityManager.Exists(clockEntity)) return;
            C3EnvironmentClock clock = Clock();
            float wrapped = WrapHours(hour);
            clock.HourSet = 1;
            clock.Hour = wrapped;
            clock.AnchorHourSet = 1;
            clock.AnchorHour = wrapped;
            clock.AnchorDateTimeTicks = new DateTime(clock.InitialDateTimeTicks).Date.AddHours(wrapped).Ticks;
            clock.AnchorSeconds = 0d;
            clock.DateTimeTicks = clock.AnchorDateTimeTicks;
            EntityManager.SetComponentData(clockEntity, clock);
            if (presentationActive) UpdateClock(true);
        }

        // The match time the sky shows, in seconds (MatchSeconds).
        internal double PresentedSeconds => MatchSeconds();

        private double Seconds(ulong tick) => ticksPerSecond > 0 ? (double)tick / ticksPerSecond : MatchSeconds();

        // The match time the sky shows: the presented tick's, so pause, game
        // speed and replay seeks hold for it; a world without a match runs on
        // frame time.
        private double MatchSeconds() =>
            SystemAPI.TryGetSingleton(out C3World.C3ReplicaClock replica) && replica.TicksPerSecond > 0
                ? replica.PresentedSeconds
                : frameSeconds;

        private static long DateTimeAt(in C3EnvironmentClock clock, double seconds) =>
            clock.ClockEnabled == 0
                ? clock.AnchorDateTimeTicks
                : clock.AnchorDateTimeTicks +
                  (long)((seconds - clock.AnchorSeconds) * clock.SpeedFactor * TimeSpan.TicksPerSecond);

        // The weather the sky shows at the presented match time.
        private void UpdateWeather()
        {
            if (weatherSky is not { } sky) return;
            C3World.C3WeatherState shown = C3World.C3Weather.At(sky, MatchSeconds(), ticksPerSecond);
            Wind = shown.Wind;
            Gust = shown.Gust;
            C3TreeWind.Blow(shown.Wind, Gust);
            int cloudLevel = (int)math.round(shown.Clouds);
            if (cloudLevel != Weather) clouds?.SetWeather(cloudLevel);
            ShownPrecipitation = shown.Precipitation;
            shownClouds = shown.Clouds;
        }

        private C3EnvironmentClock Clock() => configured && EntityManager.Exists(clockEntity)
            ? EntityManager.GetComponentData<C3EnvironmentClock>(clockEntity)
            : default;

        public float CurrentTimeHours
        {
            get
            {
                if (!configured || !EntityManager.Exists(clockEntity))
                {
                    return 0f;
                }

                return TimeOfDayHours(SkyDateTime(EntityManager.GetComponentData<C3EnvironmentClock>(clockEntity)));
            }
        }

        protected override void OnCreate()
        {
            Enabled = false;
        }

        internal async ValueTask ConfigureAsync(
            string gameRoot,
            string mapPath,
            C3MapEnvironment sourceEnvironment,
            Shader skyShader,
            Shader starShader,
            Shader cloudShader,
            EntitiesGraphicsSystem entitiesGraphics,
            C3FrameBudget budget,
            CancellationToken cancellationToken,
            int simulationTicksPerSecond = 0)
        {
            if (configured)
            {
                throw new InvalidOperationException(
                    "The environment presentation system is already configured.");
            }

            ticksPerSecond = simulationTicksPerSecond;
            environment = sourceEnvironment;
            graphics = entitiesGraphics;
            sky = C3SkyBuilder.Build(
                gameRoot,
                mapPath,
                environment.Skydome,
                skyShader);
            stars = C3StarBuilder.Build(
                gameRoot,
                mapPath,
                environment,
                starShader);
            clouds = C3CloudBuilder.Build(
                gameRoot,
                mapPath,
                environment,
                cloudShader);
            fogClouds = C3FogClouds.Bind(gameRoot);
            Wind = environment.Air.Active ? new float2(environment.Air.Wind.x, environment.Air.Wind.z) : float2.zero;
            C3TreeWind.Blow(Wind);
            Precipitation = environment.Air.Precipitation;
            ShownPrecipitation = Precipitation;

            CreateClock();
            if (sky.HasSky)
            {
                CreateSky();
            }

            if (stars.HasStars)
            {
                await CreateStarsAsync(budget, cancellationToken);
            }

            if (clouds.HasClouds)
            {
                await CreateCloudsAsync(budget, cancellationToken);
            }

            configured = true;
        }

        internal void Activate(
            C3RenderPipelineInstance renderPipeline,
            C3LensFlareInstance lensFlare)
        {
            if (!configured)
            {
                throw new InvalidOperationException(
                    "The environment presentation system is not configured.");
            }

            if (presentationActive)
            {
                return;
            }

            C3MapEnvironment environment = this.environment
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no environment.");
            rendering = renderPipeline;
            sunFlareSource = lensFlare?.SourceLight;
            moonFlareSource = lensFlare?.MoonSourceLight;
            starRandom = new Random(0xC3C3_0001u);
            ResetClock();
            ResetStars();
            schedule = new C3CloudSchedule(clouds!.Bands);
            occupiedClouds = cloudEntities.Count;
            Shader.SetGlobalVector(CloudDriftId, Vector4.zero);

            if (skyEntity != Entity.Null && EntityManager.Exists(skyEntity))
            {
                EntityManager.SetComponentEnabled<MaterialMeshInfo>(
                    skyEntity,
                    true);
            }

            presentationActive = true;
            Enabled = true;
            if (held is { } holding) Show(holding.Sky, holding.Tick);
            if (!EnvironmentActive)
            {
                SetFlareActive(sunFlareSource, active: false);
                SetFlareActive(moonFlareSource, active: false);
                return;
            }

            ApplyCelestialBodies();
        }

        private void UpdateClock(bool jumped)
        {
            C3EnvironmentClock clock = EntityManager.GetComponentData<
                C3EnvironmentClock>(clockEntity);
            clock.DateTimeTicks = DateTimeAt(clock, MatchSeconds());
            EntityManager.SetComponentData(clockEntity, clock);
            if (clock.EnvironmentActive == 0)
            {
                return;
            }

            if (jumped)
            {
                SetStarsForTime(CurrentTimeHours);
            }
            else
            {
                AdvanceStars(CurrentTimeHours);
            }

            ApplyCelestialBodies();
        }

        protected override void OnUpdate()
        {
            if (!presentationActive)
            {
                return;
            }

            UpdateWeather();
            frameSeconds += SystemAPI.Time.DeltaTime;
            double seconds = MatchSeconds();
            double2 travel = cloudWind.At(ShownSky, seconds, ticksPerSecond);
            double2 cloudDrift = travel * (environment?.DateTime.IntervalFactor ?? 1f);
            Shader.SetGlobalVector(CloudDriftId,
                new Vector4((float)cloudDrift.x, 0f, (float)cloudDrift.y, 0f));
            fogClouds?.Present(fogWind.At(ShownSky, seconds, ticksPerSecond));
            UpdateClouds(seconds, cloudDrift);
            UpdateClock(false);
        }

        protected override void OnDestroy()
        {
            ReleaseResources();
        }

        private void CreateClock()
        {
            C3MapEnvironment environment = this.environment
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no environment.");
            DateTime initialDateTime = environment.DateTime.ToDateTime();
            clockEntity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(
                clockEntity,
                new C3EnvironmentClock
                {
                    InitialDateTimeTicks = initialDateTime.Ticks,
                    DateTimeTicks = initialDateTime.Ticks,
                    AnchorDateTimeTicks = initialDateTime.Ticks,
                    SpeedFactor = environment.DateTime.SpeedFactor,
                    EnvironmentActive = environment.Core.Active
                        ? (byte)1
                        : (byte)0,
                    ClockEnabled = environment.DateTime.Enabled
                        ? (byte)1
                        : (byte)0,
                    HourTick = ulong.MaxValue
                });
            EntityManager.SetName(clockEntity, "C3 Environment Clock");
        }

        private void CreateSky()
        {
            C3SkyInstance sky = this.sky
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no sky instance.");
            Material? material = sky.Material;
            Mesh? mesh = sky.Mesh;
            if (material == null || mesh == null)
            {
                throw new InvalidOperationException(
                    "The configured sky instance has no render resources.");
            }

            BatchMaterialID materialId = RegisterMaterial(material);
            BatchMeshID meshId = RegisterMesh(mesh);
            skyEntity = CreateRenderEntity(
                "C3 Skydome",
                new MaterialMeshInfo(materialId, meshId));
        }

        private async ValueTask CreateStarsAsync(
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            C3StarInstance stars = this.stars
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no star instance.");
            Material? material = stars.Material;
            IReadOnlyList<C3StarState>? initialStates = stars.InitialStates;
            if (material == null || initialStates == null)
            {
                throw new InvalidOperationException(
                    "The configured star instance has no render resources.");
            }

            Mesh generatedMesh = CreateStarMesh();
            starMesh = generatedMesh;
            C3GeneratedObject.Mark(generatedMesh);
            starBinding = new MaterialMeshInfo(
                RegisterMaterial(material),
                RegisterMesh(generatedMesh));
            for (int index = 0; index < initialStates.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                C3StarState state = initialStates[index];
                Entity entity = CreateRenderEntity(
                    $"C3 Star {index}",
                    starBinding);
                EntityManager.AddComponentData(
                    entity,
                    new C3StarRuntimeState { Value = state });
                EntityManager.AddComponentData(
                    entity,
                    new C3InitialStarState { Value = state });
                EntityManager.AddComponentData(entity, default(C3StarDirection));
                EntityManager.AddComponentData(entity, default(C3StarColor));
                EntityManager.AddComponentData(entity, default(C3StarSeed));
                ApplyStarProperties(entity, state);
                starEntities.Add(entity);
                await budget.YieldIfExceededAsync(cancellationToken);
            }
        }

        private async ValueTask CreateCloudsAsync(
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            C3CloudInstance clouds = this.clouds
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no cloud instance.");
            Mesh generatedMesh = CreateCloudMesh(clouds.Horizon);
            cloudMesh = generatedMesh;
            C3GeneratedObject.Mark(generatedMesh);
            BatchMeshID cloudMeshId = RegisterMesh(generatedMesh);
            MaterialMeshInfo[] bindings = new MaterialMeshInfo[clouds.Materials.Count];
            cloudBindings = bindings;
            for (int index = 0; index < clouds.Materials.Count; index++)
            {
                bindings[index] = new MaterialMeshInfo(
                    RegisterMaterial(clouds.Materials[index]),
                    cloudMeshId);
            }

            C3CloudSpawnDefinition[] spawnDefinitions = new C3CloudSpawnDefinition[
                clouds.SpawnDefinitions.Count];
            cloudSpawnDefinitions = spawnDefinitions;
            for (int index = 0; index < spawnDefinitions.Length; index++)
            {
                spawnDefinitions[index] = clouds.SpawnDefinitions[index];
            }

            for (int index = 0; index < clouds.InitialStates.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                C3CloudState state = clouds.InitialStates[index];
                int materialIndex = state.MaterialIndex;
                if ((uint)materialIndex >= (uint)bindings.Length)
                {
                    materialIndex = 0;
                    state.MaterialIndex = 0;
                }

                Entity entity = CreateRenderEntity(
                    $"C3 Cloud {index}",
                    bindings[materialIndex]);
                EntityManager.AddComponentData(
                    entity,
                    new C3CloudRuntimeEntityState { Value = state });
                EntityManager.AddComponentData(entity, default(C3CloudCenter));
                EntityManager.AddComponentData(entity, default(C3CloudShape));
                EntityManager.AddComponentData(entity, default(C3CloudMotion));
                ApplyCloudProperties(entity, state);
                cloudEntities.Add(entity);
                await budget.YieldIfExceededAsync(cancellationToken);
            }
        }

        private Entity CreateRenderEntity(
            string name,
            MaterialMeshInfo materialMeshInfo)
        {
            Entity entity = EntityManager.CreateEntity();
            RenderMeshDescription description = new(
                ShadowCastingMode.Off,
                receiveShadows: false,
                renderingLayerMask: uint.MaxValue);
            RenderMeshUtility.AddComponents(
                entity,
                EntityManager,
                description,
                materialMeshInfo);
            EntityManager.SetComponentEnabled<MaterialMeshInfo>(entity, false);
            if (!EntityManager.HasComponent<LocalTransform>(entity))
            {
                EntityManager.AddComponent<LocalTransform>(entity);
            }

            if (!EntityManager.HasComponent<LocalToWorld>(entity))
            {
                EntityManager.AddComponent<LocalToWorld>(entity);
            }

            EntityManager.SetComponentData(entity, LocalTransform.Identity);
            EntityManager.SetName(entity, name);
            renderEntities.Add(entity);
            return entity;
        }

        private void ResetClock()
        {
            C3EnvironmentClock clock = EntityManager.GetComponentData<
                C3EnvironmentClock>(clockEntity);
            if (!skyApplied)
            {
                clock.AnchorDateTimeTicks = clock.HourSet != 0
                    ? new DateTime(clock.InitialDateTimeTicks).Date.AddHours(clock.Hour).Ticks
                    : clock.InitialDateTimeTicks;
                clock.AnchorSeconds = 0d;
            }
            clock.DateTimeTicks = clock.AnchorDateTimeTicks;
            frameSeconds = 0d;
            EntityManager.SetComponentData(clockEntity, clock);
        }

        private void ResetStars()
        {
            starRandom = new Random(0xC3C3_0001u);
            activeStarCount = 0;
            for (int index = 0; index < starEntities.Count; index++)
            {
                Entity entity = starEntities[index];
                C3StarState state = EntityManager.GetComponentData<
                    C3InitialStarState>(entity).Value;
                if (state.Active != 0 && index != activeStarCount)
                {
                    throw new InvalidOperationException(
                        "Initial active stars must precede inactive pool slots.");
                }

                EntityManager.SetComponentData(
                    entity,
                    new C3StarRuntimeState { Value = state });
                ApplyStarProperties(entity, state);
                EntityManager.SetComponentEnabled<MaterialMeshInfo>(
                    entity,
                    state.Active != 0);
                if (state.Active != 0)
                {
                    activeStarCount++;
                }
            }
        }

        private void SetStarsForTime(float timeOfDayHours)
        {
            C3StarInstance stars = this.stars
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no star instance.");
            C3MapEnvironment environment = this.environment
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no environment.");
            C3MapStars? settings = stars.Settings;
            if (settings == null || !environment.Skydome.Active || !settings.Active)
            {
                ClearStars();
                return;
            }

            int hour = Mathf.FloorToInt(timeOfDayHours);
            if (IsStarDaytime(hour, settings))
            {
                if (hour > settings.EndHour + 1)
                {
                    ClearStars();
                }
                else
                {
                    RemoveLastStar();
                }
            }
            else
            {
                while (AddRandomStar())
                {
                }
            }
        }

        private void AdvanceStars(float timeOfDayHours)
        {
            C3StarInstance stars = this.stars
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no star instance.");
            C3MapEnvironment environment = this.environment
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no environment.");
            C3MapStars? settings = stars.Settings;
            if (!stars.HasStars || settings == null ||
                !environment.Skydome.Active || !settings.Active)
            {
                return;
            }

            int hour = Mathf.FloorToInt(timeOfDayHours);
            if (IsStarDaytime(hour, settings))
            {
                if (hour > settings.EndHour + 1)
                {
                    ClearStars();
                }
                else
                {
                    RemoveLastStar();
                }
            }
            else
            {
                AddRandomStar();
            }
        }

        private bool AddRandomStar()
        {
            if (activeStarCount >= starEntities.Count)
            {
                return false;
            }

            Entity entity = starEntities[activeStarCount++];
            float magnitude = starRandom.NextFloat();
            float phi = math.PI * 2f * starRandom.NextFloat();
            float theta = math.PI * (starRandom.NextFloat() - 0.5f);
            float4 color = new(
                1f - starRandom.NextInt(55) / 255f,
                1f - starRandom.NextInt(55) / 255f,
                1f - starRandom.NextInt(55) / 255f,
                1f - starRandom.NextInt(55) / 255f);
            C3StarRuntimeState runtime = new()
            {
                Value = C3StarState.Create(
                    color,
                    phi,
                    theta,
                    magnitude)
            };
            EntityManager.SetComponentData(entity, runtime);
            ApplyStarProperties(entity, runtime.Value);
            EntityManager.SetComponentEnabled<MaterialMeshInfo>(entity, true);
            return true;
        }

        private bool RemoveLastStar()
        {
            if (activeStarCount == 0)
            {
                return false;
            }

            Entity entity = starEntities[--activeStarCount];
            C3StarRuntimeState runtime = EntityManager.GetComponentData<
                C3StarRuntimeState>(entity);
            runtime.Value.Active = 0;
            EntityManager.SetComponentData(entity, runtime);
            EntityManager.SetComponentEnabled<MaterialMeshInfo>(entity, false);
            return true;
        }

        private void ClearStars()
        {
            while (RemoveLastStar())
            {
            }
        }

        private static bool IsStarDaytime(int hour, C3MapStars settings)
        {
            return hour <= settings.StartHour && hour >= settings.EndHour;
        }

        private void ApplyStarProperties(Entity entity, C3StarState state)
        {
            EntityManager.SetComponentData(
                entity,
                new C3StarDirection
                {
                    Value = new float4(state.Direction, 0f)
                });
            EntityManager.SetComponentData(
                entity,
                new C3StarColor { Value = state.Color });
            EntityManager.SetComponentData(
                entity,
                new C3StarSeed
                {
                    Value = new float4(state.Seed, 0f, 0f, 0f)
                });
        }

        private void UpdateClouds(double seconds, double2 cloudDrift)
        {
            if (clouds is not { HasClouds: true }) return;
            Dependency.Complete();
            C3World.C3WorldSky sky = ShownSky;
            if (schedule!.Sample(clouds, sky, ticksPerSecond, seconds, environment!.SpawnProceduralCloudsAtStartup))
                PopulateClouds(clouds, sky);

            new CloudVisibilityJob
            {
                Drift = (float2)cloudDrift,
                BlockSpeedFactor = clouds.BlockSpeedFactor,
                EscapeRadiusSquared = 2.2f * clouds.Horizon * clouds.Horizon
            }.Run();
        }

        // Test the same position as the shader. An emitter may be outside
        // the horizon now and back in view after a rewind within this batch.
        [BurstCompile]
        [WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)]
        private partial struct CloudVisibilityJob : IJobEntity
        {
            public float2 Drift;
            public float BlockSpeedFactor;
            public float EscapeRadiusSquared;

            private void Execute(in C3CloudRuntimeEntityState runtime, in C3CloudMotion motion,
                EnabledRefRW<MaterialMeshInfo> visible)
            {
                float2 position = runtime.Value.Center.xz +
                    (Drift - motion.Value.zw) * BlockSpeedFactor * motion.Value.x;
                bool show = runtime.Value.Active != 0 && math.lengthsq(position) <= EscapeRadiusSquared;
                if (visible.ValueRO != show) visible.ValueRW = show;
            }
        }

        private void PopulateClouds(C3CloudInstance clouds, in C3World.C3WorldSky sky)
        {
            int slot = 0;
            var batches = schedule!.Batches;
            var presets = cloudSpawnDefinitions!;
            double start = C3World.C3Weather.DriftStart(sky, ticksPerSecond);
            // Oldest first so the drift cache walks forwards only once.
            for (int i = batches.Count - 1; i >= 0 && presets.Length > 0 && clouds.Horizon > 0; i--)
            {
                var batch = batches[i];
                float2 heading = math.normalize(new float2(batch.Wind.x, -batch.Wind.y));
                float2 side = new(heading.y, -heading.x);
                // The latest recorded edit carries displacement and incoming
                // velocity, the anchor for births preceding that edit.
                double2 travel = batch.Seconds < start
                    ? sky.DriftFrom + new double2(batch.Wind.x, -batch.Wind.y) * sky.ChangeFrom.Gust * (batch.Seconds - start)
                    : cloudWind.At(sky, batch.Seconds, ticksPerSecond);
                double2 born = travel * environment!.DateTime.IntervalFactor;
                ulong bits = math.asulong(batch.Seconds);
                uint seed = math.hash(new uint3((uint)bits, (uint)(bits >> 32), 0xC3C30002u));
                var random = new Random(seed == 0 ? 1u : seed);
                for (int j = 0; j < batch.Count; j++)
                {
                    C3CloudSpawnDefinition preset = presets[random.NextInt(presets.Length)];
                    float2 at = clouds.Horizon * (side * random.NextFloat(-1f, 1f) - heading);
                    Place(new C3CloudState
                    {
                        Active = 1,
                        Center = new float3(at.x, random.NextFloat(preset.MinimumUpHeight, preset.MaximumUpHeight), at.y),
                        Height = random.NextFloat(preset.MinimumHeight, preset.MaximumHeight),
                        Width = random.NextFloat(preset.MinimumWidth, preset.MaximumWidth),
                        BillboardFactor = preset.BillboardFactor,
                        AlphaLerpDistance = 100f,
                        SpeedFactor = preset.SpeedFactor,
                        SpawnTime = (float)batch.Seconds,
                        MaterialIndex = preset.MaterialIndex
                    }, born);
                }
            }

            // Authored clouds fill the part of the pool that has not yet
            // turned over. No initial clouds are used to simulate skipped time.
            foreach (C3CloudState initial in clouds.InitialStates)
            {
                if (slot == cloudEntities.Count) break;
                if (initial.Active != 0) Place(initial, double2.zero);
            }
            while (slot < occupiedClouds)
                EntityManager.SetComponentData(cloudEntities[--occupiedClouds], default(C3CloudRuntimeEntityState));
            occupiedClouds = slot;

            void Place(C3CloudState state, double2 anchor)
            {
                Entity entity = cloudEntities[slot++];
                EntityManager.SetComponentData(entity, new C3CloudRuntimeEntityState { Value = state });
                EntityManager.SetComponentData(entity, cloudBindings![state.MaterialIndex]);
                ApplyCloudProperties(entity, state, anchor);
            }
        }

        private void ApplyCloudProperties(Entity entity, C3CloudState state, double2? cloudDrift = null)
        {
            EntityManager.SetComponentData(
                entity,
                new C3CloudCenter
                {
                    Value = new float4(state.Center, 0f)
                });
            EntityManager.SetComponentData(
                entity,
                new C3CloudShape
                {
                    Value = new float4(
                        state.Height,
                        state.Width,
                        state.BillboardFactor,
                        state.AlphaLerpDistance)
                });
            EntityManager.SetComponentData(
                entity,
                new C3CloudMotion
                {
                    Value = new float4(
                        state.SpeedFactor,
                        state.SpawnTime,
                        (float)(cloudDrift?.x ?? 0d),
                        (float)(cloudDrift?.y ?? 0d))
                });
        }

        private void ApplyCelestialBodies()
        {
            C3MapEnvironment environment = this.environment
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no environment.");
            C3EnvironmentClock clock = EntityManager.GetComponentData<
                C3EnvironmentClock>(clockEntity);
            DateTime currentDateTime = SkyDateTime(clock);
            float timeOfDayHours = TimeOfDayHours(currentDateTime);
            C3MapCelestialOrbit sun = environment.Core.Sun;
            float3 sunPosition = sun.CalculateOrbitPosition(timeOfDayHours);
            int hour = Mathf.FloorToInt(timeOfDayHours);
            bool sunVisible =
                hour >= sun.SunriseHour && hour < sun.DawnHour;
            C3MapCelestialOrbit moon = environment.Core.Moon;
            float3 moonPosition = moon.CalculateOrbitPosition(timeOfDayHours);
            bool moonVisible =
                hour >= moon.SunriseHour || hour < moon.DawnHour;
            if (sunFlareSource != null)
            {
                SetDirectionalLight(sunFlareSource, sunPosition);
                SetFlareActive(sunFlareSource, sunVisible);
            }

            if (moonFlareSource != null)
            {
                SetDirectionalLight(moonFlareSource, moonPosition);
                SetFlareActive(moonFlareSource, moonVisible);
            }

            float cloudLevel = shownClouds >= 0f ? shownClouds : Weather;
            C3SkyLight light = C3SkyLight.Of(
                math.normalizesafe(sunPosition).y,
                math.normalizesafe(moonPosition).y,
                cloudLevel,
                ShownPrecipitation / C3World.C3WorldEdit.MaximumPrecipitation,
                Lightning?.Flash ?? 0f);
            rendering?.ApplyEnvironmentAppearance(
                currentDateTime,
                ToVector3(sunPosition),
                ToVector3(moonPosition),
                clock.HourSet != 0,
                light);
        }

        // The sky's hour: the clock's from the map's own hour; without one,
        // MGraphics' fixed hour, else the clock's from the start date.
        private DateTime SkyDateTime(in C3EnvironmentClock clock)
        {
            DateTime dateTime = new(clock.DateTimeTicks);
            return clock.HourSet != 0 ? dateTime : rendering?.ResolveEnvironmentDateTime(dateTime) ?? dateTime;
        }

        private static void SetDirectionalLight(Light light, float3 sourcePosition)
        {
            Vector3 direction = new(
                sourcePosition.x,
                sourcePosition.y,
                -sourcePosition.z);
            direction = direction.sqrMagnitude > 0.000001f
                ? direction.normalized
                : Vector3.down;
            Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.99f
                ? Vector3.forward
                : Vector3.up;
            light.transform.rotation = Quaternion.LookRotation(-direction, up);
        }

        private static void SetFlareActive(Light? source, bool active)
        {
            if (source != null && source.gameObject.activeSelf != active)
            {
                source.gameObject.SetActive(active);
            }
        }

        private static float TimeOfDayHours(DateTime dateTime)
        {
            return dateTime.Hour +
                dateTime.Minute / 60f +
                dateTime.Second / SecondsPerHour;
        }

        private static float WrapHours(float timeOfDayHours)
        {
            return Mathf.Repeat(timeOfDayHours, HoursPerDay);
        }

        private static Vector3 ToVector3(float3 value)
        {
            return new Vector3(value.x, value.y, value.z);
        }

        private BatchMaterialID RegisterMaterial(Material material)
        {
            EntitiesGraphicsSystem graphics = this.graphics
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no graphics system.");
            BatchMaterialID id = graphics.RegisterMaterial(material);
            materialIds.Add(id);
            return id;
        }

        private BatchMeshID RegisterMesh(Mesh mesh)
        {
            EntitiesGraphicsSystem graphics = this.graphics
                ?? throw new InvalidOperationException(
                    "The environment presentation system has no graphics system.");
            BatchMeshID id = graphics.RegisterMesh(mesh);
            meshIds.Add(id);
            return id;
        }

        private static Mesh CreateStarMesh()
        {
            Mesh mesh = new() { name = "C3 Star Point Mesh" };
            mesh.SetVertices(new[] { Vector3.zero });
            mesh.SetIndices(
                new[] { 0 },
                MeshTopology.Points,
                0,
                calculateBounds: false);
            // After SetVertices, as for the clouds below.
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 2_000_000f);
            mesh.UploadMeshData(markNoLongerReadable: true);
            return mesh;
        }

        private static Mesh CreateCloudMesh(float horizon)
        {
            float boundsSize = Mathf.Max(horizon * 8f, 1_000_000f);
            Mesh mesh = new() { name = "C3 Cloud Quad Mesh" };
            mesh.SetVertices(new[]
            {
                new Vector3(1f, 1f, 0f),
                new Vector3(1f, -1f, 0f),
                new Vector3(-1f, -1f, 0f),
                new Vector3(-1f, 1f, 0f)
            });
            mesh.SetUVs(0, new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f)
            });
            mesh.SetTriangles(
                new[] { 0, 1, 2, 0, 2, 3 },
                0,
                calculateBounds: false);
            // After SetVertices, which fits the bounds to the unit quad: those
            // culled every cloud, reflections included, away from the origin.
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * boundsSize);
            mesh.UploadMeshData(markNoLongerReadable: true);
            return mesh;
        }

        private void ReleaseResources()
        {
            Enabled = false;
            presentationActive = false;
            rendering = null;
            sunFlareSource = null;
            moonFlareSource = null;
            if (World != null && World.IsCreated)
            {
                EntityManager.CompleteAllTrackedJobs();
                foreach (Entity entity in renderEntities)
                {
                    if (EntityManager.Exists(entity))
                    {
                        EntityManager.DestroyEntity(entity);
                    }
                }

                if (clockEntity != Entity.Null && EntityManager.Exists(clockEntity))
                {
                    EntityManager.DestroyEntity(clockEntity);
                }
            }

            renderEntities.Clear();
            starEntities.Clear();
            cloudEntities.Clear();
            if (graphics != null)
            {
                foreach (BatchMeshID meshId in meshIds)
                {
                    if (meshId != BatchMeshID.Null)
                    {
                        graphics.UnregisterMesh(meshId);
                    }
                }

                foreach (BatchMaterialID materialId in materialIds)
                {
                    if (materialId != BatchMaterialID.Null)
                    {
                        graphics.UnregisterMaterial(materialId);
                    }
                }
            }

            meshIds.Clear();
            materialIds.Clear();
            C3GeneratedObject.Destroy(starMesh);
            C3GeneratedObject.Destroy(cloudMesh);
            starMesh = null;
            cloudMesh = null;
            sky?.Destroy();
            stars?.Destroy();
            clouds?.Destroy();
            fogClouds?.Destroy();
            fogClouds = null;
            sky = null;
            stars = null;
            clouds = null;
            cloudBindings = null;
            cloudSpawnDefinitions = null;
            graphics = null;
            environment = null;
            clockEntity = Entity.Null;
            skyEntity = Entity.Null;
            configured = false;
        }
    }
}
