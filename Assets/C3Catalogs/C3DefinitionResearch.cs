// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;

namespace C3Gameplay
{
    // One player's research on one weapon slot of one definition: the
    // original's TObjBase weapon.
    public struct C3WeaponResearch
    {
        public static readonly C3WeaponResearch None = new()
        {
            PauseFactor = 1, RangeFactor = 1, DispersionFactor = 1
        };

        public int DamageStatic;
        public int DamagePercent;
        public float PauseFactor;
        public float RangeFactor;
        public float DispersionFactor;

        // damage = floor((damageinit + damagestatic) * (1 + damagepercent / 100))
        // in the original's Float.
        public readonly int Damage(int baseDamage) => DamageStatic == 0 && DamagePercent == 0
            ? baseDamage
            : checked((int)Math.Floor((baseDamage + DamageStatic) * (1 + DamagePercent / 100.0)));
    }

    // One player's research on one gameplay definition: the original's
    // per-player TObjBase. Consumers read it live, so it applies to existing
    // and later objects alike. Weapons go by the original's slot.
    public struct C3DefinitionResearch
    {
        public static C3DefinitionResearch None => new()
        {
            Weapon0 = C3WeaponResearch.None,
            Weapon1 = C3WeaponResearch.None,
            Weapon2 = C3WeaponResearch.None,
            Weapon3 = C3WeaponResearch.None,
            BuildTimeFactor = 1,
            SpeedFactor = 1,
            FishingFactor = 1
        };

        public C3WeaponResearch Weapon0;
        public C3WeaponResearch Weapon1;
        public C3WeaponResearch Weapon2;
        public C3WeaponResearch Weapon3;
        // Empty, or one added protection per C3WeaponKind.
        public FixedList64Bytes<int> Protection;
        // Empty, or the player's base price per C3ResourceKind.
        public FixedList32Bytes<int> Price;
        public float BuildTimeFactor;
        // Multiplies the move and turn step intervals.
        public float SpeedFactor;
        // Fishing boat load and rate (C3FishingSystem).
        public float FishingFactor;

        public readonly C3WeaponResearch Weapon(int slot) => slot switch
        {
            0 => Weapon0,
            1 => Weapon1,
            2 => Weapon2,
            3 => Weapon3,
            _ => throw new ArgumentOutOfRangeException(nameof(slot))
        };

        public void SetWeapon(int slot, C3WeaponResearch value)
        {
            switch (slot)
            {
                case 0: Weapon0 = value; break;
                case 1: Weapon1 = value; break;
                case 2: Weapon2 = value; break;
                case 3: Weapon3 = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(slot));
            }
        }

        public readonly int AddedProtection(C3WeaponKind kind) =>
            Protection.Length == 0 ? 0 : Protection[(int)kind];
    }
}
