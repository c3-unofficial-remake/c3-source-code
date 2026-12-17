// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Jobs;
using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    internal static class C3ActivityState
    {
        // Each unit's requests, activity and replication mark are its own.
        internal static JobHandle Schedule(
            EntityManager entityManager,
            EntityQuery requesters,
            ulong tick,
            JobHandle dependency)
        {
            return new ApplyRequestsJob
            {
                Requests = entityManager.GetBufferTypeHandle<C3ActivityRequest>(false),
                Activities = entityManager.GetComponentTypeHandle<C3UnitActivity>(false),
                Interiors = entityManager.GetComponentTypeHandle<C3Interior>(true),
                Replication = entityManager.GetComponentTypeHandle<C3ActivityReplication>(false),
                CollisionDirty = entityManager.GetComponentTypeHandle<C3UnitCollisionDirty>(false),
                Tick = tick
            }.ScheduleParallel(requesters, dependency);
        }

        [BurstCompile]
        private struct ApplyRequestsJob : IJobChunk
        {
            public BufferTypeHandle<C3ActivityRequest> Requests;
            public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public ComponentTypeHandle<C3Interior> Interiors;
            public ComponentTypeHandle<C3ActivityReplication> Replication;
            public ComponentTypeHandle<C3UnitCollisionDirty> CollisionDirty;
            public ulong Tick;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var requests = chunk.GetBufferAccessorRW(ref Requests);
                var activities = chunk.GetNativeArray(ref Activities);
                bool interior = chunk.Has(ref Interiors);
                bool replicated = chunk.Has(ref Replication);
                bool collides = chunk.Has(ref CollisionDirty);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    var pending = requests[index];
                    if (pending.Length == 0) continue;
                    C3UnitActivityKind kind = interior
                        ? C3UnitActivityKind.Interior
                        : pending[pending.Length - 1].Kind;
                    pending.Clear();
                    if (activities[index].Kind == kind) continue;
                    // A finished builder regains its collision where it stands;
                    // anyone who walked into its spot is separated from there.
                    if (activities[index].Kind == C3UnitActivityKind.Building && collides)
                    {
                        chunk.SetComponentEnabled(ref CollisionDirty, index, true);
                    }
                    activities[index] = new C3UnitActivity { Kind = kind };
                    if (!replicated) continue;
                    chunk.SetComponentEnabled(ref Replication, index, true);
                }
            }
        }
    }
}
