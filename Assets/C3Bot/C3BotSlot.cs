// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Bot
{
    // One slot of one authority world as a bot plays it: the player's
    // command path, its economy replies, and what a seat's brief reads of
    // its ledger, economy and match state.
    internal sealed class C3BotSlot : IDisposable
    {
        private readonly World world;
        private readonly EntityManager entities;
        private readonly Entity replies;
        private readonly EntityQuery players;
        private readonly EntityQuery peace;
        private readonly EntityQuery market;
        private readonly EntityQuery clocks;
        private readonly EntityQuery rules;
        private readonly EntityQuery diplomacy;
        private readonly C3InspectionAccess inspection = new();
        private readonly Dictionary<C3NationUnitId, string> names = new();
        private ulong requestId;

        public C3BotSlot(World world, PlayerSlotId slot)
        {
            this.world = world;
            Slot = slot;
            entities = world.EntityManager;
            replies = entities.CreateEntity();
            entities.AddBuffer<C3EconomyCommandResult>(replies);
            entities.SetName(replies, $"C3 Bot Replies {slot.Value}");
            players = entities.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            peace = entities.CreateEntityQuery(ComponentType.ReadOnly<C3PeacePeriod>());
            market = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MarketRates>());
            clocks = entities.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            rules = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MatchRuleSet>());
            diplomacy = entities.CreateEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
        }

        public PlayerSlotId Slot { get; }

        // The slot's menus, kept while its economy stays the same.
        public C3BotMenus Menus { get; } = new();

        // The player command path: the same ownership filtering and per-kind
        // admission a client's command takes, scheduled for the next tick.
        public bool Submit(object command, out ulong submittedRequestId, out C3CommandRejectReason? rejection)
        {
            submittedRequestId = checked(++requestId);
            return world.GetExistingSystemManaged<C3AuthorityCommandReceiverSystem>()
                .SubmitForSlot(Slot, command, replies, submittedRequestId, out rejection);
        }

        // The economy replies since the last call.
        public void TakeReplies(List<C3EconomyCommandResult> into)
        {
            DynamicBuffer<C3EconomyCommandResult> results = entities.GetBuffer<C3EconomyCommandResult>(replies);
            foreach (C3EconomyCommandResult result in results) into.Add(result);
            results.Clear();
        }

        // The slot's ledger, economy and match state, for a seat's brief.
        public void Fill(C3BotBrief brief)
        {
            entities.CompleteAllTrackedJobs();
            ulong tick = clocks.GetSingleton<C3SimulationClock>().Tick;
            using (NativeArray<Entity> all = players.ToEntityArray(Allocator.Temp))
                foreach (Entity candidate in all)
                    if (entities.HasComponent<C3PlayerMatchState>(candidate))
                        brief.Results[entities.GetComponentData<C3PlayerResourceLedger>(candidate).PlayerSlot] =
                            entities.GetComponentData<C3PlayerMatchState>(candidate).Result;
            Scores(brief);
            Entity player = Player();
            if (player != Entity.Null)
            {
                C3PlayerResourceLedger ledger = entities.GetComponentData<C3PlayerResourceLedger>(player);
                for (int kind = 0; kind < brief.Stock.Length; kind++) brief.Stock[kind] = ledger.Available((C3ResourceKind)kind);
                if (entities.HasComponent<C3PlayerMatchState>(player))
                    brief.Result = entities.GetComponentData<C3PlayerMatchState>(player).Result;
            }

            if (TryGetEconomy(out C3PlayerEconomyState? economy))
            {
                brief.Population = economy!.Population;
                brief.Housing = economy.Housing;
                brief.Famine = economy.Famine;
            }

            brief.Peace = !peace.IsEmpty && peace.GetSingleton<C3PeacePeriod>().IsActive(tick);
            if (!market.IsEmpty)
            {
                C3MarketRates rates = market.GetSingleton<C3MarketRates>();
                brief.Buy = new double[rates.Buy.Length];
                brief.Sell = new double[rates.Sell.Length];
                for (int index = 0; index < rates.Buy.Length; index++) brief.Buy[index] = rates.Buy[index];
                for (int index = 0; index < rates.Sell.Length; index++) brief.Sell[index] = rates.Sell[index];
            }
        }

        // The scores the slot's player sees in the score table
        // (C3ServerEconomyReplicationSystem): while an undecided match hides
        // scores, its own and its allies' only.
        private void Scores(C3BotBrief brief)
        {
            C3MatchResultSystem? results = world.GetExistingSystemManaged<C3MatchResultSystem>();
            bool hidden = rules.TryGetSingleton(out C3MatchRuleSet set) && set.Rules.HideScores && results is { IsFinished: false };
            if (hidden)
                inspection.Refresh(diplomacy.IsEmpty ? default : entities.GetBuffer<C3DiplomacyMask>(diplomacy.GetSingletonEntity(), true),
                    results!.Results);
            foreach (C3PlayerEconomyState economy in C3PlayerEconomies.Of(entities).All)
                if (!hidden || inspection.CanInspect(economy.PlayerSlot, C3ControlSet.Of(Slot).Mask))
                    brief.Scores[economy.PlayerSlot] = economy.Score;
        }

        // The slot's entity of an id: what Options names hosts by.
        public bool TryGetOwn(ulong id, out Entity entity) =>
            world.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>().TryGetIndexedEntity(id, out entity) &&
            entities.HasComponent<WorldEntityOwner>(entity) &&
            entities.GetComponentData<WorldEntityOwner>(entity).SlotId == Slot && Alive(entity);

        public bool TryGetEconomy(out C3PlayerEconomyState? economy)
        {
            economy = null;
            Entity player = Player();
            return player != Entity.Null && C3PlayerEconomies.Of(entities).TryGet(entities, player, out economy);
        }

        // Each name is built once: a menu names many definitions.
        internal string Name(C3NationUnitIndex index) =>
            index.IsResolved ? Name(C3WorldCatalogAccess.Get(entities).NationUnits.DefinitionAt(index).Id) : string.Empty;

        internal string Name(C3NationUnitId definition)
        {
            if (!names.TryGetValue(definition, out string? name)) names.Add(definition, name = C3BotNames.Of(definition));
            return name;
        }

        private bool Alive(Entity entity) =>
            !entities.HasComponent<C3LifeState>(entity) || entities.GetComponentData<C3LifeState>(entity).IsAlive;

        private Entity Player()
        {
            using NativeArray<Entity> ledgers = players.ToEntityArray(Allocator.Temp);
            foreach (Entity candidate in ledgers)
                if (entities.GetComponentData<C3PlayerResourceLedger>(candidate).PlayerSlot == Slot.Value)
                    return candidate;
            return Entity.Null;
        }

        public void Dispose()
        {
            if (world.IsCreated)
            {
                if (entities.Exists(replies)) entities.DestroyEntity(replies);
                players.Dispose();
                peace.Dispose();
                market.Dispose();
                clocks.Dispose();
                rules.Dispose();
                diplomacy.Dispose();
            }
        }
    }

    internal static class C3BotNames
    {
        public static string Of(C3NationUnitId definition) => $"{definition.NationSid}/{definition.ObjectSid}";
        public static string Of(C3ResearchId research) => $"{research.NationSid}/{research.ResearchSid}";

        // A "country/object" name; false for a malformed one.
        public static bool TryParse(string name, out C3NationUnitId definition)
        {
            definition = default;
            int separator = name.IndexOf('/');
            if (separator <= 0 || separator == name.Length - 1) return false;
            definition = new C3NationUnitId(name[..separator], name[(separator + 1)..]);
            return true;
        }
    }
}
