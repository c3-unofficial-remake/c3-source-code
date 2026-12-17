// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Perception;
using C3World;
using Unity.Collections;
using Unity.Mathematics;

namespace C3Bot
{
    internal static class C3PerceivedDefinitions
    {
        // What a perception build reads of every definition, by its index
        // (C3NationUnitIndex.Value; 0 is none). Fire is the weapons' damage a
        // second against what a land or a water target is made of.
        public static NativeArray<C3PerceivedDefinition> Build(C3WorldCatalogs catalogs, int ticksPerSecond,
            Allocator allocator)
        {
            C3NationUnitCatalog units = catalogs.NationUnits;
            int land = 0, water = 0;
            for (int offset = 0; offset < units.Count; offset++)
            {
                C3GameplayDefinition definition = units.DefinitionAt(offset).Definition;
                if (definition.Medium == C3ObjectMedium.Water) water |= definition.MaterialMask;
                else land |= definition.MaterialMask;
            }

            NativeArray<C3PerceivedDefinition> facts = new(units.Count + 1, allocator);
            for (int offset = 0; offset < units.Count; offset++)
            {
                C3NationUnit unit = units.DefinitionAt(offset);
                C3GameplayDefinition definition = unit.Definition;
                C3PerceivedDefinition fact = new() { Strength = definition.AiForce, Medium = definition.Medium };
                foreach (C3WeaponMountDefinition weapon in definition.Combat.Weapons)
                {
                    if (weapon.Kind is C3WeaponKind.None or C3WeaponKind.Heal) continue;
                    fact.Flags |= C3PerceivedFlags.Armed;
                    int mask = weapon.AttackMask & definition.KillMask;
                    float fire = math.max(weapon.Damage, weapon.ProjectileDamage) /
                        math.max(0.5f, weapon.RecoveryTicks / (float)math.max(1, ticksPerSecond));
                    if ((mask & land) != 0) fact.FireOnLand += fire;
                    if ((mask & water) != 0) fact.FireOnWater += fire;
                    C3BotWeaponKind kind = weapon.Kind switch
                    {
                        C3WeaponKind.Pike or C3WeaponKind.Sword => C3BotWeaponKind.Melee,
                        C3WeaponKind.Canister or C3WeaponKind.Cannonball or C3WeaponKind.MortarShell => C3BotWeaponKind.Artillery,
                        _ => C3BotWeaponKind.Ranged
                    };
                    int at = (int)kind - 1;
                    float reach = math.max(fact.KindRange[at], weapon.MaximumRange);
                    float dead = fact.KindRange[at] > 0 ? math.min(fact.KindMinimumRange[at], weapon.MinimumRange) : weapon.MinimumRange;
                    fact.KindRange[at] = reach;
                    fact.KindMinimumRange[at] = dead;
                    if ((mask & land) != 0) fact.KindFireOnLand[at] += fire;
                    if ((mask & water) != 0) fact.KindFireOnWater[at] += fire;
                    if (weapon.MaximumRange <= fact.Range) continue;
                    fact.Range = weapon.MaximumRange;
                    fact.MinimumRange = weapon.MinimumRange;
                    fact.Kind = kind;
                }

                if (definition.UnitMotion.HasValue && !definition.Building) fact.Flags |= C3PerceivedFlags.Mobile;
                if (definition.Building) fact.Flags |= C3PerceivedFlags.Building;
                if (catalogs.Formations.TryGetRecruitment(unit.Id.NationSid.ToString(), unit.Id.ObjectSid.ToString(), out _))
                    fact.Flags |= C3PerceivedFlags.Recruits;
                fact.Capacity = definition.Transport?.Capacity ?? 0;
                fact.Class = definition.Building ? C3BotObjectClass.Building
                    : definition.Medium == C3ObjectMedium.Water
                        ? definition.Transport is { Capacity: > 0 } ? C3BotObjectClass.Ferry
                        : fact.Armed ? C3BotObjectClass.Warship : C3BotObjectClass.Ship
                    : definition.Usage == C3ObjectUsage.Peasant ? C3BotObjectClass.Peasant
                    : definition.Artillery ? C3BotObjectClass.Artillery
                    : !fact.Armed ? C3BotObjectClass.Other
                    : definition.FastUnit ? C3BotObjectClass.Horse
                    : C3BotObjectClass.Foot;
                facts[offset + 1] = fact;
            }

            return facts;
        }
    }
}
