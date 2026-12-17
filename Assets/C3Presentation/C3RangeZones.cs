// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Objects;
using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // Weapon ranges tinted onto the ground and water by their shaders
    // (C3RangeZones.hlsl): overlapping ranges merge into one zone with one
    // border. Each change redraws the signed distance to their union into a
    // top-down texture, one quad per range, and each outline number's union
    // into a channel of its own; frames between changes cost a surface one
    // texture sample per pixel, however many ranges are shown.
    internal sealed class C3RangeZones : IDisposable
    {
        internal const int Resolution = 1024;
        // How far outside a range the texture keeps distances: room for the
        // border's dark rim.
        internal const float Margin = 2f;
        private const float MinimumExtent = 32f;
        private static readonly int EnabledId = Shader.PropertyToID("_C3RangeZonesEnabled");
        private static readonly int TextureId = Shader.PropertyToID("_C3RangeZones");
        private static readonly int RectId = Shader.PropertyToID("_C3RangeZonesRect");
        private static readonly int MarginId = Shader.PropertyToID("_C3RangeZonesMargin");
        private readonly Material material;
        private readonly Mesh mesh;
        private readonly List<Vector3> positions = new();
        private readonly List<Vector2> centers = new();
        private readonly List<Vector2> ranges = new();
        private readonly List<Vector2> outlines = new();
        private readonly List<int> indices = new();
        private RenderTexture? texture;

        public C3RangeZones()
        {
            material = C3GeneratedObject.Mark(new Material(Shader.Find("Hidden/C3/Range Zone Distance")));
            mesh = C3GeneratedObject.Mark(new Mesh { name = "C3 Range Zones" });
            mesh.MarkDynamic();
        }

        internal RenderTexture? Texture => texture;
        // xy: the minimum corner the texture covers; zw: one over its size.
        internal Vector4 Rect { get; private set; }
        internal bool Shown { get; private set; }

        public void Show(IReadOnlyList<C3RangeIndicator> zones)
        {
            Shown = zones.Count > 0;
            Shader.SetGlobalFloat(EnabledId, Shown ? 1f : 0f);
            if (!Shown) return;

            float minimumX = float.MaxValue, minimumZ = float.MaxValue;
            float maximumX = float.MinValue, maximumZ = float.MinValue;
            positions.Clear();
            centers.Clear();
            ranges.Clear();
            outlines.Clear();
            indices.Clear();
            foreach (C3RangeIndicator zone in zones)
            {
                float reach = zone.Maximum + Margin;
                Vector2 center = new(zone.Center.x, zone.Center.z);
                minimumX = Mathf.Min(minimumX, center.x - reach);
                minimumZ = Mathf.Min(minimumZ, center.y - reach);
                maximumX = Mathf.Max(maximumX, center.x + reach);
                maximumZ = Mathf.Max(maximumZ, center.y + reach);
                int first = positions.Count;
                positions.Add(new Vector3(center.x - reach, 0, center.y - reach));
                positions.Add(new Vector3(center.x + reach, 0, center.y - reach));
                positions.Add(new Vector3(center.x - reach, 0, center.y + reach));
                positions.Add(new Vector3(center.x + reach, 0, center.y + reach));
                for (int corner = 0; corner < 4; corner++)
                {
                    centers.Add(center);
                    ranges.Add(new Vector2(zone.Minimum, zone.Maximum));
                    outlines.Add(new Vector2(zone.Outline, 0f));
                }
                indices.Add(first); indices.Add(first + 2); indices.Add(first + 1);
                indices.Add(first + 1); indices.Add(first + 2); indices.Add(first + 3);
            }

            // A square, so texels stay square however the ranges spread.
            float extent = Mathf.Max(MinimumExtent, maximumX - minimumX, maximumZ - minimumZ);
            Rect = new Vector4((minimumX + maximumX - extent) / 2, (minimumZ + maximumZ - extent) / 2,
                1f / extent, 1f / extent);
            mesh.Clear();
            mesh.SetVertices(positions);
            mesh.SetUVs(0, centers);
            mesh.SetUVs(1, ranges);
            mesh.SetUVs(2, outlines);
            mesh.SetTriangles(indices, 0);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);

            if (texture == null)
            {
                texture = new RenderTexture(Resolution, Resolution, 0, RenderTextureFormat.ARGBHalf)
                {
                    name = "C3 Range Zones",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
                texture.Create();
            }
            material.SetVector(RectId, Rect);
            material.SetFloat(MarginId, Margin);
            using (CommandBuffer commands = new() { name = "C3 Range Zones" })
            {
                commands.SetRenderTarget(texture);
                commands.ClearRenderTarget(false, true, new Color(Margin, Margin, Margin, Margin));
                commands.DrawMesh(mesh, Matrix4x4.identity, material, 0, 0);
                Graphics.ExecuteCommandBuffer(commands);
            }
            Shader.SetGlobalTexture(TextureId, texture);
            Shader.SetGlobalVector(RectId, Rect);
        }

        public void Dispose()
        {
            Shader.SetGlobalFloat(EnabledId, 0f);
            Shader.SetGlobalTexture(TextureId, Texture2D.whiteTexture);
            if (texture != null)
            {
                texture.Release();
                C3GeneratedObject.Destroy(texture);
                texture = null;
            }
            C3GeneratedObject.Destroy(mesh);
            C3GeneratedObject.Destroy(material);
        }
    }
}
