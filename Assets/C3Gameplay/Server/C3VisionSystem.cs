// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    // Where fog of war places one owned entity or projectile, and what it
    // lends as a source.
    internal struct C3VisionEntry
    {
        // Position cell; -1 while the entity is out of the world (in a mine).
        public int Cell;
        // Owner's fog group (a projectile's is its shooter's owner's), or
        // C3VisionGrid.NoTeam for an unknown owner.
        public byte Team;
        // Stamped disk and cell, or -1 when the entity lends no sight.
        public int Disk;
        public int SourceCell;
        // Groups that see the entity: its own group always, others while its
        // cell is visible to them.
        public ulong VisibleTeams;
        // VisibleTeams, keeping a group for LeaveDelayTicks after it lost sight.
        public ulong InterestTeams;

        public readonly bool SamePlacement(in C3VisionEntry other) =>
            Cell == other.Cell && Team == other.Team && Disk == other.Disk;
    }

    // One entity's interest changed this tick.
    internal readonly struct C3VisionChange
    {
        public C3VisionChange(Entity entity, ulong previous, ulong current)
        {
            Entity = entity;
            Previous = previous;
            Current = current;
        }

        public Entity Entity { get; }
        public ulong Previous { get; }
        public ulong Current { get; }
    }

    internal readonly struct C3VisionLeave : IEquatable<C3VisionLeave>
    {
        public C3VisionLeave(Entity entity, int team)
        {
            Entity = entity;
            Team = team;
        }

        public Entity Entity { get; }
        public int Team { get; }

        public bool Equals(C3VisionLeave other) => Entity == other.Entity && Team == other.Team;
        public override int GetHashCode() => Entity.GetHashCode() * 67 + Team;
    }

    internal struct C3VisionPendingLeave
    {
        public C3VisionLeave Key;
        public ulong HiddenTick;
    }

    // When a chunk is next due, and the system version of its last visit.
    internal struct C3VisionChunkVisit
    {
        public ulong Due;
        public uint Version;
    }

    internal struct C3VisionChunkVisitRecord
    {
        public ulong Chunk;
        public ulong Due;
    }

    // Owns the server's fog of war: per-group sight coverage, each owned
    // entity's and projectile's VisibleTeams, and the InterestTeams
    // replication reads. Authority never reads it.
    //
    // A source is an owned, alive, built entity in the world, as dead,
    // unbuilt and invisible objects see nothing in the original. Sources
    // restamp only when they change cell, radius or group. Every chunk is
    // visited once per vision period (VisionHz), on its own schedule keyed
    // by its sequence number, so chunks being created, freed or renumbered
    // around it never delay it; phases are spread by sequence number, and a
    // visit skips a chunk nothing changed in since its last one. Entity
    // visibility is recomputed only for entities in cells that flipped and
    // for re-placed entities.
    //
    // Units and buildings, and projectiles in flight, are tracked as two
    // memberships: projectiles come and go every combat tick, and their
    // removals are found among projectiles only.
    //
    // Interest gains a group at once and drops it only after the group has
    // not seen the entity for LeaveDelayTicks, so a unit on the edge of sight
    // is not removed from and sent to a client every step.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup), OrderFirst = true)]
    public partial class C3VisionSystem : SystemBase
    {
        // The original refreshes fog inside the engine at an unexported rate; four
        // updates a second keep a walking unit (about 1 unit/s) within a
        // fraction of a cell of its sight.
        internal const int VisionHz = 4;
        // Coarse cells keep stamps and flips cheap. The disks are
        // conservative (C3VisionGrid), so interest holds everything the
        // original could show; the client hides the rest with its one-unit grid.
        internal const int CellSize = 8;
        // Below this many entities a bucket is re-placed on the calling
        // thread: waking workers costs more than the work.
        private const int ParallelBucketEntities = 4096;

        private static readonly ProfilerMarker StepMarker = new("C3.Vision.Step");
        private static readonly ProfilerMarker SynchronizeMarker = new("C3.Vision.Synchronize");

        private C3VisionGrid grid;
        private NativeArray<byte> teamBySlot;
        private NativeArray<int> diskByDefinition;
        private NativeParallelHashMap<Entity, C3VisionEntry> entries;
        private NativeParallelMultiHashMap<int, Entity> subjectsByCell;
        private NativeList<Entity> added;
        private NativeList<Entity> removed;
        private NativeList<C3VisionPlacement> placements;
        private NativeList<C3VisionFlip> flips;
        private NativeParallelHashSet<Entity> dirty;
        private NativeList<C3VisionChange> changes;
        private NativeList<C3VisionChange> sightChanges;
        // Groups losing sight wait here, oldest first; a newer loss of the
        // same group and entity supersedes an older one.
        private NativeQueue<C3VisionPendingLeave> leaves;
        private NativeParallelHashMap<C3VisionLeave, ulong> hiddenSince;
        private NativeParallelHashMap<ulong, C3VisionChunkVisit> chunkVisits;
        private NativeList<C3VisionChunkVisitRecord> visited;
        private EntityQuery members;
        private Membership units;
        private Membership projectiles;
        private NativeParallelHashSet<Entity> projectileEntries;
        private int period = 1;
        private ulong leaveDelayTicks;

        // Groups with a balloon (C3VisionTeam.Revealed): they see the whole
        // map. Sight and interest ignore it; a connection's view applies it.
        public ulong RevealedTeams { get; private set; }

        private readonly List<(uint PlayerSlot, float2 Center, int Radius)> missionReveals = new();

        public void AddMissionReveal(uint playerSlot, float2 center, float radius)
        {
            int r = math.max(1, (int)math.ceil(radius));
            if (missionReveals.Contains((playerSlot, center, r))) return;
            missionReveals.Add((playerSlot, center, r));
            if (!grid.IsCreated) return;
            StampMissionReveal(playerSlot, center, r);
        }

        public void ClearMissionReveals()
        {
            if (missionReveals.Count == 0) return;
            missionReveals.Clear();
            if (grid.IsCreated) Rebuild();
        }

        private void StampMissionReveal(uint playerSlot, float2 center, int radius)
        {
            int team = TeamOf(playerSlot);
            if (team < 0) return;
            int cell = grid.CellOf(center);
            if (cell < 0) return;
            int disk = grid.AddDisk(radius);
            grid.Stamp((byte)team, cell, disk, 1);
        }

        private struct Membership
        {
            public EntityQuery Query;
            public ulong Signature;
            public uint Version;
            public int Count;
        }

        internal ref C3VisionGrid Grid => ref grid;
        internal NativeParallelHashMap<Entity, C3VisionEntry> Entries => entries;
        // Each slot's fog group (TeamOf); uncreated before the first step.
        internal NativeArray<byte> TeamBySlot => teamBySlot;
        // Interest changes of the last update, in no particular order.
        internal NativeList<C3VisionChange> Changes => changes;
        // VisibleTeams changes of the last update, in no particular order:
        // what team memory follows sight by.
        internal NativeList<C3VisionChange> SightChanges => sightChanges;
        // Cells whose visibility flipped in the last update.
        internal NativeList<C3VisionFlip> Flips => flips;
        // Ticks between two visits of one chunk: the fog's cadence.
        internal int Period => period;

        protected override void OnCreate()
        {
            // Balloons are scenery every group may see (C3Balloon).
            members = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform>()
                .WithAny<WorldEntityOwner, C3ProjectileState>()
                .WithNone<C3Balloon, C3ExplosionFlight>()
                .Build(this);
            units.Query = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, WorldEntityOwner>()
                .WithNone<C3Balloon>()
                .Build(this);
            projectiles.Query = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform, C3ProjectileState>()
                .WithNone<WorldEntityOwner, C3ExplosionFlight>()
                .Build(this);
            projectileEntries = new NativeParallelHashSet<Entity>(256, Allocator.Persistent);
            chunkVisits = new NativeParallelHashMap<ulong, C3VisionChunkVisit>(256, Allocator.Persistent);
            visited = new NativeList<C3VisionChunkVisitRecord>(Allocator.Persistent);
            entries = new NativeParallelHashMap<Entity, C3VisionEntry>(1024, Allocator.Persistent);
            subjectsByCell = new NativeParallelMultiHashMap<int, Entity>(1024, Allocator.Persistent);
            added = new NativeList<Entity>(Allocator.Persistent);
            removed = new NativeList<Entity>(Allocator.Persistent);
            placements = new NativeList<C3VisionPlacement>(Allocator.Persistent);
            flips = new NativeList<C3VisionFlip>(Allocator.Persistent);
            dirty = new NativeParallelHashSet<Entity>(1024, Allocator.Persistent);
            changes = new NativeList<C3VisionChange>(Allocator.Persistent);
            sightChanges = new NativeList<C3VisionChange>(Allocator.Persistent);
            leaves = new NativeQueue<C3VisionPendingLeave>(Allocator.Persistent);
            hiddenSince = new NativeParallelHashMap<C3VisionLeave, ulong>(256, Allocator.Persistent);
            RequireForUpdate<C3SimulationClock>();
            RequireForUpdate<C3VisionTeam>();
            RequireForUpdate<C3CombatTerrain>();
            RequireForUpdate<C3NationUnitCatalogReference>();
        }

        protected override void OnDestroy()
        {
            grid.Dispose();
            if (teamBySlot.IsCreated) teamBySlot.Dispose();
            if (diskByDefinition.IsCreated) diskByDefinition.Dispose();
            entries.Dispose();
            projectileEntries.Dispose();
            chunkVisits.Dispose();
            visited.Dispose();
            subjectsByCell.Dispose();
            added.Dispose();
            removed.Dispose();
            placements.Dispose();
            flips.Dispose();
            dirty.Dispose();
            changes.Dispose();
            sightChanges.Dispose();
            leaves.Dispose();
            hiddenSince.Dispose();
        }

        protected override void OnUpdate()
        {
            using var step = StepMarker.Auto();
            if (!grid.IsCreated) Initialize();
            CompleteInputs();
            if (keepChanges) keepChanges = false;
            else changes.Clear();
            sightChanges.Clear();
            ulong tick = SystemAPI.GetSingleton<C3SimulationClock>().Tick;
            ReadRevealed();
            Synchronize();
            Refresh(all: false, tick);
        }

        // Re-places every member now, as if every chunk were due.
        internal void RefreshAll()
        {
            CompleteInputs();
            if (!keepChanges) changes.Clear();
            sightChanges.Clear();
            ReadRevealed();
            Synchronize();
            Refresh(all: true, SystemAPI.GetSingleton<C3SimulationClock>().Tick);
            keepChanges = true;
        }

        // A full refresh between steps, as a mission resetting its reveals
        // makes one before the tick's step, keeps its interest changes for
        // replication after that step: cleared there, they would leave
        // connections holding what their groups lost.
        private bool keepChanges;

        // A server held from its first tick (the start hold) has never run a
        // vision step; a client loading meanwhile still gets exactly what
        // its group sees.
        internal void RefreshBeforeFirstStep()
        {
            if (grid.IsCreated) return;
            Initialize();
            RefreshAll();
        }

        // Forgets every stamp and placement and registers the members again,
        // as a fresh server would.
        internal void Rebuild()
        {
            grid.Dispose();
            teamBySlot.Dispose();
            diskByDefinition.Dispose();
            entries.Clear();
            projectileEntries.Clear();
            chunkVisits.Clear();
            subjectsByCell.Clear();
            leaves.Clear();
            hiddenSince.Clear();
            units = new Membership { Query = units.Query };
            projectiles = new Membership { Query = projectiles.Query };
            Initialize();
            RefreshAll();
        }

        public bool IsVisible(int team, float2 position) =>
            team >= 0 && team < grid.TeamCount && grid.IsVisible(team, grid.CellOf(position));

        // The groups that see a position now.
        public ulong VisibleTeams(float2 position) => grid.VisibleTeams(grid.CellOf(position));

        // Unowned entities (environment, resources) are public: every group
        // sees them. Owned ones are seen by their group and by groups whose
        // view covers their cell.
        public ulong VisibleTeams(Entity entity) =>
            entries.TryGetValue(entity, out C3VisionEntry entry) ? entry.VisibleTeams : ulong.MaxValue;

        public ulong InterestTeams(Entity entity) => InterestTeams(entries, entity);

        internal static ulong InterestTeams(in NativeParallelHashMap<Entity, C3VisionEntry> entries, Entity entity) =>
            entries.TryGetValue(entity, out C3VisionEntry entry) ? entry.InterestTeams : ulong.MaxValue;

        public bool IsVisible(int team, Entity entity) =>
            team >= 0 && team < C3VisionTeam.Maximum && (VisibleTeams(entity) & 1UL << team) != 0;

        // The fog group of a player slot, or -1 for an unknown slot.
        public int TeamOf(uint slot) => TeamOf(teamBySlot, slot);

        internal static int TeamOf(in NativeArray<byte> teamBySlot, uint slot) =>
            slot < teamBySlot.Length && teamBySlot[(int)slot] != C3VisionGrid.NoTeam ? teamBySlot[(int)slot] : -1;

        private void Initialize()
        {
            DynamicBuffer<C3VisionTeam> teams = SystemAPI.GetSingletonBuffer<C3VisionTeam>(true);
            uint maximumSlot = 0;
            int teamCount = 0;
            foreach (C3VisionTeam team in teams)
            {
                maximumSlot = math.max(maximumSlot, team.PlayerSlot);
                teamCount = math.max(teamCount, team.Team + 1);
            }
            teamBySlot = new NativeArray<byte>((int)maximumSlot + 1, Allocator.Persistent);
            for (int slot = 0; slot < teamBySlot.Length; slot++) teamBySlot[slot] = C3VisionGrid.NoTeam;
            foreach (C3VisionTeam team in teams) teamBySlot[(int)team.PlayerSlot] = team.Team;

            BlobAssetReference<C3CombatTerrainBlob> terrain = SystemAPI.GetSingleton<C3CombatTerrain>().Blob;
            grid = new C3VisionGrid(terrain.Value.Width, terrain.Value.Height, CellSize, teamCount, Allocator.Persistent);

            // One disk per distinct radius; definitions index their disk.
            BlobAssetReference<C3NationUnitCatalogBlob> catalog = SystemAPI
                .GetSingleton<C3NationUnitCatalogReference>().Blob;
            int definitionCount = catalog.Value.NationUnits.Length;
            diskByDefinition = new NativeArray<int>(definitionCount, Allocator.Persistent);
            using var diskByRadius = new NativeHashMap<int, int>(16, Allocator.Temp);
            for (int index = 0; index < definitionCount; index++)
            {
                int radius = (int)catalog.Value.DefinitionAt(index).VisionRadius;
                if (radius <= 0)
                {
                    diskByDefinition[index] = -1;
                    continue;
                }
                if (!diskByRadius.TryGetValue(radius, out int disk))
                {
                    disk = grid.AddDisk(radius);
                    diskByRadius.Add(radius, disk);
                }
                diskByDefinition[index] = disk;
            }

            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            period = math.max(1, clock.TicksPerSecond / VisionHz);
            // About a second, as a whole number of vision periods.
            leaveDelayTicks = (ulong)(period * VisionHz);

            foreach ((uint slot, float2 center, int radius) in missionReveals)
                StampMissionReveal(slot, center, radius);
        }

        private void ReadRevealed()
        {
            ulong revealed = 0;
            C3BalloonRule rule = SystemAPI.TryGetSingleton(out C3MatchRuleSet set) ? set.Rules.Balloon : C3BalloonRule.Default;
            foreach (C3VisionTeam team in SystemAPI.GetSingletonBuffer<C3VisionTeam>(true))
                if (team.RevealedUnder(rule)) revealed |= 1UL << team.Team;
            RevealedTeams = revealed;
        }

        private void CompleteInputs()
        {
            EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            EntityManager.CompleteDependencyBeforeRO<WorldEntityOwner>();
            EntityManager.CompleteDependencyBeforeRO<C3NationUnitIndex>();
            EntityManager.CompleteDependencyBeforeRO<C3LifeState>();
            EntityManager.CompleteDependencyBeforeRO<C3ConstructionSite>();
            EntityManager.CompleteDependencyBeforeRO<C3Interior>();
            EntityManager.CompleteDependencyBeforeRO<C3ProjectileState>();
        }

        private void Synchronize()
        {
            bool unitsChanged = Changed(ref units);
            bool projectilesChanged = Changed(ref projectiles);
            if (!unitsChanged && !projectilesChanged) return;
            using var profile = SynchronizeMarker.Auto();
            added.Clear();
            removed.Clear();
            // Only chunks that gained or lost entities can hold new members;
            // deaths and archetype moves keep members, so only a count that
            // does not add up needs the removal scan, and a projectile's
            // scans projectiles only.
            bool unitsRemoved = unitsChanged && FindNew(ref units);
            int addedUnits = added.Length;
            bool projectilesRemoved = projectilesChanged && FindNew(ref projectiles);
            int count = units.Count + projectiles.Count;
            // Doubling: an exact fit rehashes the whole map at every spawn.
            if (entries.Capacity < count) entries.Capacity = math.max(count, entries.Capacity * 2);
            if (subjectsByCell.Capacity < count) subjectsByCell.Capacity = math.max(count, subjectsByCell.Capacity * 2);
            if (dirty.Capacity < count) dirty.Capacity = math.max(count, dirty.Capacity * 2);
            removed.Capacity = math.max(removed.Capacity, unitsRemoved ? entries.Capacity : projectileEntries.Capacity);
            new ApplyMembership
            {
                Grid = grid,
                TeamBySlot = teamBySlot,
                DiskByDefinition = diskByDefinition,
                Entries = entries,
                ProjectileEntries = projectileEntries,
                SubjectsByCell = subjectsByCell,
                HiddenSince = hiddenSince,
                Dirty = dirty,
                Changes = changes,
                Added = added.AsArray(),
                AddedUnits = addedUnits,
                Removed = removed,
                FindRemovedUnits = unitsRemoved,
                FindRemovedProjectiles = projectilesRemoved,
                Units = units.Query.GetEntityQueryMask(),
                Projectiles = projectiles.Query.GetEntityQueryMask(),
                Transforms = GetComponentLookup<LocalTransform>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Lives = GetComponentLookup<C3LifeState>(true),
                Sites = GetComponentLookup<C3ConstructionSite>(true),
                Interiors = GetComponentLookup<C3Interior>(true),
                ProjectileStates = GetComponentLookup<C3ProjectileState>(true)
            }.Run();
        }

        private static bool Changed(ref Membership membership)
        {
            ulong signature = C3UnitWorkQuery.MembershipSignature(membership.Query);
            if (signature == membership.Signature) return false;
            membership.Signature = signature;
            return true;
        }

        // Appends the membership's new entities; true when some left.
        private bool FindNew(ref Membership membership)
        {
            int before = added.Length;
            int count = membership.Query.CalculateEntityCount();
            added.Capacity = math.max(added.Capacity, before + count);
            new FindNewMembers
            {
                Entities = GetEntityTypeHandle(),
                Entries = entries,
                Added = added,
                Version = membership.Version
            }.Run(membership.Query);
            membership.Version = EntityManager.GlobalSystemVersion;
            bool removals = membership.Count + added.Length - before != count;
            membership.Count = count;
            return removals;
        }

        private void Refresh(bool all, ulong tick)
        {
            placements.Clear();
            placements.Capacity = math.max(placements.Capacity, members.CalculateEntityCount());
            int chunks = members.CalculateChunkCountWithoutFiltering();
            visited.Clear();
            visited.Capacity = math.max(visited.Capacity, chunks);
            // Freed chunks leave their schedules behind; drop them now and
            // then.
            if (chunkVisits.Count() > 2 * chunks + 64) PruneChunkVisits();
            var detect = new DetectPlacements
            {
                Entities = GetEntityTypeHandle(),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Owners = GetComponentTypeHandle<WorldEntityOwner>(true),
                Definitions = GetComponentTypeHandle<C3NationUnitIndex>(true),
                Lives = GetComponentTypeHandle<C3LifeState>(true),
                Sites = GetComponentTypeHandle<C3ConstructionSite>(true),
                Interiors = GetComponentTypeHandle<C3Interior>(true),
                Projectiles = GetComponentTypeHandle<C3ProjectileState>(true),
                Grid = grid,
                TeamBySlot = teamBySlot,
                DiskByDefinition = diskByDefinition,
                Entries = entries,
                ChunkVisits = chunkVisits,
                Tick = tick,
                Period = (ulong)period,
                All = all,
                Visited = visited.AsParallelWriter(),
                Placements = placements.AsParallelWriter()
            };
            var apply = new ApplyPlacements
            {
                Grid = grid,
                Entries = entries,
                SubjectsByCell = subjectsByCell,
                Placements = placements,
                Flips = flips,
                Dirty = dirty,
                Changes = changes,
                SightChanges = sightChanges,
                Leaves = leaves,
                HiddenSince = hiddenSince,
                Tick = tick,
                LeaveDelayTicks = leaveDelayTicks,
                ChunkVisits = chunkVisits,
                Visited = visited,
                Version = EntityManager.GlobalSystemVersion
            };
            if (members.CalculateEntityCount() / (all ? 1 : period) < ParallelBucketEntities)
            {
                detect.Run(members);
                apply.Run();
            }
            else
            {
                apply.Schedule(detect.ScheduleParallel(members, default)).Complete();
            }
        }

        private void PruneChunkVisits()
        {
            using NativeArray<ArchetypeChunk> live = members.ToArchetypeChunkArray(Allocator.Temp);
            using var keep = new NativeHashSet<ulong>(live.Length, Allocator.Temp);
            foreach (ArchetypeChunk chunk in live) keep.Add(chunk.SequenceNumber);
            using NativeArray<ulong> known = chunkVisits.GetKeyArray(Allocator.Temp);
            foreach (ulong chunk in known)
                if (!keep.Contains(chunk)) chunkVisits.Remove(chunk);
        }

        internal struct C3VisionPlacement
        {
            public Entity Entity;
            public C3VisionEntry Next;
        }

        private static C3VisionEntry Place(in C3VisionGrid grid, in NativeArray<byte> teamBySlot,
            in NativeArray<int> diskByDefinition, float3 position, uint owner, int definition,
            bool alive, bool built, bool inside)
        {
            byte team = owner < teamBySlot.Length ? teamBySlot[(int)owner] : C3VisionGrid.NoTeam;
            int cell = inside ? -1 : grid.CellOf(position.xz);
            int disk = team != C3VisionGrid.NoTeam && alive && built && !inside &&
                definition >= 0 && definition < diskByDefinition.Length ? diskByDefinition[definition] : -1;
            return new C3VisionEntry
            {
                Cell = cell,
                Team = team,
                Disk = disk,
                SourceCell = disk >= 0 ? cell : -1
            };
        }

        private static bool Built(bool hasSite, in C3ConstructionSite site) =>
            !hasSite || site.Status == C3ConstructionStatus.Complete;

        // An owner without a fog group (no participant has its slot) is
        // public, like an unowned entity: no group's fog hides it.
        private static ulong Mask(in C3VisionGrid grid, in C3VisionEntry entry)
        {
            if (entry.Team == C3VisionGrid.NoTeam) return ulong.MaxValue;
            ulong own = 1UL << entry.Team;
            return entry.Cell < 0 ? own : own | grid.VisibleTeams(entry.Cell);
        }

        private static void RemoveSubject(ref NativeParallelMultiHashMap<int, Entity> subjects, int cell, Entity entity)
        {
            if (cell < 0 || !subjects.TryGetFirstValue(cell, out Entity member, out var iterator)) return;
            do
            {
                if (member != entity) continue;
                subjects.Remove(iterator);
                return;
            } while (subjects.TryGetNextValue(out member, ref iterator));
        }

        [BurstCompile]
        private struct FindNewMembers : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public NativeParallelHashMap<Entity, C3VisionEntry> Entries;
            public NativeList<Entity> Added;
            public uint Version;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (!chunk.DidOrderChange(Version)) return;
                foreach (Entity entity in chunk.GetNativeArray(Entities))
                    if (!Entries.ContainsKey(entity)) Added.AddNoResize(entity);
            }
        }

        [BurstCompile]
        private struct ApplyMembership : IJob
        {
            private static readonly ProfilerMarker Marker = new("C3.Vision.Membership");

            public C3VisionGrid Grid;
            [ReadOnly] public NativeArray<byte> TeamBySlot;
            [ReadOnly] public NativeArray<int> DiskByDefinition;
            public NativeParallelHashMap<Entity, C3VisionEntry> Entries;
            public NativeParallelHashSet<Entity> ProjectileEntries;
            public NativeParallelMultiHashMap<int, Entity> SubjectsByCell;
            public NativeParallelHashMap<C3VisionLeave, ulong> HiddenSince;
            public NativeParallelHashSet<Entity> Dirty;
            public NativeList<C3VisionChange> Changes;
            [ReadOnly] public NativeArray<Entity> Added;
            // Added holds new units first, then new projectiles.
            public int AddedUnits;
            public NativeList<Entity> Removed;
            public bool FindRemovedUnits;
            public bool FindRemovedProjectiles;
            public EntityQueryMask Units;
            public EntityQueryMask Projectiles;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> Sites;
            [ReadOnly] public ComponentLookup<C3Interior> Interiors;
            [ReadOnly] public ComponentLookup<C3ProjectileState> ProjectileStates;

            public void Execute()
            {
                using var profile = Marker.Auto();
                if (FindRemovedUnits)
                {
                    foreach (var entry in Entries)
                        if (!ProjectileEntries.Contains(entry.Key) && !Units.MatchesIgnoreFilter(entry.Key))
                            Removed.AddNoResize(entry.Key);
                }
                if (FindRemovedProjectiles)
                {
                    foreach (Entity projectile in ProjectileEntries)
                        if (!Projectiles.MatchesIgnoreFilter(projectile)) Removed.AddNoResize(projectile);
                }
                foreach (Entity entity in Removed)
                {
                    C3VisionEntry entry = Entries[entity];
                    if (entry.Disk >= 0) Grid.Stamp(entry.Team, entry.SourceCell, entry.Disk, -1);
                    RemoveSubject(ref SubjectsByCell, entry.Cell, entity);
                    for (ulong leaving = entry.InterestTeams & ~entry.VisibleTeams; leaving != 0; leaving &= leaving - 1)
                        HiddenSince.Remove(new C3VisionLeave(entity, math.tzcnt(leaving)));
                    Entries.Remove(entity);
                    ProjectileEntries.Remove(entity);
                }

                for (int index = 0; index < Added.Length; index++)
                {
                    Entity entity = Added[index];
                    if (index >= AddedUnits) ProjectileEntries.Add(entity);
                    bool hasSite = Sites.TryGetComponent(entity, out C3ConstructionSite site);
                    uint owner = Owners.TryGetComponent(entity, out WorldEntityOwner ownership)
                        ? ownership.SlotId.Value
                        : ProjectileStates[entity].SourceOwnerSlot;
                    C3VisionEntry entry = Place(Grid, TeamBySlot, DiskByDefinition,
                        Transforms[entity].Position, owner,
                        Definitions.TryGetComponent(entity, out C3NationUnitIndex definition)
                            ? definition.BlobArrayIndex : -1,
                        !Lives.TryGetComponent(entity, out C3LifeState life) || life.IsAlive,
                        Built(hasSite, site), Interiors.HasComponent(entity));
                    // New members are seen only by their own group until the
                    // visibility pass below resolves their cell.
                    entry.VisibleTeams = entry.InterestTeams =
                        entry.Team != C3VisionGrid.NoTeam ? 1UL << entry.Team : ulong.MaxValue;
                    // Without an entry every group had it in its interest
                    // (InterestTeams): one made after this pass in a tick, as
                    // a scenario script makes one, went to every connection.
                    // The change takes it back from the groups it leaves.
                    Changes.Add(new C3VisionChange(entity, ulong.MaxValue, entry.InterestTeams));
                    if (entry.Disk >= 0) Grid.Stamp(entry.Team, entry.SourceCell, entry.Disk, 1);
                    if (entry.Cell >= 0) SubjectsByCell.Add(entry.Cell, entity);
                    Entries.Add(entity, entry);
                    Dirty.Add(entity);
                }
            }
        }

        [BurstCompile]
        private struct DetectPlacements : IJobChunk
        {
            private static readonly ProfilerMarker Marker = new("C3.Vision.Detect");

            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            [ReadOnly] public ComponentTypeHandle<C3ConstructionSite> Sites;
            [ReadOnly] public ComponentTypeHandle<C3Interior> Interiors;
            [ReadOnly] public ComponentTypeHandle<C3ProjectileState> Projectiles;
            [ReadOnly] public C3VisionGrid Grid;
            [ReadOnly] public NativeArray<byte> TeamBySlot;
            [ReadOnly] public NativeArray<int> DiskByDefinition;
            [ReadOnly] public NativeParallelHashMap<Entity, C3VisionEntry> Entries;
            [ReadOnly] public NativeParallelHashMap<ulong, C3VisionChunkVisit> ChunkVisits;
            public ulong Tick;
            public ulong Period;
            public bool All;
            public NativeList<C3VisionChunkVisitRecord>.ParallelWriter Visited;
            public NativeList<C3VisionPlacement>.ParallelWriter Placements;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                ulong key = chunk.SequenceNumber;
                bool known = ChunkVisits.TryGetValue(key, out C3VisionChunkVisit visit);
                if (known && !All && Tick < visit.Due) return;
                // A new chunk's first visit is now; its next ones follow its
                // own phase, spread by sequence number.
                Visited.AddNoResize(new C3VisionChunkVisitRecord
                {
                    Chunk = key,
                    Due = !known ? Tick + 1 + key % Period : All ? visit.Due : Tick + Period
                });
                uint version = known && !All ? visit.Version : 0;
                // Placement reads only these components; a chunk none of them
                // changed in since its last visit keeps every placement.
                if (!chunk.DidOrderChange(version) &&
                    !chunk.DidChange(ref Transforms, version) &&
                    !chunk.DidChange(ref Owners, version) &&
                    !chunk.DidChange(ref Lives, version) &&
                    !chunk.DidChange(ref Sites, version))
                    return;

                using var profile = Marker.Auto();
                var entities = chunk.GetNativeArray(Entities);
                var transforms = chunk.GetNativeArray(ref Transforms);
                bool hasOwners = chunk.Has(ref Owners);
                var owners = hasOwners ? chunk.GetNativeArray(ref Owners) : default;
                var projectiles = hasOwners ? default : chunk.GetNativeArray(ref Projectiles);
                bool hasDefinitions = chunk.Has(ref Definitions);
                var definitions = hasDefinitions ? chunk.GetNativeArray(ref Definitions) : default;
                bool hasLives = chunk.Has(ref Lives);
                var lives = hasLives ? chunk.GetNativeArray(ref Lives) : default;
                bool hasSites = chunk.Has(ref Sites);
                var sites = hasSites ? chunk.GetNativeArray(ref Sites) : default;
                bool inside = chunk.Has(ref Interiors);
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (!Entries.TryGetValue(entities[index], out C3VisionEntry current)) continue;
                    C3VisionEntry next = Place(Grid, TeamBySlot, DiskByDefinition, transforms[index].Position,
                        hasOwners ? owners[index].SlotId.Value : projectiles[index].SourceOwnerSlot,
                        hasDefinitions ? definitions[index].BlobArrayIndex : -1,
                        !hasLives || lives[index].IsAlive,
                        Built(hasSites, hasSites ? sites[index] : default), inside);
                    if (!next.SamePlacement(current))
                        Placements.AddNoResize(new C3VisionPlacement { Entity = entities[index], Next = next });
                }
            }
        }

        [BurstCompile]
        private struct ApplyPlacements : IJob
        {
            private static readonly ProfilerMarker Marker = new("C3.Vision.Apply");

            public C3VisionGrid Grid;
            public NativeParallelHashMap<Entity, C3VisionEntry> Entries;
            public NativeParallelMultiHashMap<int, Entity> SubjectsByCell;
            [ReadOnly] public NativeList<C3VisionPlacement> Placements;
            public NativeList<C3VisionFlip> Flips;
            public NativeParallelHashSet<Entity> Dirty;
            public NativeList<C3VisionChange> Changes;
            public NativeList<C3VisionChange> SightChanges;
            public NativeQueue<C3VisionPendingLeave> Leaves;
            public NativeParallelHashMap<C3VisionLeave, ulong> HiddenSince;
            public ulong Tick;
            public ulong LeaveDelayTicks;
            public NativeParallelHashMap<ulong, C3VisionChunkVisit> ChunkVisits;
            [ReadOnly] public NativeList<C3VisionChunkVisitRecord> Visited;
            public uint Version;

            public void Execute()
            {
                using var profile = Marker.Auto();
                foreach (C3VisionChunkVisitRecord record in Visited)
                    ChunkVisits[record.Chunk] = new C3VisionChunkVisit { Due = record.Due, Version = Version };
                foreach (C3VisionPlacement placement in Placements)
                {
                    C3VisionEntry current = Entries[placement.Entity];
                    C3VisionEntry next = placement.Next;
                    next.VisibleTeams = current.VisibleTeams;
                    next.InterestTeams = current.InterestTeams;
                    if (current.Disk >= 0 && next.Disk >= 0)
                    {
                        Grid.Move(current.Team, current.SourceCell, current.Disk, next.Team, next.SourceCell, next.Disk);
                    }
                    else
                    {
                        if (current.Disk >= 0) Grid.Stamp(current.Team, current.SourceCell, current.Disk, -1);
                        if (next.Disk >= 0) Grid.Stamp(next.Team, next.SourceCell, next.Disk, 1);
                    }
                    if (current.Cell != next.Cell)
                    {
                        RemoveSubject(ref SubjectsByCell, current.Cell, placement.Entity);
                        if (next.Cell >= 0) SubjectsByCell.Add(next.Cell, placement.Entity);
                    }
                    Entries[placement.Entity] = next;
                    Dirty.Add(placement.Entity);
                }

                Flips.Clear();
                Grid.Publish(Flips);
                foreach (C3VisionFlip flip in Flips)
                {
                    if (!SubjectsByCell.TryGetFirstValue(flip.Cell, out Entity subject, out var iterator)) continue;
                    do Dirty.Add(subject);
                    while (SubjectsByCell.TryGetNextValue(out subject, ref iterator));
                }

                foreach (Entity entity in Dirty)
                {
                    C3VisionEntry entry = Entries[entity];
                    ulong visible = Mask(Grid, entry);
                    ulong interest = entry.InterestTeams | visible;
                    for (ulong gained = visible & ~entry.VisibleTeams; gained != 0; gained &= gained - 1)
                        HiddenSince.Remove(new C3VisionLeave(entity, math.tzcnt(gained)));
                    for (ulong lost = entry.VisibleTeams & ~visible; lost != 0; lost &= lost - 1)
                    {
                        var key = new C3VisionLeave(entity, math.tzcnt(lost));
                        HiddenSince[key] = Tick;
                        Leaves.Enqueue(new C3VisionPendingLeave { Key = key, HiddenTick = Tick });
                    }
                    if (interest != entry.InterestTeams)
                        Changes.Add(new C3VisionChange(entity, entry.InterestTeams, interest));
                    if (visible != entry.VisibleTeams)
                        SightChanges.Add(new C3VisionChange(entity, entry.VisibleTeams, visible));
                    entry.VisibleTeams = visible;
                    entry.InterestTeams = interest;
                    Entries[entity] = entry;
                }
                Dirty.Clear();

                while (!Leaves.IsEmpty() && Leaves.Peek().HiddenTick + LeaveDelayTicks <= Tick)
                {
                    C3VisionPendingLeave leave = Leaves.Dequeue();
                    // A later loss or a regained sight superseded this one.
                    if (!HiddenSince.TryGetValue(leave.Key, out ulong hidden) || hidden != leave.HiddenTick) continue;
                    HiddenSince.Remove(leave.Key);
                    C3VisionEntry entry = Entries[leave.Key.Entity];
                    ulong interest = entry.InterestTeams & ~(1UL << leave.Key.Team);
                    Changes.Add(new C3VisionChange(leave.Key.Entity, entry.InterestTeams, interest));
                    entry.InterestTeams = interest;
                    Entries[leave.Key.Entity] = entry;
                }
            }
        }
    }
}
