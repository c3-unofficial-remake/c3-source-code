// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    // What famine and mutiny do (C3PlayerResourceSystem raises the flags).
    // The original rolls once per state pass of every playable unit: in a
    // famine an object that is not a building and eats (not bnohungry) dies;
    // in a mutiny a mercenary goes over to the mercenary player. Here each
    // unit rolls once a second with the chance of any of that second's passes
    // hitting: a unit passes at its state machine's interval (its prop's).
    // Units inside mines are unplayable and never roll. Nothing runs while
    // no player starves or mutinies.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3ServerSettleSystemGroup))]
    public partial class C3ShortageSystem : SystemBase
    {
        // The original's random integer draws 0..32767.
        private const float RandomRange = 32768f;

        private EntityQuery players;
        private EntityQuery units;

        protected override void OnCreate()
        {
            players = GetEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadOnly<C3ShortageOdds>());
            units = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Unit, WorldEntityIdentity, WorldEntityOwner, C3LifeState, C3NationUnitIndex>()
                .WithNone<C3Interior>()
                .Build(this);
            RequireForUpdate(players);
        }

        protected override void OnUpdate()
        {
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            if (clock.Tick % clock.TicksPerSecond != 0)
            {
                return;
            }

            // Per slot (1..64): the odds of a pass, or zero when nothing happens.
            Span<ushort> famine = stackalloc ushort[65];
            Span<ushort> mutiny = stackalloc ushort[65];
            bool any = false;
            using NativeArray<Entity> entities = players.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                if (!C3PlayerEconomies.Of(EntityManager).TryGet(EntityManager, entity, out C3PlayerEconomyState? economy))
                    continue;
                C3ShortageOdds odds = EntityManager.GetComponentData<C3ShortageOdds>(entity);
                if (economy.PlayerSlot > 64) continue;
                // Mercenaries never mutiny against themselves.
                bool mercenaries = economy.PlayerSlot == C3MercenaryPlayer.Slot.Value;
                famine[(int)economy.PlayerSlot] = economy.Famine ? odds.Famine : (ushort)0;
                mutiny[(int)economy.PlayerSlot] = economy.Rebellion && !mercenaries ? odds.Mutiny : (ushort)0;
                any |= economy.Famine || economy.Rebellion && !mercenaries;
            }

            if (!any)
            {
                return;
            }

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(EntityManager);
            using NativeArray<Entity> candidates = units.ToEntityArray(Allocator.Temp);
            foreach (Entity unit in candidates)
            {
                uint slot = EntityManager.GetComponentData<WorldEntityOwner>(unit).SlotId.Value;
                if (slot > 64 || famine[(int)slot] == 0 && mutiny[(int)slot] == 0 ||
                    !EntityManager.GetComponentData<C3LifeState>(unit).IsAlive) continue;
                C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(unit);
                C3NationUnit definition = catalogs.NationUnits.DefinitionAt(index.BlobArrayIndex - 1);
                if (definition.Definition.Building) continue;
                C3ObjectEconomyDefinition economy = catalogs.Economy.Get(definition.Id);
                int interval = definition.Definition.Combat.DecisionIntervalMilliseconds;
                if (interval <= 0) continue;
                float passes = 1000f / interval;
                ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(unit).Id.Value;
                if (famine[(int)slot] != 0 && !economy.NoHungry &&
                    Hits(famine[(int)slot], passes, C3CombatMath.Seed(id << 32 ^ clock.Tick)))
                {
                    // C3LifeSystem has run this tick: the death is the next tick's.
                    C3EntityDeletion.QueueDeath(EntityManager, unit, definition.Definition.Combat.CorpseProfile, clock.Tick + 1);
                    continue;
                }

                if (mutiny[(int)slot] != 0 && economy.Mercenary &&
                    Hits(mutiny[(int)slot], passes, C3CombatMath.Seed(id * 0x9E3779B97F4A7C15UL + clock.Tick)))
                {
                    C3EconomyAuthority.TransferOwnership(World, unit, C3MercenaryPlayer.Slot.Value, clock.Tick, capture: false);
                }
            }
        }

        // The chance that one of a second's passes rolls under the odds.
        internal static float ChancePerSecond(ushort odds, float passes) =>
            1f - MathF.Pow(1f - odds / RandomRange, passes);

        // The seeds keep the entity id and the tick in separate bits: a plain
        // id ^ tick, tick a multiple of 32, rolls about 40% too few hits.
        private static bool Hits(ushort odds, float passes, uint seed) =>
            C3CombatMath.UnitFraction(seed) < ChancePerSecond(odds, passes);
    }
}
