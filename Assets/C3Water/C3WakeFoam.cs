// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using C3Runtime;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Water
{
    // Foam on the water around the view, kept in a top-down texture the
    // water samples (C3Water.shader): ships stamp soft brushes into it, and
    // each frame it fades and blurs a little, so a wake widens, softens and
    // rounds its corners off on its own. Red holds the lasting foam of
    // sterns, bows and splashes; green the short-lived crests of a wake's
    // arms, re-stamped at the bow each frame.
    public sealed class C3WakeFoam : IDisposable
    {
        // The profiler sample the buffer's GPU work runs under.
        public const string SampleName = "C3 Wake Foam";
        public const int Size = 1024;
        // Metres a texel covers: the texture spans Size × Texel metres.
        public const float Texel = 0.25f;
        // How long the lasting foam and the arms' crests take to fall to a
        // third of their strength. Ships sail at about a metre a second, so
        // even a slow, long hull leaves a trail of a few hull lengths.
        public const float FoamSeconds = 16f;
        public const float CrestSeconds = 0.3f;
        // How far, in texels a second, the foam spreads into its
        // neighbours as it ages.
        private const float SpreadTexels = 0.3f;
        // The buffer ages in steps of this many presented seconds, whatever
        // the frame rate or playback speed: a half float multiplied by a
        // fade a hair under one rounds back to where it was, and each pass
        // blurs a little, so a pass per frame would fade by the frame rate.
        private const float StepSeconds = 1f / 30f;
        // A move this long in one frame is a jump, not sailing.
        private const float JumpDistance = 12f;
        private const float StillSpeed = 0.15f;
        // Ships sail at 0.6 to 1.1 m/s; the slowest still churns in full.
        private const float FullSpeed = 0.6f;
        private const float SpeedSeconds = 0.3f;
        // Kelvin's half angle, 19.5°, and how many hull lengths the arms
        // reach.
        private const float ArmCos = 0.9426f;
        private const float ArmSin = 0.3338f;
        private const float ArmHulls = 2.5f;
        private const int Streaks = 5;
        // How strongly the hull's whole footprint churns, against the stern.
        private const float HullChurn = 0.2f;

        private static readonly int FoamId = Shader.PropertyToID("_C3WakeFoam");
        private static readonly int RectId = Shader.PropertyToID("_C3WakeFoamRect");
        private static readonly int OnId = Shader.PropertyToID("_C3WakeFoamOn");
        private static readonly int ShiftId = Shader.PropertyToID("_Shift");
        private static readonly int FadeId = Shader.PropertyToID("_Fade");
        private static readonly int SpreadId = Shader.PropertyToID("_Spread");

        private readonly List<Stamp> stamps = new();
        private readonly List<Stamp> drawn = new();
        private readonly VertexAttributeDescriptor[] brushLayout =
        {
            // In the order Unity keeps them in a vertex.
            new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
            new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 4)
        };

        private const MeshUpdateFlags Quiet = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontResetBoneBounds |
            MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontRecalculateBounds;

        // The brushes' vertices, written in place each frame; the mesh's
        // buffers grow only when a frame holds more brushes than any before.
        private NativeArray<BrushVertex> brushVertices;
        private int brushCapacity;
        private readonly RenderTexture? front;
        private readonly RenderTexture? back;
        private readonly Material? fade;
        private readonly Material? brush;
        private readonly Mesh? mesh;
        private readonly CommandBuffer? commands;
        private RenderTexture? current;
        private Vector2Int origin;
        private bool placed;
        private bool aging;
        private float pending;
        private bool disposed;

        // shader: "C3/Wake Foam"; without a graphics device (a headless
        // run) the buffer only plans its stamps.
        public C3WakeFoam(Shader? shader)
        {
            if (shader == null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
            front = Create("C3 Wake Foam A");
            back = Create("C3 Wake Foam B");
            current = front;
            fade = C3GeneratedObject.Mark(new Material(shader) { name = "C3 Wake Foam Fade" });
            brush = C3GeneratedObject.Mark(new Material(shader) { name = "C3 Wake Foam Brush" });
            mesh = C3GeneratedObject.Mark(new Mesh { name = "C3 Wake Foam Brushes", indexFormat = IndexFormat.UInt32 });
            mesh.MarkDynamic();
            commands = new CommandBuffer { name = "C3 Wake Foam" };
            Clear();
        }

        // The texel at the texture's lower left corner, in whole texels of
        // the world: the texture moves only in whole texels, so the foam
        // never swims under the view.
        public Vector2Int Origin => origin;

        // The brushes laid so far for the coming End, in world metres.
        public IReadOnlyList<Stamp> Stamps => stamps;

        // The brushes the last End laid.
        public IReadOnlyList<Stamp> Drawn => drawn;

        public RenderTexture? Texture => current;

        public static Vector2Int SnapOrigin(Vector2 focus) =>
            new(Mathf.FloorToInt(focus.x / Texel) - Size / 2, Mathf.FloorToInt(focus.y / Texel) - Size / 2);

        // What a stretch of foam keeps of its strength over a step of the
        // presented clock: frame-rate free, and nothing at all while paused.
        public static float Fade(float seconds, float life) => Mathf.Exp(-Mathf.Max(seconds, 0f) / life);

        public Vector2 ToLocal(Vector2 world) => world - (Vector2)origin * Texel;

        // Whether a point lies on the texture, give or take margin metres;
        // brushes off it are dropped.
        public bool Covers(Vector2 world, float margin)
        {
            Vector2 local = ToLocal(world);
            float span = Size * Texel;
            return local.x > -margin && local.y > -margin && local.x < span + margin && local.y < span + margin;
        }

        // Moves the texture to centre on the view, by whole texels, and ages
        // what it holds by a step of the presented clock.
        public void Begin(Vector2 focus, float seconds)
        {
            Vector2Int next = SnapOrigin(focus);
            Vector2Int shift = placed ? next - origin : Vector2Int.zero;
            origin = next;
            placed = true;
            pending += Mathf.Max(seconds, 0f);
            int steps = Mathf.FloorToInt(pending / StepSeconds);
            float aged = steps * StepSeconds;
            pending -= aged;
            if (commands == null || fade == null || current == null) return;
            commands.Clear();
            commands.BeginSample(SampleName);
            aging = false;
            if (shift == Vector2Int.zero && steps == 0) return;
            RenderTexture target = current == front ? back! : front!;
            fade.SetVector(ShiftId, new Vector4((float)shift.x / Size, (float)shift.y / Size, 0f, 0f));
            fade.SetVector(FadeId, new Vector4(Fade(aged, FoamSeconds), Fade(aged, CrestSeconds), 0f, 0f));
            fade.SetFloat(SpreadId, Mathf.Min(SpreadTexels * aged, 1f) / Size);
            // Recorded here and run with the frame's brushes in End: one
            // submission a frame.
            commands.Blit(current, target, fade, 0);
            aging = true;
            current = target;
        }

        // A soft brush along a segment, in world metres: round at both ends
        // so a run of segments laid end to end draws one unbroken stroke.
        // crest: the arms' short-lived channel rather than lasting foam.
        public void Segment(Vector2 from, Vector2 to, float halfWidth, float strength, float endStrength, bool crest)
        {
            if (strength <= 0f && endStrength <= 0f) return;
            if (!Covers(from, halfWidth) && !Covers(to, halfWidth)) return;
            stamps.Add(new Stamp(from, to, halfWidth, strength, endStrength, crest));
        }

        public void Disc(Vector2 centre, float radius, float strength) =>
            Segment(centre, centre, radius, strength, strength, false);

        // A ship's brushes for this frame, from where it was last frame to
        // where it is drawn now. pivot: the point it turns about, whose
        // motion over the water is its speed, so a ship at rest or turning
        // on the spot lays nothing; middle: the hull's middle; length and
        // beam: its hull's. seconds: the step of the presented clock.
        public void Ship(ref Wake wake, Vector2 pivot, Vector2 middle, Vector2 heading, float length, float beam, float seconds)
        {
            if (seconds <= 0f) return;
            Vector2 stern = middle - heading * (length * 0.5f);
            Vector2 bow = middle + heading * (length * 0.5f);
            float moved = Vector2.Distance(wake.Pivot, pivot);
            if (!wake.Placed || moved > JumpDistance)
            {
                wake = new Wake
                {
                    Pivot = pivot, Stern = stern, Fore = bow - heading * (beam * 0.5f), Side = new Vector2(-heading.y, heading.x),
                    Placed = true
                };
                return;
            }

            wake.Speed = Mathf.Lerp(wake.Speed, moved / seconds, 1f - Fade(seconds, SpeedSeconds));
            float strength = wake.Speed < StillSpeed ? 0f :
                Mathf.Sqrt(Mathf.Clamp01(wake.Speed / FullSpeed)) * Mathf.Lerp(0.7f, 1f, Mathf.Clamp01(length / 18f));
            Vector2 side = new(-heading.y, heading.x);
            float travel = wake.Travel + moved;
            // The churned water behind the stern, about a beam wide and
            // faint: laid from last frame's stern to this one's, so no speed
            // leaves gaps.
            Segment(wake.Stern, stern, beam * 0.5f, wake.Strength * 0.3f, strength * 0.3f, false);
            // The whole hull disturbs the water it sails through: its
            // waterline, bow to stern and full beam, faintly, so a ship
            // leaves a band its own width and a turn sweeps a curved band
            // after it. Laid from last frame's footprint to this one's.
            if (strength > 0f)
            {
                float halfBeam = beam * 0.5f;
                Vector2 fore = bow - heading * halfBeam, aft = stern + heading * halfBeam;
                Segment(fore, aft, halfBeam, strength * HullChurn, strength * HullChurn, false);
                Segment(wake.Fore, fore, halfBeam, wake.Strength * HullChurn, strength * HullChurn, false);
            }

            // Stronger churn wells up under the after half of the hull and
            // comes out from under the stern at full width.
            Segment(middle, stern, beam * 0.45f, strength * HullChurn, strength * 0.6f, false);
            // Over it, thin streaks of foam that wander slowly across the
            // stern as the ship sails, so the trail reads as lines drawn out
            // along its course rather than a filled band.
            for (int streak = 0; streak < Streaks; streak++)
            {
                float across = (streak + 0.5f) / Streaks - 0.5f;
                float weight = 0.45f + 0.45f * Wander(streak * 7.31f, travel * 0.05f);
                Segment(wake.Stern + wake.Side * (beam * Lane(across, streak, wake.Travel)),
                    stern + side * (beam * Lane(across, streak, travel)),
                    // No thinner than the buffer can hold.
                    Mathf.Max(beam * 0.05f, Texel * 2f), wake.Strength * weight, strength * weight, false);
            }

            if (strength > 0f)
            {
                for (int arm = -1; arm <= 1; arm += 2)
                {
                    // The bow wave peels off along the front third of the hull.
                    Segment(bow + side * (arm * beam * 0.1f), bow - heading * (length * 0.33f) + side * (arm * beam * 0.55f),
                        beam * 0.12f, strength * 0.35f, strength * 0.15f, false);
                    // The arms open at the Kelvin angle from the bow's sides
                    // and fade over a few hull lengths. They live a moment
                    // only, re-laid each frame, so they stay on the hull and
                    // swing with it in a turn.
                    Vector2 open = -heading * ArmCos + side * (arm * ArmSin);
                    Vector2 shoulder = bow - heading * (length * 0.1f) + side * (arm * beam * 0.3f);
                    Segment(shoulder, shoulder + open * (length * ArmHulls), Mathf.Max(beam * 0.12f, Texel * 2f), strength, 0f, true);
                }
            }

            wake.Pivot = pivot;
            wake.Stern = stern;
            wake.Fore = bow - heading * (beam * 0.5f);
            wake.Side = side;
            wake.Travel = travel;
            wake.Strength = strength;
        }

        // Where a streak runs across the stern, in beams from its middle.
        private static float Lane(float across, int streak, float travel) =>
            across * 0.8f + 0.09f * (Wander(streak * 3.17f, travel * 0.12f) * 2f - 1f);

        // A smooth value between 0 and 1 that drifts as x grows.
        private static float Wander(float seed, float x) =>
            0.5f + 0.25f * Mathf.Sin(x + seed) + 0.25f * Mathf.Sin(x * 2.13f + seed * 1.7f);

        // Lays this frame's brushes into the texture and hands it to the water.
        public void End()
        {
            drawn.Clear();
            drawn.AddRange(stamps);
            stamps.Clear();
            if (commands == null || brush == null || mesh == null || current == null) return;
            if (drawn.Count != 0)
            {
                BuildMesh();
                float span = Size * Texel;
                commands.SetRenderTarget(current);
                // The command buffer turns the projection into the
                // platform's own form for the texture it draws into; turning
                // it here too would flip the brushes upside down.
                commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(0f, span, 0f, span, -1f, 1f));
                commands.DrawMesh(mesh, Matrix4x4.identity, brush, 0, 1);
            }

            if (aging || drawn.Count != 0)
            {
                commands.EndSample(SampleName);
                Graphics.ExecuteCommandBuffer(commands);
            }

            commands.Clear();
            aging = false;

            Shader.SetGlobalTexture(FoamId, current);
            Shader.SetGlobalVector(RectId, new Vector4(origin.x * Texel, origin.y * Texel, 1f / (Size * Texel), 0f));
            Shader.SetGlobalFloat(OnId, 1f);
        }

        public void Clear()
        {
            stamps.Clear();
            drawn.Clear();
            placed = false;
            pending = 0f;
            if (commands == null || front == null || back == null) return;
            commands.Clear();
            commands.SetRenderTarget(front);
            commands.ClearRenderTarget(false, true, Color.clear);
            commands.SetRenderTarget(back);
            commands.ClearRenderTarget(false, true, Color.clear);
            Graphics.ExecuteCommandBuffer(commands);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Shader.SetGlobalFloat(OnId, 0f);
            commands?.Release();
            if (brushVertices.IsCreated) brushVertices.Dispose();
            if (mesh != null) C3GeneratedObject.Destroy(mesh);
            if (fade != null) C3GeneratedObject.Destroy(fade);
            if (brush != null) C3GeneratedObject.Destroy(brush);
            if (front != null) C3GeneratedObject.Destroy(front);
            if (back != null) C3GeneratedObject.Destroy(back);
            current = null;
        }

        private static RenderTexture Create(string name)
        {
            var texture = new RenderTexture(Size, Size, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear)
            {
                name = name,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false
            };
            texture.Create();
            return C3GeneratedObject.Mark(texture);
        }

        // Each brush a quad around its segment, padded by its half width;
        // the shader shapes it by the distance to the segment.
        private void BuildMesh()
        {
            int count = drawn.Count;
            if (count > brushCapacity) Grow(count);
            for (int index = 0; index < count; index++)
            {
                Stamp stamp = drawn[index];
                Vector2 from = ToLocal(stamp.From), to = ToLocal(stamp.To);
                Vector2 along = to - from;
                float length = along.magnitude;
                Vector2 direction = length > 1e-4f ? along / length : Vector2.right;
                Vector2 side = new(-direction.y, direction.x);
                float pad = stamp.HalfWidth;
                var color = new Vector4(stamp.Strength, stamp.EndStrength, stamp.Crest ? 1f : 0f, 1f);
                for (int corner = 0; corner < 4; corner++)
                {
                    float u = (corner & 1) == 0 ? -pad : length + pad;
                    float v = (corner & 2) == 0 ? -pad : pad;
                    Vector2 point = from + direction * u + side * v;
                    brushVertices[index * 4 + corner] = new BrushVertex
                    {
                        Position = new Vector3(point.x, point.y, 0f),
                        Shape = new Vector4(u, v, length, stamp.HalfWidth),
                        Color = color
                    };
                }
            }

            mesh!.SetVertexBufferData(brushVertices, 0, 0, count * 4, 0, Quiet);
            mesh.SetSubMesh(0, new SubMeshDescriptor(0, count * 6) { vertexCount = count * 4 }, Quiet);
        }

        // Room for at least count brushes, the index pattern filled once.
        private void Grow(int count)
        {
            int capacity = Mathf.Max(count, brushCapacity * 2, 256);
            if (brushVertices.IsCreated) brushVertices.Dispose();
            brushVertices = new NativeArray<BrushVertex>(capacity * 4, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            var pattern = new NativeArray<uint>(capacity * 6, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int quad = 0; quad < capacity; quad++)
            {
                uint first = (uint)(quad * 4);
                pattern[quad * 6] = first;
                pattern[quad * 6 + 1] = first + 2;
                pattern[quad * 6 + 2] = first + 1;
                pattern[quad * 6 + 3] = first + 1;
                pattern[quad * 6 + 4] = first + 2;
                pattern[quad * 6 + 5] = first + 3;
            }

            mesh!.SetVertexBufferParams(capacity * 4, brushLayout);
            mesh.SetIndexBufferParams(capacity * 6, IndexFormat.UInt32);
            mesh.SetIndexBufferData(pattern, 0, 0, capacity * 6, Quiet);
            pattern.Dispose();
            mesh.subMeshCount = 1;
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * (Size * Texel * 4f));
            brushCapacity = capacity;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BrushVertex
        {
            public Vector3 Position;
            public Vector4 Color;
            public Vector4 Shape;
        }

        // What a ship's wake remembers between frames.
        public struct Wake
        {
            public Vector2 Pivot;
            public Vector2 Stern;
            // The forward end of the hull's footprint.
            public Vector2 Fore;
            public Vector2 Side;
            public float Travel;
            public float Speed;
            public float Strength;
            public bool Placed;
        }

        public readonly struct Stamp
        {
            public Stamp(Vector2 from, Vector2 to, float halfWidth, float strength, float endStrength, bool crest)
            {
                From = from;
                To = to;
                HalfWidth = halfWidth;
                Strength = strength;
                EndStrength = endStrength;
                Crest = crest;
            }

            public Vector2 From { get; }
            public Vector2 To { get; }
            public float HalfWidth { get; }
            public float Strength { get; }
            public float EndStrength { get; }
            public bool Crest { get; }
        }
    }
}
