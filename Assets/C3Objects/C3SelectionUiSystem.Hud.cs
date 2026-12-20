// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Objects
{
    // The HUD's counts walk every unit of the local player and the inspected
    // owner. The walk runs on worker threads: scheduled on the HUD cadence
    // and shown on the next frame, so the frame that schedules it pays
    // nothing and the frame that shows it only reads the result.
    public partial class C3SelectionUiSystem
    {
        private EntityQuery hudEntities;
        private EntityQuery replicaClock;
        private float nextHudRefresh;
        private NativeArray<HudDefinition> hudDefinitions;
        // What the HUD reads: the last completed collection.
        private NativeArray<HudCounts> hudCounts;
        private NativeList<Entity> idleWorkers;
        private NativeList<Entity> idleMines;
        // What the collection's jobs write, swapped in when they complete.
        private NativeArray<HudCounts> collectedCounts;
        private NativeList<Entity> collectedIdleWorkers;
        private NativeList<Entity> collectedIdleMines;
        private PlayerSlotId collectedInspectionOwner;
        private JobHandle hudCollection;
        private bool hudCollecting;
        private bool hudAwaitingDisplay;
        private (int Workers, int Mines) lastInspectionIdle;
        private HudStatusState lastHudStatus;
        private PlayerSlotId countedInspectionOwner;

        private PlayerSlotId InspectionOwner => representative != Entity.Null && EntityManager.Exists(representative) &&
            EntityManager.HasComponent<WorldEntityOwner>(representative) && CanInspectCommands(representative)
                ? EntityManager.GetComponentData<WorldEntityOwner>(representative).SlotId : default;
        private static readonly ProfilerMarker HudStatusMarker = new("C3.Selection.HudStatus");

        private void CreateHudQueries()
        {
            hudCounts = new NativeArray<HudCounts>(65, Allocator.Persistent);
            idleWorkers = new NativeList<Entity>(128, Allocator.Persistent);
            idleMines = new NativeList<Entity>(16, Allocator.Persistent);
            collectedCounts = new NativeArray<HudCounts>(65, Allocator.Persistent);
            collectedIdleWorkers = new NativeList<Entity>(128, Allocator.Persistent);
            collectedIdleMines = new NativeList<Entity>(16, Allocator.Persistent);
            hudEntities = GetEntityQuery(
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<C3NationUnitIndex>(),
                ComponentType.ReadOnly<C3Health>());
            replicaClock = GetEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
        }

        private void DisposeHud()
        {
            hudCollection.Complete();
            if (hudDefinitions.IsCreated) hudDefinitions.Dispose();
            hudCounts.Dispose();
            idleWorkers.Dispose();
            idleMines.Dispose();
            collectedCounts.Dispose();
            collectedIdleWorkers.Dispose();
            collectedIdleMines.Dispose();
        }

        // On the HUD cadence, schedules the HUD's and the formation panel's
        // collections; on the frame after, shows them. Returns whether the
        // idle counts a town centre's panel shows changed.
        internal bool UpdateHudStatus()
        {
            if (hudAwaitingDisplay)
            {
                hudAwaitingDisplay = false;
                using var profile = HudStatusMarker.Auto();
                CompleteHudCollection();
                HudStatusState previous = lastHudStatus;
                HudStatusState status = CountedStatus();
                UnitControl.ApplyStatus(status);
                ShowFormations();
                var inspection = InspectionIdleCounts();
                bool changed = inspection != lastInspectionIdle;
                lastInspectionIdle = inspection;
                return changed || previous.IdlePeasants != status.IdlePeasants || previous.IdleMines != status.IdleMines;
            }
            if (UnityEngine.Time.time < nextHudRefresh) return false;
            nextHudRefresh = UnityEngine.Time.time + 0.5f;
            CompleteHudCollection();
            JobHandle formations = ScheduleFormations(Dependency);
            hudCollection = JobHandle.CombineDependencies(ScheduleHudCollection(Dependency), formations);
            hudCollecting = true;
            hudAwaitingDisplay = true;
            Dependency = hudCollection;
            return false;
        }

        // The counts now, without waiting for the HUD cadence.
        internal HudStatusState HudStatus()
        {
            CompleteHudCollection();
            hudEntities.CompleteDependency();
            hudCollection = ScheduleHudCollection(default);
            hudCollecting = true;
            CompleteHudCollection();
            return CountedStatus();
        }

        private JobHandle ScheduleHudCollection(JobHandle inputs)
        {
            if (!hudDefinitions.IsCreated)
            {
                var definitions = C3WorldCatalogAccess.Get(EntityManager).NationUnits;
                hudDefinitions = new NativeArray<HudDefinition>(definitions.Count, Allocator.Persistent);
                for (int index = 0; index < definitions.Count; index++)
                {
                    C3NationUnit definition = definitions.DefinitionAt(index);
                    hudDefinitions[index] = new HudDefinition
                    {
                        Housing = definition.Definition.FarmCapacity,
                        Mover = definition.Definition.MovementClassification == C3GameplayMovementClassification.Mover,
                        Gatherer = definition.Definition.Gathering.HasValue
                    };
                }
            }
            collectedInspectionOwner = InspectionOwner;
            int chunks = hudEntities.CalculateChunkCountWithoutFiltering();
            var chunkCounts = new NativeArray<HudCounts>(math.max(1, chunks * 2), Allocator.TempJob);
            var chunkIdle = new NativeStream(math.max(1, chunks), Allocator.TempJob);
            JobHandle counted = new CountHudChunksJob
            {
                Player = LocalPlayer.PrimarySlot,
                InspectedOwner = collectedInspectionOwner,
                Definitions = hudDefinitions,
                Entities = GetEntityTypeHandle(),
                Owners = GetComponentTypeHandle<WorldEntityOwner>(true),
                Indices = GetComponentTypeHandle<C3NationUnitIndex>(true),
                Healths = GetComponentTypeHandle<C3Health>(true),
                Construction = GetComponentLookup<C3ConstructionSite>(true),
                Lives = GetComponentLookup<C3LifeState>(true),
                Mines = GetComponentLookup<C3MineAvailability>(true),
                Activities = GetComponentLookup<C3UnitActivity>(true),
                ReplicatedActivities = GetComponentLookup<C3ReplicatedUnitActivityStep>(true),
                Combats = GetComponentLookup<C3ReplicaCombat>(true),
                Squads = GetComponentLookup<C3SquadRuntime>(true),
                Interiors = GetComponentLookup<C3Interior>(true),
                MapObjects = GetComponentLookup<C3MapObject>(true),
                ChunkCounts = chunkCounts,
                ChunkIdle = chunkIdle.AsWriter()
            }.ScheduleParallel(hudEntities, inputs);
            JobHandle summed = new SumHudJob
            {
                Player = LocalPlayer.PrimarySlot,
                InspectedOwner = collectedInspectionOwner,
                Chunks = chunks,
                ChunkCounts = chunkCounts,
                ChunkIdle = chunkIdle.AsReader(),
                Counts = collectedCounts,
                IdleWorkers = collectedIdleWorkers,
                IdleMines = collectedIdleMines
            }.Schedule(counted);
            chunkCounts.Dispose(summed);
            chunkIdle.Dispose(summed);
            return summed;
        }

        // Completes the collection in flight and makes it what the HUD reads.
        private void CompleteHudCollection()
        {
            if (!hudCollecting) return;
            hudCollecting = false;
            hudCollection.Complete();
            (hudCounts, collectedCounts) = (collectedCounts, hudCounts);
            (idleWorkers, collectedIdleWorkers) = (collectedIdleWorkers, idleWorkers);
            (idleMines, collectedIdleMines) = (collectedIdleMines, idleMines);
            countedInspectionOwner = collectedInspectionOwner;
        }

        // The game time the HUD shows, in whole seconds of the tick drawn.
        internal int ShownGameSeconds { get; private set; }

        // Every frame, the game time of the tick drawn. The counts refresh on
        // a cadence of frame time, which a match or replay played fast
        // outruns by seconds of game time.
        internal void UpdateGameTime()
        {
            int seconds = GameSeconds();
            if (seconds == ShownGameSeconds) return;
            ShownGameSeconds = seconds;
            unitControl?.ShowGameSeconds(seconds);
        }

        private int GameSeconds()
        {
            if (replicaClock.IsEmptyIgnoreFilter) return 0;
            C3ReplicaClock clock = replicaClock.GetSingleton<C3ReplicaClock>();
            // A replay seek zeroes the clock until the target's snapshot:
            // the game time holds as shown meanwhile.
            if (clock.IsSynchronized == 0) return ShownGameSeconds;
            return clock.TicksPerSecond > 0 ? (int)(clock.ViewTick / clock.TicksPerSecond) : 0;
        }

        private HudStatusState CountedStatus()
        {
            HudCounts counts = hudCounts[(int)LocalPlayer.PrimarySlot.Value];
            int seconds = GameSeconds();
            // The original's resource panel shows housing under the population
            // limit. The economy counts what production checks; the replicas
            // count only what this client holds, for a view with no economy
            // yet.
            var economy = LocalEconomy()?.Player;
            int population = economy?.Population ?? counts.Population;
            int housing = economy?.Housing ?? counts.Housing;
            int? ping = C3ClientTransportBridge.TryGet(World, out C3ClientTransportControl? transport)
                ? transport?.NetworkPingMilliseconds : null;
            System.Span<long> upkeep = stackalloc long[6];
            upkeep.Clear();
            if (economy != null) C3EconomyRules.UpkeepRates(economy, C3WorldCatalogAccess.Get(EntityManager), upkeep);
            lastHudStatus = new HudStatusState(population, housing, counts.Idle, counts.IdleMines,
                counts.Wood, counts.Food, counts.Stone, counts.Gold, counts.Iron, counts.Coal, seconds, ping,
                transport?.TickStatistics, Consumers(upkeep[(int)C3ResourceKind.Gold]),
                Consumers(upkeep[(int)C3ResourceKind.Iron]), Consumers(upkeep[(int)C3ResourceKind.Coal]));
            return lastHudStatus;
        }

        // The original's resource panel counts the upkeep in gatherers' worth.
        private static int Consumers(long rate) => (int)(rate * 32 / (100 * 250));

        private (int Workers, int Mines) InspectionIdleCounts()
        {
            if (representative == Entity.Null || !EntityManager.Exists(representative) ||
                !EntityManager.HasComponent<WorldEntityOwner>(representative)) return default;
            uint slot = EntityManager.GetComponentData<WorldEntityOwner>(representative).SlotId.Value;
            if (slot >= hudCounts.Length) return default;
            HudCounts counts = hudCounts[(int)slot];
            return (counts.Idle, counts.IdleMines);
        }

        public void SelectIdleEconomy(bool mines)
        {
            HudStatus();
            World.GetExistingSystemManaged<C3SelectionSystem>()
                .ApplyViewerSelection((mines ? idleMines : idleWorkers).AsArray(), append: false);
        }

        private struct HudDefinition
        {
            public int Housing;
            public bool Mover;
            public bool Gatherer;
        }

        private struct HudCounts
        {
            public int Population, Housing, Idle, Wood, Food, Stone, Gold, Iron, Coal;
            public int IdleMines;

            public static HudCounts operator +(HudCounts a, HudCounts b) => new()
            {
                Population = a.Population + b.Population, Housing = a.Housing + b.Housing, Idle = a.Idle + b.Idle,
                Wood = a.Wood + b.Wood, Food = a.Food + b.Food, Stone = a.Stone + b.Stone, Gold = a.Gold + b.Gold,
                Iron = a.Iron + b.Iron, Coal = a.Coal + b.Coal, IdleMines = a.IdleMines + b.IdleMines
            };
        }

        private struct IdleEntity
        {
            public Entity Entity;
            public bool Mine;
        }

        // Each chunk's counts for the player and the inspected owner, and its
        // idle workers and mines in entity order, so the sum lists them in the
        // order a walk of the whole query would.
        [BurstCompile]
        private struct CountHudChunksJob : IJobChunk
        {
            public PlayerSlotId Player;
            public PlayerSlotId InspectedOwner;
            [ReadOnly] public NativeArray<HudDefinition> Definitions;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Indices;
            [ReadOnly] public ComponentTypeHandle<C3Health> Healths;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> Construction;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<C3MineAvailability> Mines;
            [ReadOnly] public ComponentLookup<C3UnitActivity> Activities;
            [ReadOnly] public ComponentLookup<C3ReplicatedUnitActivityStep> ReplicatedActivities;
            [ReadOnly] public ComponentLookup<C3ReplicaCombat> Combats;
            [ReadOnly] public ComponentLookup<C3SquadRuntime> Squads;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3MapObject> MapObjects;
            [NativeDisableParallelForRestriction] public NativeArray<HudCounts> ChunkCounts;
            public NativeStream.Writer ChunkIdle;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityOwner> owners = chunk.GetNativeArray(ref Owners);
                NativeArray<C3NationUnitIndex> indices = chunk.GetNativeArray(ref Indices);
                NativeArray<C3Health> healths = chunk.GetNativeArray(ref Healths);
                HudCounts player = default, inspected = default;
                ChunkIdle.BeginForEachIndex(unfilteredChunkIndex);
                var enumerator = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (enumerator.NextEntityIndex(out int index))
                {
                    PlayerSlotId owner = owners[index].SlotId;
                    if (owner == Player) Count(entities[index], owner, indices[index], healths[index], ref player);
                    else if (owner == InspectedOwner) Count(entities[index], owner, indices[index], healths[index], ref inspected);
                }
                ChunkIdle.EndForEachIndex();
                ChunkCounts[unfilteredChunkIndex * 2] = player;
                ChunkCounts[unfilteredChunkIndex * 2 + 1] = inspected;
            }

            private void Count(Entity entity, PlayerSlotId owner, C3NationUnitIndex index, C3Health health,
                ref HudCounts counts)
            {
                int offset = index.BlobArrayIndex - 1;
                if (owner.Value is < 1 or > 64 || health.CurrentHitPoints <= 0 ||
                    !index.IsResolved || offset < 0 || offset >= Definitions.Length) return;
                // A capture that destroys a building kills it with its hit
                // points intact; its ruin is not ours to count or select.
                if (Lives.HasComponent(entity) && !Lives[entity].IsAlive) return;
                HudDefinition definition = Definitions[offset];
                bool built = !Construction.HasComponent(entity) ||
                    Construction[entity].Status == C3ConstructionStatus.Complete;
                if (built) counts.Housing += definition.Housing;
                if (definition.Mover) counts.Population++;
                // An idle mine is a built mine with a place nobody holds or
                // walks to.
                if (built && Mines.HasComponent(entity))
                {
                    C3MineAvailability mine = Mines[entity];
                    if (mine.Capacity > mine.OccupantCount + mine.ReservedCount)
                    {
                        counts.IdleMines++;
                        if (owner == Player) ChunkIdle.Write(new IdleEntity { Entity = entity, Mine = true });
                    }
                }
                if (Activities.HasComponent(entity))
                {
                    if (ReplicatedActivities.HasComponent(entity))
                    {
                        var activity = ReplicatedActivities[entity];
                        if (activity.IsGathering != 0)
                            switch (activity.GatheringResourceKind)
                            {
                                case C3ResourceKind.Wood: counts.Wood++; break;
                                case C3ResourceKind.Food: counts.Food++; break;
                                case C3ResourceKind.Stone: counts.Stone++; break;
                                case C3ResourceKind.Gold: counts.Gold++; break;
                                case C3ResourceKind.Iron: counts.Iron++; break;
                                case C3ResourceKind.Coal: counts.Coal++; break;
                            }
                        // An idle peasant stands with no gather or guard order.
                        else if (definition.Gatherer && activity.Kind == C3UnitActivityKind.Idle && !IsGuarding(entity))
                        {
                            counts.Idle++;
                            if (owner == Player && CanSelectIdleWorker(entity))
                                ChunkIdle.Write(new IdleEntity { Entity = entity });
                        }
                    }
                    else if (definition.Gatherer)
                        switch (Activities[entity].Kind)
                        {
                            case C3UnitActivityKind.Idle:
                                if (IsGuarding(entity)) break;
                                counts.Idle++;
                                if (owner == Player && CanSelectIdleWorker(entity))
                                    ChunkIdle.Write(new IdleEntity { Entity = entity });
                                break;
                            case C3UnitActivityKind.GatheringWood: counts.Wood++; break;
                            case C3UnitActivityKind.GatheringFood: counts.Food++; break;
                            case C3UnitActivityKind.GatheringStone: counts.Stone++; break;
                        }
                }
            }

            private bool IsGuarding(Entity entity) =>
                Combats.HasComponent(entity) && Combats[entity].Guarding;

            private bool CanSelectIdleWorker(Entity entity) =>
                (!Squads.HasComponent(entity) || Squads[entity].SquadId == 0) &&
                !Interiors.HasComponent(entity) &&
                MapObjects.HasComponent(entity) && MapObjects[entity].IsPlayable != 0;
        }

        [BurstCompile]
        private struct SumHudJob : IJob
        {
            public PlayerSlotId Player;
            public PlayerSlotId InspectedOwner;
            public int Chunks;
            [ReadOnly] public NativeArray<HudCounts> ChunkCounts;
            public NativeStream.Reader ChunkIdle;
            public NativeArray<HudCounts> Counts;
            public NativeList<Entity> IdleWorkers;
            public NativeList<Entity> IdleMines;

            public void Execute()
            {
                for (int index = 0; index < Counts.Length; index++) Counts[index] = default;
                IdleWorkers.Clear();
                IdleMines.Clear();
                HudCounts player = default, inspected = default;
                for (int chunk = 0; chunk < Chunks; chunk++)
                {
                    player += ChunkCounts[chunk * 2];
                    inspected += ChunkCounts[chunk * 2 + 1];
                    int count = ChunkIdle.BeginForEachIndex(chunk);
                    for (int index = 0; index < count; index++)
                    {
                        IdleEntity idle = ChunkIdle.Read<IdleEntity>();
                        if (idle.Mine) IdleMines.Add(idle.Entity);
                        else IdleWorkers.Add(idle.Entity);
                    }
                    ChunkIdle.EndForEachIndex();
                }
                if (Player.Value is >= 1 and <= 64) Counts[(int)Player.Value] = player;
                if (InspectedOwner != Player && InspectedOwner.Value is >= 1 and <= 64)
                    Counts[(int)InspectedOwner.Value] = inspected;
            }
        }
    }
}
