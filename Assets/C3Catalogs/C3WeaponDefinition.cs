// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;

namespace C3Gameplay
{
    public sealed class C3Weapon
    {
        internal C3Weapon(DefinitionKey key, C3WeaponKind kind, int damage,
            float minimumRange, float maximumRange, float detectMinimumRange, float detectMaximumRange,
            float addedRange, float pauseSeconds, int recoveryTicks, float dispersion, int attackMask,
            string projectile, string shotEffect, IReadOnlyList<C3ResourceCost> costs, int volley = 0)
        {
            Key = key;
            Kind = kind;
            Damage = damage;
            MinimumRange = minimumRange;
            MaximumRange = maximumRange;
            DetectMinimumRange = detectMinimumRange;
            DetectMaximumRange = detectMaximumRange;
            AddedRange = addedRange;
            PauseSeconds = pauseSeconds;
            RecoveryTicks = recoveryTicks;
            Dispersion = dispersion;
            AttackMask = attackMask;
            Projectile = projectile;
            ShotEffect = shotEffect;
            Volley = volley;
            Costs = Array.AsReadOnly(new List<C3ResourceCost>(costs).ToArray());
        }

        public DefinitionKey Key { get; }
        public C3WeaponKind Kind { get; }
        public int Damage { get; }
        public float MinimumRange { get; }
        public float MaximumRange { get; }
        public float DetectMinimumRange { get; }
        public float DetectMaximumRange { get; }
        public float AddedRange { get; }
        public float PauseSeconds { get; }
        public int RecoveryTicks { get; }
        public float Dispersion { get; }
        public int AttackMask { get; }
        public string Projectile { get; }
        public string ShotEffect { get; }
        public int Volley { get; }
        public IReadOnlyList<C3ResourceCost> Costs { get; }
    }
}
