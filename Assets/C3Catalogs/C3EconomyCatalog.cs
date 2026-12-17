// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;

namespace C3Gameplay
{
    public readonly struct C3WeaponResourceCost
    {
        internal C3WeaponResourceCost(int slot, bool enabled, IReadOnlyList<C3ResourceCost> costs)
        {
            Slot = slot;
            Enabled = enabled;
            Costs = costs;
        }
        public int Slot { get; }
        public bool Enabled { get; }
        public IReadOnlyList<C3ResourceCost> Costs { get; }
    }

    public sealed class C3ObjectEconomyDefinition
    {
        internal C3ObjectEconomyDefinition(bool enabledMember, bool produceEnabled,
            float costPercent, bool noHungry, bool mercenary,
            IReadOnlyList<C3ResourceCost> consume, IReadOnlyList<C3ResourceCost> produce,
            IReadOnlyList<C3WeaponResourceCost> weaponCosts,
            IReadOnlyList<C3Prerequisite> prerequisites, string? sharesPriceCountWith = null, bool noRepeatOnClick = false)
        {
            NoRepeatOnClick = noRepeatOnClick;
            SharesPriceCountWith = sharesPriceCountWith;
            EnabledMember = enabledMember;
            ProduceEnabled = produceEnabled;
            CostPercent = costPercent;
            NoHungry = noHungry;
            Mercenary = mercenary;
            Consume = consume;
            Produce = produce;
            WeaponCosts = weaponCosts;
            Prerequisites = prerequisites;
        }
        public bool EnabledMember { get; }
        public bool ProduceEnabled { get; }
        public float CostPercent { get; }
        public bool NoHungry { get; }
        public bool Mercenary { get; }
        public IReadOnlyList<C3ResourceCost> Consume { get; }
        public IReadOnlyList<C3ResourceCost> Produce { get; }
        public IReadOnlyList<C3WeaponResourceCost> WeaponCosts { get; }
        public IReadOnlyList<C3Prerequisite> Prerequisites { get; }
        // The member of the same nation, by object, whose count adds to this
        // one's for cost growth.
        public string? SharesPriceCountWith { get; }
        // A left click orders one, even where the player's setting repeats
        // production on a left click.
        public bool NoRepeatOnClick { get; }
    }

    public sealed class C3EconomyCatalog
    {
        private readonly IReadOnlyDictionary<C3NationUnitId, C3ObjectEconomyDefinition> definitions;

        internal C3EconomyCatalog(
            IReadOnlyDictionary<C3NationUnitId, C3ObjectEconomyDefinition> definitions) =>
            this.definitions = definitions;

        public C3ObjectEconomyDefinition Get(C3NationUnitId definition) => definitions[definition];
        public bool TryGet(C3NationUnitId definition, out C3ObjectEconomyDefinition economy)
        {
            bool found = definitions.TryGetValue(definition, out C3ObjectEconomyDefinition? value);
            economy = value!;
            return found;
        }
    }
}
