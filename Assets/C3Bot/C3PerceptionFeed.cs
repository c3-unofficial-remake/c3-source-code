// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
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
    // The server world as a perception index's feed: the
    // truth tables from its components, sight from C3VisionSystem, memory
    // from C3TeamMemorySystem, relations from the diplomacy masks. Runs on
    // the main thread between ticks, once a turn.
    internal sealed class C3PerceptionFeed : IDisposable
    {
        private static readonly ProfilerMarker TruthMarker = new("C3.Perception.Truth");

        private readonly World world;
        private readonly EntityQuery owned;
        private readonly EntityQuery maps;
        private readonly EntityQuery diplomacy;
        private readonly EntityQuery clocks;
        private readonly EntityQuery grids;
        private readonly EntityQuery resourceQuery;
        private readonly C3PerceptionBuilder builder;
        private NativeList<C3PerceptionEntity> truth;
        // The surface resources other than wood, which keep a building off.
        private NativeList<C3PerceptionResource> resources;
        // Every id of the truth tables: what an order's target is looked up in.
        private NativeParallelHashSet<ulong> ids;
        private NativeArray<int> regions;
        private NativeArray<byte> teamOfSlot;
        private NativeArray<ulong> hostile;
        private C3PerceptionMap? map;

        private C3PerceptionFeed(World world, EntityQuery owned, EntityQuery maps, EntityQuery diplomacy,
            EntityQuery clocks, EntityQuery grids, EntityQuery resourceQuery, C3PerceptionBuilder builder,
            NativeList<C3PerceptionEntity> truth, NativeList<C3PerceptionResource> resources, NativeArray<byte> teamOfSlot,
            NativeArray<ulong> hostile)
        {
            this.world = world;
            this.owned = owned;
            this.maps = maps;
            this.diplomacy = diplomacy;
            this.clocks = clocks;
            this.grids = grids;
            this.resourceQuery = resourceQuery;
            this.builder = builder;
            this.truth = truth;
            this.resources = resources;
            ids = new NativeParallelHashSet<ulong>(1024, Allocator.Persistent);
            this.teamOfSlot = teamOfSlot;
            this.hostile = hostile;
        }

        public static C3PerceptionFeed Create(World world)
        {
            EntityManager entities = world.EntityManager;
            return new C3PerceptionFeed(world,
                entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                    ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<WorldEntityOwner>()),
                entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>()),
                entities.CreateEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>()),
                entities.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>()),
                entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerritoryGrid>()),
                entities.CreateEntityQuery(ComponentType.ReadOnly<C3EnvironmentResource>(), ComponentType.ReadOnly<C3SurfaceResource>(),
                    ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<LocalTransform>()),
                new C3PerceptionBuilder(),
                new NativeList<C3PerceptionEntity>(Allocator.Persistent),
                new NativeList<C3PerceptionResource>(Allocator.Persistent),
                new NativeArray<byte>(65, Allocator.Persistent),
                new NativeArray<ulong>(65, Allocator.Persistent));
        }

        public C3PerceptionIndex? Published => builder.Published;
        public C3PerceptionIndex? Latest(int team) => builder.Latest(team);
        // What the last build's truth tables, team sections and packing took.
        public double TruthSeconds { get; private set; }
        public double TotalTruthSeconds { get; private set; }
        public double SectionSeconds => builder.SectionSeconds;
        public double PackSeconds => builder.PackSeconds;

        // The public map, once the world has its navigation map.
        public C3PerceptionMap? Map(C3BotTerrain terrain, C3PerceptionGrid grid)
        {
            if (map != null) return map;
            if (maps.IsEmpty || !terrain.Known) return null;
            List<(uint Slot, float2 Position)> starts = new();
            if (grids.TryGetSingleton(out C3CombatTerritoryGrid territory) && territory.Blob.IsCreated)
            {
                ref BlobArray<C3TerritoryStartEntry> entries = ref territory.Blob.Value.Starts;
                for (int index = 0; index < entries.Length; index++) starts.Add((entries[index].Slot, entries[index].Position));
            }

            map = Public(terrain.Map(default), grid, starts.ToArray(), terrain.Walk());
            regions = new NativeArray<int>(map.Regions, Allocator.Persistent);
            return map;
        }

        // The public map on the perception grid, from the coarse map.
        internal static C3PerceptionMap Public(MapResponse coarse, C3PerceptionGrid grid, (uint Slot, float2 Position)[] starts,
            in C3WalkGrid walk)
        {
            byte[] cells = new byte[grid.CellCount];
            int[] labels = new int[grid.CellCount];
            float2 half = coarse.HalfSize;
            for (int cell = 0; cell < grid.CellCount; cell++)
            {
                float2 centre = grid.Centre(cell);
                int2 at = math.clamp((int2)math.floor((centre + half) / coarse.CellSize), 0,
                    new int2(coarse.Columns - 1, coarse.Rows - 1));
                int source = at.y * coarse.Columns + at.x;
                cells[cell] = (byte)coarse.Cells[source];
                labels[cell] = (int)coarse.Regions[source];
            }

            return C3PerceptionMap.Create(grid, cells, labels, starts, walk);
        }

        // Builds and publishes the index of every team memory; null while the
        // world has no map or no memory yet. lastCommands: each unit's last
        // admitted command number, of every seat.
        public C3PerceptionIndex? Build(C3TeamMemorySystem memory, C3BotTerrain terrain,
            NativeHashMap<ulong, double2> lastCommands) =>
            Schedule(memory, terrain, lastCommands) ? Finish() : null;

        public bool Pending => builder.Pending;

        // Every team section of the build in progress has been built.
        public bool Ready => builder.Ready;

        // Starts the next team section of the build in progress, or all.
        public void Step(bool all = false) => builder.Step(all);

        // Completes and publishes the build Schedule started.
        public C3PerceptionIndex Finish() => builder.Finish();

        // Waits for the jobs of a build in progress; it stays to be finished.
        public void Complete() => builder.Complete();

        // Reads the truth tables, copies the team memories (of the given
        // teams, or all) and starts the first team section on the job
        // workers; false while the world has no map or no memory yet.
        public bool Schedule(C3TeamMemorySystem memory, C3BotTerrain terrain,
            NativeHashMap<ulong, double2> lastCommands, HashSet<int>? teams = null)
        {
            if (!memory.Ready || memory.Teams.Count == 0) return false;
            C3VisionSystem? vision = world.GetExistingSystemManaged<C3VisionSystem>();
            if (vision == null || !vision.Grid.IsCreated) return false;
            if (Map(terrain, memory.Grid) is not { } publicMap) return false;
            NativeArray<C3PerceivedDefinition> definitions = memory.Definitions;
            if (!definitions.IsCreated) return false;
            C3SimulationClock clock = clocks.GetSingleton<C3SimulationClock>();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            GatherTruth(vision, clock, definitions);
            Relations(vision);
            TruthSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency;
            TotalTruthSeconds += TruthSeconds;
            ref C3VisionGrid grid = ref vision.Grid;
            C3PerceptionInputs inputs = new()
            {
                Tick = clock.Tick,
                TicksPerSecond = clock.TicksPerSecond,
                Grid = memory.Grid,
                Truth = truth.AsArray(),
                Definitions = definitions,
                Resources = resources.AsArray(),
                Visible = grid.Visible,
                TeamCount = grid.TeamCount,
                RevealedTeams = vision.RevealedTeams,
                Regions = regions,
                TeamOfSlot = teamOfSlot,
                Hostile = hostile,
                LastCommands = lastCommands,
                Ids = ids
            };
            builder.Schedule(inputs, memory.Teams, publicMap, teams);
            builder.Step();
            return true;
        }

        private void GatherTruth(C3VisionSystem vision, C3SimulationClock clock,
            NativeArray<C3PerceivedDefinition> definitions)
        {
            using ProfilerMarker.AutoScope scope = TruthMarker.Auto();
            EntityManager entities = world.EntityManager;
            entities.CompleteAllTrackedJobs();
            truth.Clear();
            int count = owned.CalculateEntityCount();
            truth.Capacity = math.max(truth.Capacity, count);
            ids.Clear();
            if (ids.Capacity < count) ids.Capacity = count;
            JobHandle gathered = new GatherTruthJob
            {
                Identities = entities.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Owners = entities.GetComponentTypeHandle<WorldEntityOwner>(true),
                Transforms = entities.GetComponentTypeHandle<LocalTransform>(true),
                Indices = entities.GetComponentTypeHandle<C3NationUnitIndex>(true),
                Lives = entities.GetComponentTypeHandle<C3LifeState>(true),
                Healths = entities.GetComponentTypeHandle<C3Health>(true),
                Activities = entities.GetComponentTypeHandle<C3UnitActivity>(true),
                Orders = entities.GetBufferTypeHandle<C3UnitOrder>(true),
                Revisions = entities.GetComponentTypeHandle<C3UnitOrderRevision>(true),
                Transports = entities.GetComponentTypeHandle<C3Transport>(true),
                Researches = entities.GetComponentTypeHandle<C3ResearchHostState>(true),
                Completions = entities.GetComponentTypeHandle<C3NavigationCompletion>(true),
                Combat = entities.GetComponentTypeHandle<C3CombatRuntime>(true),
                Cooldowns = entities.GetComponentTypeHandle<C3UnitAttackCooldown>(true),
                Policies = entities.GetComponentTypeHandle<C3CombatPolicy>(true),
                Squads = entities.GetComponentTypeHandle<C3SquadRuntime>(true),
                Sites = entities.GetComponentTypeHandle<C3ConstructionSite>(true),
                WallPieces = entities.GetComponentTypeHandle<C3WallPiece>(true),
                Turns = entities.GetComponentTypeHandle<C3BuildingTurn>(true),
                Interiors = entities.GetComponentTypeHandle<C3Interior>(true),
                ExitCorridors = entities.GetComponentTypeHandle<C3ExitCorridor>(true),
                TransportCorridors = entities.GetComponentTypeHandle<C3TransportCorridor>(true),
                Mines = entities.GetComponentTypeHandle<C3MineRuntime>(true),
                Occupants = entities.GetBufferTypeHandle<C3MineOccupant>(true),
                Passengers = entities.GetBufferTypeHandle<C3TransportPassenger>(true),
                Entities = entities.GetEntityTypeHandle(),
                Entries = vision.Entries,
                Definitions = definitions,
                Grid = world.GetExistingSystemManaged<C3TeamMemorySystem>().Grid,
                Tick = clock.Tick,
                TicksPerSecond = clock.TicksPerSecond,
                Truth = truth.AsParallelWriter(),
                Ids = ids.AsParallelWriter()
            }.ScheduleParallel(owned, default);
            resources.Clear();
            resources.Capacity = math.max(resources.Capacity, resourceQuery.CalculateEntityCount());
            JobHandle found = new GatherResourcesJob
            {
                Identities = entities.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Transforms = entities.GetComponentTypeHandle<LocalTransform>(true),
                Surfaces = entities.GetComponentTypeHandle<C3SurfaceResource>(true),
                Grid = world.GetExistingSystemManaged<C3TeamMemorySystem>().Grid,
                Resources = resources.AsParallelWriter()
            }.ScheduleParallel(resourceQuery, default);
            JobHandle.CompleteAll(ref gathered, ref found);
        }

        // By slot: its fog group and the slots it is hostile to.
        private void Relations(C3VisionSystem vision)
        {
            C3DiplomacySnapshot relations = diplomacy.IsEmpty
                ? default
                : new C3DiplomacySnapshot(world.EntityManager.GetBuffer<C3DiplomacyMask>(diplomacy.GetSingletonEntity(), true));
            for (uint slot = 0; slot < 65; slot++)
            {
                int team = vision.TeamOf(slot);
                teamOfSlot[(int)slot] = team is >= 0 and < 255 ? (byte)team : (byte)255;
                ulong mask = 0;
                if (slot > 0)
                    for (uint other = 1; other <= 64; other++)
                        if (other != slot && relations.IsHostile(slot, other))
                            mask |= 1UL << (int)(other - 1);
                hostile[(int)slot] = mask;
            }
        }

        public void Forget(int team) => builder.Forget(team);

        // The workers are joined: no seat pins an index.
        public void Dispose()
        {
            builder.Dispose();
            truth.Dispose();
            resources.Dispose();
            ids.Dispose();
            if (regions.IsCreated) regions.Dispose();
            teamOfSlot.Dispose();
            hostile.Dispose();
            if (world.IsCreated)
            {
                owned.Dispose();
                maps.Dispose();
                diplomacy.Dispose();
                clocks.Dispose();
                grids.Dispose();
                resourceQuery.Dispose();
            }
        }

        // The construction placement rule keeps a building off every
        // resource but wood, gatherable or not (C3ConstructionPlacement).
        [BurstCompile]
        private struct GatherResourcesJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3SurfaceResource> Surfaces;
            public C3PerceptionGrid Grid;
            public NativeList<C3PerceptionResource>.ParallelWriter Resources;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref Identities);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3SurfaceResource> surfaces = chunk.GetNativeArray(ref Surfaces);
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (surfaces[index].Kind == C3ResourceKind.Wood) continue;
                    float2 position = transforms[index].Position.xz;
                    Resources.AddNoResize(new C3PerceptionResource
                    {
                        Id = ids[index].Id.Value, X = position.x, Z = position.y, Cell = Grid.CellOf(position),
                        Kind = surfaces[index].Kind
                    });
                }
            }
        }

        [BurstCompile]
        private struct GatherTruthJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Indices;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3Health> Healths;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            [ReadOnly] public ComponentTypeHandle<C3UnitOrderRevision> Revisions;
            [ReadOnly] public ComponentTypeHandle<C3Transport> Transports;
            [ReadOnly] public ComponentTypeHandle<C3ResearchHostState> Researches;
            [ReadOnly] public ComponentTypeHandle<C3NavigationCompletion> Completions;
            [ReadOnly] public ComponentTypeHandle<C3CombatRuntime> Combat;
            [ReadOnly] public ComponentTypeHandle<C3UnitAttackCooldown> Cooldowns;
            [ReadOnly] public ComponentTypeHandle<C3CombatPolicy> Policies;
            [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> Squads;
            [ReadOnly] public ComponentTypeHandle<C3ConstructionSite> Sites;
            [ReadOnly] public ComponentTypeHandle<C3WallPiece> WallPieces;
            [ReadOnly] public ComponentTypeHandle<C3BuildingTurn> Turns;
            [ReadOnly] public ComponentTypeHandle<C3Interior> Interiors;
            [ReadOnly] public ComponentTypeHandle<C3ExitCorridor> ExitCorridors;
            [ReadOnly] public ComponentTypeHandle<C3TransportCorridor> TransportCorridors;
            [ReadOnly] public ComponentTypeHandle<C3MineRuntime> Mines;
            [ReadOnly] public BufferTypeHandle<C3MineOccupant> Occupants;
            [ReadOnly] public BufferTypeHandle<C3TransportPassenger> Passengers;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public NativeParallelHashMap<Entity, C3VisionEntry> Entries;
            [ReadOnly] public NativeArray<C3PerceivedDefinition> Definitions;
            public C3PerceptionGrid Grid;
            public ulong Tick;
            public int TicksPerSecond;
            public NativeList<C3PerceptionEntity>.ParallelWriter Truth;
            public NativeParallelHashSet<ulong>.ParallelWriter Ids;

            // The commands the shared rules allow it now.
            private static byte Commands(in C3PerceptionEntity row, in C3PerceivedDefinition facts)
            {
                bool land = facts.Medium != C3ObjectMedium.Water && facts.Mobile;
                bool takesOrders = (row.Flags & C3PerceivedFlags.CanOrder) != 0;
                C3BotCommands commands = 0;
                if (takesOrders && facts.Mobile && C3CommandRules.CanStandGround(facts.Armed)) commands |= C3BotCommands.StandGround;
                if (takesOrders && C3CommandRules.CanFormUp((facts.Flags & C3PerceivedFlags.Recruits) != 0, row.Squad, land))
                    commands |= C3BotCommands.FormUp;
                if (C3CommandRules.CanBoard(land, takesOrders)) commands |= C3BotCommands.Load;
                if (C3CommandRules.CanUnload(row.Moored != 0, row.Aboard)) commands |= C3BotCommands.Unload;
                if (facts.Capacity > 0 && C3CommandRules.CanFill(row.Moored != 0, row.Aboard, row.Room)) commands |= C3BotCommands.Fill;
                return (byte)commands;
            }

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref Identities);
                NativeArray<WorldEntityOwner> owners = chunk.GetNativeArray(ref Owners);
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                bool hasIndex = chunk.Has(ref Indices), hasLife = chunk.Has(ref Lives), hasHealth = chunk.Has(ref Healths),
                    hasActivity = chunk.Has(ref Activities), hasOrders = chunk.Has(ref Orders), hasCombat = chunk.Has(ref Combat),
                    hasCooldown = chunk.Has(ref Cooldowns), hasPolicy = chunk.Has(ref Policies), hasSquad = chunk.Has(ref Squads),
                    hasSite = chunk.Has(ref Sites), inside = chunk.Has(ref Interiors), hasMine = chunk.Has(ref Mines),
                    hasPassengers = chunk.Has(ref Passengers),
                    corridor = chunk.Has(ref ExitCorridors) || chunk.Has(ref TransportCorridors);
                NativeArray<C3NationUnitIndex> indices = hasIndex ? chunk.GetNativeArray(ref Indices) : default;
                NativeArray<C3LifeState> lives = hasLife ? chunk.GetNativeArray(ref Lives) : default;
                NativeArray<C3Health> healths = hasHealth ? chunk.GetNativeArray(ref Healths) : default;
                NativeArray<C3UnitActivity> activities = hasActivity ? chunk.GetNativeArray(ref Activities) : default;
                NativeArray<C3UnitOrderRevision> revisions = chunk.Has(ref Revisions) ? chunk.GetNativeArray(ref Revisions) : default;
                NativeArray<C3Transport> transports = chunk.Has(ref Transports) ? chunk.GetNativeArray(ref Transports) : default;
                NativeArray<C3ResearchHostState> researches = chunk.Has(ref Researches) ? chunk.GetNativeArray(ref Researches) : default;
                NativeArray<C3NavigationCompletion> completions =
                    chunk.Has(ref Completions) ? chunk.GetNativeArray(ref Completions) : default;
                BufferAccessor<C3UnitOrder> orders = hasOrders ? chunk.GetBufferAccessor(ref Orders) : default;
                NativeArray<C3CombatRuntime> combat = hasCombat ? chunk.GetNativeArray(ref Combat) : default;
                NativeArray<C3UnitAttackCooldown> cooldowns = hasCooldown ? chunk.GetNativeArray(ref Cooldowns) : default;
                NativeArray<C3CombatPolicy> policies = hasPolicy ? chunk.GetNativeArray(ref Policies) : default;
                NativeArray<C3SquadRuntime> squads = hasSquad ? chunk.GetNativeArray(ref Squads) : default;
                NativeArray<C3ConstructionSite> sites = hasSite ? chunk.GetNativeArray(ref Sites) : default;
                NativeArray<C3WallPiece> pieces = chunk.Has(ref WallPieces) ? chunk.GetNativeArray(ref WallPieces) : default;
                NativeArray<C3BuildingTurn> turns = chunk.Has(ref Turns) ? chunk.GetNativeArray(ref Turns) : default;
                NativeArray<C3Interior> interiors = inside ? chunk.GetNativeArray(ref Interiors) : default;
                NativeArray<C3MineRuntime> mines = hasMine ? chunk.GetNativeArray(ref Mines) : default;
                BufferAccessor<C3MineOccupant> occupants = hasMine ? chunk.GetBufferAccessor(ref Occupants) : default;
                BufferAccessor<C3TransportPassenger> passengers = hasPassengers ? chunk.GetBufferAccessor(ref Passengers) : default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (hasLife && !lives[index].IsAlive) continue;
                    LocalTransform transform = transforms[index];
                    int definition = hasIndex ? (int)indices[index].Value : 0;
                    C3PerceivedDefinition facts = definition > 0 && definition < Definitions.Length ? Definitions[definition] : default;
                    float2 facing = C3UnitKinematics.Facing(transform.Rotation, new float2(0, 1));
                    C3PerceptionEntity row = new()
                    {
                        Id = ids[index].Id.Value,
                        Slot = (byte)math.min(255, owners[index].SlotId.Value),
                        Team = C3VisionGrid.NoTeam,
                        X = transform.Position.x,
                        Z = transform.Position.z,
                        Facing = math.atan2(facing.x, facing.y),
                        Definition = definition,
                        Health = hasHealth ? healths[index].CurrentHitPoints : 0,
                        MaximumHealth = hasHealth ? healths[index].MaximumHitPoints : 0,
                        Cell = Grid.CellOf(transform.Position.xz),
                        Progress = -1,
                        Gathered = -1,
                        Flags = facts.Flags & (C3PerceivedFlags.Armed | C3PerceivedFlags.Mobile | C3PerceivedFlags.Building),
                        Shape = pieces.IsCreated ? pieces[index].Sprite : turns.IsCreated ? turns[index].Quarters : (byte)0
                    };
                    if (Entries.TryGetValue(entities[index], out C3VisionEntry entry))
                    {
                        row.VisibleTeams = entry.VisibleTeams;
                        row.Team = entry.Team;
                    }

                    if (hasActivity)
                    {
                        row.Activity = (byte)activities[index].Kind;
                        row.Gathered = activities[index].Kind switch
                        {
                            C3UnitActivityKind.GatheringWood => (sbyte)C3ResourceKind.Wood,
                            C3UnitActivityKind.GatheringStone => (sbyte)C3ResourceKind.Stone,
                            C3UnitActivityKind.GatheringFood => (sbyte)C3ResourceKind.Food,
                            _ => -1
                        };
                        if (activities[index].Kind == C3UnitActivityKind.Attacking) row.Flags |= C3PerceivedFlags.Engaged;
                    }

                    if (hasOrders && orders[index].Length > 0 && orders[index][0].Kind != 0)
                    {
                        C3UnitOrder head = orders[index][0];
                        row.Order = (byte)head.Kind;
                        row.Target = head.TargetEntityId;
                        row.OrderX = head.Destination.x;
                        row.OrderZ = head.Destination.y;
                        if (head.Kind == C3UnitOrderKind.Gather) row.Gathered = (sbyte)head.GatherResourceKind;
                    }

                    if (hasCombat)
                    {
                        C3CombatRuntime state = combat[index];
                        if (state.Phase != C3CombatPhase.Idle) row.Flags |= C3PerceivedFlags.Engaged;
                        if (state.TargetEntityId != 0) row.Target = state.TargetEntityId;
                    }

                    if (hasCooldown && cooldowns[index].ReadyTick > Tick)
                        row.Reload = (cooldowns[index].ReadyTick - Tick) / (float)math.max(1, TicksPerSecond);
                    if (hasPolicy) row.Stance = (byte)policies[index].Flags;
                    if (hasSquad) row.Squad = squads[index].SquadId;
                    if (hasSite && sites[index].Status != C3ConstructionStatus.Complete)
                    {
                        row.Progress = sites[index].Progress;
                        row.Flags |= C3PerceivedFlags.Site;
                    }

                    if (inside)
                    {
                        row.Inside = interiors[index].HostEntityId;
                        row.Flags |= C3PerceivedFlags.Inside;
                    }

                    if (hasOrders && !inside && !corridor) row.Flags |= C3PerceivedFlags.CanOrder;
                    if (hasMine)
                    {
                        row.MineCapacity = (byte)math.clamp(mines[index].BaseCapacity + mines[index].AdditionalCapacity, 0, 255);
                        row.MineOccupants = (byte)math.min(255, occupants[index].Length);
                    }

                    if (hasPassengers) row.Aboard = (ushort)math.min(ushort.MaxValue, passengers[index].Length);
                    if (revisions.IsCreated) row.OrderRevision = revisions[index].Value;
                    if (completions.IsCreated) row.Outcome = (byte)completions[index].Outcome;
                    if (transports.IsCreated)
                    {
                        C3Transport transport = transports[index];
                        row.Moored = transport.Moored;
                        bool ordered = hasOrders && orders[index].Length > 0;
                        row.Ferry = (byte)(transport.Moored != 0 ? C3BotFerryState.Moored
                            : transport.OpenTick != 0 || transport.Landing != 0 ? C3BotFerryState.Landing
                            : ordered ? C3BotFerryState.Sailing
                            : C3BotFerryState.Idle);
                        row.Room = (ushort)math.clamp(facts.Capacity + (researches.IsCreated ? researches[index].AddedTransport : 0), 0,
                            ushort.MaxValue);
                    }

                    row.Commands = Commands(row, facts);
                    Truth.AddNoResize(row);
                    Ids.Add(row.Id);
                }
            }
        }
    }
}
