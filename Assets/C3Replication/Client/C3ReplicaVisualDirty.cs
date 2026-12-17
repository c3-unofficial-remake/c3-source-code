// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using Unity.Entities;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using C3World;

namespace C3Replication
{
    internal struct C3PresentationTransformDirty : IComponentData,
        IEnableableComponent
    {
    }

    internal struct C3AnimationStateDirty : IComponentData,
        IEnableableComponent
    {
    }

    internal struct C3SurfaceResourceVisualDirty : IComponentData,
        IEnableableComponent
    {
    }

    internal struct C3FieldVisualDirty : IComponentData,
        IEnableableComponent
    {
    }

    internal struct C3OwnerVisualDirty : IComponentData,
        IEnableableComponent
    {
    }

    internal struct C3PresentationDirtyQueue : IComponentData
    {
    }

    internal struct C3PresentationAnimationDirtyEntity : IBufferElementData
    {
        public Entity Value;
    }

    internal struct C3PresentationTransformDirtyEntity : IBufferElementData
    {
        public Entity Value;
    }

    // Finds a world's C3PresentationDirtyQueue entity for
    // C3PresentationDirtyQueueCommands. It never updates.
    [DisableAutoCreation]
    internal sealed partial class C3PresentationDirtyQueueLookupSystem : SystemBase
    {
        private EntityQuery queues;
        private EntityQuery dirtyTransforms;
        private NativeParallelHashSet<Entity> queuedTransforms;

        protected override void OnCreate()
        {
            queues = GetEntityQuery(ComponentType.ReadOnly<C3PresentationDirtyQueue>());
            dirtyTransforms = GetEntityQuery(ComponentType.ReadWrite<C3PresentationTransformDirty>());
            queuedTransforms = new NativeParallelHashSet<Entity>(64, Allocator.Persistent);
            Enabled = false;
        }

        protected override void OnDestroy()
        {
            queuedTransforms.Dispose();
        }

        internal bool TryGetQueue(out Entity queue) =>
            queues.TryGetSingletonEntity<C3PresentationDirtyQueue>(out queue);

        internal bool MarkTransformQueued(Entity entity) =>
            queuedTransforms.Add(entity);

        internal void ClearQueuedTransforms() =>
            queuedTransforms.Clear();

        internal void ClearAllTransformDirty()
        {
            queuedTransforms.Clear();
            if (dirtyTransforms.IsEmpty) return;
            new ClearTransformDirtyJob
            {
                Dirty = GetComponentTypeHandle<C3PresentationTransformDirty>()
            }.Run(dirtyTransforms);
        }

        protected override void OnUpdate()
        {
        }

        [BurstCompile]
        private struct ClearTransformDirtyJob : IJobChunk
        {
            public ComponentTypeHandle<C3PresentationTransformDirty> Dirty;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in Unity.Burst.Intrinsics.v128 chunkEnabledMask)
            {
                var iterator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (iterator.NextEntityIndex(out int index))
                    chunk.SetComponentEnabled(ref Dirty, index, false);
            }
        }
    }

    internal static class C3PresentationDirtyQueueCommands
    {
        public static void Clear(World world, EntityManager entityManager)
        {
            if (!world.IsCreated)
            {
                return;
            }

            C3PresentationDirtyQueueLookupSystem lookup =
                world.GetOrCreateSystemManaged<C3PresentationDirtyQueueLookupSystem>();
            if (lookup.TryGetQueue(out Entity queue))
            {
                DynamicBuffer<C3PresentationAnimationDirtyEntity> animations =
                    entityManager.GetBuffer<C3PresentationAnimationDirtyEntity>(
                        queue);
                foreach (C3PresentationAnimationDirtyEntity entry in animations)
                {
                    if (entityManager.Exists(entry.Value) &&
                        entityManager.HasComponent<C3AnimationStateDirty>(
                            entry.Value))
                    {
                        entityManager.SetComponentEnabled<C3AnimationStateDirty>(
                            entry.Value,
                            false);
                    }
                }

                animations.Clear();
                entityManager.GetBuffer<C3PresentationTransformDirtyEntity>(queue)
                    .Clear();
            }

            entityManager.CompleteDependencyBeforeRW<C3PresentationTransformDirty>();
            lookup.ClearAllTransformDirty();
        }

        public static void ClearQueuedTransforms(World world)
        {
            if (!world.IsCreated)
            {
                return;
            }

            world.GetOrCreateSystemManaged<C3PresentationDirtyQueueLookupSystem>()
                .ClearQueuedTransforms();
        }

        public static void EnqueueAnimation(
            World world,
            EntityManager entityManager,
            Entity entity)
        {
            if (!entityManager.Exists(entity) ||
                !entityManager.HasComponent<C3AnimationStateDirty>(entity) ||
                entityManager.IsComponentEnabled<C3AnimationStateDirty>(entity) ||
                !TryGetQueue(world, out Entity queue))
            {
                return;
            }

            entityManager.SetComponentEnabled<C3AnimationStateDirty>(
                entity,
                true);
            entityManager.GetBuffer<C3PresentationAnimationDirtyEntity>(queue)
                .Add(new C3PresentationAnimationDirtyEntity { Value = entity });
        }

        public static void EnqueueTransform(
            World world,
            EntityManager entityManager,
            Entity entity)
        {
            if (!entityManager.Exists(entity) ||
                !entityManager.HasComponent<C3PresentationTransformDirty>(
                    entity) ||
                !TryGetQueue(world, out Entity queue, out C3PresentationDirtyQueueLookupSystem lookup))
            {
                return;
            }

            entityManager.SetComponentEnabled<C3PresentationTransformDirty>(
                entity,
                true);
            if (!lookup.MarkTransformQueued(entity))
            {
                return;
            }

            entityManager.GetBuffer<C3PresentationTransformDirtyEntity>(queue)
                .Add(new C3PresentationTransformDirtyEntity { Value = entity });
        }

        // Freshly bound roots, their dirty markers disabled: one queue lookup
        // for the whole batch.
        public static void EnqueueBound(
            World world, EntityManager entityManager, NativeArray<Entity> roots, bool animations)
        {
            if (!TryGetQueue(world, out Entity queue, out C3PresentationDirtyQueueLookupSystem lookup)) return;
            DynamicBuffer<C3PresentationAnimationDirtyEntity> animationQueue =
                entityManager.GetBuffer<C3PresentationAnimationDirtyEntity>(queue);
            DynamicBuffer<C3PresentationTransformDirtyEntity> transformQueue =
                entityManager.GetBuffer<C3PresentationTransformDirtyEntity>(queue);
            foreach (Entity root in roots)
            {
                if (animations && !entityManager.IsComponentEnabled<C3AnimationStateDirty>(root))
                {
                    entityManager.SetComponentEnabled<C3AnimationStateDirty>(root, true);
                    animationQueue.Add(new C3PresentationAnimationDirtyEntity { Value = root });
                }

                if (!entityManager.IsComponentEnabled<C3PresentationTransformDirty>(root))
                {
                    entityManager.SetComponentEnabled<C3PresentationTransformDirty>(root, true);
                }

                if (lookup.MarkTransformQueued(root))
                {
                    transformQueue.Add(new C3PresentationTransformDirtyEntity { Value = root });
                }
            }
        }

        internal static bool TryGetQueue(World world, out Entity queue) =>
            TryGetQueue(world, out queue, out _);

        private static bool TryGetQueue(
            World world,
            out Entity queue,
            out C3PresentationDirtyQueueLookupSystem lookup)
        {
            queue = Entity.Null;
            lookup = null!;
            if (!world.IsCreated)
            {
                return false;
            }

            lookup = world.GetOrCreateSystemManaged<C3PresentationDirtyQueueLookupSystem>();
            return lookup.TryGetQueue(out queue);
        }
    }

    internal enum C3RenderedAnimationKind : byte
    {
        Idle,
        Moving,
        GatheringWood,
        GatheringStone,
        GatheringFood,
        WalkingWithWood,
        WalkingWithFood,
        WalkingWithStone,
        IdleWithWood,
        IdleWithFood,
        IdleWithStone,
        Attacking,
        Building,
        Dead
    }

    // Lookup form of C3AnimationStateDirtyCommands.Resolve for Burst jobs;
    // the caller passes the life and combat lookups it already holds.
    internal struct AnimationKindLookup
    {
        [ReadOnly] public ComponentLookup<C3CombatPresentationCue> Cues;
        [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
        [ReadOnly] public ComponentLookup<C3SurfaceWorkerCargo> Cargo;

        public C3RenderedAnimationKind Resolve(
            Entity entity,
            in ComponentLookup<C3LifeState> life,
            in ComponentLookup<C3CombatRuntime> runtime)
        {
            bool hasActivity = Activities.HasComponent(entity);
            return Resolve(entity, hasActivity, hasActivity ? Activities[entity].Kind : default,
                in Cues, in Cargo, in life, in runtime);
        }

        // For a caller that writes the activity itself.
        public static C3RenderedAnimationKind Resolve(
            Entity entity,
            bool hasActivity,
            C3UnitActivityKind activity,
            in ComponentLookup<C3CombatPresentationCue> cues,
            in ComponentLookup<C3SurfaceWorkerCargo> cargoes,
            in ComponentLookup<C3LifeState> life,
            in ComponentLookup<C3CombatRuntime> runtime)
        {
            if (cues.HasComponent(entity) && cues[entity].Kind == C3ReplicatedEventKind.Death)
                return C3RenderedAnimationKind.Dead;
            if (life.HasComponent(entity) && !life[entity].IsAlive)
                return C3RenderedAnimationKind.Dead;
            if (runtime.HasComponent(entity))
            {
                C3CombatRuntime combat = runtime[entity];
                if ((combat.Phase == C3CombatPhase.WindingUp &&
                     combat.ReleaseState == C3CombatReleaseState.Pending) ||
                    (combat.Phase == C3CombatPhase.Recovering &&
                     combat.ReleaseState is C3CombatReleaseState.Released or C3CombatReleaseState.Failed &&
                     hasActivity && activity == C3UnitActivityKind.Attacking))
                    return C3RenderedAnimationKind.Attacking;
            }

            if (!hasActivity) return C3RenderedAnimationKind.Idle;
            switch (activity)
            {
                case C3UnitActivityKind.GatheringWood: return C3RenderedAnimationKind.GatheringWood;
                case C3UnitActivityKind.GatheringStone: return C3RenderedAnimationKind.GatheringStone;
                case C3UnitActivityKind.GatheringFood: return C3RenderedAnimationKind.GatheringFood;
                case C3UnitActivityKind.Building: return C3RenderedAnimationKind.Building;
            }

            if (cargoes.HasComponent(entity) && cargoes.IsComponentEnabled(entity))
            {
                C3SurfaceWorkerCargo cargo = cargoes[entity];
                if (!cargo.IsEmpty)
                {
                    bool moving = activity is C3UnitActivityKind.Navigating or C3UnitActivityKind.LeavingInterior;
                    return cargo.Kind switch
                    {
                        C3ResourceKind.Food => moving ? C3RenderedAnimationKind.WalkingWithFood : C3RenderedAnimationKind.IdleWithFood,
                        C3ResourceKind.Wood => moving ? C3RenderedAnimationKind.WalkingWithWood : C3RenderedAnimationKind.IdleWithWood,
                        _ => moving ? C3RenderedAnimationKind.WalkingWithStone : C3RenderedAnimationKind.IdleWithStone
                    };
                }
            }

            return activity is C3UnitActivityKind.Navigating or C3UnitActivityKind.LeavingInterior
                ? C3RenderedAnimationKind.Moving
                : C3RenderedAnimationKind.Idle;
        }
    }

    internal static class C3AnimationStateDirtyCommands
    {
        public static C3RenderedAnimationKind Resolve(
            EntityManager entityManager,
            Entity entity)
        {
            if (entityManager.HasComponent<C3CombatPresentationCue>(entity) &&
                entityManager.GetComponentData<C3CombatPresentationCue>(entity)
                    .Kind == C3ReplicatedEventKind.Death)
            {
                return C3RenderedAnimationKind.Dead;
            }

            if (entityManager.HasComponent<C3LifeState>(entity) &&
                !entityManager.GetComponentData<C3LifeState>(entity).IsAlive)
            {
                return C3RenderedAnimationKind.Dead;
            }

            if (entityManager.HasComponent<C3CombatRuntime>(entity))
            {
                C3CombatRuntime combat = entityManager.GetComponentData<
                    C3CombatRuntime>(entity);
                if ((combat.Phase == C3CombatPhase.WindingUp &&
                     combat.ReleaseState == C3CombatReleaseState.Pending) ||
                    (combat.Phase == C3CombatPhase.Recovering &&
                     combat.ReleaseState is C3CombatReleaseState.Released or
                         C3CombatReleaseState.Failed &&
                     entityManager.HasComponent<C3UnitActivity>(entity) &&
                     entityManager.GetComponentData<C3UnitActivity>(entity).Kind ==
                         C3UnitActivityKind.Attacking))
                {
                    return C3RenderedAnimationKind.Attacking;
                }
            }

            if (entityManager.HasComponent<C3UnitActivity>(entity))
            {
                C3UnitActivity activity = entityManager.GetComponentData<
                    C3UnitActivity>(entity);
                // Work starts before the first cargo hit, and may use a
                // different resource than the last load the client received.
                switch (activity.Kind)
                {
                    case C3UnitActivityKind.GatheringWood:
                        return C3RenderedAnimationKind.GatheringWood;
                    case C3UnitActivityKind.GatheringStone:
                        return C3RenderedAnimationKind.GatheringStone;
                    case C3UnitActivityKind.GatheringFood:
                        return C3RenderedAnimationKind.GatheringFood;
                    case C3UnitActivityKind.Building:
                        return C3RenderedAnimationKind.Building;
                }

                if (entityManager.HasComponent<C3SurfaceWorkerCargo>(entity) &&
                    entityManager.IsComponentEnabled<C3SurfaceWorkerCargo>(
                        entity))
                {
                    C3SurfaceWorkerCargo cargo = entityManager.GetComponentData<
                        C3SurfaceWorkerCargo>(entity);
                    if (!cargo.IsEmpty)
                    {
                        bool moving = activity.Kind is C3UnitActivityKind.Navigating or
                            C3UnitActivityKind.LeavingInterior;
                        return cargo.Kind switch
                        {
                            C3ResourceKind.Food => moving
                                ? C3RenderedAnimationKind.WalkingWithFood
                                : C3RenderedAnimationKind.IdleWithFood,
                            C3ResourceKind.Wood => moving
                                ? C3RenderedAnimationKind.WalkingWithWood
                                : C3RenderedAnimationKind.IdleWithWood,
                            _ => moving
                                ? C3RenderedAnimationKind.WalkingWithStone
                                : C3RenderedAnimationKind.IdleWithStone
                        };
                    }
                }

                return activity.Kind switch
                    {
                        C3UnitActivityKind.Navigating or
                            C3UnitActivityKind.LeavingInterior =>
                            C3RenderedAnimationKind.Moving,
                        _ => C3RenderedAnimationKind.Idle
                    };
            }

            return C3RenderedAnimationKind.Idle;
        }

        public static void MarkIfChanged(
            World world,
            EntityManager entityManager,
            Entity entity,
            C3RenderedAnimationKind previous)
        {
            if (!entityManager.HasComponent<C3AnimationStateDirty>(entity) ||
                previous == Resolve(entityManager, entity))
            {
                return;
            }

            C3PresentationDirtyQueueCommands.EnqueueAnimation(
                world,
                entityManager,
                entity);
        }
    }
}
