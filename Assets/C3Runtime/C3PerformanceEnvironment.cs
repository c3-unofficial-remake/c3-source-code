// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;

namespace C3Runtime
{
    internal static class C3PerformanceEnvironment
    {
        // Only hardware, engine and explicit graphics settings enter this header.
        internal static string Format(string version, string kind, string unity, string os, string cpu,
            int logicalCpus, int workers, int ram, string gpu, string backend, int vram,
            string display, int vsync, int fpsCap, C3SettingsValues settings) => FormattableString.Invariant(
            $"C3 env: build={Field(version)} kind={Field(kind)} unity={Field(unity)} os={Field(os)} cpu={Field(cpu)} logical_cpus={logicalCpus} job_workers={workers} ram={ram}MB gpu={Field(gpu)} backend={Field(backend)} vram={vram}MB display={Field(display)} vsync={vsync} fps_cap={fpsCap} render_scale={settings.RenderScalePercent}% textures={settings.TextureQuality} shaders={settings.ShaderQuality} shadows={settings.EffectiveShadowQuality} reflections={settings.WaterReflectionQuality}");

        // The effective graphics settings and the device they run on; logged
        // at start and on each change (C3GraphicsSettings).
        internal static string Graphics(C3SettingsValues settings, float worldScale, C3Gpu gpu) =>
            FormattableString.Invariant(
                $"C3 graphics: preset={settings.GraphicsPreset} fullscreen={(settings.Fullscreen ? settings.FullscreenType.ToString() : "Off")} resolution={settings.RequestedResolution.x}x{settings.RequestedResolution.y} vsync={OnOff(settings.VerticalSync)} fps_cap={(int)settings.FrameRateLimit} render_scale={settings.RenderScalePercent}% world_scale={worldScale:F2} upscaler={settings.Upscaler} fsr_sharpness={settings.FsrSharpness:F2} textures={settings.TextureQuality} filtering={settings.TextureFiltering} shaders={settings.ShaderQuality} shadows={settings.EffectiveShadowQuality} shadow_sampling={settings.ShadowSampling} reflections={settings.WaterReflectionQuality} ssao={OnOff(settings.ScreenSpaceAmbientOcclusion)} fxaa={OnOff(settings.FastApproximateAntiAliasing)} fog_clouds={OnOff(settings.Enhancement(C3Enhancements.FogClouds))} edge_world={OnOff(settings.Enhancement(C3Enhancements.EdgeWorld))} lighting={settings.LightingStyle} backend_setting={settings.GraphicsBackend} api={gpu.Api} gpu={Field(gpu.Name)} vendor={Field(gpu.Vendor)} gpu_type={gpu.Kind} vram={gpu.MemoryMegabytes}MB");

        private static string OnOff(bool value) => value ? "on" : "off";

        internal static string Field(string value) => "\"" + value.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'') + "\"";

        internal static void Log(C3Process process) => Debug.Log(Format(C3Build.Version,
            C3Build.Kind.ToString(), Application.unityVersion, SystemInfo.operatingSystem,
            SystemInfo.processorType, SystemInfo.processorCount, Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount,
            SystemInfo.systemMemorySize, SystemInfo.graphicsDeviceName, SystemInfo.graphicsDeviceType.ToString(),
            SystemInfo.graphicsMemorySize, $"{Screen.width}x{Screen.height} {Screen.fullScreenMode} {Screen.currentResolution.refreshRateRatio}",
            QualitySettings.vSyncCount, Application.targetFrameRate, process.Settings.Current));
    }
}
