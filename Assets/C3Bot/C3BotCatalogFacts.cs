// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Entities;

namespace C3Bot
{
    // What a slot may build, produce or research now, and the immutable facts of
    // gameplay definitions, from the world's catalogs and the slot's economy:
    // the rules the build and production menus apply, nothing about what to
    // choose.
    internal static class C3BotCatalogFacts
    {
        // A menu longer than this is cut, as no host's is.
        private const int MaximumOptions = 64;

        // A host's menu. Hosts of one kind share their menu while the slot's
        // economy and the host's research stay the same.
        public static HostOptions Options(C3BotSlot slot, EntityManager entities, ulong host, bool construction,
            C3WorldCatalogs? catalogs, C3PlayerEconomyState? economy)
        {
            if (catalogs == null || economy == null || !slot.TryGetOwn(host, out Entity entity) ||
                !entities.HasComponent<C3NationUnitIndex>(entity))
                return new HostOptions();
            C3NationUnitId definition = C3WorldCatalogAccess.IdOf(entities, entity);
            C3ResearchHostState state = !construction && entities.HasComponent<C3ResearchHostState>(entity)
                ? entities.GetComponentData<C3ResearchHostState>(entity)
                : default;
            return slot.Menus.Get(slot, catalogs, economy, definition, construction, state);
        }

        internal static HostOptions Build(Func<C3NationUnitId, string> name, C3WorldCatalogs catalogs, C3PlayerEconomyState economy,
            C3NationUnitId definition, bool construction, C3ResearchHostState state)
        {
            HostOptions options = new();
            if (construction && catalogs.Construction.TryGetMenu(definition, out IReadOnlyList<C3ConstructionMenuSlot>? menu))
            {
                foreach (C3ConstructionMenuSlot item in menu)
                {
                    if (item.Definition.PlacementKind == C3ConstructionPlacementKind.ResourceDeposit)
                    {
                        // One menu item builds whichever mine its deposit takes.
                        foreach (C3ResourceDepositKind kind in Enum.GetValues(typeof(C3ResourceDepositKind)))
                        {
                            C3ConstructionDefinition mine = catalogs.Construction.MineVariant(
                                definition.NationSid.ToString(), kind);
                            Add(mine.Id, item.Definition.Id, mine.UnitLockId, mine.UnitLockCount);
                        }

                        continue;
                    }

                    Add(item.Definition.Id, item.Definition.Id, item.Definition.UnitLockId, item.Definition.UnitLockCount);
                }
            }

            if (!construction && catalogs.Production.TryGetProducer(definition, out C3ProductionProducer? producer))
                foreach (C3ProductionOption item in producer.Options)
                    Add(item.Product, item.Product, item.UnitLockId, item.UnitLockCount);
            if (!construction)
                foreach (C3ResearchId id in catalogs.Research.Menu(definition))
                    if (options.Research.Count < MaximumOptions && catalogs.Research.TryGet(id, out C3Research? research))
                        options.Research.Add(Research(name, economy, catalogs, research, state));

            return options;

            void Add(C3NationUnitId id, C3NationUnitId command, string lockId, int lockCount)
            {
                if (options.Options.Count >= MaximumOptions) return;
                C3EconomyRules.UnitLock(economy, id, ref lockId, ref lockCount);
                ObjectOption option = new()
                {
                    Definition = name(id),
                    CommandDefinition = name(command),
                    Access = C3EconomyRules.ObjectAccess(economy, catalogs, id, lockId, lockCount),
                    QuantityLimit = lockId.Length > 0 ? lockCount : 0
                };
                AddCosts(option.Costs, C3EconomyRules.CurrentPrice(economy, catalogs, id));
                foreach (C3Prerequisite prerequisite in catalogs.Economy.Get(id).Prerequisites)
                    if (prerequisite is C3Prerequisite.CompletedObject building)
                        option.RequiredBuildings.Add(name(building.Definition));
                options.Options.Add(option);
            }
        }

        private static ResearchOption Research(Func<C3NationUnitId, string> name, C3PlayerEconomyState economy, C3WorldCatalogs catalogs,
            C3Research research, C3ResearchHostState host)
        {
            ResearchOption option = new()
            {
                Research = C3BotNames.Of(research.Id),
                Level = research.Level,
                Branch = research.Branch,
                Effect = research.EffectType,
                Value = research.EffectValue,
                Seconds = research.DurationSeconds,
                Access = C3EconomyRules.ResearchAccess(economy, catalogs.Research, research, host),
                Running = host.IsWorking && host.Research.Equals(catalogs.Match.ResearchIndexOrNone(research.Id))
            };
            foreach (C3NationUnitId target in research.Targets) option.Targets.Add(name(target));
            AddCosts(option.Costs, research.Costs);
            AddPrerequisites(option.RequiredBuildings, option.RequiredResearch, research.Prerequisites);
            return option;
        }

        public static DefinitionFacts Definition(EntityManager entities, string name)
        {
            DefinitionFacts facts = new() { Definition = name };
            if (!C3BotNames.TryParse(name, out C3NationUnitId id) ||
                !C3WorldCatalogAccess.TryGet(entities, out C3WorldCatalogs? catalogs) ||
                !catalogs.NationUnits.TryGet(id, out C3NationUnit? definition))
                return facts;
            facts.Known = true;
            facts.Usage = definition.Definition.Usage;
            facts.Building = definition.Definition.Building;
            facts.Score = definition.Definition.Score;
            facts.Housing = definition.Definition.FarmCapacity;
            facts.Market = definition.AiRole == catalogs.Rules.MarketAiRole;
            facts.MaterialMask = definition.Definition.MaterialMask;
            facts.VisionRadius = definition.Definition.VisionRadius;
            int attack = 0;
            foreach (C3WeaponMountDefinition weapon in definition.Definition.Combat.Weapons)
            {
                if (weapon.Kind is C3WeaponKind.None or C3WeaponKind.Heal) continue;
                facts.Armed = true;
                attack |= weapon.AttackMask;
                if (weapon.MaximumRange <= facts.AttackRange) continue;
                facts.AttackRange = weapon.MaximumRange;
                facts.AttackMinimumRange = weapon.MinimumRange;
                facts.AttackDamage = Math.Max(weapon.Damage, weapon.ProjectileDamage);
            }

            facts.AttackMask = attack & definition.Definition.KillMask;
            if (catalogs.Construction.TryGetDefinition(id, out C3ConstructionDefinition? construction))
            {
                facts.CollisionMaskSize = construction.CollisionMaskSize;
                if (construction.Mine != null) facts.MineCapacity = construction.Mine.Capacity;
                if (construction.Mine != null)
                    facts.MineResource = construction.Mine.ResourceKind switch
                    {
                        C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
                        C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
                        _ => C3ResourceKind.Coal
                    };
            }

            if (catalogs.Production.TryGetProducer(id, out C3ProductionProducer? producer))
                foreach (C3ProductionOption option in producer.Options)
                    facts.Products.Add(C3BotNames.Of(option.Product));
            foreach (C3ResearchId research in catalogs.Research.Menu(id)) facts.Research.Add(C3BotNames.Of(research));

            facts.AiRole = definition.AiRole;
            facts.AiForce = definition.Definition.AiForce;
            facts.Medium = definition.Definition.Medium;
            facts.MaxHitPoints = definition.Definition.MaxHitPoints;
            facts.Shield = definition.Definition.Shield;
            facts.BuildSeconds = definition.Definition.BuildTimeSeconds;
            facts.Artillery = definition.Definition.Artillery;
            facts.Wall = definition.Definition.Wall;
            facts.Gate = definition.Definition.Gate;
            facts.Capturable = definition.Definition.Capture && CapturePolicy(entities).Allows(definition.Definition.Building,
                definition.Definition.Artillery, definition.Definition.Usage == C3ObjectUsage.Center, unfinished: false);
            facts.CanCapture = definition.Definition.CanCapture;
            facts.TransportCapacity = definition.Definition.Transport?.Capacity ?? 0;
            if (definition.Definition.UnitMotion is { } motion)
                facts.Speed = motion.MoveDistancePerStep * 1000f / motion.MoveStepIntervalMilliseconds;
            C3ObjectEconomyDefinition economy = catalogs.Economy.Get(id);
            facts.Mercenary = economy.Mercenary;
            AddCosts(facts.BaseCosts, definition.Definition.Costs);
            AddCosts(facts.Upkeep, economy.Consume);
            AddPrerequisites(facts.RequiredBuildings, facts.RequiredResearch, economy.Prerequisites);
            if (catalogs.Formations.TryGetRecruitment(id.NationSid.ToString(), id.ObjectSid.ToString(),
                    out C3FormationRecruitment? recruitment))
            {
                facts.Recruitment = new SquadRecruitment
                {
                    Drummer = C3BotNames.Of(new C3NationUnitId(id.NationSid.ToString(), recruitment.DrummerSid)),
                    NeedsDrummer = recruitment.HasSeparateLeaders
                };
                foreach (string troop in recruitment.UnitSids)
                    facts.Recruitment.Troops.Add(C3BotNames.Of(new C3NationUnitId(id.NationSid.ToString(), troop)));
                for (int group = 0; group < recruitment.FormationMasks.Count; group++)
                    foreach (int formationId in recruitment.FormationMasks[group])
                        if (catalogs.Formations.TryGet(formationId, out C3Formation formation))
                            facts.Recruitment.Formations.Add(new SquadFormation
                            {
                                Id = formation.Id, Group = group, Units = formation.UnitCount,
                                Width = formation.Width, Height = formation.Height
                            });
            }

            return facts;
        }

        // The match's capture rule; a world without one captures by default.
        private static C3CapturePolicy CapturePolicy(EntityManager entities)
        {
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CapturePolicy>());
            return query.TryGetSingleton(out C3CapturePolicy policy) ? policy : default;
        }

        private static void AddCosts(ICollection<Cost> into, IReadOnlyList<C3ResourceCost> costs)
        {
            foreach (C3ResourceCost cost in costs)
                if (cost.Amount != 0)
                    into.Add(new Cost { Kind = cost.Kind, Amount = cost.Amount });
        }

        private static void AddPrerequisites(ICollection<string> buildings, ICollection<string> research,
            IReadOnlyList<C3Prerequisite> prerequisites)
        {
            foreach (C3Prerequisite prerequisite in prerequisites)
                switch (prerequisite)
                {
                    case C3Prerequisite.CompletedObject building:
                        buildings.Add(C3BotNames.Of(building.Definition));
                        break;
                    case C3Prerequisite.CompletedResearch completed:
                        research.Add(C3BotNames.Of(completed.Research));
                        break;
                }
        }
    }

    // Seats can gain or lose access to a shared research while each building has its own level and work in progress.
    internal sealed class C3BotMenus
    {
        private readonly Dictionary<(C3NationUnitId Definition, bool Construction, int Level, C3ResearchIndex Running), HostOptions> menus = new();
        private C3PlayerEconomyState? economy;
        private uint economyRevision;

        public HostOptions Get(C3BotSlot slot, C3WorldCatalogs catalogs, C3PlayerEconomyState current,
            C3NationUnitId definition, bool construction, C3ResearchHostState state)
        {
            if (!ReferenceEquals(current, economy) || current.Revision != economyRevision)
            {
                economy = current;
                economyRevision = current.Revision;
                menus.Clear();
            }

            var key = (definition, construction, state.IndividualLevel, state.Research);
            if (!menus.TryGetValue(key, out HostOptions? menu))
            {
                menu = C3BotCatalogFacts.Build(slot.Name, catalogs, current, definition, construction, state);
                menus.Add(key, menu);
            }
            return menu;
        }
    }
}
