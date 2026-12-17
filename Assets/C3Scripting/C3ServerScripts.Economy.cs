// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Bot;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Scripting
{
    // A slot's stock of each resource.
    [C3LuaRecord]
    internal sealed class C3ScriptStock
    {
        public int Food;
        public int Wood;
        public int Stone;
        public int Gold;
        public int Iron;
        public int Coal;
    }

    // A slot's match statistics as its economy keeps them: what it owns,
    // its score, its kills and losses, and per definition ("country/object")
    // how many it built, lost and killed with.
    [C3LuaRecord]
    internal sealed class C3ScriptStatistics
    {
        public int Objects;
        public int Population;
        public int Score;
        public int Kills;
        public int Losses;
        public List<C3ScriptUnitStatistics> Units = new();
    }

    [C3LuaRecord]
    internal sealed class C3ScriptUnitStatistics
    {
        public string Definition = string.Empty;
        public int Built;
        public int Lost;
        public int Killed;
    }

    // A slot's shortages and population as its economy keeps them: its
    // famine (no food) and rebellion (no gold), the units it feeds, the cap
    // the match rules set (0 for none), what its buildings house and what
    // production may fill.
    [C3LuaRecord]
    internal sealed class C3ScriptEconomyState
    {
        public bool Famine;
        public bool Rebellion;
        public int Population;
        public int PopulationLimit;
        public int PopulationCapacity;
        public int Housing;
        // Every object the slot holds, as the world object limit counts them.
        public int Objects;
    }

    // One order of a producer's queue: its product's definition, how many
    // are left (-1 repeats), the seconds of the item under way.
    [C3LuaRecord]
    internal sealed class C3ScriptProductionOrder
    {
        public uint Product;
        public int Amount;
        public float Progress;
    }

    // The market's shared rates, each a list by resource (C3ResourceKind,
    // Food first): what a unit of each costs to buy and fetches sold, and
    // the defaults they recover to.
    [C3LuaRecord]
    internal sealed class C3ScriptMarket
    {
        public List<double> Buy = new();
        public List<double> Sell = new();
        public List<double> DefaultBuy = new();
        public List<double> DefaultSell = new();

        public static C3ScriptMarket Of(in C3MarketRates rates, C3MarketDefinition definition)
        {
            var market = new C3ScriptMarket();
            for (int kind = 0; kind < C3MarketRates.ResourceCount; kind++)
            {
                market.Buy.Add(rates.Buy[kind]);
                market.Sell.Add(rates.Sell[kind]);
                market.DefaultBuy.Add(definition.BuyDefault[kind]);
                market.DefaultSell.Add(definition.SellDefault[kind]);
            }
            return market;
        }
    }

    // A weapon of a definition as a slot's research and match rules leave
    // it: its damage, the ticks it recovers after a shot, its dispersion
    // and what one shot costs.
    [C3LuaRecord]
    internal sealed class C3ScriptWeaponStats
    {
        public int Damage;
        public float RecoveryTicks;
        public float Dispersion;
        public C3ScriptStock Cost = new();
    }

    // What the server's and the player's client's economy reads share: a
    // slot's economy asked of a definition or research by "country/name".
    internal static class C3ScriptEconomyReads
    {
        // Why the slot may not produce or build the definition now, as its
        // menus ask it; nil when it may.
        public static string? Access(C3PlayerEconomyState player, C3WorldCatalogs catalogs, string name, string call)
        {
            C3NationUnitId id = Definition(catalogs, name, call);
            C3EconomyBlockReason reason = C3EconomyRules.ObjectAccess(player, catalogs, id, string.Empty, 0);
            return reason == C3EconomyBlockReason.None ? null : reason.ToString();
        }

        // The research's availability to the slot (C3ResearchAvailability).
        public static string Research(C3PlayerEconomyState player, C3WorldCatalogs catalogs, string name, string call) =>
            player.Research(ResearchDefinition(catalogs, name, call)).Availability.ToString();

        public static bool Researched(C3PlayerEconomyState player, C3WorldCatalogs catalogs, string name, string call) =>
            player.ResearchState(ResearchDefinition(catalogs, name, call)).Availability == C3ResearchAvailability.Completed;

        private static C3Research ResearchDefinition(C3WorldCatalogs catalogs, string name, string call)
        {
            int separator = name.IndexOf('/');
            if (separator <= 0 || separator == name.Length - 1 ||
                !catalogs.Research.TryGet(new C3ResearchId(name[..separator], name[(separator + 1)..]), out C3Research? research))
                throw new C3LuaException($"{call}: no research is named {name}.");
            return research;
        }

        // The definition's weapon (from 1) as the slot fires it; nil past its last.
        public static C3ScriptWeaponStats? Weapon(C3PlayerEconomyState player, C3WorldCatalogs catalogs, string name, int index,
            string call)
        {
            C3NationUnitId id = Definition(catalogs, name, call);
            catalogs.NationUnits.TryGet(id, out C3NationUnit? definition);
            var weapons = definition!.Definition.Combat.Weapons;
            if (index < 1 || index > weapons.Count) return null;
            C3WeaponMountDefinition weapon = weapons[index - 1];
            C3WeaponResearch research = player.DefinitionResearch(id).Weapon(index - 1);
            var stats = new C3ScriptWeaponStats
            {
                Damage = research.Damage(weapon.Damage), RecoveryTicks = weapon.RecoveryTicks * research.PauseFactor,
                Dispersion = weapon.Dispersion * research.DispersionFactor
            };
            foreach (C3WeaponResourceCost cost in C3EconomyRules.WeaponCosts(player, catalogs, id))
            {
                if (cost.Slot != index - 1) continue;
                foreach (C3ResourceCost each in cost.Costs) Add(stats.Cost, each.Kind, each.Amount);
            }
            return stats;
        }

        public static C3ScriptEconomyState State(C3PlayerEconomyState player) => new()
        {
            Famine = player.Famine, Rebellion = player.Rebellion, Population = player.Population,
            PopulationLimit = player.PopulationLimit, PopulationCapacity = player.PopulationCapacity, Housing = player.Housing,
            Objects = player.TotalObjects
        };

        private static C3NationUnitId Definition(C3WorldCatalogs catalogs, string name, string call) =>
            C3BotNames.TryParse(name, out C3NationUnitId id) && catalogs.NationUnits.TryGet(id, out _)
                ? id
                : throw new C3LuaException($"{call}: no definition is named {name}.");

        private static void Add(C3ScriptStock stock, C3ResourceKind kind, int amount)
        {
            switch (kind)
            {
                case C3ResourceKind.Food: stock.Food += amount; break;
                case C3ResourceKind.Wood: stock.Wood += amount; break;
                case C3ResourceKind.Stone: stock.Stone += amount; break;
                case C3ResourceKind.Gold: stock.Gold += amount; break;
                case C3ResourceKind.Iron: stock.Iron += amount; break;
                case C3ResourceKind.Coal: stock.Coal += amount; break;
            }
        }
    }

    internal sealed partial class C3ServerScripts
    {
        // The market's rates as trades and their recovery leave them.
        [C3ScriptFunction("economy.market")]
        private C3ScriptMarket Market()
        {
            using EntityQuery query = Entities.CreateEntityQuery(ComponentType.ReadOnly<C3MarketRates>());
            return C3ScriptMarket.Of(query.GetSingleton<C3MarketRates>(), C3WorldCatalogAccess.Get(Entities).Market);
        }

        // Caps the slot's population as the match's limit rule does (0 for
        // no cap), housing unlimited or not as it was.
        [C3ScriptFunction("economy.set_population_limit")]
        private void SetPopulationLimit(int slot, int limit)
        {
            if (limit < 0) throw new C3LuaException("server.economy.set_population_limit takes a limit from 0.");
            if (!C3EconomyAuthority.TryGetPlayer(Entities, (uint)slot, out Entity entity, out C3PlayerEconomyState player))
                throw new C3LuaException($"server.economy.set_population_limit: no slot {slot}.");
            player.SetPopulationLimit(limit, player.HousingUnlimited);
            // Its replica hears the new housing.
            C3EconomyAuthority.MarkDirty(Entities, entity, Clock.Tick);
        }

        // Every object the slots hold together, as the world object limit counts them.
        [C3ScriptFunction("economy.objects")]
        private int Objects() => C3EconomyAuthority.TotalObjects(Entities);

        // The world object limit from now on: no slot produces or builds
        // past it.
        [C3ScriptFunction("economy.set_object_limit")]
        private void SetObjectLimit(int limit)
        {
            if (!C3MatchRules.IsValidWorldObjectLimit(limit))
                throw new C3LuaException($"server.economy.set_object_limit takes a limit from 0 to {C3MatchRules.MaximumWorldObjects}.");
            C3Rules.SetObjectLimit(Entities, limit);
        }

        // The slot's shortages and population.
        [C3ScriptFunction("economy.state")]
        private C3ScriptEconomyState State(int slot) => C3ScriptEconomyReads.State(Player(slot, "server.economy.state"));

        // Why the slot may not produce or build the "country/object"
        // definition now; nil when it may.
        [C3ScriptFunction("economy.access")]
        private string? Access(int slot, string definition) =>
            C3ScriptEconomyReads.Access(Player(slot, "server.economy.access"), C3WorldCatalogAccess.Get(Entities), definition,
                "server.economy.access");

        // Whether the slot completed the "country/research" research, even
        // where the match's rules have since locked it.
        [C3ScriptFunction("economy.researched")]
        private bool Researched(int slot, string research) =>
            C3ScriptEconomyReads.Researched(Player(slot, "server.economy.researched"), C3WorldCatalogAccess.Get(Entities), research,
                "server.economy.researched");

        // The "country/research" research's availability to the slot:
        // Locked, Available or Completed.
        [C3ScriptFunction("economy.research")]
        private string Research(int slot, string research) =>
            C3ScriptEconomyReads.Research(Player(slot, "server.economy.research"), C3WorldCatalogAccess.Get(Entities), research,
                "server.economy.research");

        // The "country/object" definition's weapon (from 1) as the slot's
        // research and the match rules leave it; nil past its last.
        [C3ScriptFunction("economy.weapon")]
        private C3ScriptWeaponStats? Weapon(int slot, string definition, int index) =>
            C3ScriptEconomyReads.Weapon(Player(slot, "server.economy.weapon"), C3WorldCatalogAccess.Get(Entities), definition, index,
                "server.economy.weapon");

        private C3PlayerEconomyState Player(int slot, string call) =>
            C3EconomyAuthority.TryGetPlayer(Entities, (uint)slot, out _, out C3PlayerEconomyState player)
                ? player
                : throw new C3LuaException($"{call}: no slot {slot}.");

        // The producer's queue, its head first; empty for an object that
        // produces nothing.
        [C3ScriptFunction("economy.production")]
        private List<C3ScriptProductionOrder> Production(double id)
        {
            Entity producer = Living(id, "server.economy.production");
            List<C3ScriptProductionOrder> queue = new();
            if (!Entities.HasBuffer<C3ProductionOrder>(producer)) return queue;
            foreach (C3ProductionOrder order in Entities.GetBuffer<C3ProductionOrder>(producer, true))
                queue.Add(new C3ScriptProductionOrder { Product = order.Product.Value, Amount = order.Amount, Progress = order.ProgressSeconds });
            return queue;
        }

        // Has the item under way at the head of the producer's queue done,
        // to be born on its next production pass as its timer would have
        // it; false when its queue is empty.
        [C3ScriptFunction("economy.finish_production")]
        private bool FinishProduction(double id)
        {
            Entity producer = Living(id, "server.economy.finish_production");
            if (!Entities.HasBuffer<C3ProductionOrder>(producer)) return false;
            DynamicBuffer<C3ProductionOrder> queue = Entities.GetBuffer<C3ProductionOrder>(producer);
            if (queue.Length == 0) return false;
            C3ProductionOrder head = queue[0];
            head.ProgressSeconds = float.MaxValue;
            queue[0] = head;
            return true;
        }

        // The slot's stock.
        [C3ScriptFunction("economy.stock")]
        private C3ScriptStock Resources(int slot)
        {
            using EntityQuery ledgers = Entities.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            using NativeArray<C3PlayerResourceLedger> all = ledgers.ToComponentDataArray<C3PlayerResourceLedger>(Allocator.Temp);
            foreach (C3PlayerResourceLedger ledger in all)
                if (ledger.PlayerSlot == (uint)slot)
                    return new C3ScriptStock
                    {
                        Food = ledger.Available(C3ResourceKind.Food), Wood = ledger.Available(C3ResourceKind.Wood),
                        Stone = ledger.Available(C3ResourceKind.Stone), Gold = ledger.Available(C3ResourceKind.Gold),
                        Iron = ledger.Available(C3ResourceKind.Iron), Coal = ledger.Available(C3ResourceKind.Coal)
                    };
            throw new C3LuaException($"server.economy.stock: no slot {slot}.");
        }

        // Sets the slot's stock of a resource (C3ResourceKind), as the
        // editor's resource field does.
        [C3ScriptFunction("economy.set_stock")]
        private void SetResource(int slot, C3ResourceKind kind, int amount) => Edit(new C3WorldEdit
        {
            ResourcePlayer = new PlayerSlotId((uint)slot), ResourceKind = kind, ResourceAmount = amount
        }, "server.economy.set_stock");

        // The slot's statistics.
        [C3ScriptFunction("economy.statistics")]
        private C3ScriptStatistics Statistics(int slot)
        {
            if (!C3EconomyAuthority.TryGetPlayer(Entities, (uint)slot, out _, out C3PlayerEconomyState player))
                throw new C3LuaException($"server.economy.statistics: no slot {slot}.");
            var answer = new C3ScriptStatistics
            {
                Objects = player.TotalObjects, Population = player.Population, Score = player.Score, Kills = player.Kills,
                Losses = player.Losses
            };
            foreach (KeyValuePair<C3NationUnitId, C3UnitStatistics> row in player.Statistics.Units)
                answer.Units.Add(new C3ScriptUnitStatistics
                {
                    Definition = C3BotNames.Of(row.Key), Built = row.Value.Built, Lost = row.Value.Lost, Killed = row.Value.Killed
                });
            return answer;
        }

        // Moves the tick the research the host works on finishes at
        // (server.components.ResearchHostState), as its timer would have
        // it; false when it works on none.
        [C3ScriptFunction("economy.finish_research")]
        private bool FinishResearch(double id, double tick)
        {
            Entity host = Living(id, "server.economy.finish_research");
            if (!Entities.HasComponent<C3World.C3ResearchHostState>(host)) return false;
            C3World.C3ResearchHostState state = Entities.GetComponentData<C3World.C3ResearchHostState>(host);
            if (!state.IsWorking) return false;
            state.FinishTick = (ulong)tick;
            Entities.SetComponentData(host, state);
            return true;
        }

        // Hands the living object with that ID to the slot as the economy
        // does: a capture's way when capture (diplomacy checked, the
        // captor's statistics), a shortage's otherwise; whether it changed
        // hands.
        [C3ScriptFunction("economy.transfer")]
        private bool Transfer(double id, int slot, bool capture) =>
            C3EconomyAuthority.TransferOwnership(Server.World, Living(id, "server.economy.transfer"), (uint)slot, Clock.Tick, capture);

        // Raises the maximum hit points by lifePercent and adds to the shield
        // the slot's objects of the "country/object" definition are born or
        // taken over with, as a hit point or shield research does; its living
        // ones keep theirs.
        [C3ScriptFunction("economy.add_health_modifier")]
        private void AddHealthModifier(int slot, string definition, int lifePercent, int shield)
        {
            if (!C3BotNames.TryParse(definition, out C3NationUnitId id) ||
                !Server.Bootstrap.Catalogs.NationUnits.TryGet(id, out C3NationUnit unit))
                throw new C3LuaException($"server.economy.add_health_modifier: no definition is named {definition}.");
            if (!C3EconomyAuthority.TryGetPlayer(Entities, (uint)slot, out _, out C3PlayerEconomyState player))
                throw new C3LuaException($"server.economy.add_health_modifier: no slot {slot}.");
            player.SetHealthModifier(id, player.HealthModifier(id).WithLife(unit, lifePercent).WithShield(shield));
        }
    }
}
