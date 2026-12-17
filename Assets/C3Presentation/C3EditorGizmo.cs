// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // The editor's transform gizmo, as Unity draws its handles: one size on
    // screen, on top of the world, arrows with solid cones along x and z, the
    // ground plane's square and the ground ring in the axis colours, the
    // handle under the pointer or held in yellow, the others dimmed while one
    // is held. Objects stand on the ground and turn about the vertical only,
    // so there is no height arrow, no upright plane or ring, and no scale.
    // Its meshes are built once; each frame it is drawn once, for the camera
    // it was shown through, when that camera starts rendering: after the
    // camera has moved, so it never lags or shows twice.
    internal sealed class C3EditorGizmo : IDisposable
    {
        // Y, the height arrow, only where vertical: the recorder's placed cameras.
        internal enum Handle : byte { None, X, Z, Plane, Turn, Y }

        internal const float RingReach = .85f;
        private const float LengthPixels = 130f;
        private const float ShaftFrom = .12f;
        private const float PlaneFrom = .06f, PlaneTo = .36f;
        private const float ConeLength = .26f, ConeRadius = .11f;
        private const float ShaftRadius = .016f, TubeRadius = .014f, FrameRadius = .008f;
        private const float SliceDegrees = 5f;
        private const float PickPixels = 9f;
        private const float RodPixels = .8f;
        private const int Segments = 24, RingSegments = 96, PickSegments = 64;
        // Unity's handle colours (Handles.xAxisColor and the rest).
        private static readonly Color XColor = new(.86f, .24f, .11f), YColor = new(.6f, .95f, .28f),
            ZColor = new(.23f, .48f, .97f), HotColor = new(.96f, .95f, .2f);
        private static readonly Vector3 XAxis = Vector3.right, YAxis = Vector3.up, ZAxis = Vector3.forward;

        private readonly Mesh cylinder = Cylinder(), cone = Cone(), ring = Torus(), square = Square(), slice = Wedge();
        // Ring, square, shafts, cones: later queues draw over earlier ones.
        private readonly Material[] layers = new Material[4];
        private readonly List<MaterialPropertyBlock> blocks = new();
        private int used;
        private Camera? camera;
        private int shownFrame = -1;
        // Thin rods drawn this frame besides the handles: the recorder's
        // placed cameras' frames (C3CamerasMode).
        private readonly List<(Vector3 From, Vector3 To, Color Color)> rods = new();
        private int rodsFrame = -1;
        private float3 at;
        private Handle hover, held;
        private float from, turn;
        private bool vertical;
        private readonly Func<bool>? suppressed;

        public C3EditorGizmo(Func<bool>? suppressed = null)
        {
            this.suppressed = suppressed;
            Shader shader = Resources.Load<Shader>("C3EditorGizmo") ??
                throw new InvalidOperationException("C3EditorGizmo.shader is missing.");
            for (int layer = 0; layer < layers.Length; layer++)
                layers[layer] = new Material(shader) { name = "C3 Editor Gizmo", renderQueue = (int)RenderQueue.Overlay + layer };
            RenderPipelineManager.beginCameraRendering += Render;
        }

        // The arrows' length in the world at the point, for their pixels on screen.
        internal static float Length(Camera camera, float3 at)
        {
            float depth = math.max(camera.WorldToViewportPoint(at).z, camera.nearClipPlane);
            return LengthPixels * 2f * depth * math.tan(math.radians(camera.fieldOfView) * .5f) / camera.pixelHeight;
        }

        internal static float3 Axis(Handle handle) => handle == Handle.X ? XAxis : handle == Handle.Y ? YAxis : ZAxis;

        internal static Handle At(Camera camera, float3 at, Vector2 screen, bool vertical = false)
        {
            float length = Length(camera, at);
            if (vertical && Near(camera, screen, at + (float3)YAxis * length * ShaftFrom, at + (float3)YAxis * length)) return Handle.Y;
            Vector3 Corner(float x, float z) => at + new float3(x, 0f, z) * length;
            if (Inside(camera, screen, new[] { Corner(PlaneFrom, PlaneFrom), Corner(PlaneTo, PlaneFrom), Corner(PlaneTo, PlaneTo),
                    Corner(PlaneFrom, PlaneTo) })) return Handle.Plane;
            if (Near(camera, screen, at + (float3)XAxis * length * ShaftFrom, at + (float3)XAxis * length)) return Handle.X;
            if (Near(camera, screen, at + (float3)ZAxis * length * ShaftFrom, at + (float3)ZAxis * length)) return Handle.Z;
            for (int index = 0; index < PickSegments; index++)
                if (Near(camera, screen, Around(at, length, index), Around(at, length, index + 1))) return Handle.Turn;
            return Handle.None;
        }

        // Shows the gizmo this frame through the camera. held: the handle
        // being dragged; from and turn: the ring's held turn, in gameplay yaw
        // degrees, drawn as a slice.
        internal void Show(Camera camera, float3 at, Handle hover, Handle held, float from, float turn, bool vertical = false)
        {
            this.vertical = vertical;
            this.camera = camera;
            this.at = at;
            this.hover = hover;
            this.held = held;
            this.from = from;
            this.turn = turn;
            shownFrame = Time.frameCount;
        }

        // Rods, one pixel or so thick on screen, drawn this frame through the camera.
        internal void ShowRods(Camera camera, IEnumerable<(Vector3 From, Vector3 To, Color Color)> lines)
        {
            if (rodsFrame != Time.frameCount) rods.Clear();
            this.camera = camera;
            rods.AddRange(lines);
            rodsFrame = Time.frameCount;
        }

        internal void Hide()
        {
            shownFrame = rodsFrame = -1;
        }

        private void Render(ScriptableRenderContext context, Camera rendering)
        {
            if (rendering != camera || suppressed?.Invoke() == true) return;
            used = 0;
            if (rodsFrame == Time.frameCount)
                foreach ((Vector3 from, Vector3 to, Color color) in rods)
                    if ((to - from).sqrMagnitude > 1e-8f)
                        Draw(cylinder, 2, color, Rod(from, to, RodPixels * Length(rendering, (from + to) * .5f) / LengthPixels));
            if (shownFrame != Time.frameCount) return;
            Matrix4x4 origin = Matrix4x4.TRS(at, Quaternion.identity, Vector3.one * Length(rendering, at));
            Handle hot = held != Handle.None ? held : hover;
            Color Shade(Handle handle, Color color) =>
                handle == hot ? HotColor : held != Handle.None ? new Color(color.r, color.g, color.b, color.a * .3f) : color;

            if (held == Handle.Turn && math.abs(turn) > .01f)
            {
                var sliceColor = new Color(HotColor.r, HotColor.g, HotColor.b, .3f);
                int steps = (int)math.ceil(math.abs(turn) / SliceDegrees);
                float first = turn > 0f ? from : from + turn;
                for (int step = 0; step < steps; step++)
                    Draw(slice, 0, sliceColor, origin * Matrix4x4.TRS(Vector3.zero,
                        Quaternion.Euler(0f, first + math.min(step * SliceDegrees, math.abs(turn) - SliceDegrees), 0f), Vector3.one));
            }
            Draw(ring, 0, Shade(Handle.Turn, YColor), origin);

            Color plane = Shade(Handle.Plane, YColor);
            Draw(square, 1, new Color(plane.r, plane.g, plane.b, plane.a * .4f), origin);
            Vector3[] corners =
            {
                new(PlaneFrom, 0f, PlaneFrom), new(PlaneTo, 0f, PlaneFrom), new(PlaneTo, 0f, PlaneTo), new(PlaneFrom, 0f, PlaneTo)
            };
            for (int corner = 0; corner < 4; corner++)
                Draw(cylinder, 1, plane, origin * Rod(corners[corner], corners[(corner + 1) % 4], FrameRadius));

            foreach ((Handle handle, Vector3 axis, Color color) in new[] { (Handle.X, XAxis, XColor), (Handle.Z, ZAxis, ZColor), (Handle.Y, YAxis, YColor) })
            {
                if (handle == Handle.Y && !vertical) continue;
                Color shade = Shade(handle, color);
                Draw(cylinder, 2, shade, origin * Rod(axis * ShaftFrom, axis * (1f - ConeLength), ShaftRadius));
                Draw(cone, 3, shade, origin * Matrix4x4.TRS(axis * (1f - ConeLength), Look(axis),
                    new Vector3(ConeRadius, ConeRadius, ConeLength)));
            }
        }

        private void Draw(Mesh mesh, int layer, Color color, Matrix4x4 matrix)
        {
            if (used == blocks.Count) blocks.Add(new MaterialPropertyBlock());
            MaterialPropertyBlock block = blocks[used++];
            block.SetVector("_Color", color);
            Graphics.RenderMesh(new RenderParams(layers[layer])
            {
                camera = camera, matProps = block, layer = 0, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false
            }, mesh, 0, matrix);
        }

        // The unit cylinder stretched from one point to another.
        private static Matrix4x4 Rod(Vector3 from, Vector3 to, float radius) =>
            Matrix4x4.TRS(from, Look(to - from), new Vector3(radius, radius, (to - from).magnitude));

        // Along a direction; one straight up or down keeps a sideways up.
        private static Quaternion Look(Vector3 direction) =>
            Mathf.Abs(direction.normalized.y) > .999f ? Quaternion.LookRotation(direction, Vector3.forward) : Quaternion.LookRotation(direction);

        private static float3 Around(float3 at, float length, int index)
        {
            float angle = index * 2f * math.PI / PickSegments;
            return at + new float3(math.cos(angle), 0f, math.sin(angle)) * length * RingReach;
        }

        private static bool Near(Camera camera, Vector2 screen, float3 from, float3 to)
            => Near(camera, screen, from, to, PickPixels);

        internal static bool Near(Camera camera, Vector2 screen, float3 from, float3 to, float pixels)
        {
            Vector3 a = camera.WorldToScreenPoint(from), b = camera.WorldToScreenPoint(to);
            if (a.z <= 0f || b.z <= 0f) return false;
            Vector2 start = a, segment = (Vector2)b - start;
            float along = Mathf.Clamp01(Vector2.Dot(screen - start, segment) / Mathf.Max(segment.sqrMagnitude, 0.0001f));
            return Vector2.Distance(screen, start + segment * along) <= pixels;
        }

        internal static bool Inside(Camera camera, Vector2 screen, ReadOnlySpan<Vector3> corners)
        {
            float sign = 0f;
            for (int corner = 0; corner < corners.Length; corner++)
            {
                Vector3 a = camera.WorldToScreenPoint(corners[corner]), b = camera.WorldToScreenPoint(corners[(corner + 1) % corners.Length]);
                if (a.z <= 0f) return false;
                float cross = (b.x - a.x) * (screen.y - a.y) - (b.y - a.y) * (screen.x - a.x);
                if (cross == 0f) continue;
                if (sign == 0f) sign = math.sign(cross);
                else if (math.sign(cross) != sign) return false;
            }
            return sign != 0f;
        }

        // Front faces face their normals, so culling backs keeps the solids whole.
        private sealed class Builder
        {
            private readonly List<Vector3> vertices = new(), normals = new();
            private readonly List<int> triangles = new();

            public void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector3 na, Vector3 nb, Vector3 nc)
            {
                if (Vector3.Dot(Vector3.Cross(b - a, c - a), na + nb + nc) < 0f)
                {
                    (b, c) = (c, b);
                    (nb, nc) = (nc, nb);
                }
                int first = vertices.Count;
                vertices.AddRange(new[] { a, b, c });
                normals.AddRange(new[] { na, nb, nc });
                triangles.AddRange(new[] { first, first + 1, first + 2 });
            }

            public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 na, Vector3 nb, Vector3 nc, Vector3 nd)
            {
                Triangle(a, b, c, na, nb, nc);
                Triangle(a, c, d, na, nc, nd);
            }

            public Mesh Build(string name)
            {
                var mesh = new Mesh { name = name };
                mesh.SetVertices(vertices);
                mesh.SetNormals(normals);
                mesh.SetTriangles(triangles, 0);
                mesh.RecalculateBounds();
                return mesh;
            }
        }

        private static Vector3 Radial(int index, int count)
        {
            float angle = index * 2f * Mathf.PI / count;
            return new Vector3(Mathf.Cos(angle), Mathf.Sin(angle), 0f);
        }

        // Radius 1 around +z, from 0 to 1.
        private static Mesh Cylinder()
        {
            var builder = new Builder();
            for (int index = 0; index < Segments; index++)
            {
                Vector3 a = Radial(index, Segments), b = Radial(index + 1, Segments);
                builder.Quad(a, b, b + Vector3.forward, a + Vector3.forward, a, b, b, a);
                builder.Triangle(Vector3.zero, a, b, Vector3.back, Vector3.back, Vector3.back);
                builder.Triangle(Vector3.forward, a + Vector3.forward, b + Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward);
            }
            return builder.Build("C3 Editor Gizmo Cylinder");
        }

        // Base radius 1 at 0, tip at +z 1.
        private static Mesh Cone()
        {
            var builder = new Builder();
            for (int index = 0; index < Segments; index++)
            {
                Vector3 a = Radial(index, Segments), b = Radial(index + 1, Segments);
                Vector3 na = (a + Vector3.forward).normalized, nb = (b + Vector3.forward).normalized;
                builder.Triangle(a, b, Vector3.forward, na, nb, (na + nb).normalized);
                builder.Triangle(Vector3.zero, a, b, Vector3.back, Vector3.back, Vector3.back);
            }
            return builder.Build("C3 Editor Gizmo Cone");
        }

        // The ground ring at the ring's reach, in arrow lengths.
        private static Mesh Torus()
        {
            const int around = 8;
            var builder = new Builder();
            Vector3 Point(int ringIndex, int tubeIndex, out Vector3 normal)
            {
                float angle = ringIndex * 2f * Mathf.PI / RingSegments, tube = tubeIndex * 2f * Mathf.PI / around;
                var outward = new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle));
                normal = outward * Mathf.Cos(tube) + Vector3.up * Mathf.Sin(tube);
                return outward * RingReach + normal * TubeRadius;
            }
            for (int index = 0; index < RingSegments; index++)
                for (int tube = 0; tube < around; tube++)
                {
                    Vector3 a = Point(index, tube, out Vector3 na), b = Point(index + 1, tube, out Vector3 nb);
                    Vector3 c = Point(index + 1, tube + 1, out Vector3 nc), d = Point(index, tube + 1, out Vector3 nd);
                    builder.Quad(a, b, c, d, na, nb, nc, nd);
                }
            return builder.Build("C3 Editor Gizmo Ring");
        }

        // The ground plane's square, facing up.
        private static Mesh Square()
        {
            var builder = new Builder();
            builder.Quad(new Vector3(PlaneFrom, 0f, PlaneFrom), new Vector3(PlaneTo, 0f, PlaneFrom), new Vector3(PlaneTo, 0f, PlaneTo),
                new Vector3(PlaneFrom, 0f, PlaneTo), Vector3.up, Vector3.up, Vector3.up, Vector3.up);
            return builder.Build("C3 Editor Gizmo Square");
        }

        // One step of the turn's slice, from yaw 0, facing up.
        private static Mesh Wedge()
        {
            var builder = new Builder();
            float step = SliceDegrees * Mathf.Deg2Rad;
            builder.Triangle(Vector3.zero, new Vector3(0f, 0f, RingReach), new Vector3(Mathf.Sin(step), 0f, Mathf.Cos(step)) * RingReach,
                Vector3.up, Vector3.up, Vector3.up);
            return builder.Build("C3 Editor Gizmo Slice");
        }

        public void Dispose()
        {
            RenderPipelineManager.beginCameraRendering -= Render;
            foreach (Mesh mesh in new[] { cylinder, cone, ring, square, slice }) C3GeneratedObject.Destroy(mesh);
            foreach (Material material in layers) C3GeneratedObject.Destroy(material);
        }
    }
}
