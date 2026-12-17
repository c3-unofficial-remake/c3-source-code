// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Water
{
    // Shots' splashes on the water: rings of foam on its surface and a
    // spray of drops over them. A look only; nothing here feeds the
    // simulation.
    public sealed class C3WaterSplashes : IDisposable
    {
        private const float SplashSeconds = 3.4f;
        // How far ahead of the frame a splash's stamp may lie: shots stamp in
        // single precision, a hair ahead at times. Further is no splash of
        // this timeline.
        private const float SplashLead = 0.1f;
        private const float Gravity = 9.81f;
        private const float FoamLift = 0.03f;
        private const int SprayDrops = 40;
        private const int SprayCores = 10;
        private const int SprayMists = 6;

        private readonly List<Impact> splashes = new();
        private readonly Material foamMaterial;
        private readonly Material sprayMaterial;
        private readonly Mesh foamMesh;
        private readonly Mesh sprayMesh;
        private readonly uint foamRenderingLayers;
        private readonly List<Vector3> vertices = new();
        private readonly List<Vector4> shapes = new();
        private readonly List<Vector2> rings = new();
        private readonly List<int> indices = new();
        private readonly List<Vector3> sprayCenters = new();
        private readonly List<Vector4> sprayCorners = new();
        private readonly List<Vector2> spraySeeds = new();
        private readonly List<int> sprayIndices = new();

        // foamRenderingLayers: the water's, which its own reflection leaves
        // out; foam lies on the surface and has no reflection of its own.
        public C3WaterSplashes(Shader foamShader, Shader sprayShader, Texture waveMap, uint foamRenderingLayers)
        {
            this.foamRenderingLayers = foamRenderingLayers;
            foamMaterial = C3GeneratedObject.Mark(new Material(foamShader) { name = "C3 Water Foam" });
            sprayMaterial = C3GeneratedObject.Mark(new Material(sprayShader) { name = "C3 Water Spray" });
            foamMaterial.SetTexture("_WaveMap", waveMap);
            sprayMaterial.SetTexture("_WaveMap", waveMap);
            foamMesh = C3GeneratedObject.Mark(new Mesh { name = "C3 Water Foam", indexFormat = IndexFormat.UInt32 });
            sprayMesh = C3GeneratedObject.Mark(new Mesh { name = "C3 Water Spray", indexFormat = IndexFormat.UInt32 });
            foamMesh.MarkDynamic();
            sprayMesh.MarkDynamic();
        }

        public int SplashCount => splashes.Count;

        public bool Drew { get; private set; }

        public void Splash(Vector3 position, float strength, double now, uint seed) =>
            splashes.Add(new Impact(position, Mathf.Clamp(strength, 0.2f, 1.5f), now, seed == 0 ? 1u : seed));

        public void Clear()
        {
            splashes.Clear();
            Drew = false;
        }

        public (float Low, float High)? FoamHeights { get; private set; }

        // Ages the splashes and draws those inside the camera's frustum (all
        // of them without one).
        public void Render(double now, Plane[]? frustum = null)
        {
            vertices.Clear();
            shapes.Clear();
            rings.Clear();
            indices.Clear();
            sprayCenters.Clear();
            sprayCorners.Clear();
            spraySeeds.Clear();
            sprayIndices.Clear();
            for (int index = splashes.Count - 1; index >= 0; index--)
                if (now - splashes[index].Time > SplashSeconds || splashes[index].Time - now > SplashLead)
                    splashes.RemoveAt(index);
            foreach (Impact splash in splashes)
                if (frustum == null || GeometryUtility.TestPlanesAABB(frustum, new Bounds(splash.Position, Vector3.one * 12f)))
                    AddSplash(splash, splash.Position.y + FoamLift, now);

            Drew = indices.Count != 0 || sprayIndices.Count != 0;
            FoamHeights = null;
            if (vertices.Count != 0)
            {
                float low = float.PositiveInfinity, high = float.NegativeInfinity;
                foreach (Vector3 vertex in vertices)
                {
                    low = Mathf.Min(low, vertex.y - FoamLift);
                    high = Mathf.Max(high, vertex.y - FoamLift);
                }

                FoamHeights = (low, high);
            }

            if (indices.Count != 0)
            {
                foamMesh.Clear();
                foamMesh.SetVertices(vertices);
                foamMesh.SetUVs(0, shapes);
                foamMesh.SetUVs(1, rings);
                foamMesh.SetTriangles(indices, 0, calculateBounds: true);
                Graphics.RenderMesh(new RenderParams(foamMaterial)
                {
                    worldBounds = foamMesh.bounds,
                    renderingLayerMask = foamRenderingLayers,
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = false,
                    lightProbeUsage = LightProbeUsage.Off,
                    reflectionProbeUsage = ReflectionProbeUsage.Off
                }, foamMesh, 0, Matrix4x4.identity);
            }

            if (sprayIndices.Count != 0)
            {
                sprayMesh.Clear();
                sprayMesh.SetVertices(sprayCenters);
                sprayMesh.SetUVs(0, sprayCorners);
                sprayMesh.SetUVs(1, spraySeeds);
                sprayMesh.SetTriangles(sprayIndices, 0, calculateBounds: true);
                Bounds bounds = sprayMesh.bounds;
                // The puffs open around their centres in the vertex shader.
                bounds.Expand(4f);
                Graphics.RenderMesh(new RenderParams(sprayMaterial)
                {
                    worldBounds = bounds,
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = false,
                    lightProbeUsage = LightProbeUsage.Off,
                    reflectionProbeUsage = ReflectionProbeUsage.Off
                }, sprayMesh, 0, Matrix4x4.identity);
            }
        }

        public void Dispose()
        {
            C3GeneratedObject.Destroy(foamMesh);
            C3GeneratedObject.Destroy(sprayMesh);
            C3GeneratedObject.Destroy(foamMaterial);
            C3GeneratedObject.Destroy(sprayMaterial);
        }

        private void AddSplash(Impact splash, float y, double now)
        {
            // Shots stamp their impacts in single precision, a hair ahead of
            // the frame's clock at times: such a splash starts now.
            float age = Mathf.Max((float)(now - splash.Time), 0f);
            float strength = splash.Strength;
            float scale = Mathf.Sqrt(strength);
            Vector2 center = new(splash.Position.x, splash.Position.z);
            float patchLife = 1f - age / (SplashSeconds * 0.75f);
            if (patchLife > 0f)
                AddRing(center, y, 0f, scale * (0.55f + 0.45f * age), 0.3f * strength * patchLife * patchLife);
            for (int ring = 0; ring < 2; ring++)
            {
                float ringAge = age - ring * 0.45f;
                if (ringAge <= 0f) continue;
                float life = 1f - ringAge / SplashSeconds;
                if (life <= 0f) continue;
                float radius = scale * (0.35f + 1.7f * Mathf.Sqrt(ringAge));
                float band = scale * (0.1f + 0.1f * ringAge);
                float rise = Mathf.Clamp01(ringAge * 8f);
                AddRing(center, y, radius, band, (ring == 0 ? 0.28f : 0.16f) * strength * rise * life * life);
            }

            AddSpray(splash, age);
        }

        private void AddRing(Vector2 center, float y, float radius, float halfBand, float strength)
        {
            if (strength <= 0.001f) return;
            float extent = radius + halfBand;
            int first = vertices.Count;
            for (int corner = 0; corner < 4; corner++)
            {
                float x = (corner & 1) == 0 ? -extent : extent;
                float z = (corner & 2) == 0 ? -extent : extent;
                vertices.Add(new Vector3(center.x + x, y, center.y + z));
                shapes.Add(new Vector4(x, z, strength, 1f));
                rings.Add(new Vector2(radius, halfBand));
            }

            indices.Add(first);
            indices.Add(first + 2);
            indices.Add(first + 1);
            indices.Add(first + 1);
            indices.Add(first + 2);
            indices.Add(first + 3);
        }

        // The column a shot throws up: fine drops thrown high, a narrow
        // core of spray, and low mist at its foot. Each splash replays the
        // same drops from its seed.
        private void AddSpray(Impact splash, float age)
        {
            uint state = splash.Seed;
            float scale = Mathf.Sqrt(splash.Strength);
            for (int drop = 0; drop < SprayDrops + SprayCores + SprayMists; drop++)
            {
                SprayKind kind = drop < SprayDrops ? SprayKind.Drop :
                    drop < SprayDrops + SprayCores ? SprayKind.Core : SprayKind.Mist;
                float lift = kind switch
                {
                    SprayKind.Drop => 3.5f + 4f * Next(ref state),
                    SprayKind.Core => 4.5f + 2.5f * Next(ref state),
                    _ => 0.5f + 0.6f * Next(ref state)
                } * scale;
                float drift = kind switch
                {
                    SprayKind.Drop => 0.2f + 1.1f * Next(ref state),
                    SprayKind.Core => 0.05f + 0.2f * Next(ref state),
                    _ => 0.4f + 0.7f * Next(ref state)
                } * scale;
                float angle = Next(ref state) * Mathf.PI * 2f;
                float delay = kind == SprayKind.Mist ? 0.05f + 0.15f * Next(ref state) : 0.04f * Next(ref state);
                float grain = Next(ref state);
                float time = age - delay;
                float flight = kind == SprayKind.Mist ? 1.4f + 0.6f * grain : 2f * lift / Gravity;
                if (time <= 0f || time >= flight) continue;
                float fraction = time / flight;
                float height = kind == SprayKind.Mist
                    ? lift * time * (1f - fraction * 0.6f)
                    : lift * time - 0.5f * Gravity * time * time;
                Vector3 position = splash.Position + new Vector3(
                    Mathf.Cos(angle) * drift * time, height, Mathf.Sin(angle) * drift * time);
                if (position.y < splash.Position.y) continue;
                (float size, float opacity) = kind switch
                {
                    SprayKind.Drop => (0.03f + 0.04f * grain, 0.7f * Mathf.Pow(1f - fraction, 0.4f)),
                    SprayKind.Core => (0.18f + 0.3f * fraction + 0.08f * grain, 0.5f * Mathf.Pow(1f - fraction, 0.8f)),
                    _ => (0.4f + 0.9f * fraction + 0.2f * grain, 0.2f * Mathf.Pow(1f - fraction, 1.2f))
                };
                opacity *= Mathf.Clamp01(time * 20f);
                size *= scale;
                int first = sprayCenters.Count;
                for (int corner = 0; corner < 4; corner++)
                {
                    sprayCenters.Add(position);
                    sprayCorners.Add(new Vector4((corner & 1) == 0 ? -1f : 1f, (corner & 2) == 0 ? -1f : 1f, size, opacity));
                    spraySeeds.Add(new Vector2(grain * 7.31f + drop * 0.137f, kind == SprayKind.Drop ? 1f : 0f));
                }

                sprayIndices.Add(first);
                sprayIndices.Add(first + 2);
                sprayIndices.Add(first + 1);
                sprayIndices.Add(first + 1);
                sprayIndices.Add(first + 2);
                sprayIndices.Add(first + 3);
            }
        }

        private enum SprayKind
        {
            Drop,
            Core,
            Mist
        }

        private static float Next(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state & 0xffffff) / 16777216f;
        }

        private readonly struct Impact
        {
            public Impact(Vector3 position, float strength, double time, uint seed)
            {
                Position = position;
                Strength = strength;
                Time = time;
                Seed = seed;
            }

            public Vector3 Position { get; }
            public float Strength { get; }
            public double Time { get; }
            public uint Seed { get; }
        }
    }
}
