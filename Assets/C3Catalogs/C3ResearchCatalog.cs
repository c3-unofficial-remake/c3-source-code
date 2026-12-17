// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using C3World;
using Unity.Collections;

namespace C3Gameplay
{
    public readonly struct C3ResearchId : IEquatable<C3ResearchId>
    {
        public C3ResearchId(string nationSid, string researchSid)
        {
            if (string.IsNullOrWhiteSpace(nationSid) ||
                string.IsNullOrWhiteSpace(researchSid) || researchSid == "null")
                throw new ArgumentException("Research requires a country and a real research SID.");
            NationSid = new FixedString64Bytes(nationSid.Trim().ToLowerInvariant());
            ResearchSid = new FixedString128Bytes(researchSid.Trim().ToLowerInvariant());
        }

        public FixedString64Bytes NationSid { get; }
        public FixedString128Bytes ResearchSid { get; }
        public bool IsValid => NationSid.Length > 0 && ResearchSid.Length > 0;
        public bool Equals(C3ResearchId other) =>
            NationSid.Equals(other.NationSid) && ResearchSid.Equals(other.ResearchSid);
        public override bool Equals(object? obj) => obj is C3ResearchId other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(NationSid, ResearchSid);
        public override string ToString() => $"{NationSid}/{ResearchSid}";
    }

    public abstract class C3Prerequisite
    {
        private C3Prerequisite() { }

        public sealed class CompletedObject : C3Prerequisite
        {
            public CompletedObject(C3NationUnitId definition) => Definition = definition;
            public C3NationUnitId Definition { get; }
        }

        public sealed class CompletedResearch : C3Prerequisite
        {
            public CompletedResearch(C3ResearchId research) => Research = research;
            public C3ResearchId Research { get; }
        }
    }

    public enum C3ResearchScope : byte { PlayerCountry, Host }

    // What a research does, as its data names it.
    public enum C3UpgradeEffectType : byte
    {
        None,
        LifePercent,
        Damage,
        DamagePercent,
        Protection,
        Shield,
        EnableUnit,
        FoodEfficiency,
        FoodEfficiencyPercent,
        WoodEfficiency,
        WoodEfficiencyPercent,
        StoneEfficiency,
        StoneEfficiencyPercent,
        PricePercent,
        BuildTimePercent,
        AttackPausePercent,
        AttackRangePercent,
        AttackDispersionPercent,
        Healing,
        FishingPercent,
        Geology,
        Balloon,
        SpeedPercent,
        FieldLifePercent,
        HostCapacity,
        MineCapacity,
        HostAttackPausePercent,
        BuildGate
    }

    public enum C3DefinitionStat : byte
    {
        Damage, DamagePercent, Protection, Price, BuildTime,
        AttackPause, AttackRange, AttackDispersion, Fishing, Speed
    }

    // Raw parameters remain available for unsupported effect families. Gameplay
    // consumes the decoded variants, never interprets the string payload itself.
    public abstract class C3ResearchEffect
    {
        private C3ResearchEffect() { }

        public sealed class Access : C3ResearchEffect
        {
            internal Access(IReadOnlyList<C3NationUnitId> enabledObjects) =>
                EnabledObjects = enabledObjects;
            public IReadOnlyList<C3NationUnitId> EnabledObjects { get; }
        }

        public sealed class ResourceEfficiency : C3ResearchEffect
        {
            public ResourceEfficiency(C3ResourceKind kind, float amount)
            {
                Kind = kind;
                Amount = amount;
            }

            public C3ResourceKind Kind { get; }
            public float Amount { get; }
        }

        public sealed class FieldLife : C3ResearchEffect
        {
            public FieldLife(float amount) => Amount = amount;
            public float Amount { get; }
        }

        public sealed class MineCapacity : C3ResearchEffect
        {
            public MineCapacity(int amount) => Amount = amount;
            public int Amount { get; }
        }

        public sealed class LifePercent : C3ResearchEffect
        {
            internal LifePercent(IReadOnlyList<C3NationUnitId> targetDefinitions,
                float amount)
            {
                TargetDefinitions = targetDefinitions;
                Amount = amount;
            }

            public IReadOnlyList<C3NationUnitId> TargetDefinitions { get; }
            public float Amount { get; }
        }

        public sealed class Shield : C3ResearchEffect
        {
            internal Shield(IReadOnlyList<C3NationUnitId> targetDefinitions,
                float amount)
            {
                TargetDefinitions = targetDefinitions;
                Amount = amount;
            }

            public IReadOnlyList<C3NationUnitId> TargetDefinitions { get; }
            public float Amount { get; }
        }

        public sealed class Healing : C3ResearchEffect
        {
            internal Healing(IReadOnlyList<C3NationUnitId> targetDefinitions,
                float amount)
            {
                TargetDefinitions = targetDefinitions;
                Amount = amount;
            }

            public IReadOnlyList<C3NationUnitId> TargetDefinitions { get; }
            public float Amount { get; }
        }

        // Lifts the fog for the researcher's fog group.
        public sealed class Balloon : C3ResearchEffect
        {
            internal Balloon() { }
        }

        // Shows deposit icons through the fog.
        public sealed class Geology : C3ResearchEffect
        {
            internal Geology() { }
        }

        // Changes the researcher's per-definition stats of its targets.
        public sealed class DefinitionStats : C3ResearchEffect
        {
            internal DefinitionStats(C3DefinitionStat stat,
                IReadOnlyList<C3NationUnitId> targetDefinitions,
                IReadOnlyList<C3WeaponKind> weaponKinds, float amount,
                IReadOnlyList<int> resourcePercents)
            {
                Stat = stat;
                TargetDefinitions = targetDefinitions;
                WeaponKinds = weaponKinds;
                Amount = amount;
                ResourcePercents = resourcePercents;
                // Consumers divide by these factors, so a level must not zero one.
                bool factorStat = stat is C3DefinitionStat.AttackPause or C3DefinitionStat.AttackRange or
                    C3DefinitionStat.AttackDispersion or C3DefinitionStat.Fishing or C3DefinitionStat.Speed;
                if (stat == C3DefinitionStat.BuildTime && BuildTimeMultiplier <= 0 ||
                    factorStat && Factor <= 0)
                    throw new ArgumentOutOfRangeException(nameof(amount), amount,
                        $"Research {stat} would make its factor non-positive.");
            }

            public C3DefinitionStat Stat { get; }
            public IReadOnlyList<C3NationUnitId> TargetDefinitions { get; }
            public IReadOnlyList<C3WeaponKind> WeaponKinds { get; }
            public float Amount { get; }
            // Price only: one percent per C3ResourceKind.
            public IReadOnlyList<int> ResourcePercents { get; }

            public void Apply(ref C3DefinitionResearch stats, C3NationUnit target)
            {
                switch (Stat)
                {
                    case C3DefinitionStat.Damage:
                    case C3DefinitionStat.DamagePercent:
                        foreach (C3WeaponMountDefinition weapon in target.Definition.Combat.Weapons)
                        {
                            if (!Contains(WeaponKinds, weapon.Kind)) continue;
                            C3WeaponResearch research = stats.Weapon(weapon.SourceSlot);
                            if (Stat == C3DefinitionStat.Damage)
                                research.DamageStatic = checked(research.DamageStatic + Rounded);
                            else research.DamagePercent = checked(research.DamagePercent + Rounded);
                            stats.SetWeapon(weapon.SourceSlot, research);
                        }
                        break;
                    case C3DefinitionStat.Protection:
                        if (stats.Protection.Length == 0)
                            for (int kind = 0; kind < C3WeaponKinds.Count; kind++) stats.Protection.Add(0);
                        foreach (C3WeaponKind kind in WeaponKinds)
                            stats.Protection[(int)kind] = checked(stats.Protection[(int)kind] + Rounded);
                        break;
                    case C3DefinitionStat.Price:
                        // Each level rounds the player's current base price;
                        // zero stays zero.
                        if (stats.Price.Length == 0)
                        {
                            for (int kind = 0; kind <= (int)C3ResourceKind.Coal; kind++) stats.Price.Add(0);
                            foreach (C3ResourceCost cost in target.Definition.Costs) stats.Price[(int)cost.Kind] = cost.Amount;
                        }
                        for (int kind = 0; kind <= (int)C3ResourceKind.Coal; kind++)
                            stats.Price[kind] = checked((int)Math.Round(
                                stats.Price[kind] * (1 + ResourcePercents[kind] / 100.0),
                                MidpointRounding.AwayFromZero));
                        break;
                    case C3DefinitionStat.BuildTime:
                        // The only percentage with a 100 * 100000 denominator.
                        stats.BuildTimeFactor *= (float)BuildTimeMultiplier;
                        break;
                    case C3DefinitionStat.AttackPause:
                        // Only the first listed weapon kind.
                        foreach (C3WeaponMountDefinition weapon in target.Definition.Combat.Weapons)
                        {
                            if (weapon.Kind != WeaponKinds[0]) continue;
                            C3WeaponResearch research = stats.Weapon(weapon.SourceSlot);
                            research.PauseFactor *= Factor;
                            stats.SetWeapon(weapon.SourceSlot, research);
                        }
                        break;
                    case C3DefinitionStat.AttackRange:
                    case C3DefinitionStat.AttackDispersion:
                        // Every enabled weapon.
                        foreach (C3WeaponMountDefinition weapon in target.Definition.Combat.Weapons)
                        {
                            C3WeaponResearch research = stats.Weapon(weapon.SourceSlot);
                            if (Stat == C3DefinitionStat.AttackRange) research.RangeFactor *= Factor;
                            else research.DispersionFactor *= Factor;
                            stats.SetWeapon(weapon.SourceSlot, research);
                        }
                        break;
                    case C3DefinitionStat.Fishing:
                        stats.FishingFactor *= Factor;
                        break;
                    case C3DefinitionStat.Speed:
                        // The original stores 1 / (speed * factor).
                        stats.SpeedFactor = 1f / (stats.SpeedFactor * Factor);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(Stat), Stat, null);
                }
            }

            private int Rounded => checked((int)Math.Round(Amount, MidpointRounding.AwayFromZero));
            private float Factor => 1 + Amount / 100f;
            private double BuildTimeMultiplier => 1 + Amount / (100 * 100000.0);

            private static bool Contains(IReadOnlyList<C3WeaponKind> kinds, C3WeaponKind kind)
            {
                foreach (C3WeaponKind value in kinds)
                    if (value == kind) return true;
                return false;
            }
        }

        // Multiplies one host's attack pause by 1 + the summed percents.
        public sealed class AttackRate : C3ResearchEffect
        {
            internal AttackRate(int percent) => Percent = percent;
            public int Percent { get; }
        }

        // Adds transport capacity to one host; nothing transports yet.
        public sealed class Transport : C3ResearchEffect
        {
            internal Transport(int amount) => Amount = amount;
            public int Amount { get; }
        }

        // Converts the host wall piece into a gate.
        public sealed class BuildGate : C3ResearchEffect
        {
            internal BuildGate() { }
        }

        public sealed class Unsupported : C3ResearchEffect
        {
            public Unsupported(C3UpgradeEffectType type) => Type = type;
            public C3UpgradeEffectType Type { get; }
        }
    }

    public sealed class C3Research
    {
        internal C3Research(C3ResearchId id, bool enabled,
            C3ResearchScope scope, int level, int branch, int column, int row,
            float durationSeconds, int tooltipType, IReadOnlyList<C3ResourceCost> costs,
            C3ResearchEffect effect, C3UpgradeEffectType effectType, float effectValue,
            IReadOnlyList<C3Prerequisite> prerequisites)
        {
            Id = id;
            InitiallyEnabled = enabled;
            Scope = scope;
            Level = level;
            Branch = branch;
            Column = column;
            Row = row;
            DurationSeconds = durationSeconds;
            TooltipType = tooltipType;
            Costs = costs;
            Effect = effect;
            EffectType = effectType;
            EffectValue = effectValue;
            Prerequisites = prerequisites;
        }

        public C3ResearchId Id { get; }
        public bool InitiallyEnabled { get; }
        public C3ResearchScope Scope { get; }
        public int Level { get; }
        public int Branch { get; }
        public int Column { get; }
        public int Row { get; }
        public float DurationSeconds { get; }
        public int TooltipType { get; }
        public IReadOnlyList<C3ResourceCost> Costs { get; }
        public C3ResearchEffect Effect { get; }
        // What it applies to: the objects it enables, or those its stats change.
        public IReadOnlyList<C3NationUnitId> Targets => Effect switch
        {
            C3ResearchEffect.Access access => access.EnabledObjects,
            C3ResearchEffect.LifePercent life => life.TargetDefinitions,
            C3ResearchEffect.Shield shield => shield.TargetDefinitions,
            C3ResearchEffect.Healing healing => healing.TargetDefinitions,
            C3ResearchEffect.DefinitionStats stats => stats.TargetDefinitions,
            _ => Array.Empty<C3NationUnitId>()
        };
        public C3UpgradeEffectType EffectType { get; }
        public float EffectValue { get; }
        public IReadOnlyList<C3Prerequisite> Prerequisites { get; }
    }

    public sealed class C3ResearchCatalog
    {
        private readonly IReadOnlyDictionary<C3ResearchId, C3Research> definitions;
        private readonly IReadOnlyDictionary<C3NationUnitId, IReadOnlyList<C3ResearchId>> menus;
        private readonly IReadOnlyDictionary<C3ResearchId, IReadOnlyList<C3ResearchId>> activation;
        // Research in (country, SID) order: the wire names research by its
        // position here, the same on every end loading the same export.
        private readonly C3ResearchId[] ordered;
        private readonly Dictionary<C3ResearchId, int> positions;
        private readonly Dictionary<C3ResearchId, List<C3ResearchId>> activators = new();
        private readonly Dictionary<C3NationUnitId, List<C3ResearchId>> enablers = new();

        internal C3ResearchCatalog(
            IReadOnlyDictionary<C3ResearchId, C3Research> definitions,
            IReadOnlyDictionary<C3NationUnitId, IReadOnlyList<C3ResearchId>> menus,
            IReadOnlyDictionary<C3ResearchId, IReadOnlyList<C3ResearchId>> activation,
            IReadOnlyList<C3ResearchId> privateRegistrations,
            IReadOnlyList<C3ResearchId> centuries,
            int researchEfficiencyDefaultPercent, int fieldLifeDefaultPercent)
        {
            this.definitions = definitions;
            this.menus = menus;
            this.activation = activation;
            ordered = new List<C3ResearchId>(definitions.Keys).ToArray();
            Array.Sort(ordered, (left, right) =>
            {
                int country = string.CompareOrdinal(left.NationSid.ToString(), right.NationSid.ToString());
                return country != 0 ? country : string.CompareOrdinal(left.ResearchSid.ToString(), right.ResearchSid.ToString());
            });
            positions = new Dictionary<C3ResearchId, int>(ordered.Length);
            for (int index = 0; index < ordered.Length; index++) positions.Add(ordered[index], index);
            foreach (C3ResearchId from in ordered)
            {
                foreach (C3ResearchId to in ActivatedBy(from)) Add(activators, to, from);
                if (definitions[from].Effect is C3ResearchEffect.Access access)
                    foreach (C3NationUnitId unit in access.EnabledObjects) Add(enablers, unit, from);
            }
            PrivateRegistrations = privateRegistrations;
            Centuries = centuries;
            ResearchEfficiencyDefaultPercent = researchEfficiencyDefaultPercent;
            FieldLifeDefaultPercent = fieldLifeDefaultPercent;
        }

        public IEnumerable<C3Research> Definitions => definitions.Values;
        public int Count => definitions.Count;
        public int ResearchEfficiencyDefaultPercent { get; }
        public int FieldLifeDefaultPercent { get; }
        public IReadOnlyList<C3ResearchId> PrivateRegistrations { get; }
        public IReadOnlyList<C3ResearchId> Centuries { get; }
        public bool TryGet(C3ResearchId id, [NotNullWhen(true)] out C3Research? definition) =>
            definitions.TryGetValue(id, out definition);
        public C3ResearchId ResearchAt(int position) => ordered[position];
        public IReadOnlyList<C3ResearchId> Menu(C3NationUnitId host) =>
            menus.TryGetValue(host, out var value) ? value : Array.Empty<C3ResearchId>();
        public IReadOnlyList<C3ResearchId> ActivatedBy(C3ResearchId research) =>
            activation.TryGetValue(research, out var value) ? value : Array.Empty<C3ResearchId>();
        public IReadOnlyList<C3ResearchId> ActivatorsOf(C3ResearchId research) =>
            activators.TryGetValue(research, out var value) ? value : Array.Empty<C3ResearchId>();
        public IReadOnlyList<C3ResearchId> EnablersOf(C3NationUnitId unit) =>
            enablers.TryGetValue(unit, out var value) ? value : Array.Empty<C3ResearchId>();

        private static void Add<TKey>(Dictionary<TKey, List<C3ResearchId>> map, TKey key, C3ResearchId value)
            where TKey : notnull
        {
            if (!map.TryGetValue(key, out var list)) map.Add(key, list = new List<C3ResearchId>());
            list.Add(value);
        }
    }
}
