// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace C3World
{
    // Packs feed batches or stored checkpoints into one value block and
    // rebuilds their packets from it.
    internal sealed class C3ReplayValueBlock
    {
        internal const int MaximumRawBytes = 64 << 20;
        // Movement keys carry no record kind byte; the locomotion state a
        // spawn holds before its key has no record kind of its own.
        internal const int MovementKind = 100;
        private const int LocomotionKind = 101;
        private const uint Magic = 0x31565343;
        private const byte ConstantColumn = 0, ChangingColumn = 2;
        private readonly IReadOnlyDictionary<string, C3WireLayout> layouts;
        private readonly C3WireOlderLayouts? older;
        private readonly Dictionary<int, LayoutPlan> plans = new();
        private readonly List<Column> columns = new();
        private readonly List<Shape> shapes = new();
        private readonly Dictionary<ulong, List<int>> shapeHashes = new();
        private readonly Dictionary<ulong, int> entityIndices = new();
        private readonly List<ulong> entityIds = new();
        private readonly List<Row> rows = new();
        private readonly List<Batch> batches = new();
        private readonly List<int> currentColumns = new();
        private readonly int cellsPerPass;
        // The columns whose cells the current pass gathers; null while the
        // first pass reads the rows and only counts each column's cells.
        private bool[]? collecting;
        private int currentEntityIndex;
        private int currentRow;
        private int nextRow;

        // cellsPerPass: how many cells encoding holds at once. A column's
        // cells are grouped whole, so columns gather in passes over the
        // batches, each holding no more than this many cells (one column at
        // least), rather than a minute of play's every value at once.
        internal C3ReplayValueBlock(IReadOnlyDictionary<string, C3WireLayout> layouts, int cellsPerPass = 4 << 20)
        {
            this.layouts = layouts;
            this.cellsPerPass = cellsPerPass;
            older = C3WireOlderLayouts.For(layouts);
        }

        internal static byte[][] Decode(byte[] bytes, ISet<int>? selected = null)
        {
            var input = new C3WireReader(bytes);
            if (input.ReadFixedUInt32() != Magic) throw Invalid();
            int batchCount = Count(ref input, Math.Min(input.RemainingBytes, 4096));
            int firstSelected = selected == null || selected.Count == 0 ? 0 : selected.Min();
            int lastSelected = selected == null ? batchCount - 1 : selected.Count == 0 ? -1 : selected.Max();
            if (firstSelected < 0 || lastSelected >= batchCount) throw Invalid();
            int[] lengths = new int[batchCount];
            int total = 0;
            for (int batch = 0; batch < batchCount; batch++)
            {
                lengths[batch] = Count(ref input, MaximumRawBytes - total);
                total += lengths[batch];
            }
            int entityCount = Count(ref input, Math.Min(input.RemainingBytes, Math.Min(total, 1000000)));
            ulong[] ids = new ulong[entityCount];
            ulong previousId = 0;
            for (int entityIndex = 0; entityIndex < ids.Length; entityIndex++)
            {
                ulong delta = input.ReadVarUInt64();
                if (delta == 0 || delta > ulong.MaxValue - previousId) throw Invalid();
                ids[entityIndex] = previousId += delta;
            }
            int columnCount = Count(ref input, Math.Min(input.RemainingBytes, Math.Min(total, 65536)));
            int[] widths = new int[columnCount];
            for (int column = 0; column < widths.Length; column++)
            {
                widths[column] = input.ReadByte();
                if (widths[column] is not (0 or 1 or 2 or 4)) throw Invalid();
            }
            int shapeCount = Count(ref input, Math.Min(input.RemainingBytes, Math.Min(total, 65536)));
            Shape[] shapes = new Shape[shapeCount];
            int shapeCells = 0;
            for (int shape = 0; shape < shapes.Length; shape++)
            {
                int kind = input.ReadByte();
                if (TypeOf(kind) == null) throw Invalid();
                int fields = Count(ref input, Math.Min(input.RemainingBytes, total - shapeCells));
                shapeCells += fields;
                int[] columns = new int[fields];
                for (int field = 0; field < fields; field++) columns[field] = Count(ref input, columnCount - 1);
                shapes[shape] = new Shape(kind, columns);
            }
            int directoryLength = Count(ref input, input.RemainingBytes);
            int literalLength = Count(ref input, Math.Min(input.RemainingBytes - directoryLength, total));
            var directory = new C3WireReader(input.ReadSpan(directoryLength));
            int literalStart = input.Offset;
            input.ReadSpan(literalLength);
            using var rows = new NativeList<Row>(directoryLength / 4, Allocator.Persistent);
            int[] occurrenceCounts = new int[columnCount];
            int[] selectedStarts = new int[columnCount];
            int[] selectedCounts = new int[columnCount];
            int[] shapeCounts = new int[shapeCount];
            var batches = new (int First, int Count, int Trailing)[batchCount];
            int[][] batchOccurrences = new int[batchCount][];
            int[] batchLiterals = new int[batchCount];
            ulong tick = 0;
            int cells = 0;
            for (int batch = 0; batch < batchCount; batch++)
            {
                int first = rows.Length;
                batchOccurrences[batch] = new int[columnCount];
                int count = Count(ref directory, Math.Min(directory.RemainingBytes / 4, lengths[batch]));
                int literalBytes = 0;
                for (int row = 0; row < count; row++)
                {
                    int gap = Count(ref directory, lengths[batch] - literalBytes);
                    literalBytes += gap;
                    int shape = Count(ref directory, shapeCount - 1);
                    int entityIndex = Count(ref directory, entityCount - 1);
                    tick = unchecked(tick + directory.ReadVarUInt64());
                    rows.AddNoResize(new Row(gap, 0, shape, entityIndex, tick));
                    cells += shapes[shape].Columns.Length;
                    if (cells > total) throw Invalid();
                    shapeCounts[shape]++;
                }
                for (int shape = 0; shape < shapeCount; shape++)
                {
                    int countInShape = shapeCounts[shape];
                    if (countInShape == 0) continue;
                    foreach (int column in shapes[shape].Columns)
                    {
                        occurrenceCounts[column] += countInShape;
                        batchOccurrences[batch][column] += countInShape;
                        if (batch < firstSelected) selectedStarts[column] += countInShape;
                        else if (batch <= lastSelected) selectedCounts[column] += countInShape;
                    }
                    shapeCounts[shape] = 0;
                }
                int trailing = Count(ref directory, lengths[batch] - literalBytes);
                batchLiterals[batch] = literalBytes + trailing;
                batches[batch] = (first, count, trailing);
            }
            directory.EnsureComplete();
            int columnStart = input.Offset;
            ReadOnlySpan<byte> columnBytes = input.ReadSpan(input.RemainingBytes);
            var columnHeaders = new C3WireReader(columnBytes);
            int[] starts = new int[columnCount];
            int[] occurrenceStarts = new int[columnCount];
            Array.Fill(occurrenceStarts, -1);
            int indexed = 0;
            ulong[] commonValues = new ulong[columnCount];
            int[] valueStarts = new int[columnCount];
            int valueCount = 0;
            bool[] constants = new bool[columnCount];
            for (int column = 0; column < columnCount; column++)
            {
                starts[column] = columnHeaders.Offset;
                byte mode = columnHeaders.ReadByte();
                if (mode == ConstantColumn)
                {
                    constants[column] = true;
                    commonValues[column] = columnHeaders.ReadVarUInt64();
                    continue;
                }
                if (mode != ChangingColumn) throw Invalid();
                int groups = Count(ref columnHeaders, occurrenceCounts[column]);
                int through = 0;
                for (int group = 0; group < groups; group++)
                {
                    columnHeaders.ReadVarUInt32();
                    through += Count(ref columnHeaders, occurrenceCounts[column] - through);
                }
                if (through != occurrenceCounts[column]) throw Invalid();
                int width = columnHeaders.ReadByte() & 127;
                if (width is < 1 or > 8) throw Invalid();
                columnHeaders.ReadSpan(checked(groups * width));
                columnHeaders.ReadSpan(2 * ((through - groups + 7) / 8));
                columnHeaders.ReadSpan(Count(ref columnHeaders, columnHeaders.RemainingBytes));
                if (selectedCounts[column] != 0)
                {
                    occurrenceStarts[column] = indexed;
                    indexed += occurrenceCounts[column];
                    valueStarts[column] = valueCount;
                    valueCount += selectedCounts[column];
                }
            }
            columnHeaders.EnsureComplete();
            int[] cursors = new int[columnCount];
            NativeArray<Row> nativeRows = rows.AsArray();
            using var occurrences = new NativeArray<int>(indexed, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            C3ReplayRowIndex.Build(nativeRows, shapes.Select(shape => shape.Columns).ToArray(), occurrenceStarts, occurrences);
            var values = new NativeArray<ulong>(valueCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            byte[][] Reconstruct()
            {
                int[] shapeStarts = new int[shapeCount + 1];
                for (int shape = 0; shape < shapeCount; shape++) shapeStarts[shape + 1] = shapeStarts[shape] + shapes[shape].Columns.Length;
                var cursorPlan = new List<C3ReplayBatchDecoder.Cursor>();
                var plan = new C3ReplayBatchDecoder.Batch[batchCount];
                for (int column = 0; column < columnCount; column++) cursors[column] = -selectedStarts[column];
                int literalOffset = 0, outputLength = 0;
                for (int batch = 0; batch < batchCount; batch++)
                {
                    bool wanted = selected == null || selected.Contains(batch);
                    var description = batches[batch];
                    int firstCursor = cursorPlan.Count;
                    for (int column = 0; column < columnCount; column++)
                    {
                        if (wanted && !constants[column] && batchOccurrences[batch][column] != 0)
                            cursorPlan.Add(new C3ReplayBatchDecoder.Cursor(column, cursors[column]));
                        cursors[column] += batchOccurrences[batch][column];
                    }
                    plan[batch] = new C3ReplayBatchDecoder.Batch(description.First, description.Count, description.Trailing,
                        literalOffset, batchLiterals[batch], wanted ? outputLength : -1, lengths[batch],
                        firstCursor, cursorPlan.Count - firstCursor);
                    if (wanted) outputLength += lengths[batch];
                    literalOffset += batchLiterals[batch];
                }
                if (literalOffset != literalLength) throw Invalid();
                using var nativeBatches = new NativeArray<C3ReplayBatchDecoder.Batch>(plan, Allocator.Persistent);
                using var nativeShapeStarts = new NativeArray<int>(shapeStarts, Allocator.Persistent);
                using var nativeShapeColumns = new NativeArray<int>(shapes.SelectMany(shape => shape.Columns).ToArray(), Allocator.Persistent);
                using var nativeKinds = new NativeArray<int>(shapes.Select(shape => shape.Kind).ToArray(), Allocator.Persistent);
                using var nativeWidths = new NativeArray<int>(widths, Allocator.Persistent);
                using var nativeIds = new NativeArray<ulong>(ids, Allocator.Persistent);
                using var nativeConstants = new NativeArray<byte>(Array.ConvertAll(constants, constant => (byte)(constant ? 1 : 0)), Allocator.Persistent);
                using var nativeCommon = new NativeArray<ulong>(commonValues, Allocator.Persistent);
                using var nativeValueStarts = new NativeArray<int>(valueStarts, Allocator.Persistent);
                using var nativeCursors = new NativeArray<int>(columnCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                using var nativeUpdates = new NativeArray<C3ReplayBatchDecoder.Cursor>(cursorPlan.ToArray(), Allocator.Persistent);
                using var nativeLiterals = new NativeArray<byte>(literalLength, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                bytes.AsSpan(literalStart, literalLength).CopyTo(nativeLiterals.AsSpan());
                using var nativeOutput = new NativeArray<byte>(outputLength, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                using var error = new NativeArray<int>(new[] { 1 }, Allocator.Persistent);
                new C3ReplayBatchDecoder
                {
                    Rows = nativeRows, Batches = nativeBatches, ShapeStarts = nativeShapeStarts,
                    ShapeColumns = nativeShapeColumns, ShapeKinds = nativeKinds, Widths = nativeWidths,
                    Ids = nativeIds, Constants = nativeConstants, CommonValues = nativeCommon,
                    ValueStarts = nativeValueStarts, Values = values, Literals = nativeLiterals,
                    Cursors = nativeCursors, CursorUpdates = nativeUpdates, Output = nativeOutput, Error = error
                }.Run();
                if (error[0] != 0) throw Invalid();
                byte[][] result = new byte[batchCount][];
                for (int batch = 0; batch < batchCount; batch++)
                {
                    if (plan[batch].Output < 0) result[batch] = Array.Empty<byte>();
                    else
                    {
                        result[batch] = new byte[lengths[batch]];
                        NativeArray<byte>.Copy(nativeOutput, plan[batch].Output, result[batch], 0, lengths[batch]);
                    }
                }
                return result;
            }
            try
            {
                void DecodeColumn(int column)
                {
                    if (constants[column] || selectedCounts[column] == 0) return;
                    var reader = new C3WireReader(bytes.AsSpan(columnStart + starts[column]));
                    ReadColumn(ref reader, occurrences.GetSubArray(occurrenceStarts[column], occurrenceCounts[column]),
                        nativeRows, entityCount, values.GetSubArray(valueStarts[column], selectedCounts[column]),
                        selectedStarts[column], selectedCounts[column]);
                }
                if (cells > 65536 && Environment.ProcessorCount > 1)
                {
                    try { Parallel.For(0, columnCount, new ParallelOptions { MaxDegreeOfParallelism = 4 }, DecodeColumn); }
                    catch (AggregateException error)
                    {
                        ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
                        throw;
                    }
                }
                else for (int column = 0; column < columnCount; column++) DecodeColumn(column);
                input.EnsureComplete();
                return Reconstruct();
            }
            finally
            {
                values.Dispose();
            }
        }

        // A counting sort of a column's cells by entity into sorted, each
        // entity's cells in recorded order. Returns how many entities have
        // cells; the group spans get each one's index, first sorted cell and
        // cell count, in entity order. counts is working space.
        private static int Group(ReadOnlySpan<Cell> cells, Span<Cell> sorted, Span<int> counts, Span<int> groupEntities,
            Span<int> groupFirsts, Span<int> groupCounts)
        {
            counts.Clear();
            foreach (Cell cell in cells) counts[cell.EntityIndex]++;
            int through = 0, groupCount = 0;
            for (int entityIndex = 0; entityIndex < counts.Length; entityIndex++)
            {
                int count = counts[entityIndex];
                if (count != 0)
                {
                    groupEntities[groupCount] = entityIndex;
                    groupFirsts[groupCount] = through;
                    groupCounts[groupCount] = count;
                    groupCount++;
                }
                counts[entityIndex] = through;
                through += count;
            }
            foreach (Cell cell in cells) sorted[counts[cell.EntityIndex]++] = cell;
            return groupCount;
        }

        private static void ReadColumn(ref C3WireReader input, NativeArray<int> occurrences, NativeArray<Row> rows, int entityCount, NativeArray<ulong> values,
            int firstSelected, int selectedCount)
        {
            if (input.ReadByte() != ChangingColumn) throw Invalid();
            int groupCount = Count(ref input, Math.Min(occurrences.Length, entityCount));
            int[] counts = new int[groupCount], entities = new int[groupCount];
            int entityIndex = 0, through = 0;
            for (int group = 0; group < groupCount; group++)
            {
                entityIndex += Count(ref input, entityCount - 1 - entityIndex);
                int count = Count(ref input, occurrences.Length - through);
                if (count == 0) throw Invalid();
                counts[group] = count;
                entities[group] = entityIndex;
                through += count;
            }
            if (through != occurrences.Length) throw Invalid();
            byte baseFormat = input.ReadByte();
            int width = baseFormat & 127;
            if (width is < 1 or > 8) throw Invalid();
            ulong[] bases = new ulong[groupCount];
            for (int plane = 0; plane < width; plane++)
                for (int group = 0; group < groupCount; group++) bases[group] |= (ulong)input.ReadByte() << (8 * plane);
            if ((baseFormat & 128) != 0)
            {
                ulong before = 0;
                for (int group = 0; group < groupCount; group++)
                    bases[group] = before = unchecked(before + (ulong)((long)(bases[group] >> 1) ^ -(long)(bases[group] & 1)));
            }
            int bitmapLength = (occurrences.Length - groupCount + 7) / 8;
            ReadOnlySpan<byte> changed = input.ReadSpan(bitmapLength);
            ReadOnlySpan<byte> choices = input.ReadSpan(bitmapLength);
            int length = Count(ref input, input.RemainingBytes);
            if (!C3ReplayColumnDecoder.Decode(rows, occurrences, entityCount, counts, entities, bases, values,
                changed, choices, input.ReadSpan(length), firstSelected, selectedCount)) throw Invalid();
        }

        private static int Count(ref C3WireReader input, int maximum)
        {
            uint value = input.ReadVarUInt32();
            if (maximum < 0 || value > maximum) throw Invalid();
            return (int)value;
        }

        private static InvalidDataException Invalid() => new("Invalid replay value block.");

        internal byte[] Encode(IReadOnlyList<byte[]> input)
        {
            var output = new C3WireWriter(4096, Allocator.Persistent);
            var literal = new C3WireWriter(4096, Allocator.Persistent);
            var directory = new C3WireWriter(4096, Allocator.Persistent);
            try
            {
                foreach (byte[] bytes in input) Parse(bytes);
                SortEntities();
                output.WriteFixedUInt32(Magic);
                output.WriteVarUInt32((uint)batches.Count);
                foreach (Batch batch in batches) output.WriteVarUInt32((uint)batch.Bytes.Length);
                output.WriteVarUInt32((uint)entityIds.Count);
                ulong previousId = 0;
                foreach (ulong id in entityIds)
                {
                    output.WriteVarUInt64(id - previousId);
                    previousId = id;
                }
                output.WriteVarUInt32((uint)columns.Count);
                foreach (Column column in columns) output.WriteByte((byte)column.Width);
                output.WriteVarUInt32((uint)shapes.Count);
                foreach (Shape shape in shapes)
                {
                    output.WriteByte((byte)shape.Kind);
                    output.WriteVarUInt32((uint)shape.Columns.Length);
                    foreach (int column in shape.Columns) output.WriteVarUInt32((uint)column);
                }
                ulong previousTick = 0;
                foreach (Batch batch in batches)
                {
                    directory.WriteVarUInt32((uint)batch.Count);
                    int previous = 0;
                    for (int index = batch.First; index < batch.First + batch.Count; index++)
                    {
                        Row row = rows[index];
                        int gap = row.Offset - previous;
                        directory.WriteVarUInt32((uint)gap);
                        directory.WriteVarUInt32((uint)row.Shape);
                        directory.WriteVarUInt32((uint)row.EntityIndex);
                        directory.WriteVarUInt64(row.Tick - previousTick);
                        previousTick = row.Tick;
                        literal.WriteBytes(batch.Bytes.AsSpan(previous, gap));
                        previous = row.Offset + row.Length;
                    }
                    int trailing = batch.Bytes.Length - previous;
                    directory.WriteVarUInt32((uint)trailing);
                    literal.WriteBytes(batch.Bytes.AsSpan(previous, trailing));
                }
                output.WriteVarUInt32((uint)directory.Length);
                output.WriteVarUInt32((uint)literal.Length);
                output.WriteBytes(directory.AsSpan());
                output.WriteBytes(literal.AsSpan());
                int longest = 0;
                foreach (Column column in columns)
                    if (!column.Constant) longest = Math.Max(longest, column.Count);
                var sorted = new Cell[longest];
                var scratch = new GroupScratch(entityIds.Count);
                collecting = new bool[columns.Count];
                for (int first = 0; first < columns.Count;)
                {
                    int end = first;
                    long cells = 0;
                    while (end < columns.Count &&
                           (end == first || columns[end].Constant || cells + columns[end].Count <= cellsPerPass))
                    {
                        if (!columns[end].Constant) cells += columns[end].Count;
                        end++;
                    }
                    if (cells != 0)
                    {
                        for (int column = first; column < end; column++)
                            if (!columns[column].Constant)
                            {
                                columns[column].Gather();
                                collecting[column] = true;
                            }
                        nextRow = 0;
                        foreach (byte[] bytes in input) Parse(bytes);
                    }
                    for (int column = first; column < end; column++)
                    {
                        WriteColumn(ref output, columns[column], sorted, scratch);
                        collecting[column] = false;
                        columns[column].Release();
                    }
                    first = end;
                }
                return output.AsSpan().ToArray();
            }
            finally { output.Dispose(); literal.Dispose(); directory.Dispose(); }
        }

        private void Parse(byte[] bytes)
        {
            int first = rows.Count;
            var packets = new C3ReplayFeedCursor(bytes);
            while (packets.MoveNext())
            {
                if (packets.Kind is not (C3ReplayRecordKind.MovementFrame or C3ReplayRecordKind.ReplicationFrame or C3ReplayRecordKind.EntitySnapshotBatch)) continue;
                ((ReadOnlySpan<byte>)bytes).Overlaps(packets.Payload, out int offset);
                var reader = new C3WireReader(packets.Payload, older);
                uint records = packets.Kind == C3ReplayRecordKind.EntitySnapshotBatch
                    ? C3SnapshotBatchHeader.Unmarshal(ref reader).Records
                    : C3FrameHeader.Unmarshal(ref reader).Records;
                for (int index = 0; index < records; index++)
                {
                    int start = reader.Offset;
                    int kind = packets.Kind == C3ReplayRecordKind.MovementFrame ? MovementKind : packets.Payload[start];
                    string type = TypeOf(kind);
                    if (type == null)
                    {
                        C3ReplicaStateRecord.Unmarshal(ref reader);
                        continue;
                    }
                    if (kind != MovementKind) reader.ReadByte();
                    C3EntityBaselineFields spawnFields = default;
                    if (kind == 1)
                    {
                        var spawn = new C3WireReader(packets.Payload.Slice(start), older);
                        spawnFields = C3ReplicaStateRecord.Unmarshal(ref spawn).Baseline.Fields;
                    }
                    ulong id = reader.ReadVarUInt64();
                    if (collecting != null) currentRow = nextRow++;
                    else
                    {
                        if (!entityIndices.TryGetValue(id, out currentEntityIndex))
                        {
                            currentEntityIndex = entityIds.Count;
                            entityIndices.Add(id, currentEntityIndex);
                            entityIds.Add(id);
                        }
                        currentRow = rows.Count;
                    }
                    currentColumns.Clear();
                    if (type.Length != 0) Plan(kind, type).Read(ref reader, kind == 1 ? 1 : 0);
                    if (kind == 1)
                    {
                        if ((spawnFields & C3EntityBaselineFields.Activity) != 0) Plan(3, TypeOf(3)).Read(ref reader);
                        if ((spawnFields & C3EntityBaselineFields.Combat) != 0) Plan(5, TypeOf(5)).Read(ref reader);
                        if ((spawnFields & C3EntityBaselineFields.Construction) != 0) Plan(9, TypeOf(9)).Read(ref reader);
                        if ((spawnFields & C3EntityBaselineFields.Cargo) != 0) Plan(12, TypeOf(12)).Read(ref reader);
                        if ((spawnFields & C3EntityBaselineFields.Movement) != 0)
                        {
                            Plan(LocomotionKind, "replicated-locomotion").Read(ref reader);
                            Plan(MovementKind, TypeOf(MovementKind)).Read(ref reader);
                        }
                    }
                    if (collecting != null) continue;
                    int shape = ShapeOf(kind);
                    rows.Add(new Row(offset + start, reader.Offset - start, shape, currentEntityIndex, packets.Tick));
                }
                reader.EnsureComplete();
            }
            if (collecting == null) batches.Add(new Batch(bytes, first, rows.Count - first));
        }

        private LayoutPlan Plan(int kind, string type)
        {
            if (!plans.TryGetValue(kind, out LayoutPlan plan)) plans.Add(kind, plan = new LayoutPlan(this, layouts[type]));
            return plan;
        }

        private void SortEntities()
        {
            int[] order = Enumerable.Range(0, entityIds.Count).OrderBy(index => entityIds[index]).ToArray();
            int[] mapped = new int[order.Length];
            ulong[] sorted = new ulong[order.Length];
            for (int index = 0; index < order.Length; index++)
            {
                mapped[order[index]] = index;
                sorted[index] = entityIds[order[index]];
            }
            for (int index = 0; index < rows.Count; index++)
            {
                Row row = rows[index];
                rows[index] = new Row(row.Offset, row.Length, row.Shape, mapped[row.EntityIndex], row.Tick);
            }
            entityIds.Clear();
            entityIds.AddRange(sorted);
        }

        private static string TypeOf(int kind) => kind switch
        {
            1 => "replicated-entity-baseline", 2 or 8 or 14 => "",
            3 => "replicated-unit-activity-step", 4 => "replicated-navigation-obstacle-state",
            5 => "replicated-combat-state", 7 => "replicated-projectile-state", 9 => "replicated-construction-state",
            10 => "replicated-surface-resource-state", 11 => "replicated-field-growth-state",
            12 => "replicated-unit-cargo-step", 13 => "replicated-ownership-state", MovementKind => "movement-key", _ => null
        };

        private int ShapeOf(int kind)
        {
            ulong hash = (ulong)kind;
            foreach (int column in currentColumns) hash = unchecked((hash ^ (uint)column) * 1099511628211UL);
            if (!shapeHashes.TryGetValue(hash, out List<int> candidates)) shapeHashes.Add(hash, candidates = new());
            foreach (int candidate in candidates)
            {
                int[] fields = shapes[candidate].Columns;
                if (shapes[candidate].Kind != kind || fields.Length != currentColumns.Count) continue;
                bool equal = true;
                for (int index = 0; index < fields.Length && equal; index++) equal &= fields[index] == currentColumns[index];
                if (equal) return candidate;
            }
            int result = shapes.Count;
            shapes.Add(new Shape(kind, currentColumns.ToArray()));
            candidates.Add(result);
            return result;
        }

        private void Add(int column, ulong value)
        {
            if (collecting == null) columns[column].Tally(value);
            // A gathering pass reads the rows the first one sorted.
            else if (collecting[column]) columns[column].Add(new Cell(rows[currentRow].EntityIndex, currentRow, value));
            currentColumns.Add(column);
        }

        private void WriteColumn(ref C3WireWriter output, Column column, Cell[] sortedBuffer, GroupScratch scratch)
        {
            if (column.Constant)
            {
                output.WriteByte(ConstantColumn);
                output.WriteVarUInt64(column.Common);
                return;
            }
            output.WriteByte(ChangingColumn);
            Span<Cell> cells = sortedBuffer.AsSpan(0, column.Count);
            int groupCount = Group(column.Cells, cells, scratch.Counts, scratch.Entities, scratch.Firsts, scratch.Sizes);
            output.WriteVarUInt32((uint)groupCount);
            int previousEntityIndex = 0;
            for (int group = 0; group < groupCount; group++)
            {
                output.WriteVarUInt32((uint)(scratch.Entities[group] - previousEntityIndex));
                output.WriteVarUInt32((uint)scratch.Sizes[group]);
                previousEntityIndex = scratch.Entities[group];
            }
            Span<ulong> bases = scratch.Bases.AsSpan(0, groupCount), differences = scratch.Differences.AsSpan(0, groupCount);
            long absoluteCost = 0, deltaCost = 0;
            ulong before = 0;
            for (int group = 0; group < groupCount; group++)
            {
                bases[group] = cells[scratch.Firsts[group]].Value;
                differences[group] = Zig(unchecked((long)(bases[group] - before)));
                absoluteCost += Bits(bases[group]);
                deltaCost += Bits(differences[group]);
                before = bases[group];
            }
            bool deltaBases = deltaCost * 8 < absoluteCost * 7;
            if (deltaBases) bases = differences;
            ulong maximum = 0;
            foreach (ulong value in bases) maximum = Math.Max(maximum, value);
            int width = 1;
            while (width < 8 && maximum >> (width * 8) != 0) width++;
            output.WriteByte((byte)(width | (deltaBases ? 128 : 0)));
            for (int plane = 0; plane < width; plane++)
                foreach (ulong value in bases) output.WriteByte((byte)(value >> (8 * plane)));
            int deltas = cells.Length - groupCount;
            byte[] choices = new byte[(deltas + 7) / 8];
            byte[] changed = new byte[choices.Length];
            var values = new C3WireWriter(Math.Max(1, deltas), Allocator.Persistent);
            try
            {
                int deltaIndex = 0;
                for (int group = 0; group < groupCount; group++)
                {
                    int first = scratch.Firsts[group], end = first + scratch.Sizes[group];
                    ulong prior = cells[first].Value, older = prior;
                    ulong priorTick = rows[cells[first].Row].Tick, olderTick = priorTick;
                    for (int index = first + 1; index < end; index++)
                    {
                        Cell cell = cells[index];
                        ulong tick = rows[cell.Row].Tick;
                        if (cell.Value == prior)
                        {
                            deltaIndex++;
                            continue;
                        }
                        changed[deltaIndex >> 3] |= (byte)(1 << (deltaIndex & 7));
                        ulong linear = Predict(prior, older, priorTick, olderTick, tick);
                        ulong difference = Zig(unchecked((long)(cell.Value - prior)));
                        ulong predicted = Zig(unchecked((long)(cell.Value - linear)));
                        bool usePrediction = Bits(predicted) < Bits(difference);
                        if (usePrediction) choices[deltaIndex >> 3] |= (byte)(1 << (deltaIndex & 7));
                        deltaIndex++;
                        values.WriteVarUInt64(usePrediction ? predicted : difference);
                        older = prior; prior = cell.Value; olderTick = priorTick; priorTick = tick;
                    }
                }
                output.WriteBytes(changed);
                output.WriteBytes(choices);
                output.WriteVarUInt32((uint)values.Length);
                output.WriteBytes(values.AsSpan());
            }
            finally { values.Dispose(); }
        }

        internal static ulong Predict(ulong prior, ulong older, ulong priorTick, ulong olderTick, ulong tick)
        {
            if (priorTick <= olderTick || tick < priorTick || tick - priorTick > int.MaxValue || priorTick - olderTick > int.MaxValue) return prior;
            long delta = unchecked((long)(prior - older));
            long elapsed = (long)(tick - priorTick);
            if (delta == long.MinValue || elapsed != 0 && Math.Abs(delta) > long.MaxValue / elapsed) return prior;
            return unchecked(prior + (ulong)(delta * elapsed / (long)(priorTick - olderTick)));
        }

        private static int Bits(ulong value) => 64 - math.lzcnt(value);

        private static ulong Zig(long value) => unchecked((ulong)((value << 1) ^ (value >> 63)));

        private sealed class LayoutPlan
        {
            private readonly C3ReplayValueBlock owner;
            private readonly FieldPlan[] fields;
            private readonly ulong[] masks;

            internal LayoutPlan(C3ReplayValueBlock owner, C3WireLayout layout)
            {
                this.owner = owner;
                fields = layout.Fields.Select(field => new FieldPlan(owner, field)).ToArray();
                masks = new ulong[fields.Length];
            }

            internal void Read(ref C3WireReader reader, int first = 0)
            {
                Array.Clear(masks, 0, masks.Length);
                for (int index = first; index < fields.Length; index++)
                {
                    FieldPlan plan = fields[index];
                    C3WireField field = plan.Field;
                    bool present = true;
                    foreach (C3WireCondition condition in field.When) present &= condition.Holds(masks[condition.Field]);
                    if (field.Encoding == C3WireEncoding.Packed)
                    {
                        C3WireCondition packing = field.When[^1];
                        ulong bits = masks[packing.Field] & packing.Value;
                        int shift = 0;
                        while (shift < 63 && (packing.Value >> shift & 1) == 0) shift++;
                        masks[index] = field.Kind == C3WireValueKind.Bool ? bits != 0 ? 1UL : 0 : bits >> shift;
                        continue;
                    }
                    if (!present) continue;
                    if (field.Role is C3WireRole.Mask or C3WireRole.Argument or C3WireRole.Rows)
                    {
                        int width = field.Role == C3WireRole.Mask ? 1 : 0;
                        ulong value = plan.Scalar(ref reader, width, 0);
                        masks[index] = value;
                        if (field.Role == C3WireRole.Rows)
                        {
                            if (value > (ulong)field.MaximumRows || value > (ulong)reader.RemainingBytes) throw new C3WireFormatException("Replay column rows exceed their bound.");
                            for (int row = 0; row < (int)value; row++) plan.Row(row).Read(ref reader);
                        }
                        continue;
                    }
                    bool exact = field.Exact.Field >= 0 && field.Exact.Holds(masks[field.Exact.Field]);
                    if (field.Quantization != C3WireQuantization.None && !exact)
                    {
                        if (field.Quantization is C3WireQuantization.Angle or C3WireQuantization.Yaw)
                            plan.Scalar(ref reader, 2, 0);
                        else for (int component = 0; component < field.Count; component++)
                            if (field.Quantization != C3WireQuantization.Planar || component != 1) plan.Scalar(ref reader, 0, component);
                        continue;
                    }
                    int scalarWidth = field.Encoding is C3WireEncoding.Var or C3WireEncoding.ZigZag ? 0 :
                        field.Encoding == C3WireEncoding.Byte ? 1 : field.Kind is C3WireValueKind.I16 or C3WireValueKind.U16 ? 2 : 4;
                    for (int component = 0; component < field.Count; component++)
                    {
                        ulong value = plan.Scalar(ref reader, scalarWidth, component);
                        masks[index] = field.Encoding == C3WireEncoding.ZigZag ? unchecked((ulong)((long)(value >> 1) ^ -(long)(value & 1))) : value;
                    }
                }
            }

            private sealed class FieldPlan
            {
                internal readonly C3WireField Field;
                private readonly C3ReplayValueBlock owner;
                private readonly int[,] columns = new int[5, 4];
                private readonly List<LayoutPlan> rows = new();

                internal FieldPlan(C3ReplayValueBlock owner, C3WireField field)
                {
                    this.owner = owner;
                    Field = field;
                    for (int width = 0; width < 5; width++) for (int component = 0; component < 4; component++) columns[width, component] = -1;
                }

                internal ulong Scalar(ref C3WireReader reader, int width, int component)
                {
                    ulong value = width switch { 0 => reader.ReadVarUInt64(), 1 => reader.ReadByte(), 2 => reader.ReadFixedUInt16(), _ => reader.ReadFixedUInt32() };
                    int column = columns[width, component];
                    if (column < 0)
                    {
                        column = owner.columns.Count;
                        owner.columns.Add(new Column(width));
                        columns[width, component] = column;
                    }
                    owner.Add(column, value);
                    return value;
                }

                internal LayoutPlan Row(int index)
                {
                    while (rows.Count <= index) rows.Add(new LayoutPlan(owner, Field.Rows));
                    return rows[index];
                }
            }
        }

        private sealed class Column
        {
            internal readonly int Width;
            internal bool Constant = true;
            internal ulong Common;
            private Cell[] cells = Array.Empty<Cell>();
            private int gathered;
            internal int Count { get; private set; }
            internal Column(int width) => Width = width;
            internal Span<Cell> Cells => cells.AsSpan(0, gathered);

            internal void Tally(ulong value)
            {
                if (Count == 0) Common = value;
                else Constant &= Common == value;
                Count++;
            }

            internal void Gather()
            {
                cells = new Cell[Count];
                gathered = 0;
            }

            internal void Add(Cell cell) => cells[gathered++] = cell;

            internal void Release()
            {
                cells = Array.Empty<Cell>();
                gathered = 0;
            }
        }

        // Per-entity working arrays for grouping columns, one set a block.
        private sealed class GroupScratch
        {
            internal readonly int[] Counts, Entities, Firsts, Sizes;
            internal readonly ulong[] Bases, Differences;

            internal GroupScratch(int entityCount)
            {
                Counts = new int[entityCount];
                Entities = new int[entityCount];
                Firsts = new int[entityCount];
                Sizes = new int[entityCount];
                Bases = new ulong[entityCount];
                Differences = new ulong[entityCount];
            }
        }

        private readonly struct Cell
        {
            internal readonly int EntityIndex, Row;
            internal readonly ulong Value;
            internal Cell(int entityIndex, int row, ulong value) { EntityIndex = entityIndex; Row = row; Value = value; }
        }
        private readonly struct Shape
        {
            internal readonly int Kind;
            internal readonly int[] Columns;
            internal Shape(int kind, int[] columns) { Kind = kind; Columns = columns; }
        }
        internal readonly struct Row
        {
            internal readonly int Offset, Length, Shape, EntityIndex;
            internal readonly ulong Tick;
            internal Row(int offset, int length, int shape, int entityIndex, ulong tick)
            { Offset = offset; Length = length; Shape = shape; EntityIndex = entityIndex; Tick = tick; }
        }
        private readonly struct Batch
        {
            internal readonly byte[] Bytes;
            internal readonly int First, Count;
            internal Batch(byte[] bytes, int first, int count) { Bytes = bytes; First = first; Count = count; }
        }
    }
}
