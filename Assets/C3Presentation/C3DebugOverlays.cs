// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using C3Runtime;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // Debug overlays: world-space lines for core systems, each a toggle in
    // the debug window (F3, Overlays tab) and in C3Director.
    // Nothing runs while every layer is off. When on, layers write into one
    // reused vertex list, only for what lies around the camera's ground
    // footprint, and one mesh draws it for every camera, so screenshots and
    // recordings show it too. A session has its own (C3Session.Overlays),
    // over its match's worlds.
    public sealed class C3DebugOverlays : IDisposable
    {
        private readonly C3MatchRuntime match;
        private C3DebugOverlayHost? host;

        public C3DebugOverlays(C3MatchRuntime match)
        {
            this.match = match;
            Layers = new C3DebugOverlayLayer[]
            {
                Targets, Collision, Topology, NavigationTags, Movement, ServerCollision, ServerPaths, BotDraw, BotOrders,
                BotEvents, BotAreas, BotDanger, BotKnown, BotResources, BotExplored, Script
            };
            Drawn = Layers.Append(OccupiedCells).ToArray();
            foreach (C3DebugOverlayLayer layer in Drawn) layer.Overlays = this;
        }

        public C3DebugTargetsLayer Targets { get; } = new();
        public C3DebugCollisionLayer Collision { get; } = new();
        public C3DebugTopologyLayer Topology { get; } = new();
        public C3DebugNavigationTagsLayer NavigationTags { get; } = new();
        public C3DebugMovementLayer Movement { get; } = new();
        public C3DebugServerCollisionLayer ServerCollision { get; } = new();
        public C3DebugServerPathsLayer ServerPaths { get; } = new();
        public C3DebugBotDrawLayer BotDraw { get; } = new();
        public C3DebugBotOrdersLayer BotOrders { get; } = new();
        public C3DebugBotEventsLayer BotEvents { get; } = new();
        public C3DebugBotAreasLayer BotAreas { get; } = new();
        public C3DebugBotDangerLayer BotDanger { get; } = new();
        public C3DebugBotKnownLayer BotKnown { get; } = new();
        public C3DebugBotResourcesLayer BotResources { get; } = new();
        public C3DebugBotExploredLayer BotExplored { get; } = new();
        // The seat the bot layers show and the Bots tab inspects, one choice
        // for both: a slot picked on the Bots tab, or 0 to follow the
        // current slot.
        public uint BotSeat { get; set; }

        // The seat shown: the picked one, else the current slot; 0 for none.
        public uint ShownSeat => BotSeat != 0 ? BotSeat : CurrentSlot();

        // The slot the local player commands (in the editor, the side the
        // Players window picked), else the one a spectator watches; 0 for
        // none. The client world's local player holds either.
        public uint CurrentSlot()
        {
            if (ClientWorld() is not { } client) return 0;
            using EntityQuery local = client.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            return local.TryGetSingleton(out C3LocalPlayer player) && player.PrimarySlot.IsValid ? player.PrimarySlot.Value : 0;
        }

        // An offline scenario's client world: its match is not the
        // session's.
        internal Func<World?>? OfflineClient { get; set; }
        public C3DebugScriptLayer Script { get; } = new();
        // The original's Q view: a player key, so it stays out of the debug
        // window's layers.
        public C3OccupiedCellsLayer OccupiedCells { get; } = new();

        public IReadOnlyList<C3DebugOverlayLayer> Layers { get; }

        internal IReadOnlyList<C3DebugOverlayLayer> Drawn { get; }

        public C3DebugOverlayLayer Get(string id)
        {
            foreach (C3DebugOverlayLayer layer in Layers)
                if (layer.Id == id) return layer;
            throw new ArgumentException($"No debug overlay '{id}'.", nameof(id));
        }

        internal bool AnyEnabled
        {
            get
            {
                foreach (C3DebugOverlayLayer layer in Drawn)
                    if (layer.Enabled) return true;
                return false;
            }
        }

        // The host lives while Play Mode or the player runs, until the
        // session ends; layers turning on create it, its Update returns at
        // once while all are off.
        internal void EnsureHost()
        {
            if (host != null || !Application.isPlaying) return;
            GameObject root = new("C3 Debug Overlays") { hideFlags = HideFlags.HideInHierarchy };
            UnityEngine.Object.DontDestroyOnLoad(root);
            host = root.AddComponent<C3DebugOverlayHost>();
            host.Overlays = this;
        }

        public void Dispose()
        {
            if (host != null) UnityEngine.Object.Destroy(host.gameObject);
            host = null;
        }

        // The local client's world: replicas, their replicated state and the
        // client's navigation map. The same on a host, a joined client and
        // offline.
        public World? ClientWorld() => OfflineClient?.Invoke() ?? Find(WorldFlags.GameClient);

        // The authority world when it runs in this process (editor Play
        // Mode, offline or an in-process host); null with a child-process
        // server or as a remote client. Layers only read it, and only while
        // they are on.
        public World? LocalServerWorld() => Find(WorldFlags.GameServer);

        private World? Find(WorldFlags flags)
        {
            if (match.Current is not { } current) return null;
            foreach (C3WorldSession session in current.Sessions)
            {
                if (session.State == WorldSessionState.Disposed) continue;
                World world = session.World;
                if (world.IsCreated && (world.Flags & flags) == flags) return world;
            }
            return null;
        }
    }

    public enum C3DebugOverlaySource : byte
    {
        // Replica state, definitions and the client's navigation map.
        Client,
        // The server world, only when it runs in this process.
        LocalServer
    }

    public sealed class C3DebugOverlayOption
    {
        internal C3DebugOverlayOption(string title, bool value)
        {
            Title = title;
            Value = value;
        }

        public string Title { get; }
        public bool Value { get; set; }
    }

    public abstract class C3DebugOverlayLayer
    {
        private readonly List<C3DebugOverlayOption> options = new();
        private bool enabled;
        private World? queriedWorld;

        protected C3DebugOverlayLayer(string id, string title)
        {
            Id = id;
            Title = title;
        }

        public string Id { get; }
        public string Title { get; }
        public IReadOnlyList<C3DebugOverlayOption> Options => options;

        // The session's overlays it is one of.
        internal C3DebugOverlays? Overlays { get; set; }

        // Why the layer draws nothing, or empty.
        public string Status { get; private set; } = string.Empty;

        protected internal void ShowStatus(string status) => Status = status;

        public bool Enabled
        {
            get => enabled;
            set
            {
                enabled = value;
                if (value) Overlays?.EnsureHost();
            }
        }

        protected C3DebugOverlayOption Option(string title, bool value)
        {
            C3DebugOverlayOption option = new(title, value);
            options.Add(option);
            return option;
        }

        internal void Draw(World world, C3DebugLines lines)
        {
            if (world != queriedWorld)
            {
                ReleaseWorld();
                queriedWorld = world;
                CreateQueries(world.EntityManager);
            }

            Status = string.Empty;
            DrawLines(world, lines);
        }

        // A disposed world took its queries with it; the layer's own native
        // containers are released either way.
        internal void ReleaseWorld()
        {
            if (queriedWorld != null && queriedWorld.IsCreated) ReleaseQueries();
            if (queriedWorld != null) ReleaseContainers();
            queriedWorld = null;
        }

        // Where the layer's data comes from. Server layers read the server
        // world only when it runs in this process; there is no debug data
        // on the wire.
        public abstract C3DebugOverlaySource DataSource { get; }

        public bool Available => Source() != null;

        internal World? Source() => DataSource == C3DebugOverlaySource.Client
            ? Overlays?.ClientWorld()
            : Overlays?.LocalServerWorld();

        protected virtual void CreateQueries(EntityManager entities)
        {
        }

        // Only while the queried world still exists.
        protected virtual void ReleaseQueries()
        {
        }

        protected virtual void ReleaseContainers()
        {
        }

        protected abstract void DrawLines(World world, C3DebugLines lines);
    }

    // One frame's drawing: reused vertex lists, a view rectangle to cull
    // against, and the meshes that draw them. Plain lines and additive
    // quads serve the engine layers; the bot layers draw with the shapes
    // below (strokes, rings, discs, arrows, dots, translucent areas and
    // labels), sized in screen pixels, each with a dark edge so it reads
    // over snow and water alike.
    public sealed class C3DebugLines : IDisposable
    {
        internal const int MaximumVertices = 1 << 21;
        // The nearest labels past this many are left out, the farthest first.
        internal const int MaximumLabels = 400;
        private const int CircleSegments = 20;
        // Pixels on a 1080-line screen; taller screens scale them.
        private const float StrokePixels = 4f;
        private const float EdgePixels = 2f;
        private const float HeadPixels = 22f;
        private const float DotPixels = 5f;
        private const int FontPixels = 15;
        private const float PolePixels = 24f;
        private const float PadPixels = 4f;
        private const float FlagPixels = 4f;
        private const float DrapeMetres = 2f;
        private const int MostPieces = 64;
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly VertexAttributeDescriptor[] Layout =
        {
            new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4)
        };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly VertexAttributeDescriptor[] LabelLayout =
        {
            new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
            new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2)
        };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly float2[] UnitCircle = CreateCircle();
        private static readonly Color32 Edge = new(0, 0, 0, 200);
        private static readonly Color32 Plate = new(16, 18, 22, 220);
        private static readonly Color32 Ink = new(255, 255, 255, 255);

        private NativeList<Vertex> vertices = new(4096, Allocator.Persistent);
        private NativeList<Vertex> triangles = new(4096, Allocator.Persistent);
        // Shapes over everything.
        private NativeList<Vertex> marks = new(4096, Allocator.Persistent);
        private NativeList<LabelVertex> plates = new(4096, Allocator.Persistent);
        private readonly List<(float3 At, string Text, Color32 Color)> labels = new();
        private readonly List<(float Depth, int Label)> order = new();
        private readonly List<Rect> placed = new();
        private readonly List<float3> tops = new();
        private readonly System.Text.StringBuilder glyphs = new();
        private NativeArray<int> indices;
        private readonly Mesh mesh = new() { name = "C3 Debug Overlay Lines" };
        private readonly Mesh areas = new() { name = "C3 Debug Overlay Areas" };
        private readonly Mesh markMesh = new() { name = "C3 Debug Overlay Marks" };
        private readonly Mesh labelMesh = new() { name = "C3 Debug Overlay Labels" };
        private readonly Material material;
        private readonly Material additive;
        private readonly Material lettering;
        private readonly Font font;
        private Camera? camera;
        private float scale = 1f;

        // The ground overlay: translucent areas painted into a texture the
        // terrain shader samples by world position (C3EditorOverlay.hlsl), so
        // they lie on the ground at any slope, under units and buildings. It
        // uploads only when what the layers painted changes.
        private const float GroundTexelMetres = 4f;
        private const int GroundMostTexels = 512;
        private static readonly int GroundTextureId = Shader.PropertyToID("_C3DebugGround");
        private static readonly int GroundRectId = Shader.PropertyToID("_C3DebugGroundRect");
        private static readonly int GroundEnabledId = Shader.PropertyToID("_C3DebugGroundEnabled");
        private Texture2D? groundTexture;
        private Color32[] groundTexels = Array.Empty<Color32>(), groundShown = Array.Empty<Color32>();
        private float2 groundOrigin;
        private float groundTexel;
        private int groundColumns, groundRows;
        private bool groundPainted, groundEnabled;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Vertex
        {
            public float3 Position;
            public Color32 Color;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LabelVertex
        {
            public float3 Position;
            public Color32 Color;
            public float2 Uv;
        }

        internal C3DebugLines()
        {
            foreach (Mesh dynamic in new[] { mesh, areas, markMesh, labelMesh }) dynamic.MarkDynamic();
            Shader shader = Resources.Load<Shader>("C3DebugLines") ??
                throw new InvalidOperationException("C3DebugLines.shader is missing.");
            material = new Material(shader) { name = "C3 Debug Overlay Lines", renderQueue = 4001 };
            // Areas add their colour under the models, as the original's
            // occupied cells do.
            additive = new Material(shader) { name = "C3 Debug Overlay Areas", renderQueue = 4000 };
            additive.SetFloat("_SrcBlend", (float)BlendMode.One);
            additive.SetFloat("_DstBlend", (float)BlendMode.One);
            additive.SetFloat("_ZTest", (float)CompareFunction.LessEqual);
            Shader labelShader = Resources.Load<Shader>("C3DebugLabels") ??
                throw new InvalidOperationException("C3DebugLabels.shader is missing.");
            lettering = new Material(labelShader) { name = "C3 Debug Overlay Labels", renderQueue = 4002 };
            font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        }

        // The camera's ground footprint (min x, min z, max x, max z).
        public float4 View { get; private set; }

        // The ground's height, lift included, for layers that know it: shapes
        // and areas then follow the terrain in pieces of DrapeMetres instead
        // of lying flat between their corners.
        public Func<float2, float>? Surface { get; set; }

        // Metres a pixel spans at the view's centre on the ground.
        public float Pixel { get; private set; } = 0.1f;

        public bool Truncated { get; internal set; }

        // Filled quads, six corners each, for layers that write them in a job.
        internal NativeList<Vertex> Triangles => triangles;

        public bool InView(float2 point, float margin = 0f) =>
            point.x >= View.x - margin && point.y >= View.y - margin &&
            point.x <= View.z + margin && point.y <= View.w + margin;

        public void Line(float3 from, float3 to, Color32 color)
        {
            if (vertices.Length + 2 > MaximumVertices)
            {
                Truncated = true;
                return;
            }

            vertices.Add(new Vertex { Position = from, Color = color });
            vertices.Add(new Vertex { Position = to, Color = color });
        }

        // A filled quad, corners in order around it.
        public void Quad(float3 a, float3 b, float3 c, float3 d, Color32 color) => Quad(ref triangles, a, b, c, d, color);

        public void Circle(float3 centre, float radius, Color32 color)
        {
            for (int index = 0; index < CircleSegments; index++)
            {
                float2 from = UnitCircle[index] * radius;
                float2 to = UnitCircle[index + 1] * radius;
                Line(centre + new float3(from.x, 0f, from.y), centre + new float3(to.x, 0f, to.y), color);
            }
        }

        public void Cross(float3 centre, float size, Color32 color)
        {
            Line(centre - new float3(size, 0f, size), centre + new float3(size, 0f, size), color);
            Line(centre - new float3(size, 0f, -size), centre + new float3(size, 0f, -size), color);
        }

        // A translucent rectangle painted on the ground itself (the ground
        // overlay), between its low and high corners; the colour's alpha is
        // its strength.
        public void Area(float2 low, float2 high, Color32 color)
        {
            if (groundColumns == 0 || color.a == 0) return;
            int2 from = math.max(GroundTexel(low), 0), to = math.min(GroundTexel(high), new int2(groundColumns, groundRows));
            for (int row = from.y; row < to.y; row++)
            for (int column = from.x; column < to.x; column++)
                Paint(row * groundColumns + column, color);
        }

        // A thick line on the ground. Width in pixels.
        public void Stroke(float3 from, float3 to, Color32 color, float width = StrokePixels)
        {
            float half = width * 0.5f * Pixel;
            Span<float3> line = Along(from, to, stackalloc float3[MostPieces + 1]);
            Band(line, half + EdgePixels * Pixel, Shade(Edge, color.a));
            Band(line, half, color);
        }

        // Lines through the points, joined round.
        public void Path(ReadOnlySpan<float3> points, Color32 color, float width = StrokePixels)
        {
            float half = width * 0.5f * Pixel;
            PathPass(points, half + EdgePixels * Pixel, Shade(Edge, color.a));
            PathPass(points, half, color);
        }

        public void Ring(float3 centre, float radius, Color32 color, float width = StrokePixels)
        {
            float half = width * 0.5f * Pixel;
            if (radius <= 0f) return;
            int segments = Segments(radius);
            Span<float3> rim = stackalloc float3[segments + 1];
            // A small ring sits at its centre's height: the ground barely
            // moves under it.
            float3 level = radius < DrapeMetres * 2f ? Draped(centre) : default;
            for (int index = 0; index <= segments; index++)
                rim[index] = radius < DrapeMetres * 2f
                    ? OnCircle(level, radius, index, segments)
                    : Around(centre, radius, index, segments);
            RingPass(centre, rim, radius, half + EdgePixels * Pixel, Shade(Edge, color.a));
            RingPass(centre, rim, radius, half, color);
        }

        // A translucent disc painted on the ground with a ring round it; fill
        // is the disc's share of the colour's alpha.
        public void Disc(float3 centre, float radius, Color32 color, float fill = 0.2f, float width = StrokePixels)
        {
            Color32 inside = Shade(color, (byte)(color.a * math.saturate(fill)));
            if (groundColumns != 0 && inside.a != 0)
            {
                int2 from = math.max(GroundTexel(centre.xz - radius), 0);
                int2 to = math.min(GroundTexel(centre.xz + radius) + 1, new int2(groundColumns, groundRows));
                for (int row = from.y; row < to.y; row++)
                for (int column = from.x; column < to.x; column++)
                    if (math.distancesq(groundOrigin + (new float2(column, row) + 0.5f) * groundTexel, centre.xz) <=
                        radius * radius)
                        Paint(row * groundColumns + column, inside);
            }

            Ring(centre, radius, color, width);
        }

        // A filled point, size in pixels.
        public void Dot(float3 centre, Color32 color, float size = DotPixels)
        {
            float radius = size * Pixel;
            Fan(ref marks, centre, radius + EdgePixels * Pixel, Shade(Edge, color.a));
            Fan(ref marks, centre, radius, color);
        }

        // A shaft and a head: where something goes, and which way.
        public void Arrow(float3 from, float3 to, Color32 color, float width = StrokePixels)
        {
            float2 along = to.xz - from.xz;
            float length = math.length(along);
            if (length < 1e-3f) return;
            float2 direction = along / length;
            float head = math.min(HeadPixels * Pixel, length * 0.6f);
            float3 neck = math.lerp(from, to, 1f - head / length);
            float3 side = new float3(-direction.y, 0f, direction.x) * head * 0.45f;
            float half = width * 0.5f * Pixel, edge = EdgePixels * Pixel;
            // The shaft reaches into the head, so no seam shows between them.
            float3 shaftEnd = neck + new float3(direction.x, 0f, direction.y) * half;
            Color32 outline = Shade(Edge, color.a);
            float3 tip = Draped(to), left = Draped(neck + side), right = Draped(neck - side);
            Span<float3> line = Along(from, shaftEnd, stackalloc float3[MostPieces + 1]);
            Band(line, half + edge, outline);
            Grown(tip, left, right, edge, outline);
            Band(line, half, color);
            Triangle(ref marks, tip, left, right, color);
        }

        // A camera-facing flag on a short pole above the point, the text on a
        // dark plate with a stripe of the colour; the colour's alpha fades
        // all of it.
        public void Label(float3 at, string text, Color32 color)
        {
            if (string.IsNullOrEmpty(text) || color.a == 0) return;
            labels.Add((at, text, color));
        }

        internal void Begin(Camera camera)
        {
            Begin(Footprint(camera));
            this.camera = camera;
            scale = math.max(1f, camera.pixelHeight / 1080f);
            Ray centre = camera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
            float distance = centre.direction.y < -0.01f ? centre.origin.y / -centre.direction.y : 100f;
            Pixel = MetresPerPixel(math.min(distance, 400f) * math.dot(centre.direction, camera.transform.forward)) * scale;
        }

        internal void Begin(float4 view)
        {
            vertices.Clear();
            triangles.Clear();
            if (groundPainted) Array.Clear(groundTexels, 0, groundTexels.Length);
            groundPainted = false;
            marks.Clear();
            labels.Clear();
            Truncated = false;
            View = view;
            camera = null;
            scale = 1f;
            Pixel = 0.1f;
        }

        internal int Count => vertices.Length + triangles.Length + marks.Length + labels.Count;

        internal void Render()
        {
            BuildLabels();
            ShowGround();
            lettering.mainTexture = font.material.mainTexture;
            Render(areas, triangles, MeshTopology.Triangles, additive, Layout);
            Render(mesh, vertices, MeshTopology.Lines, material, Layout);
            Render(markMesh, marks, MeshTopology.Triangles, material, Layout);
            Render(labelMesh, plates, MeshTopology.Triangles, lettering, LabelLayout);
        }

        private void Render<T>(Mesh target, NativeList<T> source, MeshTopology topology, Material with,
            VertexAttributeDescriptor[] layout) where T : unmanaged
        {
            int count = source.Length;
            if (!indices.IsCreated || indices.Length < count)
            {
                if (indices.IsCreated) indices.Dispose();
                indices = new NativeArray<int>(math.max(count, 4096) * 2, Allocator.Persistent);
                for (int index = 0; index < indices.Length; index++) indices[index] = index;
            }

            const MeshUpdateFlags flags = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontNotifyMeshUsers |
                MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontResetBoneBounds;
            target.SetVertexBufferParams(count, layout);
            target.SetVertexBufferData(source.AsArray(), 0, 0, count, 0, flags);
            target.SetIndexBufferParams(count, IndexFormat.UInt32);
            target.SetIndexBufferData(indices, 0, 0, count, flags);
            target.subMeshCount = 1;
            target.SetSubMesh(0, new SubMeshDescriptor(0, count, topology), flags);
            target.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);
            if (count == 0) return;
            Graphics.RenderMesh(new RenderParams(with) { layer = 0, shadowCastingMode = ShadowCastingMode.Off },
                target, 0, Matrix4x4.identity);
        }

        public void Dispose()
        {
            vertices.Dispose();
            triangles.Dispose();
            marks.Dispose();
            plates.Dispose();
            if (indices.IsCreated) indices.Dispose();
            foreach (Mesh owned in new[] { mesh, areas, markMesh, labelMesh }) C3GeneratedObject.Destroy(owned);
            C3GeneratedObject.Destroy(material);
            C3GeneratedObject.Destroy(additive);
            HideGround();
            if (groundTexture != null) C3GeneratedObject.Destroy(groundTexture);
            C3GeneratedObject.Destroy(lettering);
        }

        private float MetresPerPixel(float depth) => camera == null
            ? 0.1f
            : camera.orthographic
                ? 2f * camera.orthographicSize / camera.pixelHeight
                : 2f * depth * math.tan(math.radians(camera.fieldOfView) * 0.5f) / camera.pixelHeight;

        private bool Room(NativeList<Vertex> list, int count)
        {
            if (list.Length + count <= MaximumVertices) return true;
            Truncated = true;
            return false;
        }

        private void Triangle(ref NativeList<Vertex> list, float3 a, float3 b, float3 c, Color32 color)
        {
            if (!Room(list, 3)) return;
            list.Add(new Vertex { Position = a, Color = color });
            list.Add(new Vertex { Position = b, Color = color });
            list.Add(new Vertex { Position = c, Color = color });
        }

        private void Quad(ref NativeList<Vertex> list, float3 a, float3 b, float3 c, float3 d, Color32 color)
        {
            if (!Room(list, 6)) return;
            Triangle(ref list, a, b, c, color);
            Triangle(ref list, a, c, d, color);
        }

        // The points from one end to the other in pieces that follow the
        // surface, into the buffer: sampled once, for a band's edge and fill.
        private Span<float3> Along(float3 from, float3 to, Span<float3> buffer)
        {
            int pieces = Pieces(math.distance(from.xz, to.xz), MostPieces);
            for (int piece = 0; piece <= pieces; piece++) buffer[piece] = Draped(math.lerp(from, to, (float)piece / pieces));
            return buffer[..(pieces + 1)];
        }

        // A ground band of the half width along a straight line's points.
        private void Band(ReadOnlySpan<float3> line, float half, Color32 color)
        {
            float2 along = line[^1].xz - line[0].xz;
            float length = math.length(along);
            if (length < 1e-4f) return;
            float3 side = new float3(-along.y, 0f, along.x) / length * half;
            for (int piece = 0; piece + 1 < line.Length; piece++)
                Quad(ref marks, line[piece] - side, line[piece + 1] - side, line[piece + 1] + side, line[piece] + side, color);
        }

        private void PathPass(ReadOnlySpan<float3> points, float half, Color32 color)
        {
            Span<float3> buffer = stackalloc float3[MostPieces + 1];
            for (int index = 0; index + 1 < points.Length; index++) Band(Along(points[index], points[index + 1], buffer), half, color);
            for (int index = 1; index + 1 < points.Length; index++) Fan(ref marks, points[index], half, color, 8);
        }

        // A band along the rim's points, each moved in and out along its
        // radius at the rim's height.
        private void RingPass(float3 centre, ReadOnlySpan<float3> rim, float radius, float half, Color32 color)
        {
            float inner = math.max(radius - half, 0f) / radius, outer = (radius + half) / radius;
            float3 In(float3 point) => new(centre.x + (point.x - centre.x) * inner, point.y, centre.z + (point.z - centre.z) * inner);
            float3 Out(float3 point) => new(centre.x + (point.x - centre.x) * outer, point.y, centre.z + (point.z - centre.z) * outer);
            for (int index = 0; index + 1 < rim.Length; index++)
                Quad(ref marks, In(rim[index]), Out(rim[index]), Out(rim[index + 1]), In(rim[index + 1]), color);
        }

        private void Fan(ref NativeList<Vertex> list, float3 centre, float radius, Color32 color, int segments = 12)
        {
            for (int index = 0; index < segments; index++)
                Triangle(ref list, centre, OnCircle(centre, radius, index, segments),
                    OnCircle(centre, radius, index + 1, segments), color);
        }

        // The triangle grown by the margin on every side, about its incentre.
        private void Grown(float3 a, float3 b, float3 c, float margin, Color32 color)
        {
            float sideA = math.distance(b.xz, c.xz), sideB = math.distance(a.xz, c.xz), sideC = math.distance(a.xz, b.xz);
            float perimeter = sideA + sideB + sideC;
            if (perimeter < 1e-5f) return;
            float3 centre = (a * sideA + b * sideB + c * sideC) / perimeter;
            float2 ab = b.xz - a.xz, ac = c.xz - a.xz;
            float inradius = math.abs(ab.x * ac.y - ab.y * ac.x) / perimeter;
            if (inradius < 1e-5f) return;
            float grow = (inradius + margin) / inradius;
            Triangle(ref marks, centre + (a - centre) * grow, centre + (b - centre) * grow, centre + (c - centre) * grow, color);
        }

        // Enough segments that each spans a few pixels at most.
        private int Segments(float radius) => math.clamp((int)math.ceil(2f * math.PI * radius / (Pixel * 6f)), 12, 64);

        // The ground the overlay covers, from its south-west corner: areas
        // outside it are not painted.
        internal void GroundOver(float2 origin, float2 size)
        {
            float texel = math.max(GroundTexelMetres, math.cmax(size) / GroundMostTexels);
            int columns = math.max(1, (int)math.ceil(size.x / texel)), rows = math.max(1, (int)math.ceil(size.y / texel));
            if (groundTexture != null && columns == groundColumns && rows == groundRows && origin.Equals(groundOrigin) &&
                texel == groundTexel) return;
            (groundOrigin, groundTexel, groundColumns, groundRows) = (origin, texel, columns, rows);
            groundTexels = new Color32[columns * rows];
            groundShown = new Color32[columns * rows];
            if (groundTexture != null) C3GeneratedObject.Destroy(groundTexture);
            groundTexture = new Texture2D(columns, rows, TextureFormat.RGBA32, false, linear: true)
                { name = "C3 Debug Ground", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            groundTexture.SetPixels32(groundShown);
            groundTexture.Apply(false);
        }

        // Texels whose centres lie from the point on, in x and z.
        private int2 GroundTexel(float2 point) => (int2)math.ceil((point - groundOrigin) / groundTexel - 0.5f);

        private void Paint(int texel, Color32 color)
        {
            groundTexels[texel] = Over(groundTexels[texel], color);
            groundPainted = true;
        }

        private static Color32 Over(Color32 under, Color32 over)
        {
            if (under.a == 0) return over;
            float top = over.a / 255f, below = under.a / 255f * (1f - top), sum = top + below;
            return new Color32((byte)((over.r * top + under.r * below) / sum), (byte)((over.g * top + under.g * below) / sum),
                (byte)((over.b * top + under.b * below) / sum), (byte)(sum * 255f));
        }

        private void ShowGround()
        {
            if (!groundPainted || groundTexture == null)
            {
                HideGround();
                return;
            }

            if (!System.Runtime.InteropServices.MemoryMarshal.Cast<Color32, int>(groundTexels)
                    .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.Cast<Color32, int>(groundShown)))
            {
                Array.Copy(groundTexels, groundShown, groundTexels.Length);
                groundTexture.SetPixels32(groundShown);
                groundTexture.Apply(false);
            }

            Shader.SetGlobalTexture(GroundTextureId, groundTexture);
            Shader.SetGlobalVector(GroundRectId, new Vector4(groundOrigin.x, groundOrigin.y,
                1f / (groundColumns * groundTexel), 1f / (groundRows * groundTexel)));
            if (groundEnabled) return;
            Shader.SetGlobalFloat(GroundEnabledId, 1f);
            groundEnabled = true;
        }

        internal void HideGround()
        {
            if (!groundEnabled) return;
            Shader.SetGlobalFloat(GroundEnabledId, 0f);
            groundEnabled = false;
        }

        // With a surface, how many pieces a span takes so each follows it.
        private int Pieces(float span, int most) =>
            Surface == null ? 1 : math.clamp((int)math.ceil(span / DrapeMetres), 1, most);

        private float3 Draped(float3 point) => Surface == null ? point : new float3(point.x, Surface(point.xz), point.z);

        private float3 Around(float3 centre, float radius, int index, int segments) =>
            Draped(OnCircle(centre, radius, index, segments));

        private static float3 OnCircle(float3 centre, float radius, int index, int segments)
        {
            math.sincos(index * 2f * math.PI / segments, out float sin, out float cos);
            return centre + new float3(cos * radius, 0f, sin * radius);
        }

        private static Color32 Shade(Color32 color, byte alpha) =>
            new(color.r, color.g, color.b, (byte)(color.a * alpha / 255));

        // The labels' plates and glyphs, farthest first so nearer ones cover
        // them, at a fixed size on screen.
        private void BuildLabels()
        {
            plates.Clear();
            if (camera == null || labels.Count == 0) return;
            Transform view = camera.transform;
            float3 eye = view.position, forward = view.forward, right = view.right, up = view.up;
            order.Clear();
            for (int index = 0; index < labels.Count; index++)
            {
                float depth = math.dot(labels[index].At - eye, forward);
                if (depth > camera.nearClipPlane) order.Add((depth, index));
            }

            if (order.Count > MaximumLabels)
            {
                order.Sort(static (one, other) => one.Depth.CompareTo(other.Depth));
                order.RemoveRange(MaximumLabels, order.Count - MaximumLabels);
                Truncated = true;
            }

            order.Sort(static (one, other) => other.Depth.CompareTo(one.Depth));
            int size = (int)math.round(FontPixels * scale);
            // One request a frame: a request may rebuild the font's texture
            // and move the glyphs an earlier one placed.
            glyphs.Clear();
            foreach (var (_, label) in order) glyphs.Append(labels[label].Text);
            font.RequestCharactersInTexture(glyphs.ToString(), size);

            // Placed nearest first: a flag that would cover one already
            // placed climbs above it on a longer pole.
            float pad = PadPixels * scale, flag = FlagPixels * scale, edge = math.max(1f, scale);
            float plateHeight = size + pad * 2f;
            placed.Clear();
            tops.Clear();
            for (int index = 0; index < order.Count; index++) tops.Add(default);
            for (int index = order.Count - 1; index >= 0; index--)
            {
                (float depth, int label) = order[index];
                float3 at = labels[label].At;
                float unit = MetresPerPixel(depth);
                float plateWidth = flag + pad * 2f + Width(labels[label].Text, size);
                float3 top = at + new float3(0f, PolePixels * scale * unit, 0f);
                Vector3 screen = camera.WorldToScreenPoint(top);
                Rect rect = new(screen.x - edge, screen.y - edge, plateWidth + edge * 2f, plateHeight + edge * 2f);
                float raised = 0f;
                for (int attempt = 0; attempt < 16; attempt++)
                {
                    int covered = placed.FindIndex(other => other.Overlaps(rect));
                    if (covered < 0) break;
                    float climb = placed[covered].yMax + 1f - rect.y;
                    rect.y += climb;
                    raised += climb;
                }

                placed.Add(rect);
                tops[index] = top + up * (raised * unit);
            }

            for (int index = 0; index < order.Count; index++)
            {
                (float depth, int label) = order[index];
                (float3 at, string text, Color32 color) = labels[label];
                Flag(at, tops[index], text, color, MetresPerPixel(depth), size, right, up);
            }
        }

        private float Width(string text, int size)
        {
            float width = 0f;
            foreach (char letter in text)
                if (font.GetCharacterInfo(letter, out CharacterInfo info, size))
                    width += info.advance;
            return width;
        }

        private void Flag(float3 at, float3 top, string text, Color32 color, float unit, int size, float3 right, float3 up)
        {
            float pad = PadPixels * scale, flag = FlagPixels * scale, edge = math.max(1f, scale);
            float plateWidth = flag + pad * 2f + Width(text, size), plateHeight = size + pad * 2f;
            float3 pole = right * (edge * unit);
            byte fade = color.a;

            // The pole: a dark edge round a stem of the colour.
            PlateQuad(at - pole * 2f, top - pole * 2f, top + pole * 2f, at + pole * 2f, Shade(Edge, fade));
            PlateQuad(at - pole, top - pole, top + pole, at + pole, Shade(color, 255));

            float3 Corner(float x, float y) => top + (right * x + up * y) * unit;
            void Rect(float x0, float y0, float x1, float y1, Color32 fill) =>
                PlateQuad(Corner(x0, y0), Corner(x1, y0), Corner(x1, y1), Corner(x0, y1), fill);

            Rect(-edge, -edge, plateWidth + edge, plateHeight + edge, Shade(Edge, fade));
            Rect(0f, 0f, plateWidth, plateHeight, Shade(Plate, fade));
            Rect(0f, 0f, flag, plateHeight, Shade(color, 255));

            // The text with a shadow under it.
            float baseline = pad + size * 0.22f;
            for (int pass = 0; pass < 2; pass++)
            {
                float pen = flag + pad + (pass == 0 ? edge : 0f), shift = pass == 0 ? -edge : 0f;
                Color32 ink = pass == 0 ? Shade(Edge, fade) : Shade(Ink, fade);
                foreach (char letter in text)
                {
                    if (!font.GetCharacterInfo(letter, out CharacterInfo info, size)) continue;
                    float x0 = pen + info.minX, x1 = pen + info.maxX;
                    float y0 = baseline + info.minY + shift, y1 = baseline + info.maxY + shift;
                    Glyph(Corner(x0, y0), Corner(x1, y0), Corner(x1, y1), Corner(x0, y1), info, ink);
                    pen += info.advance;
                }
            }
        }

        private void PlateQuad(float3 a, float3 b, float3 c, float3 d, Color32 color)
        {
            float2 solid = new(-1f, -1f);
            Plated(a, b, c, d, solid, solid, solid, solid, color);
        }

        private void Glyph(float3 a, float3 b, float3 c, float3 d, CharacterInfo info, Color32 color) =>
            Plated(a, b, c, d, info.uvBottomLeft, info.uvBottomRight, info.uvTopRight, info.uvTopLeft, color);

        private void Plated(float3 a, float3 b, float3 c, float3 d, float2 uvA, float2 uvB, float2 uvC, float2 uvD,
            Color32 color)
        {
            if (plates.Length + 6 > MaximumVertices)
            {
                Truncated = true;
                return;
            }

            plates.Add(new LabelVertex { Position = a, Color = color, Uv = uvA });
            plates.Add(new LabelVertex { Position = b, Color = color, Uv = uvB });
            plates.Add(new LabelVertex { Position = c, Color = color, Uv = uvC });
            plates.Add(new LabelVertex { Position = a, Color = color, Uv = uvA });
            plates.Add(new LabelVertex { Position = c, Color = color, Uv = uvC });
            plates.Add(new LabelVertex { Position = d, Color = color, Uv = uvD });
        }

        // Where the view frustum's corner rays meet the ground, with rays
        // above the horizon clamped to a far distance.
        private static float4 Footprint(Camera camera)
        {
            float4 bounds = new(float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
            Vector3 origin = camera.transform.position;
            for (int corner = 0; corner < 4; corner++)
            {
                Ray ray = camera.ViewportPointToRay(new Vector3(corner & 1, corner >> 1, 0f));
                float distance = ray.direction.y < -0.01f ? (origin.y - 0f) / -ray.direction.y : 400f;
                Vector3 point = ray.GetPoint(math.min(distance, 400f));
                bounds = new float4(math.min(bounds.xy, new float2(point.x, point.z)),
                    math.max(bounds.zw, new float2(point.x, point.z)));
            }

            // Hills and the camera's own frame of lag: a margin around it.
            return bounds + new float4(-12f, -12f, 12f, 12f);
        }

        private static float2[] CreateCircle()
        {
            float2[] points = new float2[CircleSegments + 1];
            for (int index = 0; index <= CircleSegments; index++)
            {
                float angle = index * 2f * math.PI / CircleSegments;
                points[index] = new float2(math.cos(angle), math.sin(angle));
            }

            return points;
        }
    }

    internal sealed class C3DebugOverlayHost : MonoBehaviour
    {
        private static readonly Unity.Profiling.ProfilerMarker Marker = new("C3.DebugOverlays");
        private C3DebugLines? lines;

        internal C3DebugOverlays? Overlays { get; set; }

        private void LateUpdate()
        {
            if (Overlays is not { AnyEnabled: true } overlays)
            {
                lines?.HideGround();
                return;
            }
            Camera camera = Camera.main;
            if (camera == null) return;
            using Unity.Profiling.ProfilerMarker.AutoScope scope = Marker.Auto();
            lines ??= new C3DebugLines();
            lines.Begin(camera);
            foreach (C3DebugOverlayLayer layer in overlays.Drawn)
            {
                if (!layer.Enabled) continue;
                World? source = layer.Source();
                if (source != null) layer.Draw(source, lines);
                else layer.ShowStatus(layer.DataSource == C3DebugOverlaySource.LocalServer ? "Needs a local server." : "No match.");
            }

            lines.Render();
        }

        private void OnDestroy()
        {
            if (Overlays != null)
                foreach (C3DebugOverlayLayer layer in Overlays.Drawn) layer.ReleaseWorld();
            lines?.Dispose();
        }
    }
}
