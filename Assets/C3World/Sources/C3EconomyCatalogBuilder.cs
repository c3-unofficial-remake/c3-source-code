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
    internal static class C3EconomyCatalogBuilder
    {
        public static C3EconomyCatalog Build(C3GameplayData data,
            C3NationUnitCatalog units,
            IReadOnlyDictionary<C3NationUnitId, C3ObjectDefinition> sources,
            IReadOnlyDictionary<C3NationUnitId, IReadOnlyList<C3Prerequisite>> requirements)
        {
            Dictionary<C3NationUnitId, C3ObjectEconomyDefinition> definitions = new();
            for (int index = 0; index < units.Count; index++)
            {
                C3NationUnit unit = units.DefinitionAt(index);
                C3NationUnitId id = unit.Id;
                C3ObjectDefinition source = sources[id];
                C3EconomyBlock economy = source.Economy;
                if (float.IsNaN(economy.CostGrowth) || float.IsInfinity(economy.CostGrowth) ||
                    economy.CostGrowth < 0)
                    throw new InvalidDataException($"Invalid cost growth for {id}.");
                List<C3WeaponResourceCost> weapons = new();
                foreach (C3WeaponMount mount in source.Combat.Mounts)
                    weapons.Add(new C3WeaponResourceCost(mount.Slot, mount.Enabled, Costs(data.Weapons[mount.Weapon.Index].Cost)));
                definitions.Add(id, new C3ObjectEconomyDefinition(unit.Enabled,
                    economy.Available, economy.CostGrowth,
                    economy.NoHunger, economy.Mercenary,
                    Costs(economy.Upkeep), Costs(economy.Produces), weapons.AsReadOnly(),
                    requirements.TryGetValue(id, out var conditions) ? conditions : System.Array.Empty<C3Prerequisite>(),
                    economy.SharesPriceCountWith.HasValue ? data.Objects[economy.SharesPriceCountWith.Index].Alias : null,
                    economy.NoRepeatOnClick));
            }
            return new C3EconomyCatalog(new ReadOnlyDictionary<C3NationUnitId,
                C3ObjectEconomyDefinition>(definitions));
        }

        // The amounts a list has, by resource.
        public static IReadOnlyList<C3ResourceCost> Costs(IReadOnlyList<C3ResourceAmount> source)
        {
            List<C3ResourceCost> result = new();
            HashSet<C3ResourceKind> kinds = new();
            foreach (C3ResourceAmount entry in source.OrderBy(entry => entry.Resource))
            {
                if (!kinds.Add(entry.Resource) || entry.Value < 0)
                    throw new InvalidDataException("Invalid or duplicate resource amount in the gameplay data.");
                if (entry.Value != 0) result.Add(new C3ResourceCost(entry.Resource, entry.Value));
            }
            return result.AsReadOnly();
        }
    }
}
