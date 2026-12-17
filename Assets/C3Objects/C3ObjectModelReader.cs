// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using Unity.Profiling;

namespace C3Objects
{
    internal readonly struct C3LoadedObjectMesh
    {
        public C3LoadedObjectMesh(
            Mesh mesh,
            bool usesVertexColors,
            Bounds selectionBounds,
            C3ObjectModelReader.C3ObjectSkinningData? skinning = null)
        {
            Mesh = mesh;
            UsesVertexColors = usesVertexColors;
            SelectionBounds = selectionBounds;
            Skinning = skinning;
        }

        public Mesh Mesh { get; }
        public bool UsesVertexColors { get; }
        public Bounds SelectionBounds { get; }
        public C3ObjectModelReader.C3ObjectSkinningData? Skinning { get; }
    }

    internal static class C3ObjectModelReader
    {
        private const int MaximumElementCount = 10_000_000;
        // Texels a bone pose and a morph vertex take in a frame of the
        // animation texture.
        internal const int BoneRowCount = 3;
        internal const int MorphRowCount = 2;
        private static readonly ProfilerMarker ParseMarker = new(
            "C3.Objects.Model.Parse");
        private static readonly ProfilerMarker RealizeMarker = new(
            "C3.Objects.Model.Realize");

        public static C3LoadedObjectMesh Read(
            string path,
            C3ObjectAnimationLibrary animations,
            string movementAnimationName,
            int animationIntervalMilliseconds,
            IReadOnlyList<Vector3Int>? idleSteps = null,
            bool idleShuffled = false)
        {
            return Realize(Parse(
                path,
                animations,
                movementAnimationName,
                animationIntervalMilliseconds,
                CancellationToken.None), idleSteps: idleSteps, idleShuffled: idleShuffled);
        }

        public static ValueTask<C3ParsedObjectModel> ReadAsync(
            string path,
            C3ObjectAnimationLibrary animations,
            string movementAnimationName,
            int animationIntervalMilliseconds,
            CancellationToken cancellationToken,
            C3LoadProgress? progress = null)
        {
            return new ValueTask<C3ParsedObjectModel>(Task.Run(() =>
            {
                using var marker = ParseMarker.Auto();
                return Parse(
                    path,
                    animations,
                    movementAnimationName,
                    animationIntervalMilliseconds,
                    cancellationToken,
                    progress);
            }, cancellationToken));
        }

        // idleSteps: the idle as its cycle plays it (C3ResolvedObjectPart.IdleSteps).
        public static C3LoadedObjectMesh Realize(C3ParsedObjectModel source, C3LoadProgress? progress = null,
            IReadOnlyList<Vector3Int>? idleSteps = null, bool idleShuffled = false)
        {
            using var timing = C3LoadProfiler.Measure(progress, "preload/Unity mesh creation");
            using var marker = RealizeMarker.Auto();
            Mesh mesh = CreateMesh(
                source.Path,
                source.Vertices,
                source.Normals,
                source.Uvs,
                source.Colors,
                source.Indices,
                source.BoneIndices,
                source.BoneWeights);
            C3ObjectSkinningData? skinning = null;
            Bounds selectionBounds = mesh.bounds;
            try
            {
                if (source.Skinning != null)
                {
                    C3ParsedObjectSkinning parsedSkinning = source.Skinning;
                    skinning = new C3ObjectSkinningData(
                        source.Path,
                        parsedSkinning.FrameIntervalMilliseconds,
                        parsedSkinning.BoneCount,
                        parsedSkinning.FrameCount,
                        parsedSkinning.Animations,
                        parsedSkinning.Bounds,
                        parsedSkinning.TextureRows(),
                        parsedSkinning.Morph,
                        idleSteps,
                        idleShuffled);
                    mesh.bounds = skinning.Bounds;
                    // A morph model picks by its first frame.
                    if (parsedSkinning.Morph) C3PickMeshes.Add(mesh, source.Vertices, source.Indices);
                    else
                        C3PickMeshes.AddSkinned(mesh, source.Vertices, source.Indices, source.BoneIndices!,
                            source.BoneWeights!, parsedSkinning.ClipPoses, parsedSkinning.BoneCount,
                            parsedSkinning.FrameCount, parsedSkinning.FrameIntervalMilliseconds);
                }
                else C3PickMeshes.Add(mesh, source.Vertices, source.Indices);

                return new C3LoadedObjectMesh(
                    mesh,
                    source.UsesVertexColors,
                    selectionBounds,
                    skinning);
            }
            catch
            {
                skinning?.Destroy();
                C3GeneratedObject.Destroy(mesh);
                throw;
            }
        }

        internal static C3ParsedObjectModel Parse(
            string path,
            C3ObjectAnimationLibrary animations,
            string movementAnimationName,
            int animationIntervalMilliseconds,
            CancellationToken cancellationToken,
            C3LoadProgress? progress = null)
        {
            using var timing = C3LoadProfiler.Measure(progress, "preload/worker mesh parse");
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream stream = File.OpenRead(path);
            using BinaryReader reader = new(stream);
            // A static model opens with its magic; a skinned one has none.
            if (IsStatic(stream))
            {
                return ParseOsm(reader, path, cancellationToken, shareVertices: true, animations,
                    movementAnimationName, animationIntervalMilliseconds);
            }

            {
                return ParseOss(
                    reader,
                    path,
                    animations,
                    movementAnimationName,
                    animationIntervalMilliseconds,
                    cancellationToken);
            }

            throw new InvalidDataException($"Unsupported Cossacks model format: {path}");
        }

        // A static model opens with its magic, "IDP2"; a skinned one has none.
        private static bool IsStatic(Stream stream)
        {
            Span<byte> magic = stackalloc byte[4];
            int read = stream.Read(magic);
            stream.Position = 0;
            return read == 4 && magic[0] == 'I' && magic[1] == 'D' && magic[2] == 'P' && magic[3] == '2';
        }

        private static C3ParsedObjectModel ParseOsm(
            BinaryReader reader,
            string path,
            CancellationToken cancellationToken,
            bool shareVertices,
            C3ObjectAnimationLibrary? animations = null,
            string movementAnimationName = "",
            int animationIntervalMilliseconds = 0)
        {
            RequireBytes(reader, sizeof(int) * 17, path, "OSM header");
            int magic = reader.ReadInt32();
            int version = reader.ReadInt32();
            int skinWidth = reader.ReadInt32();
            int skinHeight = reader.ReadInt32();
            int frameSize = reader.ReadInt32();
            int skinCount = reader.ReadInt32();
            int vertexCount = reader.ReadInt32();
            int uvCount = reader.ReadInt32();
            int triangleCount = reader.ReadInt32();
            int commandCount = reader.ReadInt32();
            int frameCount = reader.ReadInt32();
            int skinsOffset = reader.ReadInt32();
            int uvOffset = reader.ReadInt32();
            int trianglesOffset = reader.ReadInt32();
            int framesOffset = reader.ReadInt32();
            int commandsOffset = reader.ReadInt32();
            int endOffset = reader.ReadInt32();
            _ = magic;
            _ = version;
            _ = skinCount;
            _ = commandCount;

            ValidateCount(vertexCount, path, "OSM vertex");
            // A Quake 2 model (.md2) shares the layout but packs its texture
            // coordinates and corners as shorts and its vertices as bytes
            // under a frame's scale and offset; mods ship it.
            bool packed = frameSize == checked(40 + vertexCount * 4);
            if (packed && (skinWidth <= 0 || skinHeight <= 0))
                throw InvalidModel(path, $"invalid MD2 skin size {skinWidth}x{skinHeight}");
            ValidateCount(uvCount, path, "OSM UV");
            ValidateCount(triangleCount, path, "OSM triangle");
            if (frameCount <= 0 || frameCount > MaximumElementCount)
            {
                throw InvalidModel(path, $"invalid OSM frame count {frameCount}");
            }

            int minimumFrameSize = packed ? frameSize : checked(16 + vertexCount * 16);
            if (frameSize < minimumFrameSize ||
                skinsOffset < 0 ||
                uvOffset < skinsOffset ||
                trianglesOffset < uvOffset ||
                framesOffset < trianglesOffset ||
                commandsOffset < framesOffset ||
                endOffset < commandsOffset ||
                endOffset > reader.BaseStream.Length)
            {
                throw InvalidModel(path, "invalid OSM offsets");
            }

            reader.BaseStream.Position = uvOffset;
            Vector2[] uvs = new Vector2[uvCount];
            for (int index = 0; index < uvs.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uvs[index] = packed
                    ? new Vector2(reader.ReadInt16() / (float)skinWidth, 1f - reader.ReadInt16() / (float)skinHeight)
                    : new Vector2(reader.ReadSingle(), 1f - reader.ReadSingle());
            }

            reader.BaseStream.Position = trianglesOffset;
            Triangle[] triangles = new Triangle[triangleCount];
            for (int index = 0; index < triangles.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                triangles[index] = packed
                    ? new Triangle(reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16(),
                        reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16())
                    : new Triangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
                        reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
            }

            void ReadFrame(int frame, Vector3[] into)
            {
                long start = framesOffset + (long)frame * frameSize;
                if (packed)
                {
                    reader.BaseStream.Position = start;
                    Vector3 scale = ReadVector3(reader);
                    Vector3 offset = ReadVector3(reader);
                    reader.BaseStream.Position = start + 40;
                    for (int index = 0; index < into.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        into[index] = Vector3.Scale(new Vector3(reader.ReadByte(), reader.ReadByte(), reader.ReadByte()), scale) + offset;
                        reader.ReadByte();
                    }
                }
                else
                {
                    reader.BaseStream.Position = start + 16;
                    for (int index = 0; index < into.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        into[index] = ReadVector3(reader);
                        reader.ReadInt32();
                    }
                }
            }

            foreach (Triangle triangle in triangles)
            {
                ValidateIndex(triangle.Vertex(0), vertexCount, path, "OSM vertex");
                ValidateIndex(triangle.Vertex(1), vertexCount, path, "OSM vertex");
                ValidateIndex(triangle.Vertex(2), vertexCount, path, "OSM vertex");
            }

            // A static model draws its first frame.
            Vector3[] sourceVertices = new Vector3[vertexCount];
            ReadFrame(0, sourceVertices);
            Vector3[] sourceNormals = SmoothNormals(triangles, sourceVertices);

            // An animated morph model keeps every frame its clips reach.
            int lastFrame = -1;
            if (animations is { Clips: { Count: > 0 } } && frameCount > 1)
            {
                foreach (C3NamedObjectAnimationRange clip in animations.Clips)
                    lastFrame = Math.Max(lastFrame, clip.Range.EndFrame);
                lastFrame = Math.Min(lastFrame, frameCount - 1);
                if (framesOffset + (long)(lastFrame + 1) * frameSize > reader.BaseStream.Length)
                    throw InvalidModel(path, "OSM frames exceed the file");
            }

            Color[]? sourceColors = null;
            long colorByteCount = reader.BaseStream.Length - endOffset;
            if (colorByteCount > 0)
            {
                long expectedColorByteCount = checked((long)vertexCount * sizeof(float) * 4);
                if (colorByteCount != expectedColorByteCount)
                {
                    throw InvalidModel(
                        path,
                        $"invalid OSM vertex color payload size {colorByteCount}");
                }

                reader.BaseStream.Position = endOffset;
                sourceColors = new Color[vertexCount];
                for (int index = 0; index < sourceColors.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    sourceColors[index] = new Color(
                        reader.ReadSingle(),
                        reader.ReadSingle(),
                        reader.ReadSingle(),
                        reader.ReadSingle());
                }
            }

            int outputCount = checked(triangleCount * 3);
            Vector3[] vertices = new Vector3[outputCount];
            Vector3[] normals = new Vector3[outputCount];
            Vector2[] outputUvs = new Vector2[outputCount];
            Color[]? outputColors = sourceColors == null ? null : new Color[outputCount];
            int[] indices = new int[outputCount];
            int[] cornerOrder = { 0, 2, 1 };
            Dictionary<(int Vertex, int Uv), int>? vertexIndices = shareVertices
                ? new Dictionary<(int Vertex, int Uv), int>(Math.Min(vertexCount, outputCount))
                : null;
            // An animated vertex names its model vertex, whose frames the
            // animation texture holds.
            Vector4[]? morphVertices = lastFrame > 0 ? new Vector4[outputCount] : null;
            int outputIndex = 0;
            int outputVertexCount = 0;
            foreach (Triangle triangle in triangles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int order = 0; order < cornerOrder.Length; order++)
                {
                    int corner = cornerOrder[order];
                    int vertexIndex = triangle.Vertex(corner);
                    int uvIndex = triangle.Uv(corner);
                    ValidateIndex(vertexIndex, sourceVertices.Length, path, "OSM vertex");
                    ValidateIndex(uvIndex, uvs.Length, path, "OSM UV");
                    var key = (vertexIndex, uvIndex);
                    int outputVertex;
                    if (vertexIndices == null || !vertexIndices.TryGetValue(key, out outputVertex))
                    {
                        outputVertex = outputVertexCount++;
                        vertices[outputVertex] = sourceVertices[vertexIndex];
                        normals[outputVertex] = sourceNormals[vertexIndex];
                        outputUvs[outputVertex] = uvs[uvIndex];
                        if (morphVertices != null) morphVertices[outputVertex] = new Vector4(vertexIndex, 0f, 0f, 0f);
                        if (outputColors != null)
                        {
                            outputColors[outputVertex] = sourceColors == null
                                ? throw new InvalidDataException("Missing source colors")
                                : sourceColors[vertexIndex];
                        }

                        vertexIndices?.Add(key, outputVertex);
                    }

                    indices[outputIndex++] = outputVertex;
                }
            }

            Array.Resize(ref vertices, outputVertexCount);
            Array.Resize(ref normals, outputVertexCount);
            Array.Resize(ref outputUvs, outputVertexCount);
            if (outputColors != null)
                Array.Resize(ref outputColors, outputVertexCount);
            if (morphVertices != null)
                Array.Resize(ref morphVertices, outputVertexCount);

            C3ParsedObjectSkinning? skinning = null;
            if (lastFrame > 0)
            {
                int frames = lastFrame + 1;
                Color[] rows = new Color[checked(frames * vertexCount * MorphRowCount)];
                Vector3[] frame = new Vector3[vertexCount];
                Bounds bounds = new(sourceVertices[0], Vector3.zero);
                for (int index = 0; index < frames; index++)
                {
                    ReadFrame(index, frame);
                    Vector3[] frameNormals = SmoothNormals(triangles, frame);
                    for (int vertex = 0; vertex < vertexCount; vertex++)
                    {
                        int row = (index * vertexCount + vertex) * MorphRowCount;
                        rows[row] = new Color(frame[vertex].x, frame[vertex].y, frame[vertex].z, 1f);
                        rows[row + 1] = new Color(frameNormals[vertex].x, frameNormals[vertex].y, frameNormals[vertex].z, 0f);
                        bounds.Encapsulate(frame[vertex]);
                    }
                }

                skinning = new C3ParsedObjectSkinning(animationIntervalMilliseconds, vertexCount, frames,
                    ClipAnimations(animations!, movementAnimationName, lastFrame), bounds,
                    Array.Empty<BonePose>(), rows);
            }

            return new C3ParsedObjectModel(
                path,
                vertices,
                normals,
                outputUvs,
                outputColors,
                indices,
                boneIndices: morphVertices,
                boneWeights: null,
                skinning: skinning);
        }

        // A vertex's normal: the mean of its faces'.
        private static Vector3[] SmoothNormals(Triangle[] triangles, Vector3[] vertices)
        {
            Vector3[] normals = new Vector3[vertices.Length];
            foreach (Triangle triangle in triangles)
            {
                int a = triangle.Vertex(0);
                int b = triangle.Vertex(1);
                int c = triangle.Vertex(2);
                Vector3 face = Vector3.Cross(vertices[c] - vertices[a], vertices[b] - vertices[a]).normalized;
                normals[a] += face;
                normals[b] += face;
                normals[c] += face;
            }

            for (int index = 0; index < normals.Length; index++)
                normals[index] = normals[index].sqrMagnitude > 0f ? normals[index].normalized : Vector3.up;
            return normals;
        }

        // Every frame of an OSM morph model (the MD2 layout), in the vertex
        // order ParseOsm gives its mesh; the first element is ParseOsm's model.
        public static (C3ParsedObjectModel Model, Vector3[][] Frames) ReadMorph(string path)
        {
            using FileStream stream = File.OpenRead(path);
            using BinaryReader reader = new(stream);
            if (!IsStatic(stream))
                throw new InvalidDataException($"Not an OSM morph model: {path}");
            C3ParsedObjectModel model = ParseOsm(reader, path, CancellationToken.None, shareVertices: false);
            reader.BaseStream.Position = sizeof(int) * 4;
            int frameSize = reader.ReadInt32();
            reader.ReadInt32();
            int vertexCount = reader.ReadInt32();
            reader.ReadInt32();
            int triangleCount = reader.ReadInt32();
            reader.ReadInt32();
            int frameCount = reader.ReadInt32();
            reader.ReadInt32();
            reader.ReadInt32();
            int trianglesOffset = reader.ReadInt32();
            int framesOffset = reader.ReadInt32();
            if (framesOffset + (long)frameCount * frameSize > reader.BaseStream.Length)
                throw InvalidModel(path, "OSM frames exceed the file");
            reader.BaseStream.Position = trianglesOffset;
            int[] order = new int[checked(triangleCount * 3)];
            int[] cornerOrder = { 0, 2, 1 };
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int[] corners = { reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32() };
                reader.ReadInt32();
                reader.ReadInt32();
                reader.ReadInt32();
                for (int corner = 0; corner < 3; corner++) order[triangle * 3 + corner] = corners[cornerOrder[corner]];
            }
            var frames = new Vector3[frameCount][];
            var source = new Vector3[vertexCount];
            for (int frame = 0; frame < frameCount; frame++)
            {
                reader.BaseStream.Position = framesOffset + (long)frame * frameSize + 16;
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    source[vertex] = ReadVector3(reader);
                    reader.ReadInt32();
                }
                var output = new Vector3[order.Length];
                for (int index = 0; index < order.Length; index++) output[index] = source[order[index]];
                frames[frame] = output;
            }
            return (model, frames);
        }

        private static C3ParsedObjectModel ParseOss(
            BinaryReader reader,
            string path,
            C3ObjectAnimationLibrary animations,
            string movementAnimationName,
            int animationIntervalMilliseconds,
            CancellationToken cancellationToken)
        {
            RequireBytes(reader, sizeof(int) * 6, path, "OSS header");
            int keyframeCount = reader.ReadInt32();
            int fps = reader.ReadInt32();
            int boneCount = reader.ReadInt32();
            int vertexCount = reader.ReadInt32();
            int faceCount = reader.ReadInt32();
            int uvCount = reader.ReadInt32();

            ValidateCount(keyframeCount, path, "OSS keyframe");
            ValidateCount(boneCount, path, "OSS bone");
            ValidateCount(vertexCount, path, "OSS vertex");
            ValidateCount(faceCount, path, "OSS face");
            ValidateCount(uvCount, path, "OSS UV");
            _ = fps;

            Vector3[] sourceVertices = new Vector3[vertexCount];
            for (int index = 0; index < sourceVertices.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sourceVertices[index] = ReadVector3(reader);
            }

            Face[] faces = new Face[faceCount];
            for (int index = 0; index < faces.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                faces[index] = new Face(
                    reader.ReadInt32(),
                    reader.ReadInt32(),
                    reader.ReadInt32());
            }

            Vector2[] uvs = new Vector2[uvCount];
            for (int index = 0; index < uvs.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uvs[index] = new Vector2(reader.ReadSingle(), 1f - reader.ReadSingle());
            }

            Face[] uvFaces = new Face[faceCount];
            for (int index = 0; index < uvFaces.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uvFaces[index] = new Face(
                    reader.ReadInt32(),
                    reader.ReadInt32(),
                    reader.ReadInt32());
            }

            VertexInfluence[] influences = new VertexInfluence[vertexCount];
            for (int vertexIndex = 0; vertexIndex < influences.Length; vertexIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int weightCount = reader.ReadInt32();
                ValidateCount(weightCount, path, "OSS vertex weight");
                BoneWeight[] weights = new BoneWeight[weightCount];
                for (int weightIndex = 0; weightIndex < weightCount; weightIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int boneIndex = reader.ReadInt32();
                    float weight = reader.ReadSingle();
                    ValidateIndex(boneIndex, boneCount, path, "OSS bone");
                    weights[weightIndex] = new BoneWeight(boneIndex, weight);
                }

                Array.Sort(
                    weights,
                    (left, right) => right.Weight.CompareTo(left.Weight));
                influences[vertexIndex] = new VertexInfluence(weights);
            }

            bool skinned = keyframeCount > 0 && boneCount > 0;
            int requestedLastFrame = 0;
            foreach (C3NamedObjectAnimationRange clip in animations.Clips)
            {
                requestedLastFrame = Math.Max(
                    requestedLastFrame,
                    clip.Range.EndFrame);
            }
            int lastFrame = skinned
                ? Mathf.Clamp(requestedLastFrame, 0, keyframeCount - 1)
                : 0;
            int clipFrameCount = skinned ? lastFrame + 1 : 0;
            BonePose[] clipPoses = new BonePose[checked(clipFrameCount * boneCount)];
            if (skinned)
            {
                long animationStart = reader.BaseStream.Position;
                long animationLength = checked((long)boneCount * keyframeCount * 28);
                if (animationStart + animationLength > reader.BaseStream.Length)
                {
                    throw InvalidModel(path, "OSS animation is truncated");
                }

                // OSS stores each bone's frames contiguously. Transpose into
                // frame order in memory instead of seeking for every pose.
                for (int boneIndex = 0; boneIndex < boneCount; boneIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    reader.BaseStream.Position = animationStart + (long)boneIndex * keyframeCount * 28;
                    for (int frameIndex = 0; frameIndex < clipFrameCount; frameIndex++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Vector3 position = ReadVector3(reader);
                        Quaternion serialized = new(
                            reader.ReadSingle(),
                            reader.ReadSingle(),
                            reader.ReadSingle(),
                            reader.ReadSingle());
                        Quaternion rotation = new(
                            -serialized.x,
                            -serialized.y,
                            -serialized.z,
                            serialized.w);
                        clipPoses[frameIndex * boneCount + boneIndex] =
                            new BonePose(position, rotation);
                    }
                }
            }

            Vector3[] sourceNormals = new Vector3[vertexCount];
            foreach (Face face in faces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Vector3 a = SourceVertex(face.A, sourceVertices, path);
                Vector3 b = SourceVertex(face.B, sourceVertices, path);
                Vector3 c = SourceVertex(face.C, sourceVertices, path);
                Vector3 normal = Vector3.Cross(b - a, c - a);
                sourceNormals[face.A] += normal;
                sourceNormals[face.B] += normal;
                sourceNormals[face.C] += normal;
            }

            for (int index = 0; index < sourceNormals.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sourceNormals[index] = sourceNormals[index].sqrMagnitude > 0f
                    ? sourceNormals[index].normalized
                    : Vector3.up;
            }

            int outputCount = checked(faceCount * 3);
            Vector3[] vertices = new Vector3[outputCount];
            Vector3[] normals = new Vector3[outputCount];
            Vector2[] outputUvs = new Vector2[outputCount];
            Vector4[]? outputBoneIndices = skinned ? new Vector4[outputCount] : null;
            Vector4[]? outputBoneWeights = skinned ? new Vector4[outputCount] : null;
            int[] indices = new int[outputCount];
            Dictionary<(int Vertex, int Uv), int> vertexIndices =
                new(Math.Min(vertexCount, outputCount));

            int outputIndex = 0;
            int outputVertexCount = 0;
            for (int faceIndex = 0; faceIndex < faces.Length; faceIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Face face = faces[faceIndex];
                Face uvFace = uvFaces[faceIndex];
                for (int corner = 0; corner < 3; corner++)
                {
                    int vertexIndex = face.Index(corner);
                    int uvIndex = uvFace.Index(corner);
                    ValidateIndex(vertexIndex, sourceVertices.Length, path, "OSS vertex");
                    ValidateIndex(uvIndex, uvs.Length, path, "OSS UV");
                    var key = (vertexIndex, uvIndex);
                    if (!vertexIndices.TryGetValue(key, out int outputVertex))
                    {
                        outputVertex = outputVertexCount++;
                        vertices[outputVertex] = sourceVertices[vertexIndex];
                        normals[outputVertex] = sourceNormals[vertexIndex];
                        outputUvs[outputVertex] = uvs[uvIndex];
                        if (skinned)
                        {
                            (outputBoneIndices ?? throw new InvalidDataException("Missing bone indices"))[outputVertex] = influences[vertexIndex].BoneIndices;
                            (outputBoneWeights ?? throw new InvalidDataException("Missing bone weights"))[outputVertex] = influences[vertexIndex].BoneWeights;
                        }

                        vertexIndices.Add(key, outputVertex);
                    }

                    indices[outputIndex++] = outputVertex;
                }
            }

            Array.Resize(ref vertices, outputVertexCount);
            Array.Resize(ref normals, outputVertexCount);
            Array.Resize(ref outputUvs, outputVertexCount);
            if (outputBoneIndices != null)
                Array.Resize(ref outputBoneIndices, outputVertexCount);
            if (outputBoneWeights != null)
                Array.Resize(ref outputBoneWeights, outputVertexCount);

            C3ParsedObjectSkinning? skinning = skinned
                ? new C3ParsedObjectSkinning(
                    animationIntervalMilliseconds,
                    boneCount,
                    clipFrameCount,
                    ClipAnimations(
                        animations,
                        movementAnimationName,
                        lastFrame),
                    C3ObjectSkinningData.CalculateClipBounds(
                        path,
                        boneCount,
                        clipFrameCount,
                        sourceVertices,
                        influences,
                        clipPoses,
                        cancellationToken),
                    clipPoses)
                : null;
            return new C3ParsedObjectModel(
                path,
                vertices,
                normals,
                outputUvs,
                null,
                indices,
                outputBoneIndices,
                outputBoneWeights,
                skinning);
        }

        private static C3ObjectAnimationClipLibrary ClipAnimations(
            C3ObjectAnimationLibrary animations,
            string movementAnimationName,
            int maximumFrame)
        {
            if (animations.Clips.Count == 0)
            {
                return C3ObjectAnimationClipLibrary.None;
            }

            C3NamedObjectAnimationClip[] clips =
                new C3NamedObjectAnimationClip[animations.Clips.Count];
            for (int index = 0; index < clips.Length; index++)
            {
                C3NamedObjectAnimationRange source = animations.Clips[index];
                clips[index] = new C3NamedObjectAnimationClip(
                    source.Name,
                    Clip(source.Range, maximumFrame));
            }

            return new C3ObjectAnimationClipLibrary(
                clips,
                Clip(animations.Default, maximumFrame),
                Clip(animations.Movement(movementAnimationName), maximumFrame));
        }

        private static C3ObjectAnimationClip Clip(
            C3ObjectAnimationRange range,
            int maximumFrame)
        {
            int start = Mathf.Clamp(range.StartFrame, 0, maximumFrame);
            int end = Mathf.Clamp(
                Math.Max(range.EndFrame, range.StartFrame),
                start,
                maximumFrame);
            return new C3ObjectAnimationClip(start, end - start + 1);
        }

        private static Vector3 SkinPosition(
            Vector3 position,
            VertexInfluence influence,
            IReadOnlyList<BonePose> poses,
            string path)
        {
            Vector3 result = Vector3.zero;
            bool influenced = false;
            for (int index = 0; index < Math.Min(4, influence.Count); index++)
            {
                float weight = influence.Weight(index);
                if (weight == 0f)
                {
                    continue;
                }

                int boneIndex = influence.Bone(index);
                ValidateIndex(boneIndex, poses.Count, path, "OSS bone");
                result += poses[boneIndex].TransformPoint(position) * weight;
                influenced = true;
            }

            return influenced ? result : position;
        }

        private static Mesh CreateMesh(
            string path,
            Vector3[] vertices,
            Vector3[] normals,
            Vector2[] uvs,
            Color[]? colors,
            int[] indices,
            Vector4[]? boneIndices = null,
            Vector4[]? boneWeights = null)
        {
            Mesh mesh = new()
            {
                name = Path.GetFileNameWithoutExtension(path),
                indexFormat = vertices.Length > ushort.MaxValue
                    ? IndexFormat.UInt32
                    : IndexFormat.UInt16
            };
            try
            {
                mesh.SetVertices(vertices);
                mesh.SetNormals(normals);
                mesh.SetUVs(0, uvs);
                if (colors != null)
                {
                    mesh.SetColors(colors);
                }

                if (boneIndices != null) mesh.SetUVs(1, boneIndices);
                if (boneWeights != null) mesh.SetUVs(2, boneWeights);

                mesh.SetTriangles(indices, 0, calculateBounds: true);
                mesh.UploadMeshData(markNoLongerReadable: true);

                return mesh;
            }
            catch
            {
                C3GeneratedObject.Destroy(mesh);
                throw;
            }
        }

        private static Vector3 SourceVertex(
            int index,
            IReadOnlyList<Vector3> vertices,
            string path)
        {
            ValidateIndex(index, vertices.Count, path, "OSS vertex");
            return vertices[index];
        }

        private static Vector3 ReadVector3(BinaryReader reader)
        {
            return new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        private static void RequireBytes(
            BinaryReader reader,
            long byteCount,
            string path,
            string label)
        {
            if (byteCount < 0 || reader.BaseStream.Length - reader.BaseStream.Position < byteCount)
            {
                throw InvalidModel(path, $"{label} is truncated");
            }
        }

        private static void ValidateCount(int value, string path, string label)
        {
            if (value < 0 || value > MaximumElementCount)
            {
                throw InvalidModel(path, $"invalid {label} count {value}");
            }
        }

        private static void ValidateIndex(int value, int count, string path, string label)
        {
            if (value < 0 || value >= count)
            {
                throw InvalidModel(path, $"{label} index {value} is out of range {count}");
            }
        }

        private static InvalidDataException InvalidModel(string path, string message)
        {
            return new InvalidDataException(
                $"Invalid Cossacks model {Path.GetFileName(path)}: {message}");
        }

        internal sealed class C3ParsedObjectModel
        {
            public C3ParsedObjectModel(
                string path,
                Vector3[] vertices,
                Vector3[] normals,
                Vector2[] uvs,
                Color[]? colors,
                int[] indices,
                Vector4[]? boneIndices,
                Vector4[]? boneWeights,
                C3ParsedObjectSkinning? skinning)
            {
                Path = path;
                Vertices = vertices;
                Normals = normals;
                Uvs = uvs;
                Colors = colors;
                Indices = indices;
                BoneIndices = boneIndices;
                BoneWeights = boneWeights;
                Skinning = skinning;
            }

            public string Path { get; }
            public Vector3[] Vertices { get; }
            public Vector3[] Normals { get; }
            public Vector2[] Uvs { get; }
            public Color[]? Colors { get; }
            public int[] Indices { get; }
            public Vector4[]? BoneIndices { get; }
            public Vector4[]? BoneWeights { get; }
            public C3ParsedObjectSkinning? Skinning { get; }
            public bool UsesVertexColors => Colors != null;
        }

        internal sealed class C3ParsedObjectSkinning
        {
            // morphRows: a morph model's frames as C3ObjectSkinningData
            // lays them out; boneCount is then its vertex count and
            // clipPoses empty.
            public C3ParsedObjectSkinning(
                int frameIntervalMilliseconds,
                int boneCount,
                int frameCount,
                C3ObjectAnimationClipLibrary animations,
                Bounds bounds,
                BonePose[] clipPoses,
                Color[]? morphRows = null)
            {
                FrameIntervalMilliseconds = frameIntervalMilliseconds;
                BoneCount = boneCount;
                FrameCount = frameCount;
                Animations = animations;
                Bounds = bounds;
                ClipPoses = clipPoses;
                MorphRows = morphRows;
            }

            public int FrameIntervalMilliseconds { get; }
            public int BoneCount { get; }
            public int FrameCount { get; }
            public C3ObjectAnimationClipLibrary Animations { get; }
            public Bounds Bounds { get; }
            public BonePose[] ClipPoses { get; }
            public Color[]? MorphRows { get; }
            public bool Morph => MorphRows != null;

            public Color[] TextureRows()
            {
                if (MorphRows != null) return MorphRows;
                Color[] rows = new Color[checked(ClipPoses.Length * BoneRowCount)];
                for (int pose = 0; pose < ClipPoses.Length; pose++)
                for (int row = 0; row < BoneRowCount; row++)
                    rows[pose * BoneRowCount + row] = ClipPoses[pose].Row(row);
                return rows;
            }
        }

        // The animation texture C3ObjectSkinning.hlsl plays: for each frame,
        // each bone's pose as three matrix rows, or each morph vertex's
        // position and normal.
        internal sealed class C3ObjectSkinningData
        {
            private readonly Texture2D bonePoses;

            // boneCount: a morph model's vertex count.
            public C3ObjectSkinningData(
                string path,
                int frameIntervalMilliseconds,
                int boneCount,
                int frameCount,
                C3ObjectAnimationClipLibrary animations,
                Bounds bounds,
                Color[] rows,
                bool morph,
                IReadOnlyList<Vector3Int>? idleSteps = null,
                bool idleShuffled = false)
            {
                if (frameIntervalMilliseconds <= 0)
                {
                    throw InvalidModel(
                        path,
                        $"invalid actor animation interval {frameIntervalMilliseconds}");
                }

                if (boneCount <= 0 || frameCount <= 0 ||
                    rows.Length != checked(boneCount * frameCount * (morph ? MorphRowCount : BoneRowCount)))
                {
                    throw InvalidModel(path, "invalid animation texture dimensions");
                }

                FrameIntervalMilliseconds = frameIntervalMilliseconds;
                BoneCount = boneCount;
                FrameCount = frameCount;
                Animations = animations;
                Bounds = bounds;
                Morph = morph;
                // The idle's steps follow the frames, a texel each.
                if (idleSteps != null)
                {
                    sequence = new Vector4(rows.Length, idleSteps.Count, 0f, Animations.Default.StartFrame);
                    var withSteps = new Color[rows.Length + idleSteps.Count];
                    Array.Copy(rows, withSteps, rows.Length);
                    for (int index = 0; index < idleSteps.Count; index++)
                    {
                        Vector3Int step = idleSteps[index];
                        withSteps[rows.Length + index] = new Color(step.x, step.y, step.z, 0f);
                        sequence.z += step.y * step.z;
                    }

                    rows = withSteps;
                    if (idleShuffled) sequence.z = -sequence.z;
                }

                bonePoses = CreateAnimationTexture(path, rows);
            }

            // The idle's steps for C3SequencedAnimationState: their first
            // texel, their count, their frames in all (negative where they
            // play in a random order) and the idle clip's first frame; zero
            // for a plain loop.
            private readonly Vector4 sequence;

            public bool Morph { get; }

            public Bounds Bounds { get; }

            public int FrameCount { get; }

            public int BoneCount { get; }

            public int FrameIntervalMilliseconds { get; }

            public C3ObjectAnimationClipLibrary Animations { get; }

            public bool Animated => FrameCount > 1;

            public void Configure(Material material)
            {
                material.SetFloat("_C3SkinEnabled", Morph ? 2f : 1f);
                material.SetTexture("_C3BonePoses", bonePoses);
                material.SetVector("_C3AnimationInfo", new Vector4(
                    FrameCount,
                    FrameIntervalMilliseconds,
                    BoneCount,
                    bonePoses.width));
                // Entities set their own; an instanced copy past the map's
                // edge loops the idle.
                material.SetVector("_C3AnimationState", new Vector4(
                    0f, Animations.Default.StartFrame, 1f, Math.Max(Animations.Default.FrameCount, 1)));
                material.SetVector("_C3AnimationSequence", sequence);
            }

            public void MarkGenerated()
            {
                C3GeneratedObject.Mark(bonePoses);
            }

            public long MemoryBytes() => UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(bonePoses);

            public void Destroy()
            {
                C3GeneratedObject.Destroy(bonePoses);
            }

            private static Texture2D CreateAnimationTexture(
                string path,
                Color[] rows)
            {
                int texelCount = rows.Length;
                int maximumSize = SystemInfo.maxTextureSize;
                if (maximumSize <= 0)
                {
                    throw InvalidModel(path, "GPU texture size limit is unavailable");
                }

                int width = Math.Min(texelCount, maximumSize);
                int height = checked((texelCount + width - 1) / width);
                if (height > maximumSize)
                {
                    throw InvalidModel(path, "animation exceeds GPU texture limits");
                }

                Color[] pixels = new Color[checked(width * height)];
                Array.Copy(rows, pixels, rows.Length);

                Texture2D texture = new(
                    width,
                    height,
                    TextureFormat.RGBAFloat,
                    mipChain: false,
                    linear: true)
                {
                    name = $"{Path.GetFileNameWithoutExtension(path)} animation",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                try
                {
                    texture.SetPixels(pixels);
                    texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                    return texture;
                }
                catch
                {
                    C3GeneratedObject.Destroy(texture);
                    throw;
                }
            }

            internal static Bounds CalculateClipBounds(
                string path,
                int boneCount,
                int frameCount,
                IReadOnlyList<Vector3> sourceVertices,
                IReadOnlyList<VertexInfluence> influences,
                IReadOnlyList<BonePose> clipPoses,
                CancellationToken cancellationToken)
            {
                Bounds bounds = default;
                bool initialized = false;
                BonePose[] framePoses = new BonePose[boneCount];
                for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int boneIndex = 0; boneIndex < boneCount; boneIndex++)
                    {
                        framePoses[boneIndex] =
                            clipPoses[frameIndex * boneCount + boneIndex];
                    }

                    for (int vertexIndex = 0;
                         vertexIndex < sourceVertices.Count;
                         vertexIndex++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Vector3 vertex = SkinPosition(
                            sourceVertices[vertexIndex],
                            influences[vertexIndex],
                            framePoses,
                            path);
                        if (!initialized)
                        {
                            bounds = new Bounds(vertex, Vector3.zero);
                            initialized = true;
                        }
                        else
                        {
                            bounds.Encapsulate(vertex);
                        }
                    }
                }

                return bounds;
            }
        }

        private readonly struct Triangle
        {
            private readonly int vertexA;
            private readonly int vertexB;
            private readonly int vertexC;
            private readonly int uvA;
            private readonly int uvB;
            private readonly int uvC;

            public Triangle(int vertexA, int vertexB, int vertexC, int uvA, int uvB, int uvC)
            {
                this.vertexA = vertexA;
                this.vertexB = vertexB;
                this.vertexC = vertexC;
                this.uvA = uvA;
                this.uvB = uvB;
                this.uvC = uvC;
            }

            public int Vertex(int corner)
            {
                return corner switch
                {
                    0 => vertexA,
                    1 => vertexB,
                    2 => vertexC,
                    _ => throw new ArgumentOutOfRangeException(nameof(corner))
                };
            }

            public int Uv(int corner)
            {
                return corner switch
                {
                    0 => uvA,
                    1 => uvB,
                    2 => uvC,
                    _ => throw new ArgumentOutOfRangeException(nameof(corner))
                };
            }
        }

        private readonly struct Face
        {
            public Face(int a, int b, int c)
            {
                A = a;
                B = b;
                C = c;
            }

            public int A { get; }
            public int B { get; }
            public int C { get; }

            public int Index(int corner)
            {
                return corner switch
                {
                    0 => A,
                    1 => B,
                    2 => C,
                    _ => throw new ArgumentOutOfRangeException(nameof(corner))
                };
            }
        }

        internal readonly struct BoneWeight
        {
            public BoneWeight(int bone, float weight)
            {
                Bone = bone;
                Weight = weight;
            }

            public int Bone { get; }
            public float Weight { get; }
        }

        internal readonly struct VertexInfluence
        {
            private readonly int[] bones;
            private readonly float[] weights;

            public VertexInfluence(IReadOnlyList<BoneWeight> source)
            {
                if (source.Count == 0)
                {
                    bones = new[] { 0 };
                    weights = new[] { 1f };
                    return;
                }

                int retainedCount = Math.Min(4, source.Count);
                bones = new int[retainedCount];
                weights = new float[retainedCount];
                float totalWeight = 0f;
                for (int index = 0; index < retainedCount; index++)
                {
                    bones[index] = source[index].Bone;
                    weights[index] = source[index].Weight;
                    totalWeight += source[index].Weight;
                }

                if (totalWeight <= 0f)
                {
                    bones = new[] { source[0].Bone };
                    weights = new[] { 1f };
                    return;
                }

                for (int index = 0; index < weights.Length; index++)
                {
                    weights[index] /= totalWeight;
                }
            }

            public int Count => bones.Length;

            public Vector4 BoneIndices
            {
                get
                {
                    Vector4 result = Vector4.zero;
                    for (int index = 0; index < Math.Min(4, bones.Length); index++)
                    {
                        result[index] = bones[index];
                    }

                    return result;
                }
            }

            public Vector4 BoneWeights
            {
                get
                {
                    Vector4 result = Vector4.zero;
                    for (int index = 0; index < Math.Min(4, weights.Length); index++)
                    {
                        result[index] = weights[index];
                    }

                    return result;
                }
            }

            public int Bone(int index)
            {
                return bones[index];
            }

            public float Weight(int index)
            {
                return weights[index];
            }
        }

        internal readonly struct BonePose
        {
            private readonly Matrix4x4 matrix;

            public BonePose(Vector3 position, Quaternion rotation)
            {
                matrix = Matrix4x4.TRS(
                    position,
                    rotation.normalized,
                    Vector3.one);
            }

            public Vector3 TransformPoint(Vector3 value)
            {
                return matrix.MultiplyPoint3x4(value);
            }

            public Matrix4x4 Matrix => matrix;

            public Color Row(int row)
            {
                return new Color(
                    matrix[row, 0],
                    matrix[row, 1],
                    matrix[row, 2],
                    matrix[row, 3]);
            }
        }
    }
}
