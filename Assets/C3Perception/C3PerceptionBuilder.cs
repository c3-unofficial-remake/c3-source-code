// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using System;
using System.Collections.Generic;
using C3Bot;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Perception
{
    // What a team's section was at the last build: what the next one's
    // events and stable army ids are measured against. Not saved: a
    // continue's first build matches armies to the saved ones instead.
    internal struct C3TeamBuildState : IDisposable
    {
        public NativeHashMap<ulong, C3PreviousOwn> Own;
        public NativeHashMap<ulong, int> Members;
        public NativeHashMap<int, C3PreviousArmy> Armies;
        public NativeList<C3ArmyEnd> Ends;
        // Other slots' objects the team saw at the last build, by owner:
        // what an object that turns up as the team's own was before.
        public NativeHashMap<ulong, byte> Known;
        // [0]: 1 once a build ran; [1]: the last build's tick.
        public NativeArray<long> Flags;

        public static C3TeamBuildState Create(Allocator allocator) => new()
        {
            Own = new NativeHashMap<ulong, C3PreviousOwn>(256, allocator),
            Members = new NativeHashMap<ulong, int>(256, allocator),
            Armies = new NativeHashMap<int, C3PreviousArmy>(16, allocator),
            Ends = new NativeList<C3ArmyEnd>(allocator),
            Known = new NativeHashMap<ulong, byte>(256, allocator),
            Flags = new NativeArray<long>(2, allocator)
        };

        public void Dispose()
        {
            if (!Own.IsCreated) return;
            Own.Dispose();
            Members.Dispose();
            Armies.Dispose();
            Ends.Dispose();
            Known.Dispose();
            Flags.Dispose();
        }
    }

    internal struct C3PreviousOwn
    {
        // The row as the last build gave it, its tick of change kept.
        public OwnRow Row;
        public uint OrderRevision;
        public byte Slot;
        public bool Site;
    }

    internal struct C3PreviousArmy
    {
        public float X;
        public float Z;
        public int Units;
        public byte Owner;
        public C3ObjectMedium Medium;
    }

    // A team section's tables while they are built, reused build to build.
    internal struct C3TeamBuildOutput : IDisposable
    {
        public NativeList<OwnRow> Own;
        public NativeList<C3OwnRun> OwnRuns;
        public NativeList<C3IdRow> OwnIds;
        public NativeList<int> OwnCells;
        public NativeList<int> OwnCellRows;
        public NativeList<SeenRow> Known;
        public NativeList<int> KnownCells;
        public NativeList<C3IdRow> KnownIds;
        public NativeList<PatchRow> Patches;
        public NativeList<DepositRow> Deposits;
        public NativeList<C3PerceptionResource> Resources;
        public NativeList<ArmyRow> Armies;
        public NativeList<int2> ArmyRuns;
        public NativeList<double> ArmyMembers;
        public NativeList<C3ArmyEnd> ArmyEnds;
        public NativeList<CensusRow> Census;
        public NativeList<C3SlotRun> CensusRuns;
        public NativeList<EventRow> Events;
        public NativeList<float> Layers;
        public NativeList<SourceRow> Sources;
        public NativeList<byte> Visible;
        public NativeList<byte> Explored;
        public NativeList<byte> Closed;
        public NativeList<C3KnownStructure> Structures;

        public static C3TeamBuildOutput Create(Allocator allocator) => new()
        {
            Own = new NativeList<OwnRow>(allocator),
            OwnRuns = new NativeList<C3OwnRun>(allocator),
            OwnIds = new NativeList<C3IdRow>(allocator),
            OwnCells = new NativeList<int>(allocator),
            OwnCellRows = new NativeList<int>(allocator),
            Known = new NativeList<SeenRow>(allocator),
            KnownCells = new NativeList<int>(allocator),
            KnownIds = new NativeList<C3IdRow>(allocator),
            Patches = new NativeList<PatchRow>(allocator),
            Deposits = new NativeList<DepositRow>(allocator),
            Resources = new NativeList<C3PerceptionResource>(allocator),
            Armies = new NativeList<ArmyRow>(allocator),
            ArmyRuns = new NativeList<int2>(allocator),
            ArmyMembers = new NativeList<double>(allocator),
            ArmyEnds = new NativeList<C3ArmyEnd>(allocator),
            Census = new NativeList<CensusRow>(allocator),
            CensusRuns = new NativeList<C3SlotRun>(allocator),
            Events = new NativeList<EventRow>(allocator),
            Layers = new NativeList<float>(allocator),
            Sources = new NativeList<SourceRow>(allocator),
            Visible = new NativeList<byte>(allocator),
            Explored = new NativeList<byte>(allocator),
            Closed = new NativeList<byte>(allocator),
            Structures = new NativeList<C3KnownStructure>(allocator)
        };

        public long Bytes =>
            C3PerceptionIndex.Size<OwnRow>(Own.Length) + C3PerceptionIndex.Size<C3OwnRun>(OwnRuns.Length) +
            C3PerceptionIndex.Size<C3IdRow>(OwnIds.Length) + C3PerceptionIndex.Size<int>(OwnCells.Length) +
            C3PerceptionIndex.Size<int>(OwnCellRows.Length) + C3PerceptionIndex.Size<SeenRow>(Known.Length) +
            C3PerceptionIndex.Size<int>(KnownCells.Length) + C3PerceptionIndex.Size<C3IdRow>(KnownIds.Length) +
            C3PerceptionIndex.Size<PatchRow>(Patches.Length) + C3PerceptionIndex.Size<DepositRow>(Deposits.Length) +
            C3PerceptionIndex.Size<C3PerceptionResource>(Resources.Length) +
            C3PerceptionIndex.Size<ArmyRow>(Armies.Length) + C3PerceptionIndex.Size<int2>(ArmyRuns.Length) +
            C3PerceptionIndex.Size<double>(ArmyMembers.Length) + C3PerceptionIndex.Size<C3ArmyEnd>(ArmyEnds.Length) +
            C3PerceptionIndex.Size<CensusRow>(Census.Length) + C3PerceptionIndex.Size<C3SlotRun>(CensusRuns.Length) +
            C3PerceptionIndex.Size<EventRow>(Events.Length) + C3PerceptionIndex.Size<float>(Layers.Length) +
            C3PerceptionIndex.Size<SourceRow>(Sources.Length) +
            C3PerceptionIndex.Size<byte>(Visible.Length) + C3PerceptionIndex.Size<byte>(Explored.Length) +
            C3PerceptionIndex.Size<byte>(Closed.Length) + C3PerceptionIndex.Size<C3KnownStructure>(Structures.Length);

        public void IndexOwnCells(C3PerceptionGrid grid)
        {
            int cells = grid.CellCount;
            OwnCells.Clear();
            OwnCells.Resize(cells + 1, NativeArrayOptions.ClearMemory);
            OwnCellRows.ResizeUninitialized(Own.Length);
            for (int row = 0; row < Own.Length; row++)
            {
                OwnRow own = Own[row];
                OwnCells[grid.CellOf(new float2(own.X, own.Z)) + 1]++;
            }

            for (int cell = 0; cell < cells; cell++) OwnCells[cell + 1] += OwnCells[cell];
            for (int row = 0; row < Own.Length; row++)
            {
                OwnRow own = Own[row];
                int cell = grid.CellOf(new float2(own.X, own.Z));
                OwnCellRows[OwnCells[cell]++] = row;
            }

            for (int cell = cells; cell > 0; cell--) OwnCells[cell] = OwnCells[cell - 1];
            OwnCells[0] = 0;
        }

        public C3TeamSection CopyInto(C3PerceptionIndex index, int team, bool revealed) => new()
        {
            Team = team,
            Revealed = revealed,
            Own = index.Copy(Own.AsArray()),
            OwnRuns = index.Copy(OwnRuns.AsArray()),
            OwnIds = index.Copy(OwnIds.AsArray()),
            OwnCells = index.Copy(OwnCells.AsArray()),
            OwnCellRows = index.Copy(OwnCellRows.AsArray()),
            Known = index.Copy(Known.AsArray()),
            KnownCells = index.Copy(KnownCells.AsArray()),
            KnownIds = index.Copy(KnownIds.AsArray()),
            Patches = index.Copy(Patches.AsArray()),
            Deposits = index.Copy(Deposits.AsArray()),
            Resources = index.Copy(Resources.AsArray()),
            Armies = index.Copy(Armies.AsArray()),
            ArmyRuns = index.Copy(ArmyRuns.AsArray()),
            ArmyMembers = index.Copy(ArmyMembers.AsArray()),
            ArmyEnds = index.Copy(ArmyEnds.AsArray()),
            Census = index.Copy(Census.AsArray()),
            CensusRuns = index.Copy(CensusRuns.AsArray()),
            Events = index.Copy(Events.AsArray()),
            Layers = index.Copy(Layers.AsArray()),
            Sources = index.Copy(Sources.AsArray()),
            Visible = index.Copy(Visible.AsArray()),
            Explored = index.Copy(Explored.AsArray()),
            Closed = index.Copy(Closed.AsArray()),
            Structures = index.Copy(Structures.AsArray())
        };

        public void Dispose()
        {
            if (!Own.IsCreated) return;
            Own.Dispose();
            OwnRuns.Dispose();
            OwnIds.Dispose();
            OwnCells.Dispose();
            OwnCellRows.Dispose();
            Known.Dispose();
            KnownCells.Dispose();
            KnownIds.Dispose();
            Patches.Dispose();
            Deposits.Dispose();
            Resources.Dispose();
            Armies.Dispose();
            ArmyRuns.Dispose();
            ArmyMembers.Dispose();
            ArmyEnds.Dispose();
            Census.Dispose();
            CensusRuns.Dispose();
            Events.Dispose();
            Layers.Dispose();
            Sources.Dispose();
            Visible.Dispose();
            Explored.Dispose();
            Closed.Dispose();
            Structures.Dispose();
        }
    }

    // What one build is handed, from either world: the truth tables, the
    // fog's sight, the relations and the commands a seat had admitted.
    internal struct C3PerceptionInputs
    {
        public ulong Tick;
        public int TicksPerSecond;
        public C3PerceptionGrid Grid;
        // In no order.
        [ReadOnly] public NativeArray<C3PerceptionEntity> Truth;
        [ReadOnly] public NativeArray<C3PerceivedDefinition> Definitions;
        // The resources other than wood, in no order.
        [ReadOnly] public NativeArray<C3PerceptionResource> Resources;
        // Team-major sight, TeamCount teams a cell.
        [ReadOnly] public NativeArray<byte> Visible;
        public int TeamCount;
        public ulong RevealedTeams;
        [ReadOnly] public NativeArray<int> Regions;
        // By slot: its fog group, or 255.
        [ReadOnly] public NativeArray<byte> TeamOfSlot;
        // By slot: the bits of the slots it is hostile to.
        [ReadOnly] public NativeArray<ulong> Hostile;
        [ReadOnly] public NativeHashMap<ulong, double2> LastCommands;
        // Every id of Truth: whether an order's target still stands.
        [ReadOnly] public NativeParallelHashSet<ulong> Ids;
    }

    // Builds an index's team sections in parallel, a Burst job a team, then
    // copies them into one block. A team's tables are made
    // of the team's inputs alone: the public map, its own entities, what it
    // sees now and its memory.
    internal sealed class C3PerceptionBuilder : IDisposable
    {
        private static readonly ProfilerMarker BuildMarker = new("C3.Perception.Build");
        private static readonly ProfilerMarker PackMarker = new("C3.Perception.Pack");

        private readonly Dictionary<int, (C3TeamBuildState State, C3TeamBuildOutput Output, C3TeamMemory Copy)> teams = new();
        private readonly List<C3PerceptionIndex> pool = new();
        private C3PerceptionIndex? published;
        // Each team's last built section's index, kept from being built over.
        private readonly Dictionary<int, C3PerceptionIndex> latest = new();

        public C3PerceptionIndex? Published => published;

        public C3PerceptionIndex? Latest(int team) => latest.GetValueOrDefault(team);
        // What the last build's team sections and its packing took.
        public double SectionSeconds { get; private set; }
        public double PackSeconds { get; private set; }

        // A build in progress: its team sections run on the job workers, one
        // started a frame, each on a copy of its team's memory taken when the
        // build began, until Finish packs and publishes them.
        private readonly List<(int Team, C3TeamBuildOutput Output)> pending = new();
        private readonly List<(C3TeamMemory Source, C3TeamMemory Copy)> copies = new();
        private readonly Queue<C3BuildTeamSection> waiting = new();
        private JobHandle building;
        private C3PerceptionInputs scheduled;
        private C3PerceptionMap? scheduledMap;
        private NativeArray<byte> visible;
        private NativeHashMap<ulong, double2> commands;
        private NativeArray<C3PerceivedDefinition> definitions;
        private long buildStarted;

        public bool Pending => scheduledMap != null;

        // Every team's job has started and ended: Finish waits for nothing.
        public bool Ready => waiting.Count == 0 && building.IsCompleted;

        // A build of every memory's section, published over the last.
        public C3PerceptionIndex Build(in C3PerceptionInputs inputs, IReadOnlyDictionary<int, C3TeamMemory> memories,
            C3PerceptionMap map)
        {
            Schedule(inputs, memories, map);
            return Finish();
        }

        // Takes what the build reads (the fog's sight, the last commands,
        // each team's memory) and queues a job a team, of the given teams or
        // all; Step starts them. A team's events go with its copy.
        public void Schedule(in C3PerceptionInputs inputs, IReadOnlyDictionary<int, C3TeamMemory> memories,
            C3PerceptionMap map, HashSet<int>? only = null)
        {
            if (Pending) Finish();
            using ProfilerMarker.AutoScope scope = BuildMarker.Auto();
            buildStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!visible.IsCreated || visible.Length != inputs.Visible.Length)
            {
                if (visible.IsCreated) visible.Dispose();
                visible = new NativeArray<byte>(inputs.Visible.Length, Allocator.Persistent);
            }

            visible.CopyFrom(inputs.Visible);
            // The team memory system owns its definitions and frees them on
            // its destroy; the build reads its own copy.
            if (!definitions.IsCreated || definitions.Length != inputs.Definitions.Length)
            {
                if (definitions.IsCreated) definitions.Dispose();
                definitions = new NativeArray<C3PerceivedDefinition>(inputs.Definitions.Length, Allocator.Persistent);
            }

            definitions.CopyFrom(inputs.Definitions);
            if (!commands.IsCreated) commands = new NativeHashMap<ulong, double2>(inputs.LastCommands.Count + 16, Allocator.Persistent);
            commands.Clear();
            foreach (KVPair<ulong, double2> pair in inputs.LastCommands) commands.Add(pair.Key, pair.Value);
            scheduled = inputs;
            scheduled.Visible = visible;
            scheduled.Definitions = definitions;
            scheduled.LastCommands = commands;
            scheduledMap = map;
            pending.Clear();
            copies.Clear();
            waiting.Clear();
            building = default;
            foreach ((int team, C3TeamMemory memory) in memories)
            {
                if (only != null && !only.Contains(team)) continue;
                if (!teams.TryGetValue(team, out (C3TeamBuildState State, C3TeamBuildOutput Output, C3TeamMemory Copy) parts))
                    teams.Add(team, parts = (C3TeamBuildState.Create(Allocator.Persistent), C3TeamBuildOutput.Create(Allocator.Persistent),
                        C3TeamMemory.Create(team, memory.Explored.Length, Allocator.Persistent)));
                parts.Copy.CopyFrom(memory);
                memory.Events.Clear();
                pending.Add((team, parts.Output));
                copies.Add((memory, parts.Copy));
                waiting.Enqueue(new C3BuildTeamSection
                {
                    Team = team,
                    Revealed = (inputs.RevealedTeams & 1UL << team) != 0,
                    Inputs = scheduled,
                    Memory = parts.Copy,
                    State = parts.State,
                    Output = parts.Output
                });
            }
        }

        // Starts the next team's job, or with all every team's left.
        // Waits for the jobs started so far; the build stays to be finished.
        public void Complete() => building.Complete();

        public void Step(bool all = false)
        {
            while (waiting.Count > 0)
            {
                building = JobHandle.CombineDependencies(building, waiting.Dequeue().Schedule());
                JobHandle.ScheduleBatchedJobs();
                if (!all) return;
            }
        }

        // Completes the build in progress and publishes it: one block.
        public C3PerceptionIndex Finish()
        {
            if (scheduledMap == null) throw new InvalidOperationException("No build is in progress.");
            Step(all: true);
            building.Complete();
            // What the build kept of the armies goes back to the memories.
            foreach ((C3TeamMemory source, C3TeamMemory copy) in copies)
            {
                C3TeamMemory memory = source;
                memory.Armies.CopyFrom(copy.Armies);
                memory.NextArmy = copy.NextArmy;
            }

            long sectioned = System.Diagnostics.Stopwatch.GetTimestamp();
            using ProfilerMarker.AutoScope pack = PackMarker.Auto();
            C3PerceptionIndex index = Free();
            long bytes = 0;
            foreach ((_, C3TeamBuildOutput output) in pending) bytes += output.Bytes;
            index.Begin(scheduled.Tick, scheduled.TicksPerSecond, scheduled.Grid, scheduledMap, bytes, pending.Count);
            for (int team = 0; team < pending.Count; team++)
            {
                index.SetSection(team, pending[team].Output.CopyInto(index, pending[team].Team,
                    (scheduled.RevealedTeams & 1UL << pending[team].Team) != 0));
                latest[pending[team].Team] = index;
            }
            for (int slot = 0; slot < 65; slot++)
            {
                index.TeamOfSlot[slot] = slot < scheduled.TeamOfSlot.Length && scheduled.TeamOfSlot[slot] != 255
                    ? scheduled.TeamOfSlot[slot]
                    : -1;
                index.Hostile[slot] = slot < scheduled.Hostile.Length ? scheduled.Hostile[slot] : 0;
            }

            published = index;
            scheduledMap = null;
            long packed = System.Diagnostics.Stopwatch.GetTimestamp();
            SectionSeconds = (sectioned - buildStarted) / (double)System.Diagnostics.Stopwatch.Frequency;
            PackSeconds = (packed - sectioned) / (double)System.Diagnostics.Stopwatch.Frequency;
            return index;
        }

        // A block no seat pins and that is not the one published.
        private C3PerceptionIndex Free()
        {
            foreach (C3PerceptionIndex candidate in pool)
                if (candidate != published && !candidate.Pinned && !latest.ContainsValue(candidate))
                    return candidate;
            C3PerceptionIndex index = new();
            pool.Add(index);
            return index;
        }

        public void Forget(int team)
        {
            building.Complete();
            latest.Remove(team);
            if (!teams.Remove(team, out (C3TeamBuildState State, C3TeamBuildOutput Output, C3TeamMemory Copy) parts)) return;
            parts.State.Dispose();
            parts.Output.Dispose();
            parts.Copy.Dispose();
        }

        // Every seat has let go of its index (the workers are joined).
        public void Dispose()
        {
            building.Complete();
            waiting.Clear();
            scheduledMap = null;
            if (visible.IsCreated) visible.Dispose();
            if (commands.IsCreated) commands.Dispose();
            if (definitions.IsCreated) definitions.Dispose();
            foreach ((C3TeamBuildState state, C3TeamBuildOutput output, C3TeamMemory copy) in teams.Values)
            {
                state.Dispose();
                output.Dispose();
                copy.Dispose();
            }

            teams.Clear();
            foreach (C3PerceptionIndex index in pool) index.Dispose();
            pool.Clear();
            latest.Clear();
            published = null;
        }
    }

    [BurstCompile]
    internal unsafe struct C3BuildTeamSection : IJob
    {
        private static readonly ProfilerMarker RowsMarker = new("C3.Perception.Section.Rows");
        private static readonly ProfilerMarker DangerMarker = new("C3.Perception.Section.Danger");
        private static readonly ProfilerMarker ArmiesMarker = new("C3.Perception.Section.Armies");
        private static readonly ProfilerMarker SortMarker = new("C3.Perception.Section.Sort");
        private static readonly ProfilerMarker RestMarker = new("C3.Perception.Section.Rest");

        public int Team;
        public bool Revealed;
        public C3PerceptionInputs Inputs;
        public C3TeamMemory Memory;
        public C3TeamBuildState State;
        public C3TeamBuildOutput Output;

        private struct Key : IComparable<Key>
        {
            public ulong A;
            public double B;
            public int Index;

            public int CompareTo(Key other) => A != other.A ? A.CompareTo(other.A) : B.CompareTo(other.B);
        }

        private struct IdOrder : IComparer<C3IdRow>
        {
            public int Compare(C3IdRow x, C3IdRow y) => x.Id.CompareTo(y.Id);
        }

        private struct PatchOrder : IComparer<PatchRow>
        {
            public int Compare(PatchRow x, PatchRow y) => x.Id.CompareTo(y.Id);
        }

        private struct DepositOrder : IComparer<DepositRow>
        {
            public int Compare(DepositRow x, DepositRow y) => x.Id.CompareTo(y.Id);
        }

        private struct ResourceOrder : IComparer<C3PerceptionResource>
        {
            public int Compare(C3PerceptionResource x, C3PerceptionResource y) => x.Id.CompareTo(y.Id);
        }

        // An army's candidate: an own or known row of an armed mobile object.
        private struct Member
        {
            public double Id;
            public float X;
            public float Z;
            public int Cell;
            public int Definition;
            public int Health;
            public double Seen;
            public byte Owner;
            public C3ObjectMedium Medium;
            public C3BotObjectClass Class;
            public bool Visible;
            public bool Engaged;
            public bool Own;
            public int Row;
        }

        // Seconds since the last build: what army velocities divide by.
        private float seconds;

        private int Cells => Inputs.Grid.CellCount;

        private bool Sees(int cell) => Revealed || Team < Inputs.TeamCount && Inputs.Visible[Team * Cells + cell] != 0;

        // Hostile to the team: to any of its slots.
        private ulong hostile;

        private bool Hostile(int slot) => slot is >= 1 and <= 64 && (hostile & 1UL << (slot - 1)) != 0;

        private C3PerceivedDefinition Facts(int definition) =>
            definition > 0 && definition < Inputs.Definitions.Length ? Inputs.Definitions[definition] : default;

        public void Execute()
        {
            bool first = State.Flags[0] == 0;
            ulong tick = Inputs.Tick;
            seconds = first ? 1 : math.max(1, (float)(tick - (ulong)State.Flags[1])) / math.max(1, Inputs.TicksPerSecond);
            State.Flags[0] = 1;
            State.Flags[1] = (long)tick;
            hostile = 0;
            for (int slot = 1; slot < Inputs.TeamOfSlot.Length; slot++)
                if (Inputs.TeamOfSlot[slot] == Team) hostile |= Inputs.Hostile[slot];
            double now = tick;
            ulong mobileSpan = (ulong)(C3PerceptionRules.MobileSightingSeconds * math.max(1, Inputs.TicksPerSecond));
            Clear();
            NativeList<OwnRow> own = new(Inputs.Truth.Length / 4 + 16, Allocator.Temp);
            NativeList<byte> ownSlots = new(Allocator.Temp);
            NativeList<uint> revisions = new(Allocator.Temp);
            NativeList<SeenRow> known = new(256, Allocator.Temp);
            NativeList<int> knownCells = new(256, Allocator.Temp);
            NativeList<Member> members = new(256, Allocator.Temp);
            // Own objects hurt since the last build, the first a cell, by
            // slot and cell; and what the team sees aim at whom.
            NativeHashMap<long, ulong> attacked = new(16, Allocator.Temp);
            NativeHashMap<ulong, int2> aimed = new(16, Allocator.Temp);
            NativeHashSet<ulong> present = new(Inputs.Truth.Length / 4 + 16, Allocator.Temp);
            NativeArray<float> layers = Output.Layers.AsArray();
            // Hostile sources by cell and definition: a regiment is one stamp.
            NativeHashMap<long, SourceRow> stamps = new(256, Allocator.Temp);
            // Own gatherers by the patch their order works.
            NativeHashMap<int, int> gatherers = new(16, Allocator.Temp);
            // Order rows by slot this build, against the cap.
            NativeHashMap<int, int> orderRows = new(4, Allocator.Temp);

            // Own and visible rows, from the truth tables.
            RowsMarker.Begin();
            for (int index = 0; index < Inputs.Truth.Length; index++)
            {
                C3PerceptionEntity entity = Inputs.Truth[index];
                C3PerceivedDefinition facts = Facts(entity.Definition);
                if (entity.Team == Team)
                {
                    OwnRow row = new()
                    {
                        Id = entity.Id, Target = entity.Target, Squad = entity.Squad, Inside = entity.Inside,
                        LastCommand = Inputs.LastCommands.TryGetValue(entity.Id, out double2 command) ? command.x : 0,
                        Admitted = command.y,
                        X = entity.X, Z = entity.Z, Facing = entity.Facing, Reload = entity.Reload, Progress = entity.Progress,
                        Definition = entity.Definition, Health = entity.Health, MaximumHealth = entity.MaximumHealth,
                        Class = facts.Class, Order = (C3Gameplay.C3UnitOrderKind)entity.Order, Activity = (C3Gameplay.C3UnitActivityKind)entity.Activity,
                        Gathered = entity.Gathered, Stance = (C3Gameplay.C3CombatPolicyFlags)entity.Stance,
                        CanTakeOrders = (entity.Flags & C3PerceivedFlags.CanOrder) != 0,
                        Commands = (C3BotCommands)entity.Commands,
                        Capacity = entity.Room, Ferry = (C3BotFerryState)entity.Ferry,
                        Engaged = (entity.Flags & C3PerceivedFlags.Engaged) != 0,
                        MineOccupants = entity.MineOccupants, MineCapacity = entity.MineCapacity, Aboard = entity.Aboard
                    };
                    present.Add(entity.Id);
                    OwnEvents(entity, ref row, first, tick, ref attacked, ref orderRows);
                    if (entity.Order == 4 && entity.Gathered >= 0)
                    {
                        int patch = Inputs.Grid.PatchOf(Inputs.Grid.CellOf(new float2(entity.OrderX, entity.OrderZ))) *
                            C3PerceptionRules.ResourceKinds + entity.Gathered + 1;
                        gatherers[patch] = (gatherers.TryGetValue(patch, out int working) ? working : 0) + 1;
                    }
                    if ((entity.Flags & C3PerceivedFlags.Inside) == 0)
                        layers[(int)C3PerceptionLayer.OwnStrength * Cells + entity.Cell] += facts.Strength;
                    if (facts.Armed && facts.Mobile && (entity.Flags & C3PerceivedFlags.Inside) == 0)
                        members.Add(new Member
                        {
                            Id = entity.Id, X = entity.X, Z = entity.Z, Cell = entity.Cell, Definition = entity.Definition,
                            Health = entity.Health, Seen = now, Owner = entity.Slot, Medium = facts.Medium, Class = facts.Class,
                            Visible = true, Engaged = row.Engaged, Own = true, Row = own.Length
                        });
                    if ((entity.Flags & C3PerceivedFlags.Building) != 0) Structure(entity.X, entity.Z, entity.Definition, entity.Slot, entity.Shape);
                    own.Add(row);
                    ownSlots.Add(entity.Slot);
                    revisions.Add(entity.OrderRevision);
                    continue;
                }

                if (!Revealed && (entity.VisibleTeams & 1UL << Team) == 0) continue;
                if ((entity.Flags & C3PerceivedFlags.Inside) != 0) continue;
                bool hostile = Hostile(entity.Slot);
                if (hostile && entity.Target != 0) aimed.TryAdd(entity.Target, new int2(entity.Slot, entity.Definition));
                SeenRow seen = new()
                {
                    Id = entity.Id, SeenTick = now, X = entity.X, Z = entity.Z, Facing = entity.Facing,
                    Definition = entity.Definition, Health = entity.Health, MaximumHealth = entity.MaximumHealth,
                    Class = facts.Class, Owner = entity.Slot,
                    Visible = true, Hostile = hostile
                };
                if (facts.Armed && facts.Mobile)
                    members.Add(new Member
                    {
                        Id = entity.Id, X = entity.X, Z = entity.Z, Cell = entity.Cell, Definition = entity.Definition,
                        Health = entity.Health, Seen = now, Owner = entity.Slot, Medium = facts.Medium, Class = facts.Class,
                        Visible = true, Engaged = (entity.Flags & C3PerceivedFlags.Engaged) != 0, Row = known.Length
                    });
                if (hostile) Stamp(ref stamps, entity.Cell, entity.Definition, entity.Id, entity.X, entity.Z);
                if ((entity.Flags & C3PerceivedFlags.Building) != 0) Structure(entity.X, entity.Z, entity.Definition, entity.Slot, entity.Shape);
                known.Add(seen);
                knownCells.Add(entity.Cell);
            }

            // Sightings: other slots' objects the team saw and does not see.
            foreach (KVPair<ulong, C3Sighting> pair in Memory.Sightings)
            {
                C3Sighting sighting = pair.Value;
                C3PerceivedDefinition facts = Facts(sighting.Definition);
                bool hostile = Hostile(sighting.Owner);
                bool fresh = !facts.Mobile || tick <= sighting.Tick + mobileSpan;
                if (facts.Armed && facts.Mobile && fresh)
                    members.Add(new Member
                    {
                        Id = sighting.Id, X = sighting.X, Z = sighting.Z, Cell = sighting.Cell, Definition = sighting.Definition,
                        Health = -1, Seen = sighting.Tick, Owner = sighting.Owner, Medium = facts.Medium, Class = facts.Class,
                        Row = known.Length
                    });
                if (hostile && fresh) Stamp(ref stamps, sighting.Cell, sighting.Definition, sighting.Id, sighting.X, sighting.Z);
                if ((sighting.Flags & C3PerceivedFlags.Building) != 0)
                    Structure(sighting.X, sighting.Z, sighting.Definition, sighting.Owner, sighting.Shape);
                known.Add(new SeenRow
                {
                    Id = sighting.Id, SeenTick = sighting.Tick, X = sighting.X, Z = sighting.Z, Definition = sighting.Definition,
                    Health = -1, MaximumHealth = -1, Class = facts.Class, Owner = sighting.Owner, Hostile = hostile
                });
                knownCells.Add(sighting.Cell);
            }

            RowsMarker.End();
            DangerMarker.Begin();
            foreach (KVPair<long, SourceRow> stamp in stamps)
            {
                C3PerceivedDefinition facts = Facts((int)(stamp.Key & 0xffffffff));
                Danger(ref layers, (int)(stamp.Key >> 32), facts, stamp.Value.Objects);
                if (!facts.Armed || facts.Range <= 0) continue;
                SourceRow source = stamp.Value;
                source.X /= source.Objects;
                source.Z /= source.Objects;
                source.Range = facts.Range;
                source.MinimumRange = facts.MinimumRange;
                source.FireOnLand = facts.FireOnLand * source.Objects;
                source.FireOnWater = facts.FireOnWater * source.Objects;
                source.Kind = facts.Kind;
                source.Class = facts.Class;
                Output.Sources.Add(source);
            }

            Output.Sources.Sort(new SourceOrder());
            DangerMarker.End();
            RestMarker.Begin();

            // What the team owned at the last build and does not now died,
            // or stands in its sight under another owner.
            NativeHashMap<ulong, byte> owners = new(known.Length + 1, Allocator.Temp);
            for (int index = 0; index < known.Length; index++)
                if (known[index].Visible)
                    owners[(ulong)known[index].Id] = known[index].Owner;
            if (!first)
                foreach (KVPair<ulong, C3PreviousOwn> pair in State.Own)
                {
                    if (present.Contains(pair.Key)) continue;
                    OwnRow was = pair.Value.Row;
                    bool taken = owners.TryGetValue(pair.Key, out byte owner);
                    Output.Events.Add(new EventRow
                    {
                        Kind = taken ? C3BotEventKind.OwnerChanged : C3BotEventKind.Died, Tick = now, Id = pair.Key, X = was.X,
                        Z = was.Z, Definition = was.Definition, Slot = taken ? owner : pair.Value.Slot,
                        Other = taken ? pair.Value.Slot : 0
                    });
                }

            State.Own.Clear();
            for (int index = 0; index < own.Length; index++)
                State.Own[(ulong)own[index].Id] = new C3PreviousOwn
                {
                    Row = own[index], OrderRevision = revisions[index], Slot = ownSlots[index],
                    Site = own[index].Progress is >= 0 and < 1
                };
            State.Known.Clear();
            foreach (KVPair<ulong, byte> pair in owners) State.Known.Add(pair.Key, pair.Value);
            NativeHashMap<long, int2> attackers = new(16, Allocator.Temp);
            foreach (C3MemoryEvent hit in Memory.Events)
                if (hit.Kind == C3BotEventKind.Attacked)
                    attackers[(long)hit.Slot << 24 | (uint)Inputs.Grid.CellOf(new float2(hit.X, hit.Z))] = new int2(hit.Reason, hit.Definition);
            foreach (KVPair<long, ulong> hurt in attacked)
            {
                long key = hurt.Key;
                int cell = (int)(key & 0xffffff);
                float2 centre = Inputs.Grid.Centre(cell);
                // A hit the team saw land names its attacker; else a hostile
                // it sees aiming at what was hurt.
                if (!attackers.TryGetValue(key, out int2 by)) aimed.TryGetValue(hurt.Value, out by);
                Output.Events.Add(new EventRow
                {
                    Kind = C3BotEventKind.Attacked, Tick = now, X = centre.x, Z = centre.y, Extra = cell, Slot = (byte)(key >> 24),
                    Other = by.x, Definition = by.y
                });
            }

            foreach (KVPair<int, int> slot in orderRows)
                if (slot.Value > OrderRowCap)
                    Output.Events.Add(new EventRow
                    {
                        Kind = C3BotEventKind.MoreOrders, Tick = now, Slot = (byte)slot.Key, Other = slot.Value - OrderRowCap
                    });

            // The truth tables come in no order: what follows reads its
            // inputs by id, so a build is the same whatever the order.
            members.Sort(new MemberOrder());
            RestMarker.End();
            ArmiesMarker.Begin();
            Armies(ref members, ref own, ref known, tick, first);
            ArmiesMarker.End();
            SortMarker.Begin();
            Rows(ref own, ref ownSlots, ref known, ref knownCells);
            SortMarker.End();
            Patches(ref gatherers);
            Deposits();
            foreach (C3PerceptionResource resource in Inputs.Resources)
                if (Sees(resource.Cell))
                    Output.Resources.Add(resource);
            Output.Resources.Sort(new ResourceOrder());
            Census(ref known);
            foreach (C3MemoryEvent happened in Memory.Events)
                if (happened.Kind != C3BotEventKind.Attacked)
                    Output.Events.Add(new EventRow
                {
                    Kind = happened.Kind, Tick = happened.Tick, Id = happened.Id, X = happened.X, Z = happened.Z,
                    Definition = happened.Definition, Slot = happened.Slot, Reason = happened.Reason
                });
            Memory.Events.Clear();
            for (int cell = 0; cell < Cells; cell++)
            {
                Output.Visible.Add(Sees(cell) ? (byte)1 : (byte)0);
                Output.Explored.Add(Revealed ? (byte)1 : Memory.Explored[cell]);
                Output.Closed.Add(Memory.Closed[cell]);
            }

            for (int index = 0; index < State.Ends.Length; index++) Output.ArmyEnds.Add(State.Ends[index]);
            Output.Events.Sort(new EventOrder());
        }

        private static void Stamp(ref NativeHashMap<long, SourceRow> stamps, int cell, int definition, ulong id, float x, float z)
        {
            long key = (long)cell << 32 | (uint)definition;
            SourceRow source = stamps.TryGetValue(key, out SourceRow had) ? had : new SourceRow { Id = id, Definition = definition };
            source.Id = math.min(source.Id, id);
            source.Objects++;
            source.X += x;
            source.Z += z;
            stamps[key] = source;
        }

        private struct SourceOrder : IComparer<SourceRow>
        {
            public int Compare(SourceRow x, SourceRow y) => x.Id.CompareTo(y.Id);
        }

        private struct MemberOrder : IComparer<Member>
        {
            public int Compare(Member x, Member y) => x.Id.CompareTo(y.Id);
        }

        private struct EventOrder : IComparer<EventRow>
        {
            public int Compare(EventRow x, EventRow y) =>
                x.Kind != y.Kind ? ((byte)x.Kind).CompareTo((byte)y.Kind)
                : x.Id != y.Id ? x.Id.CompareTo(y.Id)
                : x.Slot != y.Slot ? x.Slot.CompareTo(y.Slot)
                : x.Other.CompareTo(y.Other);
        }

        private void Structure(float x, float z, int definition, byte owner, byte shape) =>
            Output.Structures.Add(new C3KnownStructure { X = x, Z = z, Definition = definition, Owner = owner, Shape = shape });

        private void Clear()
        {
            Output.Own.Clear();
            Output.OwnRuns.Clear();
            Output.OwnIds.Clear();
            Output.Known.Clear();
            Output.KnownCells.Clear();
            Output.KnownIds.Clear();
            Output.Patches.Clear();
            Output.Deposits.Clear();
            Output.Resources.Clear();
            Output.Armies.Clear();
            Output.ArmyRuns.Clear();
            Output.ArmyMembers.Clear();
            Output.ArmyEnds.Clear();
            Output.Census.Clear();
            Output.CensusRuns.Clear();
            Output.Events.Clear();
            Output.Sources.Clear();
            Output.Visible.Clear();
            Output.Explored.Clear();
            Output.Closed.Clear();
            Output.Structures.Clear();
            int layers = Cells * (int)C3PerceptionLayer.Count;
            Output.Layers.Resize(layers, NativeArrayOptions.ClearMemory);
            for (int index = 0; index < layers; index++) Output.Layers[index] = 0;
        }

        // The order rows a slot gets in one build; past it, one row says how
        // many more there were.
        private const int OrderRowCap = 256;

        private void OwnEvents(in C3PerceptionEntity entity, ref OwnRow row, bool first, ulong tick,
            ref NativeHashMap<long, ulong> attacked, ref NativeHashMap<int, int> orderRows)
        {
            bool site = (entity.Flags & C3PerceivedFlags.Site) != 0;
            row.Changed = tick;
            if (!State.Own.TryGetValue(entity.Id, out C3PreviousOwn previous))
            {
                if (!first)
                {
                    bool taken = State.Known.TryGetValue(entity.Id, out byte owner);
                    Output.Events.Add(new EventRow
                    {
                        Kind = taken ? C3BotEventKind.OwnerChanged : C3BotEventKind.Made, Tick = tick, Id = entity.Id, X = entity.X,
                        Z = entity.Z, Definition = entity.Definition, Slot = entity.Slot, Other = taken ? owner : 0
                    });
                }

                return;
            }

            OwnRow was = previous.Row;
            // A landing that ended with the ladder up found no free land; the
            // ferry reads so until it sails again.
            if (row.Ferry == C3BotFerryState.Idle && (was.Ferry == C3BotFerryState.CannotLand || was.Ferry == C3BotFerryState.Landing))
                row.Ferry = C3BotFerryState.CannotLand;
            if (Same(was, row)) row.Changed = was.Changed;
            if (previous.Site && !site && entity.Progress < 0)
                Output.Events.Add(new EventRow
                {
                    Kind = C3BotEventKind.Finished, Tick = tick, Id = entity.Id, X = entity.X, Z = entity.Z,
                    Definition = entity.Definition, Slot = entity.Slot
                });
            if (entity.Health < was.Health) attacked.TryAdd((long)entity.Slot << 24 | (uint)entity.Cell, entity.Id);

            // The order the last build saw ended: by a command of the seat's,
            // which says nothing, or by itself, finished or failed.
            if (was.Order == 0 || entity.Order != 0 && entity.OrderRevision == previous.OrderRevision) return;
            if (row.LastCommand == was.LastCommand)
            {
                C3BotOrderFailure failure = 0;
                if (row.Ferry == C3BotFerryState.CannotLand && was.Ferry == C3BotFerryState.Landing)
                    failure = C3BotOrderFailure.CannotLand;
                else if (entity.Outcome == (byte)C3NavigationOutcome.Unreachable) failure = C3BotOrderFailure.CannotReach;
                else if (was.Target != 0 && was.Order is not C3UnitOrderKind.Attack and not C3UnitOrderKind.Gather &&
                         !Inputs.Ids.Contains((ulong)was.Target))
                    failure = C3BotOrderFailure.TargetGone;
                else if (was.Order == C3UnitOrderKind.Build && was.Target != 0 && OpenSite((ulong)was.Target))
                    failure = C3BotOrderFailure.SiteBlocked;
                OrderRow(ref orderRows, new EventRow
                {
                    Kind = failure != 0 ? C3BotEventKind.OrderFailed : C3BotEventKind.OrderFinished, Tick = tick, Id = entity.Id,
                    X = entity.X, Z = entity.Z, Definition = entity.Definition, Slot = entity.Slot, Other = (int)was.Order,
                    Reason = (byte)failure
                });
            }

            if (entity.Order == 0)
                OrderRow(ref orderRows, new EventRow
                {
                    Kind = C3BotEventKind.Idle, Tick = tick, Id = entity.Id, X = entity.X, Z = entity.Z,
                    Definition = entity.Definition, Slot = entity.Slot, Other = (int)was.Order
                });
        }

        private void OrderRow(ref NativeHashMap<int, int> orderRows, in EventRow row)
        {
            int count = orderRows.TryGetValue(row.Slot, out int sofar) ? sofar + 1 : 1;
            orderRows[row.Slot] = count;
            if (count <= OrderRowCap) Output.Events.Add(row);
        }

        // An own site that stands unfinished.
        private bool OpenSite(ulong id)
        {
            if (!State.Own.TryGetValue(id, out C3PreviousOwn site) || !site.Site) return false;
            return Inputs.Ids.Contains(id);
        }

        // Whether a row is as it was but for what moves on its own: the
        // reload clock and the army it is grouped in.
        private static bool Same(OwnRow was, OwnRow now)
        {
            was.Reload = now.Reload = 0;
            was.Army = now.Army = 0;
            was.Changed = now.Changed = 0;
            return UnsafeUtility.MemCmp(&was, &now, UnsafeUtility.SizeOf<OwnRow>()) == 0;
        }

        // A known hostile source's fire on every cell its weapons reach, a
        // ring a weapon kind from its dead ground to its reach, into the
        // layer of each medium it can hit, by what it is and by kind.
        private void Danger(ref NativeArray<float> layers, int cell, in C3PerceivedDefinition facts, int count)
        {
            layers[(int)C3PerceptionLayer.HostileStrength * Cells + cell] += facts.Strength * count;
            if (!facts.Armed || facts.Range <= 0) return;
            C3PerceptionLayer land = facts.Class == C3BotObjectClass.Building ? C3PerceptionLayer.LandDangerBuildings
                : facts.Medium == C3ObjectMedium.Water ? C3PerceptionLayer.LandDangerShips
                : C3PerceptionLayer.LandDangerUnits;
            const int block = C3PerceptionLayer.WaterDanger - C3PerceptionLayer.LandDanger;
            float size = Inputs.Grid.CellSize;
            int2 at = Inputs.Grid.Coordinates(cell);
            for (int kind = 0; kind < 3; kind++)
            {
                float reach = facts.KindRange[kind], dead = facts.KindMinimumRange[kind];
                float onLand = facts.KindFireOnLand[kind] * count, onWater = facts.KindFireOnWater[kind] * count;
                if (reach <= 0 || onLand <= 0 && onWater <= 0) continue;
                int cells = (int)math.ceil(reach / size);
                // A cell counts when part of it lies in the ring: its nearest
                // point within reach, its farthest past the dead ground.
                for (int z = math.max(0, at.y - cells); z <= math.min(Inputs.Grid.Rows - 1, at.y + cells); z++)
                for (int x = math.max(0, at.x - cells); x <= math.min(Inputs.Grid.Columns - 1, at.x + cells); x++)
                {
                    float2 offset = math.abs(new float2(x - at.x, z - at.y));
                    float2 near = math.max(0, offset - 1) * size, far = (offset + 1) * size;
                    if (math.lengthsq(near) > reach * reach || math.lengthsq(far) < dead * dead) continue;
                    int target = z * Inputs.Grid.Columns + x;
                    C3PerceptionLayer byKind = C3PerceptionLayer.LandDangerMelee + kind;
                    if (onLand > 0)
                    {
                        layers[(int)C3PerceptionLayer.LandDanger * Cells + target] += onLand;
                        layers[(int)land * Cells + target] += onLand;
                        layers[(int)byKind * Cells + target] += onLand;
                    }

                    if (onWater > 0)
                    {
                        layers[((int)C3PerceptionLayer.LandDanger + block) * Cells + target] += onWater;
                        layers[((int)land + block) * Cells + target] += onWater;
                        layers[((int)byKind + block) * Cells + target] += onWater;
                    }
                }
            }
        }

        // Joins the cells of one slot and medium that hold armed mobile
        // objects into armies, and keeps their ids from the last build.
        private void Armies(ref NativeList<Member> members, ref NativeList<OwnRow> own, ref NativeList<SeenRow> known,
            ulong tick, bool first)
        {
            // Group key: owner and medium; a cell of a group is one node.
            NativeHashMap<long, int> nodes = new(members.Length, Allocator.Temp);
            NativeList<int> parent = new(members.Length, Allocator.Temp);
            NativeList<long> nodeKeys = new(members.Length, Allocator.Temp);
            for (int index = 0; index < members.Length; index++)
            {
                long key = NodeKey(members[index].Owner, members[index].Medium, members[index].Cell);
                if (nodes.ContainsKey(key)) continue;
                nodes.Add(key, parent.Length);
                parent.Add(parent.Length);
                nodeKeys.Add(key);
            }

            int reach = C3PerceptionRules.ArmyReach;
            for (int node = 0; node < nodeKeys.Length; node++)
            {
                long key = nodeKeys[node];
                int cell = (int)(key & 0xffffff);
                int2 at = Inputs.Grid.Coordinates(cell);
                for (int z = -reach; z <= reach; z++)
                for (int x = -reach; x <= reach; x++)
                {
                    int2 next = at + new int2(x, z);
                    if (next.x < 0 || next.y < 0 || next.x >= Inputs.Grid.Columns || next.y >= Inputs.Grid.Rows) continue;
                    long neighbour = (key & ~0xffffffL) | (long)(next.y * Inputs.Grid.Columns + next.x);
                    if (nodes.TryGetValue(neighbour, out int other)) Union(ref parent, node, other);
                }
            }

            // Components: their members, by the node's root.
            NativeHashMap<int, int> components = new(16, Allocator.Temp);
            NativeList<int> componentOf = new(members.Length, Allocator.Temp);
            int count = 0;
            for (int index = 0; index < members.Length; index++)
            {
                int root = Find(ref parent, nodes[NodeKey(members[index].Owner, members[index].Medium, members[index].Cell)]);
                if (!components.TryGetValue(root, out int component))
                {
                    component = count++;
                    components.Add(root, component);
                }

                componentOf.Add(component);
            }

            NativeArray<int> sizes = new(count, Allocator.Temp);
            for (int index = 0; index < members.Length; index++) sizes[componentOf[index]]++;

            // Overlap of each new army with the old ones.
            NativeHashMap<long, int> overlap = new(count * 2 + 8, Allocator.Temp);
            for (int index = 0; index < members.Length; index++)
                if (State.Members.TryGetValue((ulong)members[index].Id, out int old))
                {
                    long key = (long)componentOf[index] << 32 | (uint)old;
                    overlap[key] = (overlap.TryGetValue(key, out int shared) ? shared : 0) + 1;
                }

            // Each old id goes to the new army that shares most with it,
            // the larger one on a tie.
            NativeHashMap<int, int2> claim = new(16, Allocator.Temp);
            foreach (KVPair<long, int> pair in overlap)
            {
                int component = (int)(pair.Key >> 32), old = (int)(pair.Key & 0xffffffff);
                if (!claim.TryGetValue(old, out int2 best) || pair.Value > best.y ||
                    pair.Value == best.y && sizes[component] > sizes[best.x])
                    claim[old] = new int2(component, pair.Value);
            }

            NativeArray<int> ids = new(count, Allocator.Temp);
            NativeArray<int> shares = new(count, Allocator.Temp);
            NativeArray<int> splitFrom = new(count, Allocator.Temp);
            foreach (KVPair<int, int2> pair in claim)
            {
                int component = pair.Value.x;
                if (pair.Value.y > shares[component])
                {
                    ids[component] = pair.Key;
                    shares[component] = pair.Value.y;
                }
            }

            // A continue's first build: the nearest saved army of the owner
            // and medium.
            NativeHashSet<int> restored = new(16, Allocator.Temp);
            if (first && Memory.Armies.Length > 0)
                for (int component = 0; component < count; component++)
                {
                    float2 centre = Centre(ref members, ref componentOf, component, out byte owner, out C3ObjectMedium medium);
                    float best = float.MaxValue;
                    int chosen = 0;
                    foreach (C3SavedArmy saved in Memory.Armies)
                    {
                        if (saved.Owner != owner || saved.Medium != medium || restored.Contains(saved.Id)) continue;
                        float distance = math.distancesq(centre, new float2(saved.X, saved.Z));
                        if (distance >= best) continue;
                        best = distance;
                        chosen = saved.Id;
                    }

                    if (chosen == 0) continue;
                    ids[component] = chosen;
                    restored.Add(chosen);
                }

            for (int component = 0; component < count; component++)
            {
                if (ids[component] != 0) continue;
                ids[component] = Memory.NextArmy;
                Memory.NextArmy = Memory.NextArmy + 1;
                int from = 0, most = 0;
                foreach (KVPair<long, int> pair in overlap)
                    if ((int)(pair.Key >> 32) == component && pair.Value > most)
                    {
                        most = pair.Value;
                        from = (int)(pair.Key & 0xffffffff);
                    }

                splitFrom[component] = from;
                if (!first || Memory.Armies.Length == 0)
                    Output.Events.Add(new EventRow
                    {
                        Kind = from != 0 ? C3BotEventKind.ArmySplit : C3BotEventKind.ArmyAppeared, Tick = tick,
                        Id = ids[component], Other = from
                    });
            }

            // Old ids no new army took: merged into one that has their
            // units, or lost from sight, or destroyed in sight.
            NativeHashSet<int> kept = new(count, Allocator.Temp);
            for (int component = 0; component < count; component++) kept.Add(ids[component]);
            NativeHashSet<ulong> deaths = new(16, Allocator.Temp);
            foreach (C3MemoryEvent happened in Memory.Events)
                if (happened.Kind == C3BotEventKind.SeenDying) deaths.Add(happened.Id);
            for (int index = 0; index < Output.Events.Length; index++)
                if (Output.Events[index].Kind == C3BotEventKind.Died) deaths.Add((ulong)Output.Events[index].Id);
            NativeHashMap<int, int2> fates = new(16, Allocator.Temp);
            foreach (KVPair<ulong, int> pair in State.Members)
            {
                int old = pair.Value;
                if (kept.Contains(old)) continue;
                int2 fate = fates.TryGetValue(old, out int2 sofar) ? sofar : default;
                if (deaths.Contains(pair.Key)) fate.x++;
                fate.y++;
                fates[old] = fate;
            }

            foreach (KVPair<int, int2> pair in fates)
            {
                int old = pair.Key, into = 0;
                foreach (KVPair<long, int> shared in overlap)
                    if ((int)(shared.Key & 0xffffffff) == old)
                        into = ids[(int)(shared.Key >> 32)];
                C3ArmyFate fate = into != 0 ? C3ArmyFate.Merged : pair.Value.x * 2 >= pair.Value.y ? C3ArmyFate.Destroyed : C3ArmyFate.Lost;
                State.Ends.Add(new C3ArmyEnd { Id = old, Into = into, Fate = fate });
                Output.Events.Add(new EventRow
                {
                    Kind = fate switch
                    {
                        C3ArmyFate.Merged => C3BotEventKind.ArmyMerged,
                        C3ArmyFate.Destroyed => C3BotEventKind.ArmyDestroyed,
                        _ => C3BotEventKind.ArmyLost
                    },
                    Tick = tick, Id = old, Other = into
                });
            }

            // A bot reads what became of an id for a while, not for ever.
            const int ends = 512;
            if (State.Ends.Length > ends) State.Ends.RemoveRange(0, State.Ends.Length - ends);

            // The rows, their members, and the army of every member's row.
            NativeArray<int> order = new(members.Length, Allocator.Temp);
            NativeArray<int> starts = new(count + 1, Allocator.Temp);
            for (int index = 0; index < members.Length; index++) starts[componentOf[index] + 1]++;
            for (int component = 0; component < count; component++) starts[component + 1] += starts[component];
            NativeArray<int> fill = new(count, Allocator.Temp);
            for (int index = 0; index < members.Length; index++)
            {
                int component = componentOf[index];
                order[starts[component] + fill[component]++] = index;
            }

            State.Members.Clear();
            Memory.Armies.Clear();
            NativeHashMap<int, C3PreviousArmy> previous = new(State.Armies.Count, Allocator.Temp);
            foreach (KVPair<int, C3PreviousArmy> pair in State.Armies) previous.Add(pair.Key, pair.Value);
            State.Armies.Clear();
            for (int component = 0; component < count; component++)
            {
                ArmyRow army = new() { Id = ids[component], SplitFrom = splitFrom[component] };
                float2 sum = 0;
                int visible = 0;
                for (int at = starts[component]; at < starts[component + 1]; at++)
                {
                    Member member = members[order[at]];
                    C3PerceivedDefinition facts = Facts(member.Definition);
                    sum += new float2(member.X, member.Z);
                    army.Units++;
                    army.Strength += facts.Strength;
                    if (member.Health > 0) army.HitPoints += member.Health;
                    if (member.Visible) visible++;
                    army.Engaged |= member.Engaged;
                    army.SeenTick = math.max(army.SeenTick, member.Seen);
                    army.Owner = member.Owner;
                    army.Medium = member.Medium;
                    switch (member.Class)
                    {
                        case C3BotObjectClass.Horse: army.Horse++; break;
                        case C3BotObjectClass.Artillery: army.Artillery++; break;
                        case C3BotObjectClass.Warship: army.Warships++; break;
                        case C3BotObjectClass.Ferry: army.Ferries++; break;
                        default: army.Foot++; break;
                    }

                    State.Members[(ulong)member.Id] = army.Id;
                    Output.ArmyMembers.Add(member.Id);
                    if (member.Own)
                    {
                        OwnRow row = own[member.Row];
                        row.Army = army.Id;
                        own[member.Row] = row;
                    }
                    else
                    {
                        SeenRow row = known[member.Row];
                        row.Army = army.Id;
                        known[member.Row] = row;
                    }
                }

                float2 centre = sum / math.max(1, army.Units);
                float radius = 0;
                for (int at = starts[component]; at < starts[component + 1]; at++)
                    radius = math.max(radius, math.distance(centre, new float2(members[order[at]].X, members[order[at]].Z)));
                army.X = centre.x;
                army.Z = centre.y;
                army.Radius = radius;
                army.InSight = army.Units > 0 ? visible / (float)army.Units : 0;
                army.Landmass = Inputs.Regions[Inputs.Grid.CellOf(centre)];
                army.Relation = members[order[starts[component]]].Own ? C3BotRelation.Own
                    : Hostile(army.Owner) ? C3BotRelation.Hostile
                    : Inputs.TeamOfSlot[army.Owner] == Team ? C3BotRelation.Ally : C3BotRelation.Neutral;
                if (previous.TryGetValue(army.Id, out C3PreviousArmy last))
                {
                    army.VelocityX = (centre.x - last.X) / seconds;
                    army.VelocityZ = (centre.y - last.Z) / seconds;
                }

                Output.ArmyRuns.Add(new int2(Output.ArmyMembers.Length - army.Units, army.Units));
                Output.Armies.Add(army);
                State.Armies[army.Id] = new C3PreviousArmy
                {
                    X = centre.x, Z = centre.y, Units = army.Units, Owner = army.Owner, Medium = army.Medium
                };
                Memory.Armies.Add(new C3SavedArmy { Id = army.Id, Owner = army.Owner, Medium = army.Medium, X = centre.x, Z = centre.y });
            }
        }

        private static long NodeKey(byte owner, C3ObjectMedium medium, int cell) =>
            (long)owner << 32 | (long)medium << 24 | (uint)cell;

        private float2 Centre(ref NativeList<Member> members, ref NativeList<int> componentOf, int component,
            out byte owner, out C3ObjectMedium medium)
        {
            float2 sum = 0;
            int count = 0;
            owner = 0;
            medium = default;
            for (int index = 0; index < members.Length; index++)
            {
                if (componentOf[index] != component) continue;
                sum += new float2(members[index].X, members[index].Z);
                owner = members[index].Owner;
                medium = members[index].Medium;
                count++;
            }

            return sum / math.max(1, count);
        }

        private static int Find(ref NativeList<int> parent, int node)
        {
            while (parent[node] != node)
            {
                parent[node] = parent[parent[node]];
                node = parent[node];
            }

            return node;
        }

        private static void Union(ref NativeList<int> parent, int a, int b)
        {
            a = Find(ref parent, a);
            b = Find(ref parent, b);
            if (a != b) parent[math.max(a, b)] = math.min(a, b);
        }

        // Own rows by slot, class and id; known rows by cell and id.
        private void Rows(ref NativeList<OwnRow> own, ref NativeList<byte> ownSlots, ref NativeList<SeenRow> known,
            ref NativeList<int> knownCells)
        {
            NativeArray<Key> keys = new(own.Length, Allocator.Temp);
            for (int index = 0; index < own.Length; index++)
                keys[index] = new Key { A = (ulong)ownSlots[index] << 8 | (byte)own[index].Class, B = own[index].Id, Index = index };
            keys.Sort();
            for (int index = 0; index < keys.Length; index++)
            {
                OwnRow row = own[keys[index].Index];
                int slot = (int)(keys[index].A >> 8), kind = (int)(keys[index].A & 0xff);
                int last = Output.OwnRuns.Length - 1;
                if (last < 0 || Output.OwnRuns[last].Slot != slot || Output.OwnRuns[last].Class != kind)
                    Output.OwnRuns.Add(new C3OwnRun { Slot = slot, Class = kind, Start = index });
                C3OwnRun run = Output.OwnRuns[Output.OwnRuns.Length - 1];
                run.Count++;
                Output.OwnRuns[Output.OwnRuns.Length - 1] = run;
                Output.Own.Add(row);
                Output.OwnIds.Add(new C3IdRow { Id = row.Id, Row = index });
            }

            Output.OwnIds.Sort(new IdOrder());
            Output.IndexOwnCells(Inputs.Grid);

            keys = new NativeArray<Key>(known.Length, Allocator.Temp);
            for (int index = 0; index < known.Length; index++)
                keys[index] = new Key { A = (ulong)knownCells[index], B = known[index].Id, Index = index };
            keys.Sort();
            Output.KnownCells.Resize(Cells + 1, NativeArrayOptions.ClearMemory);
            for (int index = 0; index < keys.Length; index++)
            {
                Output.Known.Add(known[keys[index].Index]);
                Output.KnownIds.Add(new C3IdRow { Id = known[keys[index].Index].Id, Row = index });
                Output.KnownCells[(int)keys[index].A + 1]++;
            }

            for (int cell = 0; cell < Cells; cell++) Output.KnownCells[cell + 1] += Output.KnownCells[cell];
            Output.KnownIds.Sort(new IdOrder());
        }

        // A patch is one kind in one patch tile: the sum of its cells as
        // the team last saw them.
        private void Patches(ref NativeHashMap<int, int> gatherers)
        {
            NativeHashMap<int, PatchRow> patches = new(64, Allocator.Temp);
            NativeHashMap<int, float4> sums = new(64, Allocator.Temp);
            for (int cell = 0; cell < Cells; cell++)
            {
                ulong seen = Memory.ResourceTicks[cell];
                if (seen == 0) continue;
                int tile = Inputs.Grid.PatchOf(cell);
                for (int kind = 0; kind < C3PerceptionRules.ResourceKinds; kind++)
                {
                    C3CellResource resource = Memory.Resources[cell * C3PerceptionRules.ResourceKinds + kind];
                    if (resource.Count == 0) continue;
                    int id = tile * C3PerceptionRules.ResourceKinds + kind + 1;
                    PatchRow patch = patches.TryGetValue(id, out PatchRow found) ? found : new PatchRow { Id = id, Kind = (C3ResourceKind)kind };
                    patch.Resources += resource.Count;
                    patch.Amount += resource.Amount;
                    patch.SeenTick = math.max(patch.SeenTick, Sees(cell) ? Inputs.Tick : seen);
                    patch.Visible |= Sees(cell);
                    patches[id] = patch;
                    float4 sum = sums.TryGetValue(id, out float4 had) ? had : default;
                    sums[id] = sum + new float4(resource.SumX, resource.SumZ, 0, 0);
                }
            }

            foreach (KVPair<int, PatchRow> pair in patches)
            {
                PatchRow patch = pair.Value;
                float4 sum = sums[pair.Key];
                patch.X = sum.x / patch.Resources;
                patch.Z = sum.y / patch.Resources;
                int cell = Inputs.Grid.CellOf(new float2(patch.X, patch.Z));
                patch.Danger = Output.Layers[(int)C3PerceptionLayer.LandDanger * Cells + cell];
                patch.Landmass = Inputs.Regions[cell];
                patch.Route = -1;
                Output.Patches.Add(patch);
            }

            Output.Patches.Sort(new PatchOrder());
            foreach (KVPair<int, int> working in gatherers)
            {
                int at = PatchAt(working.Key);
                if (at < 0) continue;
                PatchRow patch = Output.Patches[at];
                patch.Gatherers = working.Value;
                Output.Patches[at] = patch;
            }
        }

        private int PatchAt(int id)
        {
            int low = 0, high = Output.Patches.Length - 1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                int found = Output.Patches[middle].Id;
                if (found == id) return middle;
                if (found < id) low = middle + 1;
                else high = middle - 1;
            }

            return -1;
        }

        private void Deposits()
        {
            foreach (KVPair<ulong, C3SeenDeposit> pair in Memory.Deposits)
            {
                C3SeenDeposit deposit = pair.Value;
                bool visible = Sees(deposit.Cell);
                Output.Deposits.Add(new DepositRow
                {
                    Id = deposit.Id, SeenTick = visible ? Inputs.Tick : deposit.Tick, X = deposit.X, Z = deposit.Z,
                    Kind = deposit.Kind, Free = deposit.Free, Visible = visible,
                    Danger = Output.Layers[(int)C3PerceptionLayer.LandDanger * Cells + deposit.Cell],
                    Landmass = Inputs.Regions[deposit.Cell]
                });
            }

            Output.Deposits.Sort(new DepositOrder());
        }

        // What the team knows each other slot has, by definition, and the
        // losses it saw.
        private void Census(ref NativeList<SeenRow> known)
        {
            NativeHashMap<long, CensusRow> rows = new(64, Allocator.Temp);
            for (int index = 0; index < known.Length; index++)
            {
                SeenRow row = known[index];
                long key = C3TeamMemory.Loss(row.Owner, row.Definition);
                CensusRow census = rows.TryGetValue(key, out CensusRow found) ? found : new CensusRow { Definition = row.Definition };
                census.Known++;
                census.Strength += Facts(row.Definition).Strength;
                rows[key] = census;
            }

            foreach (KVPair<long, int> loss in Memory.Losses)
            {
                CensusRow census = rows.TryGetValue(loss.Key, out CensusRow found)
                    ? found
                    : new CensusRow { Definition = (int)(loss.Key & 0xffffffff) };
                census.Lost = loss.Value;
                rows[loss.Key] = census;
            }

            NativeArray<long> keys = rows.GetKeyArray(Allocator.Temp);
            keys.Sort();
            for (int index = 0; index < keys.Length; index++)
            {
                int slot = (int)(keys[index] >> 32);
                int last = Output.CensusRuns.Length - 1;
                if (last < 0 || Output.CensusRuns[last].Slot != slot)
                    Output.CensusRuns.Add(new C3SlotRun { Slot = slot, Start = index });
                C3SlotRun run = Output.CensusRuns[Output.CensusRuns.Length - 1];
                run.Count++;
                Output.CensusRuns[Output.CensusRuns.Length - 1] = run;
                Output.Census.Add(rows[keys[index]]);
            }
        }
    }
}
