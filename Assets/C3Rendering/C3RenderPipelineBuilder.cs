// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace C3Rendering
{
    public static class C3RenderPipelineBuilder
    {
        private static readonly int LightDirectionId = Shader.PropertyToID("_C3LightDirection");
        private static readonly int LightVectorId = Shader.PropertyToID("_C3LightVector");
        private static readonly int LightModelAmbientId = Shader.PropertyToID("_C3LightModelAmbient");
        private static readonly int LightAmbientId = Shader.PropertyToID("_C3LightAmbient");
        private static readonly int LightDiffuseId = Shader.PropertyToID("_C3LightDiffuse");
        private static readonly int LightSpecularId = Shader.PropertyToID("_C3LightSpecular");
        private static readonly int TerrainAmbientId = Shader.PropertyToID("_C3TerrainAmbient");
        private static readonly int TerrainDiffuseId = Shader.PropertyToID("_C3TerrainDiffuse");
        private static readonly int ShadowColorId = Shader.PropertyToID("_C3ShadowColor");
        private static readonly int SkyDomeHorizonId =
            Shader.PropertyToID("_C3SkyDomeHorizon");
        private static readonly int SkyDomeTopId = Shader.PropertyToID("_C3SkyDomeTop");
        private static readonly int CloudColorId = Shader.PropertyToID("_C3CloudColor");
        private static readonly int LightingStagesId = Shader.PropertyToID("_C3LightingStages");
        private static readonly int SkyLightDimId = Shader.PropertyToID("_C3SkyLightDim");
        private static readonly int SkyEmissionDimId = Shader.PropertyToID("_C3SkyEmissionDim");
        private static readonly int RimStageId = Shader.PropertyToID("_C3RimStage");
        private static readonly int TreeLuminanceContrastId =
            Shader.PropertyToID("_C3TreeLuminanceContrast");

        public static C3RenderPipelineInstance Build(
            C3Process process,
            string gameRoot,
            string mapPath,
            C3MapEnvironment environment,
            C3MapRenderSelection renderSelection,
            Camera? camera = null,
            Camera? additionalCamera = null,
            Light? importedLight = null,
            bool apply = true)
        {
            C3SceneRenderSettings settings = C3SceneRenderSettings.Load(
                process,
                gameRoot,
                environment,
                renderSelection);
            Camera primaryCamera = camera ?? Camera.main;
            Camera[] cameras = additionalCamera != null && additionalCamera != primaryCamera
                ? new[] { primaryCamera, additionalCamera }
                : new[] { primaryCamera };
            C3RenderPipelineInstance instance = new(process, settings, cameras, importedLight);
            try
            {
                if (apply)
                {
                    instance.Apply();
                }
                string colorTable = settings.ColorTableIndex < 0
                    ? "dynamic"
                    : $"static {settings.ColorTableIndex}";
                Debug.Log(
                    $"Configured Cossacks rendering: light {settings.Light.Position}, " +
                    $"color table {colorTable}, HDR preset {settings.PostEffectIndex}, " +
                    $"tone intensity {settings.ToneHdrIntensity:F3}, " +
                    $"blur {settings.BlurPasses}/{settings.HdrPasses} passes, " +
                    $"native FXAA {(settings.FxaaEnabled ? "enabled" : "disabled")}, " +
                    $"native SSAO {(settings.SsaoEnabled ? "enabled" : "disabled")} " +
                    $"cap/range {settings.SsaoCap:F2}/{settings.SsaoRange:F0}");
                return instance;
            }
            catch
            {
                instance.Destroy();
                throw;
            }
        }

        [C3Runtime.C3ProcessShared("constant table")]
        internal static int[] GlobalVectorPropertyIds { get; } =
        {
            LightDirectionId,
            LightVectorId,
            LightModelAmbientId,
            LightAmbientId,
            LightDiffuseId,
            LightSpecularId,
            TerrainAmbientId,
            TerrainDiffuseId,
            ShadowColorId,
            SkyDomeHorizonId,
            SkyDomeTopId,
            CloudColorId,
            LightingStagesId
        };

        internal static int TreeLuminanceContrastPropertyId => TreeLuminanceContrastId;

        internal static int RimStagePropertyId => RimStageId;

        internal static int SkyLightDimPropertyId => SkyLightDimId;

        internal static int SkyEmissionDimPropertyId => SkyEmissionDimId;

        internal static void SetShaderGlobals(C3SceneRenderSettings settings)
        {
            SetCelestialLightGlobals(
                settings.Light.Position,
                settings.Light.Ambient,
                settings.Light.Diffuse,
                settings.Light.Specular);
            SetEnvironmentAppearanceGlobals(settings);
            Shader.SetGlobalVector(TerrainAmbientId, settings.TerrainAmbient);
            Shader.SetGlobalVector(TerrainDiffuseId, settings.TerrainDiffuse);
            Shader.SetGlobalVector(LightingStagesId, new Vector4(1f, 1f, 1f, 1f));
            Shader.SetGlobalFloat(RimStageId, 1f);
            Shader.SetGlobalFloat(
                TreeLuminanceContrastId,
                settings.DepthOfFieldEnabled &&
                settings.Graphics.ScreenSpaceAmbientOcclusionEnabled ? 1f : 1.5f);
        }

        internal static void SetEnvironmentAppearanceGlobals(
            C3SceneRenderSettings settings)
        {
            C3SkyLight sky = settings.SkyLight;
            Shader.SetGlobalVector(LightModelAmbientId, Scaled(settings.LightModelAmbient, sky.Ambient));
            Shader.SetGlobalVector(ShadowColorId, settings.ShadowColor);
            Shader.SetGlobalVector(SkyDomeHorizonId, Scaled(settings.SkyDomeHorizon, sky.Sky));
            Shader.SetGlobalVector(SkyDomeTopId, Scaled(settings.SkyDomeTop, sky.Sky));
            Shader.SetGlobalVector(CloudColorId, Scaled(settings.CloudColor, sky.Sky));
            // Unset, as where no pipeline applies (previews, captures), it dims
            // nothing.
            Shader.SetGlobalFloat(SkyLightDimId, 1f - sky.Gain);
            Unity.Mathematics.float3 emission = 1f - sky.Emission;
            Shader.SetGlobalVector(SkyEmissionDimId, new Vector4(emission.x, emission.y, emission.z, 0f));
        }

        // A palette colour under the view's light, its alpha kept.
        internal static Color Scaled(Color colour, Unity.Mathematics.float3 factor) =>
            new(colour.r * factor.x, colour.g * factor.y, colour.b * factor.z, colour.a);

        internal static void ApplyViewDependentEnvironment(
            C3SceneRenderSettings settings,
            Camera? camera)
        {
            SetEnvironmentAppearanceGlobals(settings);
            if (camera != null && camera.cameraType != CameraType.SceneView)
            {
                camera.backgroundColor = Scaled(settings.SkyDomeHorizon, settings.SkyLight.Sky).gamma;
            }
        }

        internal static void SetCelestialLightGlobals(
            Vector3 sourcePosition,
            Vector4 ambient,
            Vector4 diffuse,
            Vector4 specular)
        {
            Vector3 position = new(
                sourcePosition.x,
                sourcePosition.y,
                -sourcePosition.z);
            Vector3 direction = position.sqrMagnitude > 0.000001f
                ? position.normalized
                : Vector3.down;
            Shader.SetGlobalVector(
                LightDirectionId,
                new Vector4(direction.x, direction.y, direction.z, 0f));
            Shader.SetGlobalVector(
                LightVectorId,
                new Vector4(position.x, position.y, position.z, 1f));
            Shader.SetGlobalVector(LightAmbientId, ambient);
            Shader.SetGlobalVector(LightDiffuseId, diffuse);
            Shader.SetGlobalVector(LightSpecularId, specular);
        }
    }

    [Serializable]
    public sealed class C3RenderPipelineInstance
    {
        [NonSerialized] private readonly C3Process process;
        [SerializeField] private C3SceneRenderSettings settings;
        [SerializeField] private Camera[] cameras;
        [SerializeField] private Light? importedLight;
        [SerializeField] private Vector4[] previousGlobals;
        [SerializeField] private float previousRimStage;
        [SerializeField] private float previousTreeLuminanceContrast;

        [SerializeField] private UniversalAdditionalCameraData[] cameraData;
        [SerializeField] private bool[] createdCameraData;
        [SerializeField] private bool[] previousPostProcessing;
        [SerializeField] private bool[] previousStopNaN;
        [SerializeField] private bool[] previousDithering;
        [SerializeField] private AntialiasingMode[] previousAntialiasing;
        [SerializeField] private bool[] previousAllowHdr;
        [SerializeField] private bool[] previousAllowMsaa;
        [SerializeField] private CameraClearFlags[] previousClearFlags;
        [SerializeField] private Color[] previousBackgroundColor;

        [SerializeField] private Light? light;
        [SerializeField] private GameObject? createdLightRoot;
        [SerializeField] private Quaternion previousLightRotation;
        [SerializeField] private Color previousLightColor;
        [SerializeField] private float previousLightIntensity;
        [SerializeField] private LightShadows previousLightShadows;
        [SerializeField] private float previousShadowStrength;
        [SerializeField] private SoftShadowQuality previousSoftShadowQuality;
        [SerializeField] private UniversalAdditionalLightData? lightData;
        [SerializeField] private bool createdLightData;
        [SerializeField] private Light? previousSun;
        [SerializeField] private List<Light> disabledSceneLights = new();

        [SerializeField] private Volume? volume;
        [SerializeField] private GameObject? createdVolumeRoot;
        [SerializeField] private VolumeProfile? previousVolumeProfile;
        [SerializeField] private VolumeProfile? profile;

        [SerializeField] private AmbientMode previousAmbientMode;
        [SerializeField] private Color previousAmbientLight;
        [SerializeField] private bool applied;
        [SerializeField] private bool lightConfigured;
        [SerializeField] private bool environmentConfigured;
        [SerializeField] private bool cameraConfigured;
        [SerializeField] private bool volumeConfigured;
        [SerializeField] private bool globalsConfigured;
        [SerializeField] private bool toneConfigured;
        [SerializeField] private bool waterReflectionConfigured;
        [SerializeField] private float waterReflectionHeight;
        [SerializeField] private float waterReflectionMargin;
        [NonSerialized] private IReadOnlyList<Mesh> waterSurfaces = Array.Empty<Mesh>();
        [SerializeField] private UniversalRenderPipelineAsset? pipelineAsset;
        [SerializeField] private float previousShadowDistance;
        [SerializeField] private int previousMainLightShadowmapResolution;
        [SerializeField] private bool pipelineConfigured;
        [NonSerialized] private DateTime lastEnvironmentDateTime;
        [NonSerialized] private Vector3 lastSunPosition;
        [NonSerialized] private Vector3 lastMoonPosition;
        [NonSerialized] private bool lastHourSet;
        [NonSerialized] private bool hasEnvironmentAppearance;
        [NonSerialized] private float? shadowGroundHeight;

        internal C3RenderPipelineInstance(
            C3Process process,
            C3SceneRenderSettings settings,
            Camera[] cameras,
            Light? importedLight)
        {
            this.process = process;
            this.settings = settings;
            this.cameras = cameras;
            this.importedLight = importedLight;
            cameraData = new UniversalAdditionalCameraData[cameras.Length];
            createdCameraData = new bool[cameras.Length];
            previousPostProcessing = new bool[cameras.Length];
            previousStopNaN = new bool[cameras.Length];
            previousDithering = new bool[cameras.Length];
            previousAntialiasing = new AntialiasingMode[cameras.Length];
            previousAllowHdr = new bool[cameras.Length];
            previousAllowMsaa = new bool[cameras.Length];
            previousClearFlags = new CameraClearFlags[cameras.Length];
            previousBackgroundColor = new Color[cameras.Length];
            previousGlobals = new Vector4[
                C3RenderPipelineBuilder.GlobalVectorPropertyIds.Length];
        }

        public void Apply()
        {
            if (applied)
            {
                return;
            }

            process.Graphics.ApplyCurrent();
            CaptureShaderGlobals();
            Vector3 direction = LightDirection(settings.Light.Position);
            ConfigurePipeline();
            ConfigureLight(direction);
            ConfigureEnvironment();
            ConfigureCameras();
            ConfigureVolume();
            C3RenderPipelineBuilder.SetShaderGlobals(settings);
            globalsConfigured = true;
            C3ToneRendererFeature.RegisterMarkerCamera(PrimaryCamera);
            foreach (Camera camera in cameras)
            {
                C3ToneRendererFeature.Register(camera, settings);
                if (waterReflectionConfigured)
                {
                    C3ToneRendererFeature.RegisterWaterReflection(
                        camera,
                        process.Graphics,
                        waterReflectionHeight,
                        waterReflectionMargin,
                        waterSurfaces);
                }
            }

            toneConfigured = true;
            applied = true;
            process.Install.Overrides.Changed += ApplyAssetOverrides;
            process.Settings.Changed += ApplyGraphicsSettings;
            RenderPipelineManager.beginContextRendering += FitShadowDistance;
        }

        private void CaptureShaderGlobals()
        {
            int[] ids = C3RenderPipelineBuilder.GlobalVectorPropertyIds;
            if (previousGlobals == null || previousGlobals.Length != ids.Length)
            {
                previousGlobals = new Vector4[ids.Length];
            }

            for (int index = 0; index < ids.Length; index++)
            {
                previousGlobals[index] = Shader.GetGlobalVector(ids[index]);
            }

            previousRimStage = Shader.GetGlobalFloat(
                C3RenderPipelineBuilder.RimStagePropertyId);
            previousTreeLuminanceContrast = Shader.GetGlobalFloat(
                C3RenderPipelineBuilder.TreeLuminanceContrastPropertyId);
        }

        public void ApplyEnvironmentAppearance(
            DateTime dateTime,
            Vector3 sunPosition,
            Vector3 moonPosition,
            bool hourSet,
            C3SkyLight skyLight)
        {
            if (!applied || light == null)
            {
                return;
            }

            lastHourSet = hourSet;
            lastEnvironmentDateTime = dateTime;
            lastSunPosition = sunPosition;
            lastMoonPosition = moonPosition;
            settings.SkyLight = skyLight;
            hasEnvironmentAppearance = true;
            ApplyEnvironmentAppearance();
        }

        // The light of a clear noon from the map's own light, for a capture
        // that must not keep the hour's or the weather's (the minimap's
        // terrain): undone on dispose.
        public IDisposable Daylight()
        {
            IDisposable scope = settings.Daylight();
            Reapply();
            return new Undo(() =>
            {
                scope.Dispose();
                Reapply();
            });
        }

        private sealed class Undo : IDisposable
        {
            private Action? undo;

            public Undo(Action undo) => this.undo = undo;

            public void Dispose()
            {
                undo?.Invoke();
                undo = null;
            }
        }

        private void Reapply()
        {
            if (!applied || light == null) return;
            if (hasEnvironmentAppearance) ApplyEnvironmentAppearance();
            else C3RenderPipelineBuilder.SetEnvironmentAppearanceGlobals(settings);
        }

        public DateTime ResolveEnvironmentDateTime(DateTime dateTime) =>
            settings.ResolveEnvironmentDateTime(dateTime);

        // Other looks a map's ground can show than the map's own, which the
        // view blends in by how much of each it sees (SetBlendWeights).
        public void SetBlendLooks(IReadOnlyList<C3MapRenderSelection> looks) => settings.SetBlendLooks(looks);

        public void SetBlendWeights(IReadOnlyList<float> weights)
        {
            if (!settings.SetBlendWeights(weights) || !applied || light == null) return;
            if (hasEnvironmentAppearance) ApplyEnvironmentAppearance();
        }

        private void ApplyEnvironmentAppearance()
        {
            settings.ApplyEnvironmentAppearance(lastEnvironmentDateTime);
            settings.SetSunPosition(lastSunPosition);
            // The palette's day light, which the view's own light dims, tints
            // and hands to the moon (C3SkyLight): the original's moon row is
            // the same at every hour.
            C3SkyLight sky = settings.SkyLight;
            Color ambient = settings.DayLightAmbient;
            Color diffuse = settings.DayLightDiffuse;
            Color specular = settings.DayLightSpecular;
            Vector3 selectedOrbitPosition = sky.Moon ? lastMoonPosition : lastSunPosition;
            // The map's own hour lights by itself, MGraphics or not; a capture
            // in daylight takes the map's own light.
            bool pattern = settings.Daylit || settings.LightingStyle == C3LightingStyle.MGraphics && !lastHourSet;
            if (pattern)
            {
                selectedOrbitPosition = settings.Light.Position;
                ambient = settings.Light.Ambient;
                diffuse = settings.Light.Diffuse;
                specular = settings.Light.Specular;
            }
            ambient = C3RenderPipelineBuilder.Scaled(ambient, sky.Ambient);
            diffuse = C3RenderPipelineBuilder.Scaled(diffuse, sky.Sun);
            specular = C3RenderPipelineBuilder.Scaled(specular, sky.Sun);
            (Vector3 shadows, Vector3 ground) = pattern || sky.Moon
                ? (selectedOrbitPosition, selectedOrbitPosition)
                : SunLight(selectedOrbitPosition, Mathf.Lerp(HighestSun, HighestWinterSun, winterShare));
            Vector3 position = new(
                shadows.x,
                shadows.y,
                -shadows.z);
            Vector3 direction = position.sqrMagnitude > 0.000001f
                ? position.normalized
                : Vector3.down;
            Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.99f
                ? Vector3.forward
                : Vector3.up;
            light.transform.rotation = Quaternion.LookRotation(-direction, up);
            light.color = diffuse.gamma;
            light.shadowStrength = sky.Shadow;
            C3RenderPipelineBuilder.SetCelestialLightGlobals(
                ground,
                ambient,
                diffuse,
                specular);
            C3RenderPipelineBuilder.SetEnvironmentAppearanceGlobals(settings);
            ApplyEnvironmentSettings();
            ApplyCameraBackgroundColors();
        }

        // A sun the day's orbit carries high washes near-white ground out to
        // a white sheet in the tone pass, so the orbit turns the light about
        // the sky but raises it no higher than this, degrees above the
        // horizon.
        internal const float HighestSun = 33.7f;

        // Winter ground lights from no higher than the original's sun, which
        // stands where its clock does, at its start hour: higher, snow reads
        // brighter than the original's at noon and in the evening.
        internal const float HighestWinterSun = 27.5f;

        // How much of the ground in view is winter's (SetWinterShare).
        [NonSerialized] private float winterShare;

        // How much of the ground in view is winter's, 0 to 1: the sun lights
        // that share from no higher than HighestWinterSun.
        public void SetWinterShare(float share)
        {
            share = Mathf.Clamp01(share);
            if (Mathf.Abs(share - winterShare) < 0.0005f) return;
            winterShare = share;
            if (applied && light != null && hasEnvironmentAppearance) ApplyEnvironmentAppearance();
        }

        // Where the sun on its orbit casts shadows from, where it stands, and
        // where it lights the ground and all lit like it from, no higher
        // than highest: shadows keep their length and follow the orbit.
        internal static (Vector3 Shadows, Vector3 Ground) SunLight(Vector3 orbit, float highest = HighestSun) =>
            (orbit, NoHigherThan(orbit, highest));

        internal static Vector3 NoHigherThan(Vector3 orbit, float highest)
        {
            float across = new Vector2(orbit.x, orbit.z).magnitude;
            float elevation = Mathf.Atan2(orbit.y, across) * Mathf.Rad2Deg;
            if (elevation <= highest) return orbit;
            Vector2 heading = across > 0.000001f ? new Vector2(orbit.x, orbit.z) / across : Vector2.right;
            float radians = highest * Mathf.Deg2Rad;
            return new Vector3(heading.x * Mathf.Cos(radians), Mathf.Sin(radians), heading.y * Mathf.Cos(radians)) * orbit.magnitude;
        }

        public void Destroy()
        {
            if (!applied &&
                !lightConfigured &&
                !environmentConfigured &&
                !cameraConfigured &&
                !volumeConfigured &&
                !globalsConfigured &&
                !toneConfigured &&
                !pipelineConfigured)
            {
                return;
            }

            if (toneConfigured)
            {
                foreach (Camera camera in cameras)
                {
                    C3ToneRendererFeature.Unregister(camera);
                    C3ToneRendererFeature.UnregisterWaterReflection(camera);
                }

                toneConfigured = false;
            }

            process.Install.Overrides.Changed -= ApplyAssetOverrides;
            process.Settings.Changed -= ApplyGraphicsSettings;
            RenderPipelineManager.beginContextRendering -= FitShadowDistance;

            if (globalsConfigured)
            {
                RestoreShaderGlobals();
            }

            if (volumeConfigured)
            {
                RestoreVolume();
            }

            if (cameraConfigured)
            {
                RestoreCameras();
            }

            if (environmentConfigured)
            {
                RestoreEnvironment();
            }

            if (lightConfigured)
            {
                RestoreLight();
            }

            if (pipelineConfigured)
            {
                RestorePipeline();
            }

            applied = false;
        }

        // The lowest terrain the camera can see.
        public void SetShadowGround(float minimumHeight) => shadowGroundHeight = minimumHeight;

        // Fit cascades to visible ground to avoid off-screen casters and wasted texels.
        private void FitShadowDistance(ScriptableRenderContext context, List<Camera> rendered)
        {
            Camera? camera = PrimaryCamera;
            if (pipelineAsset == null || camera == null || shadowGroundHeight is not float height ||
                !rendered.Contains(camera))
            {
                return;
            }

            float distance = camera.farClipPlane;
            Plane ground = new(Vector3.up, Vector3.up * height);
            Vector3 forward = camera.transform.forward;
            float farthest = 0f;
            for (int corner = 0; corner < 4; corner++)
            {
                Ray ray = camera.ViewportPointToRay(new Vector3(corner & 1, corner >> 1, 0f));
                if (!ground.Raycast(ray, out float hit))
                {
                    farthest = distance;
                    break;
                }

                farthest = Mathf.Max(farthest, hit * Vector3.Dot(ray.direction, forward));
            }

            // The last cascade fades out over its border fraction; keep the fade
            // beyond the visible ground.
            distance = Mathf.Min(distance, farthest / (1f - pipelineAsset.cascadeBorder));
            if (!Mathf.Approximately(pipelineAsset.shadowDistance, distance))
            {
                SetPipelineShadowDistance(distance);
            }
        }

        public void SetWaterReflectionPlane(float height, float sampleMargin, IReadOnlyList<Mesh> surfaces)
        {
            waterReflectionHeight = height;
            waterReflectionMargin = sampleMargin;
            waterSurfaces = surfaces;
            waterReflectionConfigured = true;
            if (!applied)
            {
                return;
            }

            foreach (Camera camera in cameras)
            {
                C3ToneRendererFeature.RegisterWaterReflection(camera, process.Graphics, height, sampleMargin, surfaces);
            }
        }

        private void ConfigurePipeline()
        {
            pipelineAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (pipelineAsset == null)
            {
                return;
            }

            previousShadowDistance = pipelineAsset.shadowDistance;
            previousMainLightShadowmapResolution =
                pipelineAsset.mainLightShadowmapResolution;
            pipelineConfigured = true;
            SetPipelineShadowDistance(Mathf.Max(
                PrimaryCamera != null ? PrimaryCamera.farClipPlane : previousShadowDistance,
                1f));
            ApplyPipelineGraphicsSettings();
        }

        private void ApplyGraphicsSettings()
        {
            ApplyAssetOverrides();
            process.Graphics.ApplyCurrent();
            ApplyPipelineGraphicsSettings();
            ApplyCameraRenderingSettings();
            ApplyLightShadowQuality();
            C3RenderPipelineBuilder.SetShaderGlobals(settings);
            if (hasEnvironmentAppearance)
            {
                ApplyEnvironmentAppearance();
            }
        }

        private void ApplyAssetOverrides()
        {
            if (!applied || (settings.LightingStyle == process.Settings.Current.LightingStyle && !settings.HasAssetChanges()))
            {
                return;
            }

            settings.ReloadAssets(
                hasEnvironmentAppearance
                    ? lastEnvironmentDateTime
                    : settings.InitialDateTime);
            if (pipelineConfigured)
            {
                SetPipelineShadowDistance(Mathf.Max(
                    PrimaryCamera != null ? PrimaryCamera.farClipPlane : previousShadowDistance,
                    1f));
            }

            ApplyCameraRenderingSettings();
            ApplyDepthOfFieldSettings();
            if (hasEnvironmentAppearance)
            {
                ApplyEnvironmentAppearance();
                return;
            }

            UpdateInitialLight();
            C3RenderPipelineBuilder.SetShaderGlobals(settings);
            ApplyEnvironmentSettings();
            ApplyCameraBackgroundColors();
        }

        private void UpdateInitialLight()
        {
            if (light == null)
            {
                return;
            }

            Vector3 direction = LightDirection(settings.Light.Position);
            Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.99f
                ? Vector3.forward
                : Vector3.up;
            light.transform.rotation = Quaternion.LookRotation(-direction, up);
            light.color = new Color(
                settings.Light.Diffuse.x,
                settings.Light.Diffuse.y,
                settings.Light.Diffuse.z,
                1f).gamma;
        }

        private void ApplyPipelineGraphicsSettings()
        {
            if (pipelineAsset == null ||
                !process.Graphics.ShadowsEnabled)
            {
                return;
            }

            int resolution = process.Graphics.CurrentShadowMapResolution;
            if (pipelineAsset.mainLightShadowmapResolution != resolution)
            {
                SetPipelineShadowResolution(resolution);
            }
        }

        private void ApplyLightShadowQuality()
        {
            if (light == null)
            {
                return;
            }

            light.shadows = process.Graphics.ShadowsEnabled
                ? LightShadows.Soft
                : LightShadows.None;
            if (lightData != null)
            {
                lightData.softShadowQuality = process.Graphics.CurrentShadowSoftness;
            }
        }

        // The filter is set per light, through URP's light data. A light
        // without it, as a map's imported sun is, renders with its own bias
        // and layers and URP's lowest filter; the data added here keeps the
        // bias and layers.
        private void ConfigureLightData(Light configured)
        {
            createdLightData = !configured.TryGetComponent(out lightData);
            if (!createdLightData)
            {
                previousSoftShadowQuality = lightData!.softShadowQuality;
                return;
            }

            uint layers = (uint)configured.renderingLayerMask;
            float bias = configured.shadowBias;
            float normalBias = configured.shadowNormalBias;
            lightData = configured.gameObject.AddComponent<UniversalAdditionalLightData>();
            C3GeneratedObject.Mark(lightData);
            lightData.usePipelineSettings = false;
            lightData.renderingLayers = layers;
            configured.renderingLayerMask = (int)layers;
            configured.shadowBias = bias;
            configured.shadowNormalBias = normalBias;
        }

        // On every pipeline asset the settings may switch to
        // (C3GraphicsSettings.Pipelines).
        private void SetPipelineShadowDistance(float distance)
        {
            foreach (UniversalRenderPipelineAsset pipeline in process.Graphics.Pipelines)
            {
#if UNITY_EDITOR
                bool wasDirty = UnityEditor.EditorUtility.IsDirty(pipeline);
#endif
                pipeline.shadowDistance = distance;
#if UNITY_EDITOR
                if (!wasDirty)
                {
                    UnityEditor.EditorUtility.ClearDirty(pipeline);
                }
#endif
            }
        }

        private void SetPipelineShadowResolution(int resolution)
        {
            foreach (UniversalRenderPipelineAsset pipeline in process.Graphics.Pipelines)
            {
#if UNITY_EDITOR
                bool wasDirty = UnityEditor.EditorUtility.IsDirty(pipeline);
#endif
                pipeline.mainLightShadowmapResolution = resolution;
#if UNITY_EDITOR
                if (!wasDirty)
                {
                    UnityEditor.EditorUtility.ClearDirty(pipeline);
                }
#endif
            }
        }

        private void ConfigureLight(Vector3 direction)
        {
            previousSun = RenderSettings.sun;
            light = importedLight != null ? importedLight : FindDirectionalLight();
            if (light == null)
            {
                createdLightRoot = new GameObject("[C3] Directional Light");
                light = createdLightRoot.AddComponent<Light>();
                light.type = LightType.Directional;
                C3GeneratedObject.MarkHierarchy(createdLightRoot);
            }

            previousLightRotation = light.transform.rotation;
            previousLightColor = light.color;
            previousLightIntensity = light.intensity;
            previousLightShadows = light.shadows;
            previousShadowStrength = light.shadowStrength;
            ConfigureLightData(light);
            lightConfigured = true;

            Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.99f
                ? Vector3.forward
                : Vector3.up;
            light.transform.rotation = Quaternion.LookRotation(-direction, up);
            light.color = new Color(
                settings.Light.Diffuse.x,
                settings.Light.Diffuse.y,
                settings.Light.Diffuse.z,
                1f).gamma;
            light.intensity = 1f;
            light.shadowStrength = 1f;
            ApplyLightShadowQuality();
            RenderSettings.sun = light;
            foreach (Light candidate in UnityEngine.Object.FindObjectsByType<Light>())
            {
                if (candidate != light &&
                    candidate.type == LightType.Directional &&
                    candidate.enabled)
                {
                    candidate.enabled = false;
                    disabledSceneLights.Add(candidate);
                }
            }
        }

        private void ConfigureEnvironment()
        {
            previousAmbientMode = RenderSettings.ambientMode;
            previousAmbientLight = RenderSettings.ambientLight;
            environmentConfigured = true;
            ApplyEnvironmentSettings();
        }

        private void ConfigureCameras()
        {
            for (int index = 0; index < cameras.Length; index++)
            {
                Camera camera = cameras[index];
                if (camera == null)
                {
                    continue;
                }

                previousClearFlags[index] = camera.clearFlags;
                previousBackgroundColor[index] = camera.backgroundColor;
                previousAllowHdr[index] = camera.allowHDR;
                previousAllowMsaa[index] = camera.allowMSAA;
                cameraData[index] = camera.GetComponent<UniversalAdditionalCameraData>();
                if (cameraData[index] == null)
                {
                    cameraData[index] = camera.gameObject.AddComponent<UniversalAdditionalCameraData>();
                    createdCameraData[index] = true;
                    C3GeneratedObject.Mark(cameraData[index]);
                }

                previousPostProcessing[index] = cameraData[index].renderPostProcessing;
                previousStopNaN[index] = cameraData[index].stopNaN;
                previousDithering[index] = cameraData[index].dithering;
                previousAntialiasing[index] = cameraData[index].antialiasing;
                cameraConfigured = true;
                if (camera.cameraType != CameraType.SceneView)
                {
                    camera.clearFlags = CameraClearFlags.SolidColor;
                    camera.backgroundColor = settings.SkyDomeHorizon.gamma;
                }

                cameraData[index].renderPostProcessing = settings.PostProcessingEnabled ||
                    process.Settings.Current.RenderScalePercent < 100 && process.Settings.Current.Upscaler == C3Upscaler.Fsr &&
                    FSRUtils.IsSupported();
                cameraData[index].stopNaN = true;
                cameraData[index].dithering = true;
                cameraData[index].antialiasing = AntialiasingMode.None;
                camera.allowHDR = false;
                camera.allowMSAA = false;
            }
        }

        private void ApplyEnvironmentSettings()
        {
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = settings.LightModelAmbient.gamma;
        }

        private void ApplyCameraBackgroundColors()
        {
            foreach (Camera camera in cameras)
            {
                if (camera != null && camera.cameraType != CameraType.SceneView)
                {
                    camera.backgroundColor = settings.SkyDomeHorizon.gamma;
                }
            }
        }

        private void ApplyCameraRenderingSettings()
        {
            for (int index = 0; index < cameraData.Length; index++)
            {
                if (cameraData[index] != null)
                {
                    cameraData[index].renderPostProcessing = settings.PostProcessingEnabled ||
                        process.Settings.Current.RenderScalePercent < 100 && process.Settings.Current.Upscaler == C3Upscaler.Fsr &&
                        FSRUtils.IsSupported();
                }
            }
        }

        private Camera? PrimaryCamera
        {
            get
            {
                foreach (Camera camera in cameras)
                {
                    if (camera != null)
                    {
                        return camera;
                    }
                }

                return null;
            }
        }

        private void ConfigureVolume()
        {
            volume = FindGlobalVolume();
            if (volume == null)
            {
                createdVolumeRoot = new GameObject("[C3] Post Processing");
                volume = createdVolumeRoot.AddComponent<Volume>();
                volume.isGlobal = true;
                volume.priority = 100f;
                C3GeneratedObject.MarkHierarchy(createdVolumeRoot);
            }

            previousVolumeProfile = volume.sharedProfile;
            volumeConfigured = true;
            profile = ScriptableObject.CreateInstance<VolumeProfile>();
            profile.name = "C3 Transient Post Processing";
            C3GeneratedObject.Mark(profile);

            Tonemapping tonemapping = profile.Add<Tonemapping>(true);
            tonemapping.mode.Override(TonemappingMode.None);

            ApplyDepthOfFieldSettings();

            volume.sharedProfile = profile;
        }

        private void ApplyDepthOfFieldSettings()
        {
            if (profile == null)
            {
                return;
            }

            if (!profile.TryGet(out DepthOfField depthOfField))
            {
                if (!settings.DepthOfFieldEnabled)
                {
                    return;
                }

                depthOfField = profile.Add<DepthOfField>(true);
            }

            depthOfField.active = settings.DepthOfFieldEnabled;
            if (!settings.DepthOfFieldEnabled)
            {
                return;
            }

            depthOfField.mode.Override(DepthOfFieldMode.Gaussian);
            depthOfField.gaussianStart.Override(settings.DepthOfFieldFocus);
            depthOfField.gaussianEnd.Override(
                settings.DepthOfFieldFocus + settings.DepthOfFieldFarRange);
            depthOfField.gaussianMaxRadius.Override(0.5f);
            depthOfField.highQualitySampling.Override(true);
        }

        private void RestoreShaderGlobals()
        {
            int[] ids = C3RenderPipelineBuilder.GlobalVectorPropertyIds;
            for (int index = 0; index < ids.Length; index++)
            {
                Shader.SetGlobalVector(ids[index], previousGlobals[index]);
            }

            Shader.SetGlobalFloat(
                C3RenderPipelineBuilder.RimStagePropertyId,
                previousRimStage);
            Shader.SetGlobalFloat(C3RenderPipelineBuilder.SkyLightDimPropertyId, 0f);
            Shader.SetGlobalVector(C3RenderPipelineBuilder.SkyEmissionDimPropertyId, Vector4.zero);
            Shader.SetGlobalFloat(
                C3RenderPipelineBuilder.TreeLuminanceContrastPropertyId,
                previousTreeLuminanceContrast);

            globalsConfigured = false;
        }

        private void RestoreVolume()
        {
            if (createdVolumeRoot != null)
            {
                C3GeneratedObject.Destroy(createdVolumeRoot);
            }
            else if (volume != null)
            {
                if (previousVolumeProfile != null)
                {
                    volume.sharedProfile = previousVolumeProfile;
                }
            }

            C3GeneratedObject.Destroy(profile);
            createdVolumeRoot = null;
            volume = null;
            profile = null;
            volumeConfigured = false;
        }

        private void RestoreCameras()
        {
            for (int index = 0; index < cameras.Length; index++)
            {
                Camera camera = cameras[index];
                if (camera == null)
                {
                    continue;
                }

                camera.clearFlags = previousClearFlags[index];
                camera.backgroundColor = previousBackgroundColor[index];
                camera.allowHDR = previousAllowHdr[index];
                camera.allowMSAA = previousAllowMsaa[index];

                if (createdCameraData[index])
                {
                    C3GeneratedObject.Destroy(cameraData[index]);
                }
                else if (cameraData[index] != null)
                {
                    cameraData[index].renderPostProcessing = previousPostProcessing[index];
                    cameraData[index].stopNaN = previousStopNaN[index];
                    cameraData[index].dithering = previousDithering[index];
                    cameraData[index].antialiasing = previousAntialiasing[index];
                }
            }

            cameraConfigured = false;
        }

        private void RestoreEnvironment()
        {
            RenderSettings.ambientMode = previousAmbientMode;
            RenderSettings.ambientLight = previousAmbientLight;
            environmentConfigured = false;
        }

        private void RestoreLight()
        {
            RenderSettings.sun = previousSun;
            foreach (Light disabledLight in disabledSceneLights)
            {
                if (disabledLight != null)
                {
                    disabledLight.enabled = true;
                }
            }

            disabledSceneLights.Clear();
            if (createdLightRoot != null)
            {
                C3GeneratedObject.Destroy(createdLightRoot);
            }
            else if (light != null)
            {
                light.transform.rotation = previousLightRotation;
                light.color = previousLightColor;
                light.intensity = previousLightIntensity;
                light.shadows = previousLightShadows;
                light.shadowStrength = previousShadowStrength;
                if (createdLightData)
                {
                    C3GeneratedObject.Destroy(lightData);
                }
                else if (lightData != null)
                {
                    lightData.softShadowQuality = previousSoftShadowQuality;
                }
            }

            lightData = null;
            createdLightData = false;

            light = null;
            createdLightRoot = null;
            lightConfigured = false;
        }

        private void RestorePipeline()
        {
            if (pipelineAsset != null)
            {
                SetPipelineShadowDistance(previousShadowDistance);
                SetPipelineShadowResolution(previousMainLightShadowmapResolution);
            }

            pipelineAsset = null;
            pipelineConfigured = false;
        }

        private static Vector3 LightDirection(Vector4 source)
        {
            Vector3 direction = new(source.x, source.y, -source.z);
            return direction.sqrMagnitude > 0.000001f ? direction.normalized : Vector3.down;
        }

        private static Light? FindDirectionalLight()
        {
            if (RenderSettings.sun != null && RenderSettings.sun.type == LightType.Directional)
            {
                return RenderSettings.sun;
            }

            foreach (Light candidate in UnityEngine.Object.FindObjectsByType<Light>())
            {
                if (candidate.type == LightType.Directional)
                {
                    return candidate;
                }
            }

            return null;
        }

        private static Volume? FindGlobalVolume()
        {
            foreach (Volume candidate in UnityEngine.Object.FindObjectsByType<Volume>())
            {
                if (candidate.isGlobal)
                {
                    return candidate;
                }
            }

            return null;
        }
    }
}
