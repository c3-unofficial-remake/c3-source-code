// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using C3Gameplay;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    public readonly struct C3ObjectCounts
    {
        public C3ObjectCounts(int all, int completed)
        {
            All = all;
            Completed = completed;
        }
        public int All { get; }
        public int Completed { get; }
    }

    public enum C3ResearchAvailability : byte { Locked, Available, Completed }

    public readonly struct C3PlayerResearchStatus
    {
        public C3PlayerResearchStatus(C3ResearchAvailability availability, ulong hostId = 0)
        {
            Availability = availability;
            HostId = hostId;
        }
        public C3ResearchAvailability Availability { get; }
        public ulong HostId { get; }
    }

    // What research has made of a side's hit points and shield of one
    // definition. The original keeps the side's maximum itself and raises it
    // by each life research in turn, rounding each time, so two raise it
    // more than their sum would; shield research adds up.
    public readonly struct C3ResearchHealthModifier
    {
        public C3ResearchHealthModifier(int maximum, int shield)
        {
            Maximum = maximum;
            Shield = shield;
        }

        // The researched maximum hit points; 0 while no life research
        // changed the definition's.
        public int Maximum { get; }
        public int Shield { get; }

        // The hit points and shield an object of the definition has at most.
        public int MaximumHitPoints(C3NationUnit definition) =>
            Maximum > 0 ? Maximum : definition.Definition.MaxHitPoints;

        public int ShieldOf(C3NationUnit definition) => math.max(0, checked(definition.Definition.Shield + Shield));

        // A life research of no percent leaves the maximum as it was.
        public C3ResearchHealthModifier WithLife(C3NationUnit definition, float percent) => percent == 0f
            ? this
            : new(math.max(1, Raised(MaximumHitPoints(definition), percent)), Shield);

        public C3ResearchHealthModifier WithShield(int shield) => new(Maximum, checked(Shield + shield));

        // Hit points a life research of percent raises: the side's maximum,
        // and each standing object's own maximum and hit points alike, so an
        // object at the side's maximum stays at it.
        public static int Raised(int hitPoints, float percent) =>
            checked((int)math.round(hitPoints * (1f + percent / 100f)));

    }

    // Durable player state. Dictionaries contain only changed/owned definitions;
    // untouched research uses immutable catalog defaults. The replica applies
    // the same state through its explicit economy track. An authority keeps
    // each in C3PlayerEconomies.
    public sealed class C3PlayerEconomyState
    {
        public C3PlayerStatistics Statistics { get; }
        private readonly Dictionary<C3NationUnitId, C3ObjectCounts> counts;
        private readonly Dictionary<C3ResearchId, C3PlayerResearchStatus> research;
        // Match options lock research and take objects off the player's build
        // menus, as the original's bproduceenabled := False does. They are an
        // overlay the rules derive from the catalog alone, never from the
        // research state, which they leave as it is: a continued match
        // replaces them (ClearRuleLocks).
        private readonly HashSet<C3ResearchId> disabledResearch;
        private readonly HashSet<C3NationUnitId> enabledObjects;
        private readonly HashSet<C3NationUnitId> disabledObjects;
        // The match's per-unit limits (C3MatchContentRules), an overlay like the locks.
        private readonly Dictionary<C3NationUnitId, int> unitLimits;
        private readonly Dictionary<(string Country, C3ResourceKind Kind), int> resourceEfficiency;
        private readonly Dictionary<C3NationUnitId, C3ResearchHealthModifier> healthModifiers;
        private readonly Dictionary<C3NationUnitId, C3DefinitionResearch> definitionResearch;
        private readonly Dictionary<int, int> artilleryCounts;
        private readonly Dictionary<int, int> artilleryCapacity;

        private readonly long[] consumptionRemainders = new long[6];

        public C3PlayerEconomyState() : this(null, false, false, false)
        {
        }

        // A replica's next state: the parts an update keeps share the held
        // state's tables, which no one changes once it is published. A
        // replica's statistics come as StatisticsState: these stay empty.
        internal C3PlayerEconomyState(C3PlayerEconomyState? held, bool keepCounts, bool keepResearch,
            bool keepDefinitions)
        {
            Statistics = held?.Statistics ?? new();
            if (held != null && keepCounts)
            {
                counts = held.counts;
                artilleryCounts = held.artilleryCounts;
                artilleryCapacity = held.artilleryCapacity;
                TotalObjects = held.TotalObjects;
                Population = held.Population;
                PopulationCapacity = held.PopulationCapacity;
            }
            else
            {
                counts = new();
                artilleryCounts = new();
                artilleryCapacity = new();
            }

            bool researched = held != null && keepResearch;
            research = researched ? held!.research : new();
            disabledResearch = researched ? held!.disabledResearch : new();
            enabledObjects = researched ? held!.enabledObjects : new();
            disabledObjects = researched ? held!.disabledObjects : new();
            unitLimits = researched ? held!.unitLimits : new();
            resourceEfficiency = researched ? held!.resourceEfficiency : new();
            healthModifiers = researched ? held!.healthModifiers : new();
            if (held != null && keepDefinitions)
            {
                definitionResearch = held.definitionResearch;
                DefinitionResearchRevision = held.DefinitionResearchRevision;
            }
            else definitionResearch = new();
        }

        public bool Famine { get; private set; }
        public bool Rebellion { get; private set; }

        public int AccumulateConsumption(C3ResourceKind kind, long rawAmount,
            ulong elapsedTicks, ushort ticksPerSecond)
        {
            // The original uses 32 authored frames per second.
            long denominator = 20000L * ticksPerSecond;
            long bank = checked(consumptionRemainders[(int)kind] + rawAmount *
                32L * checked((long)elapsedTicks));
            consumptionRemainders[(int)kind] = bank % denominator;
            return checked((int)(bank / denominator));
        }

        public void SetShortageState(bool famine, bool rebellion)
        {
            if (Famine == famine && Rebellion == rebellion) return;
            Famine = famine;
            Rebellion = rebellion;
            Revision = checked(Revision + 1);
        }

        public uint PlayerSlot;
        public int FieldLifeBonusPercent { get; private set; }
        // Deposit icons show through the fog.
        public bool Geology { get; private set; }

        public void EnableGeology()
        {
            if (Geology) return;
            Geology = true;
            Revision = checked(Revision + 1);
        }

        public void AddFieldLife(int amount)
        {
            FieldLifeBonusPercent = checked(FieldLifeBonusPercent + amount);
            Revision = checked(Revision + 1);
        }
        public uint Revision { get; private set; }
        public int TotalObjects { get; private set; }
        public int Population { get; private set; }
        public int PopulationCapacity { get; private set; }
        // The match's population limit, zero for none (C3MatchPresets.PopulationLimits).
        public int PopulationLimit { get; private set; }
        public bool HousingUnlimited { get; private set; }
        public C3MortarRule Mortars { get; private set; }

        public void SetMortarRule(C3MortarRule rule)
        {
            Mortars = rule;
            Revision = checked(Revision + 1);
        }

        // Units start below min(housing, limit), and the panel shows that.
        public int Housing => HousingUnlimited ? C3MatchRules.MaximumWorldObjects : PopulationLimit > 0 ? Math.Min(PopulationCapacity, PopulationLimit) : PopulationCapacity;
        public int Kills { get; private set; }
        // The kills of a hostile country's objects (C3KillAwardRequest.Enemy).
        public int EnemyKills { get; private set; }
        public int Losses { get; private set; }
        public int Score { get; private set; }
        // Counts SetDefinitionResearch calls, so a mirror can tell when to resync.
        public int DefinitionResearchRevision { get; private set; }
        public IReadOnlyDictionary<C3NationUnitId, C3ObjectCounts> ObjectCounts => counts;
        public Dictionary<C3NationUnitId, C3ObjectCounts>.KeyCollection CountedDefinitions => counts.Keys;
        public IReadOnlyDictionary<C3ResearchId, C3PlayerResearchStatus> ResearchChanges => research;
        public IReadOnlyCollection<C3NationUnitId> EnabledObjects => enabledObjects;
        public IReadOnlyCollection<C3ResearchId> DisabledResearch => disabledResearch;
        public IReadOnlyCollection<C3NationUnitId> DisabledObjects => disabledObjects;
        public IReadOnlyDictionary<C3NationUnitId, int> UnitLimits => unitLimits;
        public int? UnitLimit(C3NationUnitId id) => unitLimits.TryGetValue(id, out int limit) ? limit : null;
        public IReadOnlyDictionary<(string Country, C3ResourceKind Kind), int> ResourceEfficiencyChanges =>
            resourceEfficiency;
        public IReadOnlyDictionary<C3NationUnitId, C3ResearchHealthModifier> HealthModifierChanges =>
            healthModifiers;
        public IReadOnlyDictionary<C3NationUnitId, C3DefinitionResearch> DefinitionResearchChanges =>
            definitionResearch;

        public C3ObjectCounts Count(C3NationUnitId id) => counts.TryGetValue(id, out var value) ? value : default;

        // What the player has researched, under no rule.
        public C3PlayerResearchStatus ResearchState(C3Research definition) =>
            research.TryGetValue(definition.Id, out var value) ? value : new C3PlayerResearchStatus(
                definition.InitiallyEnabled ? C3ResearchAvailability.Available : C3ResearchAvailability.Locked);

        // A rule lock hides the research and whatever it gave, even researched;
        // one being researched runs on and completes under the lock.
        public C3PlayerResearchStatus Research(C3Research definition)
        {
            C3PlayerResearchStatus status = ResearchState(definition);
            return disabledResearch.Contains(definition.Id)
                ? new C3PlayerResearchStatus(C3ResearchAvailability.Locked, status.HostId)
                : status;
        }

        public bool ObjectEnabled(C3NationUnitId id, C3ObjectEconomyDefinition definition) =>
            definition.ProduceEnabled && !disabledObjects.Contains(id) &&
            (definition.EnabledMember || enabledObjects.Contains(id));

        public int ResourceEfficiency(string country, C3ResourceKind kind, int defaultPercent) =>
            resourceEfficiency.TryGetValue((country, kind), out int value) ? value : defaultPercent;

        public C3ResearchHealthModifier HealthModifier(C3NationUnitId id) =>
            healthModifiers.GetValueOrDefault(id);

        public C3DefinitionResearch DefinitionResearch(C3NationUnitId id) =>
            definitionResearch.TryGetValue(id, out var value) ? value : C3DefinitionResearch.None;

        public bool HasArtilleryCapacity(int kind) =>
            kind < 0 || artilleryCounts.GetValueOrDefault(kind) < artilleryCapacity.GetValueOrDefault(kind);

        public int ArtilleryCount(int kind) => artilleryCounts.GetValueOrDefault(kind);
        public int ArtilleryCapacity(int kind) => artilleryCapacity.GetValueOrDefault(kind);

        public void RecordKill(int score, bool enemy = false)
        {
            Kills = checked(Kills + 1);
            if (enemy) EnemyKills = checked(EnemyKills + 1);
            Score = checked(Score + score);
            Revision = checked(Revision + 1);
        }

        // Never below zero.
        public void ChangeScore(int delta)
        {
            Score = Math.Max(0, checked(Score + delta));
            Revision = checked(Revision + 1);
        }

        public void RecordLoss()
        {
            Losses = checked(Losses + 1);
            Revision = checked(Revision + 1);
        }

        internal void RestoreCombatCounters(int kills, int enemyKills, int losses, int score)
        {
            Kills = kills;
            EnemyKills = enemyKills;
            Losses = losses;
            Score = score;
        }

        public void ChangeCounts(C3NationUnit definition, int allDelta, int completedDelta)
        {
            C3ObjectCounts previous = Count(definition.Id);
            int all = checked(previous.All + allDelta);
            int completed = checked(previous.Completed + completedDelta);
            if (all < 0 || completed < 0 || completed > all)
                throw new InvalidOperationException($"Invalid object count transition for {definition.Id}.");
            if (all == 0) counts.Remove(definition.Id);
            else counts[definition.Id] = new C3ObjectCounts(all, completed);
            TotalObjects = checked(TotalObjects + allDelta);
            if (!definition.Definition.Building) Population = checked(Population + completedDelta);
            PopulationCapacity = checked(PopulationCapacity + Math.Max(0, definition.Definition.FarmCapacity) * completedDelta);
            if (definition.Definition.Artillery && definition.Definition.ArtilleryIndex >= 0)
                artilleryCounts[definition.Definition.ArtilleryIndex] = checked(
                    artilleryCounts.GetValueOrDefault(definition.Definition.ArtilleryIndex) + completedDelta);
            for (int index = 0; index < definition.Definition.ArtilleryDeposits.Count; index++)
                artilleryCapacity[index] = checked(artilleryCapacity.GetValueOrDefault(index) +
                    definition.Definition.ArtilleryDeposits[index] * completedDelta);
            Revision = checked(Revision + 1);
        }

        // False when it already was.
        public bool DisableResearch(C3ResearchId id)
        {
            if (!disabledResearch.Add(id)) return false;
            Revision = checked(Revision + 1);
            return true;
        }

        // Lifts a prior research lock; false when it was not disabled.
        public bool EnableResearch(C3ResearchId id)
        {
            if (!disabledResearch.Remove(id)) return false;
            Revision = checked(Revision + 1);
            return true;
        }

        public void SetResearch(C3ResearchId id, C3PlayerResearchStatus status)
        {
            research[id] = status;
            Revision = checked(Revision + 1);
        }

        // A decoded state's statuses, each once: false for one already set.
        internal bool TryAddResearch(C3ResearchId id, C3PlayerResearchStatus status, int expected)
        {
            if (research.Count == 0) research.EnsureCapacity(expected);
            if (!research.TryAdd(id, status)) return false;
            Revision = checked(Revision + 1);
            return true;
        }

        // False when it already was.
        public bool EnableObject(C3NationUnitId id)
        {
            if (!enabledObjects.Add(id)) return false;
            Revision = checked(Revision + 1);
            return true;
        }

        public void SetPopulationLimit(int limit, bool housingUnlimited = false)
        {
            if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
            PopulationLimit = limit;
            HousingUnlimited = housingUnlimited;
            Revision = checked(Revision + 1);
        }

        // False when it already was.
        public bool DisableObject(C3NationUnitId id)
        {
            if (!disabledObjects.Add(id)) return false;
            Revision = checked(Revision + 1);
            return true;
        }

        // Lifts a prior production lock and marks the object enabled.
        public bool ReenableObject(C3NationUnitId id)
        {
            bool changed = disabledObjects.Remove(id);
            changed |= enabledObjects.Add(id);
            if (!changed) return false;
            Revision = checked(Revision + 1);
            return true;
        }

        // Everything research and the rules gave goes, and every status keep
        // refuses: what the editor's research toggles rebuild from the
        // completed set (C3ResearchSystem.SetCompleted).
        public void ResetResearch(Predicate<C3ResearchId> keep)
        {
            foreach (C3ResearchId id in new List<C3ResearchId>(research.Keys))
                if (!keep(id)) research.Remove(id);
            disabledResearch.Clear();
            enabledObjects.Clear();
            disabledObjects.Clear();
            resourceEfficiency.Clear();
            healthModifiers.Clear();
            definitionResearch.Clear();
            FieldLifeBonusPercent = 0;
            Geology = false;
            DefinitionResearchRevision = checked(DefinitionResearchRevision + 1);
            Revision = checked(Revision + 1);
        }

        public void SetUnitLimit(C3NationUnitId id, int limit)
        {
            if (unitLimits.TryGetValue(id, out int current) && current == limit) return;
            unitLimits[id] = limit;
            Revision = checked(Revision + 1);
        }

        // A continued match lifts every lock and limit, then its rules set them again.
        public void ClearRuleLocks()
        {
            if (disabledObjects.Count == 0 && disabledResearch.Count == 0 && unitLimits.Count == 0) return;
            disabledObjects.Clear();
            disabledResearch.Clear();
            unitLimits.Clear();
            Revision = checked(Revision + 1);
        }

        public void AddResourceEfficiency(
            string country,
            C3ResourceKind kind,
            int delta,
            int defaultPercent)
        {
            resourceEfficiency[(country, kind)] = checked(
                ResourceEfficiency(country, kind, defaultPercent) + delta);
            Revision = checked(Revision + 1);
        }

        public void SetDefinitionResearch(C3NationUnitId id, C3DefinitionResearch value)
        {
            definitionResearch[id] = value;
            DefinitionResearchRevision = checked(DefinitionResearchRevision + 1);
            Revision = checked(Revision + 1);
        }

        public void SetHealthModifier(C3NationUnitId id, C3ResearchHealthModifier value)
        {
            healthModifiers[id] = value;
            Revision = checked(Revision + 1);
        }

        // What a world snapshot saves beside the economy's wire state
        // (C3EconomyStateCodec), which leaves them out.
        internal (uint Revision, int DefinitionResearchRevision, long[] ConsumptionRemainders) Saved =>
            (Revision, DefinitionResearchRevision, (long[])consumptionRemainders.Clone());

        internal void RestoreSaved(uint revision, int definitionResearchRevision, ReadOnlySpan<long> remainders)
        {
            Revision = revision;
            DefinitionResearchRevision = definitionResearchRevision;
            remainders.CopyTo(consumptionRemainders);
        }
    }

    public struct C3EconomyReplication : IComponentData, IEnableableComponent
    {
    }

    public struct C3KillAwardRequest : IBufferElementData
    {
        // The killing object's type.
        public C3NationUnitIndex Killer;
        public int Score;
        public ulong Tick;
        // A country killed a hostile country's object.
        public bool Enemy;
    }

    public struct C3LossRequest : IBufferElementData
    {
        public ulong Tick;
    }
}

namespace C3World
{
    // The authority's player economies by slot. They live beside the world's
    // entities: a player's resource ledger names its economy by its slot. It
    // never updates.
    [DisableAutoCreation]
    public sealed partial class C3PlayerEconomies : SystemBase
    {
        private readonly SortedList<uint, C3PlayerEconomyState> bySlot = new();

        public static C3PlayerEconomies Of(EntityManager entityManager) =>
            entityManager.World.GetOrCreateSystemManaged<C3PlayerEconomies>();

        // In slot order.
        public IList<C3PlayerEconomyState> All => bySlot.Values;

        public bool TryGet(uint slot, [NotNullWhen(true)] out C3PlayerEconomyState? economy) =>
            bySlot.TryGetValue(slot, out economy);

        public bool TryGet(
            EntityManager entityManager,
            Entity player,
            [NotNullWhen(true)] out C3PlayerEconomyState? economy)
        {
            economy = null;
            return entityManager.HasComponent<C3PlayerResourceLedger>(player) &&
                TryGet(entityManager.GetComponentData<C3PlayerResourceLedger>(player).PlayerSlot, out economy);
        }

        public C3PlayerEconomyState Get(EntityManager entityManager, Entity player) =>
            TryGet(entityManager, player, out C3PlayerEconomyState? economy)
                ? economy
                : throw new InvalidOperationException($"Player entity {player} has no economy.");

        public void Add(C3PlayerEconomyState economy)
        {
            if (economy.PlayerSlot == 0 || !bySlot.TryAdd(economy.PlayerSlot, economy))
                throw new ArgumentException($"Economy slot {economy.PlayerSlot} is invalid or taken.", nameof(economy));
        }

        // A continued match's economies replace the materialized ones.
        internal void Replace(IEnumerable<C3PlayerEconomyState> economies)
        {
            bySlot.Clear();
            foreach (C3PlayerEconomyState economy in economies) Add(economy);
        }

        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate()
        {
        }
    }
}
