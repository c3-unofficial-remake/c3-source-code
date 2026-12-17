// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3Gameplay
{
    public partial class C3CombatReleaseSystem
    {
        // Preserve queue order: shared resource debits and completed decisions
        // still run on the authority thread. Only private ACL cursors advance here.
        // Classification reads only and claims each entity for its first
        // queued item; the ordered collection below owns every flag write.
        [BurstCompile]
        private struct ClassifyQueuedAnimationJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<C3CombatReleaseWork> Work;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3CombatReleaseQueued> Queued;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtime;
            public NativeArray<byte> Classes;
            [NativeDisableParallelForRestriction] public NativeArray<long> Claims;
            public int Generation;

            public void Execute(int index)
            {
                var entity = Work[index].Entity;
                if (!Queued.HasComponent(entity) || !Queued.IsComponentEnabled(entity) ||
                    !Runtime.HasComponent(entity) || !Life.HasComponent(entity) ||
                    !Identities.HasComponent(entity))
                {
                    Classes[index] = QueuedSkip;
                    return;
                }
                C3CombatRuntime runtime = Runtime[entity];
                Classes[index] = runtime.Phase != C3CombatPhase.WindingUp &&
                    (runtime.Phase != C3CombatPhase.Recovering || runtime.AnimationSequenceComplete != 0)
                        ? QueuedStale
                        : QueuedActive;
                // The highest claim is the earliest item of this generation.
                long claim = Claim(Generation, index);
                ref long slot = ref Claims.AsSpan()[entity.Index];
                long seen = slot;
                while (seen < claim)
                {
                    long previous = System.Threading.Interlocked.CompareExchange(ref slot, claim, seen);
                    if (previous == seen) break;
                    seen = previous;
                }
            }
        }

        private const byte QueuedSkip = 0;
        private const byte QueuedStale = 1;
        private const byte QueuedActive = 2;
        private const int CollectBatch = 1024;

        private static long Claim(int generation, int index) => (long)generation << 32 | (uint)(int.MaxValue - index);

        // The earliest item claims its entity, so a repeated item counts only
        // there. A stale item (the attack was reset) drops its flag, so the
        // next wind-up queues again.
        [BurstCompile]
        private struct CountQueuedAnimationJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<C3CombatReleaseWork> Work;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Classes;
            [ReadOnly] public NativeArray<long> Claims;
            public int Generation;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatReleaseQueued> Queued;
            public NativeArray<int> Counts;

            public void Execute(int batch)
            {
                int count = 0;
                int end = math.min(Work.Length, (batch + 1) * CollectBatch);
                for (int index = batch * CollectBatch; index < end; index++)
                {
                    byte kind = Classes[index];
                    if (kind == QueuedSkip) continue;
                    Entity entity = Work[index].Entity;
                    if (Claims[entity.Index] != Claim(Generation, index))
                    {
                        Classes[index] = QueuedSkip;
                        continue;
                    }
                    Queued.SetComponentEnabled(entity, false);
                    if (kind == QueuedActive) count++;
                }
                Counts[batch] = count;
            }
        }

        [BurstCompile]
        private struct OffsetQueuedAnimationJob : IJob
        {
            public NativeArray<int> Counts;
            public NativeList<Entity> Active;

            public void Execute() => Active.ResizeUninitialized(Offsets(Counts));
        }

        [BurstCompile]
        private struct OffsetAnimationResultsJob : IJob
        {
            public NativeArray<int> ReadyCounts;
            public NativeArray<int> ContinuingCounts;
            public NativeList<Entity> Ready;
            public NativeList<C3CombatReleaseWork> Continuing;

            public void Execute()
            {
                Ready.ResizeUninitialized(Offsets(ReadyCounts));
                Continuing.ResizeUninitialized(Offsets(ContinuingCounts));
            }
        }

        private static int Offsets(NativeArray<int> counts)
        {
            int total = 0;
            for (int batch = 0; batch < counts.Length; batch++)
            {
                int count = counts[batch];
                counts[batch] = total;
                total += count;
            }
            return total;
        }

        // Claims are indexed by entity index.
        [BurstCompile]
        private struct HighestEntityIndexJob : IJob
        {
            [ReadOnly] public NativeArray<C3CombatReleaseWork> Work;
            public NativeReference<int> Highest;

            public void Execute()
            {
                int highest = -1;
                foreach (C3CombatReleaseWork item in Work) highest = math.max(highest, item.Entity.Index);
                Highest.Value = highest;
            }
        }

        [BurstCompile]
        private struct WriteQueuedAnimationJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<C3CombatReleaseWork> Work;
            [ReadOnly] public NativeArray<byte> Classes;
            [ReadOnly] public NativeArray<int> Offsets;
            [NativeDisableParallelForRestriction] public NativeArray<Entity> Active;

            public void Execute(int batch)
            {
                int next = Offsets[batch];
                int end = math.min(Work.Length, (batch + 1) * CollectBatch);
                for (int index = batch * CollectBatch; index < end; index++)
                    if (Classes[index] == QueuedActive) Active[next++] = Work[index].Entity;
            }
        }

        [BurstCompile]
        private struct AdvanceQueuedAnimationJob : IJobParallelForDefer, IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Active;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            // Collection disables each queued flag once, so Active has unique entities.
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatRuntime> Runtime;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3AnimationRuntime> AnimationRuntimes;
            public NativeArray<byte> Ready;
            public ulong Tick;

            public void Execute(int index)
            {
                Entity entity = Active[index];
                C3CombatRuntime runtime = Runtime[entity];
                bool recovering = runtime.Phase == C3CombatPhase.Recovering;
                // A swing plays on under the order that replaced its own and
                // ends only with the orders (C3CombatTargetingAndOrdersSystem).
                if (!recovering && (!Orders.HasBuffer(entity) || Orders[entity].IsEmpty))
                {
                    Ready[index] = 1;
                    return;
                }
                // Death leaves the attack action set and the original never
                // interrupts an attack: a swing whose target died plays on to
                // its release frame, which passes without a shot, and on to its
                // end.
                bool targetDead = runtime.TargetEntityId != 0 &&
                    (!EntitiesById.TryGetValue(runtime.TargetEntityId, out Entity target) || !Life[target].IsAlive);
                C3NationUnitIndex definitionIndex = Definitions[entity];
                if (!definitionIndex.IsResolved || definitionIndex.BlobArrayIndex >= Catalog.Value.NationUnits.Length)
                    throw new InvalidOperationException("A combat entity has an invalid gameplay definition.");
                ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(definitionIndex.BlobArrayIndex);
                ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(ref definition, runtime.WeaponSlot);
                C3AnimationRuntime animationCycles = AnimationRuntimes.HasComponent(entity) ? AnimationRuntimes[entity] : new C3AnimationRuntime
                {
                    Cursor = new C3AnimationCursor { Cycle = -1 }
                };
                bool releaseDue = AdvanceReleaseContract(ref runtime, ref weapon, ref definition.AnimationCycles, ref animationCycles.Cursor, Tick);
                Runtime[entity] = runtime;
                if (AnimationRuntimes.HasComponent(entity)) AnimationRuntimes[entity] = animationCycles;
                // ACL cursor/credit fields are private authority state. The
                // release and phase transitions mark their public changes.
                Ready[index] = (byte)((recovering ? runtime.AnimationSequenceComplete != 0 || targetDead : releaseDue) ? 1 : 0);
            }
        }

        // Ready attackers release and the rest queue again, both in the
        // order they were queued.
        [BurstCompile]
        private struct CountAnimationResultsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Active;
            [ReadOnly] public NativeArray<byte> IsReady;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatReleaseQueued> Queued;
            public NativeArray<int> ReadyCounts;
            public NativeArray<int> ContinuingCounts;

            public void Execute(int batch)
            {
                int ready = 0, continuing = 0;
                int end = math.min(Active.Length, (batch + 1) * CollectBatch);
                for (int index = batch * CollectBatch; index < end; index++)
                {
                    if (IsReady[index] != 0) ready++;
                    else
                    {
                        Queued.SetComponentEnabled(Active[index], true);
                        continuing++;
                    }
                }
                ReadyCounts[batch] = ready;
                ContinuingCounts[batch] = continuing;
            }
        }

        [BurstCompile]
        private struct WriteAnimationResultsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Active;
            [ReadOnly] public NativeArray<byte> IsReady;
            [ReadOnly] public NativeArray<int> ReadyOffsets;
            [ReadOnly] public NativeArray<int> ContinuingOffsets;
            [NativeDisableParallelForRestriction] public NativeArray<Entity> Ready;
            [NativeDisableParallelForRestriction] public NativeArray<C3CombatReleaseWork> Continuing;

            public void Execute(int batch)
            {
                int ready = ReadyOffsets[batch], continuing = ContinuingOffsets[batch];
                int end = math.min(Active.Length, (batch + 1) * CollectBatch);
                for (int index = batch * CollectBatch; index < end; index++)
                {
                    if (IsReady[index] != 0) Ready[ready++] = Active[index];
                    else Continuing[continuing++] = new C3CombatReleaseWork { Entity = Active[index] };
                }
            }
        }

        // The attack plays on the unit's ACL cursor (C3CombatTurnSystem
        // starts it): callbacks due now first, then the frames this tick's
        // credit buys at the weapon's interval.
        private static bool AdvanceReleaseContract(
            ref C3CombatRuntime runtime,
            ref C3WeaponMountBlob weapon,
            ref C3AnimationCyclesBlob animationCycles,
            ref C3AnimationCursor cursor,
            ulong tick)
        {
            if (weapon.ReleaseKind == C3WeaponReleaseKind.StateTransition)
            {
                runtime.AnimationReleaseReached = 1;
                runtime.AnimationSequenceComplete = 1;
                return true;
            }

            bool releaseDue = Play(ref runtime, ref animationCycles, ref cursor, 0);
            if (runtime.StartTick >= tick || runtime.AnimationSequenceComplete != 0)
                return releaseDue;
            int advances = C3AnimationFrames.ConsumeFrameAdvances(
                ref runtime.AnimationFrameCreditMilliseconds32,
                weapon.AnimationIntervalMilliseconds);
            return advances != 0 && Play(ref runtime, ref animationCycles, ref cursor, advances) || releaseDue;
        }

        private static bool Play(ref C3CombatRuntime runtime, ref C3AnimationCyclesBlob animationCycles, ref C3AnimationCursor cursor, int frames)
        {
            bool releaseDue = false;
            for (int guard = 0; guard < 16 && runtime.AnimationSequenceComplete == 0; guard++)
            {
                C3AnimationEvents events = C3AnimationCycles.Advance(ref animationCycles, ref cursor, ref frames);
                if ((events & C3AnimationEvents.Attack) != 0)
                {
                    if (runtime.AnimationReleaseReached != 0)
                        throw new InvalidOperationException("ACL release callback was reached twice.");
                    runtime.AnimationReleaseReached = 1;
                    releaseDue = true;
                    continue;
                }

                if ((events & C3AnimationEvents.AttackEnd) != 0 ||
                    (events & C3AnimationEvents.CycleEnd) != 0 && runtime.AnimationReleaseReached != 0)
                {
                    runtime.AnimationSequenceComplete = 1;
                    break;
                }

                if (frames == 0 || cursor.Cycle < 0) break;
            }

            if (cursor.Cycle < 0)
            {
                // A model without the attack cycle releases at once.
                releaseDue |= runtime.AnimationReleaseReached == 0;
                runtime.AnimationReleaseReached = 1;
                runtime.AnimationSequenceComplete = 1;
            }

            return releaseDue;
        }
    }
}
