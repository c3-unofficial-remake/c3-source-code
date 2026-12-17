// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace C3Rendering
{
    // The process's graphics: the settings applied to Unity's quality,
    // pipeline and shader globals, which are one per process.
    public sealed class C3GraphicsSettings : System.IDisposable
    {
        private static readonly int ShaderQualityId =
            Shader.PropertyToID("_C3ShaderQuality");
        private static readonly int TreeSwayId =
            Shader.PropertyToID("_C3TreeSway");

        // URP takes its upscaler from the pipeline asset when it builds the
        // pipeline and has no switch at runtime, so FSR renders through a
        // copy of the quality level's asset that lists FSR as its upscaler.
        private const string FsrPipelineResource = "C3Rendering/C3FsrPipeline";

        private readonly C3Settings settings;
        private readonly C3DisplayDensity density = new();
        private bool initialized;
        private ComputeBuffer? emptySurfaceWaterFields;
        private bool pipelinesResolved;
        private bool pipelineSwapped;
        private int videoCaptures;
        private (float Scale, C3Upscaler Upscaler, RenderPipelineAsset? Override, float[] Scales)? videoDisplay;
        private RenderPipelineAsset? qualityPipeline;
        private UniversalRenderPipelineAsset[] pipelines = System.Array.Empty<UniversalRenderPipelineAsset>();

        // What shaders read as the surface's water while no surface is
        // shown: Vulkan skips a draw whose structured buffer is unbound.
        public ComputeBuffer EmptySurfaceWaterFields
        {
            get
            {
                if (emptySurfaceWaterFields != null) return emptySurfaceWaterFields;
                emptySurfaceWaterFields = new ComputeBuffer(1, 16);
                emptySurfaceWaterFields.SetData(new[] { Vector4.zero });
                return emptySurfaceWaterFields;
            }
        }

        public C3GraphicsSettings(C3Settings settings) => this.settings = settings;

        public C3Settings Settings => settings;

        // Cameras and offscreen captures share the frame's mesh submissions.
        internal int EditorOutlineFrame { get; set; } = -1;

        // A player applies its settings from its start and follows them.
        internal void Initialize()
        {
            if (initialized) return;
            initialized = true;
            settings.Changed += ApplyCurrent;
            Application.onBeforeRender += RefreshDisplayDensity;
            density.Refresh();
            ApplyCurrent();
        }

        public void Dispose()
        {
            emptySurfaceWaterFields?.Dispose();
            emptySurfaceWaterFields = null;
            if (pipelineSwapped) QualitySettings.renderPipeline = qualityPipeline;
            if (!initialized) return;
            initialized = false;
            settings.Changed -= ApplyCurrent;
            Application.onBeforeRender -= RefreshDisplayDensity;
        }

        private void RefreshDisplayDensity()
        {
            if (density.Refresh()) ApplyCurrent();
        }

        // Cap the baseline at physical viewport density without reducing an
        // output that Unity already renders below that density.
        internal static float WorldScale(C3SettingsValues settings, float panelRatio) =>
            settings.RenderScalePercent / 100f * panelRatio;

        internal float WorldScale(C3SettingsValues values) =>
            WorldScale(values, density.PanelRatio);

        public static int ShadowMapResolution(C3ShadowQuality quality)
        {
            return quality switch
            {
                C3ShadowQuality.Off => 0,
                C3ShadowQuality.Low => 1024,
                C3ShadowQuality.Medium => 2048,
                C3ShadowQuality.High => 4096,
                _ => throw new System.ArgumentOutOfRangeException(nameof(quality))
            };
        }

        // The filter's taps are most of the shadows' per-pixel cost: a
        // cheaper filter goes with a coarser map.
        public static SoftShadowQuality ShadowSoftness(C3ShadowQuality quality)
        {
            return quality switch
            {
                C3ShadowQuality.Off or C3ShadowQuality.Low => SoftShadowQuality.Low,
                C3ShadowQuality.Medium => SoftShadowQuality.Medium,
                // The pipeline asset's own filter is High. Per light, URP scales
                // the shadow bias by the filter's width, except under the
                // pipeline's setting, where it keeps Medium's: High keeps the
                // bias it always had.
                C3ShadowQuality.High => SoftShadowQuality.UsePipelineSettings,
                _ => throw new System.ArgumentOutOfRangeException(nameof(quality))
            };
        }

        public static int WaterReflectionResolution(
            C3WaterReflectionQuality quality)
        {
            return quality switch
            {
                C3WaterReflectionQuality.Low => 256,
                C3WaterReflectionQuality.Medium => 512,
                C3WaterReflectionQuality.High => 1024,
                _ => throw new System.ArgumentOutOfRangeException(nameof(quality))
            };
        }

        public void ApplyTextureFiltering(Texture texture) =>
            ApplyTextureFiltering(texture, settings.Current.TextureFiltering);

        public static void ApplyTextureFiltering(Texture texture, C3TextureFiltering filtering)
        {
            if (texture == null)
            {
                return;
            }

            C3TextureSampling sampling = TextureSampling(filtering);
            texture.filterMode = sampling.FilterMode;
            texture.anisoLevel = sampling.AnisoLevel;
        }

        // The fog clouds setting, as last applied (C3ToneRendererFeature.FogCloudsShown).
        internal bool FogCloudsEnabled { get; private set; }

        // Profiling phases (C3PlayerPerformanceHost): SSAO at full
        // resolution, and no water reflection.
        internal bool FullResolutionSsao { get; set; }
        internal bool SkipWaterReflection { get; set; }

        internal bool ScreenSpaceAmbientOcclusionEnabled =>
            settings.Current.ScreenSpaceAmbientOcclusion;

        internal bool FastApproximateAntiAliasingEnabled =>
            settings.Current.FastApproximateAntiAliasing;

        internal bool ShadowsEnabled =>
            settings.Current.EffectiveShadowQuality != C3ShadowQuality.Off;

        internal int CurrentShadowMapResolution => ShadowMapResolution(
            settings.Current.EffectiveShadowQuality);

        internal SoftShadowQuality CurrentShadowSoftness => ShadowSoftness(
            settings.Current.EffectiveShadowQuality);

        internal int CurrentWaterReflectionResolution =>
            WaterReflectionResolution(settings.Current.WaterReflectionQuality);

        // The quality level's pipeline asset and its FSR copy, which take
        // every change made to the asset at runtime alike.
        internal System.Collections.Generic.IReadOnlyList<UniversalRenderPipelineAsset> Pipelines
        {
            get
            {
                ResolvePipelines();
                return pipelines;
            }
        }

        private void ResolvePipelines()
        {
            if (pipelinesResolved) return;
            pipelinesResolved = true;
            var fsr = Resources.Load<UniversalRenderPipelineAsset>(FsrPipelineResource);
            qualityPipeline = QualitySettings.renderPipeline;
            // Another process's settings, or an editor killed while FSR was
            // on, can leave the FSR copy in the quality level.
            if (fsr != null && qualityPipeline == fsr)
            {
                qualityPipeline = GraphicsSettings.defaultRenderPipeline;
                pipelineSwapped = true;
            }
            RenderPipelineAsset? current = GraphicsSettings.currentRenderPipeline == fsr
                ? GraphicsSettings.defaultRenderPipeline
                : GraphicsSettings.currentRenderPipeline;
            if (current is not UniversalRenderPipelineAsset native) return;
            pipelines = fsr != null ? new[] { native, fsr } : new[] { native };
        }

        // Renders through the FSR pipeline or the quality level's own. A
        // switch rebuilds the pipeline.
        internal void UseFsrPipeline(bool fsr)
        {
            ResolvePipelines();
            if (pipelines.Length == 0) return;
            UniversalRenderPipelineAsset target = pipelines[fsr ? pipelines.Length - 1 : 0];
            if (GraphicsSettings.currentRenderPipeline == target) return;
            QualitySettings.renderPipeline = target;
            pipelineSwapped = true;
        }

        internal void ApplyCurrent()
        {
            C3SettingsValues values = settings.Current;
            float scale = videoCaptures > 0 ? 1f : WorldScale(values);
            foreach (UniversalRenderPipelineAsset pipeline in Pipelines)
                ApplyPipelineScale(pipeline, values, scale);
            UseFsrPipeline(videoCaptures == 0 && UsesFsr(values, density.PanelRatio));
            C3TextureSampling sampling = TextureSampling(values.TextureFiltering);
            QualitySettings.anisotropicFiltering = sampling.AnisoLevel > 1
                ? AnisotropicFiltering.Enable
                : AnisotropicFiltering.Disable;
            Shader.SetGlobalFloat(
                ShaderQualityId,
                values.ShaderQuality == C3ShaderQuality.ShaderModel3 ? 1f : 0f);
            Shader.SetGlobalFloat(
                TreeSwayId,
                values.Enhancement(C3Enhancements.TreeSway) ? 1f : 0f);
            FogCloudsEnabled = values.Enhancement(C3Enhancements.FogClouds);
            LogGraphics(values, scale);
        }

        private void LogGraphics(C3SettingsValues values, float scale)
        {
            string line = C3PerformanceEnvironment.Graphics(values, scale, C3Gpu.Current) +
                $" pipeline={GraphicsSettings.currentRenderPipeline?.name ?? "none"}";
            if (line == loggedGraphics) return;
            loggedGraphics = line;
            Debug.Log(line);
        }

        private string? loggedGraphics;

        internal void BeginVideoCapture()
        {
            if (++videoCaptures != 1) return;
            ResolvePipelines();
            C3SettingsValues values = settings.Current;
            videoDisplay = (WorldScale(values), values.Upscaler, QualitySettings.renderPipeline,
                System.Array.ConvertAll(pipelines, pipeline => pipeline.renderScale));
            ApplyCurrent();
        }

        internal void EndVideoCapture()
        {
            if (--videoCaptures != 0 || videoDisplay is not { } display) return;
            videoDisplay = null;
            density.Refresh();
            C3SettingsValues values = settings.Current;
            if (display.Scale != WorldScale(values) || display.Upscaler != values.Upscaler)
            {
                ApplyCurrent();
                return;
            }
            for (int index = 0; index < pipelines.Length; index++)
            {
                UniversalRenderPipelineAsset pipeline = pipelines[index];
#if UNITY_EDITOR
                bool wasDirty = UnityEditor.EditorUtility.IsDirty(pipeline);
#endif
                pipeline.renderScale = display.Scales[index];
#if UNITY_EDITOR
                if (!wasDirty) UnityEditor.EditorUtility.ClearDirty(pipeline);
#endif
            }
            QualitySettings.renderPipeline = display.Override;
            LogGraphics(values, (GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset)?.renderScale ?? display.Scale);
        }

        internal void ApplyRenderScale(UniversalRenderPipelineAsset pipeline, C3SettingsValues values) =>
            ApplyRenderScale(pipeline, values, density.PanelRatio);

        internal static void ApplyRenderScale(
            UniversalRenderPipelineAsset pipeline, C3SettingsValues settings, float panelRatio) =>
            ApplyPipelineScale(pipeline, settings, WorldScale(settings, panelRatio));

        private static void ApplyPipelineScale(
            UniversalRenderPipelineAsset pipeline, C3SettingsValues settings, float scale)
        {
#if UNITY_EDITOR
            bool wasDirty = UnityEditor.EditorUtility.IsDirty(pipeline);
#endif
            // URP bypasses scales within 0.05 of native. Float rounding puts
            // 1.05 just inside that threshold; nudge it across the boundary.
            pipeline.renderScale = Mathf.Approximately(scale, 1.05f) ? 1.050001f : scale;
            pipeline.fsrOverrideSharpness = true;
            pipeline.fsrSharpness = settings.FsrSharpness;
#if UNITY_EDITOR
            if (!wasDirty) UnityEditor.EditorUtility.ClearDirty(pipeline);
#endif
        }

        // FSR also sharpens at native resolution. Bypass it there so the
        // default image stays unchanged, and above it for supersampling.
        internal static bool UsesFsr(C3SettingsValues settings, float panelRatio) =>
            WorldScale(settings, panelRatio) < 1f && settings.Upscaler == C3Upscaler.Fsr && FSRUtils.IsSupported();

        internal bool UsesFsr(C3SettingsValues values) => UsesFsr(values, density.PanelRatio);

        private static C3TextureSampling TextureSampling(
            C3TextureFiltering filtering)
        {
            return filtering switch
            {
                C3TextureFiltering.None => new C3TextureSampling(FilterMode.Point, 1),
                C3TextureFiltering.Isotropic => new C3TextureSampling(FilterMode.Trilinear, 1),
                C3TextureFiltering.Anisotropic => new C3TextureSampling(FilterMode.Trilinear, 2),
                C3TextureFiltering.Anisotropic4x => new C3TextureSampling(FilterMode.Trilinear, 4),
                C3TextureFiltering.Anisotropic8x => new C3TextureSampling(FilterMode.Trilinear, 8),
                C3TextureFiltering.Anisotropic16x => new C3TextureSampling(FilterMode.Trilinear, 16),
                _ => throw new System.ArgumentOutOfRangeException(nameof(filtering))
            };
        }

        private readonly struct C3TextureSampling
        {
            public C3TextureSampling(FilterMode filterMode, int anisoLevel)
            {
                FilterMode = filterMode;
                AnisoLevel = anisoLevel;
            }

            public FilterMode FilterMode { get; }

            public int AnisoLevel { get; }
        }
    }
}
