// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    // Plays every unit's ACL on the authority: switches to the state the unit
    // script would (C3AnimationCycles.Select) and advances it, so a transition holds the
    // unit still where its ACL does (C3UnitDeparture). Combat switches to and
    // advances its attacks itself (C3CombatTurnSystem, C3CombatReleaseSystem).
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3UnitSystem))]
    [UpdateBefore(typeof(C3SurfaceGatherDecisionSystem))]
    public partial struct C3AnimationStateSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<C3NationUnitCatalogReference>();
            state.RequireForUpdate<C3SimulationClock>();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            BlobAssetReference<C3NationUnitCatalogBlob> catalog =
                SystemAPI.GetSingleton<C3NationUnitCatalogReference>().Blob;
            if (!catalog.IsCreated) return;
            new PlayJob
            {
                Catalog = catalog,
                Combat = SystemAPI.GetComponentLookup<C3CombatRuntime>(true),
                Cargo = SystemAPI.GetComponentLookup<C3SurfaceWorkerCargo>(true),
                Goals = SystemAPI.GetComponentLookup<C3NavigationGoal>(true)
            }.ScheduleParallel();
        }

        [BurstCompile]
        private partial struct PlayJob : IJobEntity
        {
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Combat;
            [ReadOnly] public ComponentLookup<C3SurfaceWorkerCargo> Cargo;
            // A move order's goal: the unit walks from the tick it is given,
            // before its activity says so.
            [ReadOnly] public ComponentLookup<C3NavigationGoal> Goals;

            private void Execute(Entity entity, ref C3AnimationRuntime runtime, in C3UnitActivity activity,
                in C3NationUnitIndex index, in C3LifeState life)
            {
                runtime.Events = C3AnimationEvents.None;
                if (!life.IsAlive || !index.IsResolved || index.BlobArrayIndex >= Catalog.Value.NationUnits.Length)
                    return;
                ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(index.BlobArrayIndex);
                ref C3AnimationCyclesBlob animationCycles = ref definition.AnimationCycles;
                if (animationCycles.Cycles.Length == 0) return;
                bool hasCombat = Combat.TryGetComponent(entity, out C3CombatRuntime combat);
                // An attack plays on until its end callback.
                if (C3AnimationCycles.IsAttack(runtime.Cursor.State) && hasCombat &&
                    (combat.Phase == C3CombatPhase.WindingUp ||
                     combat.Phase == C3CombatPhase.Recovering && combat.AnimationSequenceComplete == 0))
                    return;

                C3AnimationCycleState work = activity.Kind switch
                {
                    C3UnitActivityKind.GatheringWood => C3AnimationCycleState.WorkWood,
                    C3UnitActivityKind.GatheringStone => C3AnimationCycleState.WorkStone,
                    C3UnitActivityKind.GatheringFood => C3AnimationCycleState.WorkFood,
                    C3UnitActivityKind.Building => C3AnimationCycleState.Construct,
                    _ => C3AnimationCycleState.None
                };
                C3AnimationCycleState carrying = C3AnimationCycleState.None;
                if (Cargo.TryGetComponent(entity, out C3SurfaceWorkerCargo cargo) &&
                    Cargo.IsComponentEnabled(entity) && !cargo.IsEmpty)
                    carrying = cargo.Kind switch
                    {
                        C3ResourceKind.Food => C3AnimationCycleState.IdleFood,
                        C3ResourceKind.Wood => C3AnimationCycleState.IdleWood,
                        _ => C3AnimationCycleState.IdleStone
                    };
                bool moving = activity.Kind is C3UnitActivityKind.Navigating or C3UnitActivityKind.LeavingInterior ||
                    Goals.HasComponent(entity) && Goals.IsComponentEnabled(entity) ||
                    hasCombat && C3AnimationCycles.CombatWalks(combat.Phase, activity.Kind == C3UnitActivityKind.Idle);
                // A charge draws its weapon as it starts: walk{slot} from walk
                // holds the unit while prepare{slot} plays (infantry.acl).
                byte stance = !hasCombat ? (byte)0
                    : combat.ChargeReadyTick != 0 ? (byte)(combat.WeaponSlot + 1)
                    : combat.ReadySlot;
                C3AnimationCycleState target = C3AnimationCycles.Select(ref animationCycles, moving, work, carrying, stance, runtime.Cursor.State);
                if (C3AnimationCycles.Switch(ref animationCycles, ref runtime, target)) runtime.FrameCreditMilliseconds32 = 0;
                if (hasCombat && combat.Phase == C3CombatPhase.Approaching) runtime.Cursor.Unfactored = 0;
                int frames = C3AnimationFrames.ConsumeFrameAdvances(ref runtime.FrameCreditMilliseconds32,
                    C3AnimationCycles.IntervalMilliseconds(ref animationCycles, runtime.Cursor, definition.WalkAnimationRate));
                runtime.Events |= C3AnimationCycles.Play(ref animationCycles, ref runtime.Cursor, ref frames);
            }
        }
    }
}
