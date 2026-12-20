// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;
using C3World;

namespace C3Replication
{
    internal sealed partial class C3ClientReplicaStateApplier
    {
        private static readonly ProfilerMarker CombatBatchMarker =
            new("C3.ClientReplication.Apply.CombatStateBatch");
        private NativeList<CombatRecord> pendingCombat = new(256, Allocator.Persistent);
        private NativeList<int> combatFallback = new(16, Allocator.Persistent);
        private NativeParallelHashSet<Entity> combatFallbackEntities = new(16, Allocator.Persistent);

        private struct CombatRecord
        {
            public Entity Entity;
            public C3ReplicatedCombatState Value;
        }

        public void Dispose()
        {
            pendingCombat.Dispose();
            combatFallback.Dispose();
            combatFallbackEntities.Dispose();
            pendingActivity.Dispose();
            activityFallback.Dispose();
            activityFallbackEntities.Dispose();
            sites.Dispose();
            deposits.Dispose();
        }

        // Combat records dominate a battle's replication. A run of them is
        // applied in one Burst pass; records that add components, change life
        // or squad membership, or touch a unit that already fell back keep the
        // managed path, in their original order.
        public void QueueCombatState(C3ReplicaStateRecord record)
        {
            pendingCombat.Add(new CombatRecord
            {
                Entity = RequireEntity(record.EntityId),
                Value = record.Combat
            });
        }

        public void FlushCombatStates(SystemBase system)
        {
            if (pendingCombat.Length == 0) return;
            using var profile = CombatBatchMarker.Auto();
            entityManager.CompleteAllTrackedJobs();
            combatFallback.Clear();
            combatFallbackEntities.Clear();
            // The job marks changed animations itself: one EntityManager call
            // per unit here held a battle's frame.
            C3PresentationDirtyQueueCommands.TryGetQueue(world, out Entity animationQueue);
            combatFallbackEntities.Capacity = System.Math.Max(combatFallbackEntities.Capacity, pendingCombat.Length);
            new ApplyCombatStatesJob
            {
                Records = pendingCombat.AsArray(),
                Fallback = combatFallback,
                FallbackEntities = combatFallbackEntities,
                AnimationQueue = animationQueue,
                AnimationQueues = system.GetBufferLookup<C3PresentationAnimationDirtyEntity>(),
                Replicated = system.GetComponentLookup<C3ReplicaCombat>(),
                Health = system.GetComponentLookup<C3Health>(),
                Kills = system.GetComponentLookup<C3UnitKillCount>(),
                Life = system.GetComponentLookup<C3LifeState>(),
                Runtime = system.GetComponentLookup<C3CombatRuntime>(),
                Squads = system.GetComponentLookup<C3SquadRuntime>(),
                Policies = system.GetComponentLookup<C3CombatPolicy>(),
                Cooldowns = system.GetComponentLookup<C3UnitAttackCooldown>(),
                Animation = new AnimationKindLookup
                {
                    Cues = system.GetComponentLookup<C3CombatPresentationCue>(true),
                    Activities = system.GetComponentLookup<C3UnitActivity>(true),
                    Cargo = system.GetComponentLookup<C3SurfaceWorkerCargo>(true)
                },
                AnimationDirty = system.GetComponentLookup<C3AnimationStateDirty>()
            }.Run();
            foreach (int index in combatFallback)
            {
                ApplyCombatState(pendingCombat[index].Entity, pendingCombat[index].Value);
            }

            pendingCombat.Clear();
        }

        [BurstCompile]
        private struct ApplyCombatStatesJob : IJob
        {
            [ReadOnly] public NativeArray<CombatRecord> Records;
            public NativeList<int> Fallback;
            public NativeParallelHashSet<Entity> FallbackEntities;
            // Entity.Null without a presentation queue: nothing is marked.
            public Entity AnimationQueue;
            public BufferLookup<C3PresentationAnimationDirtyEntity> AnimationQueues;
            public ComponentLookup<C3ReplicaCombat> Replicated;
            public ComponentLookup<C3Health> Health;
            public ComponentLookup<C3UnitKillCount> Kills;
            public ComponentLookup<C3LifeState> Life;
            public ComponentLookup<C3CombatRuntime> Runtime;
            public ComponentLookup<C3SquadRuntime> Squads;
            public ComponentLookup<C3CombatPolicy> Policies;
            public ComponentLookup<C3UnitAttackCooldown> Cooldowns;
            public AnimationKindLookup Animation;
            public ComponentLookup<C3AnimationStateDirty> AnimationDirty;

            public void Execute()
            {
                for (int index = 0; index < Records.Length; index++)
                {
                    Entity entity = Records[index].Entity;
                    C3ReplicatedCombatState value = Records[index].Value;
                    // A replica that cannot fight has health and life only.
                    bool fights = Runtime.HasComponent(entity);
                    if (FallbackEntities.Contains(entity) ||
                        !Replicated.HasComponent(entity) || !Health.HasComponent(entity) || !Life.HasComponent(entity) ||
                        fights && (!Kills.HasComponent(entity) || !Squads.HasComponent(entity) ||
                            !Policies.HasComponent(entity) || !Cooldowns.HasComponent(entity)))
                    {
                        FallBack(index, entity);
                        continue;
                    }

                    C3ReplicaCombat current = Replicated[entity];
                    if (current.Revision.Value >= value.Revision.Value)
                    {
                        // Visibility refreshes keep the combat revision.
                        if (current.Revision.Value == value.Revision.Value && current.Kills != value.Kills)
                        {
                            current.Kills = value.Kills;
                            Replicated[entity] = current;
                            if (fights) Kills[entity] = new C3UnitKillCount { Value = value.Kills };
                        }
                        continue;
                    }

                    C3LifeState life = new()
                    {
                        Kind = value.LifeKind,
                        DeathTick = value.DeathTick,
                        DespawnTick = value.DespawnTick,
                        CorpseSeed = value.CorpseSeed,
                        DeathWeapon = value.DeathWeapon
                    };
                    // Deaths, corpses and squad changes emit events and change
                    // the archetype; they stay on the managed path.
                    if (value.LifeKind == C3LifeKind.Corpse ||
                        (Life[entity].IsAlive && !life.IsAlive) ||
                        fights && Squads[entity].SquadId != value.Squad.SquadId)
                    {
                        FallBack(index, entity);
                        continue;
                    }

                    C3RenderedAnimationKind previous = Animation.Resolve(entity, Life, Runtime);
                    // A new attack or release restarts the anchored attack
                    // clips even when the drawn kind stays the same.
                    ulong previousStart = fights ? Runtime[entity].StartTick : 0;
                    ulong previousRelease = fights ? Runtime[entity].ReleaseTick : 0;
                    ulong previousUnprepare = fights ? Runtime[entity].UnprepareStartTick : 0;
                    ulong previousCharge = fights ? Runtime[entity].ChargeStartTick : 0;
                    byte previousReady = fights ? Runtime[entity].ReadySlot : (byte)0;
                    // An approach or retreat walks whatever the activity says.
                    bool previousWalk = fights && Walks(Runtime[entity].Phase);
                    if (fights && Kills[entity].Value != value.Kills)
                        Kills[entity] = new C3UnitKillCount { Value = value.Kills };
                    C3Health health = Health[entity];
                    if (health.CurrentHitPoints != value.CurrentHitPoints ||
                        health.MaximumHitPoints != value.MaximumHitPoints ||
                        health.CurrentShield != value.CurrentShield)
                    {
                        Health[entity] = new C3Health
                        {
                            CurrentHitPoints = value.CurrentHitPoints,
                            MaximumHitPoints = value.MaximumHitPoints,
                            CurrentShield = value.CurrentShield
                        };
                    }

                    if (!C3ClientGameplayReplicaStateApplier.SameLife(Life[entity], life)) Life[entity] = life;
                    if (fights) ApplyRuntime(entity, value);
                    Replicated[entity] = C3ReplicaCombat.Of(value);
                    if (AnimationDirty.HasComponent(entity) &&
                        (previous != Animation.Resolve(entity, Life, Runtime) ||
                         previousStart != value.StartTick || previousRelease != value.ReleaseTick ||
                         previousUnprepare != value.UnprepareStartTick || previousCharge != value.ChargeStartTick ||
                         previousReady != value.ReadySlot || previousWalk != Walks(value.Phase)))
                    {
                        MarkAnimation(entity);
                    }
                }
            }

            private void ApplyRuntime(Entity entity, C3ReplicatedCombatState value)
            {
                Runtime[entity] = new C3CombatRuntime
                {
                    Phase = value.Phase,
                    ReleaseState = value.ReleaseState,
                    WeaponSlot = value.WeaponSlot,
                    TargetEntityId = value.TargetEntityId,
                    TargetPoint = value.TargetPoint,
                    OrderRevision = value.OrderRevision,
                    StartTick = value.StartTick,
                    ReleaseTick = value.ReleaseTick,
                    EndTick = value.EndTick,
                    PrepareAdvances = value.PrepareAdvances,
                    PrepareFromSlot = value.PrepareFromSlot,
                    ChargeStartTick = value.ChargeStartTick,
                    ChargeReadyTick = value.ChargeReadyTick,
                    ReadySlot = value.ReadySlot,
                    UnprepareSlot = value.UnprepareSlot,
                    UnprepareStartTick = value.UnprepareStartTick,
                    UnprepareEndTick = value.UnprepareEndTick
                };
                Squads[entity] = value.Squad;
                if (Policies[entity].Flags != value.CombatPolicy)
                {
                    Policies[entity] = new C3CombatPolicy { Flags = value.CombatPolicy };
                }

                Cooldowns[entity] = new C3UnitAttackCooldown
                {
                    ReadyTick = value.CooldownReadyTick,
                    LastReleaseTick = value.CooldownReleaseTick
                };
            }

            internal static bool Walks(C3CombatPhase phase) =>
                phase is C3CombatPhase.Approaching or C3CombatPhase.Retreating;

            // C3PresentationDirtyQueueCommands.EnqueueAnimation.
            private void MarkAnimation(Entity entity)
            {
                if (AnimationQueue == Entity.Null || AnimationDirty.IsComponentEnabled(entity)) return;
                AnimationDirty.SetComponentEnabled(entity, true);
                AnimationQueues[AnimationQueue].Add(new C3PresentationAnimationDirtyEntity { Value = entity });
            }

            private void FallBack(int index, Entity entity)
            {
                Fallback.Add(index);
                FallbackEntities.Add(entity);
            }
        }
    }
}
