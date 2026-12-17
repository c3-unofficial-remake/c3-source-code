// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Runtime;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // The bolts of a storm's strikes (C3Lightning): each a jagged channel
    // from the clouds to its foot, jittered at several scales, with a few
    // thin branches dying out beside it and a glow where it meets the ground.
    // One mesh for every bolt a frame; the shader shapes the bright core and
    // its soft glow across each ribbon, so the mesh stays a few hundred
    // vertices.
    internal sealed class C3LightningBolts : System.IDisposable
    {
        // The channel's height above its foot and the share of its length
        // its top wanders sideways; how many times it is halved, each middle
        // pushed aside by up to this share of its piece, so it kinks as
        // sharply at every fine scale, and less at the first two, so the
        // whole channel keeps its way down.
        private const float Height = 150f, TopWander = 0.12f, Roughness = 0.45f, FirstRoughness = 0.15f, SecondRoughness = 0.25f;
        private const int Halvings = 6;
        // The ribbon's width (metres) holding the glow, at the foot, and the
        // share of it the top keeps.
        private const float Width = 4f, TopWidth = 0.55f;
        // Branches: how many, where along the channel they may start (shares
        // from the top), their length against the channel's, their width
        // and their halvings.
        private const int Branches = 4, BranchHalvings = 4;
        private const float BranchFrom = 0.1f, BranchTo = 0.75f, BranchLeast = 0.18f, BranchMost = 0.38f, BranchWidth = 0.6f;
        // The glow on the ground at the foot: its radius in metres.
        private const float GroundGlow = 9f;

        private readonly Material? material;
        private readonly Mesh? mesh;
        private readonly List<Vector3> vertices = new();
        private readonly List<Color> colours = new();
        private readonly List<Vector2> across = new();
        private readonly List<int> indices = new();
        private readonly List<float3> channel = new();
        private readonly List<float3> branch = new();
        private readonly List<float3> scratch = new();

        public C3LightningBolts()
        {
            Shader? shader = Shader.Find("C3/Lightning");
            if (shader == null) return;
            material = C3GeneratedObject.Mark(new Material(shader) { name = "C3 lightning" });
            mesh = C3GeneratedObject.Mark(new Mesh { name = "C3 lightning bolts" });
            mesh.MarkDynamic();
        }

        public void Dispose()
        {
            if (material != null) C3GeneratedObject.Destroy(material);
            if (mesh != null) C3GeneratedObject.Destroy(mesh);
        }

        public void Begin()
        {
            vertices.Clear();
            colours.Clear();
            across.Clear();
            indices.Clear();
        }

        // A bolt at its foot, its shape's seed and its brightness now.
        public void Add(float3 foot, uint shape, float level, Vector3 view)
        {
            var random = new Unity.Mathematics.Random(shape | 1u);
            float3 top = foot + new float3(Sideways(ref random).x, 0f, Sideways(ref random).z) * (Height * TopWander) +
                new float3(0f, Height, 0f);
            Channel(top, foot, Halvings, ref random, channel, scratch);
            Ribbon(channel, Width * TopWidth, Width, level, 1f, view);
            for (int index = 0; index < Branches; index++)
            {
                int start = (int)(channel.Count * random.NextFloat(BranchFrom, BranchTo));
                float3 from = channel[start];
                float3 down = math.normalizesafe(channel[math.min(start + 1, channel.Count - 1)] - from, new float3(0f, -1f, 0f));
                float length = Height * random.NextFloat(BranchLeast, BranchMost);
                float3 heading = math.normalizesafe(down * 0.6f + Sideways(ref random) * 1.6f);
                Channel(from, from + heading * length, BranchHalvings, ref random, branch, scratch);
                float share = 1f - (float)start / channel.Count;
                Ribbon(branch, Width * BranchWidth * math.lerp(TopWidth, 1f, 1f - share), 0f, level * 0.85f, 0f, view);
            }
            Ground(foot, level);
        }

        public void Draw()
        {
            if (material == null || mesh == null || indices.Count == 0) return;
            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetColors(colours);
            mesh.SetUVs(0, across);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateBounds();
            Graphics.RenderMesh(new RenderParams(material)
            {
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off,
                worldBounds = mesh.bounds
            }, mesh, 0, Matrix4x4.identity);
        }

        // A jagged line from one point to another: halved again and again,
        // each middle pushed aside by a share of its own piece.
        internal static void Channel(float3 from, float3 to, int halvings, ref Unity.Mathematics.Random random,
            List<float3> into, List<float3> next)
        {
            into.Clear();
            into.Add(from);
            into.Add(to);
            for (int halving = 0; halving < halvings; halving++)
            {
                next.Clear();
                for (int index = 0; index < into.Count - 1; index++)
                {
                    float3 a = into[index], b = into[index + 1];
                    next.Add(a);
                    float roughness = halving == 0 ? FirstRoughness : halving == 1 ? SecondRoughness : Roughness;
                    float3 offset = Sideways(ref random) * (roughness * math.distance(a, b));
                    offset.y *= 0.3f;
                    next.Add((a + b) * 0.5f + offset);
                }
                next.Add(into[^1]);
                into.Clear();
                into.AddRange(next);
            }
        }

        // A camera-facing strip along a line, its width and its brightness
        // (level at the start, that times keep at the end) running from one
        // end to the other.
        private void Ribbon(List<float3> line, float fromWidth, float toWidth, float level, float keep, Vector3 view)
        {
            int first = vertices.Count;
            for (int index = 0; index < line.Count; index++)
            {
                float t = (float)index / (line.Count - 1);
                float3 tangent = math.normalizesafe(line[math.min(index + 1, line.Count - 1)] - line[math.max(index - 1, 0)]);
                float3 side = math.normalizesafe(math.cross(tangent, (float3)view), new float3(1f, 0f, 0f));
                float width = math.lerp(fromWidth, toWidth, t) * 0.5f;
                float alpha = level * math.lerp(1f, keep, t);
                vertices.Add(line[index] - side * width);
                vertices.Add(line[index] + side * width);
                colours.Add(new Color(1f, 1f, 1f, alpha));
                colours.Add(new Color(1f, 1f, 1f, alpha));
                across.Add(new Vector2(-1f, 0f));
                across.Add(new Vector2(1f, 0f));
                if (index == 0) continue;
                int at = first + index * 2;
                indices.Add(at - 2);
                indices.Add(at);
                indices.Add(at - 1);
                indices.Add(at - 1);
                indices.Add(at);
                indices.Add(at + 1);
            }
        }

        // A flat glow on the ground about the foot; its uv's second part
        // tells the shader it is the ground's.
        private void Ground(float3 foot, float level)
        {
            int first = vertices.Count;
            float3 lift = new(0f, 0.3f, 0f);
            for (int corner = 0; corner < 4; corner++)
            {
                float2 at = new(corner % 2 == 0 ? -1f : 1f, corner < 2 ? -1f : 1f);
                vertices.Add(foot + lift + new float3(at.x, 0f, at.y) * GroundGlow);
                colours.Add(new Color(1f, 1f, 1f, level));
                across.Add(new Vector2(at.x, at.y + 3f));
            }
            indices.Add(first);
            indices.Add(first + 2);
            indices.Add(first + 1);
            indices.Add(first + 1);
            indices.Add(first + 2);
            indices.Add(first + 3);
        }

        private static float3 Sideways(ref Unity.Mathematics.Random random)
        {
            float angle = random.NextFloat(0f, 2f * math.PI);
            float push = random.NextFloat(-1f, 1f);
            return new float3(math.cos(angle) * push, random.NextFloat(-1f, 1f), math.sin(angle) * push);
        }
    }
}
