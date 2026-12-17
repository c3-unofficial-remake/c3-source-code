// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3CombatDamageResolutionSystem))]
    [UpdateAfter(typeof(C3HealthSystem))]
    [UpdateAfter(typeof(C3UnitSpatialIndexSystem))]
    [UpdateBefore(typeof(C3MineSystem))]
    [UpdateBefore(typeof(C3ServerSettleSystemGroup))]
    public partial class C3CombatCaptureSystem : SystemBase
    {
        // A capturer within the rules' block-shot radius holds a non-peasant
        // target's shots for the rules' blocked-shot time.
        private NativeHashSet<Entity> candidates;
        private NativeHashSet<int2> ownerCells;
        private NativeReference<int> protectors;
        private readonly HashSet<Entity> resolved = new();
        private C3CapturePolicy policy;
        private C3CaptureOutcomeRule outcome;
        private C3RuleCatalog gameRules = null!;
        private EntityQuery targets;
        private EntityQuery outboxes;
        private EntityQuery catalogs;
        private EntityQuery peacePeriods;
        private EntityQuery territories;
        private EntityQuery diplomacyMasks;

        protected override void OnCreate()
        {
            candidates = new NativeHashSet<Entity>(128, Allocator.Persistent);
            ownerCells = new NativeHashSet<int2>(16, Allocator.Persistent);
            protectors = new NativeReference<int>(Allocator.Persistent);
            targets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3CaptureSchedule, WorldEntityIdentity, WorldEntityOwner, LocalTransform>()
                .WithAll<C3NationUnitIndex, C3LifeState>()
                .WithNone<C3Interior, C3ExitCorridor, C3MineCorridor>()
                .Build(this);
            outboxes = GetEntityQuery(ComponentType.ReadOnly<C3CaptureRequest>());
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            catalogs = GetEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            peacePeriods = GetEntityQuery(ComponentType.ReadOnly<C3PeacePeriod>());
            territories = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerritoryGrid>());
            RequireForUpdate(outboxes);
            RequireForUpdate(catalogs);
        }

        protected override void OnDestroy()
        {
            candidates.Dispose();
            ownerCells.Dispose();
            protectors.Dispose();
        }

        protected override void OnUpdate()
        {
            Entity outbox = outboxes.GetSingletonEntity();
            var clock = SystemAPI.GetSingleton<C3SimulationClock>();
            var catalog = catalogs.GetSingleton<C3NationUnitCatalogReference>();
            gameRules = C3WorldCatalogAccess.Get(EntityManager).Rules;
            policy = SystemAPI.TryGetSingleton(out C3CapturePolicy matchPolicy) ? matchPolicy : default;
            outcome = SystemAPI.TryGetSingleton(out C3MatchRuleSet rules) ? rules.Rules.CaptureOutcome : default;
            var diplomacy = diplomacyMasks.IsEmpty
                ? default
                : new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(
                    diplomacyMasks.GetSingletonEntity(), true));
            bool peace = !peacePeriods.IsEmpty && peacePeriods.GetSingleton<C3PeacePeriod>().IsActive(clock.Tick);
            BlobAssetReference<C3CombatTerritoryBlob> territory = territories.IsEmpty ? default :
                territories.GetSingleton<C3CombatTerritoryGrid>().Blob;
            C3UnitSpatialIndex spatial = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>().Index;
            resolved.Clear();
            DynamicBuffer<C3CaptureRequest> requests = EntityManager.GetBuffer<C3CaptureRequest>(outbox);
            using NativeArray<C3CaptureRequest> pending = requests.ToNativeArray(Allocator.Temp);
            requests.Clear();
            foreach (C3CaptureRequest request in pending)
            {
                if (request.Tick > clock.Tick)
                {
                    EntityManager.GetBuffer<C3CaptureRequest>(outbox).Add(request);
                    continue;
                }
                if (spatial.TryGetEntity(request.TargetEntityId, out Entity target) &&
                    spatial.TryGetEntity(request.CaptorEntityId, out Entity captor) &&
                    EntityManager.GetComponentData<WorldEntityOwner>(captor).SlotId.Value == request.RequestingPlayerSlot)
                {
                    TryCapture(target, captor, 1, false, clock.Tick, peace, territory, spatial, diplomacy,
                        catalog.Blob);
                }
            }

            using var due = new NativeList<Entity>(targets.CalculateEntityCount(), Allocator.TempJob);
            var select = new SelectPolls
            {
                Catalog = catalog.Blob,
                Sites = GetComponentLookup<C3ConstructionSite>(true),
                Policy = policy,
                Tick = clock.Tick,
                TickRate = clock.TicksPerSecond,
                Due = due.AsParallelWriter()
            };
            if (C3SimulationDeterminism.ForceSequential(EntityManager)) select.Run(targets);
            else
            {
                Dependency = select.ScheduleParallel(targets, Dependency);
                Dependency.Complete();
            }
            // A captor is found before any capture resolves: captured targets
            // cannot capture, so one capture never changes another's captor.
            // Keep each result at its due-list index so completion order cannot
            // change the order in which captures resolve.
            using var captures = new NativeArray<Capture>(due.Length, Allocator.TempJob);
            var find = new FindCaptorsJob
            {
                Due = due.AsArray(),
                Catalog = catalog.Blob,
                Cells = spatial.Grid.cells,
                TargetCellOwners = spatial.TargetCellOwners,
                Diplomacy = diplomacy,
                MercenarySlot = C3MercenaryPlayer.Slot.Value,
                CaptureRadius = gameRules.CaptureRadius,
                BlockShotRadius = gameRules.BlockShotRadius,
                Life = GetComponentLookup<C3LifeState>(true),
                LifeRequests = GetBufferLookup<C3LifeRequest>(true),
                Interiors = GetComponentLookup<C3Interior>(true),
                ExitCorridors = GetComponentLookup<C3ExitCorridor>(true),
                MineCorridors = GetComponentLookup<C3MineCorridor>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Transforms = GetComponentLookup<LocalTransform>(true),
                DefinitionIndices = GetComponentLookup<C3NationUnitIndex>(true),
                Sites = GetComponentLookup<C3ConstructionSite>(true),
                Health = GetComponentLookup<C3Health>(true),
                Captures = captures
            };
            if (C3SimulationDeterminism.ForceSequential(EntityManager)) find.Run(due.Length);
            else
            {
                Dependency = find.Schedule(due.Length, 8, Dependency);
                Dependency.Complete();
            }
            foreach (Capture capture in captures)
                if (capture.Captor != Entity.Null)
                    TryCapture(capture.Target, capture.Captor, capture.Captors, capture.BlockShot, clock.Tick, peace,
                        territory, spatial, diplomacy, catalog.Blob);
        }

        private struct Capture
        {
            public Entity Target;
            public Entity Captor;
            public int Captors;
            public bool BlockShot;
        }

        // The polled target's lowest-id eligible captor inside the capture
        // radius, and whether any of them is close enough to block shots.
        [BurstCompile]
        private struct FindCaptorsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Entity> Due;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public C3UnitSpatialCells Cells;
            [ReadOnly] public NativeParallelHashMap<int2, C3UnitSpatialIndex.C3UnitSpatialTargetOwners> TargetCellOwners;
            public C3DiplomacySnapshot Diplomacy;
            public uint MercenarySlot;
            public float CaptureRadius;
            public float BlockShotRadius;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public BufferLookup<C3LifeRequest> LifeRequests;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3ExitCorridor> ExitCorridors;
            [ReadOnly] public ComponentLookup<C3MineCorridor> MineCorridors;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> Sites;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            public NativeArray<Capture> Captures;

            public void Execute(int index)
            {
                Entity target = Due[index];
                if (!Eligible(target)) return;
                float2 position = Transforms[target].Position.xz;
                var range = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(position - CaptureRadius, position + CaptureRadius);
                uint targetSlot = Owners[target].SlotId.Value;
                if (!HasHostileOwnerInRange(range, targetSlot)) return;

                Entity captor = Entity.Null;
                ulong lowestId = ulong.MaxValue;
                int captors = 0;
                bool blockShot = false;
                for (int row = range.Minimum.y; row <= range.Maximum.y; row++)
                    for (int column = range.Minimum.x; column <= range.Maximum.x; column++)
                    {
                        if (!Cells.TryGetValue(C3UnitSpatialGrid.CellKey(new int2(column, row)), out C3CollisionEntitySet cell)) continue;
                        foreach (Entity candidate in cell)
                        {
                            if (!CanCapture(candidate, target)) continue;
                            captors++;
                            blockShot |= math.distancesq(Transforms[candidate].Position.xz, position) <
                                BlockShotRadius * BlockShotRadius;
                            ulong id = Identities[candidate].Id.Value;
                            if (id >= lowestId) continue;
                            captor = candidate;
                            lowestId = id;
                        }
                    }
                if (captor != Entity.Null)
                    Captures[index] = new Capture { Target = target, Captor = captor, Captors = captors, BlockShot = blockShot };
            }

            private bool HasHostileOwnerInRange(C3UnitSpatialIndex.C3UnitSpatialCellRange range, uint targetSlot)
            {
                var hostile = new C3UnitSpatialIndex.C3UnitSpatialTargetOwners { Other = 2 };
                for (uint slot = 0; slot <= 64; slot++)
                {
                    if (slot == MercenarySlot || !Diplomacy.IsHostile(targetSlot, slot)) continue;
                    if (slot == 0) hostile.Other |= 1;
                    else hostile.Players |= 1UL << (int)(slot - 1);
                }
                int2 first = C3UnitSpatialIndex.C3UnitSpatialTarget.First(range);
                int2 last = C3UnitSpatialIndex.C3UnitSpatialTarget.Last(range);
                for (int row = first.y; row <= last.y; row++)
                    for (int column = first.x; column <= last.x; column++)
                    {
                        if (TargetCellOwners.TryGetValue(new int2(column, row), out var owners) &&
                            ((owners.Players & hostile.Players) != 0 || (owners.Other & hostile.Other) != 0))
                            return true;
                    }
                return false;
            }

            private bool Alive(Entity entity) => Life.HasComponent(entity) && Life[entity].IsAlive &&
                !Interiors.HasComponent(entity) && !ExitCorridors.HasComponent(entity) &&
                !MineCorridors.HasComponent(entity) &&
                (!LifeRequests.HasBuffer(entity) || LifeRequests[entity].IsEmpty);

            private ref C3GameplayDefinitionBlob Definition(Entity entity) =>
                ref Catalog.Value.DefinitionAt(DefinitionIndices[entity].BlobArrayIndex);

            private bool Eligible(Entity target) =>
                Alive(target) &&
                (Definition(target).Capture != 0 ||
                    Sites.HasComponent(target) && Sites[target].Status != C3ConstructionStatus.Complete) &&
                !BrokenWall(ref Definition(target), Health[target]);

            private bool CanCapture(Entity captor, Entity target) =>
                captor != target && Alive(captor) && Owners.HasComponent(captor) &&
                Captor(ref Definition(captor), ref Definition(target), Owners[target].SlotId.Value,
                    Owners[captor].SlotId.Value, MercenarySlot, Diplomacy) &&
                math.distancesq(Transforms[captor].Position.xz, Transforms[target].Position.xz) <
                CaptureRadius * CaptureRadius;
        }

        // A wall below a third of its hit points is neither captured nor
        // blocked.
        private static bool BrokenWall(ref C3GameplayDefinitionBlob definition, in C3Health health) =>
            (definition.Capabilities & C3GameplayCapabilityFlags.Wall) != 0 &&
            health.CurrentHitPoints * 3 < health.MaximumHitPoints;

        // Who may capture: never a building or the mercenaries; any other
        // enemy takes a wall, only a capturing land unit that is not itself
        // capturable takes anything else.
        private static bool Captor(ref C3GameplayDefinitionBlob captor, ref C3GameplayDefinitionBlob target,
            uint targetSlot, uint captorSlot, uint mercenarySlot, in C3DiplomacySnapshot diplomacy) =>
            (captor.Capabilities & C3GameplayCapabilityFlags.Building) == 0 &&
            captorSlot != mercenarySlot &&
            C3Diplomacy.MayCapture(in diplomacy, captorSlot, targetSlot) &&
            ((target.Capabilities & C3GameplayCapabilityFlags.Wall) != 0 ||
                captor.CanCapture != 0 && captor.Capture == 0 && captor.Medium != C3ObjectMedium.Water);

        private void TryCapture(Entity target, Entity captor, int captors, bool blockShot, ulong tick, bool peace,
            BlobAssetReference<C3CombatTerritoryBlob> territory, C3UnitSpatialIndex spatial, in C3DiplomacySnapshot diplomacy,
            BlobAssetReference<C3NationUnitCatalogBlob> catalogBlob)
        {
            ref C3NationUnitCatalogBlob catalog = ref catalogBlob.Value;
            if (resolved.Contains(target) || !Eligible(target, ref catalog) ||
                !CanCapture(captor, target, diplomacy, ref catalog)) return;
            uint owner = EntityManager.GetComponentData<WorldEntityOwner>(target).SlotId.Value;
            float2 position = EntityManager.GetComponentData<LocalTransform>(target).Position.xz;
            if (peace && territory.IsCreated && territory.Value.TryGetOwner(position, out uint territoryOwner) &&
                territoryOwner == territory.Value.Region(owner)) return;
            ref C3GameplayDefinitionBlob targetDefinition = ref Definition(target, ref catalog);
            if (blockShot && targetDefinition.Usage != C3ObjectUsage.Peasant &&
                EntityManager.HasBuffer<C3CombatStateRequest>(target))
                EntityManager.GetBuffer<C3CombatStateRequest>(target).Add(
                    new C3CombatStateRequest { Kind = C3CombatStateRequestKind.BlockShots });
            if (territory.IsCreated)
            {
                // Earlier captures can change owner-cell presence or queue a
                // wall's death. Read protection immediately before this commit.
                var protection = new ProtectionJob
                {
                    Position = position,
                    Owner = owner,
                    ProtectionRadius = gameRules.ProtectionRadius,
                    Catalog = catalogBlob,
                    Territory = territory,
                    Diplomacy = diplomacy,
                    Cells = spatial.Grid.cells,
                    Life = GetComponentLookup<C3LifeState>(true),
                    LifeRequests = GetBufferLookup<C3LifeRequest>(true),
                    Interiors = GetComponentLookup<C3Interior>(true),
                    ExitCorridors = GetComponentLookup<C3ExitCorridor>(true),
                    MineCorridors = GetComponentLookup<C3MineCorridor>(true),
                    Owners = GetComponentLookup<WorldEntityOwner>(true),
                    Transforms = GetComponentLookup<LocalTransform>(true),
                    DefinitionIndices = GetComponentLookup<C3NationUnitIndex>(true),
                    Candidates = candidates,
                    OwnerCells = ownerCells,
                    Protectors = protectors
                };
                Dependency.Complete();
                protection.Run();
                if (protectors.Value != 0)
                {
                    // Protected artillery its captors outnumber may blow itself up.
                    if (outcome == C3CaptureOutcomeRule.Default &&
                        (targetDefinition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0 &&
                        Overwhelmed(gameRules, captors, protectors.Value) && Roll(target, tick) > 0.5f)
                        C3EntityDeletion.QueueDeath(EntityManager, target, targetDefinition.CorpseProfile, tick);
                    return;
                }
            }
            uint captorSlot = EntityManager.GetComponentData<WorldEntityOwner>(captor).SlotId.Value;
            // A captured wall piece dies.
            bool wall = (targetDefinition.Capabilities & C3GameplayCapabilityFlags.Wall) != 0;
            // The capture outcome rule: a building left in its slow death still
            // changes sides.
            bool dies = wall || Destroys(ref targetDefinition, target, tick) &&
                C3EntityDeletion.Destroy(EntityManager, target, tick);
            if (wall)
                C3EntityDeletion.QueueDeath(EntityManager, target, targetDefinition.CorpseProfile, tick);
            if (dies || C3EconomyAuthority.TransferOwnership(World, target, captorSlot, tick, capture: true))
            {
                resolved.Add(target);
                // The original alarms both sides of a capture.
                C3GameplayEventQueueCommands.Emit(EntityManager, new C3GameplayEvent
                {
                    Tick = tick,
                    Kind = C3GameplayEventKind.Captured,
                    EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(target).Id.Value,
                    Position = EntityManager.GetComponentData<LocalTransform>(target).Position,
                    OwnerSlot = owner,
                    OtherSlot = captorSlot
                });
            }
        }

        [BurstCompile]
        private struct ProtectionJob : IJob
        {
            public float2 Position;
            public uint Owner;
            public float ProtectionRadius;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public BlobAssetReference<C3CombatTerritoryBlob> Territory;
            public C3DiplomacySnapshot Diplomacy;
            [ReadOnly] public C3UnitSpatialCells Cells;
            [ReadOnly] public ComponentLookup<C3LifeState> Life;
            [ReadOnly] public BufferLookup<C3LifeRequest> LifeRequests;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3ExitCorridor> ExitCorridors;
            [ReadOnly] public ComponentLookup<C3MineCorridor> MineCorridors;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> DefinitionIndices;
            public NativeHashSet<Entity> Candidates;
            public NativeHashSet<int2> OwnerCells;
            public NativeReference<int> Protectors;

            public void Execute()
            {
                Protectors.Value = 0;
                Candidates.Clear();
                OwnerCells.Clear();
                // Include the rest of a guard's scan cell when checking the
                // victim owner's presence, even beyond the protection circle.
                float radius = ProtectionRadius + C3CombatTerritory.CellSize;
                var range = C3UnitSpatialIndex.C3UnitSpatialCellRange.From(Position - radius, Position + radius);
                for (int row = range.Minimum.y; row <= range.Maximum.y; row++)
                    for (int column = range.Minimum.x; column <= range.Maximum.x; column++)
                    {
                        if (!Cells.TryGetValue(C3UnitSpatialGrid.CellKey(new int2(column, row)), out var cell)) continue;
                        foreach (Entity candidate in cell) Candidates.Add(candidate);
                    }
                foreach (Entity candidate in Candidates)
                    if (Alive(candidate) && Owners.HasComponent(candidate) && Owners[candidate].SlotId.Value == Owner &&
                        Territory.Value.TryScanCell(Transforms[candidate].Position.xz, out int2 cell))
                        OwnerCells.Add(cell);
                foreach (Entity candidate in Candidates)
                {
                    if (!Alive(candidate) || !Owners.HasComponent(candidate)) continue;
                    ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(
                        DefinitionIndices[candidate].BlobArrayIndex);
                    if (definition.Protector == 0 || definition.Capture != 0 ||
                        (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0 ||
                        Diplomacy.IsHostile(Owner, Owners[candidate].SlotId.Value) ||
                        !Territory.Value.TryScanCell(Transforms[candidate].Position.xz, out int2 cell) ||
                        !OwnerCells.Contains(cell) ||
                        !(math.distancesq(Position, Transforms[candidate].Position.xz) < ProtectionRadius * ProtectionRadius))
                        continue;
                    // The original counts one protector per scan cell.
                    OwnerCells.Remove(cell);
                    Protectors.Value++;
                }
            }

            private bool Alive(Entity entity) => Life.HasComponent(entity) && Life[entity].IsAlive &&
                !Interiors.HasComponent(entity) && !ExitCorridors.HasComponent(entity) &&
                !MineCorridors.HasComponent(entity) &&
                (!LifeRequests.HasBuffer(entity) || LifeRequests[entity].IsEmpty);
        }

        private static bool Overwhelmed(C3RuleCatalog rules, int captors, int protectors) =>
            protectors >= 1 && protectors <= rules.OverwhelmingCaptors.Count &&
            captors >= rules.OverwhelmingCaptors[protectors - 1];

        // Whether this capture destroys its target instead of taking it.
        // Default rolls the original's odds for an AI's captured object, here
        // for every player's.
        private bool Destroys(ref C3GameplayDefinitionBlob definition, Entity target, ulong tick)
        {
            if (outcome != C3CaptureOutcomeRule.Default) return outcome == C3CaptureOutcomeRule.WithKills;
            float roll = Roll(target, tick);
            if ((definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0) return roll > gameRules.BuildingCaptureKeepChance;
            return gameRules.CaptureKeepChances.TryGetValue(definition.Usage, out float keep) && roll > keep;
        }

        private float Roll(Entity target, ulong tick) => C3CombatMath.UnitFraction(C3CombatMath.Seed(
            EntityManager.GetComponentData<WorldEntityIdentity>(target).Id.Value * 0x9E3779B97F4A7C15UL ^ tick));

        private bool Eligible(Entity target, ref C3NationUnitCatalogBlob catalog)
        {
            if (!Alive(target)) return false;
            ref C3GameplayDefinitionBlob definition = ref Definition(target, ref catalog);
            bool unfinished = EntityManager.HasComponent<C3ConstructionSite>(target) &&
                EntityManager.GetComponentData<C3ConstructionSite>(target).Status != C3ConstructionStatus.Complete;
            return (definition.Capture != 0 || unfinished) && Allowed(policy, ref definition, unfinished) &&
                !BrokenWall(ref definition, EntityManager.GetComponentData<C3Health>(target));
        }

        private static bool Allowed(C3CapturePolicy policy, ref C3GameplayDefinitionBlob definition, bool unfinished) =>
            policy.Allows((definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0,
                (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0,
                definition.Usage == C3ObjectUsage.Center, unfinished);

        private bool CanCapture(Entity captor, Entity target, in C3DiplomacySnapshot diplomacy,
            ref C3NationUnitCatalogBlob catalog)
        {
            if (captor == target || !Alive(captor) ||
                !EntityManager.HasComponent<WorldEntityOwner>(captor)) return false;
            return Captor(ref Definition(captor, ref catalog), ref Definition(target, ref catalog),
                    EntityManager.GetComponentData<WorldEntityOwner>(target).SlotId.Value,
                    EntityManager.GetComponentData<WorldEntityOwner>(captor).SlotId.Value,
                    C3MercenaryPlayer.Slot.Value, diplomacy) &&
                math.distancesq(EntityManager.GetComponentData<LocalTransform>(captor).Position.xz,
                    EntityManager.GetComponentData<LocalTransform>(target).Position.xz) < gameRules.CaptureRadius * gameRules.CaptureRadius;
        }

        // In play: alive, outside, not on its way out of the building that
        // made it or the mine it left and not on its way into a mine. Such
        // a unit neither captures, protects nor is captured until its walk
        // ends. It starts the walk in the step that brings it out or sends
        // it in, so the original's death of a unit captured as its walk
        // begins has no moment here to happen in.
        private bool Alive(Entity entity) => EntityManager.Exists(entity) &&
            EntityManager.HasComponent<C3LifeState>(entity) &&
            EntityManager.GetComponentData<C3LifeState>(entity).IsAlive &&
            !EntityManager.HasComponent<C3Interior>(entity) &&
            !EntityManager.HasComponent<C3ExitCorridor>(entity) &&
            !EntityManager.HasComponent<C3MineCorridor>(entity) &&
            (!EntityManager.HasBuffer<C3LifeRequest>(entity) || EntityManager.GetBuffer<C3LifeRequest>(entity, true).IsEmpty);

        private ref C3GameplayDefinitionBlob Definition(Entity entity, ref C3NationUnitCatalogBlob catalog) =>
            ref catalog.DefinitionAt(EntityManager.GetComponentData<C3NationUnitIndex>(entity).BlobArrayIndex);

        [BurstCompile]
        private partial struct SelectPolls : IJobEntity
        {
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> Sites;
            public C3CapturePolicy Policy;
            public ulong Tick;
            public uint TickRate;
            public NativeList<Entity>.ParallelWriter Due;

            private void Execute(Entity entity, ref C3CaptureSchedule schedule,
                in C3NationUnitIndex index, in C3LifeState life, in WorldEntityIdentity identity)
            {
                if (!life.IsAlive) return;
                ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(index.BlobArrayIndex);
                bool unfinished = Sites.HasComponent(entity) && Sites[entity].Status != C3ConstructionStatus.Complete;
                if (definition.Capture == 0 && !unfinished || !Allowed(Policy, ref definition, unfinished)) return;
                float fraction = C3CombatMath.UnitFraction(C3CombatMath.Seed(identity.Id.Value));
                if (schedule.NextTick == 0) schedule.NextTick = Tick + 1 + (ulong)(fraction * 1.875f * TickRate);
                if (Tick < schedule.NextTick) return;
                float interval = (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0 ? 0.5f : 1.9f;
                schedule.NextTick = Tick + 1 + (ulong)((interval - 0.025f + fraction) * TickRate);
                Due.AddNoResize(entity);
            }
        }
    }
}
