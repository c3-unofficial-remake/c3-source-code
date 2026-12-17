// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3MineSystem
    {
        private void QueueRequiredExits()
        {
            var job = new QueueRequiredExitsJob
            {
                EntitiesById = entitiesById.Native,
                Owners = GetComponentLookup<WorldEntityOwner>(true)
            };
            Dependency.Complete();
            job.Run(mines);
        }

        [BurstCompile]
        private partial struct QueueRequiredExitsJob : IJobEntity
        {
            [ReadOnly] public NativeParallelHashMap<ulong, Entity>.ReadOnly EntitiesById;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;

            private void Execute(Entity mine, in C3LifeState life,
                in C3MineRuntime runtime,
                in DynamicBuffer<C3MineOccupant> occupants,
                ref DynamicBuffer<C3MineExitRequest> requests)
            {
                if (!life.IsAlive)
                {
                    return;
                }

                uint mineOwner = Owners[mine].SlotId.Value;
                for (int index = 0; index < occupants.Length; index++)
                {
                    ulong workerId = occupants[index].WorkerEntityId;
                    if (EntitiesById.TryGetValue(workerId, out Entity worker) &&
                        Owners.HasComponent(worker) &&
                        Owners[worker].SlotId.Value != mineOwner &&
                        C3MineAuthority.IndexOf(requests, workerId) < 0)
                    {
                        requests.Add(new C3MineExitRequest
                        {
                            WorkerEntityId = workerId
                        });
                    }
                }

                int queuedOccupants = 0;
                for (int index = 0; index < requests.Length; index++)
                {
                    if (C3MineAuthority.IndexOf(
                            occupants,
                            requests[index].WorkerEntityId) >= 0)
                    {
                        queuedOccupants++;
                    }
                }

                int excess = occupants.Length - runtime.Capacity - queuedOccupants;
                for (int index = 0;
                     index < occupants.Length && excess > 0;
                     index++)
                {
                    ulong workerId = occupants[index].WorkerEntityId;
                    if (C3MineAuthority.IndexOf(requests, workerId) >= 0)
                    {
                        continue;
                    }

                    requests.Add(new C3MineExitRequest
                    {
                        WorkerEntityId = workerId
                    });
                    excess--;
                }
            }
        }

        private void ProcessExits(C3SimulationClock clock)
        {
            using NativeArray<Entity> mineEntities = mines.ToEntityArray(
                Allocator.Temp);
            foreach (Entity mine in mineEntities)
            {
                C3MineRuntime runtime = EntityManager.GetComponentData<
                    C3MineRuntime>(mine);
                if (!Stands(mine))
                {
                    continue;
                }

                DynamicBuffer<C3MineExitRequest> requests = EntityManager.GetBuffer<
                    C3MineExitRequest>(mine);
                DynamicBuffer<C3MineOccupant> occupants = EntityManager.GetBuffer<
                    C3MineOccupant>(mine);
                while (requests.Length > 0)
                {
                    ulong workerId = requests[0].WorkerEntityId;
                    int occupantIndex = C3MineAuthority.IndexOf(
                        occupants,
                        workerId);
                    if (occupantIndex < 0 ||
                        !entitiesById.TryGetValue(workerId, out Entity worker) ||
                        !EntityManager.GetComponentData<C3LifeState>(worker).IsAlive)
                    {
                        requests.RemoveAt(0);
                        continue;
                    }

                    if (runtime.NextExitTick > clock.Tick)
                    {
                        break;
                    }
                    float2 direction = math.normalizesafe(
                        C3MineAuthority.WorldPoint(EntityManager, mine, 1).xz -
                        EntityManager.GetComponentData<LocalTransform>(worker).Position.xz,
                        new float2(0f, 1f));
                    // The original sets facing before revealing an occupant.
                    C3PoseCommands.Face(EntityManager, worker, direction);
                    World.GetExistingSystemManaged<C3UnitSystem>().CommitPose(worker);
                    requests.RemoveAt(0);
                    occupants.RemoveAt(occupantIndex);
                    EntityManager.RemoveComponent<C3Interior>(worker);
                    BeginCorridor(
                        worker,
                        mine,
                        C3MineCorridorPhase.Leaving,
                        pointIndex: 1);
                    ulong delayTicks = (ulong)math.max(
                        1,
                        (int)math.ceil(
                            runtime.ExitMaximumDelaySeconds *
                            clock.TicksPerSecond));
                    runtime.NextExitTick = checked(clock.Tick + delayTicks);
                    EntityManager.SetComponentData(mine, runtime);
                    break;
                }

            }
        }

    }
}
