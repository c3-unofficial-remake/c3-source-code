// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;

namespace C3World
{
    public enum C3EconomyBlockReason : byte
    {
        None, Disabled, MissingBuilding, MissingResearch, QuantityLimit,
        PopulationLimit, ArtilleryLimit, WorldObjectLimit, InsufficientResources,
        UnsupportedResearch, HostBusy, ResearchRunning, ResearchCompleted, InvalidConstruction,
        // Ingress refused the command; a CommandRejected already says why.
        Rejected,
        ResourceCapacity
    }

    public static class C3EconomyRules
    {
        // The rules a match starts with, for one player.
        public static void ApplyRules(C3PlayerEconomyState player, C3WorldCatalogs catalogs, C3MatchRules rules) =>
            Apply(player, catalogs, rules, null);

        // A continued match changing its rules: they lock and unlock from
        // here on as if the match had started with them, and what was built,
        // trained or researched stays. The locks go and come back with the
        // new rules; price and mortar changes of a dropped rule are undone.
        public static void ChangeRules(C3PlayerEconomyState player, C3WorldCatalogs catalogs,
            C3MatchRules from, C3MatchRules to)
        {
            player.ClearRuleLocks();
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnit definition = catalogs.NationUnits.DefinitionAt(index);
                if (from.Cannons == C3CannonRule.ExpensiveCannons && to.Cannons != from.Cannons && definition.Definition.Artillery)
                    DividePrice(player, definition, catalogs.Rules.ExpensiveCannonsFactor);
                if (from.MarketDip == C3MarketDipRule.ExpensiveMercs && to.MarketDip != from.MarketDip &&
                    catalogs.Economy.Get(definition.Id).Mercenary)
                    DividePrice(player, definition, catalogs.Rules.ExpensiveMercenariesFactor);
                if (from.Mortars != to.Mortars) ChangeMortarStats(player, catalogs, definition, from.Mortars, -1);
            }
            Apply(player, catalogs, to, from);
        }

        // With from, only the price and mortar changes of rules that changed apply.
        private static void Apply(C3PlayerEconomyState player, C3WorldCatalogs catalogs, C3MatchRules rules,
            C3MatchRules? from)
        {
            ApplyStartingPolicy(player, catalogs, rules.Century);
            ApplyBalloonRule(player, catalogs.Research, rules.Balloon);
            ApplyCannonRule(player, catalogs, rules.Cannons, from?.Cannons != rules.Cannons);
            ApplyMortarRule(player, catalogs, rules.Mortars, from?.Mortars != rules.Mortars);
            ApplyMarketDipRule(player, catalogs, rules.MarketDip, from?.MarketDip != rules.MarketDip);
            ApplyContentRules(player, catalogs, rules.Content);
            C3PopulationPreset limit = catalogs.Presets.PopulationLimits[rules.Limit];
            player.SetPopulationLimit(limit.Units, limit.NoHousing);
        }

        // A banned object or research locks like any rule lock; a unit's
        // limit replaces the original's (UnitLock).
        private static void ApplyContentRules(C3PlayerEconomyState player, C3WorldCatalogs catalogs,
            C3MatchContentRules content)
        {
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnitId id = catalogs.NationUnits.DefinitionAt(index).Id;
                string country = id.NationSid.ToString(), sid = id.ObjectSid.ToString();
                if (content.Bans(country, sid)) player.DisableObject(id);
                if (content.Limit(country, sid) is { } limit) player.SetUnitLimit(id, limit);
            }
            foreach (C3Research research in catalogs.Research.Definitions)
            {
                C3ResearchId id = research.Id;
                if (content.Bans(id.NationSid.ToString(), id.ResearchSid.ToString(), ResearchSuffix(id)))
                    player.DisableResearch(id);
            }
        }

        // A research sid without its country prefix, which every nation's shares.
        public static string ResearchSuffix(C3ResearchId id)
        {
            string country = id.NationSid.ToString(), sid = id.ResearchSid.ToString();
            return sid.StartsWith(country, StringComparison.Ordinal) ? sid[country.Length..] : sid;
        }

        // The quantity lock an object's menu option counts against: the
        // original's, or the match's limit on the object itself.
        public static void UnitLock(C3PlayerEconomyState player, C3NationUnitId id, ref string lockSid, ref int lockCount)
        {
            if (player.UnitLimit(id) is not { } limit) return;
            lockSid = id.ObjectSid.ToString();
            lockCount = limit;
        }

        // "Disabled" locks the century over whatever the player has: one
        // researched, or still being researched, gives nothing while it holds
        // (LockCentury), and counts again once a continued match drops it.
        public static void ApplyStartingPolicy(C3PlayerEconomyState player, C3WorldCatalogs catalogs,
            C3CenturyPolicy policy)
        {
            if (policy == C3CenturyPolicy.Default) return;
            C3ResearchCatalog catalog = catalogs.Research;
            foreach (var id in catalog.Centuries)
            {
                if (!catalog.TryGet(id, out var research) || research.Effect is not C3ResearchEffect.Access)
                    throw new InvalidOperationException($"Starting century has unsupported effects: {id}.");
            }
            foreach (var id in catalog.Centuries)
            {
                catalog.TryGet(id, out var research);
                var access = (C3ResearchEffect.Access)research!.Effect;
                if (policy == C3CenturyPolicy.Disabled)
                    LockCentury(player, catalogs, id, access);
                else if (policy == C3CenturyPolicy.Completed)
                {
                    // The grant happens once; a century researched or being
                    // researched already keeps its own course.
                    C3PlayerResearchStatus status = player.ResearchState(research);
                    if (status.Availability == C3ResearchAvailability.Completed || status.HostId != 0) continue;
                    foreach (var target in access.EnabledObjects)
                        player.EnableObject(target);
                    player.SetResearch(id, new C3PlayerResearchStatus(C3ResearchAvailability.Completed));
                    foreach (var target in catalog.ActivatedBy(id))
                    {
                        catalog.TryGet(target, out var next);
                        if (player.ResearchState(next!).Availability == C3ResearchAvailability.Locked)
                            player.SetResearch(target, new C3PlayerResearchStatus(C3ResearchAvailability.Available));
                    }
                }
                else throw new ArgumentOutOfRangeException(nameof(policy));
            }
        }

        // What a match started without the century never gets, from the
        // catalog alone: the century, the objects it enables, the research it
        // activates, every object or research that needs one of them, and the
        // units only those objects train, such as the 18th-century troops of
        // its barracks.
        private static void LockCentury(C3PlayerEconomyState player, C3WorldCatalogs catalogs, C3ResearchId century,
            C3ResearchEffect.Access access)
        {
            var objects = new HashSet<C3NationUnitId>();
            foreach (var target in access.EnabledObjects)
                if (!catalogs.Economy.Get(target).EnabledMember) objects.Add(target);
            var research = new HashSet<C3ResearchId>(catalogs.Research.ActivatedBy(century)) { century };
            bool Gated(IReadOnlyList<C3Prerequisite> prerequisites)
            {
                foreach (C3Prerequisite prerequisite in prerequisites)
                    if (prerequisite is C3Prerequisite.CompletedResearch completed && research.Contains(completed.Research) ||
                        prerequisite is C3Prerequisite.CompletedObject built && objects.Contains(built.Definition))
                        return true;
                return false;
            }
            var producers = new Dictionary<C3NationUnitId, List<C3NationUnitId>>();
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnitId producer = catalogs.NationUnits.DefinitionAt(index).Id;
                if (!catalogs.Production.TryGetMenu(producer, out var options)) continue;
                foreach (C3ProductionOption option in options)
                {
                    if (!producers.TryGetValue(option.Product, out var list))
                        producers.Add(option.Product, list = new List<C3NationUnitId>());
                    list.Add(producer);
                }
            }
            for (bool grew = true; grew;)
            {
                grew = false;
                for (int index = 0; index < catalogs.NationUnits.Count; index++)
                {
                    C3NationUnitId target = catalogs.NationUnits.DefinitionAt(index).Id;
                    if (objects.Contains(target)) continue;
                    if (Gated(catalogs.Economy.Get(target).Prerequisites) ||
                        producers.TryGetValue(target, out var trainedBy) && trainedBy.TrueForAll(objects.Contains))
                        grew |= objects.Add(target);
                }
                foreach (C3Research next in catalogs.Research.Definitions)
                    if (!research.Contains(next.Id) && Gated(next.Prerequisites))
                        grew |= research.Add(next.Id);
            }
            foreach (var target in objects) player.DisableObject(target);
            foreach (var target in research) player.DisableResearch(target);
        }

        // The original's "With" applies the balloon research to every player
        // at the start, so it is locked here; the fog side follows the rule
        // (C3VisionTeam.RevealedUnder). The original's "No" is a ban of that
        // research.
        private static void ApplyBalloonRule(C3PlayerEconomyState player, C3ResearchCatalog catalog,
            C3BalloonRule rule)
        {
            if (rule == C3BalloonRule.Default) return;
            if (rule != C3BalloonRule.With) throw new ArgumentOutOfRangeException(nameof(rule));
            foreach (C3Research research in catalog.Definitions)
                if (research.Effect is C3ResearchEffect.Balloon) player.DisableResearch(research.Id);
        }

        // The original's cannon rule; its no-cannons values are bans here.
        private static void ApplyCannonRule(C3PlayerEconomyState player, C3WorldCatalogs catalogs, C3CannonRule rule,
            bool prices)
        {
            if (rule == C3CannonRule.Default) return;
            if (rule != C3CannonRule.ExpensiveCannons) throw new ArgumentOutOfRangeException(nameof(rule));
            if (!prices) return;
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnit definition = catalogs.NationUnits.DefinitionAt(index);
                if (definition.Definition.Artillery) MultiplyPrice(player, definition, catalogs.Rules.ExpensiveCannonsFactor);
            }
        }

        // The Renaissance mod's rule changes the supermortar only; its
        // "without" is a ban here.
        private static void ApplyMortarRule(C3PlayerEconomyState player, C3WorldCatalogs catalogs, C3MortarRule rule,
            bool stats)
        {
            player.SetMortarRule(rule);
            if (rule == C3MortarRule.Default || !stats) return;
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
                ChangeMortarStats(player, catalogs, catalogs.NationUnits.DefinitionAt(index), rule, 1);
        }

        // The stronger or weaker supermortar weapon (C3RuleCatalog.Mortars),
        // added the way research adds to it (C3ResearchCatalog) so that the
        // sign -1 takes it off again. The original sets it at the start,
        // before any research.
        private static void ChangeMortarStats(C3PlayerEconomyState player, C3WorldCatalogs catalogs,
            C3NationUnit definition, C3MortarRule rule, int sign)
        {
            if (definition.Definition.Usage != C3ObjectUsage.SuperMortar ||
                !catalogs.Rules.Mortars.TryGetValue(rule, out C3MortarWeapon? mortar)) return;
            C3WeaponMountDefinition weapon = definition.Definition.Combat.Weapons[0];
            C3DefinitionResearch stats = player.DefinitionResearch(definition.Id);
            float pause = mortar.PauseFrames / weapon.RecoveryTicks;
            float dispersion = mortar.Dispersion / weapon.Dispersion;
            stats.Weapon0.DamageStatic = checked(stats.Weapon0.DamageStatic + sign * (mortar.Damage - weapon.Damage));
            stats.Weapon0.PauseFactor = sign > 0 ? stats.Weapon0.PauseFactor * pause : stats.Weapon0.PauseFactor / pause;
            stats.Weapon0.DispersionFactor = sign > 0
                ? stats.Weapon0.DispersionFactor * dispersion
                : stats.Weapon0.DispersionFactor / dispersion;
            player.SetDefinitionResearch(definition.Id, stats);
        }

        // The original's raw consumption rate per resource of a player's
        // completed objects, indexed by C3ResourceKind.
        public static void UpkeepRates(C3PlayerEconomyState player, C3WorldCatalogs catalogs, Span<long> rates)
        {
            rates.Clear();
            foreach (C3NationUnitId id in player.CountedDefinitions)
            {
                int count = player.Count(id).Completed;
                if (count == 0) continue;
                C3ObjectEconomyDefinition economy = catalogs.Economy.Get(id);
                catalogs.NationUnits.TryGet(id, out var definition);
                for (int index = 0; index < economy.Consume.Count; index++)
                {
                    C3ResourceCost cost = economy.Consume[index];
                    rates[(int)cost.Kind] += (long)cost.Amount * count;
                }
                if (!definition.Definition.Building && !economy.NoHungry)
                    rates[(int)C3ResourceKind.Food] += (long)catalogs.Rules.FoodPerUnit * count;
            }
        }

        public static IReadOnlyList<C3WeaponResourceCost> WeaponCosts(C3PlayerEconomyState player,
            C3WorldCatalogs catalogs, C3NationUnitId id)
        {
            if (catalogs.Rules.Mortars.TryGetValue(player.Mortars, out C3MortarWeapon? mortar) &&
                catalogs.NationUnits.TryGet(id, out var definition) && definition.Definition.Usage == C3ObjectUsage.SuperMortar)
                return mortar.Costs;
            return catalogs.Economy.Get(id).WeaponCosts;
        }

        // The original's market and diplomacy rule; its no-market and no-dip
        // values are bans here.
        private static void ApplyMarketDipRule(C3PlayerEconomyState player, C3WorldCatalogs catalogs,
            C3MarketDipRule rule, bool prices)
        {
            if (rule == C3MarketDipRule.Default) return;
            if (rule != C3MarketDipRule.ExpensiveMercs) throw new ArgumentOutOfRangeException(nameof(rule));
            if (!prices) return;
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnit definition = catalogs.NationUnits.DefinitionAt(index);
                if (catalogs.Economy.Get(definition.Id).Mercenary)
                    MultiplyPrice(player, definition, catalogs.Rules.ExpensiveMercenariesFactor);
            }
        }

        private static void DividePrice(C3PlayerEconomyState player, C3NationUnit definition, int factor)
        {
            C3DefinitionResearch stats = player.DefinitionResearch(definition.Id);
            for (int kind = 0; kind < stats.Price.Length; kind++) stats.Price[kind] /= factor;
            player.SetDefinitionResearch(definition.Id, stats);
        }

        // The original multiplies the player's base price, which price research
        // later scales again; C3DefinitionResearch.Price is that base.
        private static void MultiplyPrice(C3PlayerEconomyState player, C3NationUnit definition, int factor)
        {
            C3DefinitionResearch stats = player.DefinitionResearch(definition.Id);
            if (stats.Price.Length == 0)
            {
                for (int kind = 0; kind <= (int)C3ResourceKind.Coal; kind++) stats.Price.Add(0);
                foreach (C3ResourceCost cost in definition.Definition.Costs) stats.Price[(int)cost.Kind] = cost.Amount;
            }
            for (int kind = 0; kind < stats.Price.Length; kind++)
                stats.Price[kind] = checked(stats.Price[kind] * factor);
            player.SetDefinitionResearch(definition.Id, stats);
        }

        // What the editor may set for a side at the start: research whose
        // effect is the side's economy's alone. Host upgrades (a mine's level,
        // a gate, a tower's attack rate, a ship's transport), heals and the
        // balloon act on one object or once, so the editor shows but never sets them.
        public static bool Grantable(C3Research research) =>
            research.Scope == C3ResearchScope.PlayerCountry && research.Effect is C3ResearchEffect.Access or
                C3ResearchEffect.ResourceEfficiency or C3ResearchEffect.FieldLife or C3ResearchEffect.Geology or
                C3ResearchEffect.DefinitionStats or C3ResearchEffect.LifePercent or C3ResearchEffect.Shield;

        // A building's own research as one ladder of levels, in level order,
        // as researching it climbs (ResearchAccess): a mine's capacity, a
        // tower's attack rate, a ship's transport. A gate is not a level: it
        // replaces the wall piece.
        public static IReadOnlyList<C3Research> HostLevels(C3ResearchCatalog catalog, C3NationUnitId host)
        {
            var levels = new List<C3Research>();
            foreach (C3ResearchId id in catalog.Menu(host))
                if (catalog.TryGet(id, out C3Research? research) && research.Scope == C3ResearchScope.Host &&
                    research.Effect is C3ResearchEffect.MineCapacity or C3ResearchEffect.AttackRate or C3ResearchEffect.Transport)
                    levels.Add(research);
            levels.Sort((a, b) => a.Level.CompareTo(b.Level));
            return levels;
        }

        // A research's stem: its sid without the last number. A building's
        // research of one stem is one chain of levels, as art.cannon.1.1 to .6.
        public static string ResearchStem(C3ResearchId id)
        {
            string sid = id.ResearchSid.ToString();
            int dot = sid.LastIndexOf('.');
            return dot > 0 && dot < sid.Length - 1 && sid[(dot + 1)..].All(char.IsDigit) ? sid[..dot] : sid;
        }

        // The banned research that keeps this one from ever completing, from
        // the catalog alone: one it requires, the level below it in its host's
        // menu (ResearchAccess), or, unless it starts enabled, every one that
        // would activate it, banned or kept back themselves.
        public static C3ResearchId? BlockedBy(C3ResearchCatalog catalog, C3Research research, IReadOnlyList<C3ResearchId> menu,
            Func<C3ResearchId, bool> banned) => BlockedBy(catalog, research, menu, banned, new HashSet<C3ResearchId>());

        private static C3ResearchId? BlockedBy(C3ResearchCatalog catalog, C3Research research, IReadOnlyList<C3ResearchId> menu,
            Func<C3ResearchId, bool> banned, HashSet<C3ResearchId> path)
        {
            if (!path.Add(research.Id)) return null;
            try
            {
                C3ResearchId? Kept(C3ResearchId other) => banned(other) ? other
                    : catalog.TryGet(other, out C3Research? found) ? BlockedBy(catalog, found, menu, banned, path) : null;
                foreach (C3Prerequisite.CompletedResearch required in research.Prerequisites.OfType<C3Prerequisite.CompletedResearch>())
                    if (Kept(required.Research) is { } blocker) return blocker;
                if (research.Scope == C3ResearchScope.Host)
                    foreach (C3ResearchId earlier in menu)
                        if (catalog.TryGet(earlier, out C3Research? level) && level.Scope == C3ResearchScope.Host &&
                            level.Level == research.Level - 1 && Kept(earlier) is { } blocker)
                            return blocker;
                IReadOnlyList<C3ResearchId> activators = catalog.ActivatorsOf(research.Id);
                if (research.InitiallyEnabled || activators.All(other => other.Equals(research.Id))) return null;
                C3ResearchId? first = null;
                // A research linked to itself repeats; it does not wait for itself.
                foreach (C3ResearchId activator in activators.Where(other => !other.Equals(research.Id)))
                {
                    if (Kept(activator) is not { } blocker) return null;
                    first ??= blocker;
                }
                return first;
            }
            finally { path.Remove(research.Id); }
        }

        public static C3EconomyBlockReason ResearchAccess(C3PlayerEconomyState player,
            C3ResearchCatalog catalog, C3Research research, C3ResearchHostState host)
        {
            C3PlayerResearchStatus status = player.Research(research);
            if (research.Scope == C3ResearchScope.Host)
            {
                if (research.Level != host.IndividualLevel + 2)
                    return C3EconomyBlockReason.Disabled;
            }
            else
            {
                if (status.Availability == C3ResearchAvailability.Completed)
                    return C3EconomyBlockReason.ResearchCompleted;
                if (status.HostId != 0) return C3EconomyBlockReason.ResearchRunning;
            }
            if (status.Availability == C3ResearchAvailability.Locked)
                return C3EconomyBlockReason.Disabled;
            if (research.Effect is C3ResearchEffect.Unsupported)
                return C3EconomyBlockReason.UnsupportedResearch;
            if (host.IsWorking) return C3EconomyBlockReason.HostBusy;
            return Prerequisites(player, catalog, research.Prerequisites);
        }

        // The research a locked research waits for, or null when nothing but
        // a rule or the host's own earlier level keeps it back. The panel
        // shows such research disabled with these as its requirement, where
        // the original hides it; a research activated
        // from its own host's menu replaces its activator in place and stays
        // hidden.
        public static IReadOnlyList<C3Research>? ResearchUnlockers(C3PlayerEconomyState player,
            C3ResearchCatalog catalog, C3Research research, C3ResearchHostState host, IReadOnlyList<C3ResearchId> menu)
        {
            if (research.Scope == C3ResearchScope.Host && research.Level != host.IndividualLevel + 2 ||
                player.DisabledResearch.Contains(research.Id) ||
                player.ResearchState(research).Availability != C3ResearchAvailability.Locked)
                return null;
            return Unlockers(player, catalog, catalog.ActivatorsOf(research.Id), menu);
        }

        // The research an object not yet enabled waits for, as above.
        public static IReadOnlyList<C3Research>? ObjectUnlockers(C3PlayerEconomyState player,
            C3WorldCatalogs catalogs, C3NationUnitId id)
        {
            C3ObjectEconomyDefinition economy = catalogs.Economy.Get(id);
            if (!economy.ProduceEnabled || player.DisabledObjects.Contains(id) || player.ObjectEnabled(id, economy))
                return null;
            return Unlockers(player, catalogs.Research, catalogs.Research.EnablersOf(id), Array.Empty<C3ResearchId>());
        }

        private static IReadOnlyList<C3Research>? Unlockers(C3PlayerEconomyState player, C3ResearchCatalog catalog,
            IReadOnlyList<C3ResearchId> candidates, IReadOnlyList<C3ResearchId> menu)
        {
            List<C3Research>? result = null;
            foreach (C3ResearchId id in candidates)
                if (!menu.Contains(id) && !player.DisabledResearch.Contains(id) && catalog.TryGet(id, out C3Research? research) &&
                    player.ResearchState(research).Availability != C3ResearchAvailability.Completed)
                    (result ??= new List<C3Research>()).Add(research);
            return result;
        }

        public static C3EconomyBlockReason Prerequisites(C3PlayerEconomyState player,
            C3ResearchCatalog research, IReadOnlyList<C3Prerequisite> requirements)
        {
            foreach (C3Prerequisite requirement in requirements)
                switch (requirement)
                {
                    case C3Prerequisite.CompletedObject building:
                        if (player.Count(building.Definition).Completed == 0)
                            return C3EconomyBlockReason.MissingBuilding;
                        break;
                    case C3Prerequisite.CompletedResearch completed:
                        if (!research.TryGet(completed.Research, out var definition))
                            throw new InvalidOperationException($"Unresolved research prerequisite {completed.Research}.");
                        if (player.Research(definition).Availability != C3ResearchAvailability.Completed)
                            return C3EconomyBlockReason.MissingResearch;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(requirements));
                }
            return C3EconomyBlockReason.None;
        }

        public static C3EconomyBlockReason ObjectAccess(C3PlayerEconomyState player,
            C3WorldCatalogs catalogs, C3NationUnitId id, string lockSid, int lockCount)
        {
            C3ObjectEconomyDefinition economy = catalogs.Economy.Get(id);
            if (!player.ObjectEnabled(id, economy)) return C3EconomyBlockReason.Disabled;
            UnitLock(player, id, ref lockSid, ref lockCount);
            if (lockSid.Length > 0 && lockCount == 0) return C3EconomyBlockReason.Disabled;
            if (lockCount > 0 && player.Count(new C3NationUnitId(
                    id.NationSid.ToString(), lockSid)).All >= lockCount)
                return C3EconomyBlockReason.QuantityLimit;
            // The original blocks a piece past its kind's depot limit.
            if (catalogs.NationUnits.TryGet(id, out C3NationUnit definition) &&
                definition.Definition.Artillery && !player.HasArtilleryCapacity(definition.Definition.ArtilleryIndex))
                return C3EconomyBlockReason.ArtilleryLimit;
            return Prerequisites(player, catalogs.Research, economy.Prerequisites);
        }

        public static IReadOnlyList<C3ResourceCost> CurrentPrice(C3PlayerEconomyState player,
            C3WorldCatalogs catalogs, C3NationUnitId id, int? ownCountSnapshot = null)
        {
            double modifier = PriceModifier(player, catalogs, id,
                ownCountSnapshot, out IReadOnlyList<C3ResourceCost> baseCosts);
            if (modifier == 1d) return baseCosts;
            var costs = new C3ResourceCost[baseCosts.Count];
            for (int index = 0; index < costs.Length; index++)
            {
                C3ResourceCost cost = baseCosts[index];
                costs[index] = new C3ResourceCost(cost.Kind, checked((int)Math.Floor(cost.Amount * modifier)));
            }
            return costs;
        }

        public static void CurrentPrice(C3PlayerEconomyState player,
            C3WorldCatalogs catalogs, C3NationUnitId id,
            List<C3ResourceCost> costs, int? ownCountSnapshot = null)
        {
            double modifier = PriceModifier(player, catalogs, id,
                ownCountSnapshot, out IReadOnlyList<C3ResourceCost> baseCosts);
            costs.Clear();
            for (int index = 0; index < baseCosts.Count; index++)
            {
                C3ResourceCost cost = baseCosts[index];
                costs.Add(modifier == 1d
                    ? cost
                    : new C3ResourceCost(cost.Kind,
                        checked((int)Math.Floor(cost.Amount * modifier))));
            }
        }

        // The player's base price: the authored one, or the one its price
        // research left, as in the original.
        private static IReadOnlyList<C3ResourceCost> BasePrice(C3PlayerEconomyState player,
            C3NationUnitId id, IReadOnlyList<C3ResourceCost> authored)
        {
            C3DefinitionResearch research = player.DefinitionResearch(id);
            if (research.Price.Length == 0) return authored;
            var costs = new List<C3ResourceCost>(research.Price.Length);
            for (int kind = 0; kind < research.Price.Length; kind++)
                if (research.Price[kind] != 0)
                    costs.Add(new C3ResourceCost((C3ResourceKind)kind, research.Price[kind]));
            return costs;
        }

        private static double PriceModifier(C3PlayerEconomyState player,
            C3WorldCatalogs catalogs, C3NationUnitId id,
            int? ownCountSnapshot, out IReadOnlyList<C3ResourceCost> costs)
        {
            if (!catalogs.NationUnits.TryGet(id, out var definition))
                throw new ArgumentException($"Unknown priced definition {id}.", nameof(id));
            costs = BasePrice(player, id, definition.Definition.Costs);
            C3ObjectEconomyDefinition economy = catalogs.Economy.Get(id);
            if (economy.CostPercent == 0 || economy.CostPercent == 100)
                return 1d;
            int count = ownCountSnapshot ?? player.Count(id).All;
            if (economy.SharesPriceCountWith != null)
                count = checked(count + player.Count(
                    new C3NationUnitId(id.NationSid.ToString(), economy.SharesPriceCountWith)).All);
            return Math.Min(economy.Mercenary ? catalogs.Rules.MercenaryPriceCap : catalogs.Rules.PriceCap,
                Math.Pow(economy.CostPercent / 100.0, count));
        }
    }
}
