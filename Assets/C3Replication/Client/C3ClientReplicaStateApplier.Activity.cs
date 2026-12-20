// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Replication
{
    internal sealed partial class C3ClientReplicaStateApplier
    {
        private static readonly ProfilerMarker ActivityBatchMarker =
            new("C3.ClientReplication.Apply.ActivityBatch");
        private NativeList<ActivityRecord> pendingActivity = new(256, Allocator.Persistent);
        private NativeList<int> activityFallback = new(16, Allocator.Persistent);
        private NativeParallelHashSet<Entity> activityFallbackEntities = new(16, Allocator.Persistent);

        private struct ActivityRecord
        {
            public Entity Entity;
            public C3ReplicatedUnitActivityStep Value;
        }

        // An order changes every unit's activity at once. A run of activity
        // records is applied in one Burst pass, as combat records are;
        // records that add components, end a production exit or touch a unit
        // that already fell back keep the managed path, in their order.
        public bool TryQueueActivity(C3ReplicaStateRecord record)
        {
            if (record.Activity.ProductionExitCompleted != 0) return false;
            pendingActivity.Add(new ActivityRecord
            {
                Entity = RequireEntity(record.EntityId),
                Value = record.Activity
            });
            return true;
        }

        // Activity and combat records touch different components, so the two
        // runs apply in either order.
        public void FlushBatches(SystemBase system)
        {
            FlushActivities(system);
            FlushCombatStates(system);
        }

        private void FlushActivities(SystemBase system)
        {
            if (pendingActivity.Length == 0) return;
            using var profile = ActivityBatchMarker.Auto();
            entityManager.CompleteAllTrackedJobs();
            activityFallback.Clear();
            activityFallbackEntities.Clear();
            activityFallbackEntities.Capacity = System.Math.Max(activityFallbackEntities.Capacity, pendingActivity.Length);
            new ApplyActivitiesJob
            {
                Records = pendingActivity.AsArray(),
                Fallback = activityFallback,
                FallbackEntities = activityFallbackEntities,
                Steps = system.GetComponentLookup<C3ReplicatedUnitActivityStep>(),
                Histories = system.GetBufferLookup<C3UnitActivityHistoryElement>(),
                Sampling = system.GetComponentLookup<C3ActivitySamplingActive>(),
                Activities = system.GetComponentLookup<C3UnitActivity>(true)
            }.Run();
            foreach (int index in activityFallback)
            {
                gameplay.ApplyActivity(pendingActivity[index].Entity, pendingActivity[index].Value);
            }

            pendingActivity.Clear();
        }

        // C3ClientGameplayReplicaStateApplier.ApplyActivity for replicas that
        // already carry every activity component.
        [BurstCompile]
        private struct ApplyActivitiesJob : IJob
        {
            [ReadOnly] public NativeArray<ActivityRecord> Records;
            public NativeList<int> Fallback;
            public NativeParallelHashSet<Entity> FallbackEntities;
            public ComponentLookup<C3ReplicatedUnitActivityStep> Steps;
            public BufferLookup<C3UnitActivityHistoryElement> Histories;
            public ComponentLookup<C3ActivitySamplingActive> Sampling;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;

            public void Execute()
            {
                for (int index = 0; index < Records.Length; index++)
                {
                    Entity entity = Records[index].Entity;
                    C3ReplicatedUnitActivityStep value = Records[index].Value;
                    if (FallbackEntities.Contains(entity) || !Steps.HasComponent(entity) ||
                        !Histories.HasBuffer(entity) || !Sampling.HasComponent(entity) ||
                        !Activities.HasComponent(entity))
                    {
                        Fallback.Add(index);
                        FallbackEntities.Add(entity);
                        continue;
                    }

                    C3ReplicatedUnitActivityStep current = Steps[entity];
                    if (current.Revision.Value >= value.Revision.Value)
                    {
                        if (current.Revision.Value == value.Revision.Value &&
                            (current.Patrolling != value.Patrolling ||
                             math.any(current.PatrolOrigin != value.PatrolOrigin) ||
                             math.any(current.PatrolDestination != value.PatrolDestination)))
                        {
                            current.Patrolling = value.Patrolling;
                            current.PatrolOrigin = value.PatrolOrigin;
                            current.PatrolDestination = value.PatrolDestination;
                            Steps[entity] = current;
                            DynamicBuffer<C3UnitActivityHistoryElement> existing = Histories[entity];
                            for (int item = 0; item < existing.Length; item++)
                            {
                                if (existing[item].Value.Revision.Value != value.Revision.Value) continue;
                                C3UnitActivityHistoryElement element = existing[item];
                                element.Value.Patrolling = value.Patrolling;
                                element.Value.PatrolOrigin = value.PatrolOrigin;
                                element.Value.PatrolDestination = value.PatrolDestination;
                                existing[item] = element;
                            }
                        }

                        continue;
                    }

                    DynamicBuffer<C3UnitActivityHistoryElement> history = Histories[entity];
                    for (int item = history.Length - 1; item >= 0; item--)
                    {
                        if (history[item].Value.EffectiveTick >= value.EffectiveTick)
                        {
                            history.RemoveAt(item);
                        }
                    }

                    history.Add(new C3UnitActivityHistoryElement { Value = value });
                    Sampling.SetComponentEnabled(entity, true);
                    Steps[entity] = value;
                }
            }
        }
    }
}
