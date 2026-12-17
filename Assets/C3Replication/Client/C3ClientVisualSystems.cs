// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    public partial class C3ClientEventSamplingSystem : SystemBase
    {
        protected override void OnCreate()
        {
            RequireForUpdate<C3ReplicaClock>();
            RequireForUpdate<C3ClientEventTrackState>();
        }

        protected override void OnUpdate()
        {
            C3ReplicaClock clock = SystemAPI.GetSingleton<C3ReplicaClock>();
            Entity eventEntity = SystemAPI.GetSingletonEntity<
                C3ClientEventTrackState>();
            C3ClientEventTrackState state = EntityManager.GetComponentData<
                C3ClientEventTrackState>(eventEntity);
            DynamicBuffer<C3ReplicatedEvent> events =
                EntityManager.GetBuffer<C3ReplicatedEvent>(eventEntity);
            DynamicBuffer<C3VisualEvent> visualEvents =
                EntityManager.GetBuffer<C3VisualEvent>(eventEntity);
            visualEvents.Clear();
            if (clock.IsSynchronized == 0)
            {
                return;
            }

            int consumedCount = 0;
            for (int index = 0; index < events.Length; index++)
            {
                C3ReplicatedEvent value = events[index];
                if (value.Sequence <= state.LastPresentedSequence)
                {
                    consumedCount++;
                    continue;
                }

                if (value.Tick > clock.ViewTick)
                {
                    break;
                }

                visualEvents.Add(new C3VisualEvent { Value = value });
                state.LastPresentedSequence = value.Sequence;
                consumedCount++;
            }

            if (consumedCount != 0)
            {
                events.RemoveRange(0, consumedCount);
            }

            EntityManager.SetComponentData(eventEntity, state);
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    [UpdateAfter(typeof(C3ClientEventSamplingSystem))]
    public partial class C3ClientCombatPresentationCueSystem : SystemBase
    {
        private C3ClientReplicationReceiveSystem? receiver;

        protected override void OnCreate()
        {
            receiver = World.GetExistingSystemManaged<
                C3ClientReplicationReceiveSystem>();
            RequireForUpdate<C3ClientEventTrackState>();
        }

        protected override void OnDestroy()
        {
        }

        protected override void OnUpdate()
        {
            if (receiver == null || receiver.IsReady == false)
            {
                return;
            }

            Entity eventEntity = SystemAPI.GetSingletonEntity<
                C3ClientEventTrackState>();
            DynamicBuffer<C3VisualEvent> events = EntityManager.GetBuffer<
                C3VisualEvent>(eventEntity);
            using NativeArray<C3VisualEvent> eventSnapshot = events.ToNativeArray(
                Allocator.Temp);
            foreach (C3VisualEvent entry in eventSnapshot)
            {
                C3ReplicatedEvent value = entry.Value;
                if (value.Kind is not (
                        C3ReplicatedEventKind.AttackStarted or
                        C3ReplicatedEventKind.Shot or
                        C3ReplicatedEventKind.Impact or
                        C3ReplicatedEventKind.Death))
                {
                    continue;
                }

                ulong recipientId = value.Kind switch
                {
                    C3ReplicatedEventKind.Impact => value.TargetEntityId != 0
                        ? value.TargetEntityId
                        : value.SourceEntityId,
                    C3ReplicatedEventKind.Death => value.TargetEntityId != 0
                        ? value.TargetEntityId
                        : value.SourceEntityId,
                    _ => value.SourceEntityId
                };
                if (recipientId == 0 ||
                    !receiver.TryGetReplicaEntity(recipientId, out Entity entity))
                {
                    continue;
                }

                receiver.ApplyPresentationCue(entity, value);
            }
        }
    }
}
