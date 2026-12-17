// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;

namespace C3UI.Screens.CustomGame
{
    internal enum C3RestrictionKind { Buildings, Units, Upgrades }

    // An upgrade's targets, grouped when its row is opened.
    internal enum C3TargetGroup { Infantry, Cavalry, Artillery, Ships, Peasants, Buildings }

    // A building or unit: every nation's version under one name.
    internal sealed class C3RestrictionItem
    {
        public C3RestrictionItem(C3RestrictionKind kind, string name, string icon) => (Kind, Name, Icon) = (kind, name, icon);
        public C3RestrictionKind Kind { get; }
        public string Name { get; }
        public string Icon { get; }
        public List<C3ContentEntry> Members { get; } = new();
        // Each nation's production tooltip: its price, description and requirements.
        public Dictionary<string, Func<C3TooltipContent>> Tips { get; } = new();
        // The original's limit, if it has one.
        public int? Original { get; set; }
        // A unit's: each nation's building that produces it, in catalog order.
        public List<(string Country, string Name, string Icon)> Producers { get; } = new();
    }

    // One level of an upgrade chain: the research of each of its nations,
    // all with one effect and value.
    internal sealed class C3RestrictionLevel
    {
        public C3RestrictionLevel(C3Research research, string name, string value, string icon) =>
            (Research, Name, Value, Icon) = (research, name, value, icon);
        // Its first nation's research, name, value as the name writes it, and icon.
        public C3Research Research { get; }
        public string Name { get; }
        public string Value { get; }
        public string Icon { get; }
        public List<(C3ContentEntry Entry, C3ResearchId Id)> Members { get; } = new();
        public Dictionary<string, Func<C3TooltipContent>> Tips { get; } = new();
    }

    // An upgrade chain under the building that researches it: a single
    // upgrade is a chain of one level.
    internal sealed class C3RestrictionChain
    {
        public C3RestrictionChain((string Name, string Icon) building, C3RestrictionLevel[] levels) =>
            (Building, Levels) = (building, levels);
        public (string Name, string Icon) Building { get; }
        public C3RestrictionLevel[] Levels { get; }
        // Every nation's targets.
        public List<(string Country, string Name, string Icon, C3TargetGroup Group)> Targets { get; } = new();
        // Its name with its value left out where the levels' values differ.
        public string Name { get; set; } = string.Empty;
        // Its targets, named where another chain under its building reads the same.
        public string? Subject { get; set; }
        // Another chain under its building reads the same but for its values:
        // under All nations it names its nations.
        public bool Split { get; set; }
        public string Title => Name + (Subject is { Length: > 0 } subject ? " — " + subject : string.Empty);
        public IEnumerable<string> Countries => Levels[0].Members.Select(member => member.Entry.Country).Distinct();
    }

    // What the restrictions window lists, built once per catalogs and locale
    // off the main thread.
    internal sealed class C3RestrictionLists
    {
        public List<C3RestrictionItem> Items { get; } = new();
        public List<C3RestrictionChain> Chains { get; } = new();
        // The buildings and units by name: an upgrade's target shows their tooltip.
        public Dictionary<string, C3RestrictionItem> ItemsByName { get; } = new();
        // The units' producers by name, in catalog order: their headings' order.
        public List<string> Producers { get; } = new();
        // Each research's level, to name a blocker, and the building whose
        // menu holds it, its levels' order (C3EconomyRules.BlockedBy).
        public Dictionary<C3ResearchId, C3RestrictionLevel> LevelOf { get; } = new();
        public Dictionary<C3ResearchId, C3NationUnitId> HostOf { get; } = new();
        // Every-nation entries more than one row holds: one research at other
        // values in other nations, set nation by nation.
        public HashSet<(bool Research, string All)> Shared { get; } = new();

        public static C3RestrictionLists Collect(C3UiText text, C3WorldCatalogs catalogs, C3UiAssetCatalog icons,
            C3UnitControlLocalization names)
        {
            var lists = new C3RestrictionLists();
            // The HUD's production tooltip, at the catalog's price, every requirement listed.
            Func<C3TooltipContent> Tip(C3TooltipName title, IReadOnlyList<C3ResourceCost> costs, string sid,
                IReadOnlyList<C3Prerequisite> prerequisites)
            {
                string description;
                try { description = names.TooltipDescription(sid); }
                catch (InvalidDataException)
                {
                    // A broken description include in the game data leaves
                    // the item's rules and the rest of its tooltip usable.
                    description = string.Empty;
                }
                return () => UnitControlTooltips.Production(text, title, costs, null, description: description,
                    requirements: UnitControlTooltips.Requirements(text, prerequisites, null, catalogs.Research, names));
            }
            var byName = new Dictionary<(C3RestrictionKind, string), C3RestrictionItem>();
            C3RestrictionItem Add(C3RestrictionKind kind, C3NationUnitId id, bool building, int lockCount,
                IReadOnlyList<C3ResourceCost> costs)
            {
                string sid = id.ObjectSid.ToString(), country = id.NationSid.ToString(), name = names.UnitName(sid);
                if (!byName.TryGetValue((kind, name), out C3RestrictionItem? item))
                    byName.Add((kind, name), item = new C3RestrictionItem(kind, name, icons.ResolveObjectIcon(sid, building)));
                var entry = new C3ContentEntry(false, country, sid);
                if (!item.Members.Contains(entry)) item.Members.Add(entry);
                item.Tips.TryAdd(country, Tip(new C3TooltipName(name), costs, sid,
                    catalogs.Economy.Get(id).Prerequisites));
                if (lockCount > 0) item.Original = Math.Max(item.Original ?? 0, lockCount);
                return item;
            }
            foreach (C3ConstructionDefinition building in catalogs.Construction.Definitions)
                Add(C3RestrictionKind.Buildings, building.Id, true, building.UnitLockCount, building.Costs);
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnitId producer = catalogs.NationUnits.DefinitionAt(index).Id;
                if (!catalogs.Production.TryGetMenu(producer, out var options)) continue;
                string producerSid = producer.ObjectSid.ToString();
                foreach (C3ProductionOption option in options)
                {
                    // A mill's field is no unit to ban.
                    if (option.Kind == C3ProductionKind.Field) continue;
                    C3RestrictionItem item = Add(C3RestrictionKind.Units, option.Product, false, option.UnitLockCount, option.Costs);
                    var made = (option.Product.NationSid.ToString(), names.UnitName(producerSid), icons.ResolveObjectIcon(producerSid, true));
                    if (!item.Producers.Contains(made)) item.Producers.Add(made);
                    if (!lists.Producers.Contains(made.Item2)) lists.Producers.Add(made.Item2);
                }
            }
            lists.Items.AddRange(byName.Values.OrderBy(item => item.Name, StringComparer.CurrentCulture));
            foreach (C3RestrictionItem item in lists.Items) lists.ItemsByName.TryAdd(item.Name, item);
            CollectChains(lists, text, catalogs, icons, names, Tip);
            lists.Shared.UnionWith(lists.Items.SelectMany(item => item.Members.Select(member => (false, member.All)).Distinct())
                .Concat(lists.Chains.SelectMany(chain => chain.Levels).SelectMany(level =>
                    level.Members.Select(member => (true, member.Entry.All)).Distinct()))
                .GroupBy(entry => entry).Where(entry => entry.Count() > 1).Select(entry => entry.Key));
            return lists;
        }

        private static void CollectChains(C3RestrictionLists lists, C3UiText text, C3WorldCatalogs catalogs, C3UiAssetCatalog icons,
            C3UnitControlLocalization names,
            Func<C3TooltipName, IReadOnlyList<C3ResourceCost>, string, IReadOnlyList<C3Prerequisite>, Func<C3TooltipContent>> tip)
        {
            // Each upgrade under the first building whose menu lists it, the buildings in catalog order.
            var hosts = new Dictionary<C3ResearchId, (C3NationUnitId Id, string Name, string Icon)>();
            var place = new Dictionary<C3ResearchId, int>();
            var order = new List<string>();
            var rank = new Dictionary<string, int>();
            var buildings = new HashSet<string>();
            var kinds = new Dictionary<C3NationUnitId, (C3ObjectUsage Usage, C3ObjectMedium Medium)>();
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                var unit = catalogs.NationUnits.DefinitionAt(index);
                kinds[unit.Id] = (unit.Definition.Usage, unit.Definition.Medium);
            }
            foreach (C3ConstructionDefinition building in catalogs.Construction.Definitions)
            {
                string sid = building.Id.ObjectSid.ToString();
                buildings.Add(sid);
                // The gold, iron and coal mines share a name: their resource tells them apart.
                string name = building.Mine is { } mine
                    ? $"{names.UnitName(sid)} ({UnitControlTooltips.ResourceLabel(text, Enum.Parse<C3ResourceKind>(mine.ResourceKind.ToString()))})"
                    : names.UnitName(sid);
                IReadOnlyList<C3ResearchId> menu = catalogs.Research.Menu(building.Id);
                foreach (C3ResearchId id in menu)
                    if (place.TryAdd(id, place.Count) && hosts.TryAdd(id, (building.Id, name, icons.ResolveObjectIcon(sid, true))))
                    {
                        if (!order.Contains(name)) order.Add(name);
                        // A building's upgrades come later when they are its own
                        // (Host scope), levels of a unit's or a building's chain,
                        // or a port's ships.
                        bool own = building.IsPort || menu.Any(each => catalogs.Research.TryGet(each, out var research) &&
                            (research.Scope == C3ResearchScope.Host || research.Level > 1));
                        rank[name] = Math.Max(rank.TryGetValue(name, out int was) ? was : 0, own ? 1 : 0);
                    }
            }
            // Each nation's chains: a level follows a chain of its building and
            // stem that ends one level below it. A gate is an action of its
            // wall, not an upgrade.
            var upgrades = catalogs.Research.Definitions
                .Where(research => research.Effect is not C3ResearchEffect.BuildGate && hosts.ContainsKey(research.Id)).ToList();
            var nationChains = new List<List<C3Research>>();
            foreach (var family in upgrades.GroupBy(research => (hosts[research.Id].Name, research.Id.NationSid.ToString(),
                         C3EconomyRules.ResearchStem(research.Id))))
            {
                var chains = new List<List<C3Research>>();
                foreach (C3Research research in family.OrderBy(research => research.Level).ThenBy(research => place[research.Id]))
                {
                    List<C3Research>? before = C3EconomyRules.ResearchStem(research.Id) == research.Id.ResearchSid.ToString() ? null
                        : chains.FirstOrDefault(chain => chain[^1].Level == research.Level - 1);
                    if (before != null) before.Add(research); else chains.Add(new List<C3Research> { research });
                }
                nationChains.AddRange(chains);
            }
            // A level's effect, and a chain's effects level by level.
            static string Effect(C3Research research) => research.EffectType + "=" + research.EffectValue.ToString("R",
                System.Globalization.CultureInfo.InvariantCulture);
            static string Effects(IEnumerable<C3Research> chain) => string.Join("|", chain.Select(Effect));
            // Nations whose chain is the same research at the same effects share
            // it; then chains of the same effects in a building but of other
            // research (each nation group's own mill, each port's ship repair)
            // join where no nation has two of them, else where their targets
            // are the same units.
            var merged = new List<List<List<C3Research>>>();
            foreach (var same in nationChains.GroupBy(chain => hosts[chain[0].Id].Name + "#" + Effects(chain)))
            {
                var bySuffix = same.GroupBy(chain => string.Join("|", chain.Select(research => C3EconomyRules.ResearchSuffix(research.Id))))
                    .Select(group => group.ToList()).ToList();
                bool twice = bySuffix.SelectMany(group => group.Select(chain => chain[0].Id.NationSid.ToString()).Distinct())
                    .GroupBy(country => country).Any(country => country.Count() > 1);
                string TargetNames(List<List<C3Research>> group) => string.Join(", ", group.SelectMany(chain => chain[0].Targets)
                    .Select(target => names.UnitName(target.ObjectSid.ToString())).Distinct().OrderBy(name => name, StringComparer.Ordinal));
                merged.AddRange(twice
                    ? bySuffix.GroupBy(TargetNames).Select(group => group.SelectMany(chains => chains).ToList())
                    : new[] { bySuffix.SelectMany(chains => chains).ToList() });
            }
            foreach (List<List<C3Research>> chains in merged)
            {
                var first = hosts[chains[0][0].Id];
                var levels = new C3RestrictionLevel[chains[0].Count];
                for (int level = 0; level < levels.Length; level++)
                {
                    C3Research research = chains[0][level];
                    string sid = research.Id.ResearchSid.ToString();
                    levels[level] = new C3RestrictionLevel(research, names.ResearchName(research), names.ResearchValue(research),
                        icons.ResolveResearchIcon(sid));
                    foreach (List<C3Research> chain in chains)
                    {
                        C3Research each = chain[level];
                        string country = each.Id.NationSid.ToString();
                        levels[level].Members.Add((new C3ContentEntry(true, country, each.Id.ResearchSid.ToString()), each.Id));
                        levels[level].Tips.TryAdd(country, tip(names.ResearchTitle(each), each.Costs,
                            each.Id.ResearchSid.ToString(), each.Prerequisites));
                        lists.LevelOf[each.Id] = levels[level];
                        lists.HostOf[each.Id] = hosts[each.Id].Id;
                    }
                }
                var made = new C3RestrictionChain((first.Name, first.Icon), levels)
                {
                    // Values that differ level by level leave the name, as "(attack …)".
                    Name = levels.Select(level => level.Value).Distinct().Count() > 1
                        ? names.ResearchTitle(levels[0].Research, "…").ToString()
                        : levels[0].Name
                };
                foreach (C3Research research in chains.Select(chain => chain[0]))
                {
                    string country = research.Id.NationSid.ToString();
                    foreach (C3NationUnitId target in research.Targets)
                    {
                        string sid = target.ObjectSid.ToString();
                        var entry = (country, names.UnitName(sid), icons.ResolveObjectIcon(sid, buildings.Contains(sid)),
                            buildings.Contains(sid) ? C3TargetGroup.Buildings : GroupOf(kinds.TryGetValue(target, out var known) ? known : default));
                        if (!made.Targets.Contains(entry)) made.Targets.Add(entry);
                    }
                }
                lists.Chains.Add(made);
            }
            // Chains that read the same under a building: those of other targets
            // name their targets, then those of other values name their nations.
            foreach (var same in lists.Chains.GroupBy(chain => (chain.Building.Name, chain.Name)).Where(group => group.Count() > 1))
            {
                string Targets(C3RestrictionChain chain) => string.Join(", ", chain.Targets.Select(target => target.Name).Distinct()
                    .OrderBy(name => name, StringComparer.CurrentCulture));
                if (same.Select(Targets).Distinct().Count() > 1)
                    foreach (C3RestrictionChain chain in same) chain.Subject = Targets(chain);
            }
            foreach (var same in lists.Chains.GroupBy(chain => (chain.Building.Name, chain.Title)).Where(group => group.Count() > 1))
                foreach (C3RestrictionChain chain in same) chain.Split = true;
            var ordered = lists.Chains.OrderBy(chain => rank[chain.Building.Name]).ThenBy(chain => order.IndexOf(chain.Building.Name))
                .ThenBy(chain => chain.Levels[0].Members.Min(member => place[member.Id])).ThenBy(chain => chain.Title, StringComparer.CurrentCulture)
                .ToList();
            lists.Chains.Clear();
            lists.Chains.AddRange(ordered);
        }

        private static C3TargetGroup GroupOf((C3ObjectUsage Usage, C3ObjectMedium Medium) kind) => kind switch
        {
            { Medium: C3ObjectMedium.Water } => C3TargetGroup.Ships,
            { Usage: C3ObjectUsage.Peasant } => C3TargetGroup.Peasants,
            { Usage: C3ObjectUsage.FastHorse or C3ObjectUsage.HeavyHorse or C3ObjectUsage.HorseShooter } => C3TargetGroup.Cavalry,
            { Usage: C3ObjectUsage.Mortar or C3ObjectUsage.SuperMortar or C3ObjectUsage.Cannon or C3ObjectUsage.MultiBarrelCannon } => C3TargetGroup.Artillery,
            _ => C3TargetGroup.Infantry
        };
    }
}
