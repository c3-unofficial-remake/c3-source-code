// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using C3Gameplay;

namespace C3World
{
    internal static class C3ResearchCatalogBuilder
    {
        // A reset player has 100% resource efficiency and no field life bonus.
        private const int ResearchEfficiencyDefaultPercent = 100;
        private const int FieldLifeDefaultPercent = 0;

        private static readonly IReadOnlyDictionary<C3UpgradeEffectType, C3DefinitionStat> DefinitionStatTypes =
            new Dictionary<C3UpgradeEffectType, C3DefinitionStat>
        {
            [C3UpgradeEffectType.Damage] = C3DefinitionStat.Damage,
            [C3UpgradeEffectType.DamagePercent] = C3DefinitionStat.DamagePercent,
            [C3UpgradeEffectType.Protection] = C3DefinitionStat.Protection,
            [C3UpgradeEffectType.PricePercent] = C3DefinitionStat.Price,
            [C3UpgradeEffectType.BuildTimePercent] = C3DefinitionStat.BuildTime,
            [C3UpgradeEffectType.AttackPausePercent] = C3DefinitionStat.AttackPause,
            [C3UpgradeEffectType.AttackRangePercent] = C3DefinitionStat.AttackRange,
            [C3UpgradeEffectType.AttackDispersionPercent] = C3DefinitionStat.AttackDispersion,
            [C3UpgradeEffectType.FishingPercent] = C3DefinitionStat.Fishing,
            [C3UpgradeEffectType.SpeedPercent] = C3DefinitionStat.Speed
        };

        public static C3ResearchCatalog Build(C3GameplayData data,
            out IReadOnlyDictionary<C3NationUnitId, IReadOnlyList<C3Prerequisite>> objectRequirements)
        {
            Dictionary<C3NationUnitId, IReadOnlyList<C3Prerequisite>> objectRules = new();
            Dictionary<C3ResearchId, C3Research> definitions = new();
            Dictionary<C3NationUnitId, IReadOnlyList<C3ResearchId>> menus = new();
            Dictionary<C3ResearchId, IReadOnlyList<C3ResearchId>> links = new();
            List<C3ResearchId> privateRegistrations = new();
            List<C3ResearchId> centuries = new();
            foreach (C3NationDefinition nation in data.Nations)
            {
                C3NationUnitId Member(C3Lua.C3Ref<C3NationMember> member) => new(nation.Id, nation.Members[member.Index].Id);
                C3ResearchId Research(C3Lua.C3Ref<C3ResearchDefinition> research) => new(nation.Id, nation.Research[research.Index].Id);
                IReadOnlyList<C3Prerequisite> Conditions(C3Requirement[] requires, string target)
                {
                    List<C3Prerequisite> conditions = new(requires.Length);
                    foreach (C3Requirement requirement in requires)
                    {
                        if (requirement.Member.HasValue == requirement.Research.HasValue)
                            throw new InvalidDataException(
                                $"A requirement of {nation.Id}/{target} must name either a member or a research.");
                        conditions.Add(requirement.Member.HasValue
                            ? new C3Prerequisite.CompletedObject(Member(requirement.Member))
                            : new C3Prerequisite.CompletedResearch(Research(requirement.Research)));
                    }

                    return conditions.AsReadOnly();
                }

                foreach (C3ResearchDefinition source in nation.Research)
                {
                    var id = new C3ResearchId(nation.Id, source.Id);
                    C3UpgradeEffectType type = source.Effect;
                    if (source.Duration < 0 || !float.IsFinite(source.Duration) ||
                        !float.IsFinite(source.Value) || source.X < 0 || source.Y < 0)
                        throw new InvalidDataException($"Invalid research data for {id}.");
                    var targets = Array.AsReadOnly(source.Targets.Select(Member).ToArray());
                    bool stats = DefinitionStatTypes.TryGetValue(type, out C3DefinitionStat stat);
                    int[] resourcePercents = new int[(int)C3ResourceKind.Coal + 1];
                    foreach (C3ResourceAmount percent in source.PricePercents)
                        resourcePercents[(int)percent.Resource] = percent.Value;
                    if (stats && stat == C3DefinitionStat.AttackPause && source.WeaponKinds.Length == 0)
                        throw new InvalidDataException($"Attack pause research {id} names no weapon kind.");
                    C3ResearchEffect effect = stats
                        ? new C3ResearchEffect.DefinitionStats(stat, targets,
                            Array.AsReadOnly(source.WeaponKinds), source.Value, Array.AsReadOnly(resourcePercents))
                        : type switch
                    {
                        C3UpgradeEffectType.EnableUnit => new C3ResearchEffect.Access(targets),
                        C3UpgradeEffectType.FieldLifePercent => new C3ResearchEffect.FieldLife(source.Value),
                        C3UpgradeEffectType.FoodEfficiency or C3UpgradeEffectType.FoodEfficiencyPercent =>
                            new C3ResearchEffect.ResourceEfficiency(C3ResourceKind.Food, source.Value),
                        C3UpgradeEffectType.WoodEfficiency or C3UpgradeEffectType.WoodEfficiencyPercent =>
                            new C3ResearchEffect.ResourceEfficiency(C3ResourceKind.Wood, source.Value),
                        C3UpgradeEffectType.StoneEfficiency or C3UpgradeEffectType.StoneEfficiencyPercent =>
                            new C3ResearchEffect.ResourceEfficiency(C3ResourceKind.Stone, source.Value),
                        C3UpgradeEffectType.MineCapacity when source.Value == MathF.Truncate(source.Value) =>
                            new C3ResearchEffect.MineCapacity(checked((int)source.Value)),
                        C3UpgradeEffectType.LifePercent =>
                            new C3ResearchEffect.LifePercent(targets, source.Value),
                        C3UpgradeEffectType.Shield =>
                            new C3ResearchEffect.Shield(targets, source.Value),
                        C3UpgradeEffectType.Healing =>
                            new C3ResearchEffect.Healing(targets, source.Value),
                        C3UpgradeEffectType.Balloon => new C3ResearchEffect.Balloon(),
                        C3UpgradeEffectType.Geology => new C3ResearchEffect.Geology(),
                        C3UpgradeEffectType.HostAttackPausePercent when source.Individual =>
                            new C3ResearchEffect.AttackRate(
                                checked((int)MathF.Round(source.Value, MidpointRounding.AwayFromZero))),
                        C3UpgradeEffectType.HostCapacity when source.Individual =>
                            new C3ResearchEffect.Transport(
                                checked((int)MathF.Round(source.Value, MidpointRounding.AwayFromZero))),
                        C3UpgradeEffectType.BuildGate => new C3ResearchEffect.BuildGate(),
                        _ => new C3ResearchEffect.Unsupported(type)
                    };
                    definitions.Add(id, new C3Research(id, source.Enabled,
                        source.Individual ? C3ResearchScope.Host : C3ResearchScope.PlayerCountry,
                        source.Level, source.Branch, source.X, source.Y, source.Duration,
                        source.Tooltip, C3EconomyCatalogBuilder.Costs(source.Price),
                        effect, type, source.Value,
                        source.Requires.Length != 0 ? Conditions(source.Requires, source.Id) : Array.Empty<C3Prerequisite>()));
                    if (source.Activates.Length != 0)
                        links.Add(id, Array.AsReadOnly(source.Activates.Select(Research).ToArray()));
                    if (source.Private) privateRegistrations.Add(id);
                    if (source.Century) centuries.Add(id);
                }

                HashSet<C3ResearchId> hosted = new();
                foreach (C3NationMember member in nation.Members)
                {
                    var unit = new C3NationUnitId(nation.Id, member.Id);
                    if (member.Requires.Length != 0) objectRules.Add(unit, Conditions(member.Requires, member.Id));
                    if (member.Hosts.Length == 0) continue;
                    C3ResearchId[] menu = member.Hosts.Select(Research).ToArray();
                    if (!menu.All(hosted.Add))
                        throw new InvalidDataException($"A research of {unit} is offered in two places.");
                    menus.Add(unit, Array.AsReadOnly(menu));
                }

                if (hosted.Count != nation.Research.Length)
                    throw new InvalidDataException($"Nation {nation.Id} has research that no member offers.");
            }

            objectRequirements = new ReadOnlyDictionary<C3NationUnitId, IReadOnlyList<C3Prerequisite>>(objectRules);
            return new C3ResearchCatalog(new ReadOnlyDictionary<C3ResearchId, C3Research>(definitions),
                new ReadOnlyDictionary<C3NationUnitId, IReadOnlyList<C3ResearchId>>(menus),
                new ReadOnlyDictionary<C3ResearchId, IReadOnlyList<C3ResearchId>>(links),
                privateRegistrations.AsReadOnly(), centuries.AsReadOnly(),
                ResearchEfficiencyDefaultPercent, FieldLifeDefaultPercent);
        }
    }
}
