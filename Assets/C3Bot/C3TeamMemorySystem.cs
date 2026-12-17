// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Gameplay;
using C3Navigation;
using C3Perception;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Bot
{
    // Keeps the team memory (C3TeamMemory) of every fog group a bot plays
    // in, from the fog's own updates: right after C3VisionSystem, before
    // replication clears the tick's events, whether or not a bot looks then.
    // Saved as a section of the world snapshot; the perception index is
    // built from it and never saved.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup))]
    [UpdateAfter(typeof(C3VisionSystem))]
    [UpdateBefore(typeof(C3Replication.C3ServerReplicationSystem))]
    public partial class C3TeamMemorySystem : SystemBase, IC3SnapshotSection
    {
        private static readonly ProfilerMarker UpdateMarker = new("C3.Perception.Memory");

        private readonly Dictionary<int, C3TeamMemory> teams = new();
        // The world's resources a cell and kind, rebuilt once a fog period.
        private NativeArray<C3CellResource> resources;
        private NativeList<C3PerceptionResource> deposits;
        private EntityQuery surfaces;
        private EntityQuery depositQuery;
        private EntityQuery terrains;
        private EntityQuery clocks;
        private uint resourceVersion;
        private ulong lastResourceTick;
        private ulong revealed;
        private NativeArray<C3PerceivedDefinition> definitions;
        // The edges the world's obstacles close now (C3CloseEdges): what a
        // team copies of the cells it sees.
        private NativeArray<byte> closed;
        private bool closedBuilt;

        internal NativeArray<byte> ClosedEdges => closed;

        internal C3PerceptionGrid Grid { get; private set; }

        internal bool Ready => resources.IsCreated;
        internal IReadOnlyDictionary<int, C3TeamMemory> Teams => teams;
        // The facts of every definition, by its index; empty until the
        // world has catalogs.
        internal NativeArray<C3PerceivedDefinition> Definitions
        {
            get
            {
                if (!definitions.IsCreated && C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? catalogs) &&
                    clocks.TryGetSingleton(out C3SimulationClock clock))
                    definitions = C3PerceivedDefinitions.Build(catalogs, clock.TicksPerSecond, Allocator.Persistent);
                return definitions;
            }
        }
        internal NativeArray<C3CellResource> Resources => resources;

        public string SnapshotSection => "bot-memory";

        protected override void OnCreate()
        {
            surfaces = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3SurfaceResource>()
                .WithNone<WorldEntityOwner>()
                .Build(this);
            depositQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3ResourceDeposit>()
                .WithNone<WorldEntityOwner>()
                .Build(this);
            terrains = new EntityQueryBuilder(Allocator.Temp).WithAll<C3CombatTerrain>().Build(this);
            clocks = new EntityQueryBuilder(Allocator.Temp).WithAll<C3SimulationClock>().Build(this);
            deposits = new NativeList<C3PerceptionResource>(Allocator.Persistent);
            RequireForUpdate<C3SimulationClock>();
        }

        protected override void OnDestroy()
        {
            foreach (C3TeamMemory memory in teams.Values) memory.Dispose();
            teams.Clear();
            if (resources.IsCreated) resources.Dispose();
            if (definitions.IsCreated) definitions.Dispose();
            if (closed.IsCreated) closed.Dispose();
            deposits.Dispose();
        }

        // The fog group keeps a memory from now on: what it sees now is its
        // first sight. A group with a saved memory keeps that.
        internal void Track(int team)
        {
            if (team < 0 || teams.ContainsKey(team)) return;
            C3VisionSystem? vision = World.GetExistingSystemManaged<C3VisionSystem>();
            if (vision == null || !Initialize()) return;
            vision.RefreshBeforeFirstStep();
            ref C3VisionGrid grid = ref vision.Grid;
            if (!grid.IsCreated) return;
            C3TeamMemory memory = C3TeamMemory.Create(team, Grid.CellCount, Allocator.Persistent);
            teams.Add(team, memory);
            ulong tick = clocks.GetSingleton<C3SimulationClock>().Tick;
            RebuildResources(tick, force: true);
            if (team < grid.TeamCount)
                for (int cell = 0; cell < Grid.CellCount; cell++)
                    if (grid.IsVisible(team, cell)) memory.See(cell);
            foreach (Unity.Collections.LowLevel.Unsafe.KeyValue<Entity, C3VisionEntry> pair in vision.Entries)
                if (pair.Value.Team != team && (pair.Value.VisibleTeams & 1UL << team) != 0 &&
                    EntityManager.HasComponent<WorldEntityIdentity>(pair.Key))
                    memory.Seen.Add(EntityManager.GetComponentData<WorldEntityIdentity>(pair.Key).Id.Value);
            CopySight(team, memory, tick);
        }

        // The perception grid is the fog grid (C3VisionGrid), made the same
        // way from the map, so a continue reads memory before fog runs.
        private bool Initialize()
        {
            if (resources.IsCreated) return true;
            if (!terrains.TryGetSingleton(out C3CombatTerrain terrain) || !terrain.Blob.IsCreated) return false;
            float2 size = new(terrain.Blob.Value.Width, terrain.Blob.Value.Height);
            int cell = C3VisionSystem.CellSize;
            Grid = new C3PerceptionGrid(math.max(1, (int)math.ceil(size.x / cell)), math.max(1, (int)math.ceil(size.y / cell)),
                cell, -size * 0.5f);
            resources = new NativeArray<C3CellResource>(Grid.CellCount * C3PerceptionRules.ResourceKinds, Allocator.Persistent);
            closed = new NativeArray<byte>(Grid.CellCount, Allocator.Persistent);
            return true;
        }

        protected override void OnUpdate()
        {
            if (teams.Count == 0) return;
            using ProfilerMarker.AutoScope scope = UpdateMarker.Auto();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                Follow();
            }
            finally
            {
                Seconds += (System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency;
            }
        }

        // What the updates have taken of the main thread in all, jobs waited for included.
        internal double Seconds { get; private set; }

        private void Follow()
        {
            C3VisionSystem vision = World.GetExistingSystemManaged<C3VisionSystem>();
            ref C3VisionGrid grid = ref vision.Grid;
            if (!grid.IsCreated) return;
            ulong tick = clocks.GetSingleton<C3SimulationClock>().Tick;
            EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            EntityManager.CompleteDependencyBeforeRO<WorldEntityOwner>();
            EntityManager.CompleteDependencyBeforeRO<C3LifeState>();
            ReadEvents(vision, tick);

            ulong reveal = vision.RevealedTeams;
            NativeArray<C3VisionChange> changes = vision.SightChanges.AsArray();
            NativeArray<C3VisionFlip> flips = vision.Flips.AsArray();
            NativeArray<JobHandle> handles = new(teams.Count, Allocator.Temp);
            int at = 0;
            foreach ((int team, C3TeamMemory memory) in teams)
            {
                if ((reveal & 1UL << team) != 0)
                {
                    if ((revealed & 1UL << team) == 0) memory.Reveal();
                    continue;
                }

                handles[at++] = new FollowSight
                {
                    Memory = memory,
                    Team = team,
                    Changes = changes,
                    Flips = flips,
                    Grid = Grid,
                    Visible = grid.Visible,
                    TeamCount = grid.TeamCount,
                    Entries = vision.Entries,
                    Identities = GetComponentLookup<WorldEntityIdentity>(true),
                    Transforms = GetComponentLookup<LocalTransform>(true),
                    Owners = GetComponentLookup<WorldEntityOwner>(true),
                    Indices = GetComponentLookup<C3NationUnitIndex>(true),
                    Lives = GetComponentLookup<C3LifeState>(true),
                    WallPieces = GetComponentLookup<C3WallPiece>(true),
                    Turns = GetComponentLookup<C3BuildingTurn>(true),
                    Definitions = Definitions,
                    Tick = tick
                }.Schedule();
            }

            JobHandle.CompleteAll(handles.GetSubArray(0, at));
            handles.Dispose();
            revealed = reveal;

            CloseEdges();

            // A fog period's resources: as the cells in sight hold them now.
            if (tick >= lastResourceTick + (ulong)math.max(1, vision.Period))
            {
                RebuildResources(tick, force: false);
                foreach ((int team, C3TeamMemory memory) in teams) CopySight(team, memory, tick);
            }
        }

        // Deaths a group saw, and the notices of its slots, from the tick's
        // event buffers before replication clears them.
        private void ReadEvents(C3VisionSystem vision, ulong tick)
        {
            if (SystemAPI.HasSingleton<C3CombatWorkQueueState>())
            {
                DynamicBuffer<C3CombatEvent> combat =
                    EntityManager.GetBuffer<C3CombatEvent>(SystemAPI.GetSingletonEntity<C3CombatWorkQueueState>(), true);
                C3AuthorityCommandExecutionSystem? index = World.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>();
                for (int item = 0; item < combat.Length; item++)
                {
                    C3CombatEvent death = combat[item];
                    if (death.Kind == C3CombatEventKind.Impact && index != null)
                    {
                        Hit(vision, index, death, tick);
                        continue;
                    }

                    if (death.Kind != C3CombatEventKind.Death || index == null ||
                        !index.TryGetIndexedEntity(death.TargetEntityId, out Entity victim) ||
                        !EntityManager.HasComponent<WorldEntityOwner>(victim) ||
                        !vision.Entries.TryGetValue(victim, out C3VisionEntry entry))
                        continue;
                    byte owner = (byte)EntityManager.GetComponentData<WorldEntityOwner>(victim).SlotId.Value;
                    int definition = EntityManager.HasComponent<C3NationUnitIndex>(victim)
                        ? (int)EntityManager.GetComponentData<C3NationUnitIndex>(victim).Value
                        : 0;
                    foreach ((int team, C3TeamMemory memory) in teams)
                    {
                        if (entry.Team == team || (entry.VisibleTeams & 1UL << team) == 0 && (revealed & 1UL << team) == 0)
                            continue;
                        memory.SeeDeath(new C3MemoryEvent
                        {
                            Kind = C3BotEventKind.SeenDying, Tick = tick, Id = death.TargetEntityId, Slot = owner,
                            Definition = definition, X = death.Position.x, Z = death.Position.z
                        });
                    }
                }
            }

            if (!SystemAPI.HasSingleton<C3GameplayEventQueue>()) return;
            DynamicBuffer<C3GameplayEvent> notices =
                EntityManager.GetBuffer<C3GameplayEvent>(SystemAPI.GetSingletonEntity<C3GameplayEventQueue>(), true);
            for (int item = 0; item < notices.Length; item++)
            {
                C3GameplayEvent notice = notices[item];
                int team = vision.TeamOf(notice.OwnerSlot);
                if (!teams.TryGetValue(team, out C3TeamMemory memory)) continue;
                memory.Events.Add(new C3MemoryEvent
                {
                    Kind = notice.Kind == C3GameplayEventKind.ResearchCompleted ? C3BotEventKind.ResearchFinished : C3BotEventKind.Notice,
                    Tick = notice.Tick, Id = notice.EntityId, Slot = (byte)notice.OwnerSlot,
                    Reason = (byte)notice.Kind, Definition = (int)notice.Subject.Value, X = notice.Position.x,
                    Z = notice.Position.z
                });
            }
        }

        // A hit on an object of a team that keeps a memory: its attacker,
        // when the team sees it, names the cell's attacked row.
        private void Hit(C3VisionSystem vision, C3AuthorityCommandExecutionSystem index, in C3CombatEvent hit, ulong tick)
        {
            if (!index.TryGetIndexedEntity(hit.TargetEntityId, out Entity victim) ||
                !EntityManager.HasComponent<WorldEntityOwner>(victim) || !vision.Entries.TryGetValue(victim, out C3VisionEntry entry) ||
                !teams.TryGetValue(entry.Team, out C3TeamMemory memory))
                return;
            byte attacker = 0;
            int definition = 0;
            if (index.TryGetIndexedEntity(hit.SourceEntityId, out Entity source) && EntityManager.HasComponent<WorldEntityOwner>(source) &&
                vision.Entries.TryGetValue(source, out C3VisionEntry seen) &&
                ((seen.VisibleTeams & 1UL << entry.Team) != 0 || seen.Team == entry.Team || (revealed & 1UL << entry.Team) != 0))
            {
                attacker = (byte)EntityManager.GetComponentData<WorldEntityOwner>(source).SlotId.Value;
                definition = EntityManager.HasComponent<C3NationUnitIndex>(source)
                    ? (int)EntityManager.GetComponentData<C3NationUnitIndex>(source).Value
                    : 0;
            }

            if (attacker == 0) return;
            float2 at = EntityManager.GetComponentData<LocalTransform>(victim).Position.xz;
            memory.Events.Add(new C3MemoryEvent
            {
                Kind = C3BotEventKind.Attacked, Tick = tick, Id = hit.TargetEntityId, X = at.x, Z = at.y,
                Slot = (byte)EntityManager.GetComponentData<WorldEntityOwner>(victim).SlotId.Value, Reason = attacker,
                Definition = definition
            });
        }

        // Every resource of the world, when any changed since the last
        // rebuild, and every deposit.
        private void RebuildResources(ulong tick, bool force)
        {
            lastResourceTick = tick;
            EntityManager.CompleteDependencyBeforeRO<C3SurfaceResource>();
            EntityManager.CompleteDependencyBeforeRO<C3ResourceDeposit>();
            uint version = (uint)(surfaces.GetCombinedComponentOrderVersion(false) ^
                depositQuery.GetCombinedComponentOrderVersion(false));
            NativeReference<bool> changed = new(force || version != resourceVersion, Allocator.TempJob);
            new DetectResourceChanges
            {
                Surfaces = GetComponentTypeHandle<C3SurfaceResource>(true),
                Deposits = GetComponentTypeHandle<C3ResourceDeposit>(true),
                Version = LastResourceVersion,
                Changed = changed
            }.Run(surfaces);
            bool rebuild = changed.Value;
            changed.Dispose();
            if (rebuild)
            {
                resourceVersion = version;
                LastResourceVersion = GlobalSystemVersion;
                for (int index = 0; index < resources.Length; index++) resources[index] = default;
                new GatherResources
                {
                    Identities = GetComponentTypeHandle<WorldEntityIdentity>(true),
                    Transforms = GetComponentTypeHandle<LocalTransform>(true),
                    Surfaces = GetComponentTypeHandle<C3SurfaceResource>(true),
                    Deposits = GetComponentTypeHandle<C3ResourceDeposit>(true),
                    Grid = Grid,
                    Resources = resources,
                    Found = deposits
                }.Run(surfaces);
            }

            // Deposits are few, and a claim changes no order: always.
            deposits.Clear();
            new GatherResources
            {
                Identities = GetComponentTypeHandle<WorldEntityIdentity>(true),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Surfaces = GetComponentTypeHandle<C3SurfaceResource>(true),
                Deposits = GetComponentTypeHandle<C3ResourceDeposit>(true),
                Grid = Grid,
                Resources = resources,
                Found = deposits
            }.Run(depositQuery);
        }

        private uint LastResourceVersion { get; set; }

        // The closed edges of the cells whose obstacles changed this tick,
        // or of every cell with an obstacle the first time.
        private void CloseEdges()
        {
            C3NavigationObstacleSystem? obstacles = World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (obstacles == null || !SystemAPI.TryGetSingleton(out C3NavigationMap navigation) || !navigation.Blob.IsCreated) return;
            C3NavigationDynamicTags dynamic = obstacles.DynamicTags;
            NativeList<int> cells = new(64, Allocator.TempJob);
            try
            {
                if (!closedBuilt)
                {
                    new C3FindObstacles { Grid = Grid, Navigation = navigation.Blob, Dynamic = dynamic, Cells = cells }.Run();
                    closedBuilt = true;
                }
                else
                {
                    NativeArray<float4> changed = obstacles.ChangedFootprints;
                    if (changed.Length == 0) return;
                    NativeHashSet<int> dirty = new(64, Allocator.Temp);
                    foreach (float4 footprint in changed)
                    {
                        int2 low = Grid.Coordinates(Grid.CellOf(footprint.xy)) - 1;
                        int2 high = Grid.Coordinates(Grid.CellOf(footprint.zw)) + 1;
                        for (int z = math.max(0, low.y); z <= math.min(Grid.Rows - 1, high.y); z++)
                        for (int x = math.max(0, low.x); x <= math.min(Grid.Columns - 1, high.x); x++)
                            if (dirty.Add(z * Grid.Columns + x))
                                cells.Add(z * Grid.Columns + x);
                    }
                }

                if (cells.Length == 0) return;
                new C3CloseEdges
                {
                    Grid = Grid, Navigation = navigation.Blob, Dynamic = dynamic, Cells = cells.AsArray(), Closed = closed
                }.Run();
            }
            finally
            {
                cells.Dispose();
            }
        }

        // The cells in sight: their resources and deposits as they are now.
        private void CopySight(int team, C3TeamMemory memory, ulong tick)
        {
            C3VisionSystem vision = World.GetExistingSystemManaged<C3VisionSystem>();
            ref C3VisionGrid grid = ref vision.Grid;
            new CopyResources
            {
                Memory = memory,
                Team = team,
                Revealed = (revealed & 1UL << team) != 0,
                Visible = grid.Visible,
                TeamCount = grid.TeamCount,
                CellCount = Grid.CellCount,
                Resources = resources,
                Deposits = deposits.AsArray(),
                Closed = closed,
                Grid = Grid,
                Tick = tick
            }.Run();
        }

        // The resources of a kind that can be gathered now in the cells of a
        // rectangle the team sees now: what a gather at a patch picks from.
        internal void ResourcesIn(int team, int2 low, int2 high, C3ResourceKind kind,
            NativeList<C3PerceptionResource> into)
        {
            into.Clear();
            C3VisionSystem? vision = World.GetExistingSystemManaged<C3VisionSystem>();
            if (vision == null || !vision.Grid.IsCreated) return;
            ref C3VisionGrid grid = ref vision.Grid;
            EntityManager.CompleteDependencyBeforeRO<C3SurfaceResource>();
            EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            new CollectResources
            {
                Identities = GetComponentTypeHandle<WorldEntityIdentity>(true),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Surfaces = GetComponentTypeHandle<C3SurfaceResource>(true),
                Grid = Grid,
                Visible = grid.Visible,
                Team = team,
                TeamCount = grid.TeamCount,
                Revealed = (vision.RevealedTeams & 1UL << team) != 0,
                Low = low,
                High = high,
                Kind = kind,
                Found = into
            }.Run(surfaces);
        }

        [BurstCompile]
        private struct CollectResources : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3SurfaceResource> Surfaces;
            public C3PerceptionGrid Grid;
            [ReadOnly] public NativeArray<byte> Visible;
            public int Team;
            public int TeamCount;
            public bool Revealed;
            public int2 Low;
            public int2 High;
            public C3ResourceKind Kind;
            public NativeList<C3PerceptionResource> Found;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref Identities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3SurfaceResource> surfaces = chunk.GetNativeArray(ref Surfaces);
                for (int index = 0; index < chunk.Count; index++)
                {
                    C3SurfaceResource resource = surfaces[index];
                    if (resource.Kind != Kind || !resource.IsAvailable) continue;
                    float2 position = transforms[index].Position.xz;
                    int cell = Grid.CellOf(position);
                    int2 at = Grid.Coordinates(cell);
                    if (math.any(at < Low) || math.any(at > High)) continue;
                    if (!Revealed && (Team >= TeamCount || Visible[Team * Grid.CellCount + cell] == 0)) continue;
                    Found.Add(new C3PerceptionResource
                    {
                        Id = ids[index].Id.Value, X = position.x, Z = position.y, Cell = cell, Kind = resource.Kind,
                        Amount = resource.HitPoints, Available = true
                    });
                }
            }
        }

        [BurstCompile]
        private struct DetectResourceChanges : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<C3SurfaceResource> Surfaces;
            [ReadOnly] public ComponentTypeHandle<C3ResourceDeposit> Deposits;
            public uint Version;
            public NativeReference<bool> Changed;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                if (chunk.DidChange(ref Surfaces, Version) || chunk.DidOrderChange(Version)) Changed.Value = true;
            }
        }

        [BurstCompile]
        private struct GatherResources : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3SurfaceResource> Surfaces;
            [ReadOnly] public ComponentTypeHandle<C3ResourceDeposit> Deposits;
            public C3PerceptionGrid Grid;
            public NativeArray<C3CellResource> Resources;
            public NativeList<C3PerceptionResource> Found;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref Identities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                bool surface = chunk.Has(ref Surfaces);
                NativeArray<C3SurfaceResource> surfaces = surface ? chunk.GetNativeArray(ref Surfaces) : default;
                NativeArray<C3ResourceDeposit> deposits = surface ? default : chunk.GetNativeArray(ref Deposits);
                for (int index = 0; index < chunk.Count; index++)
                {
                    float2 position = transforms[index].Position.xz;
                    int cell = Grid.CellOf(position);
                    if (surface)
                    {
                        C3SurfaceResource resource = surfaces[index];
                        if (!resource.IsAvailable) continue;
                        int slot = cell * C3PerceptionRules.ResourceKinds + (int)resource.Kind;
                        C3CellResource total = Resources[slot];
                        total.Count++;
                        total.Amount += math.max(0, resource.HitPoints);
                        total.SumX += position.x;
                        total.SumZ += position.y;
                        Resources[slot] = total;
                        continue;
                    }

                    C3ResourceDeposit deposit = deposits[index];
                    Found.Add(new C3PerceptionResource
                    {
                        Id = ids[index].Id.Value, X = position.x, Z = position.y, Cell = cell, Deposit = true,
                        Available = deposit.ClaimedByEntityId == 0,
                        Kind = deposit.Kind switch
                        {
                            C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
                            C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
                            _ => C3ResourceKind.Coal
                        }
                    });
                }
            }
        }

        // What the team's sight did in one fog update: who it lost and where,
        // who it sees again, and the cells that came into sight.
        [BurstCompile]
        private struct FollowSight : IJob
        {
            public C3TeamMemory Memory;
            public int Team;
            [ReadOnly] public NativeArray<C3VisionChange> Changes;
            [ReadOnly] public NativeArray<C3VisionFlip> Flips;
            public C3PerceptionGrid Grid;
            [ReadOnly] public NativeArray<byte> Visible;
            public int TeamCount;
            [ReadOnly] public NativeParallelHashMap<Entity, C3VisionEntry> Entries;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Indices;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<C3WallPiece> WallPieces;
            [ReadOnly] public ComponentLookup<C3BuildingTurn> Turns;
            [ReadOnly] public NativeArray<C3PerceivedDefinition> Definitions;
            public ulong Tick;

            private bool Sees(int cell) => Team < TeamCount && Visible[Team * Grid.CellCount + cell] != 0;

            public void Execute()
            {
                ulong bit = 1UL << Team;
                foreach (C3VisionChange change in Changes)
                {
                    if (((change.Previous ^ change.Current) & bit) == 0) continue;
                    Entity entity = change.Entity;
                    if (!Owners.TryGetComponent(entity, out WorldEntityOwner owner) ||
                        !Identities.TryGetComponent(entity, out WorldEntityIdentity identity) ||
                        !Entries.TryGetValue(entity, out C3VisionEntry entry) || entry.Team == Team)
                        continue;
                    ulong id = identity.Id.Value;
                    if ((change.Current & bit) != 0)
                    {
                        Memory.Forget(id);
                        Memory.Meet((byte)owner.SlotId.Value, Tick);
                        float2 at = Transforms[entity].Position.xz;
                        Memory.Sight(id, (byte)owner.SlotId.Value,
                            Indices.TryGetComponent(entity, out C3NationUnitIndex seen) ? (int)seen.Value : 0, at.x, at.y, Tick);
                        continue;
                    }

                    if (Lives.TryGetComponent(entity, out C3LifeState life) && !life.IsAlive) continue;
                    float2 position = Transforms[entity].Position.xz;
                    int definition = Indices.TryGetComponent(entity, out C3NationUnitIndex index) ? (int)index.Value : 0;
                    int cell = Grid.CellOf(position);
                    Memory.Lose(new C3Sighting
                    {
                        Id = id, Tick = Tick, X = position.x, Z = position.y, Definition = definition, Cell = cell,
                        Owner = (byte)owner.SlotId.Value,
                        Flags = definition > 0 && definition < Definitions.Length ? Definitions[definition].Flags : 0,
                        Shape = WallPieces.TryGetComponent(entity, out C3WallPiece piece) ? piece.Sprite
                            : Turns.TryGetComponent(entity, out C3BuildingTurn turn) ? turn.Quarters : (byte)0
                    });
                    // It went inside a building or ship: where the team looks,
                    // it is not.
                    if (Sees(cell)) Memory.Forget(id);
                }

                foreach (C3VisionFlip flip in Flips)
                    if (flip.Team == Team && flip.Visible)
                        Memory.See(flip.Cell);
            }
        }

        [BurstCompile]
        private struct CopyResources : IJob
        {
            public C3TeamMemory Memory;
            public int Team;
            public bool Revealed;
            [ReadOnly] public NativeArray<byte> Visible;
            public int TeamCount;
            public int CellCount;
            [ReadOnly] public NativeArray<C3CellResource> Resources;
            [ReadOnly] public NativeArray<C3PerceptionResource> Deposits;
            [ReadOnly] public NativeArray<byte> Closed;
            public C3PerceptionGrid Grid;
            public ulong Tick;

            private bool Sees(int cell) => Revealed || Team < TeamCount && Visible[Team * CellCount + cell] != 0;

            public void Execute()
            {
                for (int cell = 0; cell < CellCount; cell++)
                {
                    if (!Sees(cell)) continue;
                    Memory.SeeResources(cell, Resources.Slice(cell * C3PerceptionRules.ResourceKinds,
                        C3PerceptionRules.ResourceKinds), Tick);
                    // An edge is known when the team sees both its cells.
                    int2 at = Grid.Coordinates(cell);
                    int known = Memory.Closed[cell];
                    for (int direction = 0; direction < 8; direction++)
                    {
                        int2 there = at + C3PerceptionRoutes.Neighbour(direction);
                        if (there.x < 0 || there.y < 0 || there.x >= Grid.Columns || there.y >= Grid.Rows ||
                            !Sees(there.y * Grid.Columns + there.x))
                            continue;
                        int bit = 1 << direction;
                        known = known & ~bit | Closed[cell] & bit;
                    }

                    Memory.Closed[cell] = (byte)known;
                }

                NativeHashSet<ulong> present = new(Deposits.Length, Allocator.Temp);
                foreach (C3PerceptionResource deposit in Deposits)
                {
                    if (!Sees(deposit.Cell)) continue;
                    present.Add(deposit.Id);
                    Memory.SeeDeposit(new C3SeenDeposit
                    {
                        Id = deposit.Id, Tick = Tick, X = deposit.X, Z = deposit.Z, Cell = deposit.Cell,
                        Kind = deposit.Kind, Free = deposit.Available
                    });
                }

                NativeList<ulong> gone = new(Allocator.Temp);
                foreach (KVPair<ulong, C3SeenDeposit> remembered in Memory.Deposits)
                    if (Sees(remembered.Value.Cell) && !present.Contains(remembered.Key))
                        gone.Add(remembered.Key);
                foreach (ulong id in gone) Memory.ForgetDeposit(id);
            }
        }

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            List<SavedTeam> saved = new();
            List<SavedSighting> sightings = new();
            List<SavedExplored> explored = new();
            List<SavedResource> cells = new();
            List<SavedDeposit> seenDeposits = new();
            List<SavedLoss> losses = new();
            List<SavedArmy> armies = new();
            List<SavedClosed> closedEdges = new();
            List<SavedSeen> seenIds = new();
            foreach ((int team, C3TeamMemory memory) in teams)
            {
                saved.Add(new SavedTeam { Team = team, Met = memory.Met, NextArmy = memory.NextArmy, Cells = memory.Explored.Length });
                foreach (KVPair<ulong, C3Sighting> pair in memory.Sightings)
                {
                    C3Sighting sighting = pair.Value;
                    sightings.Add(new SavedSighting
                    {
                        Team = team, Id = sighting.Id, Tick = sighting.Tick, X = sighting.X, Z = sighting.Z,
                        Definition = new C3NationUnitIndex { Value = (uint)sighting.Definition }, Owner = sighting.Owner,
                        Flags = (byte)sighting.Flags, Shape = sighting.Shape
                    });
                }

                for (int word = 0; word * 64 < memory.Explored.Length; word++)
                {
                    ulong bits = 0;
                    for (int bit = 0; bit < 64 && word * 64 + bit < memory.Explored.Length; bit++)
                        if (memory.Explored[word * 64 + bit] != 0) bits |= 1UL << bit;
                    if (bits != 0) explored.Add(new SavedExplored { Team = team, Word = word, Bits = bits });
                }

                for (int cell = 0; cell < memory.ResourceTicks.Length; cell++)
                {
                    if (memory.ResourceTicks[cell] == 0) continue;
                    for (int kind = 0; kind < C3PerceptionRules.ResourceKinds; kind++)
                    {
                        C3CellResource resource = memory.Resources[cell * C3PerceptionRules.ResourceKinds + kind];
                        if (resource.Count == 0) continue;
                        cells.Add(new SavedResource
                        {
                            Team = team, Cell = cell, Tick = memory.ResourceTicks[cell], Kind = (C3ResourceKind)kind,
                            Count = resource.Count, Amount = resource.Amount, SumX = resource.SumX, SumZ = resource.SumZ
                        });
                    }
                }

                foreach (KVPair<ulong, C3SeenDeposit> pair in memory.Deposits)
                    seenDeposits.Add(new SavedDeposit
                    {
                        Team = team, Id = pair.Value.Id, Tick = pair.Value.Tick, X = pair.Value.X, Z = pair.Value.Z,
                        Kind = pair.Value.Kind, Free = pair.Value.Free
                    });
                foreach (KVPair<long, int> pair in memory.Losses)
                    losses.Add(new SavedLoss
                    {
                        Team = team, Slot = (int)(pair.Key >> 32),
                        Definition = new C3NationUnitIndex { Value = (uint)(pair.Key & 0xffffffff) }, Count = pair.Value
                    });
                foreach (ulong id in memory.Seen) seenIds.Add(new SavedSeen { Team = team, Id = id });
                for (int cell = 0; cell < memory.Closed.Length; cell++)
                    if (memory.Closed[cell] != 0)
                        closedEdges.Add(new SavedClosed { Team = team, Cell = cell, Edges = memory.Closed[cell] });
                foreach (C3SavedArmy army in memory.Armies)
                    armies.Add(new SavedArmy
                    {
                        Team = team, Id = army.Id, Owner = army.Owner, Medium = army.Medium, X = army.X, Z = army.Z
                    });
            }

            writer.SortedRows("teams", saved.ToArray());
            writer.SortedRows("sightings", sightings.ToArray());
            writer.SortedRows("explored", explored.ToArray());
            writer.SortedRows("resources", cells.ToArray());
            writer.SortedRows("deposits", seenDeposits.ToArray());
            writer.SortedRows("losses", losses.ToArray());
            writer.SortedRows("armies", armies.ToArray());
            writer.SortedRows("closed", closedEdges.ToArray());
            writer.SortedRows("seen", seenIds.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            foreach (C3TeamMemory memory in teams.Values) memory.Dispose();
            teams.Clear();
            SavedTeam[] saved = reader.Rows<SavedTeam>("teams");
            if (saved.Length == 0) return;
            if (saved.Length > C3VisionTeam.Maximum) throw new InvalidDataException("Too many saved team memories.");
            if (!Initialize()) throw new InvalidDataException("A team memory was saved for a world without fog.");
            foreach (SavedTeam team in saved)
            {
                if (team.Team is < 0 or >= C3VisionTeam.Maximum || teams.ContainsKey(team.Team))
                    throw new InvalidDataException("A saved team memory names no fog group.");
                if (team.Cells != Grid.CellCount) throw new InvalidDataException("A saved team memory is of another map.");
                C3TeamMemory memory = C3TeamMemory.Create(team.Team, Grid.CellCount, Allocator.Persistent);
                memory.Met = team.Met;
                memory.NextArmy = Math.Max(1, team.NextArmy);
                teams.Add(team.Team, memory);
            }

            C3TeamMemory Of(int team) => teams.TryGetValue(team, out C3TeamMemory memory)
                ? memory
                : throw new InvalidDataException("A saved row names a team without memory.");

            foreach (SavedSighting sighting in reader.Rows<SavedSighting>("sightings"))
                Of(sighting.Team).Lose(new C3Sighting
                {
                    Id = sighting.Id, Tick = sighting.Tick, X = sighting.X, Z = sighting.Z,
                    Definition = (int)sighting.Definition.Value, Owner = sighting.Owner,
                    Flags = (C3PerceivedFlags)sighting.Flags, Shape = sighting.Shape,
                    Cell = Grid.CellOf(new float2(sighting.X, sighting.Z))
                });
            foreach (SavedExplored word in reader.Rows<SavedExplored>("explored"))
            {
                C3TeamMemory memory = Of(word.Team);
                for (int bit = 0; bit < 64; bit++)
                {
                    int cell = word.Word * 64 + bit;
                    if ((word.Bits & 1UL << bit) == 0) continue;
                    if (cell < 0 || cell >= memory.Explored.Length) throw new InvalidDataException("A saved explored cell is off the map.");
                    memory.Explored[cell] = 1;
                }
            }

            foreach (SavedResource resource in reader.Rows<SavedResource>("resources"))
            {
                C3TeamMemory memory = Of(resource.Team);
                if (resource.Cell < 0 || resource.Cell >= Grid.CellCount || (int)resource.Kind >= C3PerceptionRules.ResourceKinds)
                    throw new InvalidDataException("A saved resource is off the map.");
                memory.ResourceTicks[resource.Cell] = resource.Tick;
                memory.Resources[resource.Cell * C3PerceptionRules.ResourceKinds + (int)resource.Kind] = new C3CellResource
                {
                    Count = resource.Count, Amount = resource.Amount, SumX = resource.SumX, SumZ = resource.SumZ
                };
            }

            foreach (SavedDeposit deposit in reader.Rows<SavedDeposit>("deposits"))
                Of(deposit.Team).SeeDeposit(new C3SeenDeposit
                {
                    Id = deposit.Id, Tick = deposit.Tick, X = deposit.X, Z = deposit.Z, Kind = deposit.Kind,
                    Free = deposit.Free, Cell = Grid.CellOf(new float2(deposit.X, deposit.Z))
                });
            foreach (SavedLoss loss in reader.Rows<SavedLoss>("losses"))
            {
                NativeHashMap<long, int> losses = Of(loss.Team).Losses;
                losses[C3TeamMemory.Loss(loss.Slot, (int)loss.Definition.Value)] = loss.Count;
            }
            foreach (SavedSeen seen in reader.Rows<SavedSeen>("seen")) Of(seen.Team).Seen.Add(seen.Id);
            foreach (SavedClosed edges in reader.Rows<SavedClosed>("closed"))
            {
                C3TeamMemory memory = Of(edges.Team);
                if (edges.Cell < 0 || edges.Cell >= memory.Closed.Length)
                    throw new InvalidDataException("A saved closed edge is off the map.");
                memory.Closed[edges.Cell] = edges.Edges;
            }

            foreach (SavedArmy army in reader.Rows<SavedArmy>("armies"))
                Of(army.Team).Armies.Add(new C3SavedArmy
                {
                    Id = army.Id, Owner = army.Owner, Medium = army.Medium, X = army.X, Z = army.Z
                });
        }

        [C3SnapshotRow("bot-memory-team")]
        private struct SavedTeam
        {
            public int Team;
            public ulong Met;
            public int NextArmy;
            public int Cells;
        }

        [C3SnapshotRow("bot-memory-sighting")]
        private struct SavedSighting
        {
            public int Team;
            public ulong Id;
            public ulong Tick;
            public float X;
            public float Z;
            public C3NationUnitIndex Definition;
            public byte Owner;
            public byte Flags;
            public byte Shape;
        }

        [C3SnapshotRow("bot-memory-explored")]
        private struct SavedExplored
        {
            public int Team;
            public int Word;
            public ulong Bits;
        }

        [C3SnapshotRow("bot-memory-resource")]
        private struct SavedResource
        {
            public int Team;
            public int Cell;
            public ulong Tick;
            public C3ResourceKind Kind;
            public int Count;
            public double Amount;
            public float SumX;
            public float SumZ;
        }

        [C3SnapshotRow("bot-memory-deposit")]
        private struct SavedDeposit
        {
            public int Team;
            public ulong Id;
            public ulong Tick;
            public float X;
            public float Z;
            public C3ResourceKind Kind;
            public bool Free;
        }

        [C3SnapshotRow("bot-memory-loss")]
        private struct SavedLoss
        {
            public int Team;
            public int Slot;
            public C3NationUnitIndex Definition;
            public int Count;
        }

        [C3SnapshotRow("bot-memory-seen")]
        private struct SavedSeen
        {
            public int Team;
            public ulong Id;
        }

        [C3SnapshotRow("bot-memory-closed")]
        private struct SavedClosed
        {
            public int Team;
            public int Cell;
            public byte Edges;
        }

        [C3SnapshotRow("bot-memory-army")]
        private struct SavedArmy
        {
            public int Team;
            public int Id;
            public float X;
            public float Z;
            public byte Owner;
            public C3ObjectMedium Medium;
        }
    }
}
