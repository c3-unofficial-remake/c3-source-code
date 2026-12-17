// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Entities.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3World
{
    // What a capture keeps of a component type.
    public enum C3EntityStateRule : byte
    {
        // Neither the type nor its value: the entity is restored without it.
        Skip,
        // The type, so a restored entity has it, but not its value: its
        // system rebuilds it, or the caller restores it.
        Presence,
        Value
    }

    // One component type's state over the entities of a capture that have
    // it, in entity order: whether each is enabled (enableable types only),
    // and its rows. A buffer adds each one's length and holds its elements.
    // Entity fields hold a captured entity's index + 1, or 0 for an entity
    // outside the capture.
    public sealed class C3EntityStateColumn
    {
        public C3EntityStateColumn(TypeIndex type, string name, bool values, int count, ReadOnlyMemory<byte> enabled,
            ReadOnlyMemory<int> lengths, ReadOnlyMemory<byte> data)
        {
            Type = type;
            TypeManager.TypeInfo info = TypeManager.GetTypeInfo(type);
            Name = name;
            Values = values;
            Buffer = info.Category == TypeManager.TypeCategory.BufferData;
            Enableable = TypeManager.IsEnableable(type);
            ElementSize = Buffer ? info.ElementSize : info.IsZeroSized ? 0 : info.TypeSize;
            Count = count;
            Enabled = enabled;
            Lengths = lengths;
            Data = data;
        }

        public TypeIndex Type { get; }
        public string Name { get; }
        public bool Values { get; }
        public bool Buffer { get; }
        public bool Enableable { get; }
        public int ElementSize { get; }
        public int Count { get; }
        // A capture's live in unmanaged memory its snapshot frees; a decoded
        // snapshot's in arrays.
        public ReadOnlyMemory<byte> Enabled { get; }
        public ReadOnlyMemory<int> Lengths { get; }
        public ReadOnlyMemory<byte> Data { get; }
    }

    // A captured entity set: its entities in order, each one's archetype
    // (an index into Archetypes, which list column indices) and a column
    // per type. Indices maps a captured entity, or one of the referenced
    // entities after them, to its index + 1.
    // The columns and ArchetypeOf live in Memory, unmanaged memory the
    // caller takes over and frees once it is done with them.
    public sealed class C3EntityStateCapture : IDisposable
    {
        internal C3EntityStateCapture(NativeArray<Entity> order, ReadOnlyMemory<int> archetypeOf, int[][] archetypes,
            C3EntityStateColumn[] columns, NativeParallelHashMap<Entity, int> indices, List<IDisposable> memory)
        {
            Order = order;
            ArchetypeOf = archetypeOf;
            Archetypes = archetypes;
            Columns = columns;
            Indices = indices;
            Memory = memory;
        }

        public NativeArray<Entity> Order { get; }
        public ReadOnlyMemory<int> ArchetypeOf { get; }
        public int[][] Archetypes { get; }
        public C3EntityStateColumn[] Columns { get; }
        public NativeParallelHashMap<Entity, int> Indices { get; }
        public List<IDisposable> Memory { get; }

        public void Dispose()
        {
            if (Indices.IsCreated) Indices.Dispose();
            if (Order.IsCreated) Order.Dispose();
        }
    }

    // Copies whole component state between worlds without knowing the
    // types: chunk rows raw, Entity fields remapped through the captured
    // set (TypeManager's entity offsets). A save captures with it; a
    // continued server applies it to entities of the captured archetypes.
    public static unsafe class C3EntityState
    {
        // The chunks' entities; `referenced` entities come after them in the
        // index space, so a reference to one survives without its state.
        public static C3EntityStateCapture Capture(EntityManager manager, NativeArray<ArchetypeChunk> chunks,
            Func<TypeIndex, C3EntityStateRule> rule, NativeArray<Entity> referenced)
        {
            int total = 0;
            foreach (ArchetypeChunk chunk in chunks) total += chunk.Count;
            List<IDisposable> memory = new();
            C3Memory<int> archetypeMemory = new(total);
            memory.Add(archetypeMemory);
            int* archetypeOf = archetypeMemory.Pointer;
            Dictionary<TypeIndex, Builder> builders = new();
            List<Builder> columnOrder = new();
            Dictionary<EntityArchetype, int> chunkArchetypes = new();
            Dictionary<string, int> archetypeIds = new(StringComparer.Ordinal);
            List<List<Builder>> archetypes = new();
            EntityTypeHandle entityHandle = manager.GetEntityTypeHandle();
            NativeParallelHashMap<Entity, int> indices = default;
            // Shared by every column's jobs: the chunks and each one's archetype.
            NativeArray<ArchetypeChunk> sharedChunks = new(chunks, Allocator.TempJob);
            NativeArray<int> chunkArchetype = new(chunks.Length, Allocator.TempJob);
            NativeArray<Entity> orderNative = new(total, Allocator.Persistent);
            try
            {
                List<int> archetypeEntities = new();
                int start = 0;
                for (int index = 0; index < chunks.Length; index++)
                {
                    ArchetypeChunk chunk = chunks[index];
                    if (!chunkArchetypes.TryGetValue(chunk.Archetype, out int archetype))
                    {
                        archetype = Archetype(manager, chunk.Archetype, rule, builders, columnOrder, archetypeIds,
                            archetypes);
                        chunkArchetypes.Add(chunk.Archetype, archetype);
                    }

                    while (archetypeEntities.Count <= archetype) archetypeEntities.Add(0);
                    archetypeEntities[archetype] += chunk.Count;
                    chunkArchetype[index] = archetype;
                    for (int row = 0; row < chunk.Count; row++) archetypeOf[start + row] = archetype;
                    start += chunk.Count;
                }

                for (int archetype = 0; archetype < archetypes.Count; archetype++)
                {
                    foreach (Builder builder in archetypes[archetype]) builder.Add(archetype, archetypeEntities[archetype]);
                }

                // Every column scans and copies in its own Burst jobs, all at
                // once: the main thread waits twice, not once per column.
                indices = new NativeParallelHashMap<Entity, int>(total + referenced.Length, Allocator.Persistent);
                NativeList<JobHandle> scans = new(columnOrder.Count + 1, Allocator.Temp);
                try
                {
                    scans.Add(new IndexJob
                    {
                        Chunks = sharedChunks,
                        Entities = entityHandle,
                        Order = orderNative,
                        Referenced = referenced,
                        Indices = indices
                    }.Schedule());
                    foreach (Builder builder in columnOrder)
                    {
                        scans.Add(builder.ScheduleScan(sharedChunks, chunkArchetype, archetypes.Count));
                    }

                    JobHandle.CompleteAll(scans.AsArray());
                    scans.Clear();
                    foreach (Builder builder in columnOrder)
                    {
                        scans.Add(builder.ScheduleCopy(sharedChunks, chunkArchetype, indices));
                    }
                }
                finally
                {
                    // Whatever was scheduled finishes before anything it reads goes.
                    JobHandle.CompleteAll(scans.AsArray());
                    scans.Dispose();
                }

                C3EntityStateColumn[] columns = new C3EntityStateColumn[columnOrder.Count];
                for (int index = 0; index < columns.Length; index++) columns[index] = columnOrder[index].Finish(memory);

                int[][] archetypeColumns = new int[archetypes.Count][];
                for (int index = 0; index < archetypes.Count; index++)
                {
                    archetypeColumns[index] = archetypes[index].ConvertAll(builder => builder.Index).ToArray();
                }

                C3EntityStateCapture capture = new(orderNative, archetypeMemory.Memory, archetypeColumns, columns, indices,
                    memory);
                indices = default;
                orderNative = default;
                memory = null!;
                return capture;
            }
            finally
            {
                foreach (Builder builder in columnOrder) builder.Dispose();
                if (indices.IsCreated) indices.Dispose();
                sharedChunks.Dispose();
                chunkArchetype.Dispose();
                if (orderNative.IsCreated) orderNative.Dispose();
                if (memory != null) foreach (IDisposable owned in memory) owned.Dispose();
            }
        }

        // Writes the columns onto `targets`, the captured entities' new
        // counterparts by index (with the referenced entities' after them);
        // each target already has its archetype's types. Presence columns
        // only set enabled bits. No structural change happens while it
        // writes.
        public static void Apply(EntityManager manager, Entity[] targets, int entityCount, ReadOnlySpan<int> archetypeOf,
            int[][] archetypes, IReadOnlyList<C3EntityStateColumn> columns)
        {
            int[][] present = Present(entityCount, archetypeOf, archetypes, columns);
            NativeArray<EntityStorageInfo> storage = new(entityCount, Allocator.TempJob);
            for (int index = 0; index < entityCount; index++) storage[index] = manager.GetStorageInfo(targets[index]);
            NativeArray<Entity> lookup = new(targets, Allocator.TempJob);
            try
            {
                for (int index = 0; index < columns.Count; index++)
                {
                    C3EntityStateColumn column = columns[index];
                    bool rows = column.Values && !column.Buffer && column.ElementSize != 0;
                    if (!rows && !column.Enableable && !(column.Values && column.Buffer)) continue;
                    NativeArray<int> entities = new(present[index], Allocator.TempJob);
                    NativeArray<byte> data = new(column.Values ? column.Data.Length : 0, Allocator.TempJob,
                        NativeArrayOptions.UninitializedMemory);
                    NativeArray<byte> enabled = new(column.Enableable ? column.Enabled.Length : 0, Allocator.TempJob,
                        NativeArrayOptions.UninitializedMemory);
                    try
                    {
                        if (column.Values)
                        {
                            column.Data.Span.CopyTo(data.AsSpan());
                            Remap(column.Type, column.ElementSize, data, lookup);
                        }

                        if (column.Enableable) column.Enabled.Span.CopyTo(enabled.AsSpan());
                        if (rows && (long)entities.Length * column.ElementSize != data.Length)
                        {
                            throw new ArgumentException(
                                $"The column {column.Name} holds {data.Length} bytes; its entities take " +
                                $"{(long)entities.Length * column.ElementSize}.");
                        }

                        if (column.Enableable && enabled.Length != entities.Length)
                            throw new ArgumentException($"The column {column.Name} holds the wrong number of enabled bits.");
                        if (column.Values && column.Buffer) ApplyBuffers(manager, storage, present[index], column, data);
                        if (!rows && !column.Enableable) continue;
                        new ApplyRowsJob
                        {
                            Entities = entities,
                            Storage = storage,
                            Handle = manager.GetDynamicComponentTypeHandle(ComponentType.ReadWrite(column.Type)),
                            Data = data,
                            Enabled = enabled,
                            ElementSize = rows ? column.ElementSize : 0
                        }.Run();
                    }
                    finally
                    {
                        entities.Dispose();
                        data.Dispose();
                        enabled.Dispose();
                    }
                }
            }
            finally
            {
                storage.Dispose();
                lookup.Dispose();
            }
        }

        // A column's rows, one copy per run of its entities that sit next to
        // each other in a chunk (every chunk of the entities a restore
        // created), and its enabled bits.
        [BurstCompile]
        private struct ApplyRowsJob : IJob
        {
            [ReadOnly] public NativeArray<int> Entities;
            [ReadOnly] public NativeArray<EntityStorageInfo> Storage;
            public DynamicComponentTypeHandle Handle;
            [ReadOnly] public NativeArray<byte> Data;
            [ReadOnly] public NativeArray<byte> Enabled;
            // 0 for a column without rows to copy.
            public int ElementSize;

            public void Execute()
            {
                byte* source = (byte*)Data.GetUnsafeReadOnlyPtr();
                for (int at = 0; at < Entities.Length;)
                {
                    EntityStorageInfo info = Storage[Entities[at]];
                    int run = 1;
                    while (at + run < Entities.Length && Storage[Entities[at + run]].Chunk == info.Chunk &&
                           Storage[Entities[at + run]].IndexInChunk == info.IndexInChunk + run)
                    {
                        run++;
                    }

                    if (ElementSize != 0)
                    {
                        byte* rows = (byte*)info.Chunk.GetDynamicComponentDataArrayReinterpret<byte>(ref Handle, ElementSize)
                            .GetUnsafePtr();
                        UnsafeUtility.MemCpy(rows + (long)info.IndexInChunk * ElementSize, source + (long)at * ElementSize,
                            (long)run * ElementSize);
                    }

                    for (int each = 0; each < run && Enabled.Length != 0; each++)
                        info.Chunk.SetComponentEnabled(ref Handle, info.IndexInChunk + each, Enabled[at + each] != 0);
                    at += run;
                }
            }
        }

        // Each column's entities, in entity order.
        private static int[][] Present(int entityCount, ReadOnlySpan<int> archetypeOf, int[][] archetypes,
            IReadOnlyList<C3EntityStateColumn> columns)
        {
            int[][] present = new int[columns.Count][];
            int[] filled = new int[columns.Count];
            for (int index = 0; index < columns.Count; index++) present[index] = new int[columns[index].Count];
            for (int entity = 0; entity < entityCount; entity++)
            {
                foreach (int column in archetypes[archetypeOf[entity]])
                {
                    if (filled[column] == present[column].Length)
                    {
                        throw new ArgumentException($"More entities have {columns[column].Name} than its column holds.");
                    }

                    present[column][filled[column]++] = entity;
                }
            }

            for (int index = 0; index < columns.Count; index++)
            {
                if (filled[index] != present[index].Length)
                {
                    throw new ArgumentException($"The column {columns[index].Name} holds more entities than have it.");
                }
            }

            return present;
        }

        private static int Archetype(EntityManager manager, EntityArchetype chunkArchetype,
            Func<TypeIndex, C3EntityStateRule> rule,
            Dictionary<TypeIndex, Builder> builders, List<Builder> columnOrder, Dictionary<string, int> archetypeIds,
            List<List<Builder>> archetypes)
        {
            List<Builder> kept = new();
            using NativeArray<ComponentType> types = chunkArchetype.GetComponentTypes(Allocator.Temp);
            foreach (ComponentType type in types)
            {
                C3EntityStateRule kind = rule(type.TypeIndex);
                if (kind == C3EntityStateRule.Skip) continue;
                if (!builders.TryGetValue(type.TypeIndex, out Builder builder))
                {
                    builder = new Builder(manager, type.TypeIndex, kind == C3EntityStateRule.Value, columnOrder.Count);
                    builders.Add(type.TypeIndex, builder);
                    columnOrder.Add(builder);
                }

                kept.Add(builder);
            }

            kept.Sort((left, right) => left.Index.CompareTo(right.Index));
            string key = string.Join(",", kept.ConvertAll(builder => builder.Index));
            if (!archetypeIds.TryGetValue(key, out int id))
            {
                id = archetypes.Count;
                archetypeIds.Add(key, id);
                archetypes.Add(kept);
            }

            return id;
        }

        private static void ApplyBuffers(EntityManager manager, NativeArray<EntityStorageInfo> storage, int[] present,
            C3EntityStateColumn column, NativeArray<byte> data)
        {
            DynamicComponentTypeHandle handle = manager.GetDynamicComponentTypeHandle(ComponentType.ReadWrite(column.Type));
            byte* source = (byte*)data.GetUnsafeReadOnlyPtr();
            long offset = 0;
            ReadOnlySpan<int> lengths = column.Lengths.Span;
            for (int at = 0; at < present.Length; at++)
            {
                EntityStorageInfo info = storage[present[at]];
                int length = lengths[at];
                int bytes = length * column.ElementSize;
                if (length < 0 || offset + bytes > data.Length)
                {
                    throw new ArgumentException($"The column {column.Name} runs past its data.");
                }

                UnsafeUntypedBufferAccessor buffers = info.Chunk.GetUntypedBufferAccessor(ref handle);
                buffers.ResizeUninitialized(info.IndexInChunk, length);
                UnsafeUtility.MemCpy(buffers.GetUnsafePtr(info.IndexInChunk), source + offset, bytes);
                offset += bytes;
            }

            if (offset != data.Length)
            {
                throw new ArgumentException($"The column {column.Name} holds {data.Length} bytes; its entities take {offset}.");
            }
        }

        // Where a type's Entity fields sit in its row or element.
        public static int[] EntityOffsets(TypeIndex type)
        {
            TypeManager.EntityOffsetInfo* offsets = TypeManager.GetEntityOffsets(type, out int count);
            int[] result = new int[count];
            for (int index = 0; index < count; index++) result[index] = offsets[index].Offset;
            return result;
        }

        // Rows with Entity fields at `offsets`, to snapshot indices (index + 1
        // in Entity.Index, 0 outside the snapshot) or back, in Burst.
        // The most elements any entity's buffer of `type` holds, in Burst.
        internal static int LongestBuffer(EntityManager manager, TypeIndex type)
        {
            using EntityQuery query = manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly(type) },
                Options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab
            });
            using NativeReference<int> longest = new(0, Allocator.TempJob);
            new LongestBufferJob
            {
                Handle = manager.GetDynamicComponentTypeHandle(ComponentType.ReadOnly(type)),
                Longest = longest
            }.Run(query);
            return longest.Value;
        }

        [BurstCompile]
        private struct LongestBufferJob : IJobChunk
        {
            [ReadOnly] public DynamicComponentTypeHandle Handle;
            public NativeReference<int> Longest;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                UnsafeUntypedBufferAccessor buffers = chunk.GetUntypedBufferAccessor(ref Handle);
                int longest = Longest.Value;
                for (int row = 0; row < chunk.Count; row++)
                {
                    buffers.GetUnsafeReadOnlyPtrAndLength(row, out int length);
                    longest = math.max(longest, length);
                }

                Longest.Value = longest;
            }
        }

        internal static void RemapRows(byte* rows, int length, int stride, int[] offsets,
            NativeParallelHashMap<Entity, int> indices, Entity[]? targets)
        {
            if (offsets.Length == 0 || length == 0) return;
            NativeArray<int> fieldOffsets = new(offsets, Allocator.TempJob);
            NativeParallelHashMap<Entity, int> noIndices = indices.IsCreated
                ? default
                : new NativeParallelHashMap<Entity, int>(0, Allocator.TempJob);
            NativeArray<Entity> lookup = new(targets ?? Array.Empty<Entity>(), Allocator.TempJob);
            try
            {
                new RemapJob
                {
                    Data = rows,
                    Length = length,
                    Stride = stride,
                    Offsets = fieldOffsets,
                    Indices = indices.IsCreated ? indices : noIndices,
                    Targets = lookup,
                    ToTargets = targets != null
                }.Run();
            }
            finally
            {
                fieldOffsets.Dispose();
                lookup.Dispose();
                if (noIndices.IsCreated) noIndices.Dispose();
            }
        }

        // Back to entities, in a Burst job over every Entity field.
        private static void Remap(TypeIndex type, int stride, NativeArray<byte> data, NativeArray<Entity> targets)
        {
            TypeManager.EntityOffsetInfo* offsets = TypeManager.GetEntityOffsets(type, out int offsetCount);
            if (offsetCount == 0 || stride == 0 || data.Length == 0) return;
            NativeArray<int> fieldOffsets = new(offsetCount, Allocator.TempJob);
            // A job's containers must all exist, the unused direction's too.
            NativeParallelHashMap<Entity, int> noIndices = new(0, Allocator.TempJob);
            try
            {
                for (int index = 0; index < offsetCount; index++) fieldOffsets[index] = offsets[index].Offset;
                new RemapJob
                {
                    Data = (byte*)data.GetUnsafePtr(),
                    Length = data.Length,
                    Stride = stride,
                    Offsets = fieldOffsets,
                    Indices = noIndices,
                    Targets = targets,
                    ToTargets = true
                }.Run();
            }
            finally
            {
                fieldOffsets.Dispose();
                noIndices.Dispose();
            }
        }

        // A column in two job passes over its chunks: its enabled bits and
        // buffer lengths first, then its rows straight into its own array,
        // remapped in place. The arrays stay pinned while the jobs run.
        private sealed class Builder : IDisposable
        {
            private readonly TypeIndex type;
            private readonly bool values;
            private readonly bool enableable;
            private readonly bool buffer;
            private readonly int elementSize;
            private readonly List<int> holders = new();
            private int count;
            // One handle for every chunk: nothing changes structurally while
            // a capture runs.
            private readonly DynamicComponentTypeHandle handle;
            private NativeArray<bool> archetypeHolds;
            private NativeReference<long> bytes;
            private NativeArray<int> fieldOffsets;
            private NativeArray<Entity> noTargets;
            private C3Memory<byte>? enabled;
            private C3Memory<int>? lengths;
            private C3Memory<byte>? data;

            public Builder(EntityManager manager, TypeIndex type, bool values, int index)
            {
                handle = manager.GetDynamicComponentTypeHandle(ComponentType.ReadOnly(type));
                this.type = type;
                TypeManager.TypeInfo info = TypeManager.GetTypeInfo(type);
                buffer = info.Category == TypeManager.TypeCategory.BufferData;
                elementSize = buffer ? info.ElementSize : info.IsZeroSized ? 0 : info.TypeSize;
                this.values = values;
                enableable = TypeManager.IsEnableable(type);
                Index = index;
            }

            public int Index { get; }

            // An archetype that has the type, and how many entities it holds.
            public void Add(int archetype, int entities)
            {
                holders.Add(archetype);
                count += entities;
            }

            public JobHandle ScheduleScan(NativeArray<ArchetypeChunk> chunks, NativeArray<int> chunkArchetype,
                int archetypeCount)
            {
                archetypeHolds = new NativeArray<bool>(archetypeCount, Allocator.TempJob);
                foreach (int archetype in holders) archetypeHolds[archetype] = true;
                bytes = new NativeReference<long>(Allocator.TempJob);
                if (enableable) enabled = new C3Memory<byte>(count);
                if (values && buffer) lengths = new C3Memory<int>(count);
                if (!values && !enableable) return default;
                return new ScanJob
                {
                    Chunks = chunks,
                    ChunkArchetype = chunkArchetype,
                    Holds = archetypeHolds,
                    Handle = handle,
                    Enabled = enabled != null ? enabled.Pointer : null,
                    Lengths = lengths != null ? lengths.Pointer : null,
                    ElementSize = elementSize,
                    Values = values,
                    Bytes = bytes
                }.Schedule();
            }

            public JobHandle ScheduleCopy(NativeArray<ArchetypeChunk> chunks, NativeArray<int> chunkArchetype,
                NativeParallelHashMap<Entity, int> indices)
            {
                if (!values || bytes.Value == 0) return default;
                data = new C3Memory<byte>(checked((int)bytes.Value));
                byte* destination = data.Pointer;
                JobHandle copied = new CopyJob
                {
                    Chunks = chunks,
                    ChunkArchetype = chunkArchetype,
                    Holds = archetypeHolds,
                    Handle = handle,
                    Destination = destination,
                    ElementSize = elementSize,
                    Buffer = buffer
                }.Schedule();
                int[] offsets = EntityOffsets(type);
                if (offsets.Length == 0 || elementSize == 0) return copied;
                fieldOffsets = new NativeArray<int>(offsets, Allocator.TempJob);
                noTargets = new NativeArray<Entity>(0, Allocator.TempJob);
                return new RemapJob
                {
                    Data = destination,
                    Length = data.Length,
                    Stride = elementSize,
                    Offsets = fieldOffsets,
                    Indices = indices,
                    Targets = noTargets,
                    ToTargets = false
                }.Schedule(copied);
            }

            // The column, its memory handed to `owner`.
            public C3EntityStateColumn Finish(List<IDisposable> owner)
            {
                C3EntityStateColumn column = new(type, TypeManager.GetType(type).FullName!, values,
                    count, enabled?.Memory ?? default, lengths?.Memory ?? default, data?.Memory ?? default);
                foreach (IDisposable memory in new IDisposable?[] { enabled, lengths, data })
                {
                    if (memory != null) owner.Add(memory);
                }

                enabled = null;
                lengths = null;
                data = null;
                return column;
            }

            public void Dispose()
            {
                enabled?.Dispose();
                lengths?.Dispose();
                data?.Dispose();
                if (archetypeHolds.IsCreated) archetypeHolds.Dispose();
                if (bytes.IsCreated) bytes.Dispose();
                if (fieldOffsets.IsCreated) fieldOffsets.Dispose();
                if (noTargets.IsCreated) noTargets.Dispose();
            }
        }

        // The captured entities in order, and their indices.
        [BurstCompile]
        private struct IndexJob : IJob
        {
            [ReadOnly] public NativeArray<ArchetypeChunk> Chunks;
            [ReadOnly, NativeDisableContainerSafetyRestriction] public EntityTypeHandle Entities;
            public NativeArray<Entity> Order;
            [ReadOnly] public NativeArray<Entity> Referenced;
            public NativeParallelHashMap<Entity, int> Indices;

            public void Execute()
            {
                int at = 0;
                for (int chunk = 0; chunk < Chunks.Length; chunk++)
                {
                    NativeArray<Entity> entities = Chunks[chunk].GetNativeArray(Entities);
                    NativeArray<Entity>.Copy(entities, 0, Order, at, entities.Length);
                    at += entities.Length;
                }

                for (int index = 0; index < Order.Length; index++) Indices.Add(Order[index], index + 1);
                for (int index = 0; index < Referenced.Length; index++)
                {
                    Indices.TryAdd(Referenced[index], Order.Length + index + 1);
                }
            }
        }

        // A column's enabled bits, buffer lengths and byte count.
        [BurstCompile]
        private struct ScanJob : IJob
        {
            [ReadOnly] public NativeArray<ArchetypeChunk> Chunks;
            [ReadOnly] public NativeArray<int> ChunkArchetype;
            [ReadOnly] public NativeArray<bool> Holds;
            // Read only; the capture completes every job before anything writes.
            [ReadOnly, NativeDisableContainerSafetyRestriction] public DynamicComponentTypeHandle Handle;
            [NativeDisableUnsafePtrRestriction] public byte* Enabled;
            [NativeDisableUnsafePtrRestriction] public int* Lengths;
            public int ElementSize;
            public bool Values;
            public NativeReference<long> Bytes;

            public void Execute()
            {
                long total = 0;
                int at = 0;
                for (int index = 0; index < Chunks.Length; index++)
                {
                    if (!Holds[ChunkArchetype[index]]) continue;
                    ArchetypeChunk chunk = Chunks[index];
                    if (Enabled != null)
                    {
                        v128 bits = chunk.GetEnableableBits(ref Handle);
                        for (int row = 0; row < chunk.Count; row++)
                        {
                            ulong word = row < 64 ? bits.ULong0 : bits.ULong1;
                            Enabled[at + row] = (byte)((word >> (row & 63)) & 1);
                        }
                    }

                    if (Lengths != null)
                    {
                        UnsafeUntypedBufferAccessor buffers = chunk.GetUntypedBufferAccessor(ref Handle);
                        for (int row = 0; row < chunk.Count; row++)
                        {
                            int length = buffers.GetBufferLength(row);
                            Lengths[at + row] = length;
                            total += (long)length * ElementSize;
                        }
                    }
                    else if (Values)
                    {
                        total += (long)chunk.Count * ElementSize;
                    }

                    at += chunk.Count;
                }

                Bytes.Value = total;
            }
        }

        // A column's rows, chunk after chunk, into one array.
        [BurstCompile]
        private struct CopyJob : IJob
        {
            [ReadOnly] public NativeArray<ArchetypeChunk> Chunks;
            [ReadOnly] public NativeArray<int> ChunkArchetype;
            [ReadOnly] public NativeArray<bool> Holds;
            // Read only; the capture completes every job before anything writes.
            [ReadOnly, NativeDisableContainerSafetyRestriction] public DynamicComponentTypeHandle Handle;
            [NativeDisableUnsafePtrRestriction] public byte* Destination;
            public int ElementSize;
            public bool Buffer;

            public void Execute()
            {
                long offset = 0;
                for (int index = 0; index < Chunks.Length; index++)
                {
                    if (!Holds[ChunkArchetype[index]]) continue;
                    ArchetypeChunk chunk = Chunks[index];
                    if (Buffer)
                    {
                        UnsafeUntypedBufferAccessor buffers = chunk.GetUntypedBufferAccessor(ref Handle);
                        for (int row = 0; row < chunk.Count; row++)
                        {
                            byte* elements = (byte*)buffers.GetUnsafeReadOnlyPtrAndLength(row, out int length);
                            UnsafeUtility.MemCpy(Destination + offset, elements, (long)length * ElementSize);
                            offset += (long)length * ElementSize;
                        }
                    }
                    else
                    {
                        NativeArray<byte> rows = chunk.GetDynamicComponentDataArrayReinterpret<byte>(ref Handle, ElementSize);
                        UnsafeUtility.MemCpy(Destination + offset, rows.GetUnsafeReadOnlyPtr(), rows.Length);
                        offset += rows.Length;
                    }
                }
            }
        }

        // To captured indices (with `Indices`) or back to entities (with
        // `Targets`), over every Entity field of a column's rows.
        [BurstCompile]
        private struct RemapJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public byte* Data;
            public int Length;
            public int Stride;
            [ReadOnly] public NativeArray<int> Offsets;
            [ReadOnly] public NativeParallelHashMap<Entity, int> Indices;
            [ReadOnly] public NativeArray<Entity> Targets;
            public bool ToTargets;

            public void Execute()
            {
                byte* bytes = Data;
                int count = Length / Stride;
                for (int element = 0; element < count; element++)
                {
                    for (int field = 0; field < Offsets.Length; field++)
                    {
                        Entity* entity = (Entity*)(bytes + (long)element * Stride + Offsets[field]);
                        if (ToTargets)
                        {
                            int index = entity->Index;
                            *entity = index > 0 && index <= Targets.Length ? Targets[index - 1] : Entity.Null;
                        }
                        else
                        {
                            *entity = Indices.TryGetValue(*entity, out int index)
                                ? new Entity { Index = index, Version = 0 }
                                : Entity.Null;
                        }
                    }
                }
            }
        }
    }
}
