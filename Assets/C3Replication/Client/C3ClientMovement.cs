// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    // A walking unit's replica evaluates the server's movement keys with the
    // server's own step.
    internal static class C3ClientMovement
    {
        // What a walking replica carries; its spawn creates it with them.
        [C3Runtime.C3ProcessShared("immutable component type set")]
        internal static readonly ComponentType[] Walker =
        {
            typeof(C3UnitLocomotion), typeof(C3MovementKeyElement), typeof(C3MovementPathPoint),
            typeof(C3MovementSample), typeof(C3MovementSamplingActive), typeof(C3MicroCollisionOffset)
        };

        // A walker's spawn, on a replica that already carries Walker.
        public static void Begin(
            EntityManager entityManager,
            Entity entity,
            C3ReplicatedUnitMovement movement)
        {
            entityManager.SetComponentData(entity, movement.Locomotion);
            AddKey(entityManager, entity, movement.Key, movement.Path);
        }

        internal static void SurfacePatched(EntityManager entities)
        {
            using EntityQuery ships = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3UnitNavigationTraversal>()
                .WithPresentRW<C3MovementSamplingActive>()
                .Build(entities);
            using NativeArray<Entity> candidates = ships.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in candidates)
                if (entities.GetComponentData<C3UnitNavigationTraversal>(entity).Kind == C3NavigationTraversalKind.Water)
                    entities.SetComponentEnabled<C3MovementSamplingActive>(entity, true);
        }

        // Keys arrive in tick order; one at a tick already held replaces it
        // and goes on from what the replaced key held: a joiner gets its
        // catch-up key and that tick's correction together, and the key
        // before them may hold an older path.
        // False for a key past the path it walks.
        public static bool AddKey(
            EntityManager entityManager,
            Entity entity,
            C3MovementKey key,
            IReadOnlyList<float2> path) => AddKey(entityManager, entity, key, path, out _);

        // added: the key went into the buffer rather than being older than
        // what it holds.
        public static bool AddKey(
            EntityManager entityManager,
            Entity entity,
            C3MovementKey key,
            IReadOnlyList<float2> path,
            out bool added)
        {
            var points = new NativeArray<float2>(path.Count, Allocator.Temp);
            for (int index = 0; index < path.Count; index++) points[index] = path[index];
            var walker = new ManagedWalker { Entities = entityManager, Entity = entity };
            if (!AddKey(ref walker, entityManager.GetBuffer<C3MovementKeyElement>(entity),
                    entityManager.GetBuffer<C3MovementPathPoint>(entity), key, points, out added))
                return false;
            if (added) entityManager.SetComponentEnabled<C3MovementSamplingActive>(entity, true);
            return true;
        }

        // What a key may take from its walker when it holds no earlier key.
        internal interface IWalker
        {
            C3UnitLocomotion Locomotion { get; }
            float Height { get; }
        }

        private struct ManagedWalker : IWalker
        {
            public EntityManager Entities;
            public Entity Entity;
            public C3UnitLocomotion Locomotion => Entities.GetComponentData<C3UnitLocomotion>(Entity);
            public float Height => Entities.GetComponentData<LocalTransform>(Entity).Position.y;
        }

        // added: the key went into the buffer, so the walker samples again.
        internal static bool AddKey<TWalker>(
            ref TWalker walker,
            DynamicBuffer<C3MovementKeyElement> keys,
            DynamicBuffer<C3MovementPathPoint> points,
            C3MovementKey key,
            NativeArray<float2> path,
            out bool added)
            where TWalker : struct, IWalker
        {
            added = false;
            bool hadKey = keys.Length != 0;
            if (!hadKey && !key.Has(C3MovementKeyFlags.NewPath) ||
                hadKey && keys[^1].Key.Tick > key.Tick)
            {
                return true;
            }

            C3MovementKeyElement previous = hadKey ? keys[^1] : default;
            if (key.State.Cursor > (key.Has(C3MovementKeyFlags.NewPath) ? path.Length : previous.PathCount))
            {
                return false;
            }

            if (hadKey && previous.Key.Tick == key.Tick)
            {
                keys.RemoveAt(keys.Length - 1);
            }

            C3MovementKeyElement element = new() { Key = key };
            if (!key.Has(C3MovementKeyFlags.Speeds))
            {
                if (hadKey)
                {
                    element.Key.MoveSpeed = previous.Key.MoveSpeed;
                    element.Key.TurnSpeedRadians = previous.Key.TurnSpeedRadians;
                }
                else
                {
                    C3UnitLocomotion initial = walker.Locomotion;
                    element.Key.MoveSpeed = initial.MoveSpeed;
                    element.Key.TurnSpeedRadians = initial.TurnSpeedRadians;
                }
            }
            if (key.Has(C3MovementKeyFlags.NewPath))
            {
                element.PathStart = points.Length;
                element.PathCount = path.Length;
                for (int index = 0; index < path.Length; index++)
                    points.Add(new C3MovementPathPoint { Position = path[index] });
            }
            else
            {
                element.PathStart = previous.PathStart;
                element.PathCount = previous.PathCount;
                element.Key.TargetDirection = previous.Key.TargetDirection;
                element.Key.Flags |= previous.Key.Flags &
                    (C3MovementKeyFlags.SquadCell | C3MovementKeyFlags.NoTargetDirection);
            }

            if (!key.Has(C3MovementKeyFlags.Exact))
            {
                element.Key.State.Position.y = hadKey
                    ? previous.Key.State.Position.y
                    : walker.Height;
            }

            keys.Add(element);
            added = true;
            return true;
        }
    }

    // The pose of each walking replica at the view tick: the state of its
    // current key evaluated to the tick before and after, interpolated. A
    // key switch keeps the old pose on screen and blends it away. A corpse
    // lies where it fell: its keys are evaluated no further than its death
    // tick, or a later key the server sent, so a stop key that comes late
    // or never cannot walk it on. A seek delivers its death before its walk
    // was ever sampled, and the walk is still evaluated up to the death.
    [BurstCompile]
    internal struct SampleMovementJob : IJobChunk
    {
        // Seconds for a switch offset to fall to 1/e.
        private const float BlendSeconds = 0.1f;
        // A correction up to SteadyCorrectionDistance drains at this speed, m/s.
        private const float CorrectionSpeed = 0.3f;
        private const float SteadyCorrectionDistance = 0.25f;
        // Farther than this a switch is a teleport and jumps.
        private const float BlendDistance = 3f;
        // A next key within this of the step is interpolated to in a tick.
        private const float StepDistance = 0.5f;
        // Keys are quantized to 1/256 m; the evaluation agrees with the
        // server's step within this.
        private const float StepTolerance = 0.01f;

        public double ViewTick;
        public float DeltaTime;
        public float FrameSeconds;
        public BlobAssetReference<C3NavigationMapBlob> NavigationMap;
        // A land unit stands where the server walks it: on the ground or a
        // bridge's walkway under it (C3ConstructionPlacement.GroundHeight).
        // Its keys carry the height of the last exact one only.
        public BlobAssetReference<C3CombatTerrainBlob> Ground;
        [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;
        [ReadOnly] public ComponentLookup<C3LifeState> Lives;
        [ReadOnly] public EntityTypeHandle Entities;
        public ComponentTypeHandle<C3MovementSample> Samples;
        public BufferTypeHandle<C3MovementKeyElement> Keys;
        public BufferTypeHandle<C3MovementPathPoint> Points;
        [ReadOnly] public ComponentTypeHandle<C3UnitLocomotion> Locomotions;
        public ComponentTypeHandle<C3NetworkPose> NetworkPoses;
        public ComponentTypeHandle<LocalTransform> Transforms;
        public ComponentTypeHandle<C3MovementSamplingActive> Active;
        public ComponentTypeHandle<C3PresentationTransformDirty> TransformDirty;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
            bool useEnabledMask, in v128 chunkEnabledMask)
        {
            NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
            NativeArray<C3MovementSample> samples = chunk.GetNativeArray(ref Samples);
            BufferAccessor<C3MovementKeyElement> keyBuffers = chunk.GetBufferAccessor(ref Keys);
            BufferAccessor<C3MovementPathPoint> pointBuffers = chunk.GetBufferAccessor(ref Points);
            NativeArray<C3UnitLocomotion> locomotions = chunk.GetNativeArray(ref Locomotions);
            NativeArray<C3NetworkPose> networkPoses = chunk.GetNativeArray(ref NetworkPoses);
            NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
            bool hasTransformDirty = chunk.Has(ref TransformDirty);
            var iterator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
            while (iterator.NextEntityIndex(out int index))
            {
                DynamicBuffer<C3MovementKeyElement> keys = keyBuffers[index];
                if (keys.Length == 0)
                {
                    continue;
                }

                Entity entity = entities[index];
                C3MovementSample sample = samples[index];
                DynamicBuffer<C3MovementPathPoint> points = pointBuffers[index];
                C3UnitLocomotion locomotion = locomotions[index];
                C3NetworkPose networkPose = networkPoses[index];

                C3NavigationTraversalKind kind = Traversals.TryGetComponent(entity, out C3UnitNavigationTraversal traversal)
                    ? traversal.Kind
                    : C3NavigationTraversalKind.Land;
                var terrain = new C3MovementTerrain
                {
                    Map = NavigationMap,
                    Profile = C3NavigationTraversalProfileResolver.Resolve(kind)
                };
                bool grounded = kind == C3NavigationTraversalKind.Land && Ground.IsCreated && NavigationMap.IsCreated;
                double viewTick = ViewTick;
                if (Lives.TryGetComponent(entity, out C3LifeState life) && !life.IsAlive)
                    viewTick = math.min(viewTick, math.max(life.DeathTick, keys[^1].Key.Tick));
                ulong tick = (ulong)math.max(0d, math.floor(viewTick));
                int selected = 0;
                for (int keyIndex = 1; keyIndex < keys.Length; keyIndex++)
                {
                    if (keys[keyIndex].Key.Tick <= tick) selected = keyIndex;
                }

                C3MovementKeyElement key = keys[selected];
                bool changedKey = !sample.Valid || sample.KeyTick != key.Key.Tick;
                bool blend = sample.Valid;
                float3 oldPosition = networkPose.Position;
                quaternion oldRotation = networkPose.Rotation;
                bool atKeyTick = changedKey && blend &&
                    ShownAt(sample, key.Key.Tick, keys, points, locomotion, terrain, ref oldPosition, ref oldRotation);
                if (changedKey)
                {
                    sample.KeyTick = key.Key.Tick;
                    sample.Tick = key.Key.Tick;
                    sample.Current = key.Key.State;
                    sample.Next = NextState(sample, keys, selected, points, locomotion, terrain);
                    sample.Valid = true;
                }

                while (sample.Tick + 1 <= tick)
                {
                    sample.Current = sample.Next;
                    sample.Tick++;
                    sample.Next = NextState(sample, keys, selected, points, locomotion, terrain);
                }

                if (changedKey)
                {
                    // A delayed key must first reach the presented tick. Blending
                    // from its initial tick adds that already-evaluated travel twice.
                    Pose(viewTick, sample, out float3 position, out quaternion rotation);
                    if (atKeyTick)
                    {
                        position = key.Key.State.Position;
                        rotation = key.Key.State.Rotation;
                    }
                    // The ground decides a land unit's height, so no key corrects it.
                    if (grounded) oldPosition.y = position.y;
                    bool smallCorrection = blend && math.distance(oldPosition, position) < BlendDistance;
                    sample.Offset = smallCorrection ? oldPosition - position : float3.zero;
                    sample.RotationOffset = smallCorrection
                        ? math.mul(oldRotation, math.inverse(rotation)) : quaternion.identity;
                }

                float decay = math.exp(-FrameSeconds / BlendSeconds);
                // A small correction, a push the key did not foresee, drains at a
                // steady speed: decaying it moves fastest at once, a visible lurch
                // in a walk. A larger one still decays.
                float offset = math.length(sample.Offset);
                float drained = offset <= SteadyCorrectionDistance
                    ? CorrectionSpeed * FrameSeconds
                    : offset * (1f - decay);
                sample.Offset = offset <= drained ? float3.zero : sample.Offset * (1f - drained / offset);
                sample.RotationOffset = math.slerp(quaternion.identity, sample.RotationOffset, decay);
                if (math.lengthsq(sample.Offset) < 0.000001f) sample.Offset = float3.zero;
                if (math.abs(sample.RotationOffset.value.w) > 0.9999999f) sample.RotationOffset = quaternion.identity;
                Pose(viewTick, sample, out float3 sampled, out quaternion sampledRotation);
                float3 shown = sampled + sample.Offset;
                if (grounded) shown.y = C3ConstructionPlacement.GroundHeight(ref Ground.Value, ref NavigationMap.Value, shown.xz);
                // At a seam the correction blend can leave the hull on the old side of its key.
                if (kind == C3NavigationTraversalKind.Water && Ground.IsCreated)
                    shown.y = Ground.Value.ShipHeight(sampled.xz);
                quaternion shownRotation = math.normalize(math.mul(sample.RotationOffset, sampledRotation));
                if (math.any(networkPose.Position != shown) || math.any(networkPose.Rotation.value != shownRotation.value))
                {
                    networkPose.Position = shown;
                    networkPose.Rotation = shownRotation;
                    networkPoses[index] = networkPose;
                    LocalTransform transform = transforms[index];
                    transform.Position = shown;
                    transform.Rotation = shownRotation;
                    transforms[index] = transform;
                    if (hasTransformDirty) chunk.SetComponentEnabled(ref TransformDirty, index, true);
                }

                samples[index] = sample;

                // A replica at rest on its last key, a tick past it, samples the
                // same pose each frame until a new key wakes it. sample.Tick has
                // just been brought to the view's tick, so it cannot be that test.
                // A corpse held at its death rests as well.
                Prune(keys, points, selected);
                if (keys.Length == 1 && math.all(sample.Offset == 0f) && sample.RotationOffset.Equals(quaternion.identity) &&
                    (viewTick < ViewTick ||
                     !sample.Current.Moving && !sample.Next.Moving && ViewTick >= sample.KeyTick + 1))
                {
                    chunk.SetComponentEnabled(ref Active, index, false);
                }
            }
        }

        // What the old key shows at the new key's tick, its blend included:
        // the new key differs from it only by what the server corrected.
        // The pose of the previous frame lags by a frame of travel, which
        // would blend on as a correction: a replica creeping on past its stop,
        // or lagging and catching up as it starts. False for a key the old
        // sample has already passed, or one that replaced it.
        private bool ShownAt(
            C3MovementSample old,
            ulong tick,
            DynamicBuffer<C3MovementKeyElement> keys,
            DynamicBuffer<C3MovementPathPoint> points,
            in C3UnitLocomotion locomotion,
            in C3MovementTerrain terrain,
            ref float3 position,
            ref quaternion rotation)
        {
            int index = -1;
            for (int candidate = 0; candidate < keys.Length; candidate++)
            {
                if (keys[candidate].Key.Tick == old.KeyTick) index = candidate;
            }

            if (index < 0 || old.Tick > tick)
            {
                return false;
            }

            // A standing key still steps into the next one it reaches: a turn
            // in place arrives as standing keys, and the view was already
            // turning toward the next one.
            while (old.Tick < tick && (old.Current.Moving || old.Next.Moving ||
                       !old.Current.Rotation.Equals(old.Next.Rotation) ||
                       math.any(old.Current.Position != old.Next.Position)))
            {
                old.Current = old.Next;
                old.Tick++;
                old.Next = NextState(old, keys, index, points, locomotion, terrain);
            }

            position = old.Current.Position + old.Offset;
            rotation = math.normalize(math.mul(old.RotationOffset, old.Current.Rotation));
            return true;
        }

        // The state a tick after the sample's: one step of the current key,
        // or the next key if it starts there near that step. A next key
        // farther away (a correction held back off the view) is blended in
        // when it becomes current rather than crossed in one tick.
        private C3MovementState NextState(
            in C3MovementSample sample,
            DynamicBuffer<C3MovementKeyElement> keys,
            int selected,
            DynamicBuffer<C3MovementPathPoint> points,
            in C3UnitLocomotion locomotion,
            in C3MovementTerrain terrain)
        {
            C3MovementKeyElement key = keys[selected];
            C3MovementState next = sample.Current;
            C3UnitLocomotion effective = locomotion;
            effective.MoveSpeed = key.Key.MoveSpeed;
            effective.TurnSpeedRadians = key.Key.TurnSpeedRadians;
            var path = new ReplicaPath { Points = points, Start = key.PathStart, Count = key.PathCount };
            C3MovementEvaluation.Advance(ref next, ref path, key.Key, effective, terrain, DeltaTime);
            // A key on this step, or a stop within it, is reached in its tick.
            // A correction (pushes the key did not foresee) would cross in one
            // tick as a lurch; it blends away when its key becomes current.
            if (selected + 1 < keys.Length && keys[selected + 1].Key.Tick == sample.Tick + 1 &&
                math.distance(next.Position, keys[selected + 1].Key.State.Position) <=
                math.min(StepDistance, effective.MoveSpeed * DeltaTime + StepTolerance))
            {
                return keys[selected + 1].Key.State;
            }

            // A turn in place arrives as standing keys a few ticks apart; turn
            // toward the next one evenly instead of holding and then jumping.
            if (!sample.Current.Moving && selected + 1 < keys.Length)
            {
                C3MovementState target = keys[selected + 1].Key.State;
                ulong gap = keys[selected + 1].Key.Tick - sample.Tick;
                if (!target.Moving && gap > 1 && math.distance(next.Position, target.Position) <= StepTolerance)
                {
                    quaternion rotation = math.dot(next.Rotation.value, target.Rotation.value) < 0f
                        ? new quaternion(-target.Rotation.value)
                        : target.Rotation;
                    next.Rotation = math.normalize(math.slerp(next.Rotation, rotation, 1f / gap));
                }
            }

            return next;
        }

        private static void Pose(double viewTick, in C3MovementSample sample, out float3 position,
            out quaternion rotation)
        {
            float alpha = (float)math.clamp(viewTick - sample.Tick, 0d, 1d);
            position = math.lerp(sample.Current.Position, sample.Next.Position, alpha);
            quaternion next = math.dot(sample.Current.Rotation.value, sample.Next.Rotation.value) < 0f
                ? new quaternion(-sample.Next.Rotation.value)
                : sample.Next.Rotation;
            rotation = math.slerp(sample.Current.Rotation, next, alpha);
        }

        // Keys before the current one are done; their unshared waypoints go.
        private static void Prune(
            DynamicBuffer<C3MovementKeyElement> keys,
            DynamicBuffer<C3MovementPathPoint> points,
            int selected)
        {
            if (selected == 0)
            {
                return;
            }

            keys.RemoveRange(0, selected);
            int first = int.MaxValue;
            foreach (C3MovementKeyElement key in keys) first = math.min(first, key.PathStart);
            if (first == 0 || first == int.MaxValue)
            {
                return;
            }

            points.RemoveRange(0, first);
            for (int index = 0; index < keys.Length; index++)
            {
                C3MovementKeyElement key = keys[index];
                key.PathStart -= first;
                keys[index] = key;
            }
        }

        private struct ReplicaPath : IC3UnitPath
        {
            public DynamicBuffer<C3MovementPathPoint> Points;
            public int Start;
            public int Count;

            public int Length => Count;

            public float2 Waypoint(int index) => Points[Start + index].Position;

            public void SkipVisible(float2 position, ref int cursor)
            {
            }
        }
    }

}
