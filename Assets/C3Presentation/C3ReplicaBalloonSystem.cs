// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Runtime;
using C3Assets;
using C3Water;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // The balloon an academy launches (misc/balloon, C3BalloonLaunch on the
    // server): a morph model the object pipeline draws only at its first
    // frame. Its render parts get their own meshes here, which own the
    // inflation, the flight and the hidden ropes; the replica never moves.
    //
    // In the original the balloon plays "transform" (frames 1-134) once, then
    // "rope" (195-229) while its ropes (the balloona child) fade to 0.4, then
    // hides them and plays "fly" (230-299) once. The actor interval is 30 ms
    // per frame, interpolated linearly. The original creates and flies it at
    // world height 0; here it stands on the terrain or the water surface
    // under it and, flying, keeps FlightLift above it. The original flies it
    // round a fixed 50-unit circle through the launch point; here it drifts
    // at random instead (Drift). Like the original's, it sways 0.2 to 0.4
    // units per axis with 10 s (X, Z) and 20 s (Y) periods, each axis a sine,
    // a cosine or nothing at random. Its scale stays 0.2; it spins slowly
    // about the vertical (RollAngle, up to 5 degrees a second). The sway and
    // the spin follow the match clock, the drift the time since the flight
    // started.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ReplicaEntitiesGraphicsSystem))]
    [UpdateBefore(typeof(UpdatePresentationSystemGroup))]
    public partial class C3ReplicaBalloonSystem : SystemBase
    {
        // The balloon's clips, from the game root's objects.
        internal sealed class Timeline
        {
            // The original sets the script-local animTime separately.
            private const float RopeFadeSeconds = 11f / 10;

            private Timeline(float frameSeconds, int2 transform, int2 rope, int2 fly) =>
                (FrameSeconds, Transform, Rope, Fly) = (frameSeconds, transform, rope, fly);

            public float FrameSeconds { get; }
            public int2 Transform { get; }
            public int2 Rope { get; }
            public int2 Fly { get; }

            public static Timeline Load(string gameRoot)
            {
                var assets = C3Assets.C3AssetSet.ForGameRoot(gameRoot);
                string name = assets.NamedValue("balloon actor");
                var actor = System.Array.FindLast(assets.Of("objects").Actors, actor => actor.LODActorName == name).Checked();
                var clips = new C3ObjectAnimationCatalog(assets).ResolveAnimations(actor);
                if (actor.Interval <= 0 || !clips.ByName.TryGetValue(assets.NamedValue("balloon inflate clip"), out var transform) ||
                    !clips.ByName.TryGetValue(assets.NamedValue("balloon ropes clip"), out var rope) ||
                    !clips.ByName.TryGetValue(assets.NamedValue("balloon fly clip"), out var fly))
                    throw new InvalidDataException("Invalid balloon animation timeline.");
                return new Timeline(actor.Interval / 1000f,
                    new int2(transform.StartFrame, transform.EndFrame),
                    new int2(rope.StartFrame, rope.EndFrame),
                    new int2(fly.StartFrame, fly.EndFrame));
            }

            // Seconds after its launch at which a balloon starts to fly.
            public float FlightStart =>
                (Transform.y - Transform.x + 1 + Rope.y - Rope.x + 1) * FrameSeconds;

            public float RopeAlpha(float seconds) => math.lerp(1f, 0.4f,
                math.saturate((seconds - (Transform.y - Transform.x + 1) * FrameSeconds) /
                    RopeFadeSeconds));

            // The morph frame (fractional) a balloon shows this long after its
            // launch, and whether its ropes still show.
            public float Frame(float seconds, out bool ropes)
            {
                float transformEnd = (Transform.y - Transform.x + 1) * FrameSeconds;
                ropes = seconds < FlightStart;
                if (seconds < transformEnd) return math.min(Transform.x + seconds / FrameSeconds, Transform.y);
                if (seconds < FlightStart) return math.min(Rope.x + (seconds - transformEnd) / FrameSeconds, Rope.y);
                // "fly" plays once (acmPlayOnce, one cycle): flying shows its last
                // frame, as the capture of the original does throughout.
                return Fly.y;
            }
        }

        private Timeline timeline = null!;
        internal event Action? PosesBaked;
        private float FrameSeconds => timeline.FrameSeconds;
        private float FlightStart => timeline.FlightStart;
        private float RopeAlpha(float seconds) => timeline.RopeAlpha(seconds);
        private float Frame(float seconds, out bool ropes) => timeline.Frame(seconds, out ropes);
        // Unlike the original's, the balloon rises this much over the ground
        // in the first seconds of its flight, so it clears the trees: its
        // basket flies about twice as high as the original's over flat ground
        // at 0.
        private const float FlightLift = 1.9f;
        // The rope clip lifts the canopy 0.257 local units a frame at 30 ms
        // a frame and scale 0.2; the lift carries on at that climb rate and
        // eases off toward FlightLift, so the take-off has no kink.
        private float RopeClimb => 0.257f * 0.2f / FrameSeconds;
        private const float LiftSeconds = 4f;
        // WaveTime x WavingFreq per axis, radians a second.
        private static readonly float3 SwayRates = new(0.1f * math.PI * 2f, 0.2f * math.PI * 0.5f, 0.1f * math.PI * 2f);

        private readonly Dictionary<Entity, Balloon> balloons = new();
        private readonly List<Entity> gone = new();
        private Vector3[][]? balloonFrames;
        private Vector3[][]? ropeFrames;
        // The frames again for the bake job, made when a balloon first binds.
        private NativeArray<float3>[]? balloonFramesNative;
        private NativeArray<float3>[]? ropeFramesNative;
        private C3ObjectModelReader.C3ParsedObjectModel? balloonModel;
        private C3ObjectModelReader.C3ParsedObjectModel? ropeModel;
        private Mesh? placementCanopy;
        private EntitiesGraphicsSystem? graphics;
        private C3WaterInstance? water;
        // The match clock in ticks as the balloons see it (Smooth).
        private double smoothTick = -1;
        private string gameRoot = string.Empty;
        // Unlike other children, the original draws the ropes (balloona) at their
        // own scale under the balloon's; the object pipeline draws children
        // at their root's basis, so the bake applies the ropes' own.
        private float ropeScale;
        private EntityQuery roots;
        private EntityQuery parts;
        private EntityQuery terrains;

        public void Configure(string root, EntitiesGraphicsSystem entitiesGraphics)
        {
            gameRoot = root;
            graphics = entitiesGraphics;
        }

        public async ValueTask PrepareAsync(CancellationToken cancellationToken)
        {
            var models = await Task.Run(() => (
                Balloon: C3ObjectModelReader.ReadMorph(C3Assets.C3AssetSet.ForGameRoot(gameRoot).Named("balloon model")),
                Rope: C3ObjectModelReader.ReadMorph(C3Assets.C3AssetSet.ForGameRoot(gameRoot).Named("balloon rope model")),
                Timeline: Timeline.Load(gameRoot)), cancellationToken);
            timeline = models.Timeline;
            (balloonModel, balloonFrames) = models.Balloon;
            (ropeModel, ropeFrames) = models.Rope;
        }

        // The map's water, whose surface the balloon flies over on water.
        public void SetWater(C3WaterInstance? mapWater) => water = mapWater;

        protected override void OnCreate()
        {
            roots = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Balloon, WorldEntityIdentity, LocalTransform>()
                .Build(this);
            parts = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3RenderPart, MaterialMeshInfo, LocalToWorld>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            terrains = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            RequireForUpdate<C3ReplicaClock>();
            RequireForUpdate<C3CombatTerrain>();
        }

        protected override void OnDestroy()
        {
            foreach (Balloon balloon in balloons.Values) balloon.Dispose(graphics);
            balloons.Clear();
            Dispose(balloonFramesNative);
            Dispose(ropeFramesNative);
            balloonFramesNative = ropeFramesNative = null;
            C3GeneratedObject.Destroy(placementCanopy);
        }

        private static void Dispose(NativeArray<float3>[]? frames)
        {
            if (frames == null) return;
            foreach (NativeArray<float3> frame in frames) frame.Dispose();
        }

        private static NativeArray<float3>[] Native(Vector3[][] frames)
        {
            var native = new NativeArray<float3>[frames.Length];
            for (int index = 0; index < frames.Length; index++)
                native[index] = new NativeArray<Vector3>(frames[index], Allocator.Persistent).Reinterpret<float3>();
            return native;
        }

        protected override void OnUpdate()
        {
            C3ReplicaClock clock = SystemAPI.GetSingleton<C3ReplicaClock>();
            if (clock.TicksPerSecond == 0 || balloons.Count == 0 && roots.IsEmpty || !Load()) return;
            double tick = Smooth(clock);
            bool editing = SystemAPI.TryGetSingleton(out C3MatchTime time) && time.IsEditing != 0;

            ref C3CombatTerrainBlob terrain = ref terrains.GetSingleton<C3CombatTerrain>().Blob.Value;
            float2 edge = 0.5f * new float2(terrain.Width, terrain.Height);
            // The query holds balloons only, a handful at most.
            using (NativeArray<Entity> rootEntities = roots.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity root in rootEntities)
                {
                    if (balloons.ContainsKey(root)) continue;
                    ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(root).Id.Value;
                    float2 launch = EntityManager.GetComponentData<LocalTransform>(root).Position.xz;
                    balloons.Add(root, new Balloon(Sway.For(id),
                        new Drift(id, launch, edge)));
                }
            }

            gone.Clear();
            foreach (var (root, balloon) in balloons)
            {
                if (!EntityManager.Exists(root))
                {
                    gone.Add(root);
                    continue;
                }
                if (balloon.Parts.Count == 0 && !Bind(root, balloon)) continue;
                C3Balloon flight = EntityManager.GetComponentData<C3Balloon>(root);
                LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(root);
                if (!math.all(pose.Position.xz == balloon.Drift.Launch))
                {
                    if (editing) balloon.Drift.Rebase(pose.Position.xz);
                    else balloon.Drift = new Drift(EntityManager.GetComponentData<WorldEntityIdentity>(root).Id.Value, pose.Position.xz, edge);
                }
                LocalTransform groundPose = EntityManager.HasComponent<C3EntitiesGraphicsBinding>(root)
                    ? EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(root).GroundedTransform(pose) : pose;
                float seconds = (float)math.max(0.0, (tick - flight.StartedAt) / clock.TicksPerSecond);
                Animate(groundPose, balloon, flight.Placed, seconds, (float)(tick / clock.TicksPerSecond));
            }
            foreach (Entity root in gone)
            {
                balloons[root].Dispose(graphics);
                balloons.Remove(root);
            }
            PosesBaked?.Invoke();
        }

        // The view tick advances in steps as snapshots arrive (0.9 to 2 ticks
        // a frame at a steady frame rate), which would make the slow flight
        // stutter. This clock advances with the frame time and eases a tenth
        // of the way toward the presented tick each frame; it jumps only when it
        // falls more than a second behind or ahead.
        private double Smooth(C3ReplicaClock clock)
        {
            smoothTick += SystemAPI.Time.DeltaTime * clock.TicksPerSecond;
            double error = clock.PresentedTick - smoothTick;
            smoothTick = smoothTick < 0 || math.abs(error) > clock.TicksPerSecond
                ? clock.PresentedTick
                : smoothTick + 0.1 * error;
            return smoothTick;
        }

        // Reads the morph models once, when the first balloon appears.
        internal bool PrepareCapture() => Load();

        internal Mesh PlacementCanopy()
        {
            if (placementCanopy != null) return placementCanopy;
            placementCanopy = NewMesh(balloonModel!, "C3 Balloon Placement");
            balloonFramesNative ??= Native(balloonFrames!);
            using var vertices = new NativeArray<float3>(balloonModel!.Vertices.Length, Allocator.TempJob);
            Bake(placementCanopy, balloonFramesNative, vertices, Frame(FlightStart, out _), float4x4.identity);
            return placementCanopy;
        }

        internal float PlacementHeight(float2 position) => SurfaceHeight(position) + FlightLift;

        private bool Load()
        {
            if (balloonFrames != null) return true;
            if (graphics == null) return false;
            // data/actors/misc/balloon.actor and balloona.actor.
            (balloonModel, balloonFrames) = C3ObjectModelReader.ReadMorph(
                C3Assets.C3AssetSet.ForGameRoot(gameRoot).Named("balloon model"));
            (ropeModel, ropeFrames) = C3ObjectModelReader.ReadMorph(
                C3Assets.C3AssetSet.ForGameRoot(gameRoot).Named("balloon rope model"));
            return true;
        }

        // Gives each render part of a newly drawn balloon a mesh of its own.
        private bool Bind(Entity root, Balloon balloon)
        {
            ropeScale = ((C3ObjectCatalog)C3WorldCatalogAccess.Get(EntityManager).Objects)
                .Basis(C3MapObjectKind.Miscellaneous, C3Assets.C3AssetSet.ForGameRoot(gameRoot).NamedValue("balloon ropes")).Scale.x;
            using NativeArray<Entity> partEntities = parts.ToEntityArray(Allocator.Temp);
            foreach (Entity part in partEntities)
            {
                C3RenderPart renderPart = EntityManager.GetComponentData<C3RenderPart>(part);
                if (renderPart.Root != root) continue;
                bool main = renderPart.IsMain != 0;
                C3ObjectModelReader.C3ParsedObjectModel model = main ? balloonModel! : ropeModel!;
                Mesh mesh = NewMesh(model, main ? "C3 Balloon" : "C3 Balloon Ropes");
                mesh.MarkDynamic();
                NativeArray<float3>[] frames = main
                    ? balloonFramesNative ??= Native(balloonFrames!)
                    : ropeFramesNative ??= Native(ropeFrames!);
                MaterialMeshInfo info = EntityManager.GetComponentData<MaterialMeshInfo>(part);
                BatchMeshID meshId = graphics!.RegisterMesh(mesh);
                Material? ropeMaterial = null;
                BatchMaterialID materialId = info.MaterialID;
                if (!main)
                {
                    ropeMaterial = new Material(graphics.GetMaterial(materialId))
                    {
                        name = "C3 Balloon Rope Fade",
                        renderQueue = (int)RenderQueue.Transparent
                    };
                    ropeMaterial.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                    ropeMaterial.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                    // The original fade behaviour retains depth writes.
                    ropeMaterial.SetFloat("_ZWrite", 1f);
                    materialId = graphics.RegisterMaterial(ropeMaterial);
                }
                EntityManager.SetComponentData(part, new MaterialMeshInfo(materialId, meshId));
                balloon.Parts.Add(new BalloonPart(part, mesh, meshId, frames, main, ropeMaterial, materialId));
            }
            return balloon.Parts.Count != 0;
        }

        private static Mesh NewMesh(C3ObjectModelReader.C3ParsedObjectModel model, string name)
        {
            var mesh = new Mesh
            {
                name = name,
                indexFormat = model.Vertices.Length > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            mesh.SetVertices(model.Vertices);
            mesh.SetNormals(model.Normals);
            mesh.SetUVs(0, model.Uvs);
            if (model.Colors != null) mesh.SetColors(model.Colors);
            mesh.SetTriangles(model.Indices, 0);
            return C3GeneratedObject.Mark(mesh);
        }

        // seconds: since the launch; time: the match clock, which the sway
        // and the spin follow as the original's follow the absolute cadencer time.
        private void Animate(LocalTransform pose, Balloon balloon, bool placed, float seconds, float time)
        {
            float3 origin = pose.Position;
            float frame = Frame(placed ? FlightStart : seconds, out bool ropes);
            bool flying = placed || seconds >= FlightStart;
            // The original switches the sway and the spin on at once, from the
            // absolute clock, a visible jump at take-off; here the sway fades
            // in with the lift and the spin starts from the take-off pose.
            float flight = placed ? seconds : seconds - FlightStart;
            float rise = placed ? 1f : flying ? math.smoothstep(0f, LiftSeconds, flight) : 0f;
            float lift = placed ? FlightLift : flying ? FlightLift * (1f - math.exp(-flight * RopeClimb / FlightLift)) : 0f;
            float2 drift = flying ? balloon.Drift.Offset(flight) : float2.zero;
            float3 offset = flying ? new float3(drift.x, 0f, drift.y) + rise * balloon.Sway.Offset(time) : float3.zero;
            // Unlike the original (height 0 throughout), the balloon keeps to the
            // terrain or the water surface under it, lifted while flying.
            offset.y += SurfaceHeight(origin.xz + offset.xz) - origin.y + lift;
            // The original's RollAngle turns the balloon about the world
            // vertical; seen from above its local axes turn from the original's
            // +X toward its -Z, which is Unity +Z: a negative Unity yaw.
            quaternion spin = quaternion.RotateY(flying ? -math.radians(balloon.Sway.Roll(time) - balloon.Sway.Roll(time - flight)) : 0f);
            // Flight adds its spin on top of the authored heading, which the
            // render parts already carry through the grounded pose.
            float4x4 grounded = new(pose.Rotation, origin);
            float4x4 airborne = new(math.mul(spin, pose.Rotation), origin + offset);
            float4x4 move = math.mul(airborne, math.inverse(grounded));
            foreach (BalloonPart part in balloon.Parts)
            {
                if (!EntityManager.Exists(part.Entity)) continue;
                if (part.RopeMaterial != null)
                {
                    part.RopeMaterial.SetFloat("_ObjectOpacity", RopeAlpha(seconds));
                }
                // The flight is baked into the vertices, in the part's space.
                float4x4 toWorld = EntityManager.GetComponentData<LocalToWorld>(part.Entity).Value;
                float4x4 bake = math.mul(math.inverse(toWorld), math.mul(move, toWorld));
                if (!part.Main) bake = math.mul(bake, float4x4.Scale(ropeScale));
                Bake(part.Mesh, part.Frames, part.Vertices, frame, bake, hidden: !part.Main && !ropes);
                EntityManager.SetComponentData(part.Entity, new RenderBounds { Value = part.Mesh.bounds.ToAABB() });
            }
        }

        private void Bake(Mesh mesh, NativeArray<float3>[] frames, NativeArray<float3> vertices, float frame,
            float4x4 matrix, bool hidden = false)
        {
            int first = (int)math.floor(frame);
            // Once-played clips hold their last frame.
            int second = first == timeline.Transform.y || first == timeline.Rope.y || first == timeline.Fly.y ? first : first + 1;
            new BakeVertices
            {
                A = frames[first], B = frames[second], Blend = frame - first, Bake = matrix,
                Hidden = hidden, Vertices = vertices
            }.Run();
            mesh.SetVertices(vertices);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

        private float SurfaceHeight(float2 position)
        {
            ref C3CombatTerrainBlob terrain = ref terrains.GetSingleton<C3CombatTerrain>().Blob.Value;
            return Ground(ref terrain, water is { HasWater: true } ? water.ReflectionHeight : float.MinValue, position);
        }

        // Where a balloon stands: on the terrain, or on the water surface
        // where that is higher (float.MinValue without water).
        public static float Ground(ref C3CombatTerrainBlob terrain, float waterSurface, float2 position) =>
            math.max(C3ConstructionPlacement.TerrainHeight(ref terrain, position), waterSurface);

        // A balloon's random sway and spin, drawn once per balloon from its
        // entity id so every client agrees.
        public readonly struct Sway
        {
            private readonly float offset;
            private readonly float3 amplitude;
            // 0 none, 1 sine, 2 cosine per axis.
            private readonly int3 kind;
            // RollAngle, degrees a second.
            private readonly float roll;

            private Sway(float offset, float3 amplitude, int3 kind, float roll)
            {
                this.offset = offset;
                this.amplitude = amplitude;
                this.kind = kind;
                this.roll = roll;
            }

            public static Sway For(ulong entityId)
            {
                // The original's local amplitude expression and weighted wave
                // choices.
                var random = new Unity.Mathematics.Random((uint)(entityId * 2654435761UL % uint.MaxValue) | 1u);
                float3 amplitude = 0.3f + (0.5f - random.NextFloat3()) * 0.2f;
                int3 slot = (int3)math.floor(random.NextFloat3() * 5f);
                // ['wscNone', 'wscSin', 'wscSin', 'wscCos', 'wscCos'].
                int3 kind = math.select(math.select(new int3(2), new int3(1), slot <= 2), int3.zero, slot == 0);
                float offset = random.NextFloat();
                return new Sway(offset, amplitude, kind, (0.5f - random.NextFloat()) * 10f);
            }

            // The spin in degrees at a time (OffsetTime + t) * RollAngle,
            // wrapped to a turn.
            public float Roll(float seconds) => (offset + seconds) * roll % 360f;

            public float3 Offset(float seconds)
            {
                float3 phase = SwayRates * (offset + seconds);
                float3 wave = math.select(math.select(math.cos(phase), math.sin(phase), kind == 1), float3.zero, kind == 0);
                return amplitude * wave;
            }
        }

        // A balloon's drift: it keeps a velocity; each step either axis may
        // take a new random push, held until the next; friction damps the
        // velocity; near the map edge a push stronger than any random one
        // turns it back inward. The steps follow the time since take-off and
        // draw from the entity id and the step alone, so every client and
        // every replay sees the same drift at the same tick.
        public sealed class Drift
        {
            private const float StepSeconds = 0.25f;
            // A new push per axis every 8 s on average.
            private const float PushChance = StepSeconds / 8f;
            // Units a second squared, and per second: the balloon settles at
            // 0.75 to 1.5 units a second per axis (the original circles at 0.9).
            private const float MinPush = 0.15f;
            private const float MaxPush = 0.3f;
            private const float Friction = 0.2f;
            private const float EdgeMargin = 30f;
            private const float EdgePush = 0.6f;

            private readonly ulong id;
            private float2 launch;
            private readonly float2 edge;
            private State state;

            // edge: the map's half extent, the map centred on the origin.
            public Drift(ulong id, float2 launch, float2 edge)
            {
                this.id = id;
                this.launch = launch;
                this.edge = edge;
                state = new State { Position = launch };
            }

            public float2 Launch => launch;

            // The editor moves the launch point and its accumulated flight
            // together. Replaying the past at the new point would change
            // how the map edge had pushed the balloon before the drag.
            internal void Rebase(float2 position)
            {
                state.Position += position - launch;
                launch = position;
            }

            // The offset from the launch point this long after take-off. It
            // steps on from the last call, or over again from take-off when
            // the time goes back (a replay seek).
            public float2 Offset(float seconds)
            {
                float steps = math.max(0f, seconds) / StepSeconds;
                int target = (int)math.floor(steps);
                if (target < state.Step) state = new State { Position = launch };
                while (state.Step < target) Advance(ref state);
                State next = state;
                Advance(ref next);
                return math.lerp(state.Position, next.Position, steps - target) - launch;
            }

            private void Advance(ref State drift)
            {
                var random = new Unity.Mathematics.Random(
                    math.hash(new uint3((uint)id, (uint)(id >> 32), (uint)drift.Step)) | 1u);
                // It takes off with a push.
                bool2 change = drift.Step == 0 | random.NextFloat2() < PushChance;
                float2 push = math.lerp(MinPush, MaxPush, random.NextFloat2()) *
                    math.select(-1f, 1f, random.NextFloat2() < 0.5f);
                drift.Push = math.select(drift.Push, push, change);
                float2 inward = math.select(0f, EdgePush, drift.Position < EdgeMargin - edge) -
                    math.select(0f, EdgePush, drift.Position > edge - EdgeMargin);
                drift.Velocity += (drift.Push + inward - Friction * drift.Velocity) * StepSeconds;
                drift.Position += drift.Velocity * StepSeconds;
                drift.Step++;
            }

            private struct State
            {
                public int Step;
                public float2 Position;
                public float2 Velocity;
                public float2 Push;
            }
        }

        private sealed class Balloon
        {
            public readonly List<BalloonPart> Parts = new();

            public Balloon(Sway sway, Drift drift)
            {
                Sway = sway;
                Drift = drift;
            }

            public Sway Sway { get; }
            public Drift Drift { get; set; }

            public void Dispose(EntitiesGraphicsSystem? graphics)
            {
                foreach (BalloonPart part in Parts)
                {
                    graphics?.UnregisterMesh(part.MeshId);
                    if (part.RopeMaterial != null)
                    {
                        graphics?.UnregisterMaterial(part.MaterialId);
                        C3GeneratedObject.Destroy(part.RopeMaterial);
                    }
                    C3GeneratedObject.Destroy(part.Mesh);
                    part.Vertices.Dispose();
                }
                Parts.Clear();
            }
        }

        [BurstCompile]
        private struct BakeVertices : IJob
        {
            [ReadOnly] public NativeArray<float3> A;
            [ReadOnly] public NativeArray<float3> B;
            public float Blend;
            public float4x4 Bake;
            public bool Hidden;
            public NativeArray<float3> Vertices;

            public void Execute()
            {
                for (int index = 0; index < Vertices.Length; index++)
                    Vertices[index] = Hidden ? float3.zero : math.transform(Bake, math.lerp(A[index], B[index], Blend));
            }
        }

        private sealed class BalloonPart
        {
            public BalloonPart(Entity entity, Mesh mesh, BatchMeshID meshId, NativeArray<float3>[] frames, bool main,
                Material? ropeMaterial, BatchMaterialID materialId)
            {
                Entity = entity;
                Mesh = mesh;
                MeshId = meshId;
                Frames = frames;
                Main = main;
                Vertices = new NativeArray<float3>(frames[0].Length, Allocator.Persistent);
                RopeMaterial = ropeMaterial;
                MaterialId = materialId;
            }

            public Entity Entity { get; }
            public Mesh Mesh { get; }
            public BatchMeshID MeshId { get; }
            public NativeArray<float3>[] Frames { get; }
            public bool Main { get; }
            public NativeArray<float3> Vertices { get; }
            public Material? RopeMaterial { get; }
            public BatchMaterialID MaterialId { get; }
        }
    }
}
