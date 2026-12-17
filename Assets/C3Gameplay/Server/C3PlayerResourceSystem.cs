// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(C3ServerSettleSystemGroup))]
    public partial class C3PlayerResourceSystem : SystemBase, IC3SnapshotSection
    {
        private readonly System.Collections.Generic.Dictionary<uint, Entity>
            ledgersByPlayer = new();
        private EntityQuery ledgers;
        private EntityQuery playerLedgers;
        private EntityQuery combatCounters;
        private EntityQuery clocks;
        private ulong lastConsumptionTick;

        protected override void OnCreate()
        {
            clocks = GetEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            playerLedgers = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            ledgers = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3PlayerResourceLedger,
                    C3ResourceDeliveryRequest>()
                .Build(this);
            combatCounters = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3KillAwardRequest>(), ComponentType.ReadOnly<C3LossRequest>());
        }

        protected override void OnDestroy()
        {
            ledgersByPlayer.Clear();
        }

        // The ledger lookup is rebuilt each update.
        public string SnapshotSection => "player-resources";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            writer.Row("state", new SavedState { LastConsumptionTick = lastConsumptionTick });
            writer.SortedRows("low-food", Slots(lowFoodSlots));
            writer.SortedRows("low-gold", Slots(lowGoldSlots));
            C3MatchCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Match;
            List<SavedShotNotice> notices = new(shotNoticeTicks.Count);
            foreach (var notice in shotNoticeTicks)
            {
                notices.Add(new SavedShotNotice
                {
                    Slot = notice.Key.Slot, Shooter = catalog.Index(notice.Key.Shooter), Tick = notice.Value
                });
            }

            writer.SortedRows("shot-notices", notices.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            lastConsumptionTick = reader.Row<SavedState>("state").LastConsumptionTick;
            ReadSlots(reader.Rows<SavedSlot>("low-food"), lowFoodSlots);
            ReadSlots(reader.Rows<SavedSlot>("low-gold"), lowGoldSlots);
            C3MatchCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Match;
            shotNoticeTicks.Clear();
            foreach (SavedShotNotice notice in reader.Rows<SavedShotNotice>("shot-notices"))
                shotNoticeTicks[(notice.Slot, catalog.Definition(notice.Shooter))] = notice.Tick;
        }

        private static SavedSlot[] Slots(HashSet<uint> slots)
        {
            List<SavedSlot> rows = new(slots.Count);
            foreach (uint slot in slots) rows.Add(new SavedSlot { Slot = slot });
            return rows.ToArray();
        }

        private static void ReadSlots(SavedSlot[] rows, HashSet<uint> slots)
        {
            slots.Clear();
            foreach (SavedSlot row in rows) slots.Add(row.Slot);
        }

        [C3SnapshotRow("player-resources-state")]
        private struct SavedState
        {
            public ulong LastConsumptionTick;
        }

        [C3SnapshotRow("player-resources-slot")]
        private struct SavedSlot
        {
            public uint Slot;
        }

        [C3SnapshotRow("player-resources-shot-notice")]
        private struct SavedShotNotice
        {
            public uint Slot;
            public C3NationUnitIndex Shooter;
            public ulong Tick;
        }

        protected override void OnUpdate()
        {
            ApplyCombatCounters();
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            ulong elapsedTicks = clock.Tick - lastConsumptionTick;
            lastConsumptionTick = clock.Tick;
            C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? worldCatalogs);
            ledgersByPlayer.Clear();
            using NativeArray<Entity> entities = ledgers.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in entities)
            {
                C3PlayerResourceLedger ledger = EntityManager.GetComponentData<
                    C3PlayerResourceLedger>(entity);
                ledgersByPlayer[ledger.PlayerSlot] = entity;
                DynamicBuffer<C3ResourceDeliveryRequest> requests = EntityManager
                    .GetBuffer<C3ResourceDeliveryRequest>(entity);
                bool changed = requests.Length != 0;
                C3PlayerStatistics? statistics = C3PlayerEconomies.Of(EntityManager)
                    .TryGet(EntityManager, entity, out C3PlayerEconomyState? owner) ? owner.Statistics : null;
                for (int index = 0; index < requests.Length; index++)
                {
                    C3ResourceDeliveryRequest request = requests[index];
                    if (request.Source == C3ResourceStatistic.None)
                        throw new System.InvalidOperationException("A resource delivery must name its source.");
                    ledger.Credit(request.Kind, request.Amount);
                    statistics?.ChangeResource(request.Source, request.Kind, request.Amount);
                }

                requests.Clear();
                // The mercenaries pay no upkeep.
                if (worldCatalogs != null && C3PlayerEconomies.Of(EntityManager).TryGet(EntityManager, entity, out _) &&
                    ledger.PlayerSlot != C3MercenaryPlayer.Slot.Value)
                    changed |= ApplyUpkeep(entity, ref ledger, worldCatalogs, clock, elapsedTicks);
                if (!changed) continue;
                EntityManager.SetComponentData(entity, ledger);
                if (EntityManager.HasComponent<C3ResourceReplication>(entity))
                {
                    EntityManager.SetComponentEnabled<C3ResourceReplication>(
                        entity,
                        true);
                }
            }
        }

        // A notice's lifetime on screen: ours.
        private const ulong ShortageNoticeSeconds = 8;
        private readonly System.Collections.Generic.HashSet<uint> lowFoodSlots = new();
        private readonly System.Collections.Generic.HashSet<uint> lowGoldSlots = new();
        private readonly System.Collections.Generic.Dictionary<(uint Slot, C3NationUnitId Shooter), ulong>
            shotNoticeTicks = new();

        private void EmitShortage(C3GameplayEventKind kind, uint slot, ulong tick) =>
            C3GameplayEventQueueCommands.Emit(EntityManager, new C3GameplayEvent
            {
                Tick = tick,
                Kind = kind,
                OwnerSlot = slot
            });

        private bool ApplyUpkeep(Entity entity, ref C3PlayerResourceLedger ledger,
            C3WorldCatalogs worldCatalogs, C3SimulationClock clock, ulong elapsedTicks)
        {
            C3PlayerEconomyState player = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, entity);
            System.Span<long> rates = stackalloc long[6];
            C3EconomyRules.UpkeepRates(player, worldCatalogs, rates);

            bool famine = player.Famine;
            bool rebellion = player.Rebellion;
            bool changed = false;
            long goldIncome = EntityManager.HasComponent<C3MineIncomeAccumulator>(entity)
                ? EntityManager.GetComponentData<C3MineIncomeAccumulator>(entity).GoldIncome : 0;
            // Retain fractional carry, discard unpaid whole debt.
            for (int resource = 0; resource < rates.Length; resource++)
            {
                C3ResourceKind kind = (C3ResourceKind)resource;
                int amount = player.AccumulateConsumption(kind, rates[resource], elapsedTicks, clock.TicksPerSecond);
                if (amount == 0) continue;
                int available = ledger.Available(kind);
                if (kind == C3ResourceKind.Food) famine = available < amount;
                if (kind == C3ResourceKind.Gold) rebellion = available < amount && rates[resource] > goldIncome;
                changed |= available > 0;
                ledger.DebitUpTo(kind, amount);
                player.Statistics.ChangeResource(C3ResourceStatistic.Upkeep, kind, System.Math.Min(available, amount));
            }
            if (ledger.Food > 0 || rates[(int)C3ResourceKind.Food] == 0) famine = false;
            if (ledger.Gold >= 2 || rates[(int)C3ResourceKind.Gold] == 0) rebellion = false;
            // The original re-raises famine and no-gold while they last; a
            // notice on entry and one per notification lifetime keeps it on
            // screen the same way.
            ulong reminder = (ulong)clock.TicksPerSecond * ShortageNoticeSeconds;
            bool remind = (clock.Tick - elapsedTicks) / reminder != clock.Tick / reminder;
            if (famine && (!player.Famine || remind)) EmitShortage(C3GameplayEventKind.Famine, ledger.PlayerSlot, clock.Tick);
            if (rebellion && (!player.Rebellion || remind)) EmitShortage(C3GameplayEventKind.Mutiny, ledger.PlayerSlot, clock.Tick);
            // Low food and low gold repeat the same way. The original's
            // `not res<500` and `not res>0` bind the bitwise not first and
            // could never hold; the messages say what was meant.
            int lowResourceAmount = C3WorldCatalogAccess.Get(EntityManager).Rules.LowResourceNotice;
            bool lowFood = ledger.Food > 0 && ledger.Food < lowResourceAmount;
            bool lowGold = ledger.Gold > 0 && ledger.Gold < lowResourceAmount &&
                rates[(int)C3ResourceKind.Gold] > goldIncome;
            if (!lowFood) lowFoodSlots.Remove(ledger.PlayerSlot);
            else if (lowFoodSlots.Add(ledger.PlayerSlot) || remind)
                EmitShortage(C3GameplayEventKind.LowFood, ledger.PlayerSlot, clock.Tick);
            if (!lowGold) lowGoldSlots.Remove(ledger.PlayerSlot);
            else if (lowGoldSlots.Add(ledger.PlayerSlot) || remind)
                EmitShortage(C3GameplayEventKind.LowGold, ledger.PlayerSlot, clock.Tick);
            if (famine != player.Famine || rebellion != player.Rebellion)
            {
                player.SetShortageState(famine, rebellion);
                C3EconomyAuthority.MarkDirty(EntityManager, entity, clock.Tick);
            }
            return changed;
        }

        // Combat batches validated callbacks, then asks the ledger owner to settle
        // them before producing any shot effects. No simulation tick elapses here.
        internal void ResolveWeaponDebits(NativeArray<Entity> players,
            C3WorldCatalogs worldCatalogs, ulong tick)
        {
            foreach (Entity player in players)
            {
                DynamicBuffer<C3WeaponDebitRequest> requests = EntityManager.GetBuffer<C3WeaponDebitRequest>(player);
                if (requests.IsEmpty) continue;
                C3PlayerResourceLedger ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(player);
                bool changed = false;
                var economy = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, player);
                ComponentLookup<C3NationUnitIndex> definitions = GetComponentLookup<C3NationUnitIndex>(true);
                // A volley is mostly one unit type: look its costs up once.
                C3NationUnitId costsId = default;
                IReadOnlyList<C3WeaponResourceCost>? costs = null;
                foreach (C3WeaponDebitRequest request in requests)
                {
                    C3NationUnitId id = worldCatalogs!.NationUnits.DefinitionAt(definitions[request.Source]).Id;
                    if (costs == null || !id.Equals(costsId))
                    {
                        costsId = id;
                        costs = C3EconomyRules.WeaponCosts(economy, worldCatalogs, id);
                    }
                    for (int costIndex = 0; costIndex < costs.Count; costIndex++)
                    {
                        C3WeaponResourceCost weapon = costs[costIndex];
                        if (weapon.Slot != request.WeaponSlot) continue;
                        if (weapon.Costs.Count > 0)
                        {
                            foreach (C3ResourceCost cost in weapon.Costs)
                            {
                                int paid = System.Math.Min(ledger.Available(cost.Kind), cost.Amount);
                                ledger.DebitUpTo(cost.Kind, cost.Amount);
                                economy.Statistics.ChangeResource(C3ResourceStatistic.Upkeep, cost.Kind, paid);
                            }
                            changed = true;
                        }
                        break;
                    }
                }
                requests.Clear();
                if (!changed) continue;
                EntityManager.SetComponentData(player, ledger);
                C3EconomyAuthority.MarkResourcesDirty(EntityManager, player, tick);
            }
        }

        // The player hears of a shot its resources could not pay, once per
        // waiting period per unit type.
        internal void NoticeUnpaidShot(uint slot, Entity shooter, C3NationUnitId id, ulong tick,
            C3GameplayEventKind kind)
        {
            // A unit that could not pay waits the rules' unpaid-shot wait
            // before it tries, and logs, again.
            ulong interval = (ulong)System.Math.Ceiling(C3WorldCatalogAccess.Get(EntityManager).Rules.UnpaidShotWaitSeconds *
                clocks.GetSingleton<C3SimulationClock>().TicksPerSecond);
            if (shotNoticeTicks.TryGetValue((slot, id), out ulong last) && tick < last + interval) return;
            shotNoticeTicks[(slot, id)] = tick;
            C3GameplayEventQueueCommands.Emit(EntityManager, new C3GameplayEvent
            {
                Tick = tick,
                Kind = kind,
                EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(shooter).Id.Value,
                Position = EntityManager.GetComponentData<LocalTransform>(shooter).Position,
                OwnerSlot = slot,
                Subject = C3WorldCatalogAccess.Get(EntityManager).Match.IndexOrNone(id)
            });
        }

        private void ApplyCombatCounters()
        {
            using NativeArray<Entity> players = combatCounters.ToEntityArray(Allocator.Temp);
            foreach (Entity player in players)
            {
                DynamicBuffer<C3KillAwardRequest> kills = EntityManager.GetBuffer<C3KillAwardRequest>(player);
                DynamicBuffer<C3LossRequest> losses = EntityManager.GetBuffer<C3LossRequest>(player);
                if (kills.IsEmpty && losses.IsEmpty) continue;
                C3PlayerEconomyState state = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, player);
                ulong tick = 0;
                foreach (C3KillAwardRequest kill in kills)
                {
                    state.RecordKill(kill.Score, kill.Enemy);
                    if (kill.Killer.IsResolved)
                        state.Statistics.RecordKilled(C3WorldCatalogAccess.Get(EntityManager).NationUnits.DefinitionAt(kill.Killer).Id);
                    tick = System.Math.Max(tick, kill.Tick);
                }
                foreach (C3LossRequest loss in losses)
                {
                    state.RecordLoss();
                    tick = System.Math.Max(tick, loss.Tick);
                }
                kills.Clear();
                losses.Clear();
                C3EconomyAuthority.MarkDirty(EntityManager, player, tick);
            }
        }

        internal bool TryGetLedger(uint playerSlot, out Entity entity)
        {
            if (ledgersByPlayer.TryGetValue(playerSlot, out entity) &&
                EntityManager.Exists(entity))
            {
                return true;
            }
            ledgersByPlayer.Remove(playerSlot);

            using NativeArray<Entity> entities = playerLedgers.ToEntityArray(
                Allocator.Temp);
            foreach (Entity candidate in entities)
            {
                C3PlayerResourceLedger ledger = EntityManager.GetComponentData<
                    C3PlayerResourceLedger>(candidate);
                ledgersByPlayer[ledger.PlayerSlot] = candidate;
            }

            return ledgersByPlayer.TryGetValue(playerSlot, out entity);
        }
    }
}
