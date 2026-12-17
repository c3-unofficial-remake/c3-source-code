// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3Objects;

namespace C3World
{
    internal sealed class C3CombatCatalogBuilder
    {
        private readonly C3ProjectileDefinition[] projectiles;
        private readonly C3WeaponDefinition[] weapons;
        private readonly C3Weapon[] shared;
        private readonly C3ProjectileGraphBuilder projectileGraphs;
        public C3WeaponCatalog Definitions { get; }

        public C3CombatCatalogBuilder(C3ProjectileDefinition[] projectiles, C3WeaponDefinition[] weapons,
            C3SoundCueDefinition[] soundCues)
        {
            this.projectiles = projectiles;
            this.weapons = weapons;
            foreach (C3ProjectileDefinition projectile in projectiles)
            {
                if (!float.IsFinite(projectile.Radius) ||
                    !float.IsFinite(projectile.Gravity) ||
                    !float.IsFinite(projectile.Angle) ||
                    !float.IsFinite(projectile.Speed))
                {
                    throw new InvalidDataException($"Projectile '{projectile.Id}' is invalid.");
                }
            }

            projectileGraphs = new C3ProjectileGraphBuilder(projectiles, soundCues);
            shared = new C3Weapon[weapons.Length];
            for (int index = 0; index < weapons.Length; index++)
            {
                C3WeaponDefinition weapon = weapons[index];
                if (!float.IsFinite(weapon.MinimumRange) ||
                    !float.IsFinite(weapon.MaximumRange) ||
                    !float.IsFinite(weapon.DetectMinimum) ||
                    !float.IsFinite(weapon.DetectMaximum) ||
                    !float.IsFinite(weapon.AddedRange) ||
                    !float.IsFinite(weapon.Pause) ||
                    !float.IsFinite(weapon.Dispersion))
                {
                    throw new InvalidDataException($"Weapon '{weapon.Id}' is invalid.");
                }
                shared[index] = new C3Weapon(new DefinitionKey("c3.weapon:" + weapon.Id),
                    weapon.Kind == C3WeaponKind.None && weapon.Damage == 0 && !weapon.Projectile.HasValue
                        ? C3WeaponKind.None : WeaponKind(weapon), weapon.Damage,
                    weapon.MinimumRange, weapon.MaximumRange, weapon.DetectMinimum, weapon.DetectMaximum,
                    weapon.AddedRange, weapon.Pause,
                    checked((int)Math.Round(weapon.Pause * C3AuthoredTime.AuthoredFramesPerSecond, MidpointRounding.AwayFromZero)),
                    weapon.Dispersion, weapon.Targets,
                    Fires(weapon), weapon.ShotEffect ?? string.Empty,
                    C3EconomyCatalogBuilder.Costs(weapon.Cost), weapon.Volley);
            }
            Definitions = new C3WeaponCatalog(shared);
        }

        // The id of the projectile a weapon fires, or none.
        private string Fires(C3WeaponDefinition weapon) =>
            weapon.Projectile.HasValue ? projectiles[weapon.Projectile.Index].Id : string.Empty;

        public C3GameplayCombatDefinition Build(
            C3ObjectDefinition definition,
            C3ObjectMedium medium,
            C3ObjectCatalog objects)
        {
            List<C3WeaponMount> enabled = new(4);
            HashSet<int> slots = new();
            foreach (C3WeaponMount slot in definition.Combat.Mounts)
            {
                if (slot.Slot is < 0 or > 3 || !slots.Add(slot.Slot))
                {
                    throw new InvalidDataException(
                        $"Combat definition '{definition.Id}' has invalid weapon slots.");
                }

                // The original leaves musicians with an enabled dummy melee
                // slot: no damage and no projectile. It cannot attack.
                C3WeaponDefinition weapon = weapons[slot.Weapon.Index];
                if (slot.Enabled && (weapon.Damage != 0 || weapon.Projectile.HasValue))
                {
                    enabled.Add(slot);
                }
            }

            int[] protection = new int[C3WeaponKinds.Count];
            HashSet<int> protectionKinds = new();
            foreach (C3Protection entry in definition.Health.Protection)
            {
                if ((int)entry.Kind >= protection.Length ||
                    entry.Value < 0 || !protectionKinds.Add((int)entry.Kind))
                {
                    throw new InvalidDataException(
                        $"Combat definition '{definition.Id}' has invalid protection data.");
                }

                protection[(int)entry.Kind] = entry.Value;
            }

            // A unit decides on each pass of its state machine, at its own
            // prop's interval.
            int interval = objects.StateMachineIntervalMilliseconds(definition.Alias, definition.IsBuilding,
                definition.Usage == C3ObjectUsage.Field);
            if (enabled.Count == 0)
            {
                return new C3GameplayCombatDefinition(
                    C3CombatSourceStatus.NonCombat,
                    Array.Empty<C3WeaponMountDefinition>(),
                    Array.Empty<C3ShotPointDefinition>(),
                    0f,
                    interval,
                    CorpseProfile(definition, medium),
                    protection,
                    ShotSides(definition),
                    AimTurnRadiansPerSecond(definition));
            }

            enabled.Sort(static (left, right) => left.Slot.CompareTo(right.Slot));
            IReadOnlyList<C3ShotPointDefinition> authoredPoints =
                objects.CombatShotPoints(definition.Alias);
            bool wantsCustomPoints = false;
            foreach (C3WeaponMount slot in enabled)
            {
                if (WeaponUsesCustomPoints(weapons[slot.Weapon.Index]))
                {
                    wantsCustomPoints = true;
                    break;
                }
            }

            C3ShotPointDefinition[] shotPoints = wantsCustomPoints
                ? CopyAndValidateShotPoints(
                    definition,
                    enabled,
                    authoredPoints)
                : Array.Empty<C3ShotPointDefinition>();
            C3WeaponMountDefinition[] mounts = new C3WeaponMountDefinition[enabled.Count];
            for (int index = 0; index < enabled.Count; index++)
            {
                mounts[index] = BuildWeapon(
                    definition,
                    enabled[index],
                    medium,
                    shotPoints,
                    objects);
            }

            return new C3GameplayCombatDefinition(
                C3CombatSourceStatus.RuntimeSupported,
                mounts,
                shotPoints,
                definition.Combat.SearchRadius,
                interval > 0 ? interval
                    : throw new InvalidDataException($"Combat definition '{definition.Id}' has no state-machine interval."),
                CorpseProfile(definition, medium),
                protection,
                ShotSides(definition),
                AimTurnRadiansPerSecond(definition));
        }

        private static C3ShotSides ShotSides(C3ObjectDefinition definition) =>
            definition.Ship is not { } ship ? C3ShotSides.None :
            (ship.FiresLeft ? C3ShotSides.LeftFlank : C3ShotSides.None) |
            (ship.FiresRight ? C3ShotSides.RightFlank : C3ShotSides.None) |
            (ship.FiresBack ? C3ShotSides.Back : C3ShotSides.None);

        // The same authored rate drives aiming and stationary turns at a landing.
        private static float AimTurnRadiansPerSecond(C3ObjectDefinition definition) =>
            C3UnitKinematics.StationaryTurnNominalSpeed(definition.Combat.TurnRate);

        private static C3CorpseProfile CorpseProfile(
            C3ObjectDefinition definition,
            C3ObjectMedium medium)
        {
            if (definition.IsBuilding)
            {
                return C3CorpseProfile.Building;
            }

            if (definition.Artillery.HasValue)
            {
                return C3CorpseProfile.Artillery;
            }

            return medium == C3ObjectMedium.Water
                ? C3CorpseProfile.Ship
                : C3CorpseProfile.NormalLand;
        }

        private static C3ShotPointDefinition[] CopyAndValidateShotPoints(
            C3ObjectDefinition definition,
            IReadOnlyList<C3WeaponMount> enabled,
            IReadOnlyList<C3ShotPointDefinition> source)
        {
            HashSet<int> enabledSlots = new();
            foreach (C3WeaponMount slot in enabled)
            {
                enabledSlots.Add(slot.Slot);
            }

            C3ShotPointDefinition[] result = new C3ShotPointDefinition[source.Count];
            for (int index = 0; index < source.Count; index++)
            {
                C3ShotPointDefinition point = source[index];
                if (point.WeaponSlot >= 0 &&
                    !enabledSlots.Contains(point.WeaponSlot))
                {
                    throw new InvalidDataException(
                        $"Combat shot point for '{definition.Id}' references disabled slot " +
                        $"{point.WeaponSlot}.");
                }

                result[index] = point;
            }

            return result;
        }

        private C3WeaponMountDefinition BuildWeapon(
            C3ObjectDefinition definition,
            C3WeaponMount mount,
            C3ObjectMedium medium,
            IReadOnlyList<C3ShotPointDefinition> shotPoints,
            C3ObjectCatalog objects)
        {
            C3WeaponDefinition slot = weapons[mount.Weapon.Index];
            if (slot.Damage < 0 || slot.Pause < 0f ||
                slot.MaximumRange < slot.MinimumRange ||
                slot.MinimumRange < 0f ||
                slot.DetectMinimum < 0f ||
                slot.DetectMaximum < slot.DetectMinimum ||
                slot.AddedRange < 0f || slot.Dispersion < 0f)
            {
                throw new InvalidDataException(
                    $"Combat weapon '{definition.Id}' slot {mount.Slot} has " +
                    "invalid range, timing, or damage data.");
            }

            bool hasProjectile = slot.Projectile.HasValue;
            C3ProjectileDefinition? fired = hasProjectile ? projectiles[slot.Projectile.Index] : null;
            C3ProjectileDefinition? projectile = hasProjectile
                ? ResolveProjectile(slot)
                : null;
            IReadOnlyList<C3ProjectileNodeDefinition>? projectileGraph = hasProjectile
                ? projectileGraphs.Build(slot.Projectile.Index)
                : null;
            C3WeaponKind kind = WeaponKind(slot);
            C3WeaponPropagation propagation = projectile.HasValue &&
                projectile.Value.Propagation != C3ProjectilePropagation.Immediate
                    ? C3WeaponPropagation.Projectile
                    : C3WeaponPropagation.Immediate;
            int projectileDamage = 0;
            float projectileSpeed = 0f;
            float gravity = 0f;
            float launchAngle = 0f;
            float collisionRadius = 0f;
            C3ProjectileCollisionPolicy collisionPolicy =
                C3ProjectileCollisionPolicy.None;
            if (propagation == C3WeaponPropagation.Projectile)
            {
                C3ProjectileDefinition source = projectile!.Value;
                projectileDamage = source.Damage;
                gravity = ProjectileGravity(source);
                if (source.Propagation == C3ProjectilePropagation.Angle)
                {
                    if (!float.IsFinite(source.Angle) ||
                        source.Angle <= 0f || source.Angle >= 90f)
                    {
                        throw new InvalidDataException(
                            $"Angle projectile '{source.Id}' has invalid " +
                            $"launch angle {source.Angle}.");
                    }

                    launchAngle = source.Angle;
                    collisionPolicy =
                        C3ProjectileCollisionPolicy.Objects;
                }
                else
                {
                    if (!float.IsFinite(source.Speed) || source.Speed <= 0f)
                    {
                        throw new InvalidDataException(
                            $"Fly projectile '{source.Id}' has invalid " +
                            $"speed {source.Speed}.");
                    }

                    projectileSpeed = MathF.Floor(source.Speed * 1000f) /
                        C3AuthoredTime.PixelsPerTile * 0.001f * C3AuthoredTime.AuthoredFramesPerSecond;
                    if (!float.IsFinite(projectileSpeed) ||
                        projectileSpeed <= 0f)
                    {
                        throw new InvalidDataException(
                            $"Fly projectile '{source.Id}' converts to " +
                            $"invalid speed {projectileSpeed}.");
                    }
                }

                collisionRadius = 0.01f;
            }

            bool stateTransition = definition.IsBuilding ||
                medium == C3ObjectMedium.Water;
            C3WeaponReleaseKind releaseKind = stateTransition
                ? C3WeaponReleaseKind.StateTransition
                : C3WeaponReleaseKind.AnimationCallback;
            C3CombatPresentationMetadata presentation = stateTransition
                ? new C3CombatPresentationMetadata(0)
                : objects.ResolveCombatPresentation(
                    definition.Alias,
                    mount.Slot, definition.Mover?.WalkAnimationRate ?? 1f);
            bool usesCustomPoints = projectile.HasValue &&
                (fired!.Value.OwnerPoints ||
                 projectile.Value.OwnerPoints) &&
                HasCompatibleShotPoint(shotPoints, mount.Slot);
            int recoveryTicks = checked((int)Math.Round(
                slot.Pause * C3AuthoredTime.AuthoredFramesPerSecond,
                MidpointRounding.AwayFromZero));
            return new C3WeaponMountDefinition(
                shared[mount.Weapon.Index],
                kind,
                propagation,
                slot.Damage,
                projectileDamage,
                releaseKind,
                recoveryTicks,
                presentation.AnimationIntervalMilliseconds,
                slot.MinimumRange,
                slot.MaximumRange,
                slot.DetectMinimum,
                slot.DetectMaximum,
                slot.AddedRange,
                slot.Dispersion,
                projectileSpeed,
                gravity,
                launchAngle,
                0.05f,
                collisionRadius,
                collisionPolicy,
                slot.Targets != 0
                    ? slot.Targets
                    : definition.Combat.Targets,
                usesCustomPoints,
                mount.Slot,
                projectile?.OwnerDamage ?? false,
                projectile?.Time ?? -1,
                projectileGraph,
                slot.ShotEffect ?? string.Empty,
                presentation.KeepsReadyStance,
                hasProjectile && fired!.Value.SparesFriendlyBuildings,
                presentation.ChargeIntervalMilliseconds);
        }

        // A weapon that hits has a kind, or the data marks it kindless.
        private static C3WeaponKind WeaponKind(C3WeaponDefinition weapon) =>
            weapon.Kind != C3WeaponKind.None || weapon.Kindless
                ? weapon.Kind
                : throw new InvalidDataException($"Weapon '{weapon.Id}' has no kind.");

        private bool WeaponUsesCustomPoints(C3WeaponDefinition slot)
        {
            if (!slot.Projectile.HasValue)
            {
                return false;
            }

            if (projectiles[slot.Projectile.Index].OwnerPoints || ResolveProjectile(slot).OwnerPoints)
            {
                return true;
            }

            foreach (C3ProjectileNodeDefinition node in projectileGraphs.Build(slot.Projectile.Index))
            {
                if (node.UseOwnerCustomPoints)
                {
                    return true;
                }
            }

            return false;
        }

        // The projectile that flies: the weapon's own, or the first it
        // bursts into or fires with that does.
        private C3ProjectileDefinition ResolveProjectile(C3WeaponDefinition slot)
        {
            C3ProjectileDefinition source = projectiles[slot.Projectile.Index];
            if (IsRuntimePropagation(source.Propagation))
            {
                return source;
            }

            foreach (var child in source.Children.Of.Concat(source.Sync))
            {
                C3ProjectileDefinition candidate = projectiles[child.Index];
                if (IsRuntimePropagation(candidate.Propagation))
                {
                    return candidate;
                }
            }

            throw new InvalidDataException(
                $"Projectile '{source.Id}' has no supported flight.");
        }

        private static bool IsRuntimePropagation(C3ProjectilePropagation propagation)
        {
            return propagation is C3ProjectilePropagation.Fly or
                C3ProjectilePropagation.Immediate or C3ProjectilePropagation.Angle;
        }

        internal static float ProjectileGravity(C3ProjectileDefinition projectile)
        {
            if (projectile.Gravity != MathF.Truncate(projectile.Gravity))
            {
                throw new InvalidDataException(
                    $"Projectile '{projectile.Id}' has invalid gravity " +
                    $"{projectile.Gravity}.");
            }

            float gravity = (int)projectile.Gravity switch
            {
                0 => 2f,
                1 => 2.5f,
                2 => 3.75f,
                3 => 7f,
                4 => 9.25f,
                5 => 11.5f,
                _ => throw new InvalidDataException(
                    $"Projectile '{projectile.Id}' has unknown gravity " +
                    $"{projectile.Gravity}.")
            };
            return projectile.Propagation == C3ProjectilePropagation.Fly &&
                projectile.Gravity == 2f
                    ? 11.5f
                    : gravity;
        }

        private static bool HasCompatibleShotPoint(
            IReadOnlyList<C3ShotPointDefinition> points,
            int sourceSlot)
        {
            foreach (C3ShotPointDefinition point in points)
            {
                if (point.WeaponSlot < 0 || point.WeaponSlot == sourceSlot)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
