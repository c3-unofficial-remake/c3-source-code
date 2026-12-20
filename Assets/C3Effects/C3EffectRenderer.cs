// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Effects
{
    // Compatible startup/loop layers share a mesh and a single depth order.
    internal sealed class C3EffectRenderer : IDisposable
    {
        [C3ProcessShared("constant table")]
        private static readonly VertexAttributeDescriptor[] VertexLayout =
        {
            new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
            new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2)
        };

        private const MeshUpdateFlags MeshUpdates = MeshUpdateFlags.DontValidateIndices |
            MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontNotifyMeshUsers;

        private readonly List<LayerBatch> batches = new();
        private NativeArray<C3EffectLayerData> layers;
        private NativeArray<C3EffectAngleRow> angles;
        // Each layer's AxisAlignedToCamAng rows in angles: start, count.
        private NativeArray<int2> angleRanges;
        // The batches' layers, batch after batch.
        private NativeArray<int> batchLayers;
        private NativeList<Emitter> emitters;
        private NativeList<Sprite> sprites;
        private NativeList<Vertex> vertices;
        private NativeList<int> indices;
        // Vertex minimum, maximum, and the largest quad diagonal in x.
        private NativeArray<float3> extent;

        public C3EffectRenderer(C3EffectCatalog catalog) : this(catalog.Layers) { }

        public C3EffectRenderer(IReadOnlyList<C3EffectLayer> layers)
        {
            Shader shader = Shader.Find("C3/Effect Sprite") ??
                throw new InvalidOperationException("The C3 effect sprite shader is unavailable.");
            List<C3EffectAngleRow> angleRows = new();
            this.layers = new NativeArray<C3EffectLayerData>(layers.Count, Allocator.Persistent);
            angleRanges = new NativeArray<int2>(layers.Count, Allocator.Persistent);
            for (int index = 0; index < layers.Count; index++)
            {
                C3EffectLayer layer = layers[index];
                this.layers[index] = layer.Data;
                C3EffectAngleRow[] rows = layer.Sprite.AxisAlignedToCamAng ?? Array.Empty<C3EffectAngleRow>();
                angleRanges[index] = new int2(angleRows.Count, rows.Length);
                angleRows.AddRange(rows);
                LayerBatch? batch = batches.Find(candidate => candidate.Accepts(layer));
                if (batch == null)
                {
                    batch = new LayerBatch(layer, shader);
                    batches.Add(batch);
                }
                batch.Layers.Add(index);
            }
            angles = new NativeArray<C3EffectAngleRow>(angleRows.ToArray(), Allocator.Persistent);
            batchLayers = new NativeArray<int>(layers.Count, Allocator.Persistent);
            int start = 0;
            foreach (LayerBatch batch in batches)
            {
                batch.Start = start;
                foreach (int layer in batch.Layers) batchLayers[start++] = layer;
            }
            emitters = new NativeList<Emitter>(Allocator.Persistent);
            sprites = new NativeList<Sprite>(Allocator.Persistent);
            vertices = new NativeList<Vertex>(Allocator.Persistent);
            indices = new NativeList<int>(Allocator.Persistent);
            extent = new NativeArray<float3>(3, Allocator.Persistent);
        }

        internal int BatchCount => batches.Count;

        internal Mesh BatchMesh(int batch) => batches[batch].Mesh;

        public void Clear() => emitters.Clear();

        // Adds every layer of the catalog, for single-effect catalogs.
        public void Add(Matrix4x4 sourceLocalToWorld, float age, uint seed) =>
            Add(-1, sourceLocalToWorld, age, seed);

        public void Add(int effect, Matrix4x4 sourceLocalToWorld, float age, uint seed,
            float smokeLifetimeMultiplier = 1f, float smokeScale = 1f) =>
            emitters.Add(new Emitter
            {
                Effect = effect,
                SourceLocalToWorld = sourceLocalToWorld,
                Age = age,
                Seed = seed,
                SmokeLifetimeMultiplier = smokeLifetimeMultiplier,
                SmokeScale = smokeScale
            });

        public void Render(Camera? camera = null)
        {
            Camera? targetCamera = camera;
            camera ??= Camera.main;
            foreach (LayerBatch batch in batches)
            {
                new BuildJob
                {
                    Layers = layers,
                    Angles = angles,
                    AngleRanges = angleRanges,
                    BatchLayers = batchLayers.GetSubArray(batch.Start, batch.Layers.Count),
                    Emitters = emitters.AsArray(),
                    Sort = camera != null,
                    Forward = camera != null ? camera.transform.forward : default(Vector3),
                    ViewHeading = camera != null ? Heading(camera.transform) : new float3(0, 0, 1),
                    Sprites = sprites,
                    Vertices = vertices,
                    Indices = indices,
                    Extent = extent
                }.Run();
                batch.Render(targetCamera, vertices, indices, extent);
            }
        }

        public void Dispose()
        {
            foreach (LayerBatch batch in batches) batch.Dispose();
            batches.Clear();
            if (!layers.IsCreated) return;
            layers.Dispose();
            angles.Dispose();
            angleRanges.Dispose();
            batchLayers.Dispose();
            emitters.Dispose();
            sprites.Dispose();
            vertices.Dispose();
            indices.Dispose();
            extent.Dispose();
        }

        // The original's material colours are the values fx.id31 multiplies with the
        // raw light globals, so the shader declares them as vectors: a Color
        // property is moved to linear space, which left smoke at a quarter of
        // its ambient and near black against the sun.
        internal static Material CreateMaterial(C3EffectLayer layer, Shader shader)
        {
            Material material = new(shader) { name = "C3 " + layer.Name };
            material.SetTexture("_MainTex", layer.Texture);
            material.SetTexture("_Palette", layer.Palette);
            material.SetFloat("_OffsetFactor", layer.Sprite.PolygonOffsetFactor);
            material.SetFloat("_OffsetUnits", layer.Sprite.PolygonOffsetUnits);
            material.SetFloat("_Fire", layer.Palette != null ? 1 : 0);
            material.SetFloat("_Plain", layer.Plain ? 1 : 0);
            material.SetVector("_AmbientColor", layer.Palette == null
                ? layer.Material.Ambient.Color
                : Color.black);
            material.SetVector("_DiffuseColor", layer.Material.Diffuse.Color);
            material.SetVector("_EmissionColor", Color.black);
            material.SetVector("_SpecularColor", Color.black);
            material.SetFloat("_Shininess", 1);
            material.SetFloat("_UseLifeColor", layer.Sprite.UseLifeColor ? 1 : 0);
            material.SetInt("_DstBlend", (int)(layer.Additive ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
            material.SetInt("_ZTest", (int)(layer.Sprite.NoZTest ? CompareFunction.Always : CompareFunction.LessEqual));
            material.renderQueue = layer.Additive ? 3000 : 3001;
            return material;
        }

        // The world frame of an axis-aligned sprite, as the original builds it
        // with AxisAlignedToCamEul 0: U along the host's local Y
        // (AxisAlignedX 0, AxisAlignedY 1, pitched with the host), V along its
        // local -X turned about Y by the AxisAlignedToCamAng angle for the
        // host's yaw as the view sees it, the Z Euler angle of eulXYZ:
        // atan2(-Up.x, Left.x) in a frame turned so the view looks north. The
        // stock tables are authored for the original's view, which looks
        // north; read against the world's north, a view turned from it lays
        // a flash fired across it flat on the ground.
        // pitch is the layer's ownerpitch rotation, by columns; viewHeading is
        // the view's unit direction across the ground.
        internal static void AxisAlignedFrame(in float4x4 sourceLocalToWorld, in float3x3 pitch,
            NativeArray<C3EffectAngleRow> angles, float3 viewHeading, out float3 axis, out float3 across)
        {
            float3 left = Normalized(MultiplyVector(sourceLocalToWorld, pitch.c0));
            axis = Normalized(MultiplyVector(sourceLocalToWorld, pitch.c1));
            float3 direction = Normalized(MultiplyVector(sourceLocalToWorld, pitch.c2));
            // X in the frame turned about the vertical until the view looks along +Z.
            float axisX = axis.x * viewHeading.z - axis.z * viewHeading.x;
            float leftX = left.x * viewHeading.z - left.z * viewHeading.x;
            float turn = AxisAlignedTurn(math.atan2(-axisX, leftX) * Mathf.Rad2Deg, angles) * Mathf.Deg2Rad;
            // BuildList puts the image's right edge at local +Y and its top
            // row at local -X: V runs against the turned X axis.
            across = math.sin(turn) * direction - math.cos(turn) * left;
        }

        // The original's turn lookup: the first row whose [X, Y) holds the
        // yaw maps it linearly onto [Z, W]; a yaw outside every row turns the
        // sprite by itself.
        internal static float AxisAlignedTurn(float yaw, NativeArray<C3EffectAngleRow> angles)
        {
            for (int index = 0; index < angles.Length; index++)
            {
                C3EffectAngleRow row = angles[index];
                if (row.X <= yaw && yaw < row.Y)
                    return row.Z + (row.W - row.Z) * (yaw - row.X) / (row.Y - row.X);
            }
            return yaw;
        }

        // The way the view looks across the ground, falling back to the
        // camera's vertical axis only when looking nearly straight up or down.
        internal static float3 Heading(Transform view)
        {
            Vector3 flat = view.forward;
            flat.y = 0;
            if (flat.sqrMagnitude <= 1e-8f)
            {
                flat = view.forward.y > 0 ? -view.up : view.up;
                flat.y = 0;
            }
            return flat.sqrMagnitude > 1e-8f ? (float3)flat.normalized : new float3(0, 0, 1);
        }

        // Matrix4x4.MultiplyVector, MultiplyPoint3x4 and Vector3.normalized.
        private static float3 MultiplyVector(in float4x4 matrix, float3 vector) =>
            matrix.c0.xyz * vector.x + matrix.c1.xyz * vector.y + matrix.c2.xyz * vector.z;

        private static float3 MultiplyPoint(in float4x4 matrix, float3 point) =>
            MultiplyVector(matrix, point) + matrix.c3.xyz;

        private static float3 Normalized(float3 vector)
        {
            float magnitude = math.sqrt(vector.x * vector.x + vector.y * vector.y + vector.z * vector.z);
            return magnitude > 1e-5f ? vector / magnitude : float3.zero;
        }

        private struct Emitter
        {
            public int Effect;
            public float4x4 SourceLocalToWorld;
            public float Age;
            public uint Seed;
            public float SmokeLifetimeMultiplier;
            public float SmokeScale;
        }

        private struct Sprite
        {
            public int Layer;
            public int Emitter;
            public float3 Center;
            public int Order;
        }

        private struct Vertex
        {
            public float3 Position;
            public float4 Color;
            public float3 Uv;
            public float2 Offset;
        }

        // Back to front along the view direction: all vertices of a billboard
        // have its center's view depth. Radial distance can swap overlapping
        // quads during a sideways pan.
        private struct DepthOrder : IComparer<Sprite>
        {
            public float3 Forward;

            public int Compare(Sprite a, Sprite b)
            {
                float3 delta = b.Center - a.Center;
                float depth = delta.x * Forward.x + delta.y * Forward.y + delta.z * Forward.z;
                // float.CompareTo(0): NaN sorts first.
                return depth > 0 ? 1 : depth == 0 ? a.Order.CompareTo(b.Order) : -1;
            }
        }

        [BurstCompile]
        private struct BuildJob : IJob
        {
            [ReadOnly] public NativeArray<C3EffectLayerData> Layers;
            [ReadOnly] public NativeArray<C3EffectAngleRow> Angles;
            [ReadOnly] public NativeArray<int2> AngleRanges;
            [ReadOnly] public NativeArray<int> BatchLayers;
            [ReadOnly] public NativeArray<Emitter> Emitters;
            public bool Sort;
            public float3 Forward;
            public float3 ViewHeading;
            public NativeList<Sprite> Sprites;
            public NativeList<Vertex> Vertices;
            public NativeList<int> Indices;
            public NativeArray<float3> Extent;

            public void Execute()
            {
                Sprites.Clear();
                Vertices.Clear();
                Indices.Clear();
                for (int emitter = 0; emitter < Emitters.Length; emitter++)
                {
                    Emitter source = Emitters[emitter];
                    for (int index = 0; index < BatchLayers.Length; index++)
                    {
                        int layer = BatchLayers[index];
                        if (source.Effect >= 0 && Layers[layer].Effect != source.Effect) continue;
                        Sprites.Add(new Sprite
                        {
                            Layer = layer,
                            Emitter = emitter,
                            Center = MultiplyPoint(source.SourceLocalToWorld, Layers[layer].LocalCenter(source.Seed)),
                            Order = Sprites.Length
                        });
                    }
                }
                if (Sort && Sprites.Length > 1) Sprites.Sort(new DepthOrder { Forward = Forward });
                float3 minimum = float.PositiveInfinity;
                float3 maximum = float.NegativeInfinity;
                float maximumSize = 0;
                for (int index = 0; index < Sprites.Length; index++)
                {
                    Sprite sprite = Sprites[index];
                    if (Add(sprite, ref minimum, ref maximum, out float size))
                        maximumSize = math.max(maximumSize, size);
                }
                Extent[0] = minimum;
                Extent[1] = maximum;
                Extent[2] = new float3(maximumSize, 0, 0);
            }

            private bool Add(in Sprite sprite, ref float3 minimum, ref float3 maximum, out float size)
            {
                size = 0;
                C3EffectLayerData layer = Layers[sprite.Layer];
                Emitter emitter = Emitters[sprite.Emitter];
                uint seed = emitter.Seed;
                float age = layer.IsSmoke && emitter.SmokeLifetimeMultiplier != 1f
                    ? emitter.Age / emitter.SmokeLifetimeMultiplier : emitter.Age;
                if (!layer.SelectVariant(seed) || !layer.Sample(age, seed,
                    out int frame, out float4 color, out float scale, out float rotation)) return false;
                if (layer.IsSmoke) scale *= emitter.SmokeScale;
                int columns = layer.ImageWidth / layer.FrameWidth;

                float pixelRatio = layer.PixelRatio(seed);
                float2 sourceScale = layer.Scale(seed);
                float width = (layer.FrameWidth - 1) / pixelRatio * scale * sourceScale.x;
                float height = (layer.FrameHeight - 1) / pixelRatio * scale * sourceScale.y;
                size = math.sqrt(width * width + height * height);
                float sine = math.sin(rotation * Mathf.Deg2Rad);
                float cosine = math.cos(rotation * Mathf.Deg2Rad);
                bool mirrorU = layer.MirrorU(seed);
                bool mirrorV = layer.MirrorV(seed);
                float channel = layer.SampleChannel(seed);
                // An axis-aligned sprite is laid out in the world: U along the
                // host's local Y (a unit's host has Up = -facing, so a muzzle
                // effect runs along the barrel), V turned about it by the
                // angle its table gives for the host's yaw.
                float3 axis = float3.zero;
                float3 across = float3.zero;
                if (layer.AxisAligned)
                {
                    int2 range = AngleRanges[sprite.Layer];
                    AxisAlignedFrame(emitter.SourceLocalToWorld, layer.Pitch, Angles.GetSubArray(range.x, range.y), ViewHeading,
                        out axis, out across);
                }

                int first = Vertices.Length;
                for (int corner = 0; corner < 4; corner++)
                {
                    float2 cornerPoint = new(corner is 1 or 2 ? 0.5f : -0.5f, corner >= 2 ? 0.5f : -0.5f);
                    float2 local = cornerPoint * new float2(width, height);
                    float2 turned = new(local.x * cosine - local.y * sine, local.x * sine + local.y * cosine);
                    Vertex vertex = new() { Position = sprite.Center, Color = color };
                    if (layer.AxisAligned)
                        vertex.Position = sprite.Center + axis * turned.x + across * turned.y;
                    else
                        vertex.Offset = turned;
                    float2 uv = cornerPoint + 0.5f;
                    if (mirrorU) uv.x = 1 - uv.x;
                    if (mirrorV) uv.y = 1 - uv.y;
                    float pixelX = frame % columns * layer.FrameWidth + uv.x * (layer.FrameWidth - 1);
                    float pixelY = frame / columns * layer.FrameHeight + (1 - uv.y) * (layer.FrameHeight - 1);
                    vertex.Uv = new float3(pixelX / layer.ImageWidth, 1 - pixelY / layer.ImageHeight, channel);
                    minimum = math.min(minimum, vertex.Position);
                    maximum = math.max(maximum, vertex.Position);
                    Vertices.Add(vertex);
                }
                Indices.Add(first);
                Indices.Add(first + 1);
                Indices.Add(first + 2);
                Indices.Add(first);
                Indices.Add(first + 2);
                Indices.Add(first + 3);
                return true;
            }
        }

        private sealed class LayerBatch : IDisposable
        {
            public readonly List<int> Layers = new();
            public int Start;
            private readonly C3EffectLayer layer;
            public readonly Mesh Mesh;
            private readonly Material material;

            public LayerBatch(C3EffectLayer layer, Shader shader)
            {
                this.layer = layer;
                Mesh = C3GeneratedObject.Mark(new Mesh { name = "C3 " + layer.Name, indexFormat = IndexFormat.UInt32 });
                Mesh.MarkDynamic();
                material = C3GeneratedObject.Mark(CreateMaterial(layer, shader));
            }

            public bool Accepts(C3EffectLayer other) =>
                layer.Material.Name == other.Material.Name && layer.Texture == other.Texture &&
                layer.Plain == other.Plain &&
                layer.Palette == other.Palette && layer.Sprite.UseLifeColor == other.Sprite.UseLifeColor &&
                layer.Sprite.NoZTest == other.Sprite.NoZTest &&
                layer.Sprite.PolygonOffsetFactor == other.Sprite.PolygonOffsetFactor &&
                layer.Sprite.PolygonOffsetUnits == other.Sprite.PolygonOffsetUnits;

            public void Render(Camera? camera, NativeList<Vertex> vertices, NativeList<int> indices,
                NativeArray<float3> extent)
            {
                if (indices.Length == 0) return;
                Mesh.SetVertexBufferParams(vertices.Length, VertexLayout);
                Mesh.SetVertexBufferData(vertices.AsArray(), 0, 0, vertices.Length, 0, MeshUpdates);
                Mesh.SetIndexBufferParams(indices.Length, IndexFormat.UInt32);
                Mesh.SetIndexBufferData(indices.AsArray(), 0, 0, indices.Length, MeshUpdates);
                // The vertices' box, as the mesh computes it, grown by the
                // largest quad so camera-facing corners stay inside.
                Bounds bounds = new((extent[0] + extent[1]) * 0.5f, extent[1] - extent[0]);
                bounds.Expand(extent[2].x);
                Mesh.subMeshCount = 1;
                Mesh.SetSubMesh(0, new SubMeshDescriptor(0, indices.Length)
                {
                    bounds = bounds,
                    vertexCount = vertices.Length
                }, MeshUpdates);
                Mesh.bounds = bounds;
                RenderParams parameters = new(material)
                {
                    camera = camera,
                    worldBounds = bounds,
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = false,
                    lightProbeUsage = LightProbeUsage.Off
                };
                Graphics.RenderMesh(parameters, Mesh, 0, Matrix4x4.identity);
            }

            public void Dispose()
            {
                C3GeneratedObject.Destroy(Mesh);
                C3GeneratedObject.Destroy(material);
            }
        }
    }
}
