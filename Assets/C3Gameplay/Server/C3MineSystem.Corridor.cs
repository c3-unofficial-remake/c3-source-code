// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3MineSystem
    {
        private void AdvanceEntryApproaches()
        {
            using NativeArray<Entity> workers = reservations.ToEntityArray(
                Allocator.Temp);
            foreach (Entity worker in workers)
            {
                if (!EntityManager.GetComponentData<C3LifeState>(worker).IsAlive ||
                    EntityManager.HasComponent<C3MineCorridor>(worker))
                {
                    continue;
                }

                C3MineReservation reservation = EntityManager.GetComponentData<
                    C3MineReservation>(worker);
                C3NavigationGoal goal = EntityManager.GetComponentData<
                    C3NavigationGoal>(worker);
                C3NavigationCompletion completion = EntityManager.GetComponentData<
                    C3NavigationCompletion>(worker);
                if (goal.Kind != C3NavigationGoalKind.GatherApproach ||
                    completion.Revision != goal.Revision ||
                    completion.Outcome == C3NavigationOutcome.None ||
                    EntityManager.GetBuffer<C3OrderRequest>(worker).Length != 0 ||
                    EntityManager.GetBuffer<C3NavigationRequest>(worker).Length != 0)
                {
                    continue;
                }

                if (completion.Outcome == C3NavigationOutcome.Reached &&
                    entitiesById.TryGetValue(
                        reservation.MineEntityId,
                        out Entity mine) &&
                    Stands(mine))
                {
                    BeginCorridor(
                        worker,
                        mine,
                        C3MineCorridorPhase.Entering,
                        pointIndex: 0);
                }
                else
                {
                    C3MineAuthority.CancelReservation(EntityManager, worker);
                    C3OrderCommands.RequestClear(EntityManager, worker);
                }
            }
        }

        private void AdvanceCorridors(ulong tick)
        {
            using NativeArray<Entity> workers = corridors.ToEntityArray(
                Allocator.Temp);
            foreach (Entity worker in workers)
            {
                if (!EntityManager.GetComponentData<C3LifeState>(worker).IsAlive)
                {
                    continue;
                }

                C3MineCorridor corridor = EntityManager.GetComponentData<
                    C3MineCorridor>(worker);
                C3NavigationCompletion completion = EntityManager.GetComponentData<
                    C3NavigationCompletion>(worker);
                if (completion.Revision != corridor.GoalRevision ||
                    completion.Outcome == C3NavigationOutcome.None)
                {
                    continue;
                }

                bool mineStands = entitiesById.TryGetValue(corridor.MineEntityId, out Entity mine) &&
                    EntityManager.Exists(mine) &&
                    EntityManager.HasComponent<C3LifeState>(mine) &&
                    Stands(mine);
                if (!mineStands)
                {
                    C3MineAuthority.CancelReservation(EntityManager, worker);
                    ReleaseDestroyedMineEntry(worker, corridor.MineEntityId, tick);
                    continue;
                }

                // An ended entry walk hides inside, even if navigation did not reach.
                HideInside(worker, mine);
            }
        }

        private void BeginCorridor(
            Entity worker,
            Entity mine,
            C3MineCorridorPhase phase,
            int pointIndex)
        {
            ulong mineId = EntityManager.GetComponentData<WorldEntityIdentity>(
                mine).Id.Value;
            float3 target = C3MineAuthority.WorldPoint(
                EntityManager,
                mine,
                pointIndex);
            uint revision = EntityManager.GetComponentData<C3NavigationGoal>(
                worker).Revision;
            if (revision == uint.MaxValue)
            {
                throw new InvalidOperationException(
                    "The mine corridor navigation revision space is exhausted.");
            }

            revision++;
            C3NavigationCommands.SetDirectGoal(
                EntityManager,
                worker,
                new C3NavigationGoal
            {
                Kind = phase == C3MineCorridorPhase.Entering
                    ? C3NavigationGoalKind.GatherApproach
                    : C3NavigationGoalKind.InteriorExit,
                Destination = target.xz,
                TargetDirection = default,
                Revision = revision
            },
                target.xz);
            C3UnitActivityCommands.SetKind(
                EntityManager,
                worker,
                phase == C3MineCorridorPhase.Entering
                    ? C3UnitActivityKind.Navigating
                    : C3UnitActivityKind.LeavingInterior);
            if (phase == C3MineCorridorPhase.Leaving)
            {
                EntityManager.AddComponentData(worker, new C3ExitCorridor { GoalRevision = revision });
                EntityManager.AddComponentData(worker, new C3MineExit
                {
                    ResourceKind = EntityManager.GetComponentData<C3MineRuntime>(mine).ResourceKind
                });
            }
            else
            {
                EntityManager.AddComponentData(worker, new C3MineCorridor
                {
                    MineEntityId = mineId,
                    Phase = phase,
                    GoalRevision = revision
                });
            }
        }

        private void HideInside(Entity worker, Entity mine)
        {
            ulong workerId = EntityManager.GetComponentData<WorldEntityIdentity>(
                worker).Id.Value;
            ulong mineId = EntityManager.GetComponentData<WorldEntityIdentity>(
                mine).Id.Value;
            C3MineAuthority.CancelReservation(EntityManager, worker);
            DynamicBuffer<C3MineOccupant> occupants = EntityManager.GetBuffer<
                C3MineOccupant>(mine);
            if (C3MineAuthority.IndexOf(occupants, workerId) < 0)
            {
                occupants.Add(new C3MineOccupant
                {
                    WorkerEntityId = workerId,
                    Definition = EntityManager.GetComponentData<C3NationUnitIndex>(worker)
                });
            }

            C3OrderCommands.RequestClear(EntityManager, worker);
            EntityManager.RemoveComponent<C3MineCorridor>(worker);
            if (!EntityManager.HasComponent<C3Interior>(worker))
            {
                EntityManager.AddComponentData(worker, new C3Interior
                {
                    HostEntityId = mineId
                });
            }

            C3UnitActivityCommands.SetKind(
                EntityManager,
                worker,
                C3UnitActivityKind.Interior);
            if (EntityManager.HasComponent<C3CombatDecisionQueued>(worker))
            {
                EntityManager.SetComponentEnabled<C3CombatDecisionQueued>(
                    worker,
                    false);
            }
        }
    }
}
