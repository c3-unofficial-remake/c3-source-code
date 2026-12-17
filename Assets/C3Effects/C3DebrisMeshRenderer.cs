// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Effects
{
    // A debris projectile's model, one variant a mesh its prop picks from at
    // random (C3ObjectVisualResolver.UseableMeshes). Instances are
    // transient, so the renderer owns a bounded frame-local batch instead of
    // creating GameObjects.
    internal sealed class C3DebrisMeshRenderer : IDisposable
    {
        private const int InitialVariantCapacity = 8;
        private const int MaximumInstancesPerDraw = 1023;

        private readonly Variant[] variants;
        private readonly Matrix4x4[][] instances;
        private readonly Matrix4x4[][] visibleInstances;
        private readonly int[] instanceCounts;
        private readonly Plane[] frustumPlanes = new Plane[6];
        private readonly Matrix4x4[] drawBuffer = new Matrix4x4[
            MaximumInstancesPerDraw];
        private C3ObjectRenderResources? resources;

        private C3DebrisMeshRenderer(int variantCount)
        {
            VariantCount = variantCount;
            variants = new Variant[variantCount];
            instances = new Matrix4x4[variantCount][];
            visibleInstances = new Matrix4x4[variantCount][];
            instanceCounts = new int[variantCount];
        }

        public static async ValueTask<C3DebrisMeshRenderer> CreateAsync(C3Process process, string gameRoot,
            C3ObjectVisualResolver resolver, C3ObjectSeason season, string actor,
            C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            var meshes = resolver.UseableMeshes(C3MapObjectKind.Miscellaneous, actor);
            var result = new C3DebrisMeshRenderer(meshes.Count);
            await result.PrepareAsync(process, gameRoot, resolver, season, actor, meshes, budget, cancellationToken);
            return result;
        }

        private async ValueTask PrepareAsync(C3Process process, string gameRoot, C3ObjectVisualResolver visualResolver,
            C3ObjectSeason season, string actor, System.Collections.Generic.IReadOnlyList<string> meshes,
            C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            resources = budget == null ? new C3ObjectRenderResources(process, gameRoot,
                C3MapObjectBuilder.ResolveShader(null), new[] { Color.white }) :
                await C3ObjectRenderResources.CreateAsync(process, gameRoot, C3MapObjectBuilder.ResolveShader(null),
                    new[] { Color.white }, budget, cancellationToken);
            try
            {
                for (int variant = 0; variant < VariantCount; variant++)
                {
                    C3ResolvedObject definition = budget == null ? visualResolver.Resolve(
                        C3MapObjectKind.Miscellaneous,
                        actor,
                        season,
                        meshes[variant]) : await visualResolver.ResolveAsync(
                        C3MapObjectKind.Miscellaneous, actor, season, meshes[variant], null, cancellationToken,
                        budget.Progress);
                    if (definition.Parts.Count != 1)
                    {
                        throw new InvalidOperationException(
                            $"Native {actor} variant {meshes[variant]} has " +
                            $"{definition.Parts.Count} render parts.");
                    }

                    C3ObjectRenderAsset asset = budget == null ? resources.Resolve(
                        definition.Parts[0],
                        playerIndex: 0) : await resources.ResolveAsync(definition.Parts[0], 0, budget, cancellationToken);
                    if (asset.Skinned)
                    {
                        throw new InvalidOperationException(
                            $"Native {actor} meshes must not be skinned.");
                    }

                    variants[variant] = new Variant(
                        resources.Meshes[asset.MeshIndex],
                        resources.Materials[asset.MaterialIndex],
                        // The original's model-local axes remain model-local. A canonical
                        // Unity rotation supplied to Add is applied around this
                        // authored basis below.
                        definition.Basis.ModelToWorld(Vector3.zero, Vector2.right));
                    instances[variant] = new Matrix4x4[InitialVariantCapacity];
                    visibleInstances[variant] = new Matrix4x4[
                        InitialVariantCapacity];
                }

                resources.MarkGenerated();
            }
            catch
            {
                resources.Destroy();
                resources = null;
                throw;
            }
        }

        public int VariantCount { get; }

        public void Clear()
        {
            ThrowIfDisposed();
            Array.Clear(instanceCounts, 0, instanceCounts.Length);
        }

        // variant is zero-based, in the order of the useable meshes. The
        // original's scale factors are in the [1, 1.6] range and multiply the authored
        // debris scale.
        public void Add(
            int variant,
            Vector3 position,
            Quaternion rotation,
            float scaleFactor)
        {
            ThrowIfDisposed();
            if (variant < 0 || variant >= VariantCount)
            {
                throw new ArgumentOutOfRangeException(nameof(variant));
            }

            EnsureCapacity(variant, instanceCounts[variant] + 1);
            instances[variant][instanceCounts[variant]++] =
                Matrix4x4.TRS(
                    position,
                    rotation,
                    Vector3.one * scaleFactor) *
                variants[variant].SourceModelBasis;
        }

        public void Render()
        {
            ThrowIfDisposed();

            Camera camera = Camera.main;
            if (camera != null)
            {
                GeometryUtility.CalculateFrustumPlanes(camera, frustumPlanes);
            }

            for (int variant = 0; variant < VariantCount; variant++)
            {
                int visibleCount = CollectVisible(variant, camera != null);
                if (visibleCount == 0)
                {
                    continue;
                }

                Variant asset = variants[variant];
                for (int offset = 0; offset < visibleCount;
                     offset += MaximumInstancesPerDraw)
                {
                    int drawCount = Mathf.Min(
                        MaximumInstancesPerDraw,
                        visibleCount - offset);
                    Array.Copy(
                        visibleInstances[variant],
                        offset,
                        drawBuffer,
                        0,
                        drawCount);
                    Graphics.DrawMeshInstanced(
                        asset.Mesh,
                        submeshIndex: 0,
                        asset.Material,
                        drawBuffer,
                        drawCount,
                        properties: null,
                        castShadows: ShadowCastingMode.On,
                        receiveShadows: true,
                        layer: 0,
                        camera: null,
                        lightProbeUsage: LightProbeUsage.Off);
                }
            }
        }

        public void Dispose()
        {
            if (resources == null)
            {
                return;
            }

            resources.Destroy();
            resources = null;
            Array.Clear(instanceCounts, 0, instanceCounts.Length);
        }

        private int CollectVisible(int variant, bool cull)
        {
            int visibleCount = 0;
            Matrix4x4[] source = instances[variant];
            Matrix4x4[] destination = visibleInstances[variant];
            Variant asset = variants[variant];
            for (int index = 0; index < instanceCounts[variant]; index++)
            {
                Matrix4x4 matrix = source[index];
                if (cull && !GeometryUtility.TestPlanesAABB(
                        frustumPlanes,
                        WorldBounds(asset.Mesh.bounds, matrix)))
                {
                    continue;
                }

                destination[visibleCount++] = matrix;
            }

            return visibleCount;
        }

        private void EnsureCapacity(int variant, int required)
        {
            Matrix4x4[] current = instances[variant];
            if (required <= current.Length)
            {
                return;
            }

            int capacity = current.Length;
            while (capacity < required)
            {
                capacity = checked(capacity * 2);
            }

            Matrix4x4[] resizedInstances = current;
            Matrix4x4[] resizedVisibleInstances = visibleInstances[variant];
            Array.Resize(ref resizedInstances, capacity);
            Array.Resize(ref resizedVisibleInstances, capacity);
            instances[variant] = resizedInstances;
            visibleInstances[variant] = resizedVisibleInstances;
        }

        private static Bounds WorldBounds(Bounds localBounds, Matrix4x4 matrix)
        {
            Vector3 extents = localBounds.extents;
            Vector3 x = matrix.MultiplyVector(new Vector3(extents.x, 0f, 0f));
            Vector3 y = matrix.MultiplyVector(new Vector3(0f, extents.y, 0f));
            Vector3 z = matrix.MultiplyVector(new Vector3(0f, 0f, extents.z));
            Vector3 worldExtents = new(
                Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x),
                Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y),
                Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z));
            return new Bounds(
                matrix.MultiplyPoint3x4(localBounds.center),
                worldExtents * 2f);
        }

        private void ThrowIfDisposed()
        {
            if (resources == null)
            {
                throw new ObjectDisposedException(nameof(C3DebrisMeshRenderer));
            }
        }

        private readonly struct Variant
        {
            public Variant(
                Mesh mesh,
                Material material,
                Matrix4x4 sourceModelBasis)
            {
                Mesh = mesh;
                Material = material;
                SourceModelBasis = sourceModelBasis;
            }

            public Mesh Mesh { get; }
            public Material Material { get; }
            public Matrix4x4 SourceModelBasis { get; }
        }
    }
}
