// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    [Flags]
    public enum C3GameplayCapabilityFlags : ushort
    {
        None = 0,
        Movement = 1 << 0,
        FastUnit = 1 << 1,
        Building = 1 << 2,
        Wall = 1 << 3,
        Gate = 1 << 4,
        Artillery = 1 << 5,
        // The original's bartprepare (artillery and towers): may fire at a point.
        GroundFire = 1 << 6,
        Market = 1 << 7
    }

    public static class C3Patrol
    {
        public static bool Allowed(ref C3GameplayDefinitionBlob definition) =>
            definition.MovementClassification == C3GameplayMovementClassification.Mover &&
            definition.Usage != C3ObjectUsage.Transport;
    }

    public static class C3Guard
    {
        // Built non-building, non-capturable mobile units may guard, and a
        // player guard order assigns at most two nearest units.
        public const int MaximumOrderCount = 2;

        public static bool Allowed(ref C3GameplayDefinitionBlob definition) =>
            definition.MovementClassification == C3GameplayMovementClassification.Mover &&
            (definition.Capabilities & C3GameplayCapabilityFlags.Building) == 0 &&
            definition.Capture == 0;
    }

    public static class C3GroundFire
    {
        // The original gives a player's attack-point order only to bartprepare
        // units, and a point can only be hit by a projectile.
        public static bool Allowed(ref C3GameplayDefinitionBlob definition)
        {
            if ((definition.Capabilities & C3GameplayCapabilityFlags.GroundFire) == 0) return false;
            return (definition.WeaponCount > 0 && definition.Weapon0.ProjectileRootIndex >= 0) ||
                (definition.WeaponCount > 1 && definition.Weapon1.ProjectileRootIndex >= 0) ||
                (definition.WeaponCount > 2 && definition.Weapon2.ProjectileRootIndex >= 0) ||
                (definition.WeaponCount > 3 && definition.Weapon3.ProjectileRootIndex >= 0);
        }
    }

    public struct C3NationUnitIndex : IComponentData
    {
        public uint Value;

        public bool IsResolved => Value != 0;

        public int BlobArrayIndex => checked((int)Value);

        // An index never equals an id: object.Equals would take one and say no.
        [Obsolete("Compare a definition index with an index; resolve the id through the match catalog.", true)]
        public bool Equals(C3NationUnitId other) => false;

        internal static C3NationUnitIndex FromCatalogOffset(int offset)
        {
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            return new C3NationUnitIndex
            {
                Value = checked((uint)offset + 1)
            };
        }
    }

    // A research's number in the match catalog (C3MatchCatalog), plus one:
    // 0 names none.
    public struct C3ResearchIndex : IEquatable<C3ResearchIndex>
    {
        public uint Value;

        public bool IsResolved => Value != 0;

        public static C3ResearchIndex FromPosition(uint position) => new() { Value = checked(position + 1) };

        public uint Position => Value - 1;

        public bool Equals(C3ResearchIndex other) => Value == other.Value;

        // An index never equals an id: object.Equals would take one and say no.
        [Obsolete("Compare a research index with an index; resolve the id through the match catalog.", true)]
        public bool Equals(C3ResearchId other) => false;
        public override bool Equals(object? obj) => obj is C3ResearchIndex other && Equals(other);
        public override int GetHashCode() => (int)Value;
    }

    // A country's number in the match catalog, plus one: 0 names none.
    public struct C3NationIndex : IEquatable<C3NationIndex>
    {
        public uint Value;

        public bool IsResolved => Value != 0;

        public static C3NationIndex FromPosition(uint position) => new() { Value = checked(position + 1) };

        public uint Position => Value - 1;

        public bool Equals(C3NationIndex other) => Value == other.Value;
        public override bool Equals(object? obj) => obj is C3NationIndex other && Equals(other);
        public override int GetHashCode() => (int)Value;
    }

    public struct C3CombatMeshGridBlob
    {
        public const float CellSize = 1f;
        public int2 Dimensions;
        public BlobArray<int2> Cells;
        public BlobArray<int> Triangles;
    }

    public struct C3CombatGeometryBlob
    {
        public float3 Minimum;
        public float3 Maximum;
        public float3 HitMinimum;
        public float3 HitMaximum;
        public BlobArray<float3> Triangles;
        public C3CombatMeshGridBlob Grid;
    }

    public struct C3BuilderPointsBlob
    {
        public BlobArray<float2> Points;
    }

    public struct C3GameplayDefinitionBlob
    {
        public FixedString128Bytes ObjectSid;
        public C3GameplayCapabilityFlags Capabilities;
        public C3GameplayMovementClassification MovementClassification;
        public byte Capture;
        public byte CanCapture;
        public byte Protector;
        public byte SlowDeath;
        public byte RequiresGoldToAttack;
        public byte CheckBuildingTargetLineOfFire;
        public C3ObjectUsage Usage;
        public int MaxHitPoints;
        public int Score;
        public int Shield;
        public float WalkAnimationRate;
        public float FormationRadiusTiles;
        public C3ObjectMedium Medium;
        public int MaterialMask;
        public int KillMask;
        public float SearchRadius;
        public float VisionRadius;
        public float BoundingRadius;
        // Distances to the positive X/Z sides, then to the negative sides.
        public float4 ContactBounds;
        public float ExplosionRadius;
        public C3ExplosionMedium ExplosionMedium;
        public float3 AimBoundsMinimum;
        public float3 AimBoundsMaximum;
        public float3 HitBoundsMinimum;
        public float3 HitBoundsMaximum;
        public C3ShotObstacleBounds ShotObstacleBounds;
        public BlobArray<float3> HitTriangles;
        public C3CombatMeshGridBlob HitTriangleGrid;
        public BlobArray<C3CombatGeometryBlob> WallGeometry;
        // Relative to the centre, before any turn (C3GameplayDefinition).
        public BlobArray<float2> AuthoredBuilderPoints;
        // By wall sprite, like WallGeometry.
        public BlobArray<C3BuilderPointsBlob> WallBuilderPoints;
        public int DecisionIntervalMilliseconds;
        public C3CorpseProfile CorpseProfile;
        public C3ShotSides ShotSides;
        public float AimTurnRadiansPerSecond;
        // Indexed by C3WeaponKind; always C3WeaponKinds.Count long.
        public FixedList64Bytes<int> Protection;
        public BlobArray<C3ShotPointBlob> ShotPoints;
        // Empty for objects without an ACL.
        public C3AnimationCyclesBlob AnimationCycles;
        public byte WeaponCount;
        public C3WeaponMountBlob Weapon0;
        public C3WeaponMountBlob Weapon1;
        public C3WeaponMountBlob Weapon2;
        public C3WeaponMountBlob Weapon3;

        public bool IsHealer =>
            WeaponCount > 0 && Weapon0.Definition.Value.Kind == C3WeaponKind.Heal ||
            WeaponCount > 1 && Weapon1.Definition.Value.Kind == C3WeaponKind.Heal ||
            WeaponCount > 2 && Weapon2.Definition.Value.Kind == C3WeaponKind.Heal ||
            WeaponCount > 3 && Weapon3.Definition.Value.Kind == C3WeaponKind.Heal;
    }

    public struct C3WeaponDefinitionBlob
    {
        public C3WeaponKind Kind;
        public int Damage;
        public int RecoveryTicks;
        public int Volley;
        public float MinimumRange;
        public float MaximumRange;
        public float DetectMinimumRange;
        public float DetectMaximumRange;
        public float AddedRange;
        public float Dispersion;
    }

    public struct C3WeaponMountBlob
    {
        public BlobPtr<C3WeaponDefinitionBlob> Definition;
        public C3WeaponPropagation Propagation;
        public int ProjectileDamage;
        public byte ProjectileUsesOwnerDamage;
        public float ProjectileLifetimeSeconds;
        public int ProjectileRootIndex;
        public C3WeaponReleaseKind ReleaseKind;
        public int AnimationIntervalMilliseconds;
        public float ProjectileSpeed;
        public float Gravity;
        public float ProjectileLaunchAngle;
        public float ProjectileLaunchHeight;
        public float ProjectileCollisionRadius;
        public C3ProjectileCollisionPolicy ProjectileCollisionPolicy;
        public byte CheckFriendlyBuildings;
        public int AttackMask;
        public byte UsesCustomShotPoints;
        public byte SourceSlot;
        public int ChargeIntervalMilliseconds;
        public byte KeepsReadyStance;
    }

    public struct C3ShotPointBlob
    {
        // Unity axes, relative to the object turned to the original's facing -X
        // (Unity -X); C3CombatShotPoints turns it with the object.
        public float3 LocalPosition;
        public float MinimumAngle;
        public float MaximumAngle;
        public int WeaponSlot;
        public byte UsesCustomDirection;
    }

    public struct C3NationUnitCatalogBlob
    {
        public float MaximumExplosionRadius;
        public float MaximumHitRadius;
        public float MaximumShotObstacleRadius;
        public BlobArray<int> NationUnits;
        public BlobArray<C3GameplayDefinitionBlob> GameplayDefinitions;
        public BlobArray<C3WeaponDefinitionBlob> Weapons;

        public ref C3GameplayDefinitionBlob DefinitionAt(int countryUnitIndex) =>
            ref GameplayDefinitions[NationUnits[countryUnitIndex]];
        public BlobArray<C3ProjectileNodeBlob> Projectiles;
        public C3ExplosionParameters ExplosionParameters;
        public C3HitRules Hits;
        public C3CombatRules Combat;
        public C3DeathRules Death;
        public BlobArray<int> BuildingDeathNodes;
        public BlobArray<int> ShipDeathNodes;
    }

    public struct C3ProjectileChildrenBlob
    {
        public int Minimum;
        public int Maximum;
        public BlobArray<int> Nodes;
    }

    public struct C3ProjectileNodeBlob
    {
        public C3ProjectilePropagation Propagation;
        public int Damage;
        public byte UseOwnerDamage;
        public float Radius;
        public float Gravity;
        public float Speed;
        public float Angle;
        public float LifetimeSeconds;
        public byte CollisionDetection;
        public byte UseOwnerCustomPoints;
        public C3ProjectileChildrenBlob Children;
        public BlobArray<C3ProjectileChildrenBlob> CustomExplosions;
        public BlobArray<int> SyncNodes;
    }

    public struct C3NationUnitCatalogReference : IComponentData
    {
        public BlobAssetReference<C3NationUnitCatalogBlob> Blob;
    }
}
