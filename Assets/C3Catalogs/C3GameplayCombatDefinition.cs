// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;

namespace C3Gameplay
{
    // The original's weapon kind ids. A hit carries the attacking
    // weapon's kind and is reduced by the victim's protection in that same
    // slot.
    public enum C3WeaponKind : byte
    {
        None = 0,
        Pike = 1,
        Sword = 2,
        Bullet = 3,
        Canister = 4,
        Arrow = 5,
        FireArrow = 6,
        Cannonball = 7,
        MortarShell = 8,
        Heal = 9
    }

    public static class C3WeaponKinds
    {
        public const int Count = 10;

        public static bool IsMelee(C3WeaponKind kind) =>
            kind is C3WeaponKind.Pike or C3WeaponKind.Sword;

        public static bool IsArrow(C3WeaponKind kind) =>
            kind is C3WeaponKind.Arrow or C3WeaponKind.FireArrow;
    }

    public enum C3WeaponPropagation : byte
    {
        Immediate,
        Projectile
    }

    public enum C3WeaponReleaseKind : byte
    {
        AnimationCallback,
        StateTransition
    }

    public enum C3CorpseProfile : byte
    {
        NormalLand,
        Artillery,
        Ship,
        Building
    }

    public enum C3CombatSourceStatus : byte
    {
        NonCombat,
        RuntimeSupported
    }

    public readonly struct C3WeaponMountDefinition
    {
        internal C3WeaponMountDefinition(
            C3Weapon definition,
            C3WeaponKind kind,
            C3WeaponPropagation propagation,
            int damage,
            int projectileDamage,
            C3WeaponReleaseKind releaseKind,
            int recoveryTicks,
            int animationIntervalMilliseconds,
            float minimumRange,
            float maximumRange,
            float detectMinimumRange,
            float detectMaximumRange,
            float addedRange,
            float dispersion,
            float projectileSpeed,
            float gravity,
            float projectileLaunchAngle,
            float projectileLaunchHeight,
            float projectileCollisionRadius,
            C3ProjectileCollisionPolicy projectileCollisionPolicy,
            int attackMask,
            bool usesCustomShotPoints,
            int sourceSlot,
            bool projectileUsesOwnerDamage = false,
            float projectileLifetimeSeconds = -1,
            IReadOnlyList<C3ProjectileNodeDefinition>? projectileGraph = null,
            string shotEffect = "",
            bool keepsReadyStance = true,
            bool checkFriendlyBuildings = false,
            int chargeIntervalMilliseconds = 0)
        {
            Definition = definition;
            Kind = kind;
            Propagation = propagation;
            Damage = damage;
            ProjectileDamage = projectileDamage;
            ReleaseKind = releaseKind;
            RecoveryTicks = recoveryTicks;
            AnimationIntervalMilliseconds = animationIntervalMilliseconds;
            MinimumRange = minimumRange;
            MaximumRange = maximumRange;
            DetectMinimumRange = detectMinimumRange;
            DetectMaximumRange = detectMaximumRange;
            AddedRange = addedRange;
            Dispersion = dispersion;
            ProjectileSpeed = projectileSpeed;
            Gravity = gravity;
            ProjectileLaunchAngle = projectileLaunchAngle;
            ProjectileLaunchHeight = projectileLaunchHeight;
            ProjectileCollisionRadius = projectileCollisionRadius;
            ProjectileCollisionPolicy = projectileCollisionPolicy;
            AttackMask = attackMask;
            UsesCustomShotPoints = usesCustomShotPoints;
            SourceSlot = sourceSlot;
            ProjectileUsesOwnerDamage = projectileUsesOwnerDamage;
            ProjectileLifetimeSeconds = projectileLifetimeSeconds;
            ProjectileGraph = projectileGraph ?? Array.Empty<C3ProjectileNodeDefinition>();
            ShotEffect = shotEffect;
            KeepsReadyStance = keepsReadyStance;
            CheckFriendlyBuildings = checkFriendlyBuildings;
            ChargeIntervalMilliseconds = chargeIntervalMilliseconds;
        }

        public C3Weapon Definition { get; }
        public C3WeaponKind Kind { get; }
        public C3WeaponPropagation Propagation { get; }
        public int Damage { get; }
        public int ProjectileDamage { get; }
        public C3WeaponReleaseKind ReleaseKind { get; }
        public int RecoveryTicks { get; }
        public int AnimationIntervalMilliseconds { get; }
        public float MinimumRange { get; }
        public float MaximumRange { get; }
        public float DetectMinimumRange { get; }
        public float DetectMaximumRange { get; }
        public float AddedRange { get; }
        public float Dispersion { get; }
        public float ProjectileSpeed { get; }
        public float Gravity { get; }
        public float ProjectileLaunchAngle { get; }
        public float ProjectileLaunchHeight { get; }
        public float ProjectileCollisionRadius { get; }
        public C3ProjectileCollisionPolicy ProjectileCollisionPolicy { get; }
        public int AttackMask { get; }
        public bool UsesCustomShotPoints { get; }
        public int SourceSlot { get; }
        public bool ProjectileUsesOwnerDamage { get; }
        public float ProjectileLifetimeSeconds { get; }
        public IReadOnlyList<C3ProjectileNodeDefinition> ProjectileGraph { get; }
        // The owner's fx_shot, used by projectile nodes with use_owner_fx.
        public string ShotEffect { get; }
        // False when the attack cycle ends on a clip that maps to plain idle:
        // the weapon goes down (the same unprepare{slot}, infantry.acl: idle
        // from attack{slot}) unless the next attack follows at once.
        public bool KeepsReadyStance { get; }
        public bool CheckFriendlyBuildings { get; }
        // A frame of the walk the weapon's charge raises it in: the actor's
        // interval over the walkintervalfactor.
        public int ChargeIntervalMilliseconds { get; }
    }

    // The sides a ship turns to its target instead of its bow
    // (bshotleftflank, bshotrightflank, bshotback). bshotforward adds
    // nothing: the bow is the fallback.
    [Flags]
    public enum C3ShotSides : byte
    {
        None = 0,
        LeftFlank = 1 << 0,
        RightFlank = 1 << 1,
        Back = 1 << 2
    }

    public readonly struct C3ShotPointDefinition
    {
        internal C3ShotPointDefinition(
            float x,
            float y,
            float z,
            float minimumAngle,
            float maximumAngle,
            int weaponSlot,
            bool usesCustomDirection)
        {
            X = x;
            Y = y;
            Z = z;
            MinimumAngle = minimumAngle;
            MaximumAngle = maximumAngle;
            WeaponSlot = weaponSlot;
            UsesCustomDirection = usesCustomDirection;
        }

        public float X { get; }
        public float Y { get; }
        public float Z { get; }
        public float MinimumAngle { get; }
        public float MaximumAngle { get; }
        public int WeaponSlot { get; }
        public bool UsesCustomDirection { get; }
    }

    public sealed class C3GameplayCombatDefinition
    {
        internal C3GameplayCombatDefinition(
            C3CombatSourceStatus sourceStatus,
            C3WeaponMountDefinition[] weapons,
            C3ShotPointDefinition[] shotPoints,
            float searchRadius,
            int decisionIntervalMilliseconds,
            C3CorpseProfile corpseProfile,
            int[] protection,
            C3ShotSides shotSides,
            float aimTurnRadiansPerSecond)
        {
            if (protection.Length != C3WeaponKinds.Count)
            {
                throw new ArgumentException(
                    "Protection needs one value per native weapon kind.",
                    nameof(protection));
            }

            SourceStatus = sourceStatus;
            Weapons = Array.AsReadOnly(weapons);
            ShotPoints = Array.AsReadOnly(shotPoints);
            SearchRadius = searchRadius;
            DecisionIntervalMilliseconds = decisionIntervalMilliseconds;
            CorpseProfile = corpseProfile;
            Protection = Array.AsReadOnly(protection);
            ShotSides = shotSides;
            AimTurnRadiansPerSecond = aimTurnRadiansPerSecond;
        }

        public C3CombatSourceStatus SourceStatus { get; }
        public IReadOnlyList<C3WeaponMountDefinition> Weapons { get; }
        public IReadOnlyList<C3ShotPointDefinition> ShotPoints { get; }
        public float SearchRadius { get; }
        public int DecisionIntervalMilliseconds { get; }
        public C3CorpseProfile CorpseProfile { get; }
        // Indexed by C3WeaponKind.
        public IReadOnlyList<int> Protection { get; }
        public C3ShotSides ShotSides { get; }
        // How fast a unit turns to aim: rotatespeed*2.225 degrees per 50 ms.
        public float AimTurnRadiansPerSecond { get; }

        public bool HasRuntimeCombat =>
            SourceStatus == C3CombatSourceStatus.RuntimeSupported &&
            Weapons.Count > 0;
    }
}
