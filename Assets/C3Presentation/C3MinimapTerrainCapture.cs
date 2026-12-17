// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using C3Objects;
using C3Rendering;
using C3Runtime;
using C3Terrain;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace C3Presentation
{
    internal enum C3MinimapCaptureStage { MapImport, Geometry, GpuResources, Lighting, RenderTarget, Rendering }

    internal sealed class C3MinimapCaptureException : InvalidOperationException
    {
        internal C3MinimapCaptureException(C3MinimapCaptureStage stage, Exception cause)
            : base($"Minimap capture failed at {stage}: {cause.Message}", cause) => Stage = stage;

        internal C3MinimapCaptureStage Stage { get; }
    }

    internal static class C3MinimapTerrainCapture
    {
        // The live capture draws only this layer: terrain, water and the env
        // player's scenery, as the original does. Units, buildings and walls
        // are live markers; misc and neutral objects (bridges among them),
        // projectiles and effects never enter the image.
        internal const string MinimapLayerName = "C3 Minimap";
        private const string MinimapKeyword = "C3_MINIMAP_PASS";
        private static readonly int LightingStagesId = Shader.PropertyToID("_C3LightingStages");

        // Map and match records keep the original's player names. Spawned
        // stand-ins (stumps, fields) and generated scenery have none to go by
        // and stay in the image.
        internal static bool NamesNonEnvironmentPlayer(C3MapObjectRecord record) =>
            record.SerializedIndex >= 0 && record.PlayerName.Length > 0 &&
            !record.PlayerName.Equals("env", StringComparison.OrdinalIgnoreCase);

        // Texels a capture gives each pixel of the shown minimap: enough for
        // its deepest zoom (C3MinimapElement.MaximumZoom). Mipmaps draw it
        // unzoomed.
        internal static readonly int Detail = Mathf.CeilToInt(C3UI.Screens.UnitControl.C3MinimapElement.MaximumZoom);

        // A detailed capture's longest side: its memory and its render stay
        // the same however big the map.
        internal const int MaximumSize = 2048;

        public static Vector2Int DetailedSize(Vector2Int shown)
        {
            int detail = Mathf.Max(1, Mathf.Min(Detail, MaximumSize / Mathf.Max(1, Mathf.Max(shown.x, shown.y))));
            return shown * detail;
        }

        // The live minimap keeps its terrain on the GPU: a synchronous readback
        // stalls the main thread for milliseconds per capture.
        public static RenderTexture CreateTarget(Vector2Int size) =>
            C3GeneratedObject.Mark(new RenderTexture(size.x, size.y, 0,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "C3 Minimap Terrain",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                useMipMap = true,
                autoGenerateMips = false,
                useDynamicScale = false
            });

        public static void Render(C3Heightmap map, Camera mapCamera, RenderTexture target) =>
            Render(map, mapCamera, null, null, target, CancellationToken.None);

        // A one-off preview the menu keeps as a texture. surface: the
        // preview's own, published for this render only; shown: the
        // presentation's, published again after it.
        // The layer a preview's own renderers draw on, apart from the world's.
        internal static int PreviewLayer => LayerMask.NameToLayer("C3 Map Preview") is var layer and >= 0
            ? layer : throw new InvalidOperationException("The C3 Map Preview layer is missing.");

        internal static Texture2D Capture(C3Heightmap map, C3SceneRenderSettings settings,
            Action<Transform> prepareGeometry, int textureSize, CancellationToken cancellationToken,
            C3TerrainSurface? surface = null, C3TerrainSurface? shown = null)
        {
            textureSize = Mathf.Clamp(textureSize, 64, 2048);
            RenderTexture target = RenderTexture.GetTemporary(textureSize, textureSize, 0,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            target.useDynamicScale = false;
            Texture2D? texture = null;
            RenderTexture? previousTarget = RenderTexture.active;
            try
            {
                surface?.Publish();
                Render(map, null, settings, prepareGeometry, target, cancellationToken);
                RenderTexture.active = target;
                texture = C3GeneratedObject.Mark(new Texture2D(textureSize, textureSize,
                    TextureFormat.RGBA32, mipChain: true, linear: false)
                {
                    name = "C3 Minimap Terrain",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear
                });
                // The sRGB target holds encoded bytes; ReadPixels copies them into the sRGB texture.
                texture.ReadPixels(new Rect(0f, 0f, textureSize, textureSize), 0, 0, false);
                texture.Apply(updateMipmaps: true, makeNoLongerReadable: false);
                return texture;
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not C3MinimapCaptureException)
            {
                C3GeneratedObject.Destroy(texture);
                throw new C3MinimapCaptureException(C3MinimapCaptureStage.Rendering, exception);
            }
            finally
            {
                surface?.Restore(shown);
                RenderTexture.active = previousTarget;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        private static void Render(C3Heightmap map, Camera? mapCamera,
            C3SceneRenderSettings? settings, Action<Transform>? prepareGeometry,
            RenderTexture target, CancellationToken cancellationToken)
        {
            C3MinimapCaptureStage stage = C3MinimapCaptureStage.Geometry;
            RenderTexture? sourceTarget = null;
            Material? presentation = null;
            GameObject? root = null;
            RenderTexture? previousTarget = RenderTexture.active;
            Light? previousSun = RenderSettings.sun;
            UniversalRenderPipelineAsset? pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            float previousRenderScale = pipeline != null ? pipeline.renderScale : 1f;
            int[] vectorIds = C3RenderPipelineBuilder.GlobalVectorPropertyIds;
            var previousVectors = new Vector4[vectorIds.Length];
            for (int i = 0; i < vectorIds.Length; i++)
                previousVectors[i] = Shader.GetGlobalVector(vectorIds[i]);
            float previousRim = Shader.GetGlobalFloat(C3RenderPipelineBuilder.RimStagePropertyId);
            float previousTreeContrast = Shader.GetGlobalFloat(C3RenderPipelineBuilder.TreeLuminanceContrastPropertyId);
            bool previousMinimapKeyword = Shader.IsKeywordEnabled(MinimapKeyword);
#if UNITY_EDITOR
            bool previousAsyncCompilation = UnityEditor.ShaderUtil.allowAsyncCompilation;
            bool pipelineWasDirty = pipeline != null && UnityEditor.EditorUtility.IsDirty(pipeline);
#endif
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                int previewLayer = PreviewLayer;
                root = C3GeneratedObject.Mark(new GameObject("C3 Minimap Capture"));
                root.layer = previewLayer;
                // Builders have completed Texture.Apply and Mesh.UploadMeshData before this call.
                // Real renderers enter URP's culling before the single render request.
                prepareGeometry?.Invoke(root.transform);

                stage = C3MinimapCaptureStage.GpuResources;
                Shader shader = Shader.Find("Hidden/C3/Tone");
                if (shader == null || !shader.isSupported)
                    throw new InvalidOperationException("The C3 presentation shader is unavailable.");
                presentation = C3GeneratedObject.Mark(new Material(shader));
                int presentPass = presentation.FindPass("Present");
                if (presentPass < 0)
                    throw new InvalidOperationException("The C3 presentation shader has no Present pass.");
#if UNITY_EDITOR
                // Shader compilation is synchronous for this one-shot render, not a later frame.
                UnityEditor.ShaderUtil.allowAsyncCompilation = false;
#endif

                stage = C3MinimapCaptureStage.RenderTarget;
                if (pipeline == null)
                    throw new InvalidOperationException("Minimap capture requires the Universal Render Pipeline.");
                // C3 shaders blend and light native gamma-space colors, just like the world renderer.
                sourceTarget = RenderTexture.GetTemporary(target.width, target.height, 24,
                    RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                sourceTarget.useDynamicScale = false;
                if (!sourceTarget.Create() || !target.Create())
                    throw new InvalidOperationException("The GPU could not create the minimap render targets.");

                var cameraObject = C3GeneratedObject.Mark(new GameObject("C3 Minimap Camera"));
                cameraObject.transform.SetParent(root.transform, false);
                Camera camera = cameraObject.AddComponent<Camera>();
                if (mapCamera != null) camera.CopyFrom(mapCamera);
                camera.enabled = false;
                camera.usePhysicalProperties = false;
                camera.lensShift = Vector2.zero;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.clear;
                camera.orthographic = true;
                float mapSize = Mathf.Max(map.Width, map.Height);
                camera.orthographicSize = mapSize * 0.5f;
                camera.aspect = 1f;
                camera.nearClipPlane = 0.01f;
                float cameraHeight = map.MaxHeight + Mathf.Max(mapSize, 16f);
                camera.farClipPlane = cameraHeight - map.MinHeight + 16f;
                camera.allowHDR = false;
                camera.allowMSAA = false;
                camera.allowDynamicResolution = false;
                int minimapLayer = LayerMask.NameToLayer(MinimapLayerName);
                if (minimapLayer < 0)
                    throw new InvalidOperationException("The C3 Minimap layer is missing.");
                camera.cullingMask = 1 << (prepareGeometry != null ? previewLayer : minimapLayer);
                camera.transform.SetPositionAndRotation(new Vector3(0f, cameraHeight, 0f),
                    Quaternion.LookRotation(Vector3.down, Vector3.forward));
                camera.targetTexture = sourceTarget;
                camera.rect = new Rect(0f, 0f, 1f, 1f);
                camera.ResetProjectionMatrix();
                camera.ResetCullingMatrix();
                camera.ResetWorldToCameraMatrix();
                UniversalAdditionalCameraData cameraData = cameraObject.AddComponent<UniversalAdditionalCameraData>();
                cameraData.renderPostProcessing = false;
                cameraData.antialiasing = AntialiasingMode.None;
                // The original renders its minimap without shadows.
                cameraData.renderShadows = false;
                cameraData.requiresColorOption = CameraOverrideOption.Off;
                cameraData.requiresDepthOption = CameraOverrideOption.Off;
                cameraData.dithering = false;
                // At native scale and without post-processing no upscaler,
                // FSR's sharpening included, touches the capture.
                pipeline.renderScale = 1f;

                stage = C3MinimapCaptureStage.Lighting;
                if (settings != null)
                {
                    var lightObject = C3GeneratedObject.Mark(new GameObject("C3 Minimap Light"));
                    lightObject.transform.SetParent(root.transform, false);
                    Light light = lightObject.AddComponent<Light>();
                    light.type = LightType.Directional;
                    light.cullingMask = 1 << previewLayer;
                    Vector3 sourcePosition = settings.Light.Position;
                    Vector3 direction = new Vector3(sourcePosition.x, sourcePosition.y, -sourcePosition.z).normalized;
                    Vector3 up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.99f ? Vector3.forward : Vector3.up;
                    light.transform.rotation = Quaternion.LookRotation(-direction, up);
                    light.color = ((Color)settings.Light.Diffuse).gamma;
                    light.intensity = 1f;
                    light.shadows = LightShadows.None;
                    RenderSettings.sun = light;
                    C3RenderPipelineBuilder.SetShaderGlobals(settings);
                }
                // The pipeline strips shader variants without shadows, so URP keeps
                // them on over an empty shadow map. The shadow stage drops shadows
                // from everything the capture draws. The vector is restored with
                // the other globals.
                Vector4 stages = Shader.GetGlobalVector(LightingStagesId);
                stages.w = 0f;
                Shader.SetGlobalVector(LightingStagesId, stages);
                Shader.EnableKeyword(MinimapKeyword);

                stage = C3MinimapCaptureStage.Rendering;
                cancellationToken.ThrowIfCancellationRequested();
                // All prepared renderers are in the scene before this single synchronous
                // render. URP performs culling and lighting in Camera.Render.
                camera.Render();
                // Reuse production's native-gamma -> linear presentation conversion; the sRGB
                // destination encodes once.
                using (var commands = new CommandBuffer { name = "C3 Minimap presentation" })
                {
                    Blitter.BlitTexture(commands, sourceTarget, target, presentation, presentPass);
                    if (target.useMipMap) commands.GenerateMips(target);
                    Graphics.ExecuteCommandBuffer(commands);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not C3MinimapCaptureException)
            {
                throw new C3MinimapCaptureException(stage, exception);
            }
            finally
            {
#if UNITY_EDITOR
                UnityEditor.ShaderUtil.allowAsyncCompilation = previousAsyncCompilation;
#endif
                if (root != null)
                {
                    root.SetActive(false);
                    C3GeneratedObject.Destroy(root);
                }
                RenderSettings.sun = previousSun;
                if (pipeline != null)
                {
                    pipeline.renderScale = previousRenderScale;
#if UNITY_EDITOR
                    if (!pipelineWasDirty) UnityEditor.EditorUtility.ClearDirty(pipeline);
#endif
                }
                for (int i = 0; i < vectorIds.Length; i++)
                    Shader.SetGlobalVector(vectorIds[i], previousVectors[i]);
                Shader.SetGlobalFloat(C3RenderPipelineBuilder.RimStagePropertyId, previousRim);
                Shader.SetGlobalFloat(C3RenderPipelineBuilder.TreeLuminanceContrastPropertyId, previousTreeContrast);
                if (!previousMinimapKeyword) Shader.DisableKeyword(MinimapKeyword);
                RenderTexture.active = previousTarget;
                C3GeneratedObject.Destroy(presentation);
                if (sourceTarget != null) RenderTexture.ReleaseTemporary(sourceTarget);
            }
        }
    }
}
