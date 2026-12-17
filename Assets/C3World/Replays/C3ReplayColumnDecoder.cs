// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace C3World
{
    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    internal struct C3ReplayColumnDecoder : IJob
    {
        [ReadOnly] private NativeArray<C3ReplayValueBlock.Row> rows;
        [ReadOnly] private NativeArray<int> occurrences;
        private NativeArray<int> offsets;
        private NativeArray<int> order;
        [ReadOnly] private NativeArray<int> counts;
        [ReadOnly] private NativeArray<int> entities;
        [ReadOnly] private NativeArray<ulong> bases;
        // Column slices never overlap; reconstruction waits for every decoder.
        [NativeDisableContainerSafetyRestriction] private NativeArray<ulong> values;
        [ReadOnly] private NativeArray<byte> changed;
        [ReadOnly] private NativeArray<byte> choices;
        [ReadOnly] private NativeArray<byte> residuals;
        private NativeArray<int> error;
        private int occurrenceCount, entityCount, groupCount, residualLength;
        private int firstSelected, selectedCount, residualOffset;

        internal static bool Decode(NativeArray<C3ReplayValueBlock.Row> rows, NativeArray<int> occurrences, int entityCount,
            int[] counts, int[] entities, ulong[] bases, NativeArray<ulong> values, ReadOnlySpan<byte> changed,
            ReadOnlySpan<byte> choices, ReadOnlySpan<byte> residuals, int firstSelected, int selectedCount)
        {
            using var offsets = new NativeArray<int>(entityCount, Allocator.Persistent);
            using var order = new NativeArray<int>(occurrences.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            using var nativeCounts = new NativeArray<int>(counts, Allocator.Persistent);
            using var nativeEntities = new NativeArray<int>(entities, Allocator.Persistent);
            using var nativeBases = new NativeArray<ulong>(bases, Allocator.Persistent);
            using var nativeChanged = new NativeArray<byte>(changed.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            using var nativeChoices = new NativeArray<byte>(choices.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            using var nativeResiduals = new NativeArray<byte>(residuals.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            changed.CopyTo(nativeChanged.AsSpan());
            choices.CopyTo(nativeChoices.AsSpan());
            residuals.CopyTo(nativeResiduals.AsSpan());
            using var error = new NativeArray<int>(new[] { 1 }, Allocator.Persistent);
            new C3ReplayColumnDecoder
            {
                rows = rows, occurrences = occurrences, offsets = offsets, order = order,
                counts = nativeCounts, entities = nativeEntities, bases = nativeBases, values = values,
                changed = nativeChanged, choices = nativeChoices, residuals = nativeResiduals, error = error,
                occurrenceCount = occurrences.Length, entityCount = entityCount,
                groupCount = counts.Length, residualLength = residuals.Length,
                firstSelected = firstSelected, selectedCount = selectedCount
            }.Run();
            return error[0] == 0;
        }

        public void Execute()
        {
            for (int entity = 0; entity < entityCount; entity++) offsets[entity] = 0;
            for (int index = 0; index < occurrenceCount; index++) offsets[rows[occurrences[index]].EntityIndex]++;
            int through = 0;
            for (int entity = 0; entity < entityCount; entity++)
            {
                int count = offsets[entity];
                offsets[entity] = through;
                through += count;
            }
            for (int index = 0; index < occurrenceCount; index++)
                order[offsets[rows[occurrences[index]].EntityIndex]++] = index;

            int deltaIndex = 0;
            int lastSelected = firstSelected + selectedCount;
            through = 0;
            for (int group = 0; group < groupCount; group++)
            {
                int count = counts[group];
                int end = through + count;
                int entity = entities[group];
                if (rows[occurrences[order[through]]].EntityIndex != entity ||
                    rows[occurrences[order[end - 1]]].EntityIndex != entity ||
                    end < occurrenceCount && rows[occurrences[order[end]]].EntityIndex == entity)
                {
                    error[0] = 1;
                    return;
                }
                ulong prior = bases[group], older = prior;
                int first = order[through];
                ulong priorTick = rows[occurrences[first]].Tick, olderTick = priorTick;
                if (first >= firstSelected && first < lastSelected) values[first - firstSelected] = prior;
                bool outside = first >= lastSelected || order[end - 1] < firstSelected;
                for (int index = through + 1; index < end; index++)
                {
                    int cell = order[index];
                    bool hasResidual = (changed[deltaIndex >> 3] & 1 << (deltaIndex & 7)) != 0;
                    bool prediction = (choices[deltaIndex >> 3] & 1 << (deltaIndex & 7)) != 0;
                    deltaIndex++;
                    ulong residual = 0;
                    if (hasResidual && !ReadResidual(out residual))
                    {
                        error[0] = 1;
                        return;
                    }
                    if (outside || cell >= lastSelected) continue;
                    if (!hasResidual)
                    {
                        if (cell >= firstSelected) values[cell - firstSelected] = prior;
                        continue;
                    }
                    ulong tick = rows[occurrences[cell]].Tick;
                    ulong basis = prediction ? C3ReplayValueBlock.Predict(prior, older, priorTick, olderTick, tick) : prior;
                    ulong value = unchecked(basis + (ulong)((long)(residual >> 1) ^ -(long)(residual & 1)));
                    if (cell >= firstSelected) values[cell - firstSelected] = value;
                    older = prior; prior = value; olderTick = priorTick; priorTick = tick;
                }
                through = end;
            }
            if (residualOffset == residualLength) error[0] = 0;
        }

        private bool ReadResidual(out ulong value)
        {
            value = 0;
            for (int index = 0; index < 10; index++)
            {
                if (residualOffset == residualLength) return false;
                byte next = residuals[residualOffset++];
                if (index == 9 && next > 1) return false;
                value |= (ulong)(next & 127) << (index * 7);
                if (next < 128) return true;
            }
            return false;
        }
    }

    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    internal struct C3ReplayRowIndex : IJob
    {
        [ReadOnly] private NativeArray<C3ReplayValueBlock.Row> rows;
        [ReadOnly] private NativeArray<int> starts;
        [ReadOnly] private NativeArray<int> columns;
        private NativeArray<int> cursors;
        private NativeArray<int> occurrences;

        internal static void Build(NativeArray<C3ReplayValueBlock.Row> rows, int[][] shapes,
            int[] columnStarts, NativeArray<int> occurrences)
        {
            int[] starts = new int[shapes.Length + 1];
            for (int index = 0; index < shapes.Length; index++) starts[index + 1] = starts[index] + shapes[index].Length;
            int[] columns = new int[starts[^1]];
            for (int index = 0; index < shapes.Length; index++) shapes[index].CopyTo(columns, starts[index]);
            using var nativeStarts = new NativeArray<int>(starts, Allocator.Persistent);
            using var nativeColumns = new NativeArray<int>(columns, Allocator.Persistent);
            using var cursors = new NativeArray<int>(columnStarts, Allocator.Persistent);
            new C3ReplayRowIndex
            {
                rows = rows, starts = nativeStarts, columns = nativeColumns,
                cursors = cursors, occurrences = occurrences
            }.Run();
        }

        public void Execute()
        {
            for (int row = 0; row < rows.Length; row++)
            {
                int shape = rows[row].Shape;
                for (int field = starts[shape]; field < starts[shape + 1]; field++)
                {
                    int column = columns[field];
                    int cursor = cursors[column];
                    if (cursor < 0) continue;
                    occurrences[cursor] = row;
                    cursors[column] = cursor + 1;
                }
            }
        }
    }
}
