// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // The one writer of a running world's rules: C3MatchRuleSet and what
    // the rules make of its components (C3RuleComponents), on Continue, a
    // world edit or a restore alike, and the world object limit a script
    // sets. The bootstrap's rules are the start rules, which only
    // materialization and file metadata read; everyone else reads Live.
    public static class C3Rules
    {
        // The one read of the live rules, the content rules with them.
        public static C3MatchRules Live(EntityManager manager)
        {
            using EntityQuery rules = manager.CreateEntityQuery(ComponentType.ReadOnly<C3MatchRuleSet>());
            return Live(manager, rules);
        }

        internal static C3MatchRules Live(EntityManager manager, EntityQuery rules)
        {
            Entity authority = rules.GetSingletonEntity();
            C3MatchRules live = C3MatchRules.Of(manager.GetComponentData<C3MatchRuleSet>(authority).Values,
                manager.World.GetExistingSystemManaged<C3MatchContentRuleSet>()?.Content ?? C3MatchContentRules.Default);
            if (!manager.HasComponent<C3WorldLimits>(authority)) return live;
            int limit = manager.GetComponentData<C3WorldLimits>(authority).ObjectLimit;
            return limit == C3MatchRules.MaximumWorldObjects ? live : live.WithWorldObjectLimit(limit);
        }

        // A running world takes new rules. What the world holds stays: a
        // lowered population limit or a dropped Military rule only blocks
        // new units, buildings and research (C3EconomyRules.ChangeRules).
        public static void Change(EntityManager manager, C3MatchRules rules) => Change(manager, Live(manager), rules);

        // saved: the rules the world holds now, which a restored world
        // names before its components follow them.
        internal static void Change(EntityManager manager, C3MatchRules saved, C3MatchRules rules)
        {
            if (rules.WorldObjectLimit is { } limit) SetObjectLimit(manager, limit);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(manager);
            C3MatchPresets presets = catalogs.Presets;
            rules = presets.Complete(rules).WithWorldObjectLimit(null);
            if (presets.Complete(saved).WithWorldObjectLimit(null).Equals(rules)) return;
            C3SimulationClock clock;
            using (EntityQuery clocks = manager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>()))
                clock = clocks.GetSingleton<C3SimulationClock>();
            ulong tick = clock.Tick;
            using (EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<C3MatchRuleSet>()))
                C3RuleComponents.Write(manager, query.GetSingletonEntity(), rules, presets, catalogs.Rules, clock.TicksPerSecond);

            foreach (C3PlayerEconomyState economy in C3PlayerEconomies.Of(manager).All)
                C3EconomyRules.ChangeRules(economy, catalogs, saved, rules);
            if (saved.Patrol && !rules.Patrol)
            {
                using EntityQuery units = manager.CreateEntityQuery(ComponentType.ReadOnly<C3UnitOrder>());
                using NativeArray<Entity> patrollers = units.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in patrollers)
                {
                    DynamicBuffer<C3UnitOrder> orders = manager.GetBuffer<C3UnitOrder>(entity);
                    for (int index = 0; index < orders.Length; index++)
                    {
                        if (orders[index].Kind != C3UnitOrderKind.Patrol) continue;
                        C3OrderCommands.Stop(manager, entity);
                        break;
                    }
                }
            }
            // A running match's peers and recorder hold each economy as last
            // sent, so every player's goes out again.
            using EntityQuery ledgers = manager.CreateEntityQuery(ComponentType.ReadWrite<C3PlayerResourceLedger>());
            using NativeArray<Entity> all = ledgers.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
                if (manager.HasComponent<C3EconomyReplication>(entity))
                    C3EconomyAuthority.MarkDirty(manager, entity, tick);
            // A map's own resources give way to the chosen amount.
            if (!presets.IsFromMap(saved) || presets.IsFromMap(rules)) return;
            int amount = presets.ResourceAmount(rules);
            foreach (Entity entity in all)
            {
                C3PlayerResourceLedger ledger = manager.GetComponentData<C3PlayerResourceLedger>(entity);
                ledger.Food = ledger.Wood = ledger.Stone = ledger.Gold = ledger.Iron = ledger.Coal = amount;
                ledger.Revision = checked(ledger.Revision + 1);
                manager.SetComponentData(entity, ledger);
                if (manager.HasComponent<C3ResourceReplication>(entity))
                    C3EconomyAuthority.MarkResourcesDirty(manager, entity, tick);
            }
        }

        // The world object limit from now on: no slot produces, builds or
        // places past it.
        public static void SetObjectLimit(EntityManager manager, int limit)
        {
            if (!C3MatchRules.IsValidWorldObjectLimit(limit)) throw new System.ArgumentOutOfRangeException(nameof(limit));
            using EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadWrite<C3WorldLimits>());
            query.SetSingleton(new C3WorldLimits { ObjectLimit = limit });
        }

        // The materializer's: a new world starts with its prescribed limit.
        internal static void SetObjectLimit(EntityManager manager, Entity authority, int limit)
        {
            var limits = new C3WorldLimits { ObjectLimit = limit };
            if (manager.HasComponent<C3WorldLimits>(authority)) manager.SetComponentData(authority, limits);
            else manager.AddComponentData(authority, limits);
        }

        public static int ObjectCapacity(EntityManager manager)
        {
            using EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<C3WorldLimits>());
            return System.Math.Max(0, query.GetSingleton<C3WorldLimits>().ObjectLimit - C3EconomyAuthority.TotalObjects(manager));
        }
    }
}
