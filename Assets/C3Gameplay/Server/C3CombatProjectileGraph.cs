// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatProjectileSystem
    {
        private enum GraphMode : byte { Spawn, Custom, Direct }

        private struct GraphWork
        {
            public C3ProjectileLaunchRequest Launch;
            public GraphMode Mode;
            public ulong ParentId;
            // A sync node of the node that spawned it.
            public bool Sync;
        }

        private readonly Queue<GraphWork> graphWork = new();

        private void DrainGraphWork(ulong tick, Entity outbox, C3UnitSpatialIndex spatialIndex)
        {
            if (graphWork.Count == 0) return;
            var catalog = SystemAPI.GetSingleton<C3NationUnitCatalogReference>();
            while (graphWork.TryDequeue(out GraphWork work))
            {
                C3ProjectileLaunchRequest launch = work.Launch;
                ref C3ProjectileNodeBlob node = ref catalog.Blob.Value.Projectiles[launch.Graph.NodeIndex];
                C3ProjectileState state = launch.State;
                state.Damage = NodeDamage(ref node, launch.Graph, state, ref catalog.Blob.Value);
                // The original's point weapons keep their damage on the owning unit
                // weapon while the zero-time root projectile only carries the
                // release/impact semantics. Promote that root damage before
                // resolving the immediate impact.
                if (state.Damage == 0 && node.Propagation == C3ProjectilePropagation.Immediate &&
                    node.LifetimeSeconds == 0 &&
                    catalog.Blob.Value.DefinitionAt(launch.Graph.OwnerDefinitionIndex.BlobArrayIndex).WeaponCount > 0 &&
                    launch.Graph.NodeIndex ==
                    C3CombatDefinitions.WeaponAt(
                        ref catalog.Blob.Value.DefinitionAt(launch.Graph.OwnerDefinitionIndex.BlobArrayIndex),
                        state.WeaponSlot).ProjectileRootIndex)
                {
                    state.Damage = OwnerWeaponDamage(launch.Graph, state, ref catalog.Blob.Value);
                }
                state.Node = launch.Graph.NodeIndex;
                state.Radius = node.Radius;
                state.AreaDamagePolicy = node.Radius > 0 ? C3AreaDamagePolicy.Full : C3AreaDamagePolicy.None;
                state.UseOwnerDamage = node.UseOwnerDamage;
                state.CollisionPolicy = node.CollisionDetection != 0
                    ? C3ProjectileCollisionPolicy.Objects : C3ProjectileCollisionPolicy.None;
                if (work.Mode == GraphMode.Direct)
                {
                    if (spatialIndex.TryGetEntity(state.TargetEntityId, out Entity target) &&
                        EntityManager.GetComponentData<C3LifeState>(target).IsAlive)
                    {
                        ulong sourceId = state.SourceEntityId;
                        C3CombatOutbox.QueueDamage(EntityManager, outbox, tick, sourceId,
                            work.ParentId,
                            state.TargetEntityId, C3WeaponKind.None, state.Damage, launch.Position);
                    }
                    continue;
                }
                if (node.Propagation == C3ProjectilePropagation.Stand)
                {
                    ApplyImpact(work.ParentId != 0 ? work.ParentId : AllocateProjectileId(),
                        state, 0, false, launch.Position, tick, outbox, spatialIndex);
                    continue;
                }
                if (work.Mode == GraphMode.Custom)
                {
                    byte material = ApplyImpact(work.ParentId, state, state.TargetEntityId,
                        AllowsDirectDamage(node.Propagation, state.TargetEntityId, spatialIndex),
                        launch.Position, tick, outbox, spatialIndex);
                    QueueGraphChildren(work.ParentId, state, launch.Graph, launch.Position,
                        material, custom: true, spatialIndex, ref catalog.Blob.Value);
                    continue;
                }

                // The root and its sync nodes that use the owner's custom
                // points start from the owner plus a shot point (with
                // bUseParentPosition); the others keep the parent's position,
                // so play-once shot effects stay at the unit root. A node at a
                // shot point turns from the target to that point: its fx_shot
                // faces the target, not the owner's bow.
                uint shotHeading = 0;
                if (node.UseOwnerCustomPoints != 0 &&
                    (work.Sync || launch.Graph.NodeIndex == C3CombatDefinitions.WeaponAt(
                        ref catalog.Blob.Value.DefinitionAt(launch.Graph.OwnerDefinitionIndex.BlobArrayIndex),
                        state.WeaponSlot).ProjectileRootIndex) &&
                    spatialIndex.TryGetEntity(state.SourceEntityId, out Entity source))
                {
                    ref C3GameplayDefinitionBlob definition = ref catalog.Blob.Value.DefinitionAt(launch.Graph.OwnerDefinitionIndex.BlobArrayIndex);
                    ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(ref definition, state.WeaponSlot);
                    launch.Position = C3CombatShotPoints.LaunchPosition(ref definition, ref weapon, state.WeaponSlot,
                        EntityManager.GetComponentData<LocalTransform>(source), launch.Graph.Destination, state.Seed,
                        C3BuildingTurn.Of(EntityManager, source));
                    shotHeading = C3ReplicatedEvent.ShotHeading(launch.Graph.Destination.xz - launch.Position.xz);
                }
                float3 displacement = launch.Graph.Destination - launch.Position;
                if (launch.EmitShot != 0)
                    C3CombatOutbox.Emit(EntityManager, outbox, tick, C3CombatEventKind.Shot,
                        state.SourceEntityId, state.TargetEntityId, launch.Position, state.WeaponSlot, shotHeading);
                float distance = math.length(displacement.xz);
                float2 direction = math.normalizesafe(displacement.xz, new float2(0, 1));
                state.Velocity = float3.zero;
                state.Gravity = node.Gravity;
                state.CollisionRadius = C3ProjectileFlight.CollisionRadius;
                state.SpawnTick = tick;
                state.ExpirationTick = node.LifetimeSeconds < 0 ? ulong.MaxValue :
                    tick + (ulong)math.ceil(node.LifetimeSeconds * 32);
                var random = new Unity.Mathematics.Random(state.Seed);
                bool launched = true;
                switch (node.Propagation)
                {
                    case C3ProjectilePropagation.Angle:
                        float angle = math.radians(node.Angle);
                        float denominator = 2 * (distance * math.tan(angle) - displacement.y);
                        launched = denominator > 0 && distance > 0;
                        if (launched)
                        {
                            float horizontalSpeed = math.sqrt(node.Gravity * distance * distance / denominator);
                            state.Velocity = new float3(direction.x * horizontalSpeed,
                                horizontalSpeed * math.tan(angle), direction.y * horizontalSpeed);
                        }
                        break;
                    case C3ProjectilePropagation.Fly:
                        launched = distance > 0 && node.Speed > 0;
                        if (launched)
                        {
                            float seconds = distance / node.Speed;
                            state.Velocity = new float3(direction.x * node.Speed,
                                displacement.y / seconds + node.Gravity * seconds * 0.5f, direction.y * node.Speed);
                        }
                        break;
                    case C3ProjectilePropagation.Random:
                        state.Velocity = new float3(random.NextFloat(-1f, 1f), random.NextFloat(),
                            random.NextFloat(-1f, 1f)) * node.Speed;
                        state.CollisionPolicy = C3ProjectileCollisionPolicy.None;
                        break;
                    case C3ProjectilePropagation.Debris:
                        state.Velocity = C3DeathExplosions.DebrisVelocity(state.Seed, node.Speed);
                        state.CollisionPolicy = C3ProjectileCollisionPolicy.None;
                        break;
                    case C3ProjectilePropagation.Simulated:
                        state.WeaponKind = C3WeaponKind.None;
                        state.CollisionPolicy = C3ProjectileCollisionPolicy.None;
                        break;
                    case C3ProjectilePropagation.SlightUp:
                    case C3ProjectilePropagation.Immediate:
                        state.CollisionPolicy = C3ProjectileCollisionPolicy.None;
                        state.Gravity = 0;
                        break;
                }
                if (!launched)
                {
                    state.CollisionPolicy = C3ProjectileCollisionPolicy.None;
                    state.Gravity = 0;
                }
                // A zero-energy infinite throw dispatches OnStopEvent at its
                // next progress step. Finite nodes retain their scheduled timer.
                if (math.lengthsq(state.Velocity) == 0 && node.LifetimeSeconds < 0 &&
                    node.Propagation != C3ProjectilePropagation.Simulated)
                    state.ExpirationTick = tick + 1;
                state.Seed = random.state;
                if (node.LifetimeSeconds == 0)
                {
                    // The impact and its children retain a stable projectile ID,
                    // but no entity survives this tick to move or replicate.
                    ExplodeGraphProjectile(AllocateProjectileId(), launch.Graph, state, state.TargetEntityId,
                        AllowsDirectDamage(node.Propagation, state.TargetEntityId, spatialIndex),
                        launch.Position, tick, outbox, spatialIndex);
                }
                else
                    CreateGraphProjectile(state, launch.Graph, launch.Position, tick);
            }
        }

        private ulong AllocateProjectileId() => C3ObjectSpawner.AllocateId(entityIds).Value;

        private Entity CreateGraphProjectile(C3ProjectileState state, C3ProjectileGraphRuntime graph,
            float3 position, ulong tick)
        {
            var propagation = gameplayCatalog.Blob.Value.Projectiles[graph.NodeIndex].Propagation;
            if (propagation is C3ProjectilePropagation.Simulated or C3ProjectilePropagation.Debris)
            {
                fragmentLaunches.Add(new FragmentLaunch { State = state, Graph = graph, Position = position });
                return Entity.Null;
            }
            ulong id = AllocateProjectileId();
            state.OwnerDefinition = graph.OwnerDefinitionIndex;
            Entity entity = EntityManager.CreateEntity(graphArchetype);
            quaternion rotation = C3ProjectileFlight.Rotation(state.Velocity);
            EntityManager.SetComponentData(entity, new WorldEntityIdentity { Id = new WorldEntityId(id) });
            EntityManager.SetComponentData(entity, new C3NavigationObstacleOwnerIdentity { StableId = id });
            EntityManager.SetComponentData(entity, LocalTransform.FromPositionRotation(position, rotation));
            EntityManager.SetComponentData(entity, state);
            EntityManager.SetComponentData(entity, graph);
            EntityManager.SetComponentData(entity, new C3ReplicatedProjectileState
            {
                Revision = new C3TrackRevision(1), Tick = tick, Position = position,
                Value = C3ReplicatedProjectileFlight.Of(state)
            });
            EntityManager.SetComponentEnabled<C3ProjectileReplication>(entity, false);
            return entity;
        }

        private int NodeDamage(ref C3ProjectileNodeBlob node, C3ProjectileGraphRuntime graph,
            in C3ProjectileState state, ref C3NationUnitCatalogBlob catalog) => node.UseOwnerDamage != 0
            ? OwnerWeaponDamage(graph, state, ref catalog)
            : node.Damage;

        // The owner's researched weapon damage, read at impact.
        private int OwnerWeaponDamage(C3ProjectileGraphRuntime graph, in C3ProjectileState state,
            ref C3NationUnitCatalogBlob catalog)
        {
            ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(
                ref catalog.DefinitionAt(graph.OwnerDefinitionIndex.BlobArrayIndex), state.WeaponSlot);
            return C3ResearchStatsTable.Get(researchStats,
                    state.SourceOwnerSlot,
                    graph.OwnerDefinitionIndex)
                .Weapon(weapon.SourceSlot).Damage(weapon.Definition.Value.Damage);
        }

        private bool AllowsDirectDamage(C3ProjectilePropagation propagation, ulong targetId, C3UnitSpatialIndex spatialIndex)
        {
            if (!spatialIndex.TryGetEntity(targetId, out Entity target)) return false;
            var index = EntityManager.GetComponentData<C3NationUnitIndex>(target);
            var catalog = SystemAPI.GetSingleton<C3NationUnitCatalogReference>();
            bool building = (catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex).Capabilities & C3GameplayCapabilityFlags.Building) != 0;
            return !building || Targetable(propagation);
        }

        private static bool Targetable(C3ProjectilePropagation propagation) => propagation is
            C3ProjectilePropagation.Immediate or C3ProjectilePropagation.Fly or C3ProjectilePropagation.Angle or
            C3ProjectilePropagation.Random or C3ProjectilePropagation.Simulated;

        private void ExplodeProjectile(Entity projectile, ulong projectileId, C3ProjectileState state, ulong targetId,
            bool direct, float3 position, ulong tick, Entity outbox, C3UnitSpatialIndex spatialIndex)
        {
            if (!EntityManager.HasComponent<C3ProjectileGraphRuntime>(projectile))
            {
                ApplyImpact(projectileId, state, targetId, direct, position, tick, outbox, spatialIndex);
                return;
            }
            var graph = EntityManager.GetComponentData<C3ProjectileGraphRuntime>(projectile);
            ExplodeGraphProjectile(projectileId, graph, state, targetId, direct, position, tick, outbox, spatialIndex);
        }

        private void ExplodeGraphProjectile(ulong projectileId, C3ProjectileGraphRuntime graph,
            C3ProjectileState state, ulong targetId, bool direct, float3 position, ulong tick,
            Entity outbox, C3UnitSpatialIndex spatialIndex)
        {
            var catalog = SystemAPI.GetSingleton<C3NationUnitCatalogReference>();
            ref C3ProjectileNodeBlob node = ref catalog.Blob.Value.Projectiles[graph.NodeIndex];
            state.Damage = NodeDamage(ref node, graph, state, ref catalog.Blob.Value);
            if (state.Damage == 0 && node.Propagation == C3ProjectilePropagation.Immediate &&
                node.LifetimeSeconds == 0 &&
                catalog.Blob.Value.DefinitionAt(graph.OwnerDefinitionIndex.BlobArrayIndex).WeaponCount > 0 &&
                graph.NodeIndex ==
                C3CombatDefinitions.WeaponAt(
                    ref catalog.Blob.Value.DefinitionAt(graph.OwnerDefinitionIndex.BlobArrayIndex),
                    state.WeaponSlot).ProjectileRootIndex)
            {
                state.Damage = OwnerWeaponDamage(graph, state, ref catalog.Blob.Value);
            }
            state.TargetEntityId = targetId;
            // Flying fragments have already resolved their landing in the Burst pass.
            if (node.Propagation is C3ProjectilePropagation.Simulated or C3ProjectilePropagation.Debris)
                state.Damage = 0;
            byte material = ApplyImpact(projectileId, state, targetId,
                direct && AllowsDirectDamage(node.Propagation, targetId, spatialIndex), position, tick, outbox, spatialIndex);
            QueueGraphChildren(projectileId, state, graph, position, material,
                custom: false, spatialIndex, ref catalog.Blob.Value);
        }

        private void QueueGraphChildren(ulong parentId, C3ProjectileState state, C3ProjectileGraphRuntime graph,
            float3 position, byte material, bool custom, C3UnitSpatialIndex spatialIndex,
            ref C3NationUnitCatalogBlob catalog)
        {
            ref C3ProjectileNodeBlob node = ref catalog.Projectiles[graph.NodeIndex];
            var random = new Unity.Mathematics.Random(state.Seed);
            bool hasTarget = spatialIndex.TryGetEntity(state.TargetEntityId, out Entity target);
            bool deadTarget = hasTarget && !EntityManager.GetComponentData<C3LifeState>(target).IsAlive;
            bool livingTarget = hasTarget && !deadTarget;
            var terrain = terrains.GetSingleton<C3CombatTerrain>();
            float raisedHeight = math.max(position.y, C3CombatMath.SurfaceHeight(ref terrain.Blob.Value,
                navigation.TryGetSingleton(out C3NavigationMap walkways) ? walkways.Blob : default, position.xz) + 0.0025f);
            for (int group = 0; group < 2; group++)
            {
                ref C3ProjectileChildrenBlob children = ref (group == 0
                    ? ref node.CustomExplosions[material] : ref node.Children);
                if (children.Nodes.Length == 0) continue;
                int count = random.NextInt(children.Minimum, children.Maximum + 1);
                for (int index = 0; index < count; index++)
                {
                    int childIndex = children.Nodes[random.NextInt(children.Nodes.Length)];
                    C3ProjectilePropagation propagation = catalog.Projectiles[childIndex].Propagation;
                    bool direct = livingTarget && (group == 0 || custom ? Targetable(propagation) :
                        propagation is not C3ProjectilePropagation.Debris and not C3ProjectilePropagation.SlightUp);
                    GraphMode mode = direct ? (custom ? GraphMode.Direct : GraphMode.Custom) : GraphMode.Spawn;
                    C3ProjectileState childState = state;
                    childState.Seed = random.NextUInt(1, uint.MaxValue);
                    childState.PendingDestroy = 0;
                    childState.ProgressRemainder = 0;
                    childState.Landed = 0;
                    if (propagation == C3ProjectilePropagation.Debris) childState.TargetEntityId = 0;
                    var childGraph = graph;
                    childGraph.NodeIndex = childIndex;
                    float3 childPosition = position;
                    if (mode == GraphMode.Spawn && propagation != C3ProjectilePropagation.SlightUp &&
                        propagation != C3ProjectilePropagation.Simulated && propagation != C3ProjectilePropagation.Stand)
                        childPosition.y = raisedHeight;
                    graphWork.Enqueue(new GraphWork
                    {
                        ParentId = parentId, Mode = mode,
                        Launch = new C3ProjectileLaunchRequest { State = childState, Graph = childGraph, Position = childPosition }
                    });
                }
            }
            for (int index = 0; index < node.SyncNodes.Length; index++)
            {
                int childIndex = node.SyncNodes[index];
                var childGraph = graph;
                childGraph.NodeIndex = childIndex;
                var childState = state;
                childState.Seed = random.NextUInt(1, uint.MaxValue);
                childState.PendingDestroy = 0;
                childState.ProgressRemainder = 0;
                childState.Landed = 0;
                graphWork.Enqueue(new GraphWork
                {
                    Sync = true,
                    Launch = new C3ProjectileLaunchRequest { State = childState, Graph = childGraph, Position = position }
                });
            }
        }
    }
}
