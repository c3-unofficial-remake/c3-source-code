// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Assets;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Effects
{
    internal sealed class C3FragmentTrailRenderer : IDisposable
    {
        private readonly C3TrailDefinition definition;
        private readonly Texture2D texture;
        private readonly Material material;
        private readonly Mesh mesh;
        private readonly List<Vector3> vertices = new();
        private readonly List<Vector3> tangents = new();
        private readonly List<Vector2> uvs = new();
        private readonly List<Vector2> offsets = new();
        private readonly List<Color> colors = new();
        private readonly List<int> indices = new();

        private C3FragmentTrailRenderer(C3TrailDefinition definition, Material material, Texture2D texture)
        {
            this.definition = definition;
            this.material = material;
            this.texture = texture;
            mesh = C3GeneratedObject.Mark(new Mesh { name = "C3 fragment trails", indexFormat = IndexFormat.UInt32 });
            mesh.MarkDynamic();
        }

        // trail: the trail effect a debris projectile names.
        public static async ValueTask<C3FragmentTrailRenderer> CreateAsync(string gameRoot, string trail, C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            C3Assets.C3AssetSet sections = C3Assets.C3AssetSet.ForGameRoot(gameRoot);
            C3TrailDefinition definition = budget == null ? C3TrailSource.Load(sections, trail) :
                await Task.Run(() => C3TrailSource.Load(sections, trail), cancellationToken);
            var material = await C3TrailSource.CreateMaterialAsync(gameRoot, sections, definition, budget, cancellationToken);
            return new C3FragmentTrailRenderer(definition, material.Material, material.Texture);
        }

        public void Clear()
        {
            vertices.Clear();
            tangents.Clear();
            uvs.Clear();
            offsets.Clear();
            colors.Clear();
            indices.Clear();
        }

        public void Add(C3FragmentTrail trail, Vector3 position, float age)
        {
            trail.Update(position, age, definition);
            IReadOnlyList<C3FragmentTrailPoint> points = trail.Points;
            if (points.Count < 3) return;
            int first = vertices.Count;
            for (int sample = 0; sample < points.Count; sample++)
            {
                Vector3 point = points[sample].Position;
                Vector3 tangent = (points[Mathf.Min(sample + 1, points.Count - 1)].Position -
                    points[Mathf.Max(sample - 1, 0)].Position).normalized;
                Color color = definition.UseDiff ? (Color)definition.Diffuse : Color.white;
                // TOSWTrail rebuilds alpha by history index, replacing Diffuse.W.
                color.a = definition.AlphaFade ? sample * definition.Alpha / points.Count : definition.Alpha;
                if (sample == 0 || sample == points.Count - 1) color.a = 0;
                float u = (float)sample / (points.Count - 1) * definition.UVScale;
                for (int side = 0; side < 2; side++)
                {
                    vertices.Add(point);
                    tangents.Add(tangent);
                    uvs.Add(new Vector2(u, side));
                    offsets.Add(new Vector2((side * 2 - 1) * definition.MarkWidth, 0));
                    colors.Add(color);
                }
                int current = vertices.Count - 2;
                if (current > first)
                {
                    indices.Add(current - 2);
                    indices.Add(current - 1);
                    indices.Add(current);
                    indices.Add(current);
                    indices.Add(current - 1);
                    indices.Add(current + 1);
                }
            }
        }
        public void Render()
        {
            if (indices.Count == 0) return;
            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetNormals(tangents);
            mesh.SetUVs(0, uvs);
            mesh.SetUVs(1, offsets);
            mesh.SetColors(colors);
            mesh.SetTriangles(indices, 0, true);
            Bounds bounds = mesh.bounds;
            bounds.Expand(definition.MarkWidth * 2);
            mesh.bounds = bounds;
            Graphics.RenderMesh(new RenderParams(material)
            {
                worldBounds = bounds,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off
            }, mesh, 0, Matrix4x4.identity);
        }

        public void Dispose()
        {
            C3GeneratedObject.Destroy(mesh);
            C3GeneratedObject.Destroy(material);
            C3GeneratedObject.Destroy(texture);
        }
    }
}
