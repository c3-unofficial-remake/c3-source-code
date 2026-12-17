// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    internal struct C3ScheduledMarketTradeCommand : IComponentData
    {
        public uint PlayerSlot;
        public ulong MarketId;
        public C3ResourceKind Sell;
        public C3ResourceKind Buy;
        public int Amount;
    }

    internal static class C3AuthorityMarketIngress
    {
        public static bool TryEnqueue(EntityManager entities, uint player, C3MarketTradeCommand command,
            ulong tick, ref C3AuthorityCommandSequence sequence, C3ReplyAddress reply = default)
        {
            if (!command.IsValid || sequence.Next == ulong.MaxValue) return false;
            C3ScheduledCommands.Enqueue(
                entities,
                tick,
                ref sequence,
                C3AuthorityCommandKind.MarketTrade,
                new C3ScheduledMarketTradeCommand
                {
                    PlayerSlot = player, MarketId = command.Market.Value, Sell = command.Sell, Buy = command.Buy,
                    Amount = command.Amount
                }, reply: reply);
            return true;
        }
    }

    // Owns the shared exchange table (C3MarketRates). A trade settles the
    // seller's ledger here, like a research or production command pays.
    // The original also speeds recovery up while the summed stock of every
    // player grows by more than 100 per progress frame; that term samples
    // render frames, so it is left out.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3ServerSettleSystemGroup))]
    public partial class C3MarketSystem : SystemBase
    {
        protected override void OnCreate()
        {
            RequireForUpdate<C3MarketRates>();
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnUpdate()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            Entity entity = SystemAPI.GetSingletonEntity<C3MarketRates>();
            C3MarketRates rates = EntityManager.GetComponentData<C3MarketRates>(entity);
            C3MarketRates previous = rates;
            rates.Recover(1.0 / clock.TicksPerSecond, C3WorldCatalogAccess.Get(EntityManager).Market);
            if (rates.Buy.Equals(previous.Buy) && rates.Sell.Equals(previous.Sell)) return;
            EntityManager.SetComponentData(entity, rates);
            EntityManager.SetComponentEnabled<C3MarketReplication>(entity, true);
        }

        internal C3EconomyBlockReason Apply(C3ScheduledMarketTradeCommand command, Entity market, ulong tick)
        {
            if (market == Entity.Null || !EntityManager.HasComponent<WorldEntityOwner>(market) ||
                EntityManager.GetComponentData<WorldEntityOwner>(market).SlotId.Value != command.PlayerSlot ||
                !EntityManager.HasComponent<C3ConstructionSite>(market) ||
                EntityManager.GetComponentData<C3ConstructionSite>(market).Status != C3ConstructionStatus.Complete ||
                !EntityManager.GetComponentData<C3LifeState>(market).IsAlive ||
                !C3WorldCatalogAccess.Get(EntityManager).NationUnits.TryGet(
                    C3WorldCatalogAccess.IdOf(EntityManager, market), out var definition) ||
                definition.AiRole != C3WorldCatalogAccess.Get(EntityManager).Rules.MarketAiRole ||
                !C3EconomyAuthority.TryGetPlayer(EntityManager, command.PlayerSlot, out Entity player, out _))
                return C3EconomyBlockReason.Disabled;

            // The order sells at most what the player holds.
            var ledger = EntityManager.GetComponentData<C3PlayerResourceLedger>(player);
            int sold = System.Math.Min(command.Amount, ledger.Available(command.Sell));
            if (sold == 0) return C3EconomyBlockReason.InsufficientResources;
            Entity ratesEntity = SystemAPI.GetSingletonEntity<C3MarketRates>();
            C3MarketRates rates = EntityManager.GetComponentData<C3MarketRates>(ratesEntity);
            int bought = rates.Quote(command.Sell, command.Buy, sold);
            // The original trades a quote of zero away for nothing; here it is
            // refused, and so is a stock the purchase would overflow.
            if (bought == 0) return C3EconomyBlockReason.InsufficientResources;
            if ((long)ledger.Available(command.Buy) + bought > int.MaxValue) return C3EconomyBlockReason.Disabled;
            ledger.DebitUpTo(command.Sell, sold);
            ledger.Credit(command.Buy, bought);
            var statistics = C3PlayerEconomies.Of(EntityManager).Get(EntityManager, player).Statistics;
            statistics.ChangeResource(C3ResourceStatistic.Sold, command.Sell, sold);
            statistics.ChangeResource(C3ResourceStatistic.Bought, command.Buy, bought);
            EntityManager.SetComponentData(player, ledger);
            C3EconomyAuthority.MarkResourcesDirty(EntityManager, player, tick);
            rates.Trade(command.Sell, command.Buy, sold, bought, C3WorldCatalogAccess.Get(EntityManager).Market);
            EntityManager.SetComponentData(ratesEntity, rates);
            EntityManager.SetComponentData(ratesEntity, new C3MarketReplication { Traded = true });
            EntityManager.SetComponentEnabled<C3MarketReplication>(ratesEntity, true);
            return C3EconomyBlockReason.None;
        }
    }
}
