// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatDamageResolutionSystem
    {
        private EntityQuery navigationMaps;
        private C3NavigationMap retaliationMap;
        private C3NavigationTopologySnapshot retaliationTopology;
        private bool hasRetaliationTopology;
        // Jobs reject unassigned containers: a world without navigation
        // passes this empty topology and skips the region check.
        private C3NavigationTopologySnapshot noTopology;

        private void CreateEmptyTopology()
        {
            noTopology = new C3NavigationTopologySnapshot(0, 0, 0, 0,
                new NativeArray<int>(0, Allocator.Persistent),
                new NativeArray<int>(0, Allocator.Persistent),
                new NativeArray<C3NavigationTopologyZone>(0, Allocator.Persistent),
                new NativeArray<C3NavigationTopologyLink>(0, Allocator.Persistent),
                new NativeArray<int>(0, Allocator.Persistent),
                new NativeArray<int>(0, Allocator.Persistent));
        }

        private void DestroyEmptyTopology()
        {
            noTopology.ZoneByCell.Dispose();
            noTopology.DistanceByCell.Dispose();
            noTopology.Zones.Dispose();
            noTopology.Links.Dispose();
            noTopology.ExpandedLinkCells.Dispose();
            noTopology.RegionByZone.Dispose();
        }

        private void ReadRetaliationRegions()
        {
            retaliationMap = default;
            retaliationTopology = noTopology;
            hasRetaliationTopology = false;
            if (navigationMaps.IsEmpty) return;
            Entity mapEntity = navigationMaps.GetSingletonEntity();
            C3NavigationTopologySnapshot snapshot =
                EntityManager.GetComponentData<C3NavigationTopologyRuntime>(mapEntity).Snapshot;
            if (!snapshot.IsCreated) return;
            retaliationMap = EntityManager.GetComponentData<C3NavigationMap>(mapEntity);
            retaliationTopology = snapshot;
            hasRetaliationTopology = true;
        }

        private partial struct ResolveJob
        {
            public bool HasTopology;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> RetaliationMap;
            [ReadOnly] public C3NavigationTopologySnapshot RetaliationTopology;
            [ReadOnly] public ComponentLookup<C3CombatPolicy> Policies;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            public C3OrderCommands.RecipientLookups Recipients;

            private void Retaliate(in C3DamageRequest hit, Entity attacker, Entity victim,
                ref C3GameplayDefinitionBlob victimDefinition,
                ref C3NationUnitCatalogBlob catalog)
            {
                if (attacker == Entity.Null || attacker == victim ||
                    !Life[attacker].IsAlive ||
                    Writer.HasPendingDeath(attacker) || !Recipients.CanAcceptAttack(victim) ||
                    !Policies.HasComponent(victim) ||
                    victimDefinition.WeaponCount == 0)
                    return;

                C3CombatPolicyFlags policy = Policies[victim].Flags;
                if ((policy & C3CombatPolicyFlags.AutoAcquire) == 0 ||
                    (policy & C3CombatPolicyFlags.Peace) != 0 ||
                    !Diplomacy.IsHostile(Owners[attacker].SlotId.Value, Owners[victim].SlotId.Value))
                    return;

                ref C3GameplayDefinitionBlob attackerDefinition = ref Writer.Definition(attacker, ref catalog);
                if ((victimDefinition.KillMask & attackerDefinition.MaterialMask) == 0 ||
                    victimDefinition.IsHealer)
                    return;

                DynamicBuffer<C3UnitOrder> orders = Recipients.Orders[victim];
                if (orders.Length > 0)
                {
                    C3UnitOrder order = orders[0];
                    bool attackMove = order.Kind == C3UnitOrderKind.Patrol || order.Kind == C3UnitOrderKind.Move &&
                        (order.Flags & C3UnitOrderFlags.AttackMove) != 0;
                    bool working = order.Kind is C3UnitOrderKind.Gather or C3UnitOrderKind.Build;
                    bool headshotWeapon = hit.WeaponKind is C3WeaponKind.Arrow or C3WeaponKind.Bullet;
                    if (!attackMove && !(working && !headshotWeapon)) return;
                }

                if (Recipients.Runtimes[victim].TargetEntityId != 0 || !SameRegion(attacker, victim))
                    return;
                DynamicBuffer<C3OrderRequest> requests = Recipients.Requests[victim];
                foreach (C3OrderRequest request in requests)
                {
                    if (request.Kind == C3OrderRequestKind.Apply) return;
                }

                // The original prepends retaliation, preserving work. The unit
                // owner interrupts work and owns the new active order.
                requests.Add(C3OrderCommands.AutoAttackRequest(hit.SourceEntityId, retaliation: true));
            }

            private bool SameRegion(Entity first, Entity second) =>
                !HasTopology || RetaliationTopology.SameRegion(
                    ref RetaliationMap.Value,
                    Transforms[first].Position,
                    Transforms[second].Position);
        }
    }
}
