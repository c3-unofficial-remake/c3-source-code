// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Scripting
{
    // How far a fighting object searches, how far its weapons reach as it
    // stands, before range research, and the shortest of their minimum
    // ranges: its definition's, not a component's (its combat state is
    // server.components.CombatRuntime and the rest).
    [C3LuaRecord]
    internal sealed class C3ScriptReach
    {
        public float Search;
        public float Range;
        public float Minimum;
    }

    // A shot in flight: who fired it with what weapon (C3WeaponKind), where
    // it is and how high, the tick it was fired, its ground velocity in
    // metres a second, and the node of the catalog's projectile graph it
    // flies as (server.catalog.projectiles), -1 for a shot of none.
    [C3LuaRecord]
    internal sealed class C3ScriptProjectile
    {
        public double Source;
        public C3WeaponKind Weapon;
        public float2 Position;
        public float Height;
        public double Fired;
        public int Node = -1;
        public float2 Velocity;
    }

    internal sealed partial class C3ServerScripts
    {
        // The reach of the object with that ID; nil for none such or one
        // that does not fight.
        [C3ScriptFunction("combat.reach")]
        private C3ScriptReach? Reach(double id)
        {
            Entity entity = Find(id);
            EntityManager entities = Entities;
            if (entity == Entity.Null || !entities.HasComponent<C3CombatRuntime>(entity)) return null;
            using EntityQuery catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            ref C3GameplayDefinitionBlob definition = ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value
                .DefinitionAt(entities.GetComponentData<C3NationUnitIndex>(entity).BlobArrayIndex);
            C3CombatRandom random = entities.GetComponentData<C3CombatRandom>(entity);
            float range = 0f, minimum = float.MaxValue;
            for (byte index = 0; index < definition.WeaponCount; index++)
            {
                minimum = math.min(minimum, C3CombatDefinitions.WeaponAtPhysical(ref definition, index).Definition.Value.MinimumRange);
                range = math.max(range, C3CombatDefinitions.EffectiveMaximumRange(
                    ref C3CombatDefinitions.WeaponAtPhysical(ref definition, index).Definition.Value, true, random.Seed, 1f,
                    artillery: (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0,
                    standingSeconds: random.StandingSeconds,
                    building: (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0));
            }
            return new C3ScriptReach { Search = definition.SearchRadius, Range = range, Minimum = definition.WeaponCount == 0 ? 0f : minimum };
        }

        // Sets the stance (C3CombatPolicyFlags: AutoAcquire, HoldGround,
        // Peace) of the object with that ID, at once, as the stance buttons
        // leave it; its next combat decision follows it.
        [C3ScriptFunction("combat.policy")]
        private void Policy(double id, int flags)
        {
            if (!C3OrderCommands.SetCombatPolicy(Entities, Living(id, "server.combat.policy"), (C3CombatPolicyFlags)flags))
                throw new C3LuaException($"server.combat.policy: object {id} takes no stance {flags}.");
        }

        // Deals damage to the victim next tick as a hit by the attacker (0
        // for none) with a weapon (C3WeaponKind) would: armour, death, kill
        // credit and retaliation follow as for any hit.
        [C3ScriptFunction("combat.damage")]
        private void Damage(double attacker, double victim, C3WeaponKind weapon, int amount)
        {
            EntityManager entities = Entities;
            Entity target = Living(victim, "server.combat.damage");
            using EntityQuery outboxes = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatWorkQueueState>());
            C3CombatOutbox.QueueDamage(entities, outboxes.GetSingletonEntity(), Clock.Tick + 1, (ulong)attacker, 0, (ulong)victim,
                weapon, amount, entities.GetComponentData<LocalTransform>(target).Position);
        }

        // Every shot in flight.
        [C3ScriptFunction("combat.projectiles")]
        private List<C3ScriptProjectile> Projectiles()
        {
            EntityManager entities = Entities;
            entities.CompleteAllTrackedJobs();
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ProjectileState>(), ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<C3ProjectileState> states = query.ToComponentDataArray<C3ProjectileState>(Allocator.Temp);
            using NativeArray<LocalTransform> poses = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using NativeArray<Entity> shots = query.ToEntityArray(Allocator.Temp);
            var answer = new List<C3ScriptProjectile>(states.Length);
            for (int index = 0; index < states.Length; index++)
                answer.Add(new C3ScriptProjectile
                {
                    Source = states[index].SourceEntityId, Weapon = states[index].WeaponKind, Position = poses[index].Position.xz,
                    Height = poses[index].Position.y, Fired = states[index].SpawnTick,
                    Node = entities.HasComponent<C3ProjectileGraphRuntime>(shots[index])
                        ? entities.GetComponentData<C3ProjectileGraphRuntime>(shots[index]).NodeIndex
                        : -1,
                    Velocity = states[index].Velocity.xz
                });
            return answer;
        }
    }
}
