// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using C3Objects;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // Immutable, subdivided marker geometry. Placement and animation change
    // instance data only; the shared surface sampler runs in the vertex shader.
    internal sealed class C3TerrainIndicator
    {
        internal const float TargetEdge = 0.25f;
        internal const int MaximumSubdividedTriangles = 2048;
        private const int MaximumSplits = 32;
        private readonly GameObject gameObject;
        public C3TerrainIndicator(string name, Transform parent, Material material, Mesh shape)
        {
            gameObject = new GameObject(name);
            gameObject.transform.SetParent(parent, false);
            gameObject.AddComponent<MeshFilter>().sharedMesh = shape;
            MeshRenderer renderer = gameObject.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            Enable(material);
            C3GeneratedObject.MarkHierarchy(gameObject);
            gameObject.SetActive(false);
        }

        internal GameObject Root => gameObject;
        public void Show(Vector2 position)
        {
            gameObject.transform.position = new Vector3(position.x, 0, position.y);
            gameObject.SetActive(true);
        }
        public void Hide() => gameObject.SetActive(false);
        public void Destroy()
        {
            C3GeneratedObject.Destroy(gameObject);
        }
        internal static void Enable(Material material, float lift = 0.02f, bool overlay = false)
        {
            material.SetFloat("_C3Drape", 1);
            material.SetFloat("_C3DrapeLift", lift);
            material.enableInstancing = true;
            if (overlay)
            {
                material.EnableKeyword("C3_MARKER_OVERLAY");
                material.SetFloat("_ZTest", (float)CompareFunction.Always);
                material.renderQueue = (int)RenderQueue.Transparent + 120;
                material.SetShaderPassEnabled("DepthNormals", false);
                material.SetShaderPassEnabled("ShadowCaster", false);
            }
        }

        // Skin each original triangle corner before barycentric interpolation.
        // Interpolating four bone weights would lose influences at subdivided
        // vertices and distort the original animation.
        internal static Texture2D BindAnimation(Material material,
            C3ObjectModelReader.C3ParsedObjectModel model, Matrix4x4 matrix)
        {
            Texture2D source = C3GeneratedObject.Mark(new Texture2D(4, model.Vertices.Length,
                TextureFormat.RGBAFloat, false, true) { name = "C3 Marker Source", filterMode = FilterMode.Point });
            Vector4[] data = new Vector4[model.Vertices.Length * 4];
            float floor = float.MaxValue;
            for (int i = 0; i < model.Vertices.Length; i++)
            {
                data[i * 4] = model.Vertices[i];
                data[i * 4 + 1] = model.Normals[i];
                data[i * 4 + 2] = model.BoneIndices?[i] ?? Vector4.zero;
                data[i * 4 + 3] = model.BoneWeights?[i] ?? Vector4.zero;
                floor = Mathf.Min(floor, matrix.MultiplyPoint3x4(model.Vertices[i]).y);
            }
            source.SetPixelData(data, 0);
            source.Apply(false, true);
            material.SetTexture("_C3MarkerVertices", source);
            for (int row = 0; row < 4; row++)
                material.SetVector("_C3MarkerRow" + row, matrix.GetRow(row));
            material.SetFloat("_C3MarkerFloor", floor);
            material.SetFloat("_C3MarkerSource", 1);
            return source;
        }
        internal static Mesh Quad(string name, float maximumScale = 1)
            => CreateMesh(name, new[] { new Vector3(-0.5f, 0, -0.5f), new Vector3(0.5f, 0, -0.5f),
                new Vector3(-0.5f, 0, 0.5f), new Vector3(0.5f, 0, 0.5f) },
                new[] { Vector2.zero, Vector2.right, Vector2.up, Vector2.one },
                new[] { 0, 2, 1, 1, 2, 3 }, maximumScale);

        // Decal triangles must share the terrain's grid and diagonal: sampling
        // only the corners of a translated triangle can bury its interior.
        internal static Mesh TerrainGrid(Mesh source, params Material[] materials)
        {
            Vector3[] positions = source.vertices;
            Vector2[] uv = source.uv;
            int[] sourceIndices = source.triangles;
            Vector3 a = positions[sourceIndices[0]], b = positions[sourceIndices[1]], c = positions[sourceIndices[2]];
            Vector2 ua = uv[sourceIndices[0]], ub = uv[sourceIndices[1]], uc = uv[sourceIndices[2]];
            float determinant = (b.x - a.x) * (c.z - a.z) - (c.x - a.x) * (b.z - a.z);
            Vector2 gradientX = ((ub - ua) * (c.z - a.z) - (uc - ua) * (b.z - a.z)) / determinant;
            Vector2 gradientZ = ((uc - ua) * (b.x - a.x) - (ub - ua) * (c.x - a.x)) / determinant;
            Vector2 origin = ua - gradientX * a.x - gradientZ * a.z;
            Bounds bounds = source.bounds;
            foreach (Material material in materials)
            {
                material.SetVector("_C3GridBounds", new Vector4(bounds.min.x, bounds.min.z, bounds.max.x, bounds.max.z));
                material.SetVector("_C3GridUvX", gradientX);
                material.SetVector("_C3GridUvZ", gradientZ);
                material.SetVector("_C3GridUvOrigin", origin);
                material.SetFloat("_C3TerrainGrid", 1);
            }

            Vector3[] vertices = new Vector3[(MaximumSplits + 1) * (MaximumSplits + 1)];
            int[] indices = new int[MaximumSplits * MaximumSplits * 6];
            for (int z = 0; z <= MaximumSplits; z++)
                for (int x = 0; x <= MaximumSplits; x++)
                    vertices[z * (MaximumSplits + 1) + x] = new Vector3(x, 0, z);
            int index = 0;
            for (int z = 0; z < MaximumSplits; z++)
                for (int x = 0; x < MaximumSplits; x++)
                {
                    int i = z * (MaximumSplits + 1) + x;
                    indices[index++] = i;
                    indices[index++] = i + MaximumSplits + 1;
                    indices[index++] = i + 1;
                    indices[index++] = i + 1;
                    indices[index++] = i + MaximumSplits + 1;
                    indices[index++] = i + MaximumSplits + 2;
                }
            Mesh mesh = C3GeneratedObject.Mark(new Mesh { name = "C3 Terrain Grid" });
            mesh.vertices = vertices;
            mesh.triangles = indices;
            mesh.RecalculateNormals();
            bounds.Expand(new Vector3(2, 1000, 2));
            mesh.bounds = bounds;
            return mesh;
        }

        internal static void DrawInstances(Material material, Mesh shape, NativeArray<Matrix4x4> instances)
        {
            RenderParams parameters = new(material) { shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false, lightProbeUsage = LightProbeUsage.Off,
                worldBounds = new Bounds(Vector3.zero, Vector3.one * 100000f) };
            for (int offset = 0; offset < instances.Length; offset += 1023)
                Graphics.RenderMeshInstanced(parameters, shape, 0, instances,
                    Math.Min(1023, instances.Length - offset), offset);
        }

        internal static void DrawInstances(Material material, Mesh shape, List<Matrix4x4> instances,
            bool receiveShadows = false)
        {
            RenderParams parameters = new(material) { shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = receiveShadows, lightProbeUsage = LightProbeUsage.Off,
                worldBounds = new Bounds(Vector3.zero, Vector3.one * 100000f) };
            for (int offset = 0; offset < instances.Count; offset += 1023)
                Graphics.RenderMeshInstanced(parameters, shape, 0, instances,
                    Math.Min(1023, instances.Count - offset), offset);
        }

        internal static Mesh CreateMesh(string name, Vector3[] positions, Vector2[] uvs, int[] indices,
            float maximumScale = 1, float animationDiameter = 0)
        {
            float longest = 0f;
            float lowest = float.MaxValue;
            for (int index = 0; index < indices.Length; index += 3)
            {
                for (int corner = 0; corner < 3; corner++)
                {
                    Vector3 from = positions[indices[index + corner]];
                    Vector3 to = positions[indices[index + (corner + 1) % 3]];
                    longest = Mathf.Max(longest, new Vector2(to.x - from.x, to.z - from.z).magnitude);
                    lowest = Mathf.Min(lowest, from.y);
                }
            }

            // One split count for every triangle, so shared edges split at
            // the same points and the draped surface has no cracks.
            int triangleCount = indices.Length / 3;
            // Preserve authored topology, but bound added geometry. Large shapes
            // deliberately relax the edge target rather than multiplying GPU cost.
            int budgetSplits = Math.Max(1, Math.Min(MaximumSplits,
                Mathf.FloorToInt(Mathf.Sqrt(MaximumSubdividedTriangles / (float)triangleCount))));
            int splits = Mathf.Clamp(Mathf.CeilToInt(
                Mathf.Max(longest * maximumScale, animationDiameter) / TargetEdge), 1, budgetSplits);
            int triangleVertices = (splits + 1) * (splits + 2) / 2;
            Vector3[] offsets = new Vector3[triangleCount * triangleVertices];

            Vector4[] sourceCorners = new Vector4[offsets.Length];
            Vector2[] barycentrics = new Vector2[offsets.Length];
            Vector2[] subdividedUvs = new Vector2[offsets.Length];
            int[] subdividedIndices = new int[triangleCount * splits * splits * 3];
            int vertex = 0;
            int triangle = 0;
            for (int index = 0; index < indices.Length; index += 3)
            {
                Vector3 a = positions[indices[index]];
                Vector3 b = positions[indices[index + 1]];
                Vector3 c = positions[indices[index + 2]];
                Vector2 uvA = uvs[indices[index]];
                Vector2 uvB = uvs[indices[index + 1]];
                Vector2 uvC = uvs[indices[index + 2]];
                int first = vertex;
                for (int i = 0; i <= splits; i++)
                {
                    for (int j = 0; j <= splits - i; j++)
                    {
                        float u = i / (float)splits;
                        float v = j / (float)splits;
                        Vector3 offset = a + (b - a) * u + (c - a) * v;
                        offset.y -= lowest;
                        offsets[vertex] = offset;
                        sourceCorners[vertex] = new Vector4(indices[index], indices[index+1], indices[index+2], u);
                        barycentrics[vertex] = new Vector2(v, 0);
                        subdividedUvs[vertex] = uvA + (uvB - uvA) * u + (uvC - uvA) * v;
                        vertex++;
                    }
                }

                for (int i = 0; i < splits; i++)
                {
                    for (int j = 0; j < splits - i; j++)
                    {
                        subdividedIndices[triangle++] = first + Corner(splits, i, j);
                        subdividedIndices[triangle++] = first + Corner(splits, i + 1, j);
                        subdividedIndices[triangle++] = first + Corner(splits, i, j + 1);
                        if (j == splits - i - 1) continue;
                        subdividedIndices[triangle++] = first + Corner(splits, i + 1, j);
                        subdividedIndices[triangle++] = first + Corner(splits, i + 1, j + 1);
                        subdividedIndices[triangle++] = first + Corner(splits, i, j + 1);
                    }
                }
            }

            Mesh mesh = C3GeneratedObject.Mark(new Mesh
            {
                name = name,
                indexFormat = offsets.Length > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16
            });

            mesh.SetVertices(offsets);
            mesh.SetUVs(0, subdividedUvs);
            mesh.SetTriangles(subdividedIndices, 0);

            mesh.SetUVs(3, sourceCorners);
            mesh.SetUVs(4, barycentrics);
            mesh.RecalculateNormals();
            Bounds bounds = mesh.bounds;
            bounds.Expand(new Vector3(animationDiameter * 2, 1000, animationDiameter * 2));
            mesh.bounds = bounds;
            return mesh;
        }
        private static int Corner(int splits, int i, int j) =>
            i * (splits + 1) - i * (i - 1) / 2 + j;
    }
}
