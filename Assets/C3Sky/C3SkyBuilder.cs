// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Rendering;
using C3Runtime;
using C3Assets;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Sky
{
    public static class C3SkyBuilder
    {
        private const int MaximumSlices = 1024;
        private const int MaximumStacks = 1024;

        public static C3SkyInstance Build(
            string gameRoot,
            string mapPath,
            C3MapSkydome skydome,
            Shader skyShader)
        {
            if (!skydome.Visible || !skydome.Active)
            {
                Debug.Log($"Cossacks 3 map {Path.GetFileName(mapPath)} has no active skydome");
                return new C3SkyInstance(null, null);
            }

            ValidateBand(skydome.UpperBand, "upper");
            ValidateBand(skydome.LowerBand, "lower");
            Shader shader = skyShader != null ? skyShader : Shader.Find("C3/Sky");
            if (shader == null)
            {
                throw new InvalidOperationException("The C3 sky shader is not available");
            }

            Vector3 scale = LoadScale(gameRoot);
            Mesh? mesh = null;
            Material? material = null;
            try
            {
                mesh = BuildMesh(skydome);
                material = new Material(shader)
                {
                    name = "C3 Skydome",
                    renderQueue = (int)RenderQueue.Background
                };
                material.SetVector("_C3SkyScale", scale);

                C3GeneratedObject.Mark(mesh);
                C3GeneratedObject.Mark(material);

                Debug.Log(
                    $"Loaded camera-relative Cossacks 3 skydome from " +
                    $"{Path.GetFileName(mapPath)} with {mesh.vertexCount:N0} vertices");
                return new C3SkyInstance(mesh, material);
            }
            catch
            {
                if (mesh != null) C3GeneratedObject.Destroy(mesh);
                if (material != null) C3GeneratedObject.Destroy(material);
                throw;
            }
        }

        private static Mesh BuildMesh(C3MapSkydome skydome)
        {
            int vertexCapacity =
                (skydome.UpperBand.Slices + 1) * (skydome.UpperBand.Stacks + 1) +
                (skydome.LowerBand.Slices + 1) * (skydome.LowerBand.Stacks + 1);
            int indexCapacity =
                skydome.UpperBand.Slices * skydome.UpperBand.Stacks * 6 +
                skydome.LowerBand.Slices * skydome.LowerBand.Stacks * 6;
            List<Vector3> vertices = new(vertexCapacity);
            List<Color32> colors = new(vertexCapacity);
            List<int> indices = new(indexCapacity);
            AppendBand(
                skydome.LowerBand,
                0f,
                0f,
                vertices,
                colors,
                indices);
            AppendBand(
                skydome.UpperBand,
                0f,
                1f,
                vertices,
                colors,
                indices);

            Mesh mesh = new()
            {
                name = "C3 Skydome Mesh",
                indexFormat = vertices.Count > ushort.MaxValue
                    ? IndexFormat.UInt32
                    : IndexFormat.UInt16
            };
            mesh.SetVertices(vertices);
            mesh.SetColors(colors);
            mesh.SetTriangles(indices, 0, calculateBounds: false);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 2_000_000f);
            mesh.UploadMeshData(markNoLongerReadable: true);
            return mesh;
        }

        private static void AppendBand(
            C3MapSkydomeBand band,
            float startHorizonWeight,
            float stopHorizonWeight,
            List<Vector3> vertices,
            List<Color32> colors,
            List<int> indices)
        {
            int firstVertex = vertices.Count;
            for (int stack = 0; stack <= band.Stacks; stack++)
            {
                float vertical = stack / (float)band.Stacks;
                float elevation = Mathf.Lerp(
                    band.StartAngle,
                    band.StopAngle,
                    vertical) * Mathf.Deg2Rad;
                float horizontalRadius = Mathf.Cos(elevation);
                byte horizonWeight = (byte)Mathf.RoundToInt(
                    Mathf.Lerp(startHorizonWeight, stopHorizonWeight, vertical) *
                    byte.MaxValue);
                Color32 color = new(
                    horizonWeight,
                    horizonWeight,
                    horizonWeight,
                    byte.MaxValue);

                for (int slice = 0; slice <= band.Slices; slice++)
                {
                    float horizontal = slice / (float)band.Slices;
                    float azimuth = horizontal * Mathf.PI * 2f;
                    vertices.Add(new Vector3(
                        Mathf.Sin(azimuth) * horizontalRadius,
                        Mathf.Sin(elevation),
                        Mathf.Cos(azimuth) * horizontalRadius));
                    colors.Add(color);
                }
            }

            int rowLength = band.Slices + 1;
            for (int stack = 0; stack < band.Stacks; stack++)
            {
                for (int slice = 0; slice < band.Slices; slice++)
                {
                    int lowerLeft = firstVertex + stack * rowLength + slice;
                    int upperLeft = lowerLeft + rowLength;
                    indices.Add(lowerLeft);
                    indices.Add(upperLeft);
                    indices.Add(lowerLeft + 1);
                    indices.Add(lowerLeft + 1);
                    indices.Add(upperLeft);
                    indices.Add(upperLeft + 1);
                }
            }
        }

        private static void ValidateBand(C3MapSkydomeBand band, string label)
        {
            if (band.StartAngle is < -90f or > 90f ||
                band.StopAngle is < -90f or > 90f ||
                band.Slices is < 3 or > MaximumSlices ||
                band.Stacks is < 1 or > MaximumStacks)
            {
                throw new InvalidDataException(
                    $"Invalid Cossacks 3 {label} skydome band: " +
                    $"angles {band.StartAngle}-{band.StopAngle}, " +
                    $"{band.Slices} slices, {band.Stacks} stacks");
            }
        }

        private static Vector3 LoadScale(string gameRoot)
        {
            Vector3 scale = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("environment").SkydomeScale.Vector;
            if (!float.IsFinite(scale.x) || scale.x <= 0f ||
                !float.IsFinite(scale.y) || scale.y <= 0f ||
                !float.IsFinite(scale.z) || scale.z <= 0f)
            {
                throw new InvalidDataException(
                    $"Invalid Cossacks 3 skydome scale: {scale}");
            }

            return scale;
        }
    }

    public sealed class C3SkyInstance
    {
        private Mesh? mesh;
        private Material? material;

        internal C3SkyInstance(Mesh? mesh, Material? material)
        {
            this.mesh = mesh;
            this.material = material;
        }

        internal bool HasSky => mesh != null && material != null;
        internal Mesh? Mesh => mesh;
        internal Material? Material => material;

        public void Destroy()
        {
            if (mesh != null) C3GeneratedObject.Destroy(mesh);
            if (material != null) C3GeneratedObject.Destroy(material);
            mesh = null;
            material = null;
        }
    }
}
