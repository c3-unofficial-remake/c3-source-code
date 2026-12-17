// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using Unity.Collections;

namespace C3World
{
    // One resource's gathering: the hits a load takes, what it delivers,
    // the workers extracting it at once and how near they stand.
    // Targeters: the workers heading for one resource at once.
    public readonly struct C3GatheringRule
    {
        public C3GatheringRule(int hits, int portion, int workers, float workRadius, int targeters)
        {
            Hits = hits;
            Portion = portion;
            Workers = workers;
            WorkRadius = workRadius;
            Targeters = targeters;
        }

        public readonly int Hits;
        public readonly int Portion;
        public readonly int Workers;
        public readonly float WorkRadius;
        public readonly int Targeters;
    }

    // One band of a resource's initial amount: a roll above Above (any
    // roll where null; the first band that takes it wins) gives
    // floor(Base * (1 + u * Spread) + roll * (PerRoll + u * PerRollSpread)),
    // u a second uniform draw.
    public readonly struct C3AmountBand
    {
        public C3AmountBand(float? above, float @base, float spread, float perRoll, float perRollSpread)
        {
            Above = above;
            Base = @base;
            Spread = spread;
            PerRoll = perRoll;
            PerRollSpread = perRollSpread;
        }

        public readonly float? Above;
        public readonly float Base;
        public readonly float Spread;
        public readonly float PerRoll;
        public readonly float PerRollSpread;
    }

    public struct C3GatheringRules
    {
        public C3GatheringRule Food;
        public C3GatheringRule Wood;
        public C3GatheringRule Stone;
        // The workers a resource takes, and heads for, when a worker names
        // no kind.
        public int OtherWorkers;
        public int OtherTargeters;
        // A felled tree's stump by a roll of 0..99: the first whose percent
        // the roll reaches (C3Scenery.Stumps, on the object and construction catalogs).
        public FixedList32Bytes<byte> StumpNumbers;
        public FixedList32Bytes<byte> StumpPercents;

        public readonly byte Stump(uint roll)
        {
            for (int index = 0; index < StumpNumbers.Length; index++)
                if (roll >= StumpPercents[index]) return StumpNumbers[index];
            return 0;
        }

        public readonly C3GatheringRule Of(C3ResourceKind kind) => kind switch
        {
            C3ResourceKind.Food => Food,
            C3ResourceKind.Wood => Wood,
            C3ResourceKind.Stone => Stone,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    // How a mill sows: its rows of fields each way, a step apart on its
    // grid, each field standing at Yaw degrees (the game's axes) before
    // the mill's turn, and the seconds of a field's growth stages.
    public readonly struct C3SowingRule
    {
        public C3SowingRule(int rows, float spacing, float yaw, float stageSeconds, float regrowSeconds)
        {
            Rows = rows;
            Spacing = spacing;
            Yaw = yaw;
            StageSeconds = stageSeconds;
            RegrowSeconds = regrowSeconds;
        }

        public readonly int Rows;
        public readonly float Spacing;
        public readonly float Yaw;
        public readonly float StageSeconds;
        // Seconds a reaped field rests before it bears again.
        public readonly float RegrowSeconds;
    }

    // The match-wide values of the gameplay data's rules;
    // the hit rules ride on the definitions' catalog (C3NationUnitCatalog.Hits).
    public sealed class C3RuleCatalog
    {
        public C3GatheringRules Gathering { get; internal set; }
        // What a gathered resource starts with, by kind; a kind it lacks
        // starts empty.
        public IReadOnlyDictionary<C3ResourceKind, IReadOnlyList<C3AmountBand>> InitialAmounts { get; internal set; } =
            new Dictionary<C3ResourceKind, IReadOnlyList<C3AmountBand>>();

        public IReadOnlyList<C3AmountBand> InitialAmount(C3ResourceKind kind) =>
            InitialAmounts.TryGetValue(kind, out IReadOnlyList<C3AmountBand> bands) ? bands : Array.Empty<C3AmountBand>();
        public int FoodPerUnit { get; internal set; }
        public int FieldHitPoints { get; internal set; }
        public C3SowingRule Sowing { get; internal set; }
        public float CaptureRadius { get; internal set; }
        public float ProtectionRadius { get; internal set; }
        public float BlockShotRadius { get; internal set; }
        // The least captors that overwhelm one, two, ... protectors.
        public IReadOnlyList<int> OverwhelmingCaptors { get; internal set; } = Array.Empty<int>();
        // The chance a captured building, or a unit by usage, changes sides
        // rather than dies; a usage it does not list always changes sides.
        public float BuildingCaptureKeepChance { get; internal set; }
        public IReadOnlyDictionary<C3ObjectUsage, float> CaptureKeepChances { get; internal set; } =
            new Dictionary<C3ObjectUsage, float>();
        public int ExpensiveCannonsFactor { get; internal set; }
        public int ExpensiveMercenariesFactor { get; internal set; }
        public double MercenaryPriceCap { get; internal set; }
        public double PriceCap { get; internal set; }
        public float ProgressPerConstructHit { get; internal set; }
        public float ConstructHitBuildTime { get; internal set; }
        public int RepairHitPoints { get; internal set; }
        public float SquadHoldSeconds { get; internal set; }
        public float SquadDismissShare { get; internal set; }
        public C3BridgeRules Bridge
        {
            get => bridge ?? throw new InvalidOperationException("These catalogs hold no gameplay data's bridge.");
            internal set => bridge = value;
        }
        // The bridge's walkway; none in catalogs that hold no gameplay data.
        public C3BridgeWalkway BridgeWalkway => bridge?.Walkway ?? default;
        // Whether an object is a bridge piece; none is in catalogs that hold
        // no gameplay data.
        public bool IsBridgePiece(string sid) => bridge?.IsPiece(sid) == true;
        private C3BridgeRules? bridge;
        public C3BalloonLaunchRule Balloon { get; internal set; }
        // The super-mortar's weapon by the mortars rule's value; none for
        // the default.
        public IReadOnlyDictionary<C3MortarRule, C3MortarWeapon> Mortars { get; internal set; } =
            new Dictionary<C3MortarRule, C3MortarWeapon>();
        // The famine and mutiny odds by the shortages rule; every value has them.
        public IReadOnlyDictionary<C3ShortagesRule, C3ShortageOdds> ShortageOdds { get; internal set; } =
            new Dictionary<C3ShortagesRule, C3ShortageOdds>();
        public C3FriendlyFireRule FriendlyFire { get; internal set; } = new(1, Array.Empty<C3CanisterSample>(),
            new Dictionary<C3ObjectUsage, int[]>(), 0, new Dictionary<C3ObjectUsage, float>());
        // How the selection panel shows the data's kinds; set by the builder.
        public C3InterfaceLooks Interface { get; internal set; } = new();
        // How far an officer recruits free troops.
        public float OfficerSearchRadius { get; internal set; }
        // The melee reach (C3CombatRules, for what draws it).
        public float MeleeAttackRadius { get; internal set; }
        // A ferry's ladder opening, how often a ship looks for the shore, a
        // ship under construction's roll in degrees, the player existence
        // check, and how far a fishing boat roams and how near its port it
        // unloads.
        public float TransportOpenSeconds { get; internal set; }
        public float ShipAshoreCheckSeconds { get; internal set; }
        public float ShipConstructionRoll { get; internal set; }
        public float PlayerCheckSeconds { get; internal set; }
        public float FishingRoamRadius { get; internal set; }
        public float FishingUnloadDistance { get; internal set; }
        // An infinite order whose unit costs food waits while its owner
        // holds less food than this.
        public int InfiniteOrderFoodReserve { get; internal set; }
        // The AI role every market member has.
        public int MarketAiRole { get; internal set; }
        // Mines' raw income per authored frame over this is a second's.
        public int ResourceIncomeDivisor { get; internal set; }
        // Under this much food or gold a player hears it runs low.
        public int LowResourceNotice { get; internal set; }
        // How long a unit that could not pay for a shot waits to try again.
        public float UnpaidShotWaitSeconds { get; internal set; }
        // The formation limits a move on land or water sets.
        public C3FormationBrush LandMoveBrush { get; internal set; }
        public C3FormationBrush WaterMoveBrush { get; internal set; }
        // How near a broken wall piece takes the others down, and how near
        // a gate's centre no other wall may stand.
        public float WallBreachRadius { get; internal set; }
        public float GateNeighborRadius { get; internal set; }
        // The nation the mercenary player is of.
        public string MercenaryNation { get; internal set; } = "";
        // A definition's fog sight radius: floor(base + per level * vision).
        public float VisionBase { get; internal set; }
        public float VisionPerLevel { get; internal set; }
        // A land unit's collision radius, which a ship's inertia scales.
        public float UnitCollisionRadius { get; internal set; }
    }

    public readonly struct C3CanisterSample
    {
        public C3CanisterSample(float radius, float distance, int weight)
        {
            Radius = radius;
            Distance = distance;
            Weight = weight;
        }

        public readonly float Radius;
        public readonly float Distance;
        public readonly int Weight;
    }

    // A canister or cannonball shot goes while the enemies it would hit
    // number at least EnemyShare times its friends.
    public sealed class C3FriendlyFireRule
    {
        internal C3FriendlyFireRule(int enemyShare, IReadOnlyList<C3CanisterSample> canisterSamples,
            IReadOnlyDictionary<C3ObjectUsage, int[]> canisterWeights, float explosionMargin,
            IReadOnlyDictionary<C3ObjectUsage, float> explosionMargins)
        {
            EnemyShare = enemyShare;
            CanisterSamples = canisterSamples;
            this.canisterWeights = canisterWeights;
            this.explosionMargin = explosionMargin;
            this.explosionMargins = explosionMargins;
        }

        private readonly IReadOnlyDictionary<C3ObjectUsage, int[]> canisterWeights;
        private readonly float explosionMargin;
        private readonly IReadOnlyDictionary<C3ObjectUsage, float> explosionMargins;

        public int EnemyShare { get; }
        public IReadOnlyList<C3CanisterSample> CanisterSamples { get; }

        public int CanisterWeight(C3ObjectUsage usage, int sample) =>
            canisterWeights.TryGetValue(usage, out int[] weights) ? weights[sample] : CanisterSamples[sample].Weight;

        public float ExplosionMargin(C3ObjectUsage usage) =>
            explosionMargins.TryGetValue(usage, out float margin) ? margin : explosionMargin;
    }

    // The balloon an academy launches and where (rules.balloon).
    public readonly struct C3BalloonLaunchRule
    {
        public C3BalloonLaunchRule(string content, float ringStep, float angleStep, int driftAfter, int tries,
            float giveUpAngle, float probeSize)
        {
            Content = content;
            RingStep = ringStep;
            AngleStep = angleStep;
            DriftAfter = driftAfter;
            Tries = tries;
            GiveUpAngle = giveUpAngle;
            ProbeSize = probeSize;
        }

        // The balloon's content key.
        public readonly string Content;
        public readonly float RingStep;
        public readonly float AngleStep;
        public readonly int DriftAfter;
        public readonly int Tries;
        public readonly float GiveUpAngle;
        public readonly float ProbeSize;
    }

    // What a mortars rule makes of the super-mortar's first weapon.
    public sealed class C3MortarWeapon
    {
        internal C3MortarWeapon(int damage, float pauseFrames, float dispersion, IReadOnlyList<C3WeaponResourceCost> costs)
        {
            Damage = damage;
            PauseFrames = pauseFrames;
            Dispersion = dispersion;
            Costs = costs;
        }

        public int Damage { get; }
        public float PauseFrames { get; }
        public float Dispersion { get; }
        public IReadOnlyList<C3WeaponResourceCost> Costs { get; }
    }

    // How the selection panel shows the data's kinds (the gameplay data's
    // interface).
    public sealed class C3InterfaceLooks
    {
        // A weapon kind's damage icon and hint, by kind.
        public IReadOnlyDictionary<C3WeaponKind, (string Icon, string Hint)> Damage { get; internal set; } =
            new Dictionary<C3WeaponKind, (string, string)>();
        // The kinds the panel shows protection against, in its order, each
        // with its icon and hint.
        public IReadOnlyList<(C3WeaponKind Kind, string Icon, string Hint)> Protection { get; internal set; } =
            Array.Empty<(C3WeaponKind, string, string)>();
        // The text key of a depot's limit of each artillery type, by type.
        public IReadOnlyList<string> ArtilleryLimits { get; internal set; } = Array.Empty<string>();
        public IReadOnlyCollection<C3ObjectUsage> HorseUsages { get; internal set; } = Array.Empty<C3ObjectUsage>();
        // A squad's formation buttons by the kind of formation.
        public IReadOnlyList<C3FormationButtonsView> FormationButtons { get; internal set; } =
            Array.Empty<C3FormationButtonsView>();

        // The resources in the resource panel's order; with no data, in the
        // engine's order with nothing but their names.
        public IReadOnlyList<C3ResourceView> Resources { get; internal set; } = DefaultResources;

        public string? ArtilleryLimit(int type) => type >= 0 && type < ArtilleryLimits.Count ? ArtilleryLimits[type] : null;

        public C3ResourceView Resource(C3ResourceKind kind)
        {
            foreach (C3ResourceView view in Resources)
                if (view.Resource == kind) return view;
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The interface shows no such resource.");
        }

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly IReadOnlyList<C3ResourceView> DefaultResources = Array.AsReadOnly(
            ((C3ResourceKind[])Enum.GetValues(typeof(C3ResourceKind))).Select(kind =>
            {
                string name = kind.ToString().ToLowerInvariant();
                return new C3ResourceView(kind, name, kind.ToString(), string.Empty, string.Empty, string.Empty, null);
            }).ToArray());
    }

    public sealed class C3ResourceView
    {
        public C3ResourceView(C3ResourceKind resource, string name, string label, string icon, string marker, string hint,
            string? hintMore)
        {
            Resource = resource;
            Name = name;
            Label = label;
            Icon = icon;
            Marker = marker;
            Hint = hint;
            HintMore = hintMore;
        }

        public C3ResourceKind Resource { get; }
        // Its word: the panels' style and element names.
        public string Name { get; }
        public string Label { get; }
        // Hud material URIs.
        public string Icon { get; }
        public string Marker { get; }
        public string Hint { get; }
        public string? HintMore { get; }
    }

    public readonly struct C3FormationButtonView
    {
        public C3FormationButtonView(int row, string title, string icon)
        {
            Row = row;
            Title = title;
            Icon = icon;
        }

        public readonly int Row;
        public readonly string Title;
        public readonly string Icon;
    }

    public readonly struct C3FormationButtonsView
    {
        public C3FormationButtonsView(string hotkey, C3FormationButtonView foot, C3FormationButtonView horse)
        {
            Hotkey = hotkey;
            Foot = foot;
            Horse = horse;
        }

        public readonly string Hotkey;
        public readonly C3FormationButtonView Foot;
        public readonly C3FormationButtonView Horse;
    }
}
