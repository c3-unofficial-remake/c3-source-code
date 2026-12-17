// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3CombatDamageResolutionSystem))]
    [UpdateBefore(typeof(C3ServerSettleSystemGroup))]
    public partial class C3HealthSystem : SystemBase
    {
        private EntityQuery requests;

        protected override void OnCreate()
        {
            requests = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Health, C3HealthRequest>()
                .Build(this);
        }

        protected override void OnUpdate()
        {
            Dependency = new ApplyJob
            {
                Health = GetComponentTypeHandle<C3Health>(),
                Requests = GetBufferTypeHandle<C3HealthRequest>(),
                CombatReplication = GetComponentTypeHandle<C3CombatReplication>(),
                ConstructionReplication = GetComponentTypeHandle<C3ConstructionReplication>()
            }.ScheduleParallel(requests, Dependency);
            Dependency.Complete();
        }

        // Each entity's requests touch only that entity, so chunks apply
        // independently.
        [BurstCompile]
        private struct ApplyJob : IJobChunk
        {
            public ComponentTypeHandle<C3Health> Health;
            public BufferTypeHandle<C3HealthRequest> Requests;
            public ComponentTypeHandle<C3CombatReplication> CombatReplication;
            public ComponentTypeHandle<C3ConstructionReplication> ConstructionReplication;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                BufferAccessor<C3HealthRequest> requests = chunk.GetBufferAccessorRO(ref Requests);
                bool any = false;
                for (int index = 0; index < chunk.Count && !any; index++) any = requests[index].Length != 0;
                if (!any) return;

                requests = chunk.GetBufferAccessor(ref Requests);
                NativeArray<C3Health> health = chunk.GetNativeArray(ref Health);
                bool combat = chunk.Has(ref CombatReplication);
                bool construction = chunk.Has(ref ConstructionReplication);
                for (int index = 0; index < chunk.Count; index++)
                {
                    DynamicBuffer<C3HealthRequest> pending = requests[index];
                    if (pending.Length == 0) continue;
                    C3Health current = health[index];
                    C3Health next = current.ApplyRequests(pending);
                    pending.Clear();
                    // Frees the heap block: the buffer keeps no elements in the chunk.
                    pending.TrimExcess();
                    health[index] = next;
                    if (next.CurrentHitPoints == current.CurrentHitPoints &&
                        next.MaximumHitPoints == current.MaximumHitPoints &&
                        next.CurrentShield == current.CurrentShield)
                    {
                        continue;
                    }

                    if (combat) chunk.SetComponentEnabled(ref CombatReplication, index, true);
                    if (construction) chunk.SetComponentEnabled(ref ConstructionReplication, index, true);
                }
            }
        }
    }
}
