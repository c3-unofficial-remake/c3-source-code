// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatProjectileSystem
    {
        internal void ExplodeDeath(Entity owner, C3LifeState life)
        {
            var index = EntityManager.GetComponentData<C3NationUnitIndex>(owner);
            var catalog = SystemAPI.GetSingleton<C3NationUnitCatalogReference>();
            ref var definition = ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex);
            bool ship = definition.Medium == C3ObjectMedium.Water;
            bool building = (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0;
            if ((!building && !ship) || definition.Usage is C3ObjectUsage.WeakWall or C3ObjectUsage.Fisher) return;
            if (definition.Usage == C3ObjectUsage.HardWall && World.GetExistingSystemManaged<C3MatchResultSystem>()?.IsFinished == true)
                return;
            if (EntityManager.HasComponent<C3ConstructionSite>(owner))
            {
                var site = EntityManager.GetComponentData<C3ConstructionSite>(owner);
                if (site.Status == C3ConstructionStatus.Unfinished && site.VisualStage < 2) return;
            }
            ref var data = ref catalog.Blob.Value;
            if (data.BuildingDeathNodes.Length == 0 || data.ShipDeathNodes.Length == 0)
                throw new InvalidOperationException("The exported death explosion lists are missing.");
            if (terrains.IsEmpty) throw new InvalidOperationException("Death damage requires the authority terrain.");
            var terrain = terrains.GetSingleton<C3CombatTerrain>();
            float2 halfMap = new float2(terrain.Blob.Value.Width, terrain.Blob.Value.Height) * 0.5f;
            var pose = EntityManager.GetComponentData<LocalTransform>(owner);
            using var emissions = new NativeList<C3DeathExplosionEmission>(Allocator.Temp);
            if (ship) C3DeathExplosions.Ship(emissions, pose.Position, life.CorpseSeed, ref data, halfMap);
            else
            {
                if (!C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? content))
                    throw new InvalidOperationException("Death damage requires the construction catalog.");
                var id = C3WorldCatalogAccess.IdOf(EntityManager, owner);
                // A gate is in no build menu and has no construction of its
                // own: it bursts as its wall does. A building no country
                // constructs, as a mission places its own, leaves no
                // explosion pattern to follow.
                if (!content.Construction.TryGetDefinition(id, out var construction) &&
                    !content.Construction.TryGetWallFamily(id, out construction))
                    return;
                C3DeathExplosions.Building(emissions, pose.Position, construction, C3BuildingTurn.Of(EntityManager, owner),
                    C3DeathExplosions.BoundsHeight(ref definition, pose.Scale), life.CorpseSeed, ref data, halfMap);
            }
            ulong sourceId = EntityManager.GetComponentData<WorldEntityIdentity>(owner).Id.Value;
            uint slot = EntityManager.GetComponentData<WorldEntityOwner>(owner).SlotId.Value;
            var kind = definition.WeaponCount > 0 ? definition.Weapon0.Definition.Value.Kind : C3WeaponKind.None;
            foreach (var emission in emissions)
            {
                ref var node = ref data.Projectiles[emission.Node];
                fragmentLaunches.Add(new FragmentLaunch
                {
                    Position = emission.Position,
                    Graph = new C3ProjectileGraphRuntime { NodeIndex = emission.Node, OwnerDefinitionIndex = index },
                    State = new C3ProjectileState
                    {
                        Node = emission.Node, SourceEntityId = sourceId, SourceOwnerSlot = slot,
                        WeaponKind = kind, Seed = emission.Seed, SpawnTick = life.DeathTick,
                        ExpirationTick = ulong.MaxValue, Velocity = emission.Velocity,
                        CollisionRadius = C3ProjectileFlight.CollisionRadius,
                        Gravity = node.Gravity, Damage = node.Damage, Radius = node.Radius
                    }
                });
            }
        }
    }
}
