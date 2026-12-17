// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    // Presentation displacement only; evaluated movement remains untouched.
    public struct C3MicroCollisionOffset : IComponentData
    {
        public float2 Value;
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ClientTemporalSamplingSystem))]
    public partial class C3ClientMicroCollisionSystem : SystemBase
    {
        private const int MaximumResponses = 12;
        private const int MaximumCells = 128;
        private const int MaximumOccupants = 64;
        private const float BlendSeconds = .1f;

        private EntityQuery units;
        // The inputs of a pass, filtered by change since the last update.
        private EntityQuery changedPoses;
        private EntityQuery changedBodies;
        private EntityQuery changedActivities;
        private EntityQuery changedLives;
        // The last pass moved no replica: separation has settled, and the
        // same inputs would move none again.
        private bool settled;
        private int settledOrderVersion;
        private C3CameraViewReport settledView;
        private EntityQuery camera;
        private NativeList<Body> bodies;
        private NativeArray<float> radii;
        private NativeList<float2> chunkRadii;
        private NativeList<byte> chunkMoved;
        private NativeParallelMultiHashMap<int3, int> cells;
        private JobHandle pendingHandle;
        private bool hasPendingResult;
        private float pendingDeltaTime;

        protected override void OnCreate()
        {
            units = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MovementSample, C3UnitCollisionBody, C3ReplicatedCollisionShape, C3NetworkPose, WorldEntityIdentity>()
                .WithAllRW<C3MicroCollisionOffset, LocalTransform>().Build(this);
            changedPoses = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MovementSample, C3NetworkPose, C3ReplicatedCollisionShape>().Build(this);
            changedPoses.SetChangedVersionFilter(new[]
            {
                ComponentType.ReadOnly<C3NetworkPose>(), ComponentType.ReadOnly<C3ReplicatedCollisionShape>()
            });
            changedBodies = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MovementSample, C3UnitCollisionBody>().Build(this);
            changedBodies.SetChangedVersionFilter(ComponentType.ReadOnly<C3UnitCollisionBody>());
            changedActivities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MovementSample, C3ReplicatedUnitActivityStep>().Build(this);
            changedActivities.SetChangedVersionFilter(ComponentType.ReadOnly<C3ReplicatedUnitActivityStep>());
            changedLives = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3MovementSample, C3LifeState>().Build(this);
            changedLives.SetChangedVersionFilter(ComponentType.ReadOnly<C3LifeState>());
            camera = GetEntityQuery(ComponentType.ReadOnly<C3CameraViewReport>());
            bodies = new NativeList<Body>(Allocator.Persistent);
            radii = new NativeArray<float>(2, Allocator.Persistent);
            chunkRadii = new NativeList<float2>(Allocator.Persistent);
            chunkMoved = new NativeList<byte>(Allocator.Persistent);
            cells = new NativeParallelMultiHashMap<int3, int>(1, Allocator.Persistent);
            RequireForUpdate(units);
        }

        protected override void OnDestroy()
        {
            pendingHandle.Complete();
            Dependency.Complete();
            bodies.Dispose();
            radii.Dispose();
            chunkRadii.Dispose();
            chunkMoved.Dispose();
            cells.Dispose();
        }

        protected override void OnUpdate()
        {
            if (hasPendingResult)
            {
                pendingHandle.Complete();
                bool anyMoved = false;
                for (int index = 0; index < chunkMoved.Length; index++)
                {
                    if (chunkMoved[index] != 0)
                    {
                        anyMoved = true;
                        break;
                    }
                }
                // A frame without time blends nothing: it neither settles
                // separation nor unsettles it.
                if (anyMoved) settled = false;
                else if (pendingDeltaTime > 0) settled = true;
                hasPendingResult = false;
            }

            bool hasCamera = !camera.IsEmptyIgnoreFilter;
            C3CameraViewReport view = hasCamera ? camera.GetSingleton<C3CameraViewReport>() : default;
            int orderVersion = units.GetCombinedComponentOrderVersion(includeEntityType: false);
            if (settled && orderVersion == settledOrderVersion && math.all(view.Center == settledView.Center) &&
                math.all(view.HalfExtents == settledView.HalfExtents) && view.HasCamera == settledView.HasCamera &&
                changedPoses.IsEmpty && changedBodies.IsEmpty && changedActivities.IsEmpty && changedLives.IsEmpty)
                return;
            int count = units.CalculateEntityCount();
            if (count == 0) return;
            int chunkCount = units.CalculateChunkCountWithoutFiltering();
            bodies.ResizeUninitialized(count);
            chunkRadii.ResizeUninitialized(chunkCount);
            chunkMoved.ResizeUninitialized(chunkCount);
            cells.Capacity = math.max(cells.Capacity, count);
            cells.Clear();
            NativeArray<int> baseIndices = units.CalculateBaseEntityIndexArrayAsync(
                Allocator.TempJob, Dependency, out JobHandle baseIndicesReady);
            Dependency = new GatherJob
            {
                BaseIndices = baseIndices,
                Bodies = bodies.AsArray(),
                ChunkRadii = chunkRadii.AsArray(),
                Poses = GetComponentTypeHandle<C3NetworkPose>(true),
                Collisions = GetComponentTypeHandle<C3UnitCollisionBody>(true),
                Shapes = GetComponentTypeHandle<C3ReplicatedCollisionShape>(true),
                Identities = GetComponentTypeHandle<WorldEntityIdentity>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Activities = GetComponentTypeHandle<C3ReplicatedUnitActivityStep>(true),
                HasCamera = hasCamera, Center = view.Center, HalfExtents = view.HalfExtents
            }.ScheduleParallel(units, baseIndicesReady);
            Dependency = new RadiusJob { ChunkRadii = chunkRadii.AsArray(), Radii = radii }.Schedule(Dependency);
            Dependency = new GridJob
            {
                Bodies = bodies.AsArray(), Radii = radii, Cells = cells.AsParallelWriter(),
                HasCamera = hasCamera, Center = view.Center, HalfExtents = view.HalfExtents
            }.Schedule(count, 64, Dependency);
            Dependency = new SeparateJob
            {
                Bodies = bodies.AsArray(), Radii = radii, Cells = cells,
                Blend = 1f - math.exp(-SystemAPI.Time.DeltaTime / BlendSeconds),
                ChunkMoved = chunkMoved.AsArray(),
                BaseIndices = baseIndices,
                Poses = GetComponentTypeHandle<C3NetworkPose>(true),
                ShownOffsets = GetComponentTypeHandle<C3MicroCollisionOffset>(true),
                ShownTransforms = GetComponentTypeHandle<LocalTransform>(true),
                Offsets = GetComponentTypeHandle<C3MicroCollisionOffset>(),
                Transforms = GetComponentTypeHandle<LocalTransform>(),
                TransformDirty = GetComponentTypeHandle<C3PresentationTransformDirty>()
            }.ScheduleParallel(units, Dependency);
            Dependency = baseIndices.Dispose(Dependency);
            pendingHandle = Dependency;
            pendingDeltaTime = SystemAPI.Time.DeltaTime;
            hasPendingResult = true;
            settledOrderVersion = orderVersion;
            settledView = view;
        }

        private static int Layer(float radius) => radius < .5f ? 0 : 1;
        private static float CellSize(int layer) => layer == 0 ? 1f : 8f;
        private static int2 Cell(float2 position, int layer) => (int2)math.floor(position / CellSize(layer));

        private struct Body
        {
            public LocalTransform Pose;
            public C3UnitCollisionBody Collision;
            public WorldEntityId Id;
            public bool Moving;
            public bool Visible;
        }

        [BurstCompile]
        private struct GatherJob : IJobChunk
        {
            [ReadOnly] public NativeArray<int> BaseIndices;
            [NativeDisableParallelForRestriction] public NativeArray<Body> Bodies;
            [NativeDisableParallelForRestriction] public NativeArray<float2> ChunkRadii;
            [ReadOnly] public ComponentTypeHandle<C3NetworkPose> Poses;
            [ReadOnly] public ComponentTypeHandle<C3UnitCollisionBody> Collisions;
            [ReadOnly] public ComponentTypeHandle<C3ReplicatedCollisionShape> Shapes;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3ReplicatedUnitActivityStep> Activities;
            public bool HasCamera;
            public float2 Center, HalfExtents;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                int first = BaseIndices[unfilteredChunkIndex];
                NativeArray<C3NetworkPose> poses = chunk.GetNativeArray(ref Poses);
                NativeArray<C3UnitCollisionBody> collisions = chunk.GetNativeArray(ref Collisions);
                NativeArray<C3ReplicatedCollisionShape> shapes = chunk.GetNativeArray(ref Shapes);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                bool hasLives = chunk.Has(ref Lives);
                NativeArray<C3LifeState> lives = hasLives ? chunk.GetNativeArray(ref Lives) : default;
                bool hasActivities = chunk.Has(ref Activities);
                NativeArray<C3ReplicatedUnitActivityStep> activities = hasActivities ? chunk.GetNativeArray(ref Activities) : default;
                float2 maxRadii = float2.zero;
                for (int index = 0; index < chunk.Count; index++)
                {
                    C3NetworkPose pose = poses[index];
                    C3UnitCollisionBody body = collisions[index];
                    body.Radius = shapes[index].Radius;
                    C3ReplicatedUnitActivityStep step = hasActivities ? activities[index] : default;
                    bool solid = (!hasLives || lives[index].IsAlive) &&
                        (!hasActivities || (step.HostEntityId == 0 && step.Kind != C3UnitActivityKind.Building));
                    bool moving = hasActivities && step.Kind == C3UnitActivityKind.Navigating;
                    if (hasActivities && (step.Moored != 0 || step.LadderOpen != 0)) body.Movable = 0;
                    if (!solid) body.Radius = 0;
                    if (body.Radius > 0)
                    {
                        if (Layer(body.Radius) == 0) maxRadii.x = math.max(maxRadii.x, body.Radius);
                        else maxRadii.y = math.max(maxRadii.y, body.Radius);
                    }
                    Bodies[first + index] = new Body
                    {
                        Pose = LocalTransform.FromPositionRotation(pose.Position, pose.Rotation),
                        Collision = body, Id = identities[index].Id, Moving = moving,
                        Visible = !HasCamera || math.all(math.abs(pose.Position.xz - Center) <= HalfExtents + body.Radius)
                    };
                }
                ChunkRadii[unfilteredChunkIndex] = maxRadii;
            }
        }

        [BurstCompile]
        private struct RadiusJob : IJob
        {
            [ReadOnly] public NativeArray<float2> ChunkRadii;
            public NativeArray<float> Radii;
            public void Execute()
            {
                float2 max = float2.zero;
                for (int index = 0; index < ChunkRadii.Length; index++)
                    max = math.max(max, ChunkRadii[index]);
                Radii[0] = max.x;
                Radii[1] = max.y;
            }
        }

        [BurstCompile]
        private struct GridJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Body> Bodies;
            [ReadOnly] public NativeArray<float> Radii;
            public NativeParallelMultiHashMap<int3, int>.ParallelWriter Cells;
            public bool HasCamera;
            public float2 Center, HalfExtents;
            public void Execute(int index)
            {
                Body body = Bodies[index];
                if (body.Collision.Radius <= 0 || HasCamera &&
                    math.any(math.abs(body.Pose.Position.xz - Center) > HalfExtents + body.Collision.Radius + math.cmax(new float2(Radii[0], Radii[1]))))
                    return;
                int layer = Layer(body.Collision.Radius);
                Cells.Add(new int3(layer, Cell(body.Pose.Position.xz, layer)), index);
            }
        }

        // Write access marks a chunk's transforms changed for every reader
        // downstream, so a chunk is written only where a replica moves.
        [BurstCompile]
        private struct SeparateJob : IJobChunk
        {
            [ReadOnly] public NativeArray<Body> Bodies;
            [ReadOnly] public NativeArray<float> Radii;
            [ReadOnly] public NativeParallelMultiHashMap<int3, int> Cells;
            public float Blend;
            [NativeDisableParallelForRestriction] public NativeArray<byte> ChunkMoved;
            [ReadOnly] public NativeArray<int> BaseIndices;
            [ReadOnly] public ComponentTypeHandle<C3NetworkPose> Poses;
            [ReadOnly, NativeDisableContainerSafetyRestriction] public ComponentTypeHandle<C3MicroCollisionOffset> ShownOffsets;
            [ReadOnly, NativeDisableContainerSafetyRestriction] public ComponentTypeHandle<LocalTransform> ShownTransforms;
            public ComponentTypeHandle<C3MicroCollisionOffset> Offsets;
            public ComponentTypeHandle<LocalTransform> Transforms;
            public ComponentTypeHandle<C3PresentationTransformDirty> TransformDirty;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                ChunkMoved[unfilteredChunkIndex] = 0;
                int first = BaseIndices[unfilteredChunkIndex];
                NativeArray<C3NetworkPose> poses = chunk.GetNativeArray(ref Poses);
                NativeArray<C3MicroCollisionOffset> shownOffsets = chunk.GetNativeArray(ref ShownOffsets);
                NativeArray<LocalTransform> shownTransforms = chunk.GetNativeArray(ref ShownTransforms);
                NativeArray<float2> nexts = new(chunk.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                bool moves = false;
                for (int index = 0; index < chunk.Count; index++)
                {
                    float2 next = Next(first + index, poses[index].Position, shownOffsets[index].Value);
                    nexts[index] = next;
                    moves |= math.any(next != shownOffsets[index].Value) ||
                        math.any(shownTransforms[index].Position != Shown(poses[index].Position, next));
                }

                if (!moves) return;
                bool hasTransformDirty = chunk.Has(ref TransformDirty);
                bool anyTransformChanged = false;
                NativeArray<C3MicroCollisionOffset> offsets = chunk.GetNativeArray(ref Offsets);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                for (int index = 0; index < chunk.Count; index++)
                {
                    offsets[index] = new C3MicroCollisionOffset { Value = nexts[index] };
                    float3 shown = Shown(poses[index].Position, nexts[index]);
                    LocalTransform transform = transforms[index];
                    if (math.all(transform.Position == shown)) continue;
                    transform.Position = shown;
                    transforms[index] = transform;
                    anyTransformChanged = true;
                    if (hasTransformDirty) chunk.SetComponentEnabled(ref TransformDirty, index, true);
                }

                if (anyTransformChanged) ChunkMoved[unfilteredChunkIndex] = 1;
            }

            private static float3 Shown(float3 position, float2 offset) => position + new float3(offset.x, 0, offset.y);

            private float2 Next(int index, float3 position, float2 offset)
            {
                Body body = Bodies[index];
                if (!body.Collision.CanMove) return float2.zero;
                float2 push = float2.zero;
                if (body.Visible && body.Collision.Radius > 0)
                {
                    int responses = 0;
                    for (int layer = 0; layer < 2 && responses < MaximumResponses; layer++)
                    {
                        if (Radii[layer] <= 0) continue;
                        float reach = body.Collision.Radius + Radii[layer];
                        int2 min = Cell(position.xz - reach, layer), max = Cell(position.xz + reach, layer);
                        int visitedCells = 0;
                        for (int x = min.x; x <= max.x && visitedCells < MaximumCells && responses < MaximumResponses; x++)
                        for (int y = min.y; y <= max.y && visitedCells < MaximumCells && responses < MaximumResponses; y++)
                        {
                            visitedCells++;
                            if (!Cells.TryGetFirstValue(new int3(layer, x, y), out int other, out var iterator)) continue;
                            int occupants = 0;
                            do
                            {
                                if (++occupants > MaximumOccupants) break;
                                if (other == index) continue;
                                Body neighbour = Bodies[other];
                                float contact = body.Collision.Radius + neighbour.Collision.Radius;
                                if (math.distancesq(position.xz, neighbour.Pose.Position.xz) >= contact * contact) continue;
                                push += C3UnitSeparation.Displacement(body.Pose, body.Collision, body.Id,
                                    neighbour.Pose, neighbour.Collision, neighbour.Id, body.Moving, neighbour.Moving);
                                responses++;
                            }
                            while (responses < MaximumResponses && Cells.TryGetNextValue(out other, ref iterator));
                        }
                    }
                    float limit = math.min(body.Collision.MaximumSeparationStep, C3MovementEvaluation.PositionTolerance);
                    float length = math.length(push);
                    if (length > limit && length > 0) push *= limit / length;
                }
                float2 next = body.Visible ? math.lerp(offset, push, Blend) : float2.zero;
                if (math.lengthsq(next) < .00000001f) next = float2.zero;
                return next;
            }
        }
    }
}
