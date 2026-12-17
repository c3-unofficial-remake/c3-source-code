// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using Unity.Entities;

namespace C3World
{
    public sealed class C3LocalEconomyState
    {
        public C3PlayerEconomyState Player;
        public ulong Tick;
        public bool Visible = true;
        public C3PlayerResourceLedger Resources;
        public readonly Dictionary<ulong, C3ResearchHostState> Hosts;

        public C3LocalEconomyState() : this(new(), new())
        {
        }

        internal C3LocalEconomyState(C3PlayerEconomyState player, Dictionary<ulong, C3ResearchHostState> hosts)
        {
            Player = player;
            Hosts = hosts;
        }
    }

    [Flags]
    internal enum C3EconomyFlags : byte
    {
        None = 0,
        Famine = 1,
        Rebellion = 2,
        Geology = 4,
        HousingUnlimited = 8
    }

    // The tables of an economy state. An update leaves out those the
    // receiver keeps from the state it holds; recordings from before the
    // mask read it as none kept.
    [Flags]
    internal enum C3EconomyParts : byte
    {
        None = 0,
        Counts = 1,
        // Research, admission, efficiencies and health modifiers.
        Research = 2,
        Hosts = 4,
        // Definitions' researched stats, protection and prices.
        Definitions = 8,
        All = Counts | Research | Hosts | Definitions
    }

    // An owner's economy as an EconomyState packet carries it; generated
    // codec (C3WireTypes). A revoked one carries its slot and tick alone.
    internal partial struct C3EconomyState
    {
        // The stock catalog's definitions, with room to spare.
        public const int MaximumDefinitions = 1 << 16;
        public const int MaximumEfficiencies = 384;
        // Definitions' added protections and prices, a row per kind.
        public const int MaximumDefinitionAmounts = MaximumDefinitions * 8;

        public uint Slot;
        public ulong Tick;
        public bool Visible;
        [C3WireGroup(nameof(Visible)), C3Wire(C3WireEncoding.Var)] public int FieldLifeBonusPercent;
        [C3WireGroup(nameof(Visible)), C3Wire(C3WireEncoding.Var)] public int PopulationLimit;
        [C3WireGroup(nameof(Visible))] public C3MortarRule Mortars;
        [C3WireGroup(nameof(Visible))] public C3EconomyFlags Flags;
        [C3WireGroup(nameof(Visible))] public C3EconomyParts Kept;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Counts), C3WireRows(MaximumDefinitions)]
        public C3EconomyObjectCount[] Counts;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Research), C3WireRows(MaximumDefinitions)]
        public C3EconomyResearchStatus[] Research;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Research), C3WireRows(MaximumDefinitions)]
        public C3ResearchIndex[] DisabledResearch;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Research), C3WireRows(MaximumDefinitions)]
        public C3NationUnitIndex[] EnabledObjects;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Research), C3WireRows(MaximumDefinitions)]
        public C3NationUnitIndex[] DisabledObjects;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Research), C3WireRows(MaximumDefinitions)]
        public C3EconomyUnitLimit[] UnitLimits;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Research), C3WireRows(MaximumEfficiencies)]
        public C3EconomyEfficiency[] Efficiencies;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Research), C3WireRows(MaximumDefinitions)]
        public C3EconomyHealthModifier[] HealthModifiers;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Hosts), C3WireRows(C3MatchRules.MaximumWorldObjects)]
        public C3EconomyResearchHost[] Hosts;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Definitions), C3WireRows(MaximumDefinitions)]
        public C3EconomyDefinitionResearch[] DefinitionResearch;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Definitions), C3WireRows(MaximumDefinitionAmounts)]
        public C3EconomyDefinitionProtection[] Protection;
        [C3WireGroup(nameof(Visible)), C3WireGroup(nameof(Kept), C3WireWhen.NoBit, (ulong)C3EconomyParts.Definitions), C3WireRows(MaximumDefinitionAmounts)]
        public C3EconomyDefinitionPrice[] Prices;

        partial void Unmarshalled()
        {
            if (Slot is < 1 or > C3ControlSet.MaximumSlot)
                throw new C3WireFormatException("Invalid economy owner.");
        }
    }

    [C3SnapshotRow("economy-count")]
    internal struct C3EconomyObjectCount
    {
        public C3NationUnitIndex Definition;
        [C3Wire(C3WireEncoding.Var)] public int All;
        [C3Wire(C3WireEncoding.Var)] public int Completed;
    }

    [C3SnapshotRow("economy-research")]
    internal struct C3EconomyResearchStatus
    {
        public C3ResearchIndex Research;
        public C3ResearchAvailability Availability;
        public ulong Host;
    }

    [C3SnapshotRow("economy-efficiency")]
    internal struct C3EconomyEfficiency
    {
        public C3NationIndex Country;
        public C3ResourceKind Kind;
        [C3Wire(C3WireEncoding.Var)] public int Percent;
    }

    [C3SnapshotRow("economy-unit-limit")]
    internal struct C3EconomyUnitLimit
    {
        public C3NationUnitIndex Definition;
        [C3Wire(C3WireEncoding.Var)] public int Count;
    }

    [C3SnapshotRow("economy-health-modifier")]
    internal struct C3EconomyHealthModifier
    {
        public C3NationUnitIndex Definition;
        // 0 while no life research changed the definition's maximum.
        [C3Wire(C3WireEncoding.ZigZag)] public int MaximumHitPoints;
        [C3Wire(C3WireEncoding.ZigZag)] public int Shield;
    }

    // A research host; Research is none while it does not research.
    internal struct C3EconomyResearchHost
    {
        public ulong Host;
        [C3Wire(C3WireEncoding.Var)] public int Level;
        [C3Wire(C3WireEncoding.ZigZag)] public int AttackRatePercent;
        [C3Wire(C3WireEncoding.Var)] public int AddedTransport;
        public C3ResearchIndex Research;
        public ulong StartedTick;
        public ulong FinishTick;
    }

    // A definition's researched stats; its protection and prices, when it
    // has them, are rows of their own.
    [C3SnapshotRow("economy-definition-research")]
    internal struct C3EconomyDefinitionResearch
    {
        public C3NationUnitIndex Definition;
        public C3WeaponResearch Weapon0;
        public C3WeaponResearch Weapon1;
        public C3WeaponResearch Weapon2;
        public C3WeaponResearch Weapon3;
        public float BuildTimeFactor;
        public float SpeedFactor;
        public float FishingFactor;
    }

    // A nonzero added protection against one weapon kind.
    [C3SnapshotRow("economy-definition-protection")]
    internal struct C3EconomyDefinitionProtection
    {
        public C3NationUnitIndex Definition;
        public C3WeaponKind Kind;
        [C3Wire(C3WireEncoding.ZigZag)] public int Value;
    }

    // One resource of a definition's base price: a definition with a price
    // has a row for every resource, in resource order.
    [C3SnapshotRow("economy-definition-price")]
    internal struct C3EconomyDefinitionPrice
    {
        public C3NationUnitIndex Definition;
        public C3ResourceKind Kind;
        [C3Wire(C3WireEncoding.Var)] public int Value;
    }

    internal static class C3EconomyStateCodec
    {
        // Wider than any shield a script grants; a decoder bounds what it takes.
        private const int MaximumShieldModifier = 1_000_000;

        // Full sparse owner snapshot. Objects, research and countries go as
        // match catalog indices. Resources go as ResourceState, kills,
        // losses and score as StatisticsState and PlayerScores.
        public static void Marshal(C3PlayerEconomyState player, ulong tick,
            IReadOnlyDictionary<ulong, C3ResearchHostState> hosts, C3WorldCatalogs catalogs, ref C3WireWriter writer) =>
            State(player, tick, hosts, catalogs).Marshal(ref writer);

        // Leaving out the definitions leaves their tables empty.
        public static C3EconomyState State(C3PlayerEconomyState player, ulong tick,
            IReadOnlyDictionary<ulong, C3ResearchHostState> hosts, C3WorldCatalogs catalogs, bool definitions = true)
        {
            C3EconomyState state = new()
            {
                Slot = player.PlayerSlot,
                Tick = tick,
                Visible = true,
                FieldLifeBonusPercent = player.FieldLifeBonusPercent,
                PopulationLimit = player.PopulationLimit,
                Mortars = player.Mortars,
                Flags = (player.Famine ? C3EconomyFlags.Famine : 0) | (player.Rebellion ? C3EconomyFlags.Rebellion : 0) |
                    (player.Geology ? C3EconomyFlags.Geology : 0) |
                    (player.HousingUnlimited ? C3EconomyFlags.HousingUnlimited : 0),
                Counts = new C3EconomyObjectCount[player.ObjectCounts.Count],
                Research = new C3EconomyResearchStatus[player.ResearchChanges.Count],
                DisabledResearch = new C3ResearchIndex[player.DisabledResearch.Count],
                EnabledObjects = new C3NationUnitIndex[player.EnabledObjects.Count],
                DisabledObjects = new C3NationUnitIndex[player.DisabledObjects.Count],
                UnitLimits = new C3EconomyUnitLimit[player.UnitLimits.Count],
                Efficiencies = new C3EconomyEfficiency[player.ResourceEfficiencyChanges.Count],
                HealthModifiers = new C3EconomyHealthModifier[player.HealthModifierChanges.Count],
                Hosts = new C3EconomyResearchHost[hosts.Count]
            };
            int at = 0;
            foreach (var row in player.ObjectCounts)
                state.Counts[at++] = new C3EconomyObjectCount
                {
                    Definition = C3CatalogWire.Index(catalogs, row.Key), All = row.Value.All, Completed = row.Value.Completed
                };
            at = 0;
            foreach (var row in player.ResearchChanges)
                state.Research[at++] = new C3EconomyResearchStatus
                {
                    Research = ResearchIndex(catalogs, row.Key), Availability = row.Value.Availability,
                    Host = row.Value.HostId
                };
            at = 0;
            foreach (C3ResearchId id in player.DisabledResearch) state.DisabledResearch[at++] = ResearchIndex(catalogs, id);
            at = 0;
            foreach (C3NationUnitId id in player.EnabledObjects) state.EnabledObjects[at++] = C3CatalogWire.Index(catalogs, id);
            at = 0;
            foreach (C3NationUnitId id in player.DisabledObjects) state.DisabledObjects[at++] = C3CatalogWire.Index(catalogs, id);
            at = 0;
            foreach (var row in player.UnitLimits)
                state.UnitLimits[at++] = new C3EconomyUnitLimit { Definition = C3CatalogWire.Index(catalogs, row.Key), Count = row.Value };
            at = 0;
            foreach (var row in player.ResourceEfficiencyChanges)
                state.Efficiencies[at++] = new C3EconomyEfficiency
                {
                    Country = C3NationIndex.FromPosition(catalogs.Match.CountryIndex(row.Key.Country)),
                    Kind = row.Key.Kind,
                    Percent = row.Value
                };
            at = 0;
            foreach (var row in player.HealthModifierChanges)
                state.HealthModifiers[at++] = new C3EconomyHealthModifier
                {
                    Definition = C3CatalogWire.Index(catalogs, row.Key), MaximumHitPoints = row.Value.Maximum,
                    Shield = row.Value.Shield
                };
            at = 0;
            foreach (var row in hosts)
            {
                if (row.Value.IsWorking && row.Value.Research.Value > catalogs.Match.ResearchCount)
                    throw new ArgumentException("The research index is not in the match catalog.", nameof(hosts));
                state.Hosts[at++] = new C3EconomyResearchHost
                {
                    Host = row.Key, Level = row.Value.IndividualLevel, AttackRatePercent = row.Value.AttackRatePercent,
                    AddedTransport = row.Value.AddedTransport, Research = row.Value.Research,
                    StartedTick = row.Value.IsWorking ? row.Value.StartedTick : 0,
                    FinishTick = row.Value.IsWorking ? row.Value.FinishTick : 0
                };
            }

            var researched = definitions ? player.DefinitionResearchChanges : new Dictionary<C3NationUnitId, C3DefinitionResearch>();
            state.DefinitionResearch = new C3EconomyDefinitionResearch[researched.Count];
            List<C3EconomyDefinitionProtection> protection = new();
            List<C3EconomyDefinitionPrice> prices = new();
            at = 0;
            foreach (var row in researched)
            {
                C3NationUnitIndex definition = C3CatalogWire.Index(catalogs, row.Key);
                C3DefinitionResearch stats = row.Value;
                state.DefinitionResearch[at++] = new C3EconomyDefinitionResearch
                {
                    Definition = definition, Weapon0 = stats.Weapon0, Weapon1 = stats.Weapon1, Weapon2 = stats.Weapon2,
                    Weapon3 = stats.Weapon3, BuildTimeFactor = stats.BuildTimeFactor, SpeedFactor = stats.SpeedFactor,
                    FishingFactor = stats.FishingFactor
                };
                for (int kind = 0; kind < stats.Protection.Length; kind++)
                {
                    if (stats.Protection[kind] != 0)
                        protection.Add(new C3EconomyDefinitionProtection
                        {
                            Definition = definition, Kind = (C3WeaponKind)kind, Value = stats.Protection[kind]
                        });
                }

                for (int kind = 0; kind < stats.Price.Length; kind++)
                    prices.Add(new C3EconomyDefinitionPrice
                    {
                        Definition = definition, Kind = (C3ResourceKind)kind, Value = stats.Price[kind]
                    });
            }

            state.Protection = protection.ToArray();
            state.Prices = prices.ToArray();
            return state;
        }

        public static void Revoke(uint slot, ulong tick, ref C3WireWriter writer) =>
            new C3EconomyState { Slot = slot, Tick = tick }.Marshal(ref writer);

        // A whole state from an update and the state held before it.
        public static byte[] Merge(byte[]? previous, ReadOnlySpan<byte> payload)
        {
            C3WireReader reader = new(payload);
            C3EconomyState latest = C3EconomyState.Unmarshal(ref reader);
            reader.EnsureComplete();
            if (!latest.Visible || latest.Kept == C3EconomyParts.None) return payload.ToArray();
            if (previous == null) throw new C3WireFormatException("Economy update has no baseline.");
            C3WireReader baseline = new(previous);
            C3EconomyState held = C3EconomyState.Unmarshal(ref baseline);
            baseline.EnsureComplete();
            latest = Merge(held, latest);
            var writer = new C3WireWriter(payload.Length + previous.Length, Unity.Collections.Allocator.Persistent);
            try
            {
                latest.Marshal(ref writer);
                return writer.AsSpan().ToArray();
            }
            finally { writer.Dispose(); }
        }

        internal static C3EconomyState Merge(C3EconomyState? previous, C3EconomyState latest)
        {
            if (!latest.Visible || latest.Kept == C3EconomyParts.None) return latest;
            if (previous is not { } held || held.Slot != latest.Slot || !held.Visible)
                throw new C3WireFormatException("Economy update has no baseline.");
            if ((latest.Kept & C3EconomyParts.Counts) != 0) latest.Counts = held.Counts;
            if ((latest.Kept & C3EconomyParts.Research) != 0)
            {
                latest.Research = held.Research;
                latest.DisabledResearch = held.DisabledResearch;
                latest.EnabledObjects = held.EnabledObjects;
                latest.DisabledObjects = held.DisabledObjects;
                latest.UnitLimits = held.UnitLimits;
                latest.Efficiencies = held.Efficiencies;
                latest.HealthModifiers = held.HealthModifiers;
            }
            if ((latest.Kept & C3EconomyParts.Hosts) != 0) latest.Hosts = held.Hosts;
            if ((latest.Kept & C3EconomyParts.Definitions) != 0)
            {
                latest.DefinitionResearch = held.DefinitionResearch;
                latest.Protection = held.Protection;
                latest.Prices = held.Prices;
            }
            latest.Kept = C3EconomyParts.None;
            return latest;
        }

        public static C3LocalEconomyState Unmarshal(DynamicBuffer<C3NetworkByte> payload, C3WorldCatalogs catalogs) =>
            Unmarshal(new C3WireReader(payload), catalogs);

        public static C3LocalEconomyState Unmarshal(ReadOnlySpan<byte> payload, C3WorldCatalogs catalogs) =>
            Unmarshal(new C3WireReader(payload), catalogs);

        private static C3LocalEconomyState Unmarshal(C3WireReader reader, C3WorldCatalogs catalogs)
        {
            C3EconomyState state = C3EconomyState.Unmarshal(ref reader);
            reader.EnsureComplete();
            return Apply(state, catalogs);
        }

        // The economy a state describes, checked against the catalogs. The
        // parts an update keeps share the held state's tables: neither state
        // changes once decoded.
        public static C3LocalEconomyState Apply(in C3EconomyState state, C3WorldCatalogs catalogs,
            C3LocalEconomyState? held = null)
        {
            if (!state.Visible)
                return new C3LocalEconomyState { Tick = state.Tick, Visible = false, Player = { PlayerSlot = state.Slot } };
            C3EconomyParts kept = state.Kept;
            if (kept != C3EconomyParts.None &&
                (held == null || !held.Visible || held.Player.PlayerSlot != state.Slot))
                throw new C3WireFormatException("Economy update has no baseline.");
            var result = new C3LocalEconomyState(
                new C3PlayerEconomyState(held?.Player, (kept & C3EconomyParts.Counts) != 0,
                    (kept & C3EconomyParts.Research) != 0, (kept & C3EconomyParts.Definitions) != 0),
                (kept & C3EconomyParts.Hosts) != 0 ? held!.Hosts : new()) { Tick = state.Tick };
            result.Player.PlayerSlot = state.Slot;

            result.Player.AddFieldLife(state.FieldLifeBonusPercent);
            if (state.PopulationLimit > C3MatchRules.MaximumWorldObjects)
                throw new C3WireFormatException("Invalid population limit.");
            result.Player.SetMortarRule(state.Mortars);
            result.Player.SetPopulationLimit(state.PopulationLimit, (state.Flags & C3EconomyFlags.HousingUnlimited) != 0);
            result.Player.SetShortageState((state.Flags & C3EconomyFlags.Famine) != 0,
                (state.Flags & C3EconomyFlags.Rebellion) != 0);
            if ((state.Flags & C3EconomyFlags.Geology) != 0) result.Player.EnableGeology();
            if (state.Counts.Length > catalogs.NationUnits.Count)
                throw new C3WireFormatException("Economy collection exceeds catalog capacity.");
            foreach (C3EconomyObjectCount row in state.Counts)
            {
                var id = C3CatalogWire.Object(catalogs, row.Definition);
                if (row.All <= 0 || row.All > C3MatchRules.MaximumWorldObjects - result.Player.TotalObjects ||
                    row.Completed > row.All || result.Player.Count(id).All != 0)
                    throw new C3WireFormatException("Invalid economy object counts.");
                catalogs.NationUnits.TryGet(id, out var definition);
                result.Player.ChangeCounts(definition!, row.All, row.Completed);
            }

            if (result.Player.TotalObjects > C3MatchRules.MaximumWorldObjects)
                throw new C3WireFormatException("Economy object total exceeds the world limit.");
            if (state.Research.Length > catalogs.Research.Count || state.DisabledResearch.Length > catalogs.Research.Count)
                throw new C3WireFormatException("Economy collection exceeds catalog capacity.");
            // The new state's own tables find duplicates: a client applies
            // every economy update, so no set of its own per table.
            foreach (C3EconomyResearchStatus row in state.Research)
            {
                var id = Research(catalogs, row.Research);
                if (row.Host != 0 && row.Availability != C3ResearchAvailability.Available ||
                    !result.Player.TryAddResearch(id, new C3PlayerResearchStatus(row.Availability, row.Host),
                        state.Research.Length))
                    throw new C3WireFormatException("Invalid research status.");
            }

            foreach (C3ResearchIndex index in state.DisabledResearch)
            {
                if (!result.Player.DisableResearch(Research(catalogs, index)))
                    throw new C3WireFormatException("Duplicate disabled research.");
            }

            if (state.EnabledObjects.Length > catalogs.NationUnits.Count ||
                state.DisabledObjects.Length > catalogs.NationUnits.Count ||
                state.UnitLimits.Length > catalogs.NationUnits.Count ||
                state.HealthModifiers.Length > catalogs.NationUnits.Count)
                throw new C3WireFormatException("Economy collection exceeds catalog capacity.");
            foreach (C3NationUnitIndex index in state.EnabledObjects)
            {
                if (!result.Player.EnableObject(C3CatalogWire.Object(catalogs, index)))
                    throw new C3WireFormatException("Duplicate enabled object.");
            }

            foreach (C3NationUnitIndex index in state.DisabledObjects)
            {
                if (!result.Player.DisableObject(C3CatalogWire.Object(catalogs, index)))
                    throw new C3WireFormatException("Duplicate disabled object.");
            }

            HashSet<C3NationUnitId> limited = new();
            foreach (C3EconomyUnitLimit row in state.UnitLimits)
            {
                var id = C3CatalogWire.Object(catalogs, row.Definition);
                if (!limited.Add(id) || row.Count is < 0 or > C3MatchRules.MaximumWorldObjects)
                    throw new C3WireFormatException("Invalid unit limit.");
                result.Player.SetUnitLimit(id, row.Count);
            }

            HashSet<(string Country, C3ResourceKind Kind)> efficiencies = new();
            foreach (C3EconomyEfficiency row in state.Efficiencies)
            {
                if (!row.Country.IsResolved) throw new C3WireFormatException("The country identity is unknown.");
                string country = catalogs.Match.Country(row.Country.Position);
                if (!efficiencies.Add((country, row.Kind)))
                    throw new C3WireFormatException("Invalid resource efficiency.");
                result.Player.AddResourceEfficiency(country, row.Kind,
                    row.Percent - catalogs.Research.ResearchEfficiencyDefaultPercent,
                    catalogs.Research.ResearchEfficiencyDefaultPercent);
            }

            HashSet<C3NationUnitId> modifiedDefinitions = new();
            foreach (C3EconomyHealthModifier row in state.HealthModifiers)
            {
                var id = C3CatalogWire.Object(catalogs, row.Definition);
                // A mission script's shield bonus runs far past research's.
                if (!modifiedDefinitions.Add(id) || row.MaximumHitPoints < 0 ||
                    row.Shield is < -MaximumShieldModifier or > MaximumShieldModifier)
                {
                    throw new C3WireFormatException("Invalid health modifier.");
                }

                result.Player.SetHealthModifier(id, new C3ResearchHealthModifier(row.MaximumHitPoints, row.Shield));
            }

            foreach (C3EconomyResearchHost row in state.Hosts)
            {
                if (row.Host == 0) throw new C3WireFormatException("Invalid research host.");
                var host = new C3ResearchHostState
                {
                    IndividualLevel = row.Level, AttackRatePercent = row.AttackRatePercent, AddedTransport = row.AddedTransport
                };
                if (row.Research.IsResolved)
                {
                    if (row.Research.Value > catalogs.Match.ResearchCount)
                        throw new C3WireFormatException("The research identity is unknown.");
                    host.Research = row.Research;
                    host.StartedTick = row.StartedTick;
                    host.FinishTick = row.FinishTick;
                    host.PaidByPlayerSlot = result.Player.PlayerSlot;
                    if (host.FinishTick <= host.StartedTick) throw new C3WireFormatException("Invalid research duration.");
                }

                if (!result.Hosts.TryAdd(row.Host, host)) throw new C3WireFormatException("Duplicate research host.");
            }

            if (state.DefinitionResearch.Length > catalogs.NationUnits.Count)
                throw new C3WireFormatException("Economy collection exceeds catalog capacity.");
            Dictionary<C3NationUnitId, C3DefinitionResearch> definitions = new();
            foreach (C3EconomyDefinitionResearch row in state.DefinitionResearch)
            {
                C3DefinitionResearch stats = C3DefinitionResearch.None;
                stats.Weapon0 = Weapon(row.Weapon0);
                stats.Weapon1 = Weapon(row.Weapon1);
                stats.Weapon2 = Weapon(row.Weapon2);
                stats.Weapon3 = Weapon(row.Weapon3);
                stats.BuildTimeFactor = Factor(row.BuildTimeFactor);
                stats.SpeedFactor = Factor(row.SpeedFactor);
                stats.FishingFactor = Factor(row.FishingFactor);
                if (!definitions.TryAdd(C3CatalogWire.Object(catalogs, row.Definition), stats))
                    throw new C3WireFormatException("Duplicate definition research.");
            }

            foreach (C3EconomyDefinitionProtection row in state.Protection)
            {
                C3NationUnitId id = C3CatalogWire.Object(catalogs, row.Definition);
                if (!definitions.TryGetValue(id, out C3DefinitionResearch stats) ||
                    (int)row.Kind >= C3WeaponKinds.Count || row.Value == 0)
                    throw new C3WireFormatException("Invalid research protection.");
                while (stats.Protection.Length < C3WeaponKinds.Count) stats.Protection.Add(0);
                if (stats.Protection[(int)row.Kind] != 0) throw new C3WireFormatException("Duplicate research protection.");
                stats.Protection[(int)row.Kind] = row.Value;
                definitions[id] = stats;
            }

            foreach (C3EconomyDefinitionPrice row in state.Prices)
            {
                C3NationUnitId id = C3CatalogWire.Object(catalogs, row.Definition);
                if (!definitions.TryGetValue(id, out C3DefinitionResearch stats) ||
                    (int)row.Kind != stats.Price.Length || row.Kind > C3ResourceKind.Coal || row.Value < 0)
                    throw new C3WireFormatException("Invalid research price.");
                stats.Price.Add(row.Value);
                definitions[id] = stats;
            }

            foreach (var row in definitions)
            {
                if (row.Value.Price.Length != 0 && row.Value.Price.Length != (int)C3ResourceKind.Coal + 1)
                    throw new C3WireFormatException("Invalid research price.");
                result.Player.SetDefinitionResearch(row.Key, row.Value);
            }

            return result;
        }

        // A research's match catalog index: one the catalog lacks fails.
        private static C3ResearchIndex ResearchIndex(C3WorldCatalogs catalogs, in C3ResearchId id) =>
            C3ResearchIndex.FromPosition(catalogs.Match.ResearchIndex(id));

        private static C3ResearchId Research(C3WorldCatalogs catalogs, C3ResearchIndex index) =>
            index.IsResolved
                ? catalogs.Match.Research(index.Position)
                : throw new C3WireFormatException("The research identity is unknown.");

        private static float Factor(float value) =>
            float.IsFinite(value) && value > 0 ? value : throw new C3WireFormatException("Invalid research factor.");

        private static C3WeaponResearch Weapon(C3WeaponResearch weapon)
        {
            Factor(weapon.PauseFactor);
            Factor(weapon.RangeFactor);
            Factor(weapon.DispersionFactor);
            return weapon;
        }
    }

    // A player's resources as a ResourceState packet carries them;
    // generated codec (C3WireTypes).
    internal partial struct C3ResourceState
    {
        public uint Slot;
        public ulong Tick;
        public uint Revision;
        public int Food;
        public int Wood;
        public int Stone;
        public int Gold;
        public int Iron;
        public int Coal;

        partial void Unmarshalled()
        {
            if (Slot == 0 || Food < 0 || Wood < 0 || Stone < 0 || Gold < 0 || Iron < 0 || Coal < 0)
                throw new C3WireFormatException("The player resource state is invalid.");
        }
    }

    internal static class C3ResourceStateCodec
    {
        public static void Marshal(C3PlayerResourceLedger ledger, ulong serverTick, ref C3WireWriter writer) =>
            new C3ResourceState
            {
                Slot = ledger.PlayerSlot, Tick = serverTick, Revision = ledger.Revision, Food = ledger.Food,
                Wood = ledger.Wood, Stone = ledger.Stone, Gold = ledger.Gold, Iron = ledger.Iron, Coal = ledger.Coal
            }.Marshal(ref writer);

        public static C3LocalPlayerResourceState Unmarshal(DynamicBuffer<C3NetworkByte> payload)
        {
            C3WireReader reader = new(payload);
            C3ResourceState state = C3ResourceState.Unmarshal(ref reader);
            reader.EnsureComplete();
            return new C3LocalPlayerResourceState
            {
                PlayerSlot = state.Slot, ServerTick = state.Tick, Revision = state.Revision, Food = state.Food,
                Wood = state.Wood, Stone = state.Stone, Gold = state.Gold, Iron = state.Iron, Coal = state.Coal
            };
        }
    }

    // Every player's public score as a PlayerScores packet carries them;
    // generated codec (C3WireTypes).
    internal partial struct C3PlayerScoresState
    {
        public ulong Tick;
        [C3WireRows((int)C3ControlSet.MaximumSlot)] public C3PlayerScoreRow[] Scores;

        public static C3PlayerScores Read(ref C3WireReader reader)
        {
            C3PlayerScoresState state = Unmarshal(ref reader);
            reader.EnsureComplete();
            return C3PlayerScores.Of(state.Tick, state.Scores.Select(row => (row.Slot, row.Score)));
        }
    }

    internal struct C3PlayerScoreRow
    {
        public uint Slot;
        public int Score;
    }

    // The market's exchange table as a MarketRates packet carries it, at full
    // precision so the replica's quote preview equals the authority's;
    // generated codec (C3WireTypes).
    internal partial struct C3MarketRatesState
    {
        public ulong Tick;
        [C3WireRows(C3MarketRates.ResourceCount)] public C3MarketRate[] Rates;

        public static C3MarketRatesState Of(in C3MarketRates rates, ulong tick)
        {
            C3MarketRatesState state = new() { Tick = tick, Rates = new C3MarketRate[C3MarketRates.ResourceCount] };
            for (int kind = 0; kind < state.Rates.Length; kind++)
            {
                state.Rates[kind] = new C3MarketRate
                {
                    Kind = (C3ResourceKind)kind, Buy = (ulong)BitConverter.DoubleToInt64Bits(rates.Buy[kind]),
                    Sell = (ulong)BitConverter.DoubleToInt64Bits(rates.Sell[kind])
                };
            }

            return state;
        }

        public readonly C3MarketRates Value()
        {
            if (Rates.Length != C3MarketRates.ResourceCount) throw new C3WireFormatException("Invalid market rates.");
            C3MarketRates rates = default;
            for (int kind = 0; kind < Rates.Length; kind++)
            {
                double buy = BitConverter.Int64BitsToDouble((long)Rates[kind].Buy);
                double sell = BitConverter.Int64BitsToDouble((long)Rates[kind].Sell);
                if ((int)Rates[kind].Kind != kind || !double.IsFinite(buy) || !double.IsFinite(sell) || buy <= 0 ||
                    sell <= 0)
                    throw new C3WireFormatException("Invalid market rates.");
                rates.Buy.Add(buy);
                rates.Sell.Add(sell);
            }

            return rates;
        }
    }

    // A resource's costs as their doubles' bits: the wire has no doubles.
    internal struct C3MarketRate
    {
        public C3ResourceKind Kind;
        public ulong Buy;
        public ulong Sell;
    }
}
