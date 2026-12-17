// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using C3Terrain;
using C3Water;
using UnityEngine;

namespace C3EdgeWorld
{
    // The world past the playable edge: skirt, edge water, scenery and the
    // mist that hides where they end. Presentation only: no gameplay, no
    // collision, no picking.
    public sealed class C3EdgeWorldInstance
    {
        private static readonly int MistId = Shader.PropertyToID("_C3EdgeMist");
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] WaterTextures = { "_DiffuseMap", "_WaveMap" };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] WaterVectors = { "_DepthParams", "_MapSize" };

        private readonly C3Settings settings;
        private readonly GameObject root;
        private readonly C3TerrainInstance terrain;
        private readonly C3WaterInstance water;
        private readonly List<Mesh> meshes;
        private readonly List<Mesh> waterMeshes;
        private readonly Material? waterMaterial;
        private readonly Texture2D? heightTexture;
        private (float FieldOfView, float Aspect, float Far, float Pitch, float Height, float Beyond, float Minimum) reachInputs;
        private float reach = -1f;
        private static readonly int FreeSkyId = Shader.PropertyToID("_C3FreeSky");
        private bool presentationActive;
        private bool destroyed;

        internal C3EdgeWorldInstance(
            C3Settings settings,
            GameObject root,
            C3EdgeWorldShape shape,
            C3TerrainInstance terrain,
            C3WaterInstance water,
            List<Mesh> meshes,
            List<Mesh> waterMeshes,
            Material? waterMaterial,
            Texture2D? heightTexture, bool activate = true)
        {
            this.settings = settings;
            this.root = root;
            Shape = shape;
            this.terrain = terrain;
            this.water = water;
            this.meshes = meshes;
            this.waterMeshes = waterMeshes;
            this.waterMaterial = waterMaterial;
            this.heightTexture = heightTexture;
            presentationActive = activate;
            foreach (Mesh mesh in meshes) C3GeneratedObject.Mark(mesh);
            foreach (Mesh mesh in waterMeshes) C3GeneratedObject.Mark(mesh);
            if (waterMaterial != null) C3GeneratedObject.Mark(waterMaterial);
            if (heightTexture != null) C3GeneratedObject.Mark(heightTexture);
            SyncWater();
            root.AddComponent<C3EdgeWorldView>().Instance = this;
            settings.Changed += ApplySettings;
            ApplySettings();
        }

        // The setting: the edge world shows while the match does.
        public bool Visible { get; private set; }

        // Raised when Visible changes, so the reflection takes in the edge
        // water or lets it go.
        public event Action? VisibilityChanged;

        // The map's scenery copied past the edge, once the presentation has
        // its templates.
        internal C3EdgeWorldScenery? Scenery { get; set; }

        // Runs before each frame's draw: brings the scenery copies up to date.
        internal Action? Refresh { get; set; }

        internal C3EdgeWorldShape Shape { get; }

        // The edge water, laid out like the map's water fields.
        internal IReadOnlyList<Mesh> WaterMeshes => waterMeshes;

        // How far past the edge the camera can see, and where the mist closes.
        internal float VisibleReach => reach;

        private void ApplySettings()
        {
            bool visible = presentationActive && settings.Current.Enhancement(C3Enhancements.EdgeWorld);
            if (visible == Visible && root.activeSelf == visible)
            {
                return;
            }

            Visible = visible;
            root.SetActive(visible);
            if (!visible)
            {
                Shader.SetGlobalVector(MistId, Vector4.zero);
                Shader.SetGlobalFloat(FreeSkyId, 0f);
            }
            VisibilityChanged?.Invoke();
        }

        internal void Activate()
        {
            presentationActive = true;
            ApplySettings();
        }

        // Once a frame: follow the water's assets when overrides replace them,
        // and close the mist at what the camera can see past the edge.
        internal void Update(Camera camera)
        {
            Refresh?.Invoke();
            SyncWater();
            C3TerrainCameraController controller = camera.GetComponent<C3TerrainCameraController>();
            float pitch = C3TerrainCameraController.MinimumOrbitPitch(camera.fieldOfView);
            if (controller != null)
            {
                pitch = Mathf.Min(pitch, Mathf.DeltaAngle(0f, camera.transform.eulerAngles.x));
            }

            float height = C3TerrainCameraController.MaximumHeight;
            float beyond = 0;
            if (controller?.Unrestricted == true)
            {
                height = Mathf.Max(height, camera.transform.position.y);
                Vector3 at = camera.transform.position;
                beyond = Mathf.Max(0, Mathf.Abs(at.x) - Shape.HalfWidth, Mathf.Abs(at.z) - Shape.HalfHeight);
            }
            float minimum = Mathf.Min(terrain.Heightmap.MinHeight, Shape.WaterLevel ?? float.MaxValue) - 8f;
            var inputs = (camera.fieldOfView, camera.aspect, camera.farClipPlane, pitch, height, beyond, minimum);
            if (reach < 0f || inputs != reachInputs)
            {
                reachInputs = inputs;
                reach = Mathf.Min(
                    beyond + ReachPastEdge(camera.fieldOfView, camera.aspect, camera.farClipPlane, Mathf.Max(pitch, 1f),
                        height,
                        controller != null ? controller.OrbitPlaneHeight : 0f,
                        minimum),
                    C3EdgeWorldBuilder.Reach);
            }

            // Mist thickens over the outer part of what can be seen and is
            // whole where the view could end. The free camera sees along the
            // ground to the horizon: its mist starts near the edge, so the
            // far hills fade into the sky's horizon, which is the mist's colour.
            bool free = controller?.Unrestricted == true;
            Shader.SetGlobalVector(MistId, new Vector4(Shape.HalfWidth, Shape.HalfHeight, reach * (free ? 0.1f : 0.55f), reach));
            Shader.SetGlobalFloat(FreeSkyId, free ? 1f : 0f);
            Scenery?.Draw(camera);
        }

        private void SyncWater()
        {
            if (waterMaterial == null || water.Material is not { } source)
            {
                return;
            }

            foreach (string property in WaterTextures)
            {
                waterMaterial.SetTexture(property, source.GetTexture(property));
            }

            foreach (string property in WaterVectors)
            {
                waterMaterial.SetVector(property, source.GetVector(property));
            }

            // The edge's depth texture reads dry ground over the water away
            // from the border's water (C3EdgeWorldShape.WaterHeight); the clip
            // keeps the water off it.
            Vector4 parameters = source.GetVector("_WaterParams");
            parameters.w = 1f;
            waterMaterial.SetVector("_WaterParams", parameters);
        }

        // The farthest ground past the map's edge a view can show while its
        // centre stays on the map: the camera at its highest, from its lowest
        // pitch straight down, turned every way about a corner.
        internal static float ReachPastEdge(
            float fieldOfView,
            float aspect,
            float far,
            float minimumPitch,
            float maximumHeight,
            float focusHeight,
            float groundHeight)
        {
            float tanVertical = Mathf.Tan(fieldOfView * 0.5f * Mathf.Deg2Rad);
            float tanHorizontal = tanVertical * aspect;
            float farthest = 0f;
            for (float pitch = minimumPitch; pitch <= 89.5f; pitch += 1f)
            {
                for (float yaw = 0f; yaw < 360f; yaw += 10f)
                {
                    Quaternion rotation = Quaternion.Euler(pitch, yaw, 0f);
                    Vector3 forward = rotation * Vector3.forward;
                    // The focus sits on the map's north-east corner.
                    Vector3 camera = new Vector3(0f, focusHeight, 0f) -
                        forward * ((maximumHeight - focusHeight) / -forward.y);
                    for (int corner = 0; corner < 9; corner++)
                    {
                        Vector3 direction = rotation * new Vector3(
                            (corner % 3 - 1) * tanHorizontal, (corner / 3 - 1) * tanVertical, 1f);
                        float distance = far;
                        if (direction.y < 0f)
                        {
                            distance = Mathf.Min(distance, (groundHeight - camera.y) / direction.y);
                        }

                        Vector3 point = camera + direction * distance;
                        farthest = Mathf.Max(farthest, Mathf.Max(point.x, point.z));
                    }
                }
            }

            return farthest;
        }

        public void Destroy()
        {
            if (destroyed) return;
            destroyed = true;
            settings.Changed -= ApplySettings;
            Shader.SetGlobalVector(MistId, Vector4.zero);
            Shader.SetGlobalFloat(FreeSkyId, 0f);
            foreach (Mesh mesh in meshes) C3GeneratedObject.Destroy(mesh);
            foreach (Mesh mesh in waterMeshes) C3GeneratedObject.Destroy(mesh);
            if (waterMaterial != null) C3GeneratedObject.Destroy(waterMaterial);
            if (heightTexture != null) C3GeneratedObject.Destroy(heightTexture);
            C3GeneratedObject.Destroy(root);
        }
    }
}
