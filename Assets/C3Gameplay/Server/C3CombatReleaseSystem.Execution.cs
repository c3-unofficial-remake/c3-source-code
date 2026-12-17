// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using System;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatReleaseSystem
    {
        private struct ReadyRelease
        {
            public Entity Entity;
            public Entity Target;
            public float3 Destination;
        }

        // Releases run in queue order in Burst: one pass checks them and
        // queues the weapon debits, the owner resolves the debits, and a
        // second pass emits what was released.
        private void ExecuteReleases(
            NativeList<Entity> attackers,
            BlobAssetReference<C3NationUnitCatalogBlob> catalog,
            Entity outbox,
            C3SimulationClock clock)
        {
            using NativeArray<Entity> playerEntities = players.ToEntityArray(Allocator.Temp);
            playersBySlot.Clear();
            foreach (Entity player in playerEntities)
                playersBySlot.Add(EntityManager.GetComponentData<C3PlayerResourceLedger>(player).PlayerSlot, player);
            readyReleases.Clear();
            CreateReleaseJob(attackers, catalog, outbox, clock, emit: false).Run();
            if (readyReleases.Length == 0) return;
            C3WorldCatalogs content = C3WorldCatalogAccess.Get(EntityManager);
            World.GetExistingSystemManaged<C3PlayerResourceSystem>()
                .ResolveWeaponDebits(playerEntities, content, clock.Tick);
            // The debits ran managed code on the world: fresh lookups.
            CreateReleaseJob(attackers, catalog, outbox, clock, emit: true).Run();
        }

        private ReleaseJob CreateReleaseJob(
            NativeList<Entity> attackers,
            BlobAssetReference<C3NationUnitCatalogBlob> catalog,
            Entity outbox,
            C3SimulationClock clock,
            bool emit) => new()
            {
                Emit = emit,
                Attackers = attackers.AsArray(),
                Ready = readyReleases,
                PlayersBySlot = playersBySlot,
                Catalog = catalog,
                HasTerrain = SystemAPI.TryGetSingleton(out C3CombatTerrain terrain),
                Terrain = terrain.Blob,
                Walkways = SystemAPI.TryGetSingleton(out C3NavigationMap walkways) ? walkways.Blob : default,
                EntitiesById = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index.EntitiesById,
                Research = SystemAPI.TryGetSingleton(out C3ResearchStatsTable researchTable) &&
                    researchTable.Stats.IsCreated ? researchTable.Stats : noResearch,
                Diplomacy = diplomacy,
                Clock = clock,
                Queues = C3CombatWorkQueueLookups.Create(ref CheckedStateRef, outbox),
                Cooldowns = GetComponentLookup<C3UnitAttackCooldown>(),
                Volleys = GetComponentLookup<C3WeaponVolley>(),
                Orders = GetBufferLookup<C3UnitOrder>(true),
                ActivityRequests = GetBufferLookup<C3ActivityRequest>(),
                HealthRequests = GetBufferLookup<C3HealthRequest>(),
                CombatReplication = GetComponentLookup<C3CombatReplication>(),
                Runtimes = GetComponentLookup<C3CombatRuntime>(),
                DefinitionIndices = GetComponentLookup<C3NationUnitIndex>(true),
                Health = GetComponentLookup<C3Health>(true),
                Randoms = GetComponentLookup<C3CombatRandom>(true),
                Activities = GetComponentLookup<C3UnitActivity>(true),
                Life = GetComponentLookup<C3LifeState>(true),
                Transforms = GetComponentLookup<LocalTransform>(true),
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                ResearchHosts = GetComponentLookup<C3ResearchHostState>(true),
                WallPieces = GetComponentLookup<C3WallPiece>(true),
                WeaponDebits = GetBufferLookup<C3WeaponDebitRequest>(),
                Events = GetBufferLookup<C3CombatEvent>(),
                Damage = GetBufferLookup<C3DamageRequest>(),
                Launches = GetBufferLookup<C3ProjectileLaunchRequest>()
            };

        [BurstCompile]
        private struct ReleaseJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Attackers;
            public NativeList<ReadyRelease> Ready;
            public bool Emit;
            [ReadOnly] public NativeHashMap<uint, Entity> PlayersBySlot;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public bool HasTerrain;
            [ReadOnly] public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Walkways;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            [ReadOnly] public NativeParallelHashMap<ulong, C3DefinitionResearch> Research;
            [ReadOnly] public C3DiplomacySnapshot Diplomacy;
            public C3SimulationClock Clock;
            public C3CombatWorkQueueLookups Queues;
            public ComponentLookup<C3UnitAttackCooldown> Cooldowns;
            public ComponentLookup<C3WeaponVolley> Volleys;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            public BufferLookup<C3ActivityRequest> ActivityRequests;
            public BufferLookup<C3HealthRequest> HealthRequests;
            public ComponentLookup<C3CombatReplication> CombatReplication;
            public ComponentLookup<C3CombatRuntime> Runtimes;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3CombatRandom> Randoms;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3ResearchHostState> ResearchHosts;
            [ReadOnly] public ComponentLookup<C3WallPiece> WallPieces;
            public BufferLookup<C3WeaponDebitRequest> WeaponDebits;
            public BufferLookup<C3CombatEvent> Events;
            public BufferLookup<C3DamageRequest> Damage;
            public BufferLookup<C3ProjectileLaunchRequest> Launches;

            public void Execute()
            {
                if (Emit) EmitReleases();
                else CheckReleases();
            }

            private void CheckReleases()
            {
                ulong tick = Clock.Tick;
                ref C3NationUnitCatalogBlob catalog = ref Catalog.Value;
                foreach (Entity entity in Attackers)
                {
                    C3CombatRuntime runtime = Runtimes[entity];

                    ref C3GameplayDefinitionBlob definition = ref Definition(
                        entity,
                        ref catalog);
                    ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(
                        ref definition,
                        runtime.WeaponSlot);
                    Entity target = Entity.Null;
                    bool pointAttack = runtime.TargetEntityId == 0;
                    bool targetGone = !pointAttack &&
                        (!EntitiesById.TryGetValue(runtime.TargetEntityId, out target) || !Life[target].IsAlive);
                    if (runtime.Phase == C3CombatPhase.Recovering && runtime.AnimationSequenceComplete == 0)
                    {
                        // A killing hit's clip plays on while the decision
                        // looks for the next target beside the body.
                        Queues.MarkDecision(entity);
                        Queues.MarkRelease(entity);
                        continue;
                    }
                    if (runtime.Phase == C3CombatPhase.Recovering)
                    {
                        // The attack step at the cycle's end: unless the next
                        // attack follows at once (the pause is over and the
                        // target still stands), a weapon whose cycle ends off
                        // the ready stance goes down (C3WeaponMountDefinition).
                        if (weapon.KeepsReadyStance == 0 && runtime.ReadySlot != 0 &&
                            (Cooldowns[entity].ReadyTick > tick || !HasActiveAttackOrder(entity, runtime) ||
                             targetGone))
                        {
                            // The idle branch switches straight to idle;
                            // unprepare belongs to leaving the stance to walk.
                            runtime.LoweredSlot = runtime.ReadySlot;
                            runtime.ReadySlot = 0;
                            Runtimes[entity] = runtime;
                            MarkCombatReplication(entity, tick);
                        }
                        if (targetGone)
                        {
                            CancelRelease(entity, runtime, tick);
                            continue;
                        }
                        if (ActivityRequests.HasBuffer(entity))
                            ActivityRequests[entity].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Idle });
                        Queues.MarkDecision(entity);
                        continue;
                    }

                    // A swing whose order was replaced still releases at its
                    // own target under the next attack order; under any other
                    // order, or with its target gone, the frame passes without
                    // a shot and the clip plays on to the stance it ends on, as
                    // the original never interrupts an attack.
                    if (!Orders.HasBuffer(entity) || !C3UnitOrderAccess.TryGet(Orders[entity], out C3UnitOrder head))
                    {
                        CancelRelease(entity, runtime, tick);
                        continue;
                    }
                    if (head.Kind is not (C3UnitOrderKind.Attack or C3UnitOrderKind.AttackPoint) || targetGone)
                    {
                        runtime.Phase = C3CombatPhase.Recovering;
                        runtime.ReleaseState = C3CombatReleaseState.Released;
                        runtime.ReleaseTick = runtime.EndTick = tick;
                        runtime.ReadySlot = (byte)(runtime.WeaponSlot + 1);
                        Runtimes[entity] = runtime;
                        MarkCombatReplication(entity, tick);
                        if (runtime.AnimationSequenceComplete == 0) Queues.MarkRelease(entity);
                        continue;
                    }

                    if (!Life[entity].IsAlive ||
                        (pointAttack && weapon.ProjectileRootIndex < 0))
                    {
                        FailRelease(entity, runtime, tick);
                        continue;
                    }

                    float3 destination = pointAttack
                        ? new float3(runtime.TargetPoint.x, SurfaceHeight(runtime.TargetPoint), runtime.TargetPoint.y)
                        : Transforms[target].Position;
                    if (weapon.Definition.Value.Kind == C3WeaponKind.Heal &&
                        !CanHealTarget(entity, target))
                    {
                        FailRelease(entity, runtime, tick);
                        continue;
                    }

                    // The original fires once the frame is reached while the
                    // target stands, wherever it has moved and whoever owns it
                    // by then. The weapon was chosen for this target's material.
                    if (!pointAttack &&
                        (weapon.AttackMask & Definition(target, ref catalog).MaterialMask) == 0)
                    {
                        FailRelease(entity, runtime, tick);
                        continue;
                    }

                    // Only a ship keeps measuring its range while the attack
                    // plays, and drops the shot once the target leaves it.
                    if (definition.ExplosionMedium == C3ExplosionMedium.Ship && OutOfShipRange(entity, ref definition,
                            ref weapon, pointAttack, target, destination, ref catalog))
                    {
                        FailRelease(entity, runtime, tick);
                        continue;
                    }

                    uint owner = Owners[entity].SlotId.Value;
                    if (!PlayersBySlot.TryGetValue(owner, out Entity player))
                    {
                        FailRelease(entity, runtime, tick);
                        continue;
                    }
                    if (!pointAttack && !C3WeaponKinds.IsMelee(weapon.Definition.Value.Kind))
                        destination = C3CombatMath.AimPoint(Transforms[target],
                            ref Definition(target, ref catalog), C3CombatMath.UnitFraction(C3CombatMath.Seed(
                                Identities[entity].Id.Value ^ (tick * 0x9e3779b97f4a7c15UL))),
                            WallPieces.HasComponent(target) ? WallPieces[target].Sprite : -1);
                    WeaponDebits[player].Add(new C3WeaponDebitRequest
                    {
                        Source = entity,
                        WeaponSlot = runtime.WeaponSlot
                    });
                    Ready.Add(new ReadyRelease { Entity = entity, Target = target, Destination = destination });
                }
            }

            private void EmitReleases()
            {
                ulong tick = Clock.Tick;
                ref C3NationUnitCatalogBlob catalog = ref Catalog.Value;
                foreach (ReadyRelease release in Ready)
                {
                    Entity entity = release.Entity;
                    Entity target = release.Target;
                    float3 destination = release.Destination;
                    C3CombatRuntime runtime = Runtimes[entity];
                    ref C3GameplayDefinitionBlob definition = ref Definition(entity, ref catalog);
                    ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(ref definition, runtime.WeaponSlot);
                    LocalTransform source = Transforms[entity];
                    ulong sourceId = Identities[entity].Id.Value;
                    C3WeaponResearch weaponResearch = WeaponResearch(entity, ref weapon);
                    if (weapon.Definition.Value.Kind == C3WeaponKind.Heal)
                    {
                        HealthRequests[target].Add(
                            new C3HealthRequest { DeltaHitPoints = weaponResearch.Damage(weapon.Definition.Value.Damage) });
                    }
                    else if (runtime.TargetEntityId != 0 && weapon.Propagation == C3WeaponPropagation.Immediate)
                    {
                        Damage[Queues.Outbox].Add(new C3DamageRequest
                        {
                            Tick = tick,
                            SourceEntityId = sourceId,
                            TargetEntityId = runtime.TargetEntityId,
                            WeaponKind = weapon.Definition.Value.Kind,
                            RawDamage = weaponResearch.Damage(weapon.Definition.Value.Damage),
                            Position = destination
                        });
                        if (!C3WeaponKinds.IsMelee(weapon.Definition.Value.Kind))
                        {
                            // The original hosts an immediate weapon's fx_shot at
                            // the unit root; the effect's own offset places it at
                            // the muzzle.
                            EmitEvent(tick, C3CombatEventKind.Shot, sourceId, runtime.TargetEntityId,
                                C3CombatShotPoints.RootPosition(source), runtime.WeaponSlot, 0);
                        }
                        else
                        {
                            // The sabre or pike sound of the blow.
                            EmitEvent(tick, C3CombatEventKind.MeleeRelease, sourceId, 0,
                                source.Position, runtime.WeaponSlot, 0);
                        }

                        if (!C3WeaponKinds.IsMelee(weapon.Definition.Value.Kind))
                            EmitEvent(tick, C3CombatEventKind.Impact, sourceId, runtime.TargetEntityId,
                                destination, runtime.WeaponSlot,
                                (uint)Definition(target, ref catalog).ExplosionMedium);
                    }
                    else if (!SpawnProjectile(entity, runtime, ref weapon, source, destination,
                                 weaponResearch.DispersionFactor, sourceId, tick))
                    {
                        FailRelease(entity, runtime, tick);
                        continue;
                    }

                    runtime.Phase = C3CombatPhase.Recovering;
                    runtime.ReleaseState = C3CombatReleaseState.Released;
                    runtime.ReleaseTick = tick;
                    runtime.ReadySlot = (byte)(runtime.WeaponSlot + 1);
                    runtime.UnprepareSlot = 0;
                    runtime.UnprepareStartTick = 0;
                    runtime.UnprepareEndTick = 0;
                    ulong recovery = RecoveryTicks(entity, ref weapon, weaponResearch);
                    // A volley's shots follow a tick apart, and the one after
                    // its count starts the pause and the next volley.
                    if (weapon.Definition.Value.Volley > 0 && Volleys.HasComponent(entity))
                    {
                        C3WeaponVolley volley = Volleys[entity];
                        volley.Shots = volley.Shots < weapon.Definition.Value.Volley ? (ushort)(volley.Shots + 1) : (ushort)0;
                        if (volley.Shots != 0) recovery = 1;
                        Volleys[entity] = volley;
                    }
                    runtime.EndTick = tick + recovery;
                    Runtimes[entity] = runtime;
                    Cooldowns[entity] = new C3UnitAttackCooldown { LastReleaseTick = tick, ReadyTick = runtime.EndTick };
                    MarkCombatReplication(entity, tick);
                    if (runtime.AnimationSequenceComplete == 0)
                    {
                        Queues.MarkRelease(entity);
                    }
                    else
                    {
                        if (ActivityRequests.HasBuffer(entity))
                            ActivityRequests[entity].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Idle });
                        Queues.MarkDecision(entity);
                    }
                }
            }

            private bool OutOfShipRange(Entity entity, ref C3GameplayDefinitionBlob definition,
                ref C3WeaponMountBlob weapon, bool pointAttack, Entity target, float3 destination,
                ref C3NationUnitCatalogBlob catalog)
            {
                LocalTransform source = Transforms[entity];
                C3CombatRandom random = Randoms[entity];
                float distance = C3CombatMath.HorizontalDistance(source.Position, destination);
                float maximumRange = C3CombatDefinitions.EffectiveMaximumRange(
                    ref weapon.Definition.Value,
                    Activities[entity].Kind == C3UnitActivityKind.Idle,
                    random.Seed,
                    WeaponResearch(entity, ref weapon).RangeFactor,
                    source.Position.y - destination.y,
                    (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0,
                    random.StandingSeconds,
                    !pointAttack && Definition(target, ref catalog).Usage == C3ObjectUsage.WeakWall);
                return distance < weapon.Definition.Value.MinimumRange || distance > maximumRange;
            }

            private float SurfaceHeight(float2 point)
            {
                if (!HasTerrain)
                    throw new InvalidOperationException("A point attack needs the combat terrain.");
                return C3CombatMath.SurfaceHeight(ref Terrain.Value, Walkways, point);
            }

            // The owner's research on this weapon.
            private C3WeaponResearch WeaponResearch(Entity entity, ref C3WeaponMountBlob weapon) =>
                C3ResearchStatsTable.Get(Research, Owners[entity].SlotId.Value, DefinitionIndices[entity])
                    .Weapon(weapon.SourceSlot);

            // The researched weapon pause times the host's individual attack rate.
            private ulong RecoveryTicks(Entity entity, ref C3WeaponMountBlob weapon, in C3WeaponResearch weaponResearch)
            {
                float factor = weaponResearch.PauseFactor;
                if (ResearchHosts.HasComponent(entity) && weapon.Definition.Value.RecoveryTicks > 0)
                    factor *= ResearchHosts[entity].AttackRate;
                return factor == 1
                    ? checked((ulong)weapon.Definition.Value.RecoveryTicks)
                    : checked((ulong)math.max(0, (int)math.round(weapon.Definition.Value.RecoveryTicks * factor)));
            }

            private bool CanHealTarget(Entity source, Entity target)
            {
                if (!Health.HasComponent(target) ||
                    !HealthRequests.HasBuffer(target))
                {
                    return false;
                }

                C3Health targetHealth = Health[target]
                    .ApplyRequests(HealthRequests[target]);
                if (targetHealth.CurrentHitPoints >= targetHealth.MaximumHitPoints)
                {
                    return false;
                }

                return !Diplomacy.IsHostile(Owners[source].SlotId.Value, Owners[target].SlotId.Value);
            }

            private bool HasActiveAttackOrder(Entity entity, in C3CombatRuntime runtime)
            {
                return Orders.HasBuffer(entity) &&
                    C3UnitOrderAccess.TryGet(Orders[entity], out C3UnitOrder order) &&
                    order.Kind == (runtime.TargetEntityId == 0 ? C3UnitOrderKind.AttackPoint : C3UnitOrderKind.Attack) &&
                    (runtime.TargetEntityId == 0
                        ? math.all(order.Destination == runtime.TargetPoint)
                        : order.TargetEntityId == runtime.TargetEntityId);
            }

            private void CancelRelease(Entity entity, C3CombatRuntime runtime, ulong tick)
            {
                runtime.Phase = C3CombatPhase.Idle;
                runtime.ReleaseState = C3CombatReleaseState.None;
                runtime.TargetEntityId = 0;
                runtime.TargetPoint = default;
                runtime.StartTick = 0;
                runtime.ReleaseTick = 0;
                runtime.EndTick = 0;
                runtime.AnimationReleaseReached = 0;
                runtime.AnimationSequenceComplete = 1;
                Runtimes[entity] = runtime;
                MarkCombatReplication(entity, tick);
                Queues.MarkDecision(entity);
            }

            private bool SpawnProjectile(
                Entity source,
                in C3CombatRuntime runtime,
                ref C3WeaponMountBlob weapon,
                in LocalTransform sourceTransform,
                float3 destination,
                float dispersionFactor,
                ulong sourceId,
                ulong tick)
            {
                if (weapon.ProjectileRootIndex < 0)
                {
                    return false;
                }

                ulong seedValue = sourceId ^ (tick * 0x9e3779b97f4a7c15UL);
                uint seed = C3CombatMath.Seed(seedValue);
                // The root node starts at the unit root; the graph adds the shot
                // point to the nodes that use it (C3CombatProjectileGraph).
                float3 launchPosition = C3CombatShotPoints.RootPosition(sourceTransform);
                destination = C3CombatShotPoints.Scatter(sourceTransform.Position, destination,
                    weapon.Definition.Value.Dispersion * dispersionFactor, ref seed);
                ulong directTarget = 0;
                if (runtime.TargetEntityId != 0 && weapon.ProjectileUsesOwnerDamage != 0 &&
                    EntitiesById.TryGetValue(runtime.TargetEntityId, out Entity target) &&
                    (Catalog.Value.DefinitionAt(DefinitionIndices[target].BlobArrayIndex).Capabilities &
                        C3GameplayCapabilityFlags.Building) != 0)
                    directTarget = runtime.TargetEntityId;
                Launches[Queues.Outbox].Add(new C3ProjectileLaunchRequest
                {
                    Position = launchPosition,
                    EmitShot = 1,
                    Graph = new C3ProjectileGraphRuntime
                    {
                        NodeIndex = weapon.ProjectileRootIndex,
                        OwnerDefinitionIndex = DefinitionIndices[source],
                        Destination = destination
                    },
                    State = new C3ProjectileState
                    {
                        SourceEntityId = sourceId,
                        TargetEntityId = directTarget,
                        SourceOwnerSlot = Owners[source].SlotId.Value,
                        WeaponSlot = runtime.WeaponSlot,
                        WeaponKind = weapon.Definition.Value.Kind,
                        AttackMask = weapon.AttackMask,
                        Seed = seed
                    }
                });
                return true;
            }

            private void FailRelease(Entity entity, C3CombatRuntime runtime, ulong tick)
            {
                runtime.Phase = C3CombatPhase.Recovering;
                runtime.ReleaseState = C3CombatReleaseState.Failed;
                runtime.ReleaseTick = 0;
                runtime.EndTick = tick + C3AuthoredTime.AuthoredFramesPerSecond;
                // The callback has already run. Keep any post-callback ACL
                // segments and carried actor credit intact while the failure
                // recovery cooldown runs.
                Runtimes[entity] = runtime;
                Cooldowns[entity] = new C3UnitAttackCooldown { ReadyTick = runtime.EndTick };
                if (ActivityRequests.HasBuffer(entity))
                    ActivityRequests[entity].Add(new C3ActivityRequest { Kind = C3UnitActivityKind.Idle });
                MarkCombatReplication(entity, tick);
                Queues.MarkDecision(entity);
            }

            private void EmitEvent(ulong tick, C3CombatEventKind kind, ulong sourceEntityId, ulong targetEntityId,
                float3 position, byte weaponSlot, uint data)
            {
                Events[Queues.Outbox].Add(new C3CombatEvent
                {
                    Tick = tick,
                    Kind = kind,
                    SourceEntityId = sourceEntityId,
                    TargetEntityId = targetEntityId,
                    Position = position,
                    WeaponSlot = weaponSlot,
                    Data = data
                });
            }

            private void MarkCombatReplication(Entity entity, ulong tick)
            {
                if (!CombatReplication.HasComponent(entity))
                {
                    return;
                }

                CombatReplication.SetComponentEnabled(entity, true);
            }

            private ref C3GameplayDefinitionBlob Definition(
                Entity entity,
                ref C3NationUnitCatalogBlob catalog)
            {
                C3NationUnitIndex index = DefinitionIndices[entity];
                if (!index.IsResolved || index.BlobArrayIndex >=
                    catalog.NationUnits.Length)
                {
                    throw new InvalidOperationException(
                        "A combat entity has an invalid gameplay definition.");
                }

                return ref catalog.DefinitionAt(index.BlobArrayIndex);
            }
        }
    }
}
