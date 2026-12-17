// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    internal enum C3PeaceDamageDisposition : byte { Apply, Suppress, KillSource, KillTarget }

    // The original's peace damage, an intruder being off its own territory
    // (C3CombatTerritoryBlob.IsForeign): two intruders fight as in war, a
    // lone intruder dies, and a shot between two sides at home kills the
    // shooter. A hit on a friend does nothing.
    internal static class C3CombatPeaceRules
    {
        public static C3PeaceDamageDisposition Decide(bool validSource, bool hostile,
            bool sourceIntruder, bool targetIntruder)
        {
            if (!validSource || !hostile) return C3PeaceDamageDisposition.Suppress;
            if (sourceIntruder && targetIntruder) return C3PeaceDamageDisposition.Apply;
            return targetIntruder ? C3PeaceDamageDisposition.KillTarget : C3PeaceDamageDisposition.KillSource;
        }
    }

    // The health writer and fragment victim projection use the same formula.
    internal struct C3CombatDamageProjection
    {
        [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
        [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
        [ReadOnly] public ComponentLookup<C3ConstructionSite> Construction;
        [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
        [ReadOnly] public ComponentLookup<C3SquadRuntime> Squads;
        [ReadOnly] public ComponentLookup<C3CombatRandom> Random;
        [ReadOnly] public NativeParallelHashMap<ulong, C3DefinitionResearch> Research;

        public int Resolve(in C3DamageRequest request, Entity source, Entity target, C3Health health,
            ref C3NationUnitCatalogBlob catalog)
        {
            ref var definition = ref catalog.DefinitionAt(Definitions[target].BlobArrayIndex);
            bool unfinished = Construction.HasComponent(target) && Construction[target].Status == C3ConstructionStatus.Unfinished;
            int shield = C3CombatResolutionRules.EffectiveShield(health.CurrentShield, unfinished);
            bool moving = request.WeaponKind is C3WeaponKind.Arrow or C3WeaponKind.Bullet &&
                definition.Usage == C3ObjectUsage.FastHorse && Activities.HasComponent(target) &&
                Activities[target].Kind == C3UnitActivityKind.Navigating;
            bool sourced = source != Entity.Null;
            var research = Owners.HasComponent(target)
                ? C3ResearchStatsTable.Get(Research, Owners[target].SlotId.Value, Definitions[target]) : C3DefinitionResearch.None;
            int protection = sourced ? C3CombatResolutionRules.Protection(ref definition, research, request.WeaponKind) : 0;
            int headshot = 0;
            bool building = (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0;
            if (sourced && Random.HasComponent(source) && C3CombatResolutionRules.CanHeadshot(request.WeaponKind, building, moving))
            {
                uint seed = Random[source].Seed;
                uint roll = C3CombatMath.Seed(seed ^ (uint)request.Tick ^ (uint)request.ProjectileEntityId);
                if (C3CombatResolutionRules.IsHeadshot(C3CombatMath.UnitFraction(roll), catalog.Hits))
                    headshot = C3CombatResolutionRules.HeadshotBonus(seed, catalog.Hits);
            }
            int bonus = sourced && request.WeaponKind != C3WeaponKind.FireArrow && Squads.HasComponent(source)
                ? Squads[source].DamageBonus : 0;
            return C3CombatResolutionRules.ResolvedDamage(request.RawDamage, bonus, shield, protection, moving, sourced, headshot,
                catalog.Hits);
        }
    }
}
