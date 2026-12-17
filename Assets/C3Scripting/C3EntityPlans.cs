// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Lua;
using C3Objects;
using C3Replication;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Scripting
{
    // What a entity plan's expression reads of each object (@engine/client/entities and @engine/server/entities).
    internal enum C3EntityColumn : byte
    {
        Id,
        Slot,
        // The match catalog number.
        Definition,
        X,
        Z,
        // C3ObjectUsage.
        Usage,
        // C3ObjectMedium.
        Medium,
        // C3GameplayMovementClassification.
        Movement,
        // C3GameplayCapabilityFlags.
        Capabilities,
        // C3UnitActivityKind.
        Activity,
        // 0 for none.
        Squad,
        // 1 for the player's own objects as a pick takes them.
        Own,
        // C3SelectionGroup, -1 for an object nothing picks.
        Group,
        // 1 where a pick may take it: playable, not inside or leaving a
        // building or ship, not still leaving its producer.
        Pickable,
        // 1 where the camera's view holds any of its pick box, as a pick of
        // a kind on screen takes it.
        OnScreen,
        // A producer's queued items, a repeating order one.
        Queue,
        // The catalog number of what a producer makes now, 0 for none.
        Producing,
        // How far that is made, 0 to 1.
        Progress,
        // 1 where a click may hit it.
        Collides,
        // 1 for a kind that leads squads loose: an officer or a drummer of a
        // formation with officers.
        FreeLeader,
        // 1 for a squad's ordinary troop, not its officers and drummers
        // (a member of a formation the catalog lacks counts as one).
        Troop,
        // A squad's place in its owner's roster, 0 for none.
        Roster
    }

    // A entity plan's instructions, each an opcode and an argument: a stack
    // machine over a chunk's columns, one value an object.
    internal enum C3EntityOp : byte
    {
        // Pushes the computed column the argument names.
        Load,
        // Pushes the constant the argument numbers, from 0.
        Constant,
        Add,
        Subtract,
        Multiply,
        Divide,
        Modulo,
        Negate,
        // Comparisons and logic push 1 or 0.
        Less,
        LessEqual,
        Equal,
        And,
        Or,
        Not,
        // Whether the two share a bit.
        Has,
        // Pops; drops the objects whose value is 0.
        Filter,
        // Pops into the next group key.
        Key,
        // Pushes the subject's value of the computed column the argument names.
        Subject,
        // Pushes the generated ECS component field (C3EntityField).
        LoadField,
        // Pushes the subject's value of the generated ECS component field.
        SubjectField,
        // Pushes 1 where the entity has the component (C3EntityComponent).
        HasComponent,
        // Pushes 1 where the subject has the component.
        SubjectHasComponent,
        // Pushes 1 where the enableable component is present and enabled.
        EnabledComponent,
        // Pushes 1 where the subject's enableable component is present and enabled.
        SubjectEnabledComponent,
        // Pushes the element count of a buffer component (0 where absent).
        BufferCount,
        // Pushes the subject's buffer component element count.
        SubjectBufferCount
    }

    // What a plan's run answers.
    internal enum C3EntityTerminal : byte
    {
        Count,
        Members,
        Nearest,
        Groups
    }

    // Up to four group keys.
    internal struct C3UnitGroupKey : IEquatable<C3UnitGroupKey>, IComparable<C3UnitGroupKey>
    {
        public double4 Keys;

        public bool Equals(C3UnitGroupKey other) => math.all(Keys == other.Keys);

        public override int GetHashCode() => (int)math.hash(Keys);

        public int CompareTo(C3UnitGroupKey other)
        {
            for (int index = 0; index < 4; index++)
                if (Keys[index] != other.Keys[index]) return Keys[index].CompareTo(other.Keys[index]);
            return 0;
        }
    }

    // What a plan's groups answer, each list in the groups' keys' order:
    // their keys, how many each holds and, where WithIds asks for them,
    // where each group's IDs start in Ids, lowest first within a group.
    internal struct C3EntityGroups : IDisposable
    {
        public NativeList<C3UnitGroupKey> Keys;
        public NativeList<int> Counts, Starts;
        // Made either way: a job takes no container that was never made.
        public NativeList<double> Ids;
        public bool WithIds;

        public C3EntityGroups(bool ids, Allocator allocator)
        {
            Keys = new NativeList<C3UnitGroupKey>(allocator);
            Counts = new NativeList<int>(allocator);
            Starts = new NativeList<int>(allocator);
            Ids = new NativeList<double>(allocator);
            WithIds = ids;
        }

        // The groups as a script gets them.
        public static List<C3ScriptEntityGroup> Answer(C3EntityGroups groups, int count, int keyCount)
        {
            var answer = new List<C3ScriptEntityGroup>(count);
            for (int index = 0; index < count; index++)
            {
                var group = new C3ScriptEntityGroup { Count = groups.Counts[index] };
                for (int at = 0; at < keyCount; at++) group.Keys.Add(groups.Keys[index].Keys[at]);
                if (groups.WithIds)
                {
                    group.Ids = new List<double>(group.Count);
                    int start = groups.Starts[index];
                    for (int member = start; member < start + group.Count; member++) group.Ids.Add(groups.Ids[member]);
                }
                answer.Add(group);
            }
            return answer;
        }

        public void Dispose()
        {
            Keys.Dispose();
            Counts.Dispose();
            Starts.Dispose();
            Ids.Dispose();
        }
    }

    // What a run sees besides the objects: the client's sight, or on the
    // server a slot's side (its own and what its fog group sees, through
    // Vision), the point nearest measures from and the camera's view and
    // projection, zero where no camera shows the match.
    internal struct C3EntityPlanView
    {
        public C3SetSight Sight;
        public bool Side;
        public uint Slot;
        public int Team;
        public NativeParallelHashMap<Entity, C3VisionEntry> Vision;
        public float2 Point;
        // The camera's frustum planes, normals inward; none where no camera
        // shows the match, and then nothing is on screen.
        public FixedList128Bytes<float4> Frustum;
        // The object Subject reads, Entity.Null for none.
        public Entity Subject;
        // Where made, the run takes only these, a set's or the selection's,
        // and touches only their chunks; else every object of the query.
        public NativeArray<Entity> Members;
        // Where set, the run takes only the query's objects whose C3Selected
        // is on, the selection, reading each chunk's bits of it.
        public bool Selection;
        public EntityQuery Selected;
    }

    // The plans one runtime compiled (@engine/client/entities and @engine/server/entities): a
    // plan's shape, its instructions without the constants' values, is
    // compiled once and its constants bound at each run. A run is one Burst
    // job over the living objects' chunks, in parallel, from what the
    // side sees.
    internal sealed class C3EntityPlans : IDisposable
    {
        public const int MostKeys = 4, MostDepth = 16;

        private readonly Dictionary<string, int> shapes = new();
        private readonly List<Program> programs = new();
        // The catalog numbers of products by their IDs, for the catalog
        // they were read from; empty until a plan reads what is produced.
        private NativeHashMap<C3NationUnitId, int> products = new(0, Allocator.Persistent);
        // What a client's run passes for the server's vision.
        private NativeParallelHashMap<Entity, C3VisionEntry> noVision = new(0, Allocator.Persistent);
        private C3NationUnitCatalog? productCatalog;
        // The catalog numbers of the kinds that lead squads loose.
        private NativeHashSet<int> leaders = new(0, Allocator.Persistent);
        // Each formation's ordinary troops, by its ID.
        private NativeHashMap<int, int> troops = new(0, Allocator.Persistent);
        private C3WorldCatalogs? leaderCatalogs;
        private bool disposed;

        private struct Program
        {
            public NativeArray<int> Code;
            public int Depth, Keys, Constants;
            public bool Products, Screen, Leaders;
            // The subject bindings (op, argument), their values bound after
            // the script's constants.
            public (C3EntityOp Op, int Argument)[] Subjects;
        }

        // The program of the shape, compiled on its first sight: pairs of
        // opcode and argument, as @engine/client/entities and @engine/server/entities lays them out.
        public int Compile(string shape, List<double> code)
        {
            if (shapes.TryGetValue(shape, out int known)) return known;
            if (code.Count % 2 != 0) throw new C3LuaException("A entity plan's code comes in pairs of opcode and argument.");
            int depth = 0, deepest = 0, keys = 0, constants = 0;
            bool reads = false, screen = false, leading = false;
            var subjects = new List<(C3EntityOp Op, int Argument)>();
            for (int at = 0; at < code.Count; at += 2)
            {
                double rawOp = code[at], rawArg = code[at + 1];
                if (!double.IsFinite(rawOp) || Math.Truncate(rawOp) != rawOp || rawOp < 0 || rawOp > byte.MaxValue)
                    throw new C3LuaException($"No entity plan opcode is numbered {rawOp}.");
                if (!double.IsFinite(rawArg) || Math.Truncate(rawArg) != rawArg || rawArg < 0 || rawArg > int.MaxValue)
                    throw new C3LuaException($"An entity plan operand must be a non-negative integer, not {rawArg}.");
                if ((C3EntityOp)(int)rawOp == C3EntityOp.Constant)
                {
                    if ((int)rawArg >= int.MaxValue)
                        throw new C3LuaException($"Entity plan constant index {rawArg} is out of range.");
                    constants = Math.Max(constants, (int)rawArg + 1);
                }
            }
            var compiled = new int[code.Count];
            for (int at = 0; at < code.Count; at += 2)
            {
                int op = (int)code[at], argument = (int)code[at + 1];
                compiled[at] = op;
                compiled[at + 1] = argument;
                switch ((C3EntityOp)op)
                {
                    case C3EntityOp.Load:
                        if (argument < 0 || argument > (int)C3EntityColumn.Roster) throw new C3LuaException($"No entity column is numbered {argument}.");
                        reads |= argument == (int)C3EntityColumn.Producing;
                        screen |= argument == (int)C3EntityColumn.OnScreen;
                        leading |= argument is (int)C3EntityColumn.FreeLeader or (int)C3EntityColumn.Troop;
                        depth++;
                        break;
                    case C3EntityOp.LoadField:
                        if (argument < 0 || argument >= C3EntityPlanFields.FieldCount) throw new C3LuaException($"No entity field is numbered {argument}.");
                        depth++;
                        break;
                    case C3EntityOp.HasComponent:
                        if (argument < 0 || argument >= C3EntityPlanFields.ComponentCount) throw new C3LuaException($"No entity component is numbered {argument}.");
                        depth++;
                        break;
                    case C3EntityOp.EnabledComponent:
                        if (argument < 0 || argument >= C3EntityPlanFields.ComponentCount || !C3EntityPlanFields.IsEnableable((C3EntityComponent)argument))
                            throw new C3LuaException($"Entity component {argument} is not enableable.");
                        depth++;
                        break;
                    case C3EntityOp.BufferCount:
                        if (argument < 0 || argument >= C3EntityPlanFields.ComponentCount || !C3EntityPlanFields.IsBuffer((C3EntityComponent)argument))
                            throw new C3LuaException($"Entity component {argument} is not a buffer.");
                        depth++;
                        break;
                    case C3EntityOp.Constant:
                        depth++;
                        break;
                    case C3EntityOp.Subject:
                        if (argument < 0 || argument > (int)C3EntityColumn.Roster) throw new C3LuaException($"No entity column is numbered {argument}.");
                        BindSubject(C3EntityOp.Subject, argument, at);
                        reads |= argument == (int)C3EntityColumn.Producing;
                        screen |= argument == (int)C3EntityColumn.OnScreen;
                        leading |= argument is (int)C3EntityColumn.FreeLeader or (int)C3EntityColumn.Troop;
                        depth++;
                        break;
                    case C3EntityOp.SubjectField:
                        if (argument < 0 || argument >= C3EntityPlanFields.FieldCount) throw new C3LuaException($"No entity field is numbered {argument}.");
                        BindSubject(C3EntityOp.SubjectField, argument, at);
                        depth++;
                        break;
                    case C3EntityOp.SubjectHasComponent:
                        if (argument < 0 || argument >= C3EntityPlanFields.ComponentCount) throw new C3LuaException($"No entity component is numbered {argument}.");
                        BindSubject(C3EntityOp.SubjectHasComponent, argument, at);
                        depth++;
                        break;
                    case C3EntityOp.SubjectEnabledComponent:
                        if (argument < 0 || argument >= C3EntityPlanFields.ComponentCount || !C3EntityPlanFields.IsEnableable((C3EntityComponent)argument))
                            throw new C3LuaException($"Entity component {argument} is not enableable.");
                        BindSubject(C3EntityOp.SubjectEnabledComponent, argument, at);
                        depth++;
                        break;
                    case C3EntityOp.SubjectBufferCount:
                        if (argument < 0 || argument >= C3EntityPlanFields.ComponentCount || !C3EntityPlanFields.IsBuffer((C3EntityComponent)argument))
                            throw new C3LuaException($"Entity component {argument} is not a buffer.");
                        BindSubject(C3EntityOp.SubjectBufferCount, argument, at);
                        depth++;
                        break;
                    case C3EntityOp.Negate or C3EntityOp.Not:
                        Need(1);
                        break;
                    case C3EntityOp.Filter:
                        Need(1);
                        depth--;
                        break;
                    case C3EntityOp.Key:
                        Need(1);
                        depth--;
                        if (++keys > MostKeys) throw new C3LuaException($"A entity plan groups by at most {MostKeys} keys.");
                        break;
                    case >= C3EntityOp.Add and <= C3EntityOp.Has:
                        Need(2);
                        depth--;
                        break;
                    default:
                        throw new C3LuaException($"No entity plan opcode is numbered {op}.");
                }
                deepest = Math.Max(deepest, depth);
                if (deepest > MostDepth) throw new C3LuaException($"A entity plan's expression nests at most {MostDepth} deep.");
            }
            if (depth != 0) throw new C3LuaException("A entity plan leaves values it neither filters nor groups by.");
            programs.Add(new Program
            {
                Code = new NativeArray<int>(compiled, Allocator.Persistent), Depth = Math.Max(deepest, 1), Keys = keys,
                Constants = constants, Products = reads, Screen = screen, Leaders = leading, Subjects = subjects.ToArray()
            });
            shapes.Add(shape, programs.Count - 1);
            return programs.Count - 1;

            void Need(int values)
            {
                if (depth < values) throw new C3LuaException("A entity plan's operation takes more values than its stack holds.");
            }

            void BindSubject(C3EntityOp subjectOp, int arg, int offset)
            {
                var binding = (subjectOp, arg);
                int slotIndex = subjects.IndexOf(binding);
                if (slotIndex < 0)
                {
                    if (constants > int.MaxValue - subjects.Count - 1)
                        throw new C3LuaException("Entity plan constant count is out of range.");
                    slotIndex = subjects.Count;
                    subjects.Add(binding);
                }
                compiled[offset] = (int)C3EntityOp.Constant;
                compiled[offset + 1] = constants + slotIndex;
            }
        }

        private Program Of(int program) => program >= 0 && program < programs.Count
            ? programs[program]
            : throw new C3LuaException($"No entity plan is numbered {program}.");

        public int Keys(int program) => Of(program).Keys;

        // Whether the program reads the camera's view (OnScreen).
        public bool ReadsScreen(int program) => Of(program).Screen;

        // Runs the program over the query's objects as sight lets them.
        // Count answers the count; Members fills members and their world
        // entity IDs in the query's order; Nearest fills the one nearest
        // point; Groups fills groups, with their members' IDs where it holds
        // a list for them, and answers how many.
        public int Run(EntityManager entities, EntityQuery living, C3EntityPlanView view, int program, List<double> constants,
            C3EntityTerminal terminal, NativeList<Entity> members, NativeList<double> ids, C3EntityGroups groups)
        {
            Program plan = Of(program);
            if (constants.Count < plan.Constants)
                throw new C3LuaException($"The entity plan takes {plan.Constants} constants, not {constants.Count}.");
            if (terminal == C3EntityTerminal.Groups && plan.Keys == 0) throw new C3LuaException("A plan's groups need group keys.");
            entities.CompleteAllTrackedJobs();
            if (plan.Products) Products(entities);
            if (plan.Leaders) Leaders(entities);
            using EntityQuery catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            bool set = view.Members.IsCreated || view.Selection;
            // A set's run: the chunks its members live in, each with a mask of them.
            using var setChunks = new NativeList<ArchetypeChunk>(set ? 64 : 0, Allocator.TempJob);
            using var setMasks = new NativeList<v128>(set ? 64 : 0, Allocator.TempJob);
            using var setBases = new NativeList<int>(set ? 64 : 0, Allocator.TempJob);
            if (view.Members.IsCreated)
                new GatherSetJob
                {
                    Members = view.Members, Selection = view.Selection,
                    Storage = entities.World.GetOrCreateSystemManaged<C3UnitPlanLookups>().Storage(),
                    Identities = entities.GetComponentTypeHandle<WorldEntityIdentity>(true),
                    Owners = entities.GetComponentTypeHandle<WorldEntityOwner>(true),
                    Definitions = entities.GetComponentTypeHandle<C3NationUnitIndex>(true),
                    Transforms = entities.GetComponentTypeHandle<LocalTransform>(true),
                    Selected = entities.GetComponentTypeHandle<C3Selected>(true),
                    Chunks = setChunks, Masks = setMasks, Bases = setBases
                }.Run();
            else if (view.Selection)
            {
                using NativeArray<ArchetypeChunk> found = view.Selected.ToArchetypeChunkArray(Allocator.TempJob);
                new GatherSelectedJob
                {
                    Found = found, Selected = entities.GetComponentTypeHandle<C3Selected>(true), Chunks = setChunks, Masks = setMasks,
                    Bases = setBases
                }.Run();
            }
            int chunks = set ? setChunks.Length : living.CalculateChunkCountWithoutFiltering();
            int count = set
                ? setChunks.Length == 0 ? 0 : setBases[^1] + setChunks[^1].Count
                : living.CalculateEntityCountWithoutFiltering();
            bool grouping = terminal == C3EntityTerminal.Groups, groupIds = grouping && groups.WithIds;
            var values = new NativeArray<double>(plan.Constants + plan.Subjects.Length, Allocator.TempJob);
            using NativeArray<double> bound = values;
            for (int at = 0; at < plan.Constants; at++) values[at] = constants[at];
            using NativeArray<int> baseIndices = set
                ? new NativeArray<int>(setBases.AsArray(), Allocator.TempJob)
                : living.CalculateBaseEntityIndexArray(Allocator.TempJob);
            using var counts = new NativeArray<int>(terminal is C3EntityTerminal.Count or C3EntityTerminal.Groups ? chunks : 0, Allocator.TempJob);
            using var hits = new NativeArray<Entity>(terminal == C3EntityTerminal.Members ? count : 0, Allocator.TempJob);
            using var hitIds = new NativeArray<double>(terminal == C3EntityTerminal.Members || groupIds ? count : 0, Allocator.TempJob);
            using var nearest = new NativeArray<float>(terminal == C3EntityTerminal.Nearest ? chunks : 0, Allocator.TempJob);
            using var nearestEntities = new NativeArray<Entity>(nearest.Length, Allocator.TempJob);
            // Each chunk's groups from its base index on: their keys and how
            // many each holds, and each member's group there (-1 for none).
            using var partKeys = new NativeArray<C3UnitGroupKey>(grouping ? count : 0, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            using var partCounts = new NativeArray<int>(partKeys.Length, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            using var memberParts = new NativeArray<int>(groupIds ? count : 0, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            // Where each chunk's group's members start among its group's, and the group.
            using var partStarts = new NativeArray<int>(groupIds ? count : 0, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            using var partGroups = new NativeArray<int>(partStarts.Length, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            var job = new C3EntityPlanJob
            {
                Code = plan.Code, Constants = bound, Depth = plan.Depth, KeyCount = plan.Keys, Terminal = terminal,
                Point = view.Point, Sight = view.Sight, Side = view.Side, Slot = view.Slot, Team = view.Team,
                Vision = view.Side ? view.Vision : noVision, Frustum = view.Frustum, Products = products, FreeLeaders = leaders, Troops = troops,
                Catalog = catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob,
                Entities = entities.GetEntityTypeHandle(),
                Identities = entities.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Owners = entities.GetComponentTypeHandle<WorldEntityOwner>(true),
                Definitions = entities.GetComponentTypeHandle<C3NationUnitIndex>(true),
                Transforms = entities.GetComponentTypeHandle<LocalTransform>(true),
                Lives = entities.GetComponentTypeHandle<C3LifeState>(true),
                Activities = entities.GetComponentTypeHandle<C3UnitActivity>(true),
                Squads = entities.GetComponentTypeHandle<C3SquadRuntime>(true),
                PickOwners = entities.GetComponentTypeHandle<C3Owner>(true),
                Selectables = entities.GetComponentTypeHandle<C3Selectable>(true),
                MapObjects = entities.GetComponentTypeHandle<C3MapObject>(true),
                Births = entities.GetComponentTypeHandle<C3ReplicaProductionExitBirth>(true),
                Bindings = entities.GetComponentTypeHandle<C3EntitiesGraphicsBinding>(true),
                Productions = entities.GetComponentTypeHandle<C3ProductionReplicaState>(true),
                Queues = entities.GetBufferTypeHandle<C3ProductionReplicaEntry>(true),
                Fields = C3EntityPlanFields.Create(entities, entities.World.GetOrCreateSystemManaged<C3UnitPlanLookups>().EntityIds()),
                BaseIndices = baseIndices, Counts = counts, Hits = hits, HitIds = hitIds, Nearest = nearest, NearestEntities = nearestEntities,
                PartKeys = partKeys, PartCounts = partCounts, MemberParts = memberParts, GroupIds = groupIds
            };
            if (plan.Subjects.Length > 0) Bind(entities, job, view.Subject, plan, values);
            JobHandle done = set
                ? new C3EntityPlanSetJob { Plan = job, Chunks = setChunks.AsArray(), Masks = setMasks.AsArray() }.Schedule(chunks, 8)
                : job.ScheduleParallel(living, default);
            try
            {
                return Finish(terminal, done, chunks, count, baseIndices, counts, hits, hitIds, nearest, nearestEntities, partKeys, partCounts,
                    memberParts, partStarts, partGroups, members, ids, groups);
            }
            catch
            {
                // What it scheduled still reads the arrays this run frees.
                done.Complete();
                throw;
            }
        }

        private static int Finish(C3EntityTerminal terminal, JobHandle done, int chunks, int count, NativeArray<int> baseIndices,
            NativeArray<int> counts, NativeArray<Entity> hits, NativeArray<double> hitIds, NativeArray<float> nearest,
            NativeArray<Entity> nearestEntities, NativeArray<C3UnitGroupKey> partKeys, NativeArray<int> partCounts,
            NativeArray<int> memberParts, NativeArray<int> partStarts, NativeArray<int> partGroups, NativeList<Entity> members,
            NativeList<double> ids, C3EntityGroups groups)
        {
            bool grouping = terminal == C3EntityTerminal.Groups, groupIds = grouping && groups.WithIds;
            if (terminal == C3EntityTerminal.Members)
                done = new GatherJob { Hits = hits, HitIds = hitIds, Members = members, Ids = ids }.Schedule(done);
            if (grouping)
            {
                done = new MergeJob
                {
                    BaseIndices = baseIndices, Parts = counts, PartKeys = partKeys, PartCounts = partCounts, PartStarts = partStarts,
                    PartGroups = partGroups, Groups = groups
                }.Schedule(done);
                if (groupIds)
                {
                    done = new FillJob
                    {
                        BaseIndices = baseIndices, Total = count, MemberParts = memberParts, MemberIds = hitIds, PartStarts = partStarts,
                        PartGroups = partGroups, Starts = groups.Starts.AsDeferredJobArray(), Ids = groups.Ids.AsDeferredJobArray()
                    }.Schedule(chunks, 16, done);
                    done = new SortJob
                    {
                        Starts = groups.Starts.AsDeferredJobArray(), Counts = groups.Counts.AsDeferredJobArray(), Ids = groups.Ids.AsDeferredJobArray()
                    }.Schedule(groups.Starts, 4, done);
                }
                new OrderJob { Groups = groups }.Schedule(done).Complete();
                return groups.Keys.Length;
            }
            done.Complete();
            switch (terminal)
            {
                case C3EntityTerminal.Count:
                {
                    int total = 0;
                    foreach (int chunk in counts) total += chunk;
                    return total;
                }
                case C3EntityTerminal.Nearest:
                {
                    float best = float.PositiveInfinity;
                    Entity found = Entity.Null;
                    for (int index = 0; index < nearest.Length; index++)
                        if (nearestEntities[index] != Entity.Null && nearest[index] < best)
                            (best, found) = (nearest[index], nearestEntities[index]);
                    if (found != Entity.Null) members.Add(found);
                    return members.Length;
                }
                default:
                    return members.Length;
            }
        }

        [BurstCompile]
        private struct GatherJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Hits;
            [ReadOnly] public NativeArray<double> HitIds;
            public NativeList<Entity> Members;
            public NativeList<double> Ids;

            public void Execute()
            {
                for (int index = 0; index < Hits.Length; index++)
                {
                    if (Hits[index] == Entity.Null) continue;
                    Members.Add(Hits[index]);
                    Ids.Add(HitIds[index]);
                }
            }
        }

        // The chunks a set's members live in, in the order first met, each
        // with a mask of its members and its base index among the chunks'
        // objects; a member that is gone or no living object is left out.
        [BurstCompile]
        private struct GatherSetJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Members;
            public bool Selection;
            [ReadOnly] public EntityStorageInfoLookup Storage;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3Selected> Selected;
            public NativeList<ArchetypeChunk> Chunks;
            public NativeList<v128> Masks;
            public NativeList<int> Bases;

            public void Execute()
            {
                var found = new NativeHashMap<ArchetypeChunk, int>(64, Allocator.Temp);
                int total = 0;
                foreach (Entity member in Members)
                {
                    if (!Storage.Exists(member)) continue;
                    EntityStorageInfo stored = Storage[member];
                    ArchetypeChunk chunk = stored.Chunk;
                    if (Selection)
                    {
                        if (!chunk.Has(ref Selected)) continue;
                        EnabledMask selected = chunk.GetEnabledMask(ref Selected);
                        if (!selected[stored.IndexInChunk]) continue;
                    }
                    if (!found.TryGetValue(chunk, out int at))
                    {
                        if (!chunk.Has(ref Identities) || !chunk.Has(ref Owners) || !chunk.Has(ref Definitions) || !chunk.Has(ref Transforms))
                            continue;
                        at = Chunks.Length;
                        found.Add(chunk, at);
                        Chunks.Add(chunk);
                        Masks.Add(default);
                        Bases.Add(total);
                        total += chunk.Count;
                    }
                    v128 mask = Masks[at];
                    ulong lo = mask.ULong0, hi = mask.ULong1;
                    int bit = stored.IndexInChunk;
                    if (bit < 64) lo |= 1UL << bit;
                    else hi |= 1UL << (bit - 64);
                    Masks[at] = new v128(lo, hi);
                }
            }
        }

        // The selection's chunks, each with its bits of C3Selected and its
        // base index among the chunks' objects.
        [BurstCompile]
        private struct GatherSelectedJob : IJob
        {
            [ReadOnly] public NativeArray<ArchetypeChunk> Found;
            [ReadOnly] public ComponentTypeHandle<C3Selected> Selected;
            public NativeList<ArchetypeChunk> Chunks;
            public NativeList<v128> Masks;
            public NativeList<int> Bases;

            public void Execute()
            {
                int total = 0;
                foreach (ArchetypeChunk chunk in Found)
                {
                    v128 bits = chunk.GetEnableableBits(ref Selected);
                    if (bits.ULong0 == 0 && bits.ULong1 == 0) continue;
                    Chunks.Add(chunk);
                    Masks.Add(bits);
                    Bases.Add(total);
                    total += chunk.Count;
                }
            }
        }

        // Folds the chunks' groups into the plan's, in the chunks' order,
        // through a map over the groups, never over their members. With IDs
        // asked, each chunk's group learns its group and where its members
        // start among the group's.
        [BurstCompile]
        private struct MergeJob : IJob
        {
            [ReadOnly] public NativeArray<int> BaseIndices, Parts, PartCounts;
            [ReadOnly] public NativeArray<C3UnitGroupKey> PartKeys;
            public NativeArray<int> PartStarts, PartGroups;
            public C3EntityGroups Groups;

            public void Execute()
            {
                bool ids = PartStarts.Length > 0;
                var found = new NativeHashMap<C3UnitGroupKey, int>(64, Allocator.Temp);
                for (int chunk = 0; chunk < Parts.Length; chunk++)
                {
                    int first = BaseIndices[chunk];
                    for (int part = first; part < first + Parts[chunk]; part++)
                    {
                        if (!found.TryGetValue(PartKeys[part], out int group))
                        {
                            group = Groups.Keys.Length;
                            found.Add(PartKeys[part], group);
                            Groups.Keys.Add(PartKeys[part]);
                            Groups.Counts.Add(0);
                        }
                        if (ids)
                        {
                            PartGroups[part] = group;
                            PartStarts[part] = Groups.Counts[group];
                        }
                        Groups.Counts[group] += PartCounts[part];
                    }
                }
                int start = 0;
                for (int group = 0; group < Groups.Counts.Length; group++)
                {
                    Groups.Starts.Add(start);
                    start += Groups.Counts[group];
                }
                if (ids) Groups.Ids.ResizeUninitialized(start);
            }
        }

        // Writes each member's ID at its place in its group: the second pass
        // over the first's chunks, each chunk's groups its own.
        [BurstCompile]
        private struct FillJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<int> BaseIndices, MemberParts, PartGroups, Starts;
            [ReadOnly] public NativeArray<double> MemberIds;
            public int Total;
            [NativeDisableParallelForRestriction] public NativeArray<int> PartStarts;
            [NativeDisableParallelForRestriction] public NativeArray<double> Ids;

            public void Execute(int chunk)
            {
                int first = BaseIndices[chunk], end = chunk + 1 < BaseIndices.Length ? BaseIndices[chunk + 1] : Total;
                for (int member = first; member < end; member++)
                {
                    int part = MemberParts[member];
                    if (part < 0) continue;
                    Ids[Starts[PartGroups[part]] + PartStarts[part]++] = MemberIds[member];
                }
            }
        }

        // Each group's IDs, lowest first.
        [BurstCompile]
        private struct SortJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeArray<int> Starts, Counts;
            [NativeDisableParallelForRestriction] public NativeArray<double> Ids;

            public void Execute(int group) => Ids.GetSubArray(Starts[group], Counts[group]).Sort();
        }

        // Puts the groups in their keys' order.
        [BurstCompile]
        private struct OrderJob : IJob
        {
            public C3EntityGroups Groups;

            public void Execute()
            {
                int length = Groups.Keys.Length;
                var order = new NativeArray<Ordered>(length, Allocator.Temp);
                for (int group = 0; group < length; group++) order[group] = new Ordered { Key = Groups.Keys[group], Group = group };
                order.Sort();
                var counts = new NativeArray<int>(Groups.Counts.AsArray(), Allocator.Temp);
                var starts = new NativeArray<int>(Groups.Starts.AsArray(), Allocator.Temp);
                for (int at = 0; at < length; at++)
                {
                    Groups.Keys[at] = order[at].Key;
                    Groups.Counts[at] = counts[order[at].Group];
                    Groups.Starts[at] = starts[order[at].Group];
                }
            }

            private struct Ordered : IComparable<Ordered>
            {
                public C3UnitGroupKey Key;
                public int Group;

                public int CompareTo(Ordered other) => Key.CompareTo(other.Key);
            }
        }

        // The subject's values of the columns the program reads of it, after
        // the script's constants: read on this thread by the job's own
        // column code, over the subject's chunk.
        private static void Bind(EntityManager entities, C3EntityPlanJob job, Entity subject, Program plan, NativeArray<double> bound)
        {
            if (subject == Entity.Null || !entities.Exists(subject) || !entities.HasComponent<C3NationUnitIndex>(subject))
                throw new C3LuaException("The entity plan reads its subject, and no object is its subject.");
            EntityStorageInfo stored = entities.GetStorageInfo(subject);
            using var values = new NativeArray<double>(stored.Chunk.Count, Allocator.Temp);
            for (int at = 0; at < plan.Subjects.Length; at++)
            {
                (C3EntityOp subjectOp, int argument) = plan.Subjects[at];
                switch (subjectOp)
                {
                    case C3EntityOp.Subject:
                        job.Load((C3EntityColumn)argument, stored.Chunk, values);
                        break;
                    case C3EntityOp.SubjectField:
                        job.Fields.LoadField((C3EntityField)argument, stored.Chunk, values);
                        break;
                    case C3EntityOp.SubjectHasComponent:
                        job.Fields.HasComponent((C3EntityComponent)argument, stored.Chunk, values);
                        break;
                    case C3EntityOp.SubjectEnabledComponent:
                        job.Fields.EnabledComponent((C3EntityComponent)argument, stored.Chunk, values);
                        break;
                    case C3EntityOp.SubjectBufferCount:
                        job.Fields.BufferCount((C3EntityComponent)argument, stored.Chunk, values);
                        break;
                }
                bound[plan.Constants + at] = values[stored.IndexInChunk];
            }
        }

        // Numbers the kinds that lead squads loose, once a match's catalogs:
        // each recruitment's officer and drummer where its formation has
        // officers; and how many ordinary troops each formation holds.
        private void Leaders(EntityManager entities)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            if (ReferenceEquals(catalogs, leaderCatalogs)) return;
            leaders.Clear();
            C3FormationCatalog formations = catalogs.Formations;
            foreach (var recruitment in formations.Recruitments)
            {
                if (!formations.TryGet(recruitment.FormationMasks[0][0], out var mask) || mask.OfficerCount == 0) continue;
                foreach (string? type in new[] { recruitment.OfficerSid, recruitment.DrummerSid })
                    if (!string.IsNullOrEmpty(type) &&
                        catalogs.NationUnits.TryResolve(new C3NationUnitId(recruitment.NationSid, type), out C3NationUnitIndex index, out _))
                        leaders.Add((int)index.Value);
            }
            troops.Clear();
            for (int index = 0; index < formations.Count; index++)
                troops[formations.DefinitionAt(index).Id] = formations.DefinitionAt(index).UnitCount;
            leaderCatalogs = catalogs;
        }

        // Numbers the world's catalog's products by their IDs, once a catalog.
        private void Products(EntityManager entities)
        {
            C3NationUnitCatalog catalog = C3WorldCatalogAccess.Get(entities).NationUnits;
            if (ReferenceEquals(catalog, productCatalog)) return;
            products.Clear();
            for (int offset = 0; offset < catalog.Count; offset++)
                if (catalog.TryResolve(catalog.DefinitionAt(offset).Id, out C3NationUnitIndex index, out _))
                    products.TryAdd(catalog.DefinitionAt(offset).Id, (int)index.Value);
            productCatalog = catalog;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            products.Dispose();
            noVision.Dispose();
            leaders.Dispose();
            troops.Dispose();
            foreach (Program program in programs) program.Code.Dispose();
            programs.Clear();
            shapes.Clear();
        }
    }

    // Interprets a plan over each chunk a column at a time: every
    // instruction runs over all the chunk's objects before the next, so
    // the dispatch is paid once a chunk and the loops stay tight.
    [BurstCompile]
    internal struct C3EntityPlanJob : IJobChunk
    {
        [ReadOnly] public NativeArray<int> Code;
        [ReadOnly] public NativeArray<double> Constants;
        public int Depth, KeyCount;
        public C3EntityTerminal Terminal;
        public float2 Point;
        public C3SetSight Sight;
        public bool Side;
        public uint Slot;
        public int Team;
        [ReadOnly] public NativeParallelHashMap<Entity, C3VisionEntry> Vision;
        public FixedList128Bytes<float4> Frustum;
        [ReadOnly] public NativeHashMap<C3NationUnitId, int> Products;
        [ReadOnly] public NativeHashSet<int> FreeLeaders;
        [ReadOnly] public NativeHashMap<int, int> Troops;
        [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
        [ReadOnly] public EntityTypeHandle Entities;
        [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
        [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
        [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
        [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
        [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
        [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activities;
        [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> Squads;
        [ReadOnly] public ComponentTypeHandle<C3Owner> PickOwners;
        [ReadOnly] public ComponentTypeHandle<C3Selectable> Selectables;
        [ReadOnly] public ComponentTypeHandle<C3MapObject> MapObjects;
        [ReadOnly] public ComponentTypeHandle<C3ReplicaProductionExitBirth> Births;
        [ReadOnly] public ComponentTypeHandle<C3EntitiesGraphicsBinding> Bindings;
        [ReadOnly] public ComponentTypeHandle<C3ProductionReplicaState> Productions;
        [ReadOnly] public BufferTypeHandle<C3ProductionReplicaEntry> Queues;
        public C3EntityPlanFields Fields;
        [ReadOnly] public NativeArray<int> BaseIndices;
        [NativeDisableParallelForRestriction] public NativeArray<int> Counts;
        [NativeDisableParallelForRestriction] public NativeArray<Entity> Hits;
        [NativeDisableParallelForRestriction] public NativeArray<double> HitIds;
        [NativeDisableParallelForRestriction] public NativeArray<float> Nearest;
        [NativeDisableParallelForRestriction] public NativeArray<Entity> NearestEntities;
        [NativeDisableParallelForRestriction] public NativeArray<C3UnitGroupKey> PartKeys;
        [NativeDisableParallelForRestriction] public NativeArray<int> PartCounts;
        [NativeDisableParallelForRestriction] public NativeArray<int> MemberParts;
        public bool GroupIds;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            int count = chunk.Count;
            NativeArray<WorldEntityOwner> owners = chunk.GetNativeArray(ref Owners);
            NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
            NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
            NativeArray<C3LifeState> lives = chunk.GetNativeArray(ref Lives);
            NativeArray<Entity> members = Side ? chunk.GetNativeArray(Entities) : default;
            var keep = new NativeArray<bool>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            int kept = 0;
            for (int index = 0; index < count; index++)
            {
                bool seen = Side
                    ? SideSees(owners[index].SlotId.Value, definitions[index], members[index], !lives.IsCreated || lives[index].IsAlive)
                    : Seen(owners[index].SlotId.Value, definitions[index], transforms[index].Position.xz,
                        !lives.IsCreated || lives[index].IsAlive);
                // A set's run takes only its members.
                if (useEnabledMask)
                    seen &= ((index < 64 ? chunkEnabledMask.ULong0 >> index : chunkEnabledMask.ULong1 >> (index - 64)) & 1) != 0;
                keep[index] = seen;
                if (seen) kept++;
            }
            if (kept == 0)
            {
                if (Terminal == C3EntityTerminal.Nearest) NearestEntities[unfilteredChunkIndex] = Entity.Null;
                if (GroupIds)
                    for (int index = 0; index < count; index++) MemberParts[BaseIndices[unfilteredChunkIndex] + index] = -1;
                return;
            }
            var stack = new NativeArray<double>(Depth * count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var keys = new NativeArray<double>(math.max(KeyCount, 1) * count, Allocator.Temp);
            int top = 0, key = 0;
            for (int at = 0; at < Code.Length; at += 2)
            {
                var op = (C3EntityOp)Code[at];
                int argument = Code[at + 1];
                int a = (top - 2) * count, b = (top - 1) * count;
                switch (op)
                {
                    case C3EntityOp.Load:
                        Load((C3EntityColumn)argument, chunk, stack.GetSubArray(top++ * count, count));
                        break;
                    case C3EntityOp.LoadField:
                        Fields.LoadField((C3EntityField)argument, chunk, stack.GetSubArray(top++ * count, count));
                        break;
                    case C3EntityOp.HasComponent:
                        Fields.HasComponent((C3EntityComponent)argument, chunk, stack.GetSubArray(top++ * count, count));
                        break;
                    case C3EntityOp.EnabledComponent:
                        Fields.EnabledComponent((C3EntityComponent)argument, chunk, stack.GetSubArray(top++ * count, count));
                        break;
                    case C3EntityOp.BufferCount:
                        Fields.BufferCount((C3EntityComponent)argument, chunk, stack.GetSubArray(top++ * count, count));
                        break;
                    case C3EntityOp.Constant:
                    {
                        double value = Constants[argument];
                        int from = top++ * count;
                        for (int index = 0; index < count; index++) stack[from + index] = value;
                        break;
                    }
                    case C3EntityOp.Negate:
                        for (int index = 0; index < count; index++) stack[b + index] = -stack[b + index];
                        break;
                    case C3EntityOp.Not:
                        for (int index = 0; index < count; index++) stack[b + index] = stack[b + index] == 0 ? 1 : 0;
                        break;
                    case C3EntityOp.Filter:
                        for (int index = 0; index < count; index++) keep[index] &= stack[b + index] != 0;
                        top--;
                        break;
                    case C3EntityOp.Key:
                        NativeArray<double>.Copy(stack, b, keys, key++ * count, count);
                        top--;
                        break;
                    default:
                        Binary(op, stack, a, b, count);
                        top--;
                        break;
                }
            }
            Finish(chunk, unfilteredChunkIndex, keep, keys, count, transforms);
        }

        private bool Seen(uint slot, C3NationUnitIndex definition, float2 at, bool alive)
        {
            if (slot == 0 || !alive || !definition.IsResolved) return false;
            return !Sight.Fogged || slot <= 63 && (Sight.Own & (1UL << (int)slot)) != 0 || Sight.Fog.IsVisible(at);
        }

        // GeometryUtility.TestPlanesAABB: outside when the box lies wholly
        // behind any plane.
        private bool InFrustum(float3 center, float3 extents)
        {
            for (int index = 0; index < Frustum.Length; index++)
            {
                float4 plane = Frustum[index];
                if (math.dot(plane.xyz, center) + plane.w + math.dot(extents, math.abs(plane.xyz)) < 0f) return false;
            }
            return true;
        }

        // As server.vision.sees: the slot's own, or what its fog group's
        // sight covers; an object vision does not track is public.
        private bool SideSees(uint slot, C3NationUnitIndex definition, Entity entity, bool alive)
        {
            if (slot == 0 || !alive || !definition.IsResolved) return false;
            return slot == Slot || !Vision.TryGetValue(entity, out C3VisionEntry entry) || (entry.VisibleTeams & 1UL << Team) != 0;
        }

        private static void Binary(C3EntityOp op, NativeArray<double> stack, int a, int b, int count)
        {
            switch (op)
            {
                case C3EntityOp.Add:
                    for (int index = 0; index < count; index++) stack[a + index] += stack[b + index];
                    break;
                case C3EntityOp.Subtract:
                    for (int index = 0; index < count; index++) stack[a + index] -= stack[b + index];
                    break;
                case C3EntityOp.Multiply:
                    for (int index = 0; index < count; index++) stack[a + index] *= stack[b + index];
                    break;
                case C3EntityOp.Divide:
                    for (int index = 0; index < count; index++) stack[a + index] /= stack[b + index];
                    break;
                case C3EntityOp.Modulo:
                    // As Luau's %: the result takes the divisor's sign.
                    for (int index = 0; index < count; index++)
                        stack[a + index] -= math.floor(stack[a + index] / stack[b + index]) * stack[b + index];
                    break;
                case C3EntityOp.Less:
                    for (int index = 0; index < count; index++) stack[a + index] = stack[a + index] < stack[b + index] ? 1 : 0;
                    break;
                case C3EntityOp.LessEqual:
                    for (int index = 0; index < count; index++) stack[a + index] = stack[a + index] <= stack[b + index] ? 1 : 0;
                    break;
                case C3EntityOp.Equal:
                    for (int index = 0; index < count; index++) stack[a + index] = stack[a + index] == stack[b + index] ? 1 : 0;
                    break;
                case C3EntityOp.And:
                    for (int index = 0; index < count; index++) stack[a + index] = stack[a + index] != 0 && stack[b + index] != 0 ? 1 : 0;
                    break;
                case C3EntityOp.Or:
                    for (int index = 0; index < count; index++) stack[a + index] = stack[a + index] != 0 || stack[b + index] != 0 ? 1 : 0;
                    break;
                case C3EntityOp.Has:
                    for (int index = 0; index < count; index++)
                        stack[a + index] = ((long)stack[a + index] & (long)stack[b + index]) != 0 ? 1 : 0;
                    break;
            }
        }

        // One column of every object in the chunk.
        internal void Load(C3EntityColumn column, in ArchetypeChunk chunk, NativeArray<double> into)
        {
            int count = chunk.Count;
            switch (column)
            {
                case C3EntityColumn.Id:
                {
                    NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                    for (int index = 0; index < count; index++) into[index] = identities[index].Id.Value;
                    return;
                }
                case C3EntityColumn.Slot:
                {
                    NativeArray<WorldEntityOwner> owners = chunk.GetNativeArray(ref Owners);
                    for (int index = 0; index < count; index++) into[index] = owners[index].SlotId.Value;
                    return;
                }
                case C3EntityColumn.Definition:
                {
                    NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                    for (int index = 0; index < count; index++) into[index] = definitions[index].Value;
                    return;
                }
                case C3EntityColumn.X or C3EntityColumn.Z:
                {
                    NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                    bool x = column == C3EntityColumn.X;
                    for (int index = 0; index < count; index++) into[index] = x ? transforms[index].Position.x : transforms[index].Position.z;
                    return;
                }
                case C3EntityColumn.Usage or C3EntityColumn.Medium or C3EntityColumn.Movement or C3EntityColumn.Capabilities:
                {
                    NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                    for (int index = 0; index < count; index++)
                    {
                        if (!definitions[index].IsResolved)
                        {
                            into[index] = -1;
                            continue;
                        }
                        ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(definitions[index].BlobArrayIndex);
                        into[index] = column switch
                        {
                            C3EntityColumn.Usage => (int)definition.Usage,
                            C3EntityColumn.Medium => (int)definition.Medium,
                            C3EntityColumn.Movement => (int)definition.MovementClassification,
                            _ => (int)definition.Capabilities
                        };
                    }
                    return;
                }
                case C3EntityColumn.Activity:
                {
                    NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                    for (int index = 0; index < count; index++) into[index] = activities.IsCreated ? (int)activities[index].Kind : 0;
                    return;
                }
                case C3EntityColumn.Squad:
                {
                    NativeArray<C3SquadRuntime> squads = chunk.GetNativeArray(ref Squads);
                    for (int index = 0; index < count; index++) into[index] = squads.IsCreated ? squads[index].SquadId : 0;
                    return;
                }
                case C3EntityColumn.Own when Side:
                {
                    NativeArray<WorldEntityOwner> owners = chunk.GetNativeArray(ref Owners);
                    for (int index = 0; index < count; index++) into[index] = owners[index].SlotId.Value == Slot ? 1 : 0;
                    return;
                }
                case C3EntityColumn.Own:
                {
                    NativeArray<C3Owner> owners = chunk.GetNativeArray(ref PickOwners);
                    for (int index = 0; index < count; index++)
                        into[index] = owners.IsCreated && owners[index].PlayerIndex == C3SelectionSystem.InterfacePlayerIndex ? 1 : 0;
                    return;
                }
                case C3EntityColumn.Group:
                {
                    NativeArray<C3Selectable> selectables = chunk.GetNativeArray(ref Selectables);
                    for (int index = 0; index < count; index++) into[index] = selectables.IsCreated ? (int)selectables[index].Group : -1;
                    return;
                }
                case C3EntityColumn.Pickable:
                {
                    // As a pick's candidates (C3SelectionPicker).
                    NativeArray<C3MapObject> mapObjects = chunk.GetNativeArray(ref MapObjects);
                    NativeArray<C3UnitActivity> activities = chunk.GetNativeArray(ref Activities);
                    bool chunkPicks = chunk.Has(ref Selectables) && mapObjects.IsCreated && !chunk.Has(ref Births);
                    for (int index = 0; index < count; index++)
                        into[index] = chunkPicks && mapObjects[index].IsPlayable != 0 &&
                                      !(activities.IsCreated && activities[index].Kind is C3UnitActivityKind.Interior or C3UnitActivityKind.LeavingInterior)
                            ? 1
                            : 0;
                    return;
                }
                case C3EntityColumn.OnScreen:
                {
                    // As a pick of a kind on screen: the pick box's bounds,
                    // grounded as drawn, against the frustum; an object with
                    // no pick box by its position.
                    NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                    NativeArray<C3Selectable> selectables = chunk.GetNativeArray(ref Selectables);
                    NativeArray<C3EntitiesGraphicsBinding> bindings = chunk.GetNativeArray(ref Bindings);
                    for (int index = 0; index < count; index++)
                    {
                        LocalTransform pose = transforms[index];
                        if (bindings.IsCreated) pose = bindings[index].GroundedTransform(pose);
                        float3 center = pose.Position, extents = 0;
                        if (selectables.IsCreated) C3SelectionRayBox.Create(selectables[index], pose).EnclosingBox(out center, out extents);
                        into[index] = Frustum.Length > 0 && InFrustum(center, extents) ? 1 : 0;
                    }
                    return;
                }
                case C3EntityColumn.Collides:
                {
                    NativeArray<C3Selectable> selectables = chunk.GetNativeArray(ref Selectables);
                    for (int index = 0; index < count; index++)
                        into[index] = selectables.IsCreated && selectables[index].CollisionDetectionEnabled != 0 ? 1 : 0;
                    return;
                }
                case C3EntityColumn.FreeLeader:
                {
                    NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                    for (int index = 0; index < count; index++) into[index] = FreeLeaders.Contains((int)definitions[index].Value) ? 1 : 0;
                    return;
                }
                case C3EntityColumn.Troop or C3EntityColumn.Roster:
                {
                    NativeArray<C3SquadRuntime> squads = chunk.GetNativeArray(ref Squads);
                    bool troop = column == C3EntityColumn.Troop;
                    for (int index = 0; index < count; index++)
                    {
                        C3SquadRuntime squad = squads.IsCreated ? squads[index] : default;
                        into[index] = squad.SquadId == 0 ? 0
                            : !troop ? squad.RosterIndex
                            : !Troops.TryGetValue(squad.FormationDefinitionId, out int units) || squad.SlotIndex < units ? 1 : 0;
                    }
                    return;
                }
                case C3EntityColumn.Queue:
                {
                    BufferAccessor<C3ProductionReplicaEntry> queues = chunk.GetBufferAccessor(ref Queues);
                    for (int index = 0; index < count; index++)
                    {
                        int queued = 0;
                        if (queues.Length != 0)
                            foreach (C3ProductionReplicaEntry entry in queues[index])
                                queued += math.max(entry.Count, entry.Repeat ? 1 : 0);
                        into[index] = queued;
                    }
                    return;
                }
                case C3EntityColumn.Producing or C3EntityColumn.Progress:
                {
                    NativeArray<C3ProductionReplicaState> productions = chunk.GetNativeArray(ref Productions);
                    bool product = column == C3EntityColumn.Producing;
                    for (int index = 0; index < count; index++)
                    {
                        C3ProductionReplicaState state = productions.IsCreated ? productions[index] : default;
                        bool making = state.QueueVisible && !state.Product.ObjectSid.IsEmpty;
                        into[index] = !making ? 0 : !product ? state.ProgressRatio : Products.TryGetValue(state.Product, out int number) ? number : 0;
                    }
                    return;
                }
            }
        }

        private void Finish(in ArchetypeChunk chunk, int chunkIndex, NativeArray<bool> keep, NativeArray<double> keys, int count,
            NativeArray<LocalTransform> transforms)
        {
            switch (Terminal)
            {
                case C3EntityTerminal.Count:
                {
                    int kept = 0;
                    for (int index = 0; index < count; index++)
                        if (keep[index]) kept++;
                    Counts[chunkIndex] = kept;
                    return;
                }
                case C3EntityTerminal.Members:
                {
                    NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                    NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                    int first = BaseIndices[chunkIndex];
                    for (int index = 0; index < count; index++)
                    {
                        Hits[first + index] = keep[index] ? entities[index] : Entity.Null;
                        HitIds[first + index] = identities[index].Id.Value;
                    }
                    return;
                }
                case C3EntityTerminal.Nearest:
                {
                    NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                    float best = float.PositiveInfinity;
                    Entity found = Entity.Null;
                    for (int index = 0; index < count; index++)
                    {
                        if (!keep[index]) continue;
                        float distance = math.distancesq(transforms[index].Position.xz, Point);
                        if (distance < best) (best, found) = (distance, entities[index]);
                    }
                    Nearest[chunkIndex] = best;
                    NearestEntities[chunkIndex] = found;
                    return;
                }
                case C3EntityTerminal.Groups:
                    Group(chunk, chunkIndex, keep, keys, count);
                    return;
            }
        }

        // The chunk's own groups, at its base index: an open-addressed table
        // over its members' keys, so a member costs a probe and no shared
        // map is touched.
        private void Group(in ArchetypeChunk chunk, int chunkIndex, NativeArray<bool> keep, NativeArray<double> keys, int count)
        {
            int first = BaseIndices[chunkIndex], parts = 0, size = math.ceilpow2(math.max(count * 2, 2));
            var table = new NativeArray<int>(size, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int slot = 0; slot < size; slot++) table[slot] = -1;
            NativeArray<WorldEntityIdentity> identities = GroupIds ? chunk.GetNativeArray(ref Identities) : default;
            for (int index = 0; index < count; index++)
            {
                if (!keep[index])
                {
                    if (GroupIds) MemberParts[first + index] = -1;
                    continue;
                }
                var group = new C3UnitGroupKey();
                for (int at = 0; at < KeyCount; at++) group.Keys[at] = keys[at * count + index];
                int probe = (int)math.hash(group.Keys) & (size - 1);
                while (table[probe] >= 0 && !PartKeys[first + table[probe]].Equals(group)) probe = (probe + 1) & (size - 1);
                int part = table[probe];
                if (part < 0)
                {
                    part = table[probe] = parts++;
                    PartKeys[first + part] = group;
                    PartCounts[first + part] = 0;
                }
                PartCounts[first + part]++;
                if (GroupIds)
                {
                    MemberParts[first + index] = first + part;
                    HitIds[first + index] = identities[index].Id.Value;
                }
            }
            Counts[chunkIndex] = parts;
        }
    }
}

namespace C3Scripting
{
    // A plan's run over a set's chunks: each chunk with the mask of the
    // set's members in it.
    [BurstCompile]
    internal struct C3EntityPlanSetJob : IJobParallelFor
    {
        public C3EntityPlanJob Plan;
        [ReadOnly] public NativeArray<ArchetypeChunk> Chunks;
        [ReadOnly] public NativeArray<v128> Masks;

        public void Execute(int index) => Plan.Execute(Chunks[index], index, true, Masks[index]);
    }
}

namespace C3Scripting
{
    // Lends a set's run where its members live: a storage lookup only a
    // system hands out. It is in no group and never updates.
    [DisableAutoCreation]
    internal partial class C3UnitPlanLookups : SystemBase
    {
        public EntityStorageInfoLookup Storage() => GetEntityStorageInfoLookup();
        public ComponentLookup<WorldEntityIdentity> EntityIds() => GetComponentLookup<WorldEntityIdentity>(true);

        protected override void OnUpdate()
        {
        }
    }
}
