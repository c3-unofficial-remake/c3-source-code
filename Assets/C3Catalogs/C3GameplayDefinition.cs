// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using C3World;

namespace C3Gameplay
{
    public readonly struct C3ShotObstacleBounds
    {
        public C3ShotObstacleBounds(Unity.Mathematics.float3 minimum, Unity.Mathematics.float3 maximum,
            bool transformed = false)
        {
            Minimum = minimum;
            Maximum = maximum;
            Transformed = transformed;
        }

        public Unity.Mathematics.float3 Minimum { get; }
        public Unity.Mathematics.float3 Maximum { get; }
        public bool Transformed { get; }
        public bool IsValid => Unity.Mathematics.math.all(Minimum < Maximum);
    }

    // The original's object usage ids. A test asserts every member equals
    // the exported object_usage domain.
    public enum C3ObjectUsage : byte
    {
        None = 0,
        Mill = 1,
        Farm = 2,
        Center = 3,
        Storage = 4,
        Tower = 5,
        Field = 6,
        Mine = 7,
        FastHorse = 8,
        Mortar = 9,
        Cannon = 10,
        Grenadier = 11,
        HardWall = 12,
        WeakWall = 13,
        Battleship = 14,
        Weak = 15,
        Fisher = 16,
        ArtilleryDepot = 17,
        SuperMortar = 18,
        Port = 19,
        LightInfantry = 20,
        Shooter = 21,
        HeavyHorse = 22,
        Peasant = 23,
        HorseShooter = 24,
        Frigate = 25,
        Galley = 26,
        Yacht = 27,
        Xebec = 28,
        Transport = 29,
        Archer = 30,
        MultiBarrelCannon = 31,
        DiplomaticCenter = 32
    }

    // The original's object medium ids, test-asserted against the exported
    // object_media domain.
    public enum C3ObjectMedium : byte
    {
        Land = 0,
        Water = 1,
        Air = 2
    }

    public enum C3GameplayMovementClassification : byte
    {
        Mover,
        Building,
        Wall,
        Gate,
        Field
    }

    public struct C3NationUnitId : IEquatable<C3NationUnitId>
    {
        private const string DefinitionKeyPrefix = "c3.country-unit:";

        public FixedString64Bytes NationSid;
        public FixedString128Bytes ObjectSid;

        public C3NationUnitId(string? nationSid, string? objectSid)
        {
            if (string.IsNullOrWhiteSpace(nationSid))
            {
                throw new ArgumentException(
                    "Gameplay definition country SID is empty",
                    nameof(nationSid));
            }

            if (string.IsNullOrWhiteSpace(objectSid))
            {
                throw new ArgumentException(
                    "Gameplay definition object SID is empty",
                    nameof(objectSid));
            }

            NationSid = new FixedString64Bytes(
                nationSid.Trim().ToLowerInvariant());
            ObjectSid = new FixedString128Bytes(
                objectSid.Trim().ToLowerInvariant());
        }

        public bool IsValid => NationSid.Length > 0 && ObjectSid.Length > 0;

        public static bool TryFromDefinitionKey(
            DefinitionKey key,
            out C3NationUnitId id)
        {
            id = default;
            if (!key.Value.StartsWith(
                    DefinitionKeyPrefix,
                    StringComparison.Ordinal))
            {
                return false;
            }

            ReadOnlySpan<char> value = key.Value.AsSpan(
                DefinitionKeyPrefix.Length);
            int separator = value.IndexOf('/');
            if (separator <= 0 || separator == value.Length - 1 ||
                value[(separator + 1)..].IndexOf('/') >= 0)
            {
                return false;
            }

            id = new C3NationUnitId(
                value[..separator].ToString(),
                value[(separator + 1)..].ToString());
            return true;
        }

        public bool Equals(C3NationUnitId other)
        {
            return NationSid.Equals(other.NationSid) &&
                ObjectSid.Equals(other.ObjectSid);
        }

        public override bool Equals(object? obj)
        {
            return obj is C3NationUnitId other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (NationSid.GetHashCode() * 397) ^
                    ObjectSid.GetHashCode();
            }
        }

        public override string ToString()
        {
            return $"{NationSid}/{ObjectSid}";
        }
    }

    // The order a transport lists what it carries, by type: the unit
    // panel's inside list and the world badge both sort with it, so they
    // match. Ordinal by country, then object.
    public sealed class C3PassengerOrder : IComparer<C3NationUnitId>
    {
        public int Compare(C3NationUnitId left, C3NationUnitId right)
        {
            int nation = left.NationSid.CompareTo(right.NationSid);
            return nation != 0 ? nation : left.ObjectSid.CompareTo(right.ObjectSid);
        }
    }

    public sealed class C3GameplayDefinition
    {
        internal C3GameplayDefinition(
            DefinitionKey key,
            string objectSid,
            C3GameplayMovementClassification movementClassification,
            bool movementEnabled,
            bool fastUnit,
            bool building,
            bool wall,
            bool gate,
            bool capture,
            bool canCapture,
            bool protector,
            bool slowDeath,
            bool canSetRally,
            bool artillery,
            bool artPrepare,
            bool requiresGoldToAttack,
            C3ObjectUsage usage,
            int aiForce,
            int maxHitPoints,
            int score,
            int shield,
            int farmCapacity,
            int artilleryIndex,
            int[] artilleryDeposits,
            float walkAnimationRate,
            float formationRadiusTiles,
            C3ObjectMedium medium,
            int materialMask,
            int killMask,
            float visionRadius,
            float boundingRadius,
            C3GameplayCombatDefinition combat,
            float buildTimeSeconds,
            C3ResourceCost[] costs,
            C3UnitMotionDefinition? unitMotion,
            C3UnitCollisionBody? unitCollision,
            C3GatheringDefinition? gathering,
            C3TransportDefinition? transport,
            C3FishingDefinition? fishing,
            C3CombatGeometry? combatGeometry = null,
            float explosionRadius = 0f,
            C3ExplosionMedium explosionMedium = C3ExplosionMedium.Default,
            C3ShotObstacleBounds shotObstacleBounds = default,
            C3AnimationCyclesDefinition? animationCycles = null)
        {
            Key = key;
            ObjectSid = objectSid;
            MovementClassification = movementClassification;
            MovementEnabled = movementEnabled;
            FastUnit = fastUnit;
            Building = building;
            Wall = wall;
            Gate = gate;
            Capture = capture;
            CanCapture = canCapture;
            Protector = protector;
            SlowDeath = slowDeath;
            CanSetRally = canSetRally;
            Artillery = artillery;
            ArtPrepare = artPrepare;
            RequiresGoldToAttack = requiresGoldToAttack;
            Usage = usage;
            AiForce = aiForce;
            MaxHitPoints = maxHitPoints;
            Score = score;
            Shield = shield;
            FarmCapacity = farmCapacity;
            ArtilleryIndex = artilleryIndex;
            ArtilleryDeposits = Array.AsReadOnly(
                artilleryDeposits ?? Array.Empty<int>());
            WalkAnimationRate = walkAnimationRate;
            FormationRadiusTiles = formationRadiusTiles;
            Medium = medium;
            MaterialMask = materialMask;
            KillMask = killMask;
            VisionRadius = visionRadius;
            BoundingRadius = boundingRadius;
            Combat = combat;
            BuildTimeSeconds = buildTimeSeconds;
            Costs = Array.AsReadOnly(costs ?? Array.Empty<C3ResourceCost>());
            UnitMotion = unitMotion;
            UnitCollision = unitCollision;
            Gathering = gathering;
            Transport = transport;
            Fishing = fishing;
            CombatGeometry = combatGeometry;
            ExplosionRadius = explosionRadius;
            ExplosionMedium = explosionMedium;
            ShotObstacleBounds = shotObstacleBounds;
            AnimationCycles = animationCycles;
        }

        public DefinitionKey Key { get; }
        public string ObjectSid { get; }
        public C3GameplayMovementClassification MovementClassification { get; }
        public bool MovementEnabled { get; }
        public bool FastUnit { get; }
        public bool Building { get; }
        public bool Wall { get; }
        public bool Gate { get; }
        public bool Capture { get; }
        public bool CanCapture { get; }
        public bool Protector { get; }
        public bool SlowDeath { get; }
        public bool CanSetRally { get; }
        public bool Artillery { get; }
        // The original's bartprepare: only these take a player's attack-point
        // order.
        public bool ArtPrepare { get; }
        public bool RequiresGoldToAttack { get; }
        public C3ObjectUsage Usage { get; }
        // The original AI's force estimate of one such unit.
        public int AiForce { get; }
        public int MaxHitPoints { get; }
        public int Score { get; }
        public int Shield { get; }
        public int FarmCapacity { get; }
        public int ArtilleryIndex { get; }
        public IReadOnlyList<int> ArtilleryDeposits { get; }
        public float WalkAnimationRate { get; }
        public float FormationRadiusTiles { get; }
        public C3ObjectMedium Medium { get; }
        public int MaterialMask { get; }
        public int KillMask { get; }
        // Fog of war sight radius in world units while alive and built.
        public float VisionRadius { get; }
        // Largest absolute component of a building's custom bounding AABB,
        // where its balloon's placement ring starts; 0 for non-buildings.
        public float BoundingRadius { get; }
        // Only the catalog blob reads it, and it drops it once built
        // (C3NationUnitCatalogBlobs).
        public C3CombatGeometry? CombatGeometry { get; private set; }

        internal void DropCombatGeometry() => CombatGeometry = null;
        public float ExplosionRadius { get; }
        public C3ExplosionMedium ExplosionMedium { get; }
        public C3ShotObstacleBounds ShotObstacleBounds { get; }
        public bool Market { get; internal set; }
        public bool CheckBuildingTargetLineOfFire { get; internal set; }
        public C3AnimationCyclesDefinition? AnimationCycles { get; }
        public C3GameplayCombatDefinition Combat { get; }
        public float BuildTimeSeconds { get; }
        public IReadOnlyList<C3ResourceCost> Costs { get; }
        public C3UnitMotionDefinition? UnitMotion { get; }
        public C3UnitCollisionBody? UnitCollision { get; }
        public C3GatheringDefinition? Gathering { get; }
        public C3TransportDefinition? Transport { get; }
        public C3FishingDefinition? Fishing { get; }
        // The resources carriers deliver to it; empty for what takes none.
        public IReadOnlyList<C3ResourceKind> Accepts { get; internal set; } = Array.Empty<C3ResourceKind>();
        internal float4 ContactBounds { get; set; }
        // A building's authored builder points, relative to its centre and
        // before any turn; empty where it has none (they are computed in the
        // match) and for what is no building or is a wall.
        public IReadOnlyList<float2> AuthoredBuilderPoints { get; internal set; } = Array.Empty<float2>();
        // A wall's builder points by the sprite of each piece; empty for
        // what is no wall.
        public IReadOnlyList<IReadOnlyList<float2>> WallBuilderPoints { get; internal set; } =
            Array.Empty<IReadOnlyList<float2>>();
        public bool CanSpawnUnit => MovementClassification ==
            C3GameplayMovementClassification.Mover && UnitMotion.HasValue &&
            UnitCollision.HasValue;
    }

    // A ferry: land units board it while it is moored and leave it one at a
    // time. They board and land at its last exit point, LandingDistance ahead
    // of it.
    public readonly struct C3TransportDefinition
    {
        public C3TransportDefinition(int capacity, float exitDelaySeconds, float landingDistance)
        {
            Capacity = capacity;
            ExitDelaySeconds = exitDelaySeconds;
            LandingDistance = landingDistance;
        }

        public int Capacity { get; }
        public float ExitDelaySeconds { get; }
        public float LandingDistance { get; }
    }

    // A fishing boat's food per second while sailing and its load per trip
    // before fishingperc research.
    public readonly struct C3FishingDefinition
    {
        public C3FishingDefinition(int foodPerSecond, int load)
        {
            FoodPerSecond = foodPerSecond;
            Load = load;
        }

        public int FoodPerSecond { get; }
        public int Load { get; }
    }

    public readonly struct C3GatheringDefinition
    {
        public C3GatheringDefinition(int decisionIntervalMilliseconds)
        {
            DecisionIntervalMilliseconds = decisionIntervalMilliseconds;
        }

        public int DecisionIntervalMilliseconds { get; }
    }
}
