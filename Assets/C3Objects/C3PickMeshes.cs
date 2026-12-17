// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Objects
{
    // The triangles of each object mesh, kept on the CPU for selection
    // clicks: the GPU copies are not readable. A skinned mesh also keeps its
    // bone poses, so a click meets the frame the shader draws.
    internal static class C3PickMeshes
    {
        [C3Runtime.C3ProcessShared("an attached property of each mesh, which the games share")]
        private static readonly ConditionalWeakTable<Mesh, Shape> shapes = new();

        public static void Add(Mesh mesh, Vector3[] vertices, int[] indices) =>
            shapes.AddOrUpdate(mesh, new Shape(vertices, indices, null));

        public static void AddSkinned(Mesh mesh, Vector3[] vertices, int[] indices,
            Vector4[] boneIndices, Vector4[] boneWeights, C3ObjectModelReader.BonePose[] poses, int boneCount,
            int frameCount, int frameIntervalMilliseconds) =>
            shapes.AddOrUpdate(mesh, new Shape(vertices, indices,
                new Skin(boneIndices, boneWeights, poses, boneCount, frameCount, frameIntervalMilliseconds)));

        public static bool TryGet(Mesh mesh, out Shape shape) => shapes.TryGetValue(mesh, out shape);

        // Whether a click meets what the material draws (ConfigureBlend,
        // C3MapObject.shader): blended, additive and FX parts have no solid
        // surface, a glow quad or smoke card.
        public static bool IsSolid(Material material) =>
            (C3ObjectShaderProfile)Mathf.RoundToInt(material.GetFloat(ShaderProfileId)) != C3ObjectShaderProfile.Fx &&
            material.renderQueue < (int)RenderQueue.Transparent;

        private static readonly int ShaderProfileId = Shader.PropertyToID("_ShaderProfile");

        // The native copies one game's picks run on: shapes a pick has met
        // keep them until its match ends (Dispose), so a pick runs its job
        // without copying. Each game has its own (C3ReplicaRenderCatalog.Picks);
        // another's end frees none of them.
        internal sealed class Resident : IDisposable
        {
            private readonly Dictionary<Shape, Copy> copies = new();
            private NativeArray<float4> noBones4;
            private NativeArray<float3x4> noPoses;
            private NativeReference<float> entryResult;

            internal NativeArray<float4> NoBones4 => noBones4;
            internal NativeArray<float3x4> NoPoses => noPoses;
            internal NativeReference<float> Entry => entryResult;

            internal Copy Of(Shape shape)
            {
                if (!entryResult.IsCreated)
                {
                    noBones4 = new NativeArray<float4>(0, Allocator.Persistent);
                    noPoses = new NativeArray<float3x4>(0, Allocator.Persistent);
                    entryResult = new NativeReference<float>(Allocator.Persistent);
                }

                if (!copies.TryGetValue(shape, out Copy copy))
                {
                    copy = shape.CreateCopy();
                    copies.Add(shape, copy);
                }

                return copy;
            }

            // Frees every native copy; the next pick makes them again.
            public void Dispose()
            {
                foreach (Copy copy in copies.Values) copy.Dispose();
                copies.Clear();
                if (!entryResult.IsCreated) return;
                noBones4.Dispose();
                noPoses.Dispose();
                entryResult.Dispose();
            }
        }

        // A shape's arrays as a job reads them; a skinned shape's bones too.
        internal readonly struct Copy
        {
            public readonly NativeArray<float3> Vertices;
            public readonly NativeArray<int> Indices;
            public readonly NativeArray<float4> BoneIndices, BoneWeights;
            public readonly NativeArray<float3x4> Poses;

            public Copy(NativeArray<float3> vertices, NativeArray<int> indices, NativeArray<float4> boneIndices,
                NativeArray<float4> boneWeights, NativeArray<float3x4> poses) =>
                (Vertices, Indices, BoneIndices, BoneWeights, Poses) =
                (vertices, indices, boneIndices, boneWeights, poses);

            public void Dispose()
            {
                Vertices.Dispose();
                Indices.Dispose();
                if (!Poses.IsCreated) return;
                Poses.Dispose();
                BoneIndices.Dispose();
                BoneWeights.Dispose();
            }
        }

        internal sealed class Shape
        {
            private readonly Vector3[] vertices;
            private readonly int[] indices;
            private readonly Skin? skin;

            public Shape(Vector3[] vertices, int[] indices, Skin? skin) =>
                (this.vertices, this.indices, this.skin) = (vertices, indices, skin);

            // Where along the mesh-space segment it first meets a triangle,
            // from either side: the map shader draws both faces. Runs once
            // per pick and drawn part under the cursor, in Burst, on the
            // game's copies.
            public bool TryIntersectSegment(Resident resident, float3 start, float3 end, float4 animationState,
                float animationTime, out float entry)
            {
                Copy copy = resident.Of(this);
                var job = new IntersectJob
                {
                    Vertices = copy.Vertices,
                    Indices = copy.Indices,
                    BoneIndices = resident.NoBones4,
                    BoneWeights = resident.NoBones4,
                    Poses = resident.NoPoses,
                    Start = start,
                    End = end,
                    Entry = resident.Entry
                };
                skin?.Prepare(animationState, animationTime, copy, ref job);
                job.Run();
                entry = resident.Entry.Value;
                return entry != float.PositiveInfinity;
            }

            internal Copy CreateCopy() => new(
                new NativeArray<Vector3>(vertices, Allocator.Persistent).Reinterpret<float3>(),
                new NativeArray<int>(indices, Allocator.Persistent),
                skin?.CreateBoneIndices() ?? default, skin?.CreateBoneWeights() ?? default,
                skin?.CreatePoses() ?? default);
        }

        [BurstCompile(CompileSynchronously = true)]
        internal struct IntersectJob : IJob
        {
            [ReadOnly] public NativeArray<float3> Vertices;
            [ReadOnly] public NativeArray<int> Indices;
            // Every frame's bone poses; the pose drawn lies between two frames.
            [ReadOnly] public NativeArray<float4> BoneIndices;
            [ReadOnly] public NativeArray<float4> BoneWeights;
            [ReadOnly] public NativeArray<float3x4> Poses;
            public int BoneCount, FirstFrame, SecondFrame;
            public float Blend;
            public float3 Start, End;
            public NativeReference<float> Entry;

            public void Execute()
            {
                var posed = new NativeArray<float3>(Vertices.Length, Allocator.Temp,
                    NativeArrayOptions.UninitializedMemory);
                for (int vertex = 0; vertex < Vertices.Length; vertex++)
                    posed[vertex] = Poses.Length == 0 ? Vertices[vertex] : Pose(vertex);

                float entry = float.PositiveInfinity;
                float3 direction = End - Start;
                for (int index = 0; index + 2 < Indices.Length; index += 3)
                {
                    float3 first = posed[Indices[index]];
                    float3 firstEdge = posed[Indices[index + 1]] - first;
                    float3 secondEdge = posed[Indices[index + 2]] - first;
                    float3 perpendicular = math.cross(direction, secondEdge);
                    float determinant = math.dot(firstEdge, perpendicular);
                    if (math.abs(determinant) < 1e-12f) continue;
                    float inverse = 1f / determinant;
                    float3 offset = Start - first;
                    float u = math.dot(offset, perpendicular) * inverse;
                    if (u < 0f || u > 1f) continue;
                    float3 cross = math.cross(offset, firstEdge);
                    float v = math.dot(direction, cross) * inverse;
                    if (v < 0f || u + v > 1f) continue;
                    float distance = math.dot(secondEdge, cross) * inverse;
                    if (distance < 0f || distance > 1f || distance >= entry) continue;
                    entry = distance;
                }
                Entry.Value = entry;
            }

            // C3ApplyObjectSkinning (C3ObjectSkinning.hlsl).
            private float3 Pose(int vertex)
            {
                float4 source = new(Vertices[vertex], 1f);
                float3 position = float3.zero;
                float total = 0f;
                for (int influence = 0; influence < 4; influence++)
                {
                    float weight = BoneWeights[vertex][influence];
                    if (weight <= 0f) continue;
                    int bone = math.clamp((int)(BoneIndices[vertex][influence] + 0.5f), 0, BoneCount - 1);
                    float3x4 from = Poses[FirstFrame * BoneCount + bone];
                    float3x4 matrix = from + (Poses[SecondFrame * BoneCount + bone] - from) * Blend;
                    position += math.mul(matrix, source) * weight;
                    total += weight;
                }
                return total > 0f ? position : Vertices[vertex];
            }
        }

        public static bool TryEnterBox(AABB box, float3 start, float3 end) => TryEnterBox(box, start, end, out _);

        // Where along the segment it enters the box, 0 when it starts inside.
        public static bool TryEnterBox(AABB box, float3 start, float3 end, out float near)
        {
            float3 direction = end - start;
            float far = 1f;
            near = 0f;
            for (int axis = 0; axis < 3; axis++)
            {
                if (direction[axis] == 0f)
                {
                    if (start[axis] < box.Min[axis] || start[axis] > box.Max[axis]) return false;
                    continue;
                }
                float first = (box.Min[axis] - start[axis]) / direction[axis];
                float second = (box.Max[axis] - start[axis]) / direction[axis];
                near = math.max(near, math.min(first, second));
                far = math.min(far, math.max(first, second));
                if (near > far) return false;
            }
            return true;
        }

        // The frames C3ResolveAnimationFrames (C3ObjectSkinning.hlsl) draws,
        // without the brief blend from the previous clip.
        internal sealed class Skin
        {
            private readonly Vector4[] boneIndices;
            private readonly Vector4[] boneWeights;
            private readonly float3x4[] poses;
            private readonly int boneCount;
            private readonly int frameCount;
            private readonly int frameIntervalMilliseconds;

            public Skin(Vector4[] boneIndices, Vector4[] boneWeights, C3ObjectModelReader.BonePose[] poses,
                int boneCount, int frameCount, int frameIntervalMilliseconds)
            {
                (this.boneIndices, this.boneWeights, this.boneCount, this.frameCount, this.frameIntervalMilliseconds) =
                    (boneIndices, boneWeights, boneCount, frameCount, frameIntervalMilliseconds);
                // Bone poses have no projection row.
                this.poses = new float3x4[poses.Length];
                for (int index = 0; index < poses.Length; index++)
                {
                    float4x4 matrix = poses[index].Matrix;
                    this.poses[index] = new float3x4(matrix.c0.xyz, matrix.c1.xyz, matrix.c2.xyz, matrix.c3.xyz);
                }
            }

            internal NativeArray<float3x4> CreatePoses() => new(poses, Allocator.Persistent);

            internal NativeArray<float4> CreateBoneIndices() =>
                new NativeArray<Vector4>(boneIndices, Allocator.Persistent).Reinterpret<float4>();

            internal NativeArray<float4> CreateBoneWeights() =>
                new NativeArray<Vector4>(boneWeights, Allocator.Persistent).Reinterpret<float4>();

            internal void Prepare(float4 state, float time, Copy copy, ref IntersectJob job)
            {
                int clipStart = math.min((int)math.max(math.floor(state.y), 0f), frameCount - 1);
                int requested = state.w > 0.5f ? math.max((int)math.round(state.w), 1) : frameCount;
                int clipFrameCount = math.min(requested, frameCount - clipStart);
                float elapsed = math.max(time - state.x, 0f) * math.abs(state.z);
                float frame = elapsed * 1000f / math.max(frameIntervalMilliseconds, 1);
                frame = state.z < 0f
                    ? math.min(frame, clipFrameCount - 1)
                    : math.frac(frame / clipFrameCount) * clipFrameCount;
                int local = (int)math.floor(frame);
                int first = clipStart + local;
                int second = state.z < 0f
                    ? clipStart + math.min(local + 1, clipFrameCount - 1)
                    : clipStart + (local + 1) % clipFrameCount;

                job.Poses = copy.Poses;
                job.BoneIndices = copy.BoneIndices;
                job.BoneWeights = copy.BoneWeights;
                job.BoneCount = boneCount;
                job.FirstFrame = first;
                job.SecondFrame = second;
                job.Blend = state.z < 0f && local + 1 >= clipFrameCount ? 0f : math.frac(frame);
            }
        }
    }
}
