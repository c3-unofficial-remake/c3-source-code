// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Objects;
using C3World;
using C3Navigation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal struct C3ScheduledProductionCommand : IComponentData
    {
        public uint PlayerSlot;
        public C3ProductionCommandKind Kind;
        public ulong ProducerEntityId;
        public C3NationUnitIndex Product;
        public int Amount;
        public float2 RallyPoint;
    }

    // Terminal server fact used to mark the replicated activity transition
    // that unlocks a newborn on clients.
    internal struct C3ProductionExitCompleted : IComponentData
    {
    }

    // The rally point a producer's births copy, recomputed around
    // whoever stands on it at NextUpdateTick.
    [C3Catalogs.C3ScriptComponent]
    internal struct C3ProductionRallyState : IComponentData
    {
        public float2 Position;
        public double NextUpdateTick;
    }

    internal static class C3AuthorityProductionIngress
    {
        public static bool TryEnqueue(
            EntityManager entityManager,
            uint playerSlot,
            C3ProductionCommand command,
            ulong tick,
            ref C3AuthorityCommandSequence sequence, C3ReplyAddress reply = default)
        {
            if (!Enum.IsDefined(typeof(C3ProductionCommandKind), command.Kind) ||
                sequence.Next > ulong.MaxValue - (ulong)command.Producers.Length)
            {
                return false;
            }

            C3NationUnitIndex product = C3WorldCatalogAccess.Get(entityManager).Match.IndexOrNone(command.Product);
            for (int index = 0; index < command.Producers.Length; index++)
            {
                C3ScheduledCommands.Enqueue(
                    entityManager,
                    tick,
                    ref sequence,
                    C3AuthorityCommandKind.Production,
                    new C3ScheduledProductionCommand
                    {
                        PlayerSlot = playerSlot,
                        Kind = command.Kind,
                        ProducerEntityId = command.Producers[index].Value,
                        Product = product,
                        Amount = command.Amounts[index],
                        RallyPoint = command.RallyPoint
                    }, reply: reply);
            }
            return true;
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(C3AuthorityCommandExecutionSystem))]
    [UpdateBefore(typeof(C3UnitSimulationGroup))]
    public partial class C3ProductionSystem : SystemBase, IC3SnapshotSection
    {
        private EntityQuery producers;
        private EntityQuery entityIds;
        private readonly HashSet<Entity> nearPort = new();

        protected override void OnCreate()
        {
            entityIds = C3ObjectSpawner.IdSequence(EntityManager);
            producers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner, C3Building,
                    C3ConstructionSite, C3LifeState, C3NationUnitIndex,
                    C3ProductionOrder>()
                .Build(this);

            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            AdvanceQueues(clock);
            UpdateRallyPoints(clock);
        }

        internal C3EconomyBlockReason Apply(C3ScheduledProductionCommand command, Entity producer, ulong tick)
        {
            if (command.Kind == C3ProductionCommandKind.Unload ||
                command.Kind == C3ProductionCommandKind.UnloadAll && producer != Entity.Null &&
                EntityManager.HasBuffer<C3TransportUnloadRequest>(producer))
            {
                if (producer == Entity.Null ||
                    command.Kind == C3ProductionCommandKind.Unload &&
                    !EntityManager.HasBuffer<C3TransportUnloadRequest>(producer) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(producer).SlotId.Value != command.PlayerSlot)
                {
                    return C3EconomyBlockReason.Disabled;
                }

                EntityManager.GetBuffer<C3TransportUnloadRequest>(producer).Add(new C3TransportUnloadRequest
                {
                    Product = command.Kind == C3ProductionCommandKind.Unload
                        ? command.Product
                        : default,
                    Amount = command.Kind == C3ProductionCommandKind.Unload ? command.Amount : -1
                });
                return C3EconomyBlockReason.None;
            }

            if (producer == Entity.Null ||
                !CanControlProducer(producer, command.PlayerSlot))
            {
                return C3EconomyBlockReason.Disabled;
            }

            if (command.Kind != C3ProductionCommandKind.SetRallyPoint &&
                EntityManager.GetComponentData<C3ConstructionSite>(producer).Status != C3ConstructionStatus.Complete)
                return C3EconomyBlockReason.Disabled;

            if (command.Kind is C3ProductionCommandKind.OpenGate or C3ProductionCommandKind.CloseGate)
            {
                if (!EntityManager.HasComponent<C3Gate>(producer)) return C3EconomyBlockReason.Disabled;
                C3WallAuthority.SetGateOpen(EntityManager, producer,
                    command.Kind == C3ProductionCommandKind.OpenGate, tick);
                return C3EconomyBlockReason.None;
            }

            if (command.Kind == C3ProductionCommandKind.UnloadAll)
            {
                if (!EntityManager.HasBuffer<C3MineOccupant>(producer)) return C3EconomyBlockReason.Disabled;
                ReleaseMineWorkers(producer, C3MatchRules.MaximumWorldObjects, default);
                return C3EconomyBlockReason.None;
            }

            if (command.Kind == C3ProductionCommandKind.ReleaseMineWorkers)
            {
                ReleaseMineWorkers(producer, command.Amount, command.Product);
                return C3EconomyBlockReason.None;
            }

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            C3NationUnitId producerId = C3WorldCatalogAccess.IdOf(EntityManager, producer);
            if (command.Kind == C3ProductionCommandKind.SetRallyPoint)
            {
                if (!catalogs.NationUnits.TryGet(producerId, out var building) || !building.Definition.CanSetRally)
                    return C3EconomyBlockReason.Disabled;
                SetRallyPoint(producer, command.RallyPoint, tick);
                return C3EconomyBlockReason.None;
            }
            if (!catalogs.Production.TryGetProducer(producerId,
                    out C3ProductionProducer? definition) ||
                !EntityManager.HasBuffer<C3ProductionOrder>(producer))
            {
                return C3EconomyBlockReason.Disabled;
            }

            switch (command.Kind)
            {
                case C3ProductionCommandKind.Enqueue:
                    return Enqueue(producer, definition, C3WorldCatalogAccess.Get(EntityManager).Match.IdOrNone(command.Product),
                        command.Amount, command.PlayerSlot, tick);
                case C3ProductionCommandKind.Cancel:
                    Cancel(producer, definition, C3WorldCatalogAccess.Get(EntityManager).Match.IdOrNone(command.Product),
                        command.Amount, tick);
                    break;
            }
            return C3EconomyBlockReason.None;
        }

        private bool CanControlProducer(Entity producer, uint playerSlot) =>
            EntityManager.Exists(producer) &&
            EntityManager.HasComponent<C3Building>(producer) &&
            EntityManager.HasComponent<C3ConstructionSite>(producer) &&
            EntityManager.HasComponent<C3LifeState>(producer) &&
            EntityManager.GetComponentData<C3LifeState>(producer).IsAlive &&
            EntityManager.HasComponent<WorldEntityOwner>(producer) &&
            EntityManager.GetComponentData<WorldEntityOwner>(producer).SlotId.Value ==
                playerSlot;

        private C3EconomyBlockReason Enqueue(
            Entity producer,
            C3ProductionProducer definition,
            C3NationUnitId product,
            int amount,
            uint playerSlot,
            ulong tick)
        {
            C3ProductionOption? option = FindOption(definition, product);
            if (option == null || amount == 0 || amount < -1 ||
                amount > SystemAPI.GetSingleton<C3WorldLimits>().ObjectLimit)
            {
                return C3EconomyBlockReason.Disabled;
            }

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, playerSlot,
                    out _, out C3PlayerEconomyState economy)) return C3EconomyBlockReason.Disabled;
            var access = C3EconomyRules.ObjectAccess(economy, catalogs, product, option.UnitLockId, option.UnitLockCount);
            C3NationUnitIndex productIndex = catalogs.Match.Index(product);
            if (access == C3EconomyBlockReason.QuantityLimit || access == C3EconomyBlockReason.ArtilleryLimit && amount == -1)
                access = C3EconomyRules.Prerequisites(economy, catalogs.Research, catalogs.Economy.Get(product).Prerequisites);
            if (access != C3EconomyBlockReason.None) return access;
            int countSnapshot = economy.Count(product).All;
            IReadOnlyList<C3ResourceCost> price = C3EconomyRules.CurrentPrice(economy, catalogs, product);
            if (option.Kind == C3ProductionKind.Field &&
                (!TryGetLedger(playerSlot, out Entity fieldLedger) ||
                 !EntityManager.GetComponentData<C3PlayerResourceLedger>(fieldLedger).CanAfford(price)))
            {
                return C3EconomyBlockReason.InsufficientResources;
            }

            DynamicBuffer<C3ProductionOrder> queue = EntityManager.GetBuffer<
                C3ProductionOrder>(producer);
            if (amount == -1)
            {
                for (int index = queue.Length - 1; index >= 0; index--)
                {
                    C3ProductionOrder order = queue[index];
                    if (order.Product.Value != productIndex.Value)
                    {
                        continue;
                    }

                    if (order.Amount == -1)
                    {
                        return C3EconomyBlockReason.Disabled;
                    }

                    // The original's repeat selection converts an existing
                    // finite order. Only its in-progress unit remains prepaid.
                    int refundable = order.Amount -
                        (option.Kind == C3ProductionKind.Field || order.ProgressSeconds > 0f ? 1 : 0);
                    if (refundable > 0)
                    {
                        Refund(order, refundable, tick);
                    }

                    order.Amount = -1;
                    queue[index] = order;
                    MarkProductionDirty(producer, tick);
                    return C3EconomyBlockReason.None;
                }

                queue.Add(new C3ProductionOrder
                {
                    Product = productIndex,
                    Amount = -1,
                    PriceCountSnapshot = countSnapshot,
                    PaidByPlayerSlot = playerSlot
                });
                MarkProductionDirty(producer, tick);
                return C3EconomyBlockReason.None;
            }

            foreach (C3ProductionOrder order in queue)
            {
                if (order.Product.Value == productIndex.Value && order.Amount == -1)
                {
                    // The original's orders cannot coexist with a repeat order
                    // for the same product.
                    return C3EconomyBlockReason.Disabled;
                }
            }

            if (!TryGetLedger(playerSlot, out Entity ledgerEntity))
            {
                return C3EconomyBlockReason.Disabled;
            }

            bool fixedPrice = catalogs.Economy.Get(product).CostPercent is 0 or 100;
            FixedList32Bytes<int> paid = PaidPer(price);
            int mergeIndex = FindFiniteOrder(queue, productIndex, countSnapshot, fixedPrice, paid);
            if (mergeIndex >= 0 && queue[mergeIndex].Amount > C3MatchRules.MaximumWorldObjects - amount)
                return C3EconomyBlockReason.Disabled;
            C3PlayerResourceLedger ledger = EntityManager.GetComponentData<
                C3PlayerResourceLedger>(ledgerEntity);
            int accepted = 0;
            // The original's UI batches call OrderProduce once per item. A new field
            // order is free; every finite addition to that order pays its price.
            bool freeFirstField = option.Kind == C3ProductionKind.Field && mergeIndex < 0;
            if (freeFirstField)
            {
                accepted = 1;
            }
            accepted += ledger.DebitBatch(price, amount - accepted);
            if (accepted == 0)
            {
                return C3EconomyBlockReason.InsufficientResources;
            }

            if (accepted > (freeFirstField ? 1 : 0))
            {
                foreach (C3ResourceCost cost in price)
                    economy.Statistics.ChangeResource(option.Kind == C3ProductionKind.Field ? C3ResourceStatistic.Buildings :
                        C3ResourceStatistic.Units, cost.Kind, (long)cost.Amount * (accepted - (freeFirstField ? 1 : 0)));
                EntityManager.SetComponentData(ledgerEntity, ledger);
                MarkLedgerDirty(ledgerEntity, tick);
            }
            if (mergeIndex >= 0)
            {
                C3ProductionOrder order = queue[mergeIndex];
                order.Amount = checked(order.Amount + accepted);
                queue[mergeIndex] = order;
            }
            else
            {
                queue.Add(new C3ProductionOrder
                {
                    Product = productIndex,
                    Amount = accepted,
                    PaidByPlayerSlot = playerSlot,
                    PriceCountSnapshot = countSnapshot,
                    PaidPrice = paid,
                    IsField = option.Kind == C3ProductionKind.Field
                });
            }

            // The original's admission stops at the first unaffordable finite item.
            MarkProductionDirty(producer, tick);
            return C3EconomyBlockReason.None;
        }

        private void Cancel(
            Entity producer,
            C3ProductionProducer definition,
            C3NationUnitId product,
            int amount,
            ulong tick)
        {
            if (amount == 0 || amount < -1)
            {
                return;
            }

            DynamicBuffer<C3ProductionOrder> queue = EntityManager.GetBuffer<
                C3ProductionOrder>(producer);
            C3ProductionOption? option = FindOption(definition, product);
            if (option == null)
            {
                return;
            }
            uint productIndex = C3WorldCatalogAccess.Get(EntityManager).Match.Index(product).Value;
            if (amount == -1)
            {
                for (int index = queue.Length - 1; index >= 0; index--)
                {
                    if (queue[index].Product.Value == productIndex &&
                        queue[index].Amount == -1)
                    {
                        if (queue[index].ProgressSeconds > 0f)
                        {
                            Refund(queue[index], 1, tick);
                        }
                        queue.RemoveAt(index);
                        MarkProductionDirty(producer, tick);
                        return;
                    }
                }
                return;
            }

            bool changed = false;
            int remaining = amount;
            for (int index = queue.Length - 1; index >= 0;
                 index--)
            {
                if (remaining == 0) break;
                C3ProductionOrder order = queue[index];
                if (order.Product.Value != productIndex || order.Amount <= 0)
                {
                    continue;
                }

                int cancelled = math.min(remaining, order.Amount);
                // A field order has one free entry. Return paid merges first;
                // canceling the final free entry cannot create gold.
                int refundable = option.Kind == C3ProductionKind.Field
                    ? math.min(cancelled, order.Amount - 1) : cancelled;
                Refund(order, refundable, tick);
                order.Amount -= cancelled;
                remaining -= cancelled;
                changed = true;
                if (order.Amount == 0)
                {
                    queue.RemoveAt(index);
                }
                else
                {
                    queue[index] = order;
                }
            }

            if (changed)
            {
                MarkProductionDirty(producer, tick);
            }
        }

        private void SetRallyPoint(
            Entity producer,
            float2 rallyPoint,
            ulong tick)
        {
            if (!math.all(math.isfinite(rallyPoint)))
            {
                return;
            }

            if (EntityManager.HasComponent<C3RallyPoint>(producer))
            {
                EntityManager.SetComponentData(producer, new C3RallyPoint
                {
                    Position = rallyPoint
                });
            }
            else
            {
                EntityManager.AddComponentData(producer, new C3RallyPoint
                {
                    Position = rallyPoint
                });
            }
            if (EntityManager.HasComponent<C3ProductionRallyState>(producer))
            {
                C3ProductionRallyState state = EntityManager.GetComponentData<C3ProductionRallyState>(producer);
                state.Position = rallyPoint;
                EntityManager.SetComponentData(producer, state);
            }
            MarkProductionDirty(producer, tick);
        }

        private float2 StoredRallyPoint(Entity producer) =>
            EntityManager.HasComponent<C3ProductionRallyState>(producer)
                ? EntityManager.GetComponentData<C3ProductionRallyState>(producer).Position
                : EntityManager.GetComponentData<C3RallyPoint>(producer).Position;

        private struct DueRallyUpdate
        {
            public Entity Building;
            public float2 Rally;
        }

        private void UpdateRallyPoints(C3SimulationClock clock)
        {
            C3NationUnitCatalog gameplay = C3WorldCatalogAccess.Get(EntityManager).NationUnits;
            using NativeArray<Entity> buildings = producers.ToEntityArray(Allocator.Temp);
            using var due = new NativeList<DueRallyUpdate>(buildings.Length, Allocator.TempJob);
            foreach (Entity building in buildings)
            {
                if (!EntityManager.GetComponentData<C3LifeState>(building).IsAlive ||
                    EntityManager.GetComponentData<C3ConstructionSite>(building).Status != C3ConstructionStatus.Complete ||
                    !gameplay.TryGet(C3WorldCatalogAccess.IdOf(EntityManager, building), out var definition) ||
                    !definition.Definition.CanSetRally || definition.Definition.Usage is C3ObjectUsage.Center or C3ObjectUsage.Port ||
                    definition.Definition.Combat.DecisionIntervalMilliseconds <= 0) continue;
                // Every 31st pass of the building's state machine.
                double step = 31d * (definition.Definition.Combat.DecisionIntervalMilliseconds / 1000f) * clock.TicksPerSecond;

                if (!EntityManager.HasComponent<C3ProductionRallyState>(building))
                    EntityManager.AddComponentData(building, new C3ProductionRallyState
                    {
                        Position = EntityManager.HasComponent<C3RallyPoint>(building)
                            ? EntityManager.GetComponentData<C3RallyPoint>(building).Position : default,
                        NextUpdateTick = clock.Tick
                    });
                C3ProductionRallyState state = EntityManager.GetComponentData<C3ProductionRallyState>(building);
                if (clock.Tick < state.NextUpdateTick) continue;
                if (EntityManager.HasComponent<C3RallyPoint>(building))
                {
                    due.Add(new DueRallyUpdate
                    {
                        Building = building,
                        Rally = EntityManager.GetComponentData<C3RallyPoint>(building).Position
                    });
                }
                // Keep the fractional authority-tick phase instead of rounding
                // each original 31-pass period independently.
                state.NextUpdateTick += step;
                EntityManager.SetComponentData(building, state);
            }

            if (due.Length == 0) return;
            C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
            C3NavigationDynamicTags tags = World.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags;
            C3UnitSpatialIndex spatial = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;
            Dependency.Complete();
            var job = new UpdateRallyPointsJob
            {
                Due = due.AsArray(),
                Map = map.Blob,
                Tags = tags,
                FineCells = spatial.Grid.cells,
                TargetCells = spatial.TargetCells,
                Entries = spatial.Grid.entries,
                Clock = clock,
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Transforms = GetComponentLookup<LocalTransform>(true),
                Bodies = GetComponentLookup<C3UnitCollisionBody>(true),
                Lives = GetComponentLookup<C3LifeState>(true),
                IdleStates = GetComponentLookup<C3IdleDisperseState>(true),
                RallyStates = GetComponentLookup<C3ProductionRallyState>(false)
            };
            if (C3SimulationDeterminism.ForceSequential(EntityManager) || due.Length < 4)
                job.Run(due.Length);
            else
                job.Schedule(due.Length, 1).Complete();
        }

        [BurstCompile]
        private struct UpdateRallyPointsJob : IJobParallelFor
        {
            private const int MaskSide = 48;
            private const int MaskHalf = MaskSide / 2;
            private const int MaskWords = (MaskSide * MaskSide + 63) / 64;

            [ReadOnly] public NativeArray<DueRallyUpdate> Due;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
            [ReadOnly] public C3NavigationDynamicTags Tags;
            [ReadOnly] public C3UnitSpatialCells FineCells;
            [ReadOnly] public C3UnitSpatialTargetCells TargetCells;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialIndex.C3UnitSpatialEntry> Entries;
            public C3SimulationClock Clock;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3UnitCollisionBody> Bodies;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<C3IdleDisperseState> IdleStates;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3ProductionRallyState> RallyStates;

            public void Execute(int index)
            {
                DueRallyUpdate item = Due[index];
                if (!TryFindRallyPosition(item.Building, item.Rally, out float2 position)) return;
                C3ProductionRallyState state = RallyStates[item.Building];
                state.Position = position;
                RallyStates[item.Building] = state;
            }

            private bool TryFindRallyPosition(Entity building, float2 rally, out float2 position)
            {
                ref C3NavigationMapBlob map = ref Map.Value;
                float2 halfSize = new float2(map.Width, map.Height) * map.CellSize * 0.5f;
                var random = C3Fleet.Random(Identities[building].Id.Value, Clock.Tick);
                bool blocked = !C3IdleDisperseGrid.IsOpen(ref map, Tags, rally);
                int bodies = 0;
                int standing = 0;
                ulong standingTicks = 3ul * Clock.TicksPerSecond;
                var seen = new NativeHashSet<Entity>(16, Allocator.Temp);
                var circleRange = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(rally - 1f, rally + 1f);
                for (int row = circleRange.Minimum.y; row <= circleRange.Maximum.y; row++)
                {
                    for (int column = circleRange.Minimum.x; column <= circleRange.Maximum.x; column++)
                    {
                        if (!FineCells.TryGetValue(C3UnitSpatialGrid.CellKey(new int2(column, row)),
                                out C3CollisionEntitySet cell))
                            continue;
                        foreach (Entity neighbor in cell)
                        {
                            if (!seen.Add(neighbor)) continue;
                            if (!Bodies.HasComponent(neighbor) || !Lives[neighbor].IsAlive ||
                                math.distance(Transforms[neighbor].Position.xz, rally) > 1f) continue;
                            bodies++;
                            if (IdleStates.TryGetComponent(neighbor, out C3IdleDisperseState idle) &&
                                idle.Standing && Clock.Tick - idle.StandingSinceTick >= standingTicks)
                                standing++;
                        }
                    }
                }
                seen.Dispose();

                position = rally;
                if (blocked || bodies > 1 && standing > 1)
                {
                    var standingBits = new NativeArray<ulong>(MaskWords, Allocator.Temp);
                    int2 maskOrigin = C3IdleDisperseGrid.Cell(rally, halfSize) - new int2(MaskHalf, MaskHalf);
                    var rectRange = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(rally - 14f, rally + 14f);
                    int2 firstTarget = C3UnitSpatialIndex.C3UnitSpatialTarget.First(rectRange);
                    int2 lastTarget = C3UnitSpatialIndex.C3UnitSpatialTarget.Last(rectRange);
                    for (int row = firstTarget.y; row <= lastTarget.y; row++)
                    {
                        for (int column = firstTarget.x; column <= lastTarget.x; column++)
                        {
                            var cell = new int2(column, row);
                            if (!TargetCells.TryGetCell(cell, out var list)) continue;
                            for (int i = 0; i < list.Length; i++)
                            {
                                var target = list[i];
                                if (math.any(math.max(target.FirstCell, firstTarget) != cell)) continue;
                                Entity neighbor = target.Entity;
                                if (!IdleStates.TryGetComponent(neighbor, out C3IdleDisperseState idle) ||
                                    !idle.Standing || Clock.Tick - idle.StandingSinceTick <= standingTicks ||
                                    !Lives[neighbor].IsAlive)
                                    continue;
                                var occupied = Entries[neighbor].Range;
                                if (!math.all(occupied.Minimum <= rectRange.Maximum) ||
                                    !math.all(occupied.Maximum >= rectRange.Minimum))
                                    continue;
                                int2 gridCell = C3IdleDisperseGrid.Cell(Transforms[neighbor].Position.xz, halfSize);
                                SetBit(standingBits, gridCell - maskOrigin);
                            }
                        }
                    }

                    int minimumIndex = random.NextInt(1, 9);
                    float2 center = rally;
                    if (!TryFindRallyCell(ref map, halfSize, maskOrigin, standingBits, center, minimumIndex, 2, out _))
                        center += math.normalizesafe(Transforms[building].Position.xz - center) * 1.6f;
                    if (TryFindRallyCell(ref map, halfSize, maskOrigin, standingBits, center, minimumIndex, 14, out int2 selectedCell))
                        position = (float2)selectedCell * C3IdleDisperseGrid.CellSize - halfSize +
                            random.NextFloat2() * C3IdleDisperseGrid.CellSize;
                    else
                        position = center + random.NextFloat2Direction() * 14f +
                            random.NextFloat2() * C3IdleDisperseGrid.CellSize;
                    standingBits.Dispose();
                    return C3IdleDisperseGrid.IsOpen(ref map, Tags, position);
                }
                if (bodies > 1) return false;
                position = rally + 0.5f - random.NextFloat2();
                return C3IdleDisperseGrid.IsOpen(ref map, Tags, position);
            }

            private static void SetBit(NativeArray<ulong> bits, int2 local)
            {
                if ((uint)local.x >= MaskSide || (uint)local.y >= MaskSide) return;
                int bit = local.y * MaskSide + local.x;
                bits[bit >> 6] |= 1UL << (bit & 63);
            }

            private static bool HasBit(NativeArray<ulong> bits, int2 local)
            {
                if ((uint)local.x >= MaskSide || (uint)local.y >= MaskSide) return false;
                int bit = local.y * MaskSide + local.x;
                return (bits[bit >> 6] & (1UL << (bit & 63))) != 0;
            }

            private bool TryFindRallyCell(ref C3NavigationMapBlob map, float2 halfSize, int2 maskOrigin,
                NativeArray<ulong> standingBits, float2 position, int minimumIndex, int radius, out int2 selected)
            {
                int2 center = C3IdleDisperseGrid.Cell(position, halfSize);
                int maximumIndex = (radius * 2 + 1) * (radius * 2 + 1) + 2 + (radius - 1) * 4;
                int index = 1;
                for (int ring = 1; ring <= radius; ring++)
                    for (int axis = 0; axis < 2; axis++)
                        for (int offset = -ring; offset <= ring; offset++)
                            for (int side = 0; side < 2; side++, index++)
                            {
                                // Original Y becomes Unity -Z at the boundary.
                                int2 delta = axis == 0 ? new int2(side == 0 ? -ring : ring, -offset)
                                    : new int2(offset, side == 0 ? ring : -ring);
                                selected = center + delta;
                                float2 corner = (float2)selected * C3IdleDisperseGrid.CellSize - halfSize;
                                if (index >= minimumIndex && index < maximumIndex && math.all(selected >= 0) &&
                                    !HasBit(standingBits, selected - maskOrigin) &&
                                    C3IdleDisperseGrid.IsOpen(ref map, Tags, corner)) return true;
                            }
                selected = default;
                return false;
            }
        }

        private void AdvanceQueues(C3SimulationClock clock)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            float deltaSeconds = 1f / math.max(1, clock.TicksPerSecond);
            int totalObjects = C3EconomyAuthority.TotalObjects(EntityManager);
            int objectLimit = SystemAPI.GetSingleton<C3WorldLimits>().ObjectLimit;
            using NativeArray<Entity> values = producers.ToEntityArray(Allocator.Temp);
            foreach (Entity producer in values)
            {
                DynamicBuffer<C3ProductionOrder> queue = EntityManager.GetBuffer<
                    C3ProductionOrder>(producer);
                uint owner = EntityManager.GetComponentData<WorldEntityOwner>(
                    producer).SlotId.Value;
                if (!EntityManager.GetComponentData<C3LifeState>(producer).IsAlive)
                {
                    RefundAll(producer, catalogs, clock.Tick);
                    continue;
                }

                if (EntityManager.GetComponentData<C3ConstructionSite>(producer)
                        .Status != C3ConstructionStatus.Complete ||
                    !catalogs.Production.TryGetProducer(C3WorldCatalogAccess.IdOf(EntityManager, producer),
                        out C3ProductionProducer? definition))
                {
                    StopProduction(producer, clock.Tick);
                    continue;
                }

                if (definition.IsPort)
                {
                    if (!EntityManager.HasComponent<C3PortWaterPoint>(producer))
                    {
                        StageWaterPoint(producer);
                        queue = EntityManager.GetBuffer<C3ProductionOrder>(producer);
                    }

                    if (EntityManager.GetComponentData<C3PortWaterPoint>(producer).Valid == 0)
                    {
                        StopProduction(producer, clock.Tick, C3ProductionStall.Held);
                        continue;
                    }
                }

                if (HasCapturedPaidOrder(queue, owner))
                {
                    RefundAll(producer, catalogs, clock.Tick);
                    continue;
                }

                if (EntityManager.HasComponent<C3ResearchHostState>(producer) &&
                    EntityManager.GetComponentData<C3ResearchHostState>(producer).IsWorking)
                {
                    StopProduction(producer, clock.Tick, C3ProductionStall.Held);
                    continue;
                }

                if (queue.Length == 0)
                {
                    StopProduction(producer, clock.Tick);
                    continue;
                }

                if (!C3EconomyAuthority.TryGetPlayer(EntityManager, owner,
                        out _, out C3PlayerEconomyState economy))
                {
                    StopProduction(producer, clock.Tick);
                    continue;
                }

                // Deliberately unlike the original, keep limited orders and
                // try the kinds behind them. Reset their item; finite orders
                // stay prepaid, repeats refund and repay.
                int skipped = 0;
                bool resetLimited = false;
                while (skipped < queue.Length)
                {
                    C3NationUnitId product = catalogs.NationUnits.DefinitionAt(queue[0].Product).Id;
                    C3ProductionOption? candidate = FindOption(definition, product);
                    if (candidate == null || C3EconomyRules.ObjectAccess(economy, catalogs, product,
                            candidate.UnitLockId, candidate.UnitLockCount) is not
                        (C3EconomyBlockReason.QuantityLimit or C3EconomyBlockReason.ArtilleryLimit)) break;
                    C3ProductionOrder limited = queue[0];
                    if (limited.Amount == -1 && limited.ProgressSeconds > 0f)
                    {
                        RefundPaid(limited, 1, clock.Tick);
                        queue = EntityManager.GetBuffer<C3ProductionOrder>(producer);
                        resetLimited = true;
                    }
                    resetLimited |= limited.ProgressSeconds != 0f || limited.ProgressSecondsPerTick != 0f;
                    limited.ProgressSeconds = limited.ProgressSecondsPerTick = 0f;
                    queue.RemoveAt(0);
                    queue.Add(limited);
                    skipped++;
                }
                bool allLimited = skipped == queue.Length;
                if (skipped > 0 && (!allLimited || resetLimited))
                {
                    MarkProductionDirty(producer, clock.Tick);
                    queue = EntityManager.GetBuffer<C3ProductionOrder>(producer);
                }
                if (allLimited)
                {
                    StopProduction(producer, clock.Tick, C3ProductionStall.QuantityLimit);
                    continue;
                }

                C3ProductionOrder head = queue[0];
                C3NationUnitId headProduct = catalogs.NationUnits.DefinitionAt(head.Product).Id;
                C3ProductionOption? option = FindOption(definition, headProduct);
                // A continued match may have turned the product's rule off
                // while it waited: an item not started yet is dropped before
                // anything else can hold it, and what it cost comes back (an
                // unpaid repeat cost nothing).
                if (option != null && head.ProgressSeconds <= 0f &&
                    C3EconomyAuthority.TryGetPlayer(EntityManager, owner, out _, out C3PlayerEconomyState waiting) &&
                    C3EconomyRules.ObjectAccess(waiting, catalogs, headProduct, option.UnitLockId,
                        option.UnitLockCount) == C3EconomyBlockReason.Disabled)
                {
                    if (head.Amount > 0) RefundPaid(head, head.Amount, clock.Tick);
                    queue.RemoveAt(0);
                    MarkProductionDirty(producer, clock.Tick);
                    continue;
                }
                if (option?.Kind == C3ProductionKind.Field)
                {
                    // The mill system executes these after construction and obstacle updates.
                    StopProduction(producer, clock.Tick);
                    continue;
                }
                if (option == null || option.DurationSeconds <= 0f)
                {
                    StopProduction(producer, clock.Tick);
                    continue;
                }

                // A port starts a ship only at a free water point, and moves
                // its own idle ship off it.
                if (definition.IsPort && head.ProgressSeconds <= 0f &&
                    !IsPortPlaceFree(producer, owner, clock.Tick))
                {
                    StopProduction(producer, clock.Tick, C3ProductionStall.Held);
                    continue;
                }

                // A unit waits for the world object limit and for housing, and
                // its owner is told while the order waits to start.
                bool worldFull = totalObjects >= objectLimit;
                if (worldFull || economy.Population >= economy.Housing)
                {
                    if (head.ProgressSeconds <= 0f)
                    {
                        NoticeWaiting(owner, producer, worldFull
                            ? C3GameplayEventKind.PopulationLimitReached
                            : C3GameplayEventKind.NotEnoughHousing, clock);
                    }

                    StopProduction(producer, clock.Tick, C3ProductionStall.Population);
                    continue;
                }

                if (head.Amount == -1 && head.ProgressSeconds <= 0f)
                {
                    if (!TryGetLedger(owner, out Entity ledgerEntity))
                    {
                        StopProduction(producer, clock.Tick);
                        continue;
                    }

                    C3PlayerResourceLedger ledger = EntityManager.GetComponentData<
                        C3PlayerResourceLedger>(ledgerEntity);
                    IReadOnlyList<C3ResourceCost> price = C3EconomyRules.CurrentPrice(economy, catalogs, headProduct);
                    bool foodReserveShort = false;
                    if (ledger.Food < catalogs.Rules.InfiniteOrderFoodReserve)
                    {
                        foreach (C3ResourceCost cost in price)
                            foodReserveShort |= cost.Kind == C3ResourceKind.Food && cost.Amount > 0;
                    }
                    if (!ledger.CanAfford(price) || foodReserveShort)
                    {
                        // The original's repeat waits at zero, retries next
                        // tick and tells its owner.
                        NoticeWaiting(owner, producer, C3GameplayEventKind.NotEnoughResources, clock, head.Product);
                        StopProduction(producer, clock.Tick, C3ProductionStall.Resources);
                        continue;
                    }

                    ledger.Debit(price);
                    foreach (C3ResourceCost cost in price)
                        economy.Statistics.ChangeResource(C3ResourceStatistic.Units, cost.Kind, cost.Amount);
                    EntityManager.SetComponentData(ledgerEntity, ledger);
                    MarkLedgerDirty(ledgerEntity, clock.Tick);
                    head.PaidByPlayerSlot = owner;
                    head.PriceCountSnapshot = economy.Count(headProduct).All;
                    head.PaidPrice = PaidPer(price);
                }

                if (SetStall(producer, C3ProductionStall.None)) MarkProductionDirty(producer, clock.Tick, queueChanged: false);
                queue = EntityManager.GetBuffer<C3ProductionOrder>(producer);
                // Progress counts authored seconds: build time research speeds
                // up the rest of the item.
                head.ProgressSecondsPerTick = deltaSeconds /
                    economy.DefinitionResearch(headProduct).BuildTimeFactor;
                head.ProgressSeconds += head.ProgressSecondsPerTick;
                if (head.ProgressSeconds < option.DurationSeconds)
                {
                    queue[0] = head;
                    MarkProductionDirty(producer, clock.Tick, queueChanged: false);
                    continue;
                }

                SpawnProduct(producer, definition, headProduct, owner, clock.Tick);
                totalObjects++;
                // Spawning is a structural change, so reacquire the producer
                // buffer before mutating the completed order.
                queue = EntityManager.GetBuffer<C3ProductionOrder>(producer);
                C3EconomyBlockReason access = C3EconomyRules.ObjectAccess(economy, catalogs, headProduct,
                    option.UnitLockId, option.UnitLockCount);
                bool accessLost = access is not (C3EconomyBlockReason.None or
                    C3EconomyBlockReason.QuantityLimit or C3EconomyBlockReason.ArtilleryLimit);
                if (accessLost)
                {
                    if (head.Amount > 1)
                        RefundPaid(head, head.Amount - 1, clock.Tick);
                    queue.RemoveAt(0);
                    MarkProductionDirty(producer, clock.Tick);
                    continue;
                }
                if (head.Amount > 0)
                {
                    head.Amount--;
                    head.ProgressSeconds = 0f;
                    if (head.Amount == 0)
                    {
                        queue.RemoveAt(0);
                    }
                    else
                    {
                        queue[0] = head;
                    }
                }
                else
                {
                    head.ProgressSeconds = 0f;
                    if (queue.Length > 1)
                    {
                        queue.RemoveAt(0);
                        queue.Add(head);
                    }
                    else
                    {
                        queue[0] = head;
                    }
                }

                // The next item of the same product continues at this rate.
                // A blocked next item publishes its stop when evaluated.
                if (queue.Length > 0 && queue[0].Product.Value == head.Product.Value)
                {
                    C3ProductionOrder next = queue[0];
                    next.ProgressSecondsPerTick = head.ProgressSecondsPerTick;
                    queue[0] = next;
                }
                MarkProductionDirty(producer, clock.Tick);
            }
        }

        private void StopProduction(Entity producer, ulong tick, C3ProductionStall stall = C3ProductionStall.None)
        {
            if (EntityManager.GetBuffer<C3ProductionOrder>(producer).Length == 0) stall = C3ProductionStall.None;
            bool changed = SetStall(producer, stall);
            DynamicBuffer<C3ProductionOrder> queue = EntityManager.GetBuffer<C3ProductionOrder>(producer);
            if (queue.Length == 0 || queue[0].ProgressSecondsPerTick == 0f)
            {
                if (changed) MarkProductionDirty(producer, tick, queueChanged: false);
                return;
            }
            C3ProductionOrder head = queue[0];
            head.ProgressSecondsPerTick = 0f;
            queue[0] = head;
            // Marking can add components; no buffer access may follow it.
            MarkProductionDirty(producer, tick, queueChanged: false);
        }

        private void SpawnProduct(
            Entity producer,
            C3ProductionProducer producerDefinition,
            C3NationUnitId productId,
            uint owner,
            ulong tick)
        {
            C3NationUnitCatalog gameplay = C3WorldCatalogAccess.Get(
                EntityManager).NationUnits;
            if (!gameplay.TryResolve(productId,
                    out C3NationUnitIndex productIndex,
                    out C3NationUnit? product) || !product.Definition.CanSpawnUnit)
            {
                throw new InvalidOperationException(
                    $"Production product '{productId}' cannot spawn a unit.");
            }

            NamedIdCatalog named = C3WorldCatalogAccess.NamedIds(EntityManager);
            if (!named.TryResolve(new ContentKey(
                    $"c3.object:{productId.NationSid}/{productId.ObjectSid}"),
                    out ContentId contentId))
            {
                throw new InvalidOperationException(
                    $"The named catalog lacks production product '{productId}'.");
            }

            LocalTransform producerTransform = EntityManager.GetComponentData<
                LocalTransform>(producer);
            // The original prepends the authored exit track, moves the hidden
            // newborn to P0, and faces P0 -> P1 before revealing it. Publish
            // that ready-to-walk pose directly. A port has no land exit
            // track; its ship starts on the water point.
            int exitPointCount = producerDefinition.IsPort ? 0 : producerDefinition.ExitPoints.Count;
            if (exitPointCount > 0)
            {
                // The original's OrderLeave sets the hidden newborn at the last exit
                // point before deferred birth handling disables collision.
                World.GetExistingSystemManaged<C3UnitCollisionSystem>()
                    .ResolveProductionBirthContact(
                        WorldExitPoint(producer, producerDefinition, exitPointCount - 1),
                        product.Definition.UnitCollision!.Value);
            }

            float3 position = exitPointCount == 0
                ? producerTransform.Position
                : WorldExitPoint(producer, producerDefinition, 0);
            quaternion rotation = producerTransform.Rotation;
            if (producerDefinition.IsPort)
            {
                // The ship appears at the port's water point, turned as its
                // construction stage was.
                float2 point = EntityManager.GetComponentData<C3PortWaterPoint>(producer).Point;

                C3CombatTerrain terrain = SystemAPI.GetSingleton<C3CombatTerrain>();
                position = new float3(point.x, terrain.Blob.Value.ShipHeight(point), point.y);
                float2 facing = C3BuildingTurn.Turn(C3ShipConstruction.Facing(C3WorldCatalogAccess.Get(EntityManager).Rules.ShipConstructionRoll),
                    C3BuildingTurn.Of(EntityManager, producer));
                rotation = quaternion.LookRotationSafe(new float3(facing.x, 0f, facing.y), math.up());
            }
            if (exitPointCount > 1)
            {
                float3 next = WorldExitPoint(producer, producerDefinition, 1);
                float2 facing = math.normalizesafe(next.xz - position.xz,
                    new float2(0f, 1f));
                rotation = quaternion.LookRotationSafe(
                    new float3(facing.x, 0f, facing.y), math.up());
            }

            // A producer's owner always has an economy; a unit trained without
            // one would pass for unresearched.
            if (!C3EconomyAuthority.TryGetPlayer(EntityManager, owner, out _, out _))
                throw new InvalidOperationException($"Production owner {owner} is unavailable.");
            bool water = product.Definition.Medium == C3ObjectMedium.Water;
            using NativeList<ComponentType> types = C3ObjectSpawner.Types(Allocator.Temp);
            // The newborn is selectable once it is out of the building.
            C3ObjectSpawner.OwnTypes(types, selectable: false);
            C3ObjectSpawner.UnitTypes(types, product, product.Definition.UnitCollision!.Value, water);
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3ReplicatedUnitActivityStep>());
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3ExitCorridor>());
            C3ObjectSpawner.Include(types, ComponentType.ReadWrite<C3ProductionExitCorridor>());
            Entity unit = C3ObjectSpawner.Create(EntityManager, types, C3ObjectSpawner.AllocateId(entityIds), contentId,
                WorldObjectKind.Unit, LocalTransform.FromPositionRotation(position, rotation));
            C3ObjectSpawner.Own(EntityManager, unit, new PlayerSlotId(owner), productIndex, product);
            C3ObjectSpawner.InitUnit(EntityManager, unit, product, product.Definition.UnitMotion!.Value,
                product.Definition.UnitCollision!.Value, water, tick);
            EntityManager.SetComponentData(unit, new C3UnitActivity
            {
                Kind = C3UnitActivityKind.Navigating
            });
            EntityManager.SetComponentData(unit, new C3ReplicatedUnitActivityStep
            {
                Revision = new C3TrackRevision(1),
                EffectiveTick = tick,
                Kind = C3UnitActivityKind.Navigating
            });

            // A fishing boat goes fishing instead of to the rally point.
            bool hasRally = EntityManager.HasComponent<C3RallyPoint>(producer) &&
                product.Definition.Usage != C3ObjectUsage.Fisher;
            EntityManager.SetComponentData(unit, new C3ExitCorridor
            {
                GoalRevision = exitPointCount > 1 ? 1u : 0u
            });
            EntityManager.SetComponentData(unit, new C3ProductionExitCorridor
            {
                HasRallyPoint = hasRally ? (byte)1 : (byte)0,
                RallyPoint = hasRally ? StoredRallyPoint(producer) : default
            });
            if (exitPointCount > 1)
            {
                DynamicBuffer<C3NavigationWaypoint> waypoints = EntityManager
                    .GetBuffer<C3NavigationWaypoint>(unit);
                for (int index = 1; index < exitPointCount; index++)
                {
                    waypoints.Add(new C3NavigationWaypoint
                    {
                        Position = WorldExitPoint(producer, producerDefinition,
                            index).xz
                    });
                }

                float2 destination = waypoints[waypoints.Length - 1].Position;
                float2 previous = WorldExitPoint(producer, producerDefinition,
                    exitPointCount - 2).xz;
                EntityManager.SetComponentData(unit, new C3NavigationGoal
                {
                    Kind = C3NavigationGoalKind.ProductionExit,
                    WaypointPolicy = C3NavigationWaypointPolicy.PreserveAll,
                    Destination = destination,
                    TargetDirection = math.normalizesafe(destination - previous,
                        math.forward(rotation).xz),
                    Revision = 1
                });
                EntityManager.SetComponentData(unit, new C3NavigationGoalPathState
                {
                    Revision = 1
                });
                EntityManager.SetComponentData(unit, new C3NavigationWaypointCursor { PathRevision = 1 });
                EntityManager.SetComponentData(unit, new C3NavigationPathQueryResult
                {
                    Status = C3NavigationStaticPathStatus.Direct,
                    WaypointPolicy = C3NavigationWaypointPolicy.PreserveAll
                });
                EntityManager.SetComponentEnabled<C3NavigationPathQueryResult>(
                    unit, true);
                EntityManager.SetComponentEnabled<C3NavigationGoal>(unit, true);
            }
            EntityManager.SetName(unit, $"C3 Produced Unit: {productId}");
            C3EconomyAuthority.Created(EntityManager, unit, tick);
        }

        internal void CancelHost(Entity host, ulong tick)
        {
            if (EntityManager.HasBuffer<C3ProductionOrder>(host))
                RefundAll(host, C3WorldCatalogAccess.Get(EntityManager), tick);
        }

        private void RefundAll(Entity producer, C3WorldCatalogs catalogs, ulong tick)
        {
            C3NationUnitId producerId = C3WorldCatalogAccess.IdOf(EntityManager, producer);
            if (!catalogs.Production.TryGetProducer(producerId,
                    out C3ProductionProducer? definition))
            {
                return;
            }

            DynamicBuffer<C3ProductionOrder> queue = EntityManager.GetBuffer<
                C3ProductionOrder>(producer);
            if (queue.Length == 0)
            {
                return;
            }

            foreach (C3ProductionOrder order in queue)
            {
                if ((order.Amount > 0 || order.ProgressSeconds > 0) &&
                    FindOption(definition, catalogs.NationUnits.DefinitionAt(order.Product).Id) is
                        C3ProductionOption { Kind: C3ProductionKind.Unit })
                {
                    Refund(order, order.Amount > 0 ? order.Amount : 1, tick);
                }
            }
            queue.Clear();
            MarkProductionDirty(producer, tick);
        }

        // Releases occupants of the clicked type and skips those already
        // leaving; no type releases any.
        private void ReleaseMineWorkers(Entity mine, int amount, C3NationUnitIndex type)
        {
            if (!EntityManager.HasBuffer<C3MineOccupant>(mine) ||
                !EntityManager.HasBuffer<C3MineExitRequest>(mine))
            {
                return;
            }
            using NativeList<ulong> leaving = new(Allocator.Temp);
            foreach (C3MineOccupant occupant in EntityManager.GetBuffer<C3MineOccupant>(mine))
            {
                if (leaving.Length == amount) break;
                if (type.IsResolved && occupant.Definition.Value != type.Value) continue;
                bool requested = false;
                foreach (C3MineExitRequest request in EntityManager.GetBuffer<C3MineExitRequest>(mine))
                    requested |= request.WorkerEntityId == occupant.WorkerEntityId;
                if (!requested) leaving.Add(occupant.WorkerEntityId);
            }
            // RequestExit reorders the occupants, so the walk above comes first.
            foreach (ulong worker in leaving)
                C3MineAuthority.RequestExit(EntityManager, mine, worker);
        }

        private void Refund(C3ProductionOrder order, int amount, ulong tick)
        {
            if (amount <= 0 || !TryGetLedger(order.PaidByPlayerSlot, out Entity ledgerEntity)) return;
            var ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(ledgerEntity);
            var economy = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, ledgerEntity);
            // The original credits the current base price at the
            // admission-time count, not what was paid.
            IReadOnlyList<C3ResourceCost> costs = C3EconomyRules.CurrentPrice(economy,
                C3WorldCatalogAccess.Get(EntityManager),
                C3WorldCatalogAccess.Get(EntityManager).NationUnits.DefinitionAt(order.Product).Id,
                order.PriceCountSnapshot);
            C3ResourceStatistic category = order.IsField ? C3ResourceStatistic.Buildings : C3ResourceStatistic.Units;
            foreach (C3ResourceCost cost in costs)
            {
                int refunded = checked(cost.Amount * amount);
                ledger.Credit(cost.Kind, refunded);
                economy.Statistics.ChangeResource(category, cost.Kind, -refunded);
            }
            EntityManager.SetComponentData(ledgerEntity, ledger);
            MarkLedgerDirty(ledgerEntity, tick);
        }

        private static FixedList32Bytes<int> PaidPer(IReadOnlyList<C3ResourceCost> price)
        {
            var paid = new FixedList32Bytes<int>();
            for (int kind = 0; kind <= (int)C3ResourceKind.Coal; kind++) paid.Add(0);
            foreach (C3ResourceCost cost in price) paid[(int)cost.Kind] = checked(paid[(int)cost.Kind] + cost.Amount);
            return paid;
        }

        // A rule taking the product away refunds what the items cost, not
        // the current price a rule change may have moved.
        private void RefundPaid(C3ProductionOrder order, int amount, ulong tick)
        {
            if (order.PaidPrice.Length == 0)
            {
                Refund(order, amount, tick);
                return;
            }
            if (amount <= 0 || !TryGetLedger(order.PaidByPlayerSlot, out Entity ledgerEntity)) return;
            var ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(ledgerEntity);
            var economy = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, ledgerEntity);
            C3ResourceStatistic category = order.IsField ? C3ResourceStatistic.Buildings : C3ResourceStatistic.Units;
            for (int kind = 0; kind < order.PaidPrice.Length; kind++)
            {
                int refunded = checked(order.PaidPrice[kind] * amount);
                if (refunded == 0) continue;
                ledger.Credit((C3ResourceKind)kind, refunded);
                economy.Statistics.ChangeResource(category, (C3ResourceKind)kind, -refunded);
            }
            EntityManager.SetComponentData(ledgerEntity, ledger);
            MarkLedgerDirty(ledgerEntity, tick);
        }

        private bool TryGetLedger(uint playerSlot, out Entity entity) =>
            World.GetExistingSystemManaged<C3PlayerResourceSystem>().TryGetLedger(playerSlot, out entity);

        private static C3ProductionOption? FindOption(
            C3ProductionProducer definition, C3NationUnitId product)
        {
            foreach (C3ProductionOption option in definition.Options)
            {
                if (option.Product.Equals(product))
                {
                    return option;
                }
            }
            return null;
        }

        private static int FindFiniteOrder(DynamicBuffer<C3ProductionOrder> queue,
            C3NationUnitIndex product, int countSnapshot, bool fixedPrice, FixedList32Bytes<int> paid)
        {
            for (int index = queue.Length - 1; index >= 0; index--)
            {
                if (queue[index].Product.Value == product.Value && queue[index].Amount > 0 &&
                    (fixedPrice || queue[index].PriceCountSnapshot == countSnapshot) && queue[index].PaidPrice == paid)
                {
                    return index;
                }
            }
            return -1;
        }

        private static bool HasCapturedPaidOrder(
            DynamicBuffer<C3ProductionOrder> queue, uint owner)
        {
            foreach (C3ProductionOrder order in queue)
            {
                if (order.PaidByPlayerSlot != owner)
                {
                    return true;
                }
            }
            return false;
        }

        // One notice per slot and notification lifetime while orders wait,
        // as the original keeps re-raising it (the HUD suppresses duplicates).
        private readonly System.Collections.Generic.Dictionary<(uint, C3GameplayEventKind), ulong> waitingNotices = new();

        public string SnapshotSection => "production";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            List<SavedNotice> rows = new(waitingNotices.Count);
            foreach (var notice in waitingNotices)
                rows.Add(new SavedNotice { Owner = notice.Key.Item1, Kind = notice.Key.Item2, Tick = notice.Value });
            writer.SortedRows("waiting-notices", rows.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            waitingNotices.Clear();
            foreach (SavedNotice notice in reader.Rows<SavedNotice>("waiting-notices"))
                waitingNotices[(notice.Owner, notice.Kind)] = notice.Tick;
        }

        [C3SnapshotRow("production-waiting-notice")]
        private struct SavedNotice
        {
            public uint Owner;
            public C3GameplayEventKind Kind;
            public ulong Tick;
        }

        private void NoticeWaiting(uint owner, Entity producer, C3GameplayEventKind kind, C3SimulationClock clock,
            C3NationUnitIndex subject = default)
        {
            if (waitingNotices.TryGetValue((owner, kind), out ulong last) &&
                clock.Tick - last < 8ul * clock.TicksPerSecond) return;
            waitingNotices[(owner, kind)] = clock.Tick;
            C3GameplayEventQueueCommands.Emit(EntityManager, new C3GameplayEvent
            {
                Tick = clock.Tick,
                Kind = kind,
                EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(producer).Id.Value,
                Position = EntityManager.GetComponentData<LocalTransform>(producer).Position,
                OwnerSlot = owner,
                Subject = subject
            });
        }

        // Whether the stall a replica shows changed. Adding the marker is a
        // structural change: callers reacquire buffers after it.
        private bool SetStall(Entity producer, C3ProductionStall stall)
        {
            if (!EntityManager.HasComponent<C3ProductionReplication>(producer))
            {
                if (stall == C3ProductionStall.None) return false;
                EntityManager.AddComponent<C3ProductionReplication>(producer);
                EntityManager.SetComponentEnabled<C3ProductionReplication>(producer, false);
            }
            C3ProductionReplication replication = EntityManager.GetComponentData<C3ProductionReplication>(producer);
            if (replication.Stall == stall) return false;
            replication.Stall = stall;
            EntityManager.SetComponentData(producer, replication);
            return true;
        }

        private void MarkProductionDirty(Entity producer, ulong tick, bool queueChanged = true)
        {
            C3MillSeedRequest.Enqueue(EntityManager, producer);
            if (!EntityManager.HasComponent<C3ProductionReplication>(producer))
            {
                EntityManager.AddComponent<C3ProductionReplication>(producer);
            }
            C3ProductionReplication.Mark(EntityManager, producer, tick, queueChanged);
        }

        private void MarkLedgerDirty(Entity ledger, ulong tick)
        {
            if (!EntityManager.HasComponent<C3ResourceReplication>(ledger))
            {
                EntityManager.AddComponent<C3ResourceReplication>(ledger);
            }
            EntityManager.SetComponentEnabled<C3ResourceReplication>(ledger, true);
        }

        // Once, on the first tick a completed port is seen.
        private void StageWaterPoint(Entity port)
        {
            C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
            bool valid = C3ConstructionPlacement.TryPortResourcePoint(
                EntityManager.GetComponentData<LocalTransform>(port).Position.xz,
                ref map.Blob.Value, out float2 point,
                C3WorldCatalogAccess.Get(EntityManager).Construction.Placement.PortPointMinimumDistance,
                C3BuildingTurn.Of(EntityManager, port));
            EntityManager.AddComponentData(port, new C3PortWaterPoint
            {
                Point = point,
                Valid = (byte)(valid ? 1 : 0)
            });
        }

        // GetPortPlaceIsFree: only a live ship within 3 of the water point
        // that moves or attacks blocks it. An idle ship of the owner there
        // is sent to open water 4 away so the next ship launches clear of
        // it; it holds no launch, so a ship that cannot leave never stalls
        // the port.
        private bool IsPortPlaceFree(Entity port, uint owner, ulong tick)
        {
            float2 point = EntityManager.GetComponentData<C3PortWaterPoint>(port).Point;
            nearPort.Clear();
            World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index.CollectCircle(point, 3f, nearPort);
            foreach (Entity ship in nearPort)
            {
                if (!EntityManager.HasComponent<C3UnitNavigationTraversal>(ship) ||
                    EntityManager.GetComponentData<C3UnitNavigationTraversal>(ship).Kind !=
                        C3NavigationTraversalKind.Water ||
                    !EntityManager.GetComponentData<C3LifeState>(ship).IsAlive)
                {
                    continue;
                }

                float2 position = EntityManager.GetComponentData<LocalTransform>(ship).Position.xz;
                if (math.distancesq(position, point) > 3f * 3f) continue;

                DynamicBuffer<C3UnitOrder> orders = EntityManager.GetBuffer<C3UnitOrder>(ship);
                if (orders.Length > 0 && orders[0].Kind is C3UnitOrderKind.Move or
                        C3UnitOrderKind.Attack or C3UnitOrderKind.AttackPoint)
                    return false;

                if (orders.Length == 0 && EntityManager.GetBuffer<C3OrderRequest>(ship).Length == 0 &&
                    EntityManager.GetComponentData<WorldEntityOwner>(ship).SlotId.Value == owner)
                {
                    C3NavigationMap map = SystemAPI.GetSingleton<C3NavigationMap>();
                    var random = C3Fleet.Random(EntityManager.GetComponentData<WorldEntityIdentity>(ship).Id.Value, tick);
                    if (C3Fleet.TryRandomWaterPoint(ref map.Blob.Value, position, 4f, default,
                            new PlayerSlotId(owner), ref random, out float2 destination))
                    {
                        C3OrderCommands.Move(EntityManager, ship, destination,
                            math.normalizesafe(destination - position, new float2(0f, 1f)));
                    }
                }
            }

            return true;
        }

        private float3 WorldExitPoint(
            Entity producer,
            C3ProductionProducer definition,
            int index) =>
            EntityManager.GetComponentData<LocalTransform>(producer).Position +
            C3BuildingTurn.Turn(definition.ExitPoints[index], C3BuildingTurn.Of(EntityManager, producer));
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3UnitSimulationGroup))]
    [UpdateAfter(typeof(C3UnitSystem))]
    public partial class C3ExitCorridorSystem : SystemBase
    {
        private EntityQuery corridors;

        protected override void OnCreate()
        {
            corridors = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ExitCorridor, C3UnitActivity, C3LifeState,
                    LocalTransform>()
                .WithPresent<C3NavigationGoal>()
                .Build(this);
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            using NativeArray<Entity> values = corridors.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in values)
            {
                if (!EntityManager.GetComponentData<C3LifeState>(unit).IsAlive)
                {
                    EntityManager.RemoveComponent<C3ExitCorridor>(unit);
                    EntityManager.RemoveComponent<C3MineExit>(unit);
                    continue;
                }
                C3ExitCorridor corridor = EntityManager.GetComponentData<C3ExitCorridor>(unit);
                C3NavigationCompletion completion = EntityManager
                    .GetComponentData<C3NavigationCompletion>(unit);
                // Revision zero means the producer has no exit track to walk.
                if (corridor.GoalRevision != 0 &&
                    (completion.Revision != corridor.GoalRevision ||
                     completion.Outcome == C3NavigationOutcome.None))
                {
                    continue;
                }

                bool reached = corridor.GoalRevision == 0 ||
                    completion.Outcome == C3NavigationOutcome.Reached;
                CompleteExit(unit, reached);
            }
        }

        private void CompleteExit(Entity unit, bool reached)
        {
            EntityManager.RemoveComponent<C3ExitCorridor>(unit);
            EntityManager.RemoveComponent<C3MineExit>(unit);
            bool produced = EntityManager.HasComponent<C3ProductionExitCorridor>(unit);
            C3ProductionExitCorridor production = produced
                ? EntityManager.GetComponentData<C3ProductionExitCorridor>(unit)
                : default;
            if (produced)
            {
                EntityManager.RemoveComponent<C3ProductionExitCorridor>(unit);
                EntityManager.AddComponent<C3ProductionExitCompleted>(unit);
                EntityManager.AddComponent<WorldEntitySelectable>(unit);
            }
            EntityManager.SetComponentEnabled<C3ActivityReplication>(unit, true);
            C3UnitActivityCommands.SetKind(EntityManager, unit,
                C3UnitActivityKind.Idle);
            if (reached && production.HasRallyPoint != 0)
            {
                // The order owner runs before exits, so this queues work for the next tick.
                LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(unit);
                bool gathered = EntityManager.HasComponent<C3SurfaceGatherer>(unit) &&
                    World.GetExistingSystemManaged<C3SurfaceGatherDecisionSystem>()
                        .TryRallyGather(unit, production.RallyPoint);
                // A new unit leaves under a leave order, which searches for
                // enemies as an idle unit does and keeps the weapon stance.
                if (!gathered)
                    C3OrderCommands.AttackMove(EntityManager, unit, production.RallyPoint,
                        math.normalizesafe(production.RallyPoint - transform.Position.xz, new float2(0f, 1f)),
                        leave: true);
            }
        }
    }
}
