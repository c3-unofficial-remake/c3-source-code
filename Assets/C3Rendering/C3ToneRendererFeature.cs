// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace C3Rendering
{
    public sealed class C3ToneRendererFeature : ScriptableRendererFeature
    {
        // Each game's cameras and what they draw with, by camera.
        [C3Runtime.C3ProcessShared("URP renderer features have no context: cameras find their game's render state here")]
        private static readonly Dictionary<EntityId, CameraRegistration> Cameras = new();
        [C3Runtime.C3ProcessShared("URP renderer features have no context: a target's owner marks it here")]
        private static readonly HashSet<EntityId> GammaFrames = new();
        private const uint WaterRenderingLayerMask = 1u << 31;
        // What the water's reflection leaves out besides the water: weather
        // falling through the air (C3PrecipitationSystem).
        internal const uint UnreflectedRenderingLayerMask = 1u << 30;
        internal static readonly int MarkerCameraEnabledId = Shader.PropertyToID("_C3MarkerCameraEnabled");
        private static readonly int MarkerToneGainId = Shader.PropertyToID("_C3MarkerToneGain");
        // The free camera's sky (C3Sky.shader); the water reflects the map's own.
        private static readonly int FreeSkyId = Shader.PropertyToID("_C3FreeSky");
        private static readonly int FogCloudSoftId = Shader.PropertyToID("_C3FogCloudSoft");

        [SerializeField] private Shader? shader;

        // Indexed by C3ToneRenderPass.VariantIndex.
        private Material[]? materials;
        private C3WaterReflectionRenderPass? reflectionPass;
        private C3ToneRenderPass? pass;
        internal C3MarkerTerrainDepthPass? markerDepthPass;
        internal RenderTexture? MarkerTerrainDepth => markerDepthPass?.Texture;

        internal static void Register(Camera camera, C3SceneRenderSettings settings)
        {
            if (camera != null)
            {
                Registration(camera).Settings = settings;
            }
        }

        internal static void Unregister(Camera camera)
        {
            if (!ReferenceEquals(camera, null) &&
                Cameras.TryGetValue(camera.GetEntityId(), out CameraRegistration registration))
            {
                registration.Settings = null;
                registration.Markers = false;
                Forget(camera, registration);
            }
        }

        // A camera rendering into the frame keeps the original's gamma values
        // there, unconverted, for the interface to blend on; its owner
        // converts the finished frame (C3ScreenFrame).
        internal static void RegisterGammaFrame(RenderTexture frame) => GammaFrames.Add(frame.GetEntityId());

        internal static void UnregisterGammaFrame(RenderTexture frame) => GammaFrames.Remove(frame.GetEntityId());

        // The camera draws its game's terrain markers.
        internal static void RegisterMarkerCamera(Camera camera)
        {
            if (camera != null)
            {
                Registration(camera).Markers = true;
            }
        }

        // Fog draws as clouds: the setting is on and a match bound their
        // textures (C3FogClouds). A variant of its own keeps black fog as
        // cheap as before.
        internal static bool FogCloudsShown(C3GraphicsSettings graphics) =>
            graphics.FogCloudsEnabled && Shader.GetGlobalTexture(FogCloudSoftId) != null;

        internal static void RegisterWaterReflection(
            Camera camera,
            C3GraphicsSettings graphics,
            float height,
            float sampleMargin,
            IReadOnlyList<Mesh> surfaces)
        {
            if (camera != null)
            {
                Registration(camera).Water = new WaterReflectionRegistration(
                    camera,
                    graphics,
                    height,
                    sampleMargin,
                    surfaces);
            }
        }

        internal static void UnregisterWaterReflection(Camera camera)
        {
            if (!ReferenceEquals(camera, null) &&
                Cameras.TryGetValue(camera.GetEntityId(), out CameraRegistration registration))
            {
                registration.Water = null;
                Forget(camera, registration);
            }
        }

        // A Landscape template's ghost water (C3PatternTerrainGhost) the
        // camera shows, or null: one quad a cell in world space, not the
        // map's, but its water material takes its colour from the reflection
        // as the map's water does, so the reflection draws and is kept for
        // it too.
        internal static void SetPreviewWater(Camera camera, Mesh? water)
        {
            if (camera == null) return;
            if (water != null)
            {
                Registration(camera).PreviewWater = water;
            }
            else if (Cameras.TryGetValue(camera.GetEntityId(), out CameraRegistration registration))
            {
                registration.PreviewWater = null;
                Forget(camera, registration);
            }
        }

        private static CameraRegistration Registration(Camera camera)
        {
            if (!Cameras.TryGetValue(camera.GetEntityId(), out CameraRegistration registration))
            {
                registration = new CameraRegistration(camera);
                Cameras[camera.GetEntityId()] = registration;
            }

            return registration;
        }

        private static void Forget(Camera camera, CameraRegistration registration)
        {
            if (registration.Settings == null && registration.Water == null && !registration.Markers &&
                registration.PreviewWater == null)
            {
                Cameras.Remove(camera.GetEntityId());
            }
        }

        public override void Create()
        {
            markerDepthPass?.Dispose();
            markerDepthPass = new C3MarkerTerrainDepthPass();
            DestroyMaterials();
            pass = null;

            shader ??= Shader.Find("Hidden/C3/Tone");
            reflectionPass?.Dispose();
            reflectionPass = new C3WaterReflectionRenderPass(shader)
            {
                renderPassEvent = RenderPassEvent.BeforeRenderingTransparents
            };
            RenderPipelineManager.beginCameraRendering -= CullReflection;
            RenderPipelineManager.beginCameraRendering += CullReflection;
            if (shader == null)
            {
                return;
            }

            materials = new Material[16];
            for (int index = 0; index < materials.Length; index++)
            {
                Material variant = CoreUtils.CreateEngineMaterial(shader);
                CoreUtils.SetKeyword(variant, "C3_FOG", (index & 1) != 0);
                CoreUtils.SetKeyword(variant, "C3_FOG_EDGE", (index & 9) == 8);
                CoreUtils.SetKeyword(variant, "C3_SSAO_UPSAMPLE", (index & 2) != 0);
                CoreUtils.SetKeyword(variant, "C3_FOG_CLOUDS", (index & 4) != 0);
                materials[index] = variant;
            }
            pass = new C3ToneRenderPass(materials)
            {
                renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing,
                requiresIntermediateTexture = true
            };
        }

        private void DestroyMaterials()
        {
            if (materials != null)
            {
                foreach (Material variant in materials)
                {
                    CoreUtils.Destroy(variant);
                }
            }
            materials = null;
        }

        public override void AddRenderPasses(
            ScriptableRenderer renderer,
            ref RenderingData renderingData)
        {
            Camera camera = renderingData.cameraData.camera;
            bool drawsMarkers = camera != null && camera.cameraType == CameraType.Game &&
                Cameras.TryGetValue(camera.GetEntityId(), out CameraRegistration marked) && marked.Markers;
            Shader.SetGlobalFloat(MarkerCameraEnabledId, drawsMarkers ? 1 : 0);
            Shader.SetGlobalFloat(C3EditorOutlinePass.EncodeId,
                camera != null && camera.targetTexture is { } target && GammaFrames.Contains(target.GetEntityId()) ? 0 : 1);
            if (camera == null ||
                renderingData.cameraData.cameraType == CameraType.Preview ||
                renderingData.cameraData.cameraType == CameraType.Reflection)
            {
                return;
            }

            bool hasSettings = TryGetSettings(
                camera,
                out C3SceneRenderSettings? settings);
            if (drawsMarkers && markerDepthPass != null)
            {
                renderer.EnqueuePass(markerDepthPass);
            }
            if (settings is not null)
            {
                C3RenderPipelineBuilder.ApplyViewDependentEnvironment(
                    settings,
                    camera);
            }
            // The tone pass's brightening, which lit draped markers undo, as
            // the original draws them: they keep their shade and darken in
            // shadow instead of clipping to full colour.
            float toneGain = 1f;
            if (settings is { PostProcessingEnabled: true })
            {
                float intensity = settings.EffectiveToneHdrIntensity;
                toneGain = intensity * (intensity / Mathf.Max(settings.ToneBrightMax, 0.0001f) + 1f) /
                    Mathf.Max(intensity + 1f, 0.0001f);
            }
            Shader.SetGlobalFloat(MarkerToneGainId, toneGain > 0.0001f ? toneGain : 1f);

            if (reflectionPass != null &&
                TryGetWaterReflection(camera, out WaterReflectionRegistration water, out Mesh? previewWater) &&
                !water.Graphics.SkipWaterReflection &&
                reflectionPass.Footprint(camera, water, previewWater, out _, out _))
            {
                renderer.EnqueuePass(reflectionPass);
            }

            if (pass == null || settings is null)
            {
                return;
            }

            pass.ConfigureInput(
                settings.Graphics.FastApproximateAntiAliasingEnabled ||
                settings.Graphics.ScreenSpaceAmbientOcclusionEnabled
                    ? ScriptableRenderPassInput.Depth
                    : ScriptableRenderPassInput.None);
            renderer.EnqueuePass(pass);
        }

        protected override void Dispose(bool disposing)
        {
            RenderPipelineManager.beginCameraRendering -= CullReflection;
            DestroyMaterials();
            reflectionPass?.Dispose();
            reflectionPass = null;
            markerDepthPass?.Dispose();
            markerDepthPass = null;
            pass = null;
        }

        private static bool TryGetSettings(Camera camera, out C3SceneRenderSettings? settings)
        {
            if (camera == null)
            {
                settings = null;
                return false;
            }

            if (Cameras.TryGetValue(
                    camera.GetEntityId(),
                    out CameraRegistration registration) &&
                registration.Settings != null)
            {
                settings = registration.Settings;
                return true;
            }

#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView)
            {
                foreach (CameraRegistration registered in Cameras.Values)
                {
                    if (registered.Camera != null && registered.Settings != null)
                    {
                        settings = registered.Settings;
                        return true;
                    }
                }

                ForgetDestroyed();
            }
#endif

            settings = null;
            return false;
        }

        private static bool TryGetWaterReflection(Camera camera, out WaterReflectionRegistration water,
            out Mesh? previewWater)
        {
            water = default;
            previewWater = null;
            if (camera == null)
            {
                return false;
            }

            if (Cameras.TryGetValue(camera.GetEntityId(), out CameraRegistration registration) &&
                registration.Water is { } registered)
            {
                water = registered;
                previewWater = registration.PreviewWater;
                return true;
            }

#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView)
            {
                foreach (CameraRegistration other in Cameras.Values)
                {
                    if (other.Camera != null && other.Water is { } shown)
                    {
                        water = shown;
                        previewWater = other.PreviewWater;
                        return true;
                    }
                }

                ForgetDestroyed();
            }
#endif

            return false;
        }

#if UNITY_EDITOR
        // Registrations of cameras that are gone, which no game unregistered.
        private static void ForgetDestroyed()
        {
            foreach (EntityId id in Cameras.Where(entry => entry.Value.Camera == null).Select(entry => entry.Key)
                         .ToArray())
            {
                Cameras.Remove(id);
            }
        }
#endif

        // The reflection's own culling: a render graph pass never sees the
        // render context, and the camera's rendering starts after this.
        private void CullReflection(ScriptableRenderContext context, Camera camera)
        {
            if (reflectionPass != null &&
                camera.cameraType != CameraType.Preview && camera.cameraType != CameraType.Reflection &&
                TryGetWaterReflection(camera, out WaterReflectionRegistration water, out Mesh? previewWater) &&
                !water.Graphics.SkipWaterReflection)
            {
                reflectionPass.Cull(context, camera, water, previewWater);
            }
        }

        private sealed class CameraRegistration
        {
            public CameraRegistration(Camera camera) => Camera = camera;

            public Camera Camera { get; }

            public C3SceneRenderSettings? Settings;

            public WaterReflectionRegistration? Water;

            // The game's primary camera draws its terrain markers.
            public bool Markers;

            public Mesh? PreviewWater;
        }

        private readonly struct WaterReflectionRegistration
        {
            public WaterReflectionRegistration(
                Camera camera,
                C3GraphicsSettings graphics,
                float height,
                float sampleMargin,
                IReadOnlyList<Mesh> surfaces)
            {
                Camera = camera;
                Graphics = graphics;
                Height = height;
                SampleMargin = sampleMargin;
                Surfaces = surfaces;
            }

            public Camera Camera { get; }

            // Where the reflection's resolution comes from.
            public C3GraphicsSettings Graphics { get; }

            public float Height { get; }

            // How far from its own screen point the water may sample the
            // reflection, in texture units.
            public float SampleMargin { get; }

            // World-space meshes: water renders at the identity transform.
            public IReadOnlyList<Mesh> Surfaces { get; }
        }

        private sealed class C3WaterReflectionRenderPass : ScriptableRenderPass
        {
            private const float ClipPlaneOffset = 0.02f;
            private static readonly int MaskMarginId = Shader.PropertyToID("_C3WaterMaskMargin");
            private static readonly int ReflectionTextureId =
                Shader.PropertyToID("_C3WaterReflectionTexture");
            private static readonly int ReflectionMatrixId =
                Shader.PropertyToID("_C3WaterReflectionMatrix");
            private static readonly int WorldSpaceCameraPositionId =
                Shader.PropertyToID("_WorldSpaceCameraPos");
            private static readonly int ReflectedCameraOffsetId =
                Shader.PropertyToID("_C3ReflectedCameraOffset");

            private readonly List<ShaderTagId> shaderTags = new()
            {
                new ShaderTagId("UniversalForwardOnly"),
                new ShaderTagId("UniversalForward"),
                new ShaderTagId("SRPDefaultUnlit"),
                new ShaderTagId("LightweightForward")
            };

            private readonly Material? maskMaterial;
            private readonly int maskPass = -1;
            private readonly MaterialPropertyBlock maskProperties = new();
            private Mesh? maskMesh;
            private IReadOnlyList<Mesh>? maskSurfaces;
            private Mesh? maskPreview;
            private float maskHeight;
            // The mask's quads as world XZ corners (x, z of one, then of the
            // other), grouped by area so a view tests only the groups it sees.
            private readonly List<(Bounds Bounds, List<Vector4> Quads)> maskGroups = new();
            private const float MaskGroupSize = 64f;
            private EntityId footprintCamera;
            private int footprintFrame = -1;
            private bool footprintShown;
            private Vector2 footprintLow;
            private Vector2 footprintHigh;
            private readonly Plane[] viewPlanes = new Plane[6];
            private readonly Vector4[] clipCorners = new Vector4[4];
            private readonly Plane[] cullingPlanes = new Plane[6];
            private readonly Plane[] cameraPlanes = new Plane[6];
            private CullingResults reflectionCulling;
            private EntityId culledCamera;
            private int culledFrame = -1;

            public C3WaterReflectionRenderPass(Shader? shader)
            {
                profilingSampler = new ProfilingSampler("Cossacks water reflection");
                if (shader != null)
                {
                    maskMaterial = CoreUtils.CreateEngineMaterial(shader);
                    maskPass = maskMaterial.FindPass("Water Reflection Mask");
                }
            }

            public void Dispose()
            {
                CoreUtils.Destroy(maskMaterial);
                CoreUtils.Destroy(maskMesh);
            }

            // The water footprint as few quads. A surface holds one quad per
            // water field (C3WaterBuilder); runs of fields along a row merge,
            // which leaves a few hundred quads for a map's water.
            private Mesh MaskMesh(IReadOnlyList<Mesh> surfaces, float height, Mesh? previewWater)
            {
                if (maskMesh != null && ReferenceEquals(maskSurfaces, surfaces) && maskHeight == height &&
                    ReferenceEquals(maskPreview, previewWater))
                {
                    return maskMesh;
                }

                var fields = new List<(float Y, float Z0, float Z1, float X0, float X1)>();
                var points = new List<Vector3>();
                foreach (Mesh? surface in previewWater == null ? surfaces : surfaces.Append(previewWater))
                {
                    if (surface == null) continue;
                    surface.GetVertices(points);
                    for (int index = 0; index + 3 < points.Count; index += 4)
                    {
                        Vector3 first = points[index];
                        Vector3 last = points[index + 3];
                        fields.Add((first.y, first.z, last.z, first.x, last.x));
                    }
                }

                fields.Sort();
                var vertices = new List<Vector3>();
                var quads = new List<Vector4>();
                maskGroups.Clear();
                var groups = new Dictionary<Vector2Int, int>();
                var indices = new List<int>();
                for (int start = 0; start < fields.Count;)
                {
                    var field = fields[start];
                    float right = field.X1;
                    int next = start + 1;
                    // Neighbouring fields meet at edges computed apart; a
                    // hair of tolerance only widens the mask.
                    while (next < fields.Count &&
                        fields[next].Y == field.Y &&
                        fields[next].Z0 == field.Z0 &&
                        fields[next].Z1 == field.Z1 &&
                        fields[next].X0 <= right + 0.001f)
                    {
                        right = Mathf.Max(right, fields[next].X1);
                        next++;
                    }

                    Vector4 maskQuad = new(field.X0, field.Z0, right, field.Z1);
                    Bounds quadBounds = new();
                    quadBounds.SetMinMax(
                        new Vector3(Mathf.Min(field.X0, right), field.Y, Mathf.Min(field.Z0, field.Z1)),
                        new Vector3(Mathf.Max(field.X0, right), field.Y, Mathf.Max(field.Z0, field.Z1)));
                    // The sea past the map is a few quads larger than a group.
                    Vector2Int cell = quadBounds.size.x > MaskGroupSize || quadBounds.size.z > MaskGroupSize
                        ? new Vector2Int(int.MinValue, maskGroups.Count)
                        : new Vector2Int(
                            Mathf.FloorToInt(quadBounds.center.x / MaskGroupSize),
                            Mathf.FloorToInt(quadBounds.center.z / MaskGroupSize));
                    if (groups.TryGetValue(cell, out int group))
                    {
                        (Bounds bounds, List<Vector4> grouped) = maskGroups[group];
                        bounds.Encapsulate(quadBounds);
                        grouped.Add(maskQuad);
                        maskGroups[group] = (bounds, grouped);
                    }
                    else
                    {
                        groups.Add(cell, maskGroups.Count);
                        maskGroups.Add((quadBounds, new List<Vector4> { maskQuad }));
                    }
                    int first = vertices.Count;
                    for (int corner = 0; corner < 4; corner++)
                    {
                        vertices.Add(new Vector3(field.X0, field.Y, field.Z0));
                        quads.Add(new Vector4(right, field.Z1, corner & 1, corner >> 1));
                    }
                    indices.Add(first);
                    indices.Add(first + 1);
                    indices.Add(first + 2);
                    indices.Add(first + 1);
                    indices.Add(first + 3);
                    indices.Add(first + 2);
                    start = next;
                }

                if (maskMesh == null)
                {
                    maskMesh = new Mesh { name = "C3 Water Reflection Mask" };
                }

                maskMesh.Clear();
                maskMesh.indexFormat = vertices.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
                maskMesh.SetVertices(vertices);
                maskMesh.SetUVs(0, quads);
                maskMesh.SetTriangles(indices, 0, calculateBounds: false);
                maskMesh.UploadMeshData(markNoLongerReadable: false);
                maskSurfaces = surfaces;
                maskPreview = previewWater;
                maskHeight = height;
                return maskMesh;
            }

            // The water's footprint on screen in normalized device
            // coordinates: the mask's bounds grown by the sampling margin.
            // False when no water is on screen: the reflection would show
            // nowhere.
            internal bool Footprint(Camera camera, WaterReflectionRegistration water, Mesh? previewWater,
                out Vector2 low, out Vector2 high)
            {
                if (footprintFrame == Time.frameCount && footprintCamera == camera.GetEntityId())
                {
                    low = footprintLow;
                    high = footprintHigh;
                    return footprintShown;
                }

                MaskMesh(water.Surfaces, water.Height, previewWater);
                float margin = 2f * (water.SampleMargin + 1f / water.Graphics.CurrentWaterReflectionResolution);
                Matrix4x4 viewProjection = camera.projectionMatrix * camera.worldToCameraMatrix;
                GeometryUtility.CalculateFrustumPlanes(viewProjection, viewPlanes);
                low = new Vector2(float.MaxValue, float.MaxValue);
                high = new Vector2(float.MinValue, float.MinValue);
                foreach ((Bounds bounds, List<Vector4> quads) in maskGroups)
                {
                    // Off screen, a quad has no water pixel to sample.
                    if (!GeometryUtility.TestPlanesAABB(viewPlanes, bounds)) continue;
                    foreach (Vector4 quad in quads)
                    {
                        for (int corner = 0; corner < 4; corner++)
                        {
                            // Around the quad: x0z0, x1z0, x1z1, x0z1.
                            bool right = corner is 1 or 2;
                            bool far = corner >= 2;
                            clipCorners[corner] = viewProjection * new Vector4(
                                right ? quad.z : quad.x, water.Height, far ? quad.w : quad.y, 1f);
                        }

                        // The edge-world sea reaches behind the camera, where
                        // points have no screen position: the quad's bounds are
                        // those of its part in front.
                        Vector2 quadLow = new(float.MaxValue, float.MaxValue);
                        Vector2 quadHigh = new(float.MinValue, float.MinValue);
                        bool inFront = false;
                        for (int corner = 0; corner < 4; corner++)
                        {
                            Vector4 a = clipCorners[corner];
                            Vector4 b = clipCorners[(corner + 1) & 3];
                            if (a.w > MinimumClipW)
                            {
                                Include(a, ref quadLow, ref quadHigh);
                                inFront = true;
                            }
                            if ((a.w > MinimumClipW) != (b.w > MinimumClipW))
                            {
                                Include(Vector4.Lerp(a, b, (MinimumClipW - a.w) / (b.w - a.w)), ref quadLow, ref quadHigh);
                                inFront = true;
                            }
                        }

                        if (!inFront) continue;
                        quadLow -= new Vector2(margin, margin);
                        quadHigh += new Vector2(margin, margin);
                        if (quadHigh.x < -1f || quadHigh.y < -1f || quadLow.x > 1f || quadLow.y > 1f) continue;
                        low = Vector2.Min(low, quadLow);
                        high = Vector2.Max(high, quadHigh);
                    }
                }

                low = Vector2.Max(low, new Vector2(-1f, -1f));
                high = Vector2.Min(high, new Vector2(1f, 1f));
                footprintShown = low.x < high.x && low.y < high.y;
                footprintLow = low;
                footprintHigh = high;
                footprintCamera = camera.GetEntityId();
                footprintFrame = Time.frameCount;
                return footprintShown;
            }

            private const float MinimumClipW = 1e-4f;

            private static void Include(Vector4 clip, ref Vector2 low, ref Vector2 high)
            {
                Vector2 point = new(clip.x / clip.w, clip.y / clip.w);
                low = Vector2.Min(low, point);
                high = Vector2.Max(high, point);
            }

            // The reflection shows only through the footprint, so it draws
            // only what the reflected camera sees through it. The camera's
            // own culling would keep every unit and building on screen, and
            // the reflection would transform and draw them all again behind
            // the mask.
            internal void Cull(ScriptableRenderContext context, Camera camera,
                WaterReflectionRegistration water, Mesh? previewWater)
            {
                culledFrame = -1;
                if (!camera.TryGetCullingParameters(false, out ScriptableCullingParameters parameters) ||
                    !Footprint(camera, water, previewWater, out Vector2 low, out Vector2 high))
                {
                    return;
                }

                (Matrix4x4 view, Matrix4x4 projection) = Reflected(camera, camera.worldToCameraMatrix, water.Height);
                Matrix4x4 footprint = Matrix4x4.identity;
                footprint.m00 = 2f / (high.x - low.x);
                footprint.m03 = -(high.x + low.x) / (high.x - low.x);
                footprint.m11 = 2f / (high.y - low.y);
                footprint.m13 = -(high.y + low.y) / (high.y - low.y);
                Matrix4x4 culling = footprint * projection * view;
                GeometryUtility.CalculateFrustumPlanes(culling, cullingPlanes);
                // The oblique projection's near plane is the water; its far
                // plane leans, so the far plane is the camera's own.
                GeometryUtility.CalculateFrustumPlanes(camera.projectionMatrix * view, cameraPlanes);
                cullingPlanes[5] = cameraPlanes[5];
                parameters.cullingMatrix = culling;
                for (int index = 0; index < cullingPlanes.Length; index++)
                {
                    parameters.SetCullingPlane(index, cullingPlanes[index]);
                }

                parameters.cullingPlaneCount = cullingPlanes.Length;
                parameters.cullingOptions &= ~CullingOptions.ShadowCasters;
                reflectionCulling = context.Cull(ref parameters);
                culledCamera = camera.GetEntityId();
                culledFrame = Time.frameCount;
            }

            // The view mirrored in the water and its projection clipped at
            // the water.
            private static (Matrix4x4 View, Matrix4x4 Projection) Reflected(
                Camera camera, Matrix4x4 originalView, float waterHeight)
            {
                Matrix4x4 reflectedView = originalView * Reflection(waterHeight);
                Vector3 planePosition = new(0f, waterHeight + ClipPlaneOffset, 0f);
                Vector3 cameraSpacePosition = reflectedView.MultiplyPoint(planePosition);
                Vector3 cameraSpaceNormal = reflectedView.MultiplyVector(Vector3.up).normalized;
                Vector4 clipPlane = new(
                    cameraSpaceNormal.x,
                    cameraSpaceNormal.y,
                    cameraSpaceNormal.z,
                    -Vector3.Dot(cameraSpacePosition, cameraSpaceNormal));
                return (reflectedView, camera.CalculateObliqueMatrix(clipPlane));
            }

            private static Matrix4x4 Reflection(float waterHeight)
            {
                Matrix4x4 reflection = Matrix4x4.identity;
                reflection.m11 = -1f;
                reflection.m13 = waterHeight * 2f;
                return reflection;
            }

            public override void RecordRenderGraph(
                RenderGraph renderGraph,
                ContextContainer frameData)
            {
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                Camera camera = cameraData.camera;
                if (cameraData.xr.enabled ||
                    !TryGetWaterReflection(camera, out WaterReflectionRegistration water, out Mesh? previewWater))
                {
                    return;
                }

                float waterHeight = water.Height;
                IReadOnlyList<Mesh> surfaces = water.Surfaces;

                int textureSize = water.Graphics.CurrentWaterReflectionResolution;

                UniversalRenderingData renderingData = frameData.Get<UniversalRenderingData>();
                UniversalLightData lightData = frameData.Get<UniversalLightData>();
                Matrix4x4 originalView = cameraData.GetViewMatrix();
                Matrix4x4 originalProjection = cameraData.GetProjectionMatrix();
                (Matrix4x4 reflectedView, Matrix4x4 reflectedProjection) = Reflected(camera, originalView, waterHeight);
                Vector3 reflectedCameraPosition = Reflection(waterHeight).MultiplyPoint(
                    cameraData.worldSpaceCameraPos);
                // Culled for this frame before the camera rendered; a camera
                // the culling missed keeps its own.
                CullingResults culling = culledFrame == Time.frameCount && culledCamera == camera.GetEntityId()
                    ? reflectionCulling
                    : renderingData.cullResults;

                TextureDesc colorDescriptor = new(textureSize, textureSize)
                {
                    name = "C3 Water Reflection",
                    colorFormat = GraphicsFormat.R8G8B8A8_UNorm,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    clearBuffer = false
                };
                TextureDesc depthDescriptor = new(textureSize, textureSize)
                {
                    name = "C3 Water Reflection Depth",
                    depthBufferBits = DepthBits.Depth24,
                    clearBuffer = false
                };
                TextureHandle reflectionTexture = renderGraph.CreateTexture(colorDescriptor);
                TextureHandle reflectionDepth = renderGraph.CreateTexture(depthDescriptor);

                FilteringSettings opaqueFilter = FilteringSettings.defaultValue;
                opaqueFilter.renderQueueRange = RenderQueueRange.opaque;
                opaqueFilter.layerMask = camera.cullingMask;
                opaqueFilter.renderingLayerMask =
                    uint.MaxValue & ~(WaterRenderingLayerMask | UnreflectedRenderingLayerMask);
                DrawingSettings opaqueDrawing = RenderingUtils.CreateDrawingSettings(
                    shaderTags,
                    renderingData,
                    cameraData,
                    lightData,
                    cameraData.defaultOpaqueSortFlags);
                SortingSettings opaqueSorting = opaqueDrawing.sortingSettings;
                opaqueSorting.worldToCameraMatrix = reflectedView;
                opaqueSorting.cameraPosition = reflectedCameraPosition;
                opaqueDrawing.sortingSettings = opaqueSorting;
                RendererListHandle opaqueRenderers = renderGraph.CreateRendererList(
                    new RendererListParams(
                        culling,
                        opaqueDrawing,
                        opaqueFilter));

                FilteringSettings transparentFilter = opaqueFilter;
                transparentFilter.renderQueueRange = RenderQueueRange.transparent;
                DrawingSettings transparentDrawing = RenderingUtils.CreateDrawingSettings(
                    shaderTags,
                    renderingData,
                    cameraData,
                    lightData,
                    SortingCriteria.CommonTransparent);
                SortingSettings transparentSorting = transparentDrawing.sortingSettings;
                transparentSorting.worldToCameraMatrix = reflectedView;
                transparentSorting.cameraPosition = reflectedCameraPosition;
                transparentDrawing.sortingSettings = transparentSorting;
                RendererListHandle transparentRenderers = renderGraph.CreateRendererList(
                    new RendererListParams(
                        culling,
                        transparentDrawing,
                        transparentFilter));

                Matrix4x4 textureBias = Matrix4x4.identity;
                textureBias.m00 = 0.5f;
                textureBias.m11 = 0.5f;
                textureBias.m03 = 0.5f;
                textureBias.m13 = 0.5f;

                using IRasterRenderGraphBuilder builder =
                    renderGraph.AddRasterRenderPass<ReflectionPassData>(
                        "C3 Water Reflection",
                        out ReflectionPassData data,
                        profilingSampler);
                data.opaqueRenderers = opaqueRenderers;
                data.transparentRenderers = transparentRenderers;
                data.originalView = originalView;
                data.originalProjection = originalProjection;
                data.reflectedView = reflectedView;
                data.reflectedProjection = reflectedProjection;
                data.originalCameraPosition = cameraData.worldSpaceCameraPos;
                data.reflectedCameraPosition = reflectedCameraPosition;
                data.reflectionTextureMatrix = textureBias *
                    reflectedProjection *
                    reflectedView;
                data.markersEnabled = Shader.GetGlobalFloat(MarkerCameraEnabledId);
                data.freeSky = Shader.GetGlobalFloat(FreeSkyId);
                data.maskMaterial = maskPass >= 0 ? maskMaterial : null;
                data.maskPass = maskPass;
                data.maskMesh = data.maskMaterial != null ? MaskMesh(surfaces, waterHeight, previewWater) : null;
                data.maskProperties = maskProperties;
                // Texture units span half as much as clip space. One more
                // texel keeps bilinear lookups at the edge off cleared black.
                maskProperties.SetFloat(MaskMarginId, 2f * (water.SampleMargin + 1f / textureSize));

                builder.UseAllGlobalTextures(true);
                builder.UseRendererList(opaqueRenderers);
                builder.UseRendererList(transparentRenderers);
                builder.SetRenderAttachment(
                    reflectionTexture,
                    0,
                    AccessFlags.Write);
                builder.SetRenderAttachmentDepth(
                    reflectionDepth,
                    AccessFlags.Write);
                builder.SetGlobalTextureAfterPass(
                    reflectionTexture,
                    ReflectionTextureId);
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (
                    ReflectionPassData passData,
                    RasterGraphContext context) => ExecuteReflection(passData, context));
            }

            private static void ExecuteReflection(
                ReflectionPassData data,
                RasterGraphContext context)
            {
                Material? mask = data.maskMaterial;
                context.cmd.ClearRenderTarget(
                    RTClearFlags.All,
                    Color.black,
                    mask != null ? 0f : 1f,
                    0);
                context.cmd.SetGlobalVector(
                    WorldSpaceCameraPositionId,
                    data.reflectedCameraPosition);
                context.cmd.SetGlobalVector(
                    ReflectedCameraOffsetId,
                    data.originalCameraPosition - data.reflectedCameraPosition);
                context.cmd.SetGlobalFloat(MarkerCameraEnabledId, 0);
                // A bright sky in the water washes it out and hides the clouds' reflection.
                context.cmd.SetGlobalFloat(FreeSkyId, 0);
                context.cmd.SetViewProjectionMatrices(
                    data.reflectedView,
                    data.reflectedProjection);
                if (mask != null)
                {
                    context.cmd.DrawMesh(data.maskMesh!, Matrix4x4.identity, mask, 0, data.maskPass, data.maskProperties);
                }

                context.cmd.SetInvertCulling(true);
                context.cmd.DrawRendererList(data.opaqueRenderers);
                context.cmd.DrawRendererList(data.transparentRenderers);
                context.cmd.SetInvertCulling(false);
                context.cmd.SetGlobalFloat(MarkerCameraEnabledId, data.markersEnabled);
                context.cmd.SetGlobalFloat(FreeSkyId, data.freeSky);
                context.cmd.SetViewProjectionMatrices(
                    data.originalView,
                    data.originalProjection);
                context.cmd.SetGlobalVector(
                    WorldSpaceCameraPositionId,
                    data.originalCameraPosition);
                context.cmd.SetGlobalVector(ReflectedCameraOffsetId, Vector4.zero);
                context.cmd.SetGlobalMatrix(
                    ReflectionMatrixId,
                    data.reflectionTextureMatrix);
            }

            private sealed class ReflectionPassData
            {
                public RendererListHandle opaqueRenderers;
                public RendererListHandle transparentRenderers;
                public Matrix4x4 originalView;
                public Matrix4x4 originalProjection;
                public Matrix4x4 reflectedView;
                public Matrix4x4 reflectedProjection;
                public Matrix4x4 reflectionTextureMatrix;
                public Vector3 originalCameraPosition;
                public Vector3 reflectedCameraPosition;
                public float markersEnabled;
                public float freeSky;
                public Material? maskMaterial;
                public int maskPass;
                public Mesh? maskMesh;
                public MaterialPropertyBlock? maskProperties;
            }
        }

        private sealed class C3ToneRenderPass : ScriptableRenderPass
        {
            private const int FilterPass = 0;
            private const int BlurPass = 1;
            private const int TonePass = 2;
            private const int SsaoPass = 4;
            private const int SsaoDepthPass = 6;
            private static readonly int BlitTextureId = Shader.PropertyToID("_BlitTexture");
            private static readonly int BlitScaleBiasId = Shader.PropertyToID("_BlitScaleBias");
            private static readonly int OcclusionTextureId = Shader.PropertyToID("_C3OcclusionTexture");
            private static readonly int OcclusionSizeId = Shader.PropertyToID("_C3OcclusionSize");
            private static readonly int SsaoDepthTextureId = Shader.PropertyToID("_C3SsaoDepthTexture");
            private static readonly int BlurTextureId = Shader.PropertyToID("_C3BlurTexture");
            private static readonly int HdrTextureId = Shader.PropertyToID("_C3HdrTexture");
            private static readonly int DepthTextureId = Shader.PropertyToID("_C3DepthTexture");
            private static readonly int BlurOffsetId = Shader.PropertyToID("_C3BlurOffset");
            private static readonly int HdrFilterColorId = Shader.PropertyToID("_C3HdrFilterColor");
            private static readonly int HdrFilterRangeId = Shader.PropertyToID("_C3HdrFilterRange");
            private static readonly int ToneId = Shader.PropertyToID("_C3Tone");
            private static readonly int ToneColorId = Shader.PropertyToID("_C3ToneColor");
            private static readonly int ContrastId = Shader.PropertyToID("_C3Contrast");
            private static readonly int AverageLuminanceId = Shader.PropertyToID("_C3AverageLuminance");
            private static readonly int VignetteId = Shader.PropertyToID("_C3Vignette");
            private static readonly int FxaaEnabledId = Shader.PropertyToID("_C3FxaaEnabled");
            private static readonly int ToneEncodeId = Shader.PropertyToID("_C3ToneEncode");
            private static readonly int SsaoId = Shader.PropertyToID("_C3Ssao");
            private static readonly int SsaoDepthId = Shader.PropertyToID("_C3SsaoDepth");
            private static readonly int SsaoColorId = Shader.PropertyToID("_C3SsaoColor");
            internal static readonly int FogEnabledId = Shader.PropertyToID("_C3FogEnabled");
            internal static readonly int FogEdgeId = Shader.PropertyToID("_C3FogEdge");
            private static readonly int FogInverseViewProjectionId =
                Shader.PropertyToID("_C3FogInverseViewProjection");
            private static readonly MaterialPropertyBlock Properties = new();

            // Draw commands retain the material, so a keyword changed for one
            // pass would also change earlier queued draws. Each keyword
            // combination gets its own material instead. A uniform branch
            // still binds the fog structured buffer on D3D12, so cameras
            // without fog need a variant with no fog resource.
            private readonly Material[] materials;

            public C3ToneRenderPass(Material[] materials)
            {
                this.materials = materials;
                profilingSampler = new ProfilingSampler("Cossacks tone mapping");
            }

            public override void RecordRenderGraph(
                RenderGraph renderGraph,
                ContextContainer frameData)
            {
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                if (!TryGetSettings(cameraData.camera, out C3SceneRenderSettings? settings) ||
                    settings is null)
                {
                    return;
                }

                UniversalResourceData resources = frameData.Get<UniversalResourceData>();
                if (resources.isActiveTargetBackBuffer)
                {
                    Debug.LogError(
                        "Cossacks tone mapping requires an intermediate camera color texture");
                    return;
                }

                TextureHandle source = resources.activeColorTexture;
                TextureDesc sourceDescriptor = renderGraph.GetTextureDesc(source);
                TextureDesc fullDescriptor = PrepareDescriptor(
                    sourceDescriptor,
                    "C3 Tone Output");
                TextureHandle destination = renderGraph.CreateTexture(fullDescriptor);

                TextureHandle blur = source;
                TextureHandle hdr = source;
                if (settings.PostProcessingEnabled)
                {
                    TextureDesc filterDescriptor = PrepareFilterDescriptor(sourceDescriptor);
                    blur = RecordBlur(
                        renderGraph,
                        source,
                        filterDescriptor,
                        settings.BlurPasses,
                        settings,
                        "C3 Blur");

                    TextureHandle filtered = renderGraph.CreateTexture(
                        Rename(filterDescriptor, "C3 HDR Filter"));
                    RecordPass(
                        renderGraph,
                        "C3 HDR Filter",
                        source,
                        filtered,
                        TextureHandle.nullHandle,
                        TextureHandle.nullHandle,
                        FilterPass,
                        settings);
                    hdr = RecordBlur(
                        renderGraph,
                        filtered,
                        filterDescriptor,
                        settings.HdrPasses,
                        settings,
                        "C3 HDR Blur");
                }

                TextureHandle occlusion = TextureHandle.nullHandle;
                bool halfSsao = false;
                Vector4 occlusionSize = default;
                if (settings.Graphics.ScreenSpaceAmbientOcclusionEnabled)
                {
                    TextureDesc occlusionDescriptor = Rename(fullDescriptor, "C3 SSAO");
                    occlusionDescriptor.colorFormat = GraphicsFormat.R32_SFloat;
                    halfSsao = !settings.Graphics.FullResolutionSsao &&
                        settings.SsaoCap > 0f && settings.SsaoMultiplier > 0f;
                    if (halfSsao)
                    {
                        Vector2Int dimensions = fullDescriptor.CalculateFinalDimensions();
                        occlusionDescriptor.sizeMode = TextureSizeMode.Explicit;
                        occlusionDescriptor.width = Mathf.Max((dimensions.x + 1) / 2, 1);
                        occlusionDescriptor.height = Mathf.Max((dimensions.y + 1) / 2, 1);
                        occlusionDescriptor.useDynamicScale = false;
                        occlusionDescriptor.useDynamicScaleExplicit = false;
                        occlusionDescriptor.colorFormat = GraphicsFormat.R32G32_SFloat;
                        occlusionSize = new Vector4(occlusionDescriptor.width, occlusionDescriptor.height,
                            1f / occlusionDescriptor.width, 1f / occlusionDescriptor.height);
                    }
                    occlusion = renderGraph.CreateTexture(occlusionDescriptor);
                    TextureHandle ssaoDepth = TextureHandle.nullHandle;
                    if (halfSsao)
                    {
                        TextureDesc depthDescriptor = Rename(occlusionDescriptor, "C3 SSAO Depth");
                        depthDescriptor.colorFormat = GraphicsFormat.R32_SFloat;
                        ssaoDepth = renderGraph.CreateTexture(depthDescriptor);
                        RecordPass(
                            renderGraph,
                            "C3 SSAO Depth",
                            source,
                            ssaoDepth,
                            TextureHandle.nullHandle,
                            TextureHandle.nullHandle,
                            SsaoDepthPass,
                            settings,
                            resources.cameraDepthTexture,
                            cameraData.camera.nearClipPlane,
                            cameraData.camera.farClipPlane);
                    }
                    PassData ssao = RecordPass(
                        renderGraph,
                        "C3 SSAO",
                        source,
                        occlusion,
                        TextureHandle.nullHandle,
                        TextureHandle.nullHandle,
                        SsaoPass,
                        settings,
                        resources.cameraDepthTexture,
                        cameraData.camera.nearClipPlane,
                        cameraData.camera.farClipPlane,
                        ssaoDepth: ssaoDepth);
                    ssao.material = materials[VariantIndex(false, halfSsao)];
                }

                // Fog of war darkens what the local player cannot see; its
                // owner turns the global switch on for a match with fog.
                bool fog = cameraData.camera.cameraType != CameraType.SceneView &&
                    Shader.GetGlobalFloat(FogEnabledId) > 0.5f;
                // Without it, a match still forces fog past the map edge,
                // except for a free camera: that fog lies on the plane at
                // height 0, and a view along the ground meets the plane far
                // past the edge, fogging a band over what stands nearer.
                bool edge = !fog && cameraData.camera.cameraType != CameraType.SceneView &&
                    Shader.GetGlobalFloat(FogEdgeId) > 0.5f &&
                    !(cameraData.camera.TryGetComponent(out C3Terrain.C3TerrainCameraController free) && free.Unrestricted);
                PassData tone = RecordPass(
                    renderGraph,
                    "C3 Tone",
                    source,
                    destination,
                    blur,
                    hdr,
                    TonePass,
                    settings,
                    settings.Graphics.FastApproximateAntiAliasingEnabled ||
                    settings.Graphics.ScreenSpaceAmbientOcclusionEnabled
                        ? resources.cameraDepthTexture
                        : TextureHandle.nullHandle,
                    cameraData.camera.nearClipPlane,
                    cameraData.camera.farClipPlane,
                    occlusion);
                tone.material = materials[VariantIndex(fog, halfSsao, (fog || edge) && FogCloudsShown(settings.Graphics), edge)];
                tone.occlusionSize = occlusionSize;
                tone.encode = !(cameraData.camera.targetTexture is { } target &&
                    GammaFrames.Contains(target.GetEntityId()));
                tone.fogInverseViewProjection = (GL.GetGPUProjectionMatrix(
                    cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix()).inverse;
                if (settings.Graphics.EditorOutlineFrame == Time.frameCount)
                    C3EditorOutlinePass.Record(renderGraph, frameData, destination);
                resources.cameraColor = destination;
            }

            private static int VariantIndex(bool fog, bool halfSsao, bool clouds = false, bool edge = false) =>
                (fog ? 1 : 0) | (halfSsao ? 2 : 0) | (clouds ? 4 : 0) | (edge ? 8 : 0);

            private TextureHandle RecordBlur(
                RenderGraph renderGraph,
                TextureHandle source,
                TextureDesc descriptor,
                int passCount,
                C3SceneRenderSettings settings,
                string name)
            {
                if (passCount <= 0)
                {
                    return source;
                }

                TextureHandle ping = renderGraph.CreateTexture(Rename(descriptor, $"{name} Ping"));
                TextureHandle pong = passCount > 1
                    ? renderGraph.CreateTexture(Rename(descriptor, $"{name} Pong"))
                    : TextureHandle.nullHandle;
                TextureHandle current = source;
                for (int index = 0; index < passCount; index++)
                {
                    TextureHandle output = index % 2 == 0 ? ping : pong;
                    RecordPass(
                        renderGraph,
                        $"{name} {index + 1}",
                        current,
                        output,
                        TextureHandle.nullHandle,
                        TextureHandle.nullHandle,
                        BlurPass,
                        settings);
                    current = output;
                }

                return current;
            }

            private PassData RecordPass(
                RenderGraph renderGraph,
                string name,
                TextureHandle source,
                TextureHandle destination,
                TextureHandle blur,
                TextureHandle hdr,
                int shaderPass,
                C3SceneRenderSettings settings,
                TextureHandle depth = default,
                float nearClipPlane = 0f,
                float farClipPlane = 0f,
                TextureHandle occlusion = default,
                TextureHandle ssaoDepth = default)
            {
                using IRasterRenderGraphBuilder builder =
                    renderGraph.AddRasterRenderPass<PassData>(
                        name,
                        out PassData data,
                        profilingSampler);
                data.source = source;
                data.destination = destination;
                data.blur = blur;
                data.hdr = hdr;
                data.depth = depth;
                data.occlusion = occlusion;
                data.ssaoDepth = ssaoDepth;
                data.material = materials[0];
                data.shaderPass = shaderPass;
                data.settings = settings;
                data.nearClipPlane = nearClipPlane;
                data.farClipPlane = farClipPlane;
                // RenderGraph reuses this data across different shader passes.
                data.occlusionSize = default;
                data.fogInverseViewProjection = default;
                data.encode = true;

                builder.UseTexture(source, AccessFlags.Read);
                if (blur.IsValid())
                {
                    builder.UseTexture(blur, AccessFlags.Read);
                }

                if (hdr.IsValid())
                {
                    builder.UseTexture(hdr, AccessFlags.Read);
                }

                if (depth.IsValid())
                {
                    builder.UseTexture(depth, AccessFlags.Read);
                }

                if (occlusion.IsValid())
                {
                    builder.UseTexture(occlusion, AccessFlags.Read);
                }

                if (ssaoDepth.IsValid())
                {
                    builder.UseTexture(ssaoDepth, AccessFlags.Read);
                }

                builder.SetRenderAttachment(destination, 0, AccessFlags.Write);
                builder.SetRenderFunc(static (PassData passData, RasterGraphContext context) =>
                    ExecutePass(passData, context));
                return data;
            }

            private static void ExecutePass(PassData data, RasterGraphContext context)
            {
                if (data.settings is null)
                {
                    return;
                }

                C3SceneRenderSettings settings = data.settings;
                Properties.Clear();
                Properties.SetTexture(BlitTextureId, data.source);
                Properties.SetVector(BlitScaleBiasId, new Vector4(1f, 1f, 0f, 0f));

                if (data.shaderPass == FilterPass)
                {
                    Properties.SetVector(HdrFilterColorId, settings.HdrFilterColor);
                    Properties.SetVector(HdrFilterRangeId, settings.HdrFilterRange);
                }
                else if (data.shaderPass == BlurPass)
                {
                    Properties.SetFloat(BlurOffsetId, data.settings.BlurOffset);
                }
                else if (data.shaderPass is TonePass or SsaoPass or SsaoDepthPass)
                {
                    if (data.shaderPass == TonePass)
                    {
                        Properties.SetTexture(BlurTextureId, data.blur);
                        Properties.SetTexture(HdrTextureId, data.hdr);
                    }
                    Properties.SetVector(ToneId, new Vector4(
                        settings.BlurOpacity,
                        settings.EffectiveToneHdrIntensity,
                        settings.ToneBrightMax,
                        settings.PostProcessingEnabled ? 1f : 0f));
                    Properties.SetVector(ToneColorId, data.settings.ToneColor);
                    Properties.SetVector(ContrastId, new Vector4(
                        data.settings.Brightness,
                        data.settings.Saturation,
                        data.settings.Contrast,
                        data.settings.AfterBlur));
                    Properties.SetVector(AverageLuminanceId, new Vector4(
                        data.settings.AverageLuminance.x,
                        data.settings.AverageLuminance.y,
                        data.settings.AverageLuminance.z,
                        data.settings.ContrastEnabled ? 1f : 0f));
                    Properties.SetVector(VignetteId, new Vector4(
                        data.settings.VignetteInner,
                        data.settings.VignetteOuter,
                        data.settings.VignetteAdjust,
                        data.settings.ContrastEnabled ? 1f : 0f));
                    Properties.SetFloat(ToneEncodeId, data.encode ? 1f : 0f);
                    Properties.SetFloat(
                        FxaaEnabledId,
                        settings.Graphics.FastApproximateAntiAliasingEnabled ? 1f : 0f);
                    Properties.SetVector(SsaoId, new Vector4(
                        settings.Graphics.ScreenSpaceAmbientOcclusionEnabled ? 1f : 0f,
                        data.settings.SsaoDepthTolerance,
                        data.settings.SsaoCap,
                        data.settings.SsaoMultiplier));
                    Properties.SetVector(SsaoDepthId, new Vector4(
                        data.nearClipPlane,
                        data.farClipPlane * data.settings.SsaoDepthMultiplier,
                        data.settings.SsaoRange,
                        SystemInfo.graphicsDeviceVendorID == 0x1002 ? 1f : 1.2f));
                    Properties.SetVector(SsaoColorId, data.settings.SsaoColor);
                    if (data.depth.IsValid())
                    {
                        Properties.SetTexture(DepthTextureId, data.depth);
                    }

                    if (data.occlusion.IsValid())
                    {
                        Properties.SetTexture(OcclusionTextureId, data.occlusion);
                    }
                    Properties.SetVector(OcclusionSizeId, data.occlusionSize);
                    if (data.ssaoDepth.IsValid())
                    {
                        Properties.SetTexture(SsaoDepthTextureId, data.ssaoDepth);
                    }

                    Properties.SetMatrix(FogInverseViewProjectionId, data.fogInverseViewProjection);
                }

                Material material = data.material ?? throw new InvalidOperationException(
                    "The tone render pass has no material.");
                CoreUtils.DrawFullScreen(
                    context.cmd,
                    material,
                    Properties,
                    data.shaderPass);
            }

            private static TextureDesc PrepareDescriptor(TextureDesc descriptor, string name)
            {
                descriptor.name = name;
                descriptor.clearBuffer = false;
                descriptor.msaaSamples = MSAASamples.None;
                descriptor.bindTextureMS = false;
                descriptor.useMipMap = false;
                descriptor.autoGenerateMips = false;
                descriptor.filterMode = FilterMode.Bilinear;
                descriptor.wrapMode = TextureWrapMode.Clamp;
                return descriptor;
            }

            private static TextureDesc PrepareFilterDescriptor(TextureDesc sourceDescriptor)
            {
                TextureDesc descriptor = PrepareDescriptor(sourceDescriptor, "C3 Filter");
                Vector2Int dimensions = sourceDescriptor.CalculateFinalDimensions();
                descriptor.sizeMode = TextureSizeMode.Explicit;
                descriptor.width = Mathf.Max(dimensions.x / 4, 1);
                descriptor.height = Mathf.Max(dimensions.y / 4, 1);
                descriptor.useDynamicScale = false;
                descriptor.useDynamicScaleExplicit = false;
                return descriptor;
            }

            private static TextureDesc Rename(TextureDesc descriptor, string name)
            {
                descriptor.name = name;
                return descriptor;
            }

            private sealed class PassData
            {
                public TextureHandle source;
                public TextureHandle destination;
                public TextureHandle blur;
                public TextureHandle hdr;
                public TextureHandle depth;
                public TextureHandle occlusion;
                public TextureHandle ssaoDepth;
                public Material? material;
                public int shaderPass;
                public C3SceneRenderSettings? settings;
                public float nearClipPlane;
                public float farClipPlane;
                public Vector4 occlusionSize;
                public Matrix4x4 fogInverseViewProjection;
                public bool encode;
            }
        }
    }
}
