// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Runtime.InteropServices;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Replication;
using C3Runtime;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // A soft dark blob on the ground under every living land unit, so feet,
    // hooves and wheels meet the ground (the contact shadows enhancement).
    // The sun's shadow map is too coarse for the few centimetres where a body
    // touches the ground, and the ambient occlusion pass sees too little of a
    // unit that is a few pixels tall at the default view.
    //
    // A blob per unit rather than a screen-space contact-shadow pass: its
    // cost follows the unit count (one draw of a few dozen vertices per unit
    // and no fragment work beyond the blob's own pixels), where a
    // screen-space pass marches the depth buffer at every pixel and finds
    // next to nothing under a high sun and a top-down camera.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    public partial class C3ContactShadowSystem : SystemBase
    {
        private const string ShaderResource = "C3ContactShadow";
        // Matches the shader's grid of quads under each blob.
        private const int VerticesPerShadow = 3 * 3 * 6;
        // How dark the middle of a blob is.
        private const float Strength = 0.65f;
        // The blob reaches a little past the body's bounds, as a soft
        // shadow spreads past what casts it.
        private const float Spread = 1.6f;
        // A blob under a thin body (a soldier seen side on) stays round
        // enough to read as a shadow.
        private const float MinimumHalfSide = 0.25f;
        // Higher than a ring's lift: the blob spans more of a slope, between
        // the ground's samples, and must stay over it there.
        private const float Lift = 0.15f;
        private static readonly int ShadowsId = Shader.PropertyToID("_C3ContactShadows");
        private static readonly int StrengthId = Shader.PropertyToID("_C3ContactShadowStrength");
        private static readonly int LiftId = Shader.PropertyToID("_C3DrapeLift");
        private static readonly ProfilerMarker UpdateMarker = new("C3.Presentation.ContactShadows");

        [StructLayout(LayoutKind.Sequential)]
        internal struct Shadow
        {
            public float4 Centre;
            // xy: the forward axis on the ground; zw: half length and width.
            public float4 Shape;
            // xy: the rise per metre along x and z of the walkway the unit
            // stands on; z: 1 when it stands on one rather than the ground.
            public float4 Walkway;
        }

        private C3Settings? settings;
        private bool enabled;
        private EntityQuery units;
        private NativeList<Shadow> shadows;
        // Each unit type's half length and width, from its first unit's
        // drawn bounds; the selection component is too large to read for
        // every unit every frame.
        private NativeParallelHashMap<int, float2> footprints;
        private NativeQueue<Entity> unmeasured;
        private GraphicsBuffer? buffer;
        private Material? material;

        // How many blobs the last frame drew, for proofs and tests.
        internal int Drawn { get; private set; }

        protected override void OnCreate()
        {
            units = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Selectable, C3NationUnitIndex, C3UnitNavigationTraversal, C3Health, LocalTransform>()
                .Build(this);
            shadows = new NativeList<Shadow>(Allocator.Persistent);
            footprints = new NativeParallelHashMap<int, float2>(64, Allocator.Persistent);
            unmeasured = new NativeQueue<Entity>(Allocator.Persistent);
        }

        internal void Configure(C3Settings settings)
        {
            if (this.settings != null) this.settings.Changed -= ApplySettings;
            this.settings = settings;
            settings.Changed += ApplySettings;
            ApplySettings();
        }

        private void ApplySettings() =>
            enabled = settings != null && settings.Current.Enhancement(C3Enhancements.ContactShadows);

        protected override void OnDestroy()
        {
            if (settings != null) settings.Changed -= ApplySettings;
            shadows.Dispose();
            footprints.Dispose();
            unmeasured.Dispose();
            buffer?.Release();
            buffer = null;
            if (material != null) C3GeneratedObject.Destroy(material);
        }

        protected override void OnUpdate()
        {
            Drawn = 0;
            if (!enabled || units.IsEmpty || !EnsureMaterial()) return;
            using (UpdateMarker.Auto())
            {
                int count = units.CalculateEntityCount();
                if (shadows.Capacity < count) shadows.Capacity = count;
                // A unit type seen for the first time is measured and the
                // units collected again, so it never misses a frame.
                if (!Collect()) Collect();
                if (shadows.Length == 0) return;

                if (buffer == null || buffer.count < shadows.Length)
                {
                    buffer?.Release();
                    buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured,
                        math.ceilpow2(math.max(shadows.Length, 1024)), Marshal.SizeOf<Shadow>());
                    material!.SetBuffer(ShadowsId, buffer);
                }
                buffer.SetData(shadows.AsArray(), 0, 0, shadows.Length);
                RenderParams parameters = new(material!)
                {
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = false,
                    lightProbeUsage = LightProbeUsage.Off,
                    worldBounds = new Bounds(Vector3.zero, Vector3.one * 100000f)
                };
                Graphics.RenderPrimitives(parameters, MeshTopology.Triangles, VerticesPerShadow, shadows.Length);
                Drawn = shadows.Length;
            }
        }

        // Whether every unit's type was measured.
        private bool Collect()
        {
            shadows.Clear();
            new CollectJob
            {
                Shadows = shadows.AsParallelWriter(),
                Footprints = footprints,
                Unmeasured = unmeasured.AsParallelWriter(),
                Entities = GetEntityTypeHandle(),
                Types = GetComponentTypeHandle<C3NationUnitIndex>(true),
                Traversals = GetComponentTypeHandle<C3UnitNavigationTraversal>(true),
                Health = GetComponentTypeHandle<C3Health>(true),
                Activities = GetComponentTypeHandle<C3UnitActivity>(true),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Bindings = GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true)
            }.ScheduleParallel(units, Dependency).Complete();
            if (unmeasured.IsEmpty()) return true;
            Measure();
            return false;
        }

        private void Measure()
        {
            while (unmeasured.TryDequeue(out Entity entity))
            {
                int type = EntityManager.GetComponentData<C3NationUnitIndex>(entity).BlobArrayIndex;
                if (footprints.ContainsKey(type)) continue;
                C3Selectable selectable = EntityManager.GetComponentData<C3Selectable>(entity);
                footprints.Add(type, selectable.Group == C3SelectionGroup.LandUnit && selectable.IsWall == 0
                    ? math.max(selectable.LocalBoundsExtents.zx * Spread, MinimumHalfSide)
                    : float2.zero);
            }
        }

        private bool EnsureMaterial()
        {
            if (material != null) return true;
            Shader shader = Resources.Load<Shader>(ShaderResource);
            if (shader == null) return false;
            material = C3GeneratedObject.Mark(new Material(shader) { name = "C3 Contact Shadow" });
            material.SetFloat(StrengthId, Strength);
            material.SetFloat(LiftId, Lift);
            return true;
        }

        [BurstCompile]
        private struct CollectJob : IJobChunk
        {
            public NativeList<Shadow>.ParallelWriter Shadows;
            [ReadOnly] public NativeParallelHashMap<int, float2> Footprints;
            public NativeQueue<Entity>.ParallelWriter Unmeasured;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Types;
            [ReadOnly] public ComponentTypeHandle<C3UnitNavigationTraversal> Traversals;
            [ReadOnly] public ComponentTypeHandle<C3Health> Health;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3EntitiesGraphicsBinding> Bindings;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<C3NationUnitIndex> types = chunk.GetNativeArray(ref Types);
                NativeArray<C3UnitNavigationTraversal> traversals = chunk.GetNativeArray(ref Traversals);
                NativeArray<C3Health> health = chunk.GetNativeArray(ref Health);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                NativeArray<C3EntitiesGraphicsBinding> bindings = chunk.GetNativeArray(ref Bindings);
                // One reservation per chunk: an atomic add per unit contends
                // across workers.
                var collected = new NativeArray<Shadow>(chunk.Count, Allocator.Temp,
                    NativeArrayOptions.UninitializedMemory);
                int count = 0;
                for (int index = 0; index < chunk.Count; index++)
                {
                    // Ships float, buildings and walls stand on their own
                    // footprints (a zero footprint), the dead lie flat and a
                    // unit inside a mine or aboard a ferry is not drawn.
                    if (traversals[index].Kind != C3NavigationTraversalKind.Land ||
                        health[index].CurrentHitPoints <= 0 ||
                        activities.IsCreated && activities[index].Kind == C3UnitActivityKind.Interior)
                        continue;
                    if (!Footprints.TryGetValue(types[index].BlobArrayIndex, out float2 footprint))
                    {
                        Unmeasured.Enqueue(chunk.GetNativeArray(Entities)[index]);
                        continue;
                    }
                    if (footprint.x == 0) continue;

                    LocalTransform pose = bindings.IsCreated
                        ? bindings[index].GroundedTransform(transforms[index])
                        : transforms[index];
                    // The body's footprint on its own axes. Its bounds' centre
                    // is no guide: a rider's arms and weapons pull it off the
                    // horse, while hooves, feet and wheels stand round the
                    // unit's own position.
                    float3 forward3 = math.rotate(pose.Rotation, new float3(0, 0, 1));
                    float2 forward = math.normalizesafe(forward3.xz, new float2(0, 1));
                    float2 slope = bindings.IsCreated ? bindings[index].VisualGroundSlope : default;
                    float2 half = footprint * pose.Scale;
                    collected[count++] = new Shadow
                    {
                        Centre = new float4(pose.Position, 0),
                        Shape = new float4(forward, half),
                        Walkway = new float4(slope, math.any(slope != 0) ? 1 : 0, 0)
                    };
                }
                if (count > 0)
                    unsafe
                    {
                        Shadows.AddRangeNoResize(collected.GetUnsafeReadOnlyPtr(), count);
                    }
            }
        }
    }
}
