// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatDecisionSystem
    {
        private void EngageContacts(
            NativeList<C3UnitContact> contacts,
            C3NationUnitCatalogReference catalog,
            ulong tick)
        {
            var job = new EngageContactsJob
            {
                Contacts = contacts.AsArray(),
                Candidates = decisionCandidates.GetEntityQueryMask(),
                Search = PrepareTargetSearch(catalog, tick),
                Orders = ordersByEntity,
                OrderRequests = GetBufferLookup<C3OrderRequest>(),
                Runtimes = runtimes,
                Activities = activities,
                Unplayable = GetComponentLookup<C3MissionUnplayable>(true),
                QueuedDecisions = queuedDecisions,
                DecisionSchedules = decisionSchedules,
                Decisions = DecisionWriter
            };
            if (C3SimulationDeterminism.ForceSequential(EntityManager)) job.Run(contacts.Length);
            else job.Schedule(contacts.Length, 32, Dependency).Complete();
        }

        // A moving body unit that collides with an enemy body unit it can
        // attack (every attack check short of range) attacks it ahead of its
        // orders, or turns its attack onto it. A run-away move, our step out of
        // the minimum range, never does. Online this is the only way a plain
        // move engages. The collision solver gives each unit at most one
        // contact, so every index writes only its own unit.
        [BurstCompile]
        private struct EngageContactsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<C3UnitContact> Contacts;
            public EntityQueryMask Candidates;
            public TargetSearch Search;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [NativeDisableParallelForRestriction] public BufferLookup<C3OrderRequest> OrderRequests;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtimes;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<C3MissionUnplayable> Unplayable;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatDecisionQueued> QueuedDecisions;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatDecisionSchedule> DecisionSchedules;
            public NativeQueue<Entity>.ParallelWriter Decisions;

            public void Execute(int contactIndex)
            {
                Entity unit = Contacts[contactIndex].Unit;
                Entity enemy = Contacts[contactIndex].Enemy;
                if (!Search.Life.HasComponent(unit) || !Candidates.MatchesIgnoreFilter(unit) ||
                    !Search.Life[unit].IsAlive || !OrderRequests.HasBuffer(unit) ||
                    Activities[unit].Kind != C3UnitActivityKind.Navigating ||
                    Runtimes[unit].Phase == C3CombatPhase.Retreating ||
                    Unplayable.HasComponent(unit) || Unplayable.HasComponent(enemy) ||
                    !Search.Identities.HasComponent(enemy))
                    return;
                DynamicBuffer<C3OrderRequest> requests = OrderRequests[unit];
                foreach (C3OrderRequest request in requests)
                    if (request.Kind == C3OrderRequestKind.Apply) return;
                ulong enemyId = Search.Identities[enemy].Id.Value;
                DynamicBuffer<C3UnitOrder> orders = Orders[unit];
                bool attacking = orders.Length != 0 && orders[0].Kind == C3UnitOrderKind.Attack;
                if (attacking && orders[0].TargetEntityId == enemyId) return;

                ref C3NationUnitCatalogBlob catalog = ref Search.Catalog.Value;
                C3NationUnitIndex index = Search.DefinitionIndices[unit];
                if (!index.IsResolved || index.BlobArrayIndex >= catalog.NationUnits.Length) return;
                ref C3GameplayDefinitionBlob definition = ref catalog.DefinitionAt(index.BlobArrayIndex);
                if (definition.WeaponCount == 0 || (definition.MaterialMask & 1 << catalog.Combat.BodyMaterial) == 0 ||
                    !Search.IsValidTarget(unit, enemy, ref definition, ref catalog) ||
                    !Search.PeaceAllows(unit, unit) || !Search.PeaceAllows(unit, enemy))
                    return;
                ref C3GameplayDefinitionBlob enemyDefinition =
                    ref catalog.DefinitionAt(Search.DefinitionIndices[enemy].BlobArrayIndex);
                if ((enemyDefinition.MaterialMask & 1 << catalog.Combat.BodyMaterial) == 0) return;
                LocalTransform source = Search.Transforms[unit];
                LocalTransform target = Search.Transforms[enemy];
                C3CombatRandom random = Search.Randoms[unit];
                if (!C3CombatDefinitions.TrySelectWeapon(ref definition, ref enemyDefinition,
                        C3CombatMath.HorizontalDistance(source.Position, target.Position), isIdle: false,
                        random.Seed, Search.ResearchOf(unit), out _, out _, out _,
                        source.Position.y - target.Position.y, random.StandingSeconds))
                    return;

                if (attacking)
                {
                    // Changing an order's target keeps the order's mode.
                    requests.Add(new C3OrderRequest
                    {
                        Kind = C3OrderRequestKind.UpdateAttackTarget,
                        AttackTargetEntityId = enemyId,
                        AttackFlags = orders[0].Flags
                    });
                    MarkDecision(unit);
                    return;
                }

                requests.Add(new C3OrderRequest
                {
                    Kind = C3OrderRequestKind.Apply,
                    Order = new C3UnitOrder
                    {
                        Kind = C3UnitOrderKind.Attack, Flags = C3UnitOrderFlags.AutoAcquired, TargetEntityId = enemyId
                    },
                    QueueMode = C3OrderQueueMode.Prepend,
                    CancelCombat = 1
                });
            }

            private void MarkDecision(Entity entity)
            {
                if (!QueuedDecisions.HasComponent(entity) || QueuedDecisions.IsComponentEnabled(entity)) return;
                C3CombatDecisionSchedule schedule = DecisionSchedules[entity];
                schedule.NextTick = 0;
                DecisionSchedules[entity] = schedule;
                QueuedDecisions.SetComponentEnabled(entity, true);
                Decisions.Enqueue(entity);
            }
        }
    }
}
