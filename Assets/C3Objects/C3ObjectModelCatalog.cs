// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Assets;
using Unity.Mathematics;
using UnityEngine;

namespace C3Objects
{
    internal readonly struct C3ObjectModelRenderAsset
    {
        public C3ObjectModelRenderAsset(
            int meshIndex,
            bool usesVertexColors,
            bool skinned,
            Bounds selectionBounds,
            int animationIntervalMilliseconds,
            C3ObjectAnimationClipLibrary animations)
        {
            MeshIndex = meshIndex;
            UsesVertexColors = usesVertexColors;
            Skinned = skinned;
            SelectionBounds = selectionBounds;
            AnimationIntervalMilliseconds = animationIntervalMilliseconds;
            Animations = animations;
        }

        public int MeshIndex { get; }
        public bool UsesVertexColors { get; }
        public bool Skinned { get; }
        public Bounds SelectionBounds { get; }
        public int AnimationIntervalMilliseconds { get; }
        public C3ObjectAnimationClipLibrary Animations { get; }
    }

    internal sealed class C3ObjectModelCatalog
    {
        private C3AssetSet assets;
        private readonly Dictionary<string, int> meshIndices;
        private readonly List<Mesh> meshes;
        private readonly List<Bounds> selectionBounds;
        private readonly List<C3ObjectModelReader.C3ObjectSkinningData?> skinningData;
        private readonly HashSet<int> vertexColorMeshIndices;
        // Meshes whose loops start at a random frame per copy.
        private readonly HashSet<int> randomPhaseMeshIndices = new();
        private readonly Dictionary<int, C3ObjectFlight> flights = new();
        // Meshes the tree sway bends (AllowSway).
        private readonly HashSet<int> swayingMeshIndices = new();
        private readonly Dictionary<string, Task<C3ObjectModelReader.C3ParsedObjectModel>> pending = new(StringComparer.OrdinalIgnoreCase);
        private int animationCount;
        private int fallbackMeshIndex = -1;

        public C3ObjectModelCatalog(C3AssetSet assets)
        {
            this.assets = assets ?? throw new ArgumentNullException(nameof(assets));
            meshIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            meshes = new List<Mesh>();
            selectionBounds = new List<Bounds>();
            skinningData = new List<C3ObjectModelReader.C3ObjectSkinningData?>();
            vertexColorMeshIndices = new HashSet<int>();
        }

        public IReadOnlyList<Mesh> Meshes => meshes;

        public void SetAssetCatalog(C3AssetSet value)
        {
            assets = value ?? throw new ArgumentNullException(nameof(value));
        }

        // The part's geometry before it becomes a GPU-only mesh, for meshes
        // derived from it.
        public C3ObjectModelReader.C3ParsedObjectModel Parse(C3ResolvedObjectPart part)
        {
            ResolveInput input = CreateInput(part);
            return C3ObjectModelReader.Parse(
                input.Path,
                input.Animations,
                input.MovementAnimationName,
                input.AnimationIntervalMilliseconds,
                CancellationToken.None);
        }

        public C3ObjectModelRenderAsset Resolve(C3ResolvedObjectPart part)
        {
            ResolveInput input = CreateInput(part);
            string key = input.Key;
            if (!meshIndices.TryGetValue(key, out int meshIndex))
            {
                C3LoadedObjectMesh loaded = C3ObjectModelReader.Read(
                    input.Path,
                    input.Animations,
                    input.MovementAnimationName,
                    input.AnimationIntervalMilliseconds,
                    part.IdleSteps,
                    part.IdleShuffled);
                meshIndex = Add(key, loaded, input.RandomPhase, part.Flight);
            }

            return Asset(meshIndex);
        }

        public void Prefetch(C3ResolvedObjectPart part, SemaphoreSlim workers, CancellationToken token,
            C3Runtime.C3LoadProgress? progress = null)
        {
            ResolveInput input = CreateInput(part);
            if (meshIndices.ContainsKey(input.Key) ||
                pending.TryGetValue(input.Key, out var queued) && !queued.IsCanceled) return;
            pending[input.Key] = ParseAsync(input, workers, token, progress);
        }

        private static async Task<C3ObjectModelReader.C3ParsedObjectModel> ParseAsync(
            ResolveInput input, SemaphoreSlim workers, CancellationToken token, C3Runtime.C3LoadProgress? progress)
        {
            await workers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await C3ObjectModelReader.ReadAsync(input.Path, input.Animations,
                    input.MovementAnimationName, input.AnimationIntervalMilliseconds, token, progress).ConfigureAwait(false);
            }
            finally { workers.Release(); }
        }

        public async ValueTask<C3ObjectModelRenderAsset> ResolveAsync(
            C3ResolvedObjectPart part,
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            ResolveInput input = CreateInput(part);
            if (!meshIndices.TryGetValue(input.Key, out int meshIndex))
            {
                C3ObjectModelReader.C3ParsedObjectModel parsed;
                try
                {
                    parsed = pending.TryGetValue(input.Key, out var parsing)
                        ? await parsing
                        : await C3ObjectModelReader.ReadAsync(input.Path, input.Animations,
                            input.MovementAnimationName, input.AnimationIntervalMilliseconds, cancellationToken, budget.Progress);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Another preparation queued it and was cancelled.
                    parsed = await C3ObjectModelReader.ReadAsync(input.Path, input.Animations,
                        input.MovementAnimationName, input.AnimationIntervalMilliseconds, cancellationToken, budget.Progress);
                }
                pending.Remove(input.Key);
                await budget.YieldIfExceededAsync(cancellationToken);
                if (!meshIndices.TryGetValue(input.Key, out meshIndex))
                {
                    C3LoadedObjectMesh loaded = C3ObjectModelReader.Realize(parsed, budget.Progress, part.IdleSteps, part.IdleShuffled);
                    meshIndex = Add(input.Key, loaded, input.RandomPhase, part.Flight);
                }
            }

            return Asset(meshIndex);
        }

        private C3ObjectModelRenderAsset Asset(int meshIndex)
        {
            C3ObjectModelReader.C3ObjectSkinningData? skinning =
                skinningData[meshIndex];
            return new C3ObjectModelRenderAsset(
                meshIndex,
                vertexColorMeshIndices.Contains(meshIndex),
                skinning != null,
                selectionBounds[meshIndex],
                skinning?.FrameIntervalMilliseconds ?? 33,
                skinning?.Animations ?? C3ObjectAnimationClipLibrary.None);
        }

        private ResolveInput CreateInput(C3ResolvedObjectPart part)
        {
            if (!part.Model.IsValid)
            {
                throw new InvalidOperationException(
                    "Cossacks object part has no model asset");
            }

            string path = assets.File(
                part.Model.Path.Value ??
                throw new InvalidDataException("object model path is missing"));
            // Scenery loops its idle, each copy from its own frame, as the
            // original starts an object's loop at a random one.
            bool randomPhase = part.Kind == C3MapObjectKind.Environment && part.Animations.Clips.Count > 0;
            string key = string.Concat(
                path,
                "|",
                part.Animations.CacheKey,
                "|",
                part.MovementAnimationName,
                "|",
                part.AnimationIntervalMilliseconds,
                randomPhase ? "|random phase" : "",
                part.Flight.Key,
                part.IdleSteps == null ? "" : "|idle " + string.Join(" ", part.IdleSteps) + (part.IdleShuffled ? " shuffled" : ""));
            return new ResolveInput(
                path,
                key,
                part.Animations,
                part.MovementAnimationName,
                part.AnimationIntervalMilliseconds,
                randomPhase);
        }

        private int Add(string key, C3LoadedObjectMesh loaded, bool randomPhase, C3ObjectFlight flight = default)
        {
            int meshIndex = meshes.Count;
            meshes.Add(loaded.Mesh);
            selectionBounds.Add(loaded.SelectionBounds);
            skinningData.Add(loaded.Skinning);
            meshIndices.Add(key, meshIndex);

            if (loaded.UsesVertexColors)
            {
                vertexColorMeshIndices.Add(meshIndex);
            }

            if (randomPhase && loaded.Skinning != null) randomPhaseMeshIndices.Add(meshIndex);
            if (flight.Flies && loaded.Skinning != null)
            {
                flights[meshIndex] = flight;
                // Culled where it flies, not where it stands.
                Bounds bounds = loaded.Mesh.bounds;
                bounds.Expand(2f * flight.Reach);
                loaded.Mesh.bounds = bounds;
            }

            if (loaded.Skinning?.Animated == true)
            {
                animationCount++;
            }

            return meshIndex;
        }

        public C3ObjectModelRenderAsset Fallback()
        {
            if (fallbackMeshIndex < 0)
            {
                fallbackMeshIndex = meshes.Count;
                Mesh mesh = CreateFallbackMesh();
                meshes.Add(mesh);
                selectionBounds.Add(mesh.bounds);
                skinningData.Add(null);
            }

            return new C3ObjectModelRenderAsset(
                fallbackMeshIndex,
                false,
                false,
                selectionBounds[fallbackMeshIndex],
                33,
                C3ObjectAnimationClipLibrary.None);
        }

        public void ConfigureSkinning(Material material, C3ObjectModelRenderAsset model)
        {
            C3ObjectModelReader.C3ObjectSkinningData? skinning =
                skinningData[model.MeshIndex];
            if (skinning != null)
            {
                skinning.Configure(material);
                material.SetFloat("_C3AnimationPhase", randomPhaseMeshIndices.Contains(model.MeshIndex) ? 1f : 0f);
                flights.TryGetValue(model.MeshIndex, out C3ObjectFlight flight);
                material.SetVector("_C3Flight", flight.Loop);
                material.SetVector("_C3FlightTrack", new Vector4(flight.Track.x, flight.Track.y, 0f, 0f));
                material.SetVector("_C3FlightForward", flight.Forward);
                return;
            }

            material.SetFloat("_C3SkinEnabled", 0f);
        }

        // The tree sway (C3TreeSway.hlsl) turns every point of a tree about
        // its foot by up to the shader's C3_TREE_BEND_MAX, and its branches
        // and leaves bob a little on top, in model units: the bounds grow
        // once to hold that, so neither a bent crown nor its shadow is culled
        // while the standing tree's bounds lie outside the view. A tree
        // scaled unevenly bends less (C3TreeBendCap), so the bounds hold at
        // its narrowest scale too.
        private const float MaximumBend = 0.6f;
        private const float SwayDetail = 0.5f;

        // A plant bends blade by blade and only a little, so its bounds grow
        // by the detail alone.
        public void AllowSway(int meshIndex, bool plant)
        {
            if (!swayingMeshIndices.Add(meshIndex)) return;
            Mesh mesh = meshes[meshIndex];
            Bounds bounds = mesh.bounds;
            // The furthest any point stands from the foot, at the origin.
            float reach = math.length(math.max(math.abs((float3)bounds.min), math.abs((float3)bounds.max)));
            bounds.Expand(2f * ((plant ? 0f : reach * MaximumBend) + SwayDetail));
            mesh.bounds = bounds;
        }

        // A shared set's trim: the index stays, empty, so live templates keep theirs.
        public void Evict(int meshIndex)
        {
            C3GeneratedObject.Destroy(meshes[meshIndex]);
            meshes[meshIndex] = null!;
            skinningData[meshIndex]?.Destroy();
            skinningData[meshIndex] = null;
            vertexColorMeshIndices.Remove(meshIndex);
            randomPhaseMeshIndices.Remove(meshIndex);
            flights.Remove(meshIndex);
            swayingMeshIndices.Remove(meshIndex);
            foreach (string key in meshIndices.Where(entry => entry.Value == meshIndex).Select(entry => entry.Key).ToArray())
                meshIndices.Remove(key);
        }

        public long MemoryBytes()
        {
            long bytes = 0;
            foreach (Mesh mesh in meshes)
                if (mesh != null) bytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(mesh);
            foreach (C3ObjectModelReader.C3ObjectSkinningData? skinning in skinningData)
                bytes += skinning?.MemoryBytes() ?? 0;
            return bytes;
        }

        public void MarkGenerated()
        {
            foreach (Mesh mesh in meshes)
            {
                if (mesh != null) C3GeneratedObject.Mark(mesh);
            }

            foreach (C3ObjectModelReader.C3ObjectSkinningData? skinning in skinningData)
            {
                skinning?.MarkGenerated();
            }
        }

        public void Destroy()
        {
            foreach (Mesh mesh in meshes)
            {
                C3GeneratedObject.Destroy(mesh);
            }

            foreach (C3ObjectModelReader.C3ObjectSkinningData? skinning in skinningData)
            {
                skinning?.Destroy();
            }

            pending.Clear();
            meshIndices.Clear();
            meshes.Clear();
            skinningData.Clear();
            vertexColorMeshIndices.Clear();
            randomPhaseMeshIndices.Clear();
            flights.Clear();
            swayingMeshIndices.Clear();
            animationCount = 0;
            fallbackMeshIndex = -1;
        }

        private static Mesh CreateFallbackMesh()
        {
            Vector3[] vertices =
            {
                new(-0.5f, 0f, 0.5f), new(0.5f, 0f, 0.5f),
                new(0.5f, 1f, 0.5f), new(-0.5f, 1f, 0.5f),
                new(0.5f, 0f, -0.5f), new(-0.5f, 0f, -0.5f),
                new(-0.5f, 1f, -0.5f), new(0.5f, 1f, -0.5f),
                new(-0.5f, 0f, -0.5f), new(-0.5f, 0f, 0.5f),
                new(-0.5f, 1f, 0.5f), new(-0.5f, 1f, -0.5f),
                new(0.5f, 0f, 0.5f), new(0.5f, 0f, -0.5f),
                new(0.5f, 1f, -0.5f), new(0.5f, 1f, 0.5f),
                new(-0.5f, 1f, 0.5f), new(0.5f, 1f, 0.5f),
                new(0.5f, 1f, -0.5f), new(-0.5f, 1f, -0.5f)
            };
            Vector3[] normals =
            {
                Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward,
                Vector3.back, Vector3.back, Vector3.back, Vector3.back,
                Vector3.left, Vector3.left, Vector3.left, Vector3.left,
                Vector3.right, Vector3.right, Vector3.right, Vector3.right,
                Vector3.up, Vector3.up, Vector3.up, Vector3.up
            };
            int[] triangles =
            {
                0, 1, 2, 0, 2, 3,
                4, 5, 6, 4, 6, 7,
                8, 9, 10, 8, 10, 11,
                12, 13, 14, 12, 14, 15,
                16, 17, 18, 16, 18, 19
            };
            Mesh mesh = new()
            {
                name = "C3 Unsupported Object"
            };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTriangles(triangles, 0, calculateBounds: true);
            mesh.UploadMeshData(markNoLongerReadable: true);
            return mesh;
        }

        private readonly struct ResolveInput
        {
            public ResolveInput(
                string path,
                string key,
                C3ObjectAnimationLibrary animations,
                string movementAnimationName,
                int animationIntervalMilliseconds,
                bool randomPhase)
            {
                Path = path;
                Key = key;
                Animations = animations;
                MovementAnimationName = movementAnimationName;
                AnimationIntervalMilliseconds = animationIntervalMilliseconds;
                RandomPhase = randomPhase;
            }

            public string Path { get; }
            public string Key { get; }
            public C3ObjectAnimationLibrary Animations { get; }
            public string MovementAnimationName { get; }
            public int AnimationIntervalMilliseconds { get; }
            public bool RandomPhase { get; }
        }
    }
}
