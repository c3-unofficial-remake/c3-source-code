// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    public partial class C3MineSystem
    {
        private void AccumulateProduction(C3SimulationClock clock)
        {
            int incomeDivisor = C3WorldCatalogAccess.Get(EntityManager).Rules.ResourceIncomeDivisor;
            goldIncomeByPlayer.Clear();
            ironIncomeByPlayer.Clear();
            coalIncomeByPlayer.Clear();
            using var production = new NativeList<MineIncome>(mines.CalculateEntityCount(), Allocator.TempJob);
            var job = new CollectProductionJob { Production = production };
            Dependency.Complete();
            job.Run(mines);
            foreach (MineIncome produced in production)
            {
                Dictionary<uint, long> income = produced.Kind switch
                {
                    C3ResourceDepositKind.Gold => goldIncomeByPlayer,
                    C3ResourceDepositKind.Iron => ironIncomeByPlayer,
                    C3ResourceDepositKind.Coal => coalIncomeByPlayer,
                    _ => throw new ArgumentOutOfRangeException()
                };
                income.TryGetValue(produced.Owner, out long current);
                income[produced.Owner] = checked(current + produced.Amount);
            }

            using NativeArray<Entity> ledgerEntities = ledgers.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in ledgerEntities)
            {
                C3PlayerResourceLedger ledger = EntityManager.GetComponentData<
                    C3PlayerResourceLedger>(entity);
                DynamicBuffer<C3ResourceDeliveryRequest> deliveries =
                    EntityManager.GetBuffer<C3ResourceDeliveryRequest>(entity);
                if (!EntityManager.HasComponent<C3MineIncomeAccumulator>(entity))
                {
                    EntityManager.AddComponentData(entity, new C3MineIncomeAccumulator
                    {
                        LastTick = clock.Tick
                    });
                    continue;
                }

                C3MineIncomeAccumulator accumulator = EntityManager
                    .GetComponentData<C3MineIncomeAccumulator>(entity);
                if (clock.Tick < accumulator.LastTick)
                {
                    throw new InvalidOperationException(
                        "The mine income clock moved backwards.");
                }

                ulong deltaTicks = clock.Tick - accumulator.LastTick;
                if (deltaTicks == 0)
                {
                    continue;
                }

                int gold = Credit(
                    C3ResourceKind.Gold,
                    goldIncomeByPlayer.GetValueOrDefault(ledger.PlayerSlot),
                    deltaTicks,
                    clock.TicksPerSecond,
                    incomeDivisor,
                    ref accumulator.GoldRemainder);
                int iron = Credit(
                    C3ResourceKind.Iron,
                    ironIncomeByPlayer.GetValueOrDefault(ledger.PlayerSlot),
                    deltaTicks,
                    clock.TicksPerSecond,
                    incomeDivisor,
                    ref accumulator.IronRemainder);
                int coal = Credit(
                    C3ResourceKind.Coal,
                    coalIncomeByPlayer.GetValueOrDefault(ledger.PlayerSlot),
                    deltaTicks,
                    clock.TicksPerSecond,
                    incomeDivisor,
                    ref accumulator.CoalRemainder);
                accumulator.GoldIncome = goldIncomeByPlayer.GetValueOrDefault(ledger.PlayerSlot);
                accumulator.LastTick = clock.Tick;
                if (gold > 0)
                {
                    deliveries.Add(new C3ResourceDeliveryRequest
                    {
                        Source = C3ResourceStatistic.Mined,
                        Kind = C3ResourceKind.Gold,
                        Amount = gold
                    });
                }
                if (iron > 0)
                {
                    deliveries.Add(new C3ResourceDeliveryRequest
                    {
                        Source = C3ResourceStatistic.Mined,
                        Kind = C3ResourceKind.Iron,
                        Amount = iron
                    });
                }
                if (coal > 0)
                {
                    deliveries.Add(new C3ResourceDeliveryRequest
                    {
                        Source = C3ResourceStatistic.Mined,
                        Kind = C3ResourceKind.Coal,
                        Amount = coal
                    });
                }
                EntityManager.SetComponentData(entity, accumulator);
            }
        }

        private struct MineIncome
        {
            public uint Owner;
            public C3ResourceDepositKind Kind;
            public long Amount;
        }

        [BurstCompile]
        private partial struct CollectProductionJob : IJobEntity
        {
            public NativeList<MineIncome> Production;

            private void Execute(in C3LifeState life, in C3ConstructionSite site,
                in C3MineRuntime runtime, in WorldEntityOwner owner,
                in DynamicBuffer<C3MineOccupant> occupants)
            {
                if (!life.IsAlive || site.Status != C3ConstructionStatus.Complete ||
                    occupants.Length == 0)
                    return;

                // One int product fits in a long. The ordered managed reduction
                // retains checked overflow for the sum and fixed-point credit.
                Production.AddNoResize(new MineIncome
                {
                    Owner = owner.SlotId.Value,
                    Kind = runtime.ResourceKind,
                    Amount = (long)occupants.Length * runtime.Produce
                });
            }
        }

        private static int Credit(
            C3ResourceKind kind,
            long rawIncome,
            ulong deltaTicks,
            ushort ticksPerSecond,
            int incomeDivisor,
            ref int remainder)
        {
            if (ticksPerSecond == 0)
            {
                throw new InvalidOperationException(
                    "The mine income clock has no tick rate.");
            }

            long bank = checked(
                remainder + rawIncome *
                C3AuthoredTime.AuthoredFramesPerSecond *
                checked((long)deltaTicks));
            long denominator = checked(
                incomeDivisor * (long)ticksPerSecond);
            long whole = bank / denominator;
            remainder = checked((int)(bank % denominator));
            if (whole > 0)
            {
                return checked((int)whole);
            }

            return 0;
        }
    }
}
