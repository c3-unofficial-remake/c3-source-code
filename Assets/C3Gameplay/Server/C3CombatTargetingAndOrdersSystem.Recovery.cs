// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    public partial class C3CombatDecisionSystem
    {
        private partial struct DecideJob
        {
            private void CompleteAttack(
                Entity entity,
                DynamicBuffer<C3UnitOrder> orders)
            {
                if (orders.Length > 0 &&
                    orders[0].Kind == C3UnitOrderKind.Attack)
                {
                    CompleteHead(entity);
                }
            }

            private void SetIdle(Entity entity, C3CombatRuntime runtime)
            {
                C3CombatReadyStance.FinishCharge(ref runtime, Tick);
                runtime.ChargeStartTick = 0;
                runtime.ChargeReadyTick = 0;
                runtime.Phase = C3CombatPhase.Idle;
                runtime.ReleaseState = C3CombatReleaseState.None;
                runtime.TargetEntityId = 0;
                runtime.StartTick = 0;
                runtime.ReleaseTick = 0;
                runtime.EndTick = 0;
                runtime.AnimationReleaseReached = 0;
                runtime.AnimationSequenceComplete = 1;
                Runtimes[entity] = runtime;
                MarkCombatReplication(
                    entity,
                    Tick);
                SetActivity(entity,
                    C3UnitActivityKind.Idle);
            }
        }
    }
}
