// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    public partial class C3CombatTurnSystem
    {
        private readonly HashSet<Entity> shotCandidates = new();
        private readonly Dictionary<uint, C3PlayerResourceLedger> shotLedgers = new();
        private readonly Dictionary<uint, C3PlayerEconomyState> shotEconomies = new();
        private EntityQuery shotBlockers;
        private NativeList<ShotObstacle> shotObstacles = new(Allocator.Persistent);
        private NativeParallelMultiHashMap<int2, int> shotObstacleCells = new(256, Allocator.Persistent);
        private static readonly ProfilerMarker ShotBlockersMarker = new("C3.Combat.ShotBlockers");
        private readonly Dictionary<(uint, C3NationUnitId, C3NationUnitId), ulong> obstacleNotices = new();
        // Whether an owner can pay a weapon this tick, by AffordKey.
        private NativeHashMap<ulong, bool> affordableWeapons = new(16, Allocator.Persistent);
        private NativeReference<int> gateStop = new(Allocator.Persistent);

        public string SnapshotSection => "combat-turns";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            C3MatchCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Match;
            List<SavedObstacleNotice> rows = new(obstacleNotices.Count);
            foreach (var notice in obstacleNotices)
            {
                rows.Add(new SavedObstacleNotice
                {
                    Owner = notice.Key.Item1,
                    Shooter = catalog.Index(notice.Key.Item2),
                    Blocker = catalog.Index(notice.Key.Item3),
                    Tick = notice.Value
                });
            }

            writer.SortedRows("obstacle-notices", rows.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            C3MatchCatalog catalog = C3WorldCatalogAccess.Get(EntityManager).Match;
            obstacleNotices.Clear();
            foreach (SavedObstacleNotice row in reader.Rows<SavedObstacleNotice>("obstacle-notices"))
            {
                obstacleNotices[(row.Owner, catalog.Definition(row.Shooter),
                    catalog.Definition(row.Blocker))] = row.Tick;
            }
        }

        [C3SnapshotRow("combat-obstacle-notice")]
        private struct SavedObstacleNotice
        {
            public uint Owner;
            public C3NationUnitIndex Shooter;
            public C3NationUnitIndex Blocker;
            public ulong Tick;
        }

        // Gate only queued turns, before their attack animation starts. Costs
        // are not reserved: the release debits whatever is still available.
        private void CheckAttacks(BlobAssetReference<C3NationUnitCatalogBlob> blob, Entity outbox,
            NativeParallelHashMap<Entity, byte> held)
        {
            DynamicBuffer<C3CombatTurnWork> work = EntityManager.GetBuffer<C3CombatTurnWork>(outbox);
            if (work.IsEmpty) return;
            if (!C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? content)) return;
            C3UnitSpatialIndex spatial = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            C3DiplomacySnapshot diplomacy = shotDiplomacy.IsEmpty ? default :
                new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(shotDiplomacy.GetSingletonEntity(), true));
            using var blocked = new NativeArray<Entity>(work.Length, Allocator.TempJob);
            using (ShotBlockersMarker.Auto())
            {
                SnapshotShotObstacles(blob, spatial);
                if (!shotObstacles.IsEmpty)
                {
                    var check = new FindShotObstaclesJob
                    {
                        Work = work.AsNativeArray(), Obstacles = shotObstacles.AsArray(), Cells = shotObstacleCells, Blocked = blocked,
                        Catalog = blob, EntitiesById = spatial.EntitiesById, Diplomacy = diplomacy,
                        Radius = blob.Value.MaximumShotObstacleRadius, TurnQueued = GetComponentLookup<C3CombatTurnQueued>(true),
                        Runtimes = GetComponentLookup<C3CombatRuntime>(true), Life = GetComponentLookup<C3LifeState>(true),
                        Owners = GetComponentLookup<WorldEntityOwner>(true), Transforms = GetComponentLookup<LocalTransform>(true),
                        Definitions = GetComponentLookup<C3NationUnitIndex>(true)
                    };
                    if (C3SimulationDeterminism.ForceSequential(EntityManager)) check.Run(work.Length);
                    else check.Schedule(work.Length, 32).Complete();
                }
            }
            using NativeArray<C3PlayerResourceLedger> ledgers = shotPlayers.ToComponentDataArray<C3PlayerResourceLedger>(Allocator.Temp);
            shotLedgers.Clear();
            foreach (C3PlayerResourceLedger ledger in ledgers)
                shotLedgers.Add(ledger.PlayerSlot, ledger);
            shotEconomies.Clear();
            using (NativeArray<Entity> players = shotPlayers.ToEntityArray(Allocator.Temp))
                foreach (Entity player in players)
                    if (C3PlayerEconomies.Of(EntityManager).TryGet(EntityManager, player, out C3PlayerEconomyState? economy))
                        shotEconomies.Add(economy.PlayerSlot, economy);
            held.Capacity = math.max(held.Capacity, work.Length);
            affordableWeapons.Clear();
            // Burst skips the turns with nothing to gate: known affordable,
            // no friendly building in the way, no friendly fire check. It
            // stops at any other turn, which runs here in queue order.
            for (int next = 0; ; )
            {
                new GateFilterJob
                {
                    Work = work.AsNativeArray(),
                    Blocked = blocked,
                    Start = next,
                    Stop = gateStop,
                    Affordable = affordableWeapons,
                    Held = held,
                    Catalog = blob,
                    Entities = GetEntityStorageInfoLookup(),
                    TurnQueued = GetComponentLookup<C3CombatTurnQueued>(true),
                    Runtimes = GetComponentLookup<C3CombatRuntime>(true),
                    Life = GetComponentLookup<C3LifeState>(true),
                    Owners = GetComponentLookup<WorldEntityOwner>(true),
                    Definitions = GetComponentLookup<C3NationUnitIndex>(true)
                }.Run();
                int index = gateStop.Value;
                if (index >= work.Length) break;
                GateTurn(work[index].Entity, blocked[index], blob, held, content, spatial, clock, diplomacy);
                next = index + 1;
                // Notices may create event entities.
                work = EntityManager.GetBuffer<C3CombatTurnWork>(outbox);
            }
        }

        private static ulong AffordKey(uint owner, C3NationUnitIndex definition, byte slot) =>
            (ulong)owner << 32 | (ulong)(uint)definition.BlobArrayIndex << 8 | slot;

        private void GateTurn(Entity entity, Entity obstacle, BlobAssetReference<C3NationUnitCatalogBlob> blob,
            NativeParallelHashMap<Entity, byte> held, C3WorldCatalogs content, C3UnitSpatialIndex spatial,
            C3SimulationClock clock, C3DiplomacySnapshot diplomacy)
        {
            if (!EntityManager.Exists(entity) || !EntityManager.IsComponentEnabled<C3CombatTurnQueued>(entity)) return;
            C3CombatRuntime runtime = EntityManager.GetComponentData<C3CombatRuntime>(entity);
            if (runtime.Phase != C3CombatPhase.Turning ||
                !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive) return;
            uint owner = EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value;
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(EntityManager, entity);
            C3NationUnitIndex definitionIndex = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
            ref C3GameplayDefinitionBlob definition = ref blob.Value.DefinitionAt(definitionIndex.BlobArrayIndex);
            ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(ref definition, runtime.WeaponSlot);
            bool hasLedger = shotLedgers.TryGetValue(owner, out C3PlayerResourceLedger ledger);
            bool noGold = definition.RequiresGoldToAttack != 0 && (!hasLedger || ledger.Gold < 4);
            bool affordable = !noGold;
            var costs = shotEconomies.TryGetValue(owner, out var economy)
                ? C3EconomyRules.WeaponCosts(economy, content, id) : content.Economy.Get(id).WeaponCosts;
            foreach (C3WeaponResourceCost cost in costs)
            {
                if (noGold) break;
                if (cost.Slot != runtime.WeaponSlot) continue;
                affordable = cost.Enabled && (cost.Costs.Count == 0 ||
                    hasLedger && ledger.CanAfford(cost.Costs));
                break;
            }
            affordableWeapons[AffordKey(owner, definitionIndex, runtime.WeaponSlot)] = affordable;
            if (!affordable)
            {
                held.TryAdd(entity, 1);
                World.GetExistingSystemManaged<C3PlayerResourceSystem>().NoticeUnpaidShot(owner, entity, id, clock.Tick,
                    noGold ? C3GameplayEventKind.NoGoldToShoot : C3GameplayEventKind.NoCoalOrIronToShoot);
                return;
            }
            Entity target = Entity.Null;
            if (runtime.TargetEntityId != 0 && !spatial.TryGetEntity(runtime.TargetEntityId, out target)) return;
            LocalTransform source = EntityManager.GetComponentData<LocalTransform>(entity);
            float3 destination = target == Entity.Null ? new float3(runtime.TargetPoint.x, source.Position.y, runtime.TargetPoint.y) :
                EntityManager.GetComponentData<LocalTransform>(target).Position;
            DynamicBuffer<C3UnitOrder> orders = EntityManager.GetBuffer<C3UnitOrder>(entity);
            bool locked = orders.Length > 0 && (orders[0].Flags & C3UnitOrderFlags.LockedTarget) != 0;
            bool safe = target == Entity.Null || locked ||
                (weapon.Definition.Value.Kind != C3WeaponKind.Canister && weapon.Definition.Value.Kind != C3WeaponKind.Cannonball) ||
                FriendsSafe(entity, source.Position.xz, destination.xz, owner, diplomacy, ref definition, ref weapon, spatial, blob,
                    content.Rules.FriendlyFire);
            if (obstacle == Entity.Null && safe) return;
            held.TryAdd(entity, 2);
            bool blockingBuilding = obstacle != Entity.Null && content.NationUnits.TryGet(
                C3WorldCatalogAccess.IdOf(EntityManager, obstacle), out C3NationUnit blockedBy) && blockedBy.Definition.Building;
            if (orders.Length > 0 && (orders[0].Kind == C3UnitOrderKind.Attack ||
                orders[0].Kind == C3UnitOrderKind.AttackPoint && blockingBuilding))
                EntityManager.GetBuffer<C3OrderRequest>(entity).Add(new C3OrderRequest { Kind = C3OrderRequestKind.CompleteHead });
            C3UnitAttackCooldown cooldown = EntityManager.GetComponentData<C3UnitAttackCooldown>(entity);
            cooldown.ReadyTick = math.max(cooldown.ReadyTick, clock.Tick + clock.TicksPerSecond);
            EntityManager.SetComponentData(entity, cooldown);
            if (obstacle == Entity.Null) return;
            C3NationUnitId blocker = C3WorldCatalogAccess.IdOf(EntityManager, obstacle);
            var key = (owner, id, blocker);
            if (obstacleNotices.TryGetValue(key, out ulong last) && clock.Tick < last + 2UL * clock.TicksPerSecond) return;
            obstacleNotices[key] = clock.Tick;
            C3GameplayEventQueueCommands.Emit(EntityManager, new C3GameplayEvent
            {
                Tick = clock.Tick, Kind = C3GameplayEventKind.ObstaclePreventsShot,
                EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                Position = EntityManager.GetComponentData<LocalTransform>(entity).Position,
                OwnerSlot = owner, Subject = EntityManager.GetComponentData<C3NationUnitIndex>(entity),
                Other = EntityManager.GetComponentData<C3NationUnitIndex>(obstacle)
            });
        }

        [BurstCompile]
        private struct GateFilterJob : IJob
        {
            [ReadOnly] public NativeArray<C3CombatTurnWork> Work;
            [ReadOnly] public NativeArray<Entity> Blocked;
            public int Start;
            public NativeReference<int> Stop;
            [ReadOnly] public NativeHashMap<ulong, bool> Affordable;
            public NativeParallelHashMap<Entity, byte> Held;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public EntityStorageInfoLookup Entities;
            [ReadOnly] public ComponentLookup<C3CombatTurnQueued> TurnQueued;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtimes;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;

            public void Execute()
            {
                for (int index = Start; index < Work.Length; index++)
                {
                    Entity entity = Work[index].Entity;
                    if (!Entities.Exists(entity) || !TurnQueued.IsComponentEnabled(entity)) continue;
                    C3CombatRuntime runtime = Runtimes[entity];
                    if (runtime.Phase != C3CombatPhase.Turning || !Life[entity].IsAlive) continue;
                    C3NationUnitIndex definitionIndex = Definitions[entity];
                    ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAt(
                        ref Catalog.Value.DefinitionAt(definitionIndex.BlobArrayIndex), runtime.WeaponSlot);
                    bool known = Affordable.TryGetValue(AffordKey(Owners[entity].SlotId.Value, definitionIndex, runtime.WeaponSlot),
                        out bool paid);
                    // Only GateTurn records an unpaid weapon, and its notice
                    // covers this tick: the rest of its turns are just held.
                    if (known && !paid)
                    {
                        Held.TryAdd(entity, 1);
                        continue;
                    }
                    if (!known ||
                        Blocked[index] != Entity.Null ||
                        runtime.TargetEntityId != 0 &&
                        weapon.Definition.Value.Kind is C3WeaponKind.Canister or C3WeaponKind.Cannonball)
                    {
                        Stop.Value = index;
                        return;
                    }
                }

                Stop.Value = Work.Length;
            }
        }

        private struct ShotObstacle
        {
            public Entity Entity;
            public ulong Id;
            public uint Owner;
            public float3 Position;
            public quaternion InverseRotation;
            public C3ShotObstacleBounds Bounds;
            public C3UnitSpatialIndex.C3UnitSpatialCellRange Range;
            public int2 FirstCell;
        }

        private void SnapshotShotObstacles(BlobAssetReference<C3NationUnitCatalogBlob> catalog, C3UnitSpatialIndex spatial)
        {
            shotBlockers.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<C3BuildingTurn>();
            using var blockers = shotBlockers.ToEntityArray(Allocator.TempJob);
            new SnapshotShotObstaclesJob
            {
                Blockers = blockers, Catalog = catalog, Entries = spatial.Grid.entries,
                Life = GetComponentLookup<C3LifeState>(true), Poses = GetComponentLookup<LocalTransform>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true), Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Turns = GetComponentLookup<C3BuildingTurn>(true),
                Obstacles = shotObstacles, Cells = shotObstacleCells
            }.Run();
        }

        [BurstCompile]
        private struct SnapshotShotObstaclesJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Blockers;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public NativeParallelHashMap<Entity, C3UnitSpatialIndex.C3UnitSpatialEntry> Entries;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<LocalTransform> Poses;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3BuildingTurn> Turns;
            public NativeList<ShotObstacle> Obstacles;
            public NativeParallelMultiHashMap<int2, int> Cells;

            public void Execute()
            {
                Obstacles.Clear();
                Cells.Clear();
                int memberships = 0;
                foreach (Entity entity in Blockers)
                {
                    C3NationUnitIndex index = Definitions[entity];
                    if (!Entries.TryGetValue(entity, out var entry) || !Life[entity].IsAlive || !index.IsResolved) continue;
                    C3ShotObstacleBounds bounds = Catalog.Value.DefinitionAt(index.BlobArrayIndex).ShotObstacleBounds;
                    if (!bounds.IsValid) continue;
                    LocalTransform pose = Poses[entity];
                    quaternion inverse = C3CombatShotRay.OrientObstacle(in pose,
                        Turns.TryGetComponent(entity, out C3BuildingTurn turn) ? turn.Quarters : (byte)0, ref bounds);
                    int2 first = C3UnitSpatialIndex.C3UnitSpatialTarget.First(entry.Range);
                    int2 last = C3UnitSpatialIndex.C3UnitSpatialTarget.Last(entry.Range);
                    memberships += (last.x - first.x + 1) * (last.y - first.y + 1);
                    if (memberships > Cells.Capacity)
                        Cells.Capacity = math.max(memberships, Cells.Capacity * 2);
                    for (int row = first.y; row <= last.y; row++)
                    for (int column = first.x; column <= last.x; column++)
                        Cells.Add(new int2(column, row), Obstacles.Length);
                    Obstacles.Add(new ShotObstacle
                    {
                        Entity = entity, Id = entry.Id, Owner = Owners[entity].SlotId.Value,
                        Position = pose.Position, InverseRotation = inverse,
                        Bounds = bounds, Range = entry.Range, FirstCell = first
                    });
                }
            }
        }

        [BurstCompile]
        private struct FindShotObstaclesJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<C3CombatTurnWork> Work;
            [ReadOnly] public NativeArray<ShotObstacle> Obstacles;
            [ReadOnly] public NativeParallelMultiHashMap<int2, int> Cells;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity> EntitiesById;
            [ReadOnly] public ComponentLookup<C3CombatTurnQueued> TurnQueued;
            [ReadOnly] public ComponentLookup<C3CombatRuntime> Runtimes;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            public C3DiplomacySnapshot Diplomacy;
            public float Radius;
            public NativeArray<Entity> Blocked;

            public void Execute(int index)
            {
                Entity shooter = Work[index].Entity;
                if (!TurnQueued.HasComponent(shooter) || !TurnQueued.IsComponentEnabled(shooter) ||
                    !Runtimes.HasComponent(shooter) || !Life[shooter].IsAlive) return;
                var runtime = Runtimes[shooter];
                if (runtime.Phase != C3CombatPhase.Turning) return;
                ref var definition = ref Catalog.Value.DefinitionAt(Definitions[shooter].BlobArrayIndex);
                if (C3CombatDefinitions.WeaponAt(ref definition, runtime.WeaponSlot).CheckFriendlyBuildings == 0) return;
                Entity target = Entity.Null;
                if (runtime.TargetEntityId != 0 && !EntitiesById.TryGetValue(runtime.TargetEntityId, out target)) return;
                float3 start = Transforms[shooter].Position;
                float3 end = target == Entity.Null ? new float3(runtime.TargetPoint.x, start.y, runtime.TargetPoint.y) :
                    Transforms[target].Position;
                var ray = new C3CombatShotRay(start, end);
                var range = ray.Range(Radius);
                uint owner = Owners[shooter].SlotId.Value;
                float nearest = float.MaxValue;
                ulong nearestId = ulong.MaxValue;
                int2 first = C3UnitSpatialIndex.C3UnitSpatialTarget.First(range);
                int2 last = C3UnitSpatialIndex.C3UnitSpatialTarget.Last(range);
                for (int row = first.y; row <= last.y; row++)
                for (int column = first.x; column <= last.x; column++)
                {
                    int2 cell = new int2(column, row);
                    if (!Cells.TryGetFirstValue(cell, out int obstacleIndex, out var iterator)) continue;
                    do
                    {
                        var obstacle = Obstacles[obstacleIndex];
                        // A large blocker occupies several cells; test its first
                        // shared cell only, keeping the exact fine-cell broadphase.
                        if (math.any(cell != math.max(first, obstacle.FirstCell))) continue;
                        if (obstacle.Entity == shooter || Diplomacy.IsHostile(owner, obstacle.Owner) ||
                            math.any(obstacle.Range.Maximum < range.Minimum) || math.any(obstacle.Range.Minimum > range.Maximum)) continue;
                        if (!ray.Hits(in obstacle.Bounds, obstacle.Position, obstacle.InverseRotation, out float enter) ||
                            enter > nearest || enter == nearest && obstacle.Id >= nearestId) continue;
                        Blocked[index] = obstacle.Entity;
                        nearest = enter;
                        nearestId = obstacle.Id;
                    } while (Cells.TryGetNextValue(out obstacleIndex, ref iterator));
                }
            }
        }

        private bool FriendsSafe(Entity shooter, float2 start, float2 target, uint owner,
            C3DiplomacySnapshot diplomacy, ref C3GameplayDefinitionBlob definition, ref C3WeaponMountBlob weapon,
            C3UnitSpatialIndex spatial, BlobAssetReference<C3NationUnitCatalogBlob> catalog, C3FriendlyFireRule rule)
        {
            int friends = 0, enemies = 0;
            float2 direction = math.normalizesafe(target - start);
            bool canister = weapon.Definition.Value.Kind == C3WeaponKind.Canister;
            int samples = canister ? rule.CanisterSamples.Count : 1;
            for (int sample = 0; sample < samples; sample++)
            {
                float radius, distance;
                int weight = 1;
                if (canister)
                {
                    radius = rule.CanisterSamples[sample].Radius;
                    distance = rule.CanisterSamples[sample].Distance;
                    weight = rule.CanisterWeight(definition.Usage, sample);
                }
                else
                {
                    // The original uses slot zero's dispersion, not the selected slot.
                    radius = math.distance(start, target) * definition.Weapon0.Definition.Value.Dispersion * 53.3333333f / 2000f +
                        rule.ExplosionMargin(definition.Usage);
                    distance = math.distance(start, target);
                }
                float2 center = weapon.Definition.Value.Kind == C3WeaponKind.Canister ? start + direction * distance : target;
                shotCandidates.Clear();
                spatial.CollectCircle(center, radius, shotCandidates);
                foreach (Entity candidate in shotCandidates)
                {
                    if (!EntityManager.GetComponentData<C3LifeState>(candidate).IsAlive ||
                        !EntityManager.HasComponent<WorldEntityOwner>(candidate)) continue;
                    ref C3GameplayDefinitionBlob body = ref catalog.Value.DefinitionAt(
                        EntityManager.GetComponentData<C3NationUnitIndex>(candidate).BlobArrayIndex);
                    if ((body.MaterialMask & (1 << 1)) == 0 || math.distancesq(center,
                            EntityManager.GetComponentData<LocalTransform>(candidate).Position.xz) > radius * radius) continue;
                    if (C3Diplomacy.IsHostile(in diplomacy, owner,
                            EntityManager.GetComponentData<WorldEntityOwner>(candidate).SlotId.Value)) enemies += weight;
                    else friends += weight;
                }
            }
            return enemies >= friends * rule.EnemyShare;
        }
    }
}
