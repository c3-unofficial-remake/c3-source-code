// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using static C3Gameplay.C3UnitSpatialIndex;

namespace C3Gameplay
{
    // Fine cells by key. A cell's set lives at a stable index, so a batch of
    // moves can rewrite many cells' sets at once without changing the map.
    internal struct C3UnitSpatialCells : IDisposable
    {
        internal NativeParallelHashMap<long, int> Indices;
        internal NativeList<C3CollisionEntitySet> Sets;

        public C3UnitSpatialCells(int capacity)
        {
            Indices = new NativeParallelHashMap<long, int>(capacity, Allocator.Persistent);
            Sets = new NativeList<C3CollisionEntitySet>(capacity, Allocator.Persistent);
        }

        public bool TryGetValue(long key, out C3CollisionEntitySet set)
        {
            if (Indices.TryGetValue(key, out int index))
            {
                set = Sets[index];
                return true;
            }
            set = default;
            return false;
        }

        public int GetOrAdd(long key)
        {
            if (Indices.TryGetValue(key, out int index)) return index;
            index = Sets.Length;
            if (index == Indices.Capacity) Indices.Capacity *= 2;
            Indices.Add(key, index);
            Sets.Add(new C3CollisionEntitySet(4));
            return index;
        }

        public void Dispose()
        {
            foreach (C3CollisionEntitySet set in Sets) set.Dispose();
            Indices.Dispose();
            Sets.Dispose();
        }
    }

    // Coarse cells backed by dense lists: O(1) cell counts, O(1) direct
    // indexed scans, and order-preserving removals so reverse scans iterate
    // members newest-first.
    internal struct C3UnitSpatialTargetCells : IDisposable
    {
        internal NativeParallelHashMap<int2, int> Indices;
        internal NativeList<UnsafeList<C3UnitSpatialTarget>> Lists;

        public C3UnitSpatialTargetCells(int capacity)
        {
            Indices = new NativeParallelHashMap<int2, int>(capacity, Allocator.Persistent);
            Lists = new NativeList<UnsafeList<C3UnitSpatialTarget>>(capacity, Allocator.Persistent);
        }

        public bool TryGetCell(int2 cell, out UnsafeList<C3UnitSpatialTarget> list)
        {
            if (Indices.TryGetValue(cell, out int index))
            {
                list = Lists[index];
                return list.Length != 0;
            }
            list = default;
            return false;
        }

        public int Add(int2 cell, C3UnitSpatialTarget target)
        {
            if (!Indices.TryGetValue(cell, out int index))
            {
                index = Lists.Length;
                if (index == Indices.Capacity) Indices.Capacity = math.max(index + 1, Indices.Capacity * 2);
                Indices.Add(cell, index);
                Lists.Add(new UnsafeList<C3UnitSpatialTarget>(8, Allocator.Persistent));
            }
            UnsafeList<C3UnitSpatialTarget> list = Lists[index];
            int slot = list.Length;
            list.Add(target);
            Lists[index] = list;
            return slot;
        }

        public UnsafeList<C3UnitSpatialTarget> RemoveAt(int2 cell, int slot)
        {
            int index = Indices[cell];
            UnsafeList<C3UnitSpatialTarget> list = Lists[index];
            int last = list.Length - 1;
            for (int i = slot; i < last; i++)
                list[i] = list[i + 1];
            list.Length = last;
            Lists[index] = list;
            return list;
        }

        public bool RemoveEntity(int2 cell, Entity entity, out UnsafeList<C3UnitSpatialTarget> list, out int removedSlot)
        {
            list = default;
            removedSlot = -1;
            if (!Indices.TryGetValue(cell, out int index)) return false;
            list = Lists[index];
            for (int slot = 0; slot < list.Length; slot++)
            {
                if (list[slot].Entity != entity) continue;
                int last = list.Length - 1;
                for (int i = slot; i < last; i++)
                    list[i] = list[i + 1];
                list.Length = last;
                Lists[index] = list;
                removedSlot = slot;
                return true;
            }
            return false;
        }

        public void Dispose()
        {
            for (int index = 0; index < Lists.Length; index++)
                Lists[index].Dispose();
            Indices.Dispose();
            Lists.Dispose();
        }

        public Enumerator GetEnumerator() => new(Lists);

        public struct Enumerator
        {
            private readonly NativeList<UnsafeList<C3UnitSpatialTarget>> lists;
            private int listIndex;
            private int itemIndex;

            public Enumerator(NativeList<UnsafeList<C3UnitSpatialTarget>> lists)
            {
                this.lists = lists;
                listIndex = 0;
                itemIndex = lists.Length > 0 ? lists[0].Length : 0;
            }

            public Entry Current => new(lists[listIndex][itemIndex]);

            public bool MoveNext()
            {
                while (listIndex < lists.Length)
                {
                    itemIndex--;
                    if (itemIndex >= 0) return true;
                    listIndex++;
                    if (listIndex < lists.Length) itemIndex = lists[listIndex].Length;
                }
                return false;
            }
        }

        public readonly struct Entry
        {
            public Entry(C3UnitSpatialTarget value) => Value = value;
            public C3UnitSpatialTarget Value { get; }
        }
    }

    internal struct C3UnitSpatialGrid : IDisposable
    {
        // Batched moves split fine cells among this many workers by position.
        private const int MovePartitions = 32;
        internal C3UnitSpatialCells cells;
        internal NativeParallelHashMap<Entity, C3UnitSpatialEntry> entries;
        internal C3UnitSpatialTargetCells targetCells;
        // A shot through a crowded cell only needs the buildings and ships.
        internal C3UnitSpatialTargetCells hullCells;
        // The original rejects a cell by its player mask before enumerating
        // occupants. The mask is kept from per-owner member counts as members
        // enter, leave and change owner.
        internal NativeParallelHashMap<int2, C3UnitSpatialTargetOwners> targetOwners;
        private NativeParallelHashMap<int3, int> targetOwnerCounts;
        // A batch's entries as they were before each of its moves.
        private NativeList<C3UnitSpatialEntry> movedFrom;
        private NativeQueue<long> missingCells;
        // Per-partition move indices in exact batch order so each worker visits
        // only moves touching its own fine-cell partition.
        private NativeArray<UnsafeList<int>> partitionMoves;

        public C3UnitSpatialGrid(int capacity)
        {
            cells = new C3UnitSpatialCells(capacity);
            entries = new NativeParallelHashMap<Entity, C3UnitSpatialEntry>(capacity, Allocator.Persistent);
            targetCells = new C3UnitSpatialTargetCells(capacity);
            hullCells = new C3UnitSpatialTargetCells(64);
            targetOwners = new NativeParallelHashMap<int2, C3UnitSpatialTargetOwners>(capacity, Allocator.Persistent);
            targetOwnerCounts = new NativeParallelHashMap<int3, int>(capacity, Allocator.Persistent);
            movedFrom = new NativeList<C3UnitSpatialEntry>(Allocator.Persistent);
            missingCells = new NativeQueue<long>(Allocator.Persistent);
            partitionMoves = new NativeArray<UnsafeList<int>>(MovePartitions, Allocator.Persistent);
            for (int index = 0; index < MovePartitions; index++)
                partitionMoves[index] = new UnsafeList<int>(128, Allocator.Persistent);
        }

        public void Dispose()
        {
            cells.Dispose();
            entries.Dispose();
            targetCells.Dispose();
            hullCells.Dispose();
            targetOwners.Dispose();
            targetOwnerCounts.Dispose();
            movedFrom.Dispose();
            missingCells.Dispose();
            for (int index = 0; index < MovePartitions; index++)
                partitionMoves[index].Dispose();
            partitionMoves.Dispose();
        }
        public void Update(
            Entity entity,
            LocalTransform transform,
            C3UnitCollisionBody body)
        {
            Update(
                entity,
                transform,
                math.max(body.Radius, body.BroadphaseRadius));
        }

        public void Update(
            Entity entity,
            LocalTransform transform,
            float radius)
        {
            if (TryMove(entries, entity, transform.Position, radius, out C3UnitSpatialEntry next))
                Move(next);
        }

        // An entry whose cell range is unchanged is identical after an update,
        // so only range changes need the sequential re-seat. Parallel passes
        // detect them against the read-only entries.
        public static bool TryMove(
            in NativeParallelHashMap<Entity, C3UnitSpatialEntry> entries,
            Entity entity,
            float3 position,
            float radius,
            out C3UnitSpatialEntry next)
        {
            if (!entries.TryGetValue(entity, out C3UnitSpatialEntry current))
            {
                next = default;
                return false;
            }

            next = new C3UnitSpatialEntry(entity, current.Id, position, radius, current.OwnerBit, current.IsHull);
            return !current.Range.Equals(next.Range);
        }

        // A target cell holds the entity and its first target cell, not its
        // fine range, so a move within the same target cells leaves it intact.
        public void Move(C3UnitSpatialEntry next)
        {
            C3UnitSpatialEntry current = MoveEntry(next);
            LeaveFineCells(current, next.Range);
            AddToFineCells(next);
        }

        // Moves in order, as Move one by one does. Each fine cell sees its
        // members leave and enter in the same order, so its slots match, but
        // the cells are rewritten on worker threads.
        public JobHandle ScheduleMoves(NativeList<C3UnitSpatialEntry> moves, JobHandle dependency)
        {
            dependency = new MoveEntriesJob { Grid = this, Moves = moves }.Schedule(dependency);
            dependency = new FindMissingCellsJob
            {
                Moves = moves.AsDeferredJobArray(), Indices = cells.Indices, Missing = missingCells.AsParallelWriter()
            }.Schedule(moves, 64, dependency);
            dependency = new AddMissingCellsJob { Cells = cells, Missing = missingCells }.Schedule(dependency);
            return new MoveFineCellsJob
            {
                Moves = moves.AsDeferredJobArray(), MovedFrom = movedFrom.AsDeferredJobArray(),
                PartitionMoves = partitionMoves,
                Indices = cells.Indices, Sets = cells.Sets.AsDeferredJobArray()
            }.Schedule(MovePartitions, 1, dependency);
        }

        private C3UnitSpatialEntry MoveEntry(C3UnitSpatialEntry next)
        {
            C3UnitSpatialEntry current = entries[next.Entity];
            bool retarget = !C3UnitSpatialTarget.First(current.Range).Equals(C3UnitSpatialTarget.First(next.Range)) ||
                !C3UnitSpatialTarget.Last(current.Range).Equals(C3UnitSpatialTarget.Last(next.Range));
            if (retarget)
            {
                RemoveFromTargetCells(current);
                AddToTargetCells(ref next);
                entries[next.Entity] = next;
            }
            else
            {
                entries[next.Entity] = next.WithTargetSlot(current.TargetSlot);
            }
            return current;
        }

        [BurstCompile]
        private struct MoveEntriesJob : IJob
        {
            public C3UnitSpatialGrid Grid;
            public NativeList<C3UnitSpatialEntry> Moves;

            public void Execute()
            {
                for (int partition = 0; partition < MovePartitions; partition++)
                {
                    UnsafeList<int> bucket = Grid.partitionMoves[partition];
                    bucket.Clear();
                    Grid.partitionMoves[partition] = bucket;
                }
                int count = Moves.Length;
                Grid.movedFrom.ResizeUninitialized(count);
                for (int index = 0; index < count; index++)
                {
                    C3UnitSpatialEntry next = Moves[index];
                    C3UnitSpatialEntry previous = Grid.MoveEntry(next);
                    Grid.movedFrom[index] = previous;
                    uint mask = PartitionMask(previous.Range) | PartitionMask(next.Range);
                    while (mask != 0)
                    {
                        int partition = math.tzcnt(mask);
                        mask &= mask - 1;
                        UnsafeList<int> bucket = Grid.partitionMoves[partition];
                        bucket.Add(index);
                        Grid.partitionMoves[partition] = bucket;
                    }
                }
            }
        }

        [BurstCompile]
        private struct FindMissingCellsJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeArray<C3UnitSpatialEntry> Moves;
            [ReadOnly] public NativeParallelHashMap<long, int> Indices;
            public NativeQueue<long>.ParallelWriter Missing;

            public void Execute(int index)
            {
                C3UnitSpatialCellRange range = Moves[index].Range;
                for (int row = range.Minimum.y; row <= range.Maximum.y; row++)
                    for (int column = range.Minimum.x; column <= range.Maximum.x; column++)
                    {
                        long key = CellKey(new int2(column, row));
                        if (!Indices.ContainsKey(key)) Missing.Enqueue(key);
                    }
            }
        }

        [BurstCompile]
        private struct AddMissingCellsJob : IJob
        {
            public C3UnitSpatialCells Cells;
            public NativeQueue<long> Missing;

            public void Execute()
            {
                while (Missing.TryDequeue(out long key)) Cells.GetOrAdd(key);
            }
        }

        // Each worker applies only the moves that touch its own partition, in
        // exact batch order.
        [BurstCompile]
        private struct MoveFineCellsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<C3UnitSpatialEntry> Moves;
            [ReadOnly] public NativeArray<C3UnitSpatialEntry> MovedFrom;
            [ReadOnly] public NativeArray<UnsafeList<int>> PartitionMoves;
            [ReadOnly] public NativeParallelHashMap<long, int> Indices;
            [NativeDisableParallelForRestriction] public NativeArray<C3CollisionEntitySet> Sets;

            public void Execute(int partition)
            {
                UnsafeList<int> bucket = PartitionMoves[partition];
                for (int item = 0; item < bucket.Length; item++)
                {
                    int index = bucket[item];
                    C3UnitSpatialEntry next = Moves[index];
                    C3UnitSpatialCellRange from = MovedFrom[index].Range;
                    for (int row = from.Minimum.y; row <= from.Maximum.y; row++)
                        for (int column = from.Minimum.x; column <= from.Maximum.x; column++)
                        {
                            var cell = new int2(column, row);
                            if (Partition(cell) != partition ||
                                !Indices.TryGetValue(CellKey(cell), out int set)) continue;
                            C3CollisionEntitySet members = Sets[set];
                            if (!LeavesCell(members, next.Range, cell)) continue;
                            members.Remove(next.Entity);
                            Sets[set] = members;
                        }
                    C3UnitSpatialCellRange to = next.Range;
                    for (int row = to.Minimum.y; row <= to.Maximum.y; row++)
                        for (int column = to.Minimum.x; column <= to.Maximum.x; column++)
                        {
                            var cell = new int2(column, row);
                            if (Partition(cell) != partition) continue;
                            int set = Indices[CellKey(cell)];
                            C3CollisionEntitySet members = Sets[set];
                            if (members.Add(next.Entity)) Sets[set] = members;
                        }
                }
            }
        }

        private static int Partition(int2 cell) => ((cell.x >> 2) + (cell.y >> 2)) & (MovePartitions - 1);

        private static uint PartitionMask(C3UnitSpatialCellRange range)
        {
            int minX = range.Minimum.x >> 2;
            int maxX = range.Maximum.x >> 2;
            int minY = range.Minimum.y >> 2;
            int maxY = range.Maximum.y >> 2;
            uint mask = 0;
            for (int py = minY; py <= maxY; py++)
                for (int px = minX; px <= maxX; px++)
                    mask |= 1u << ((px + py) & (MovePartitions - 1));
            return mask;
        }

        // Leaving and re-entering a cell returns a member to the same slot, so
        // cells the next range keeps are skipped. A sole member still leaves:
        // emptying a set resets its slots, and collision observes slot order.
        private static bool LeavesCell(in C3CollisionEntitySet members, C3UnitSpatialCellRange next, int2 cell) =>
            !next.Contains(cell) || members.Count <= 1;

        public void AddToCells(ref C3UnitSpatialEntry entry)
        {
            AddToTargetCells(ref entry);
            AddToFineCells(entry);
        }

        public void RemoveFromCells(C3UnitSpatialEntry entry)
        {
            RemoveFromTargetCells(entry);
            RemoveFromFineCells(entry);
        }

        public void Reown(C3UnitSpatialEntry next)
        {
            C3UnitSpatialEntry current = entries[next.Entity];
            int2 minimum = C3UnitSpatialTarget.First(current.Range);
            int2 maximum = C3UnitSpatialTarget.Last(current.Range);
            for (int row = minimum.y; row <= maximum.y; row++)
                for (int column = minimum.x; column <= maximum.x; column++)
                {
                    CountOwner(new int2(column, row), current.OwnerBit, -1);
                    CountOwner(new int2(column, row), next.OwnerBit, 1);
                }
            entries[next.Entity] = next.WithTargetSlot(current.TargetSlot);
        }

        private void CountOwner(int2 cell, int bit, int delta)
        {
            if (bit == C3UnitSpatialTargetOwners.None) return;
            var key = new int3(cell, bit);
            targetOwnerCounts.TryGetValue(key, out int count);
            count += delta;
            if (count > 0) targetOwnerCounts[key] = count;
            else targetOwnerCounts.Remove(key);
            if (count != (delta > 0 ? 1 : 0)) return;
            targetOwners.TryGetValue(cell, out C3UnitSpatialTargetOwners owners);
            owners.Set(bit, delta > 0);
            if (owners.Players == 0 && owners.Other == 0) targetOwners.Remove(cell);
            else targetOwners[cell] = owners;
        }

        private void AddToTargetCells(ref C3UnitSpatialEntry entry)
        {
            int2 minimum = C3UnitSpatialTarget.First(entry.Range);
            int2 maximum = C3UnitSpatialTarget.Last(entry.Range);
            var target = new C3UnitSpatialTarget(entry.Entity, minimum);
            if (entry.IsHull)
                for (int row = minimum.y; row <= maximum.y; row++)
                    for (int column = minimum.x; column <= maximum.x; column++)
                        hullCells.Add(new int2(column, row), target);
            if (math.all(minimum == maximum))
            {
                int slot = targetCells.Add(minimum, target);
                CountOwner(minimum, entry.OwnerBit, 1);
                entry = entry.WithTargetSlot(slot);
                return;
            }
            for (int row = minimum.y; row <= maximum.y; row++)
                for (int column = minimum.x; column <= maximum.x; column++)
                {
                    var cell = new int2(column, row);
                    targetCells.Add(cell, target);
                    CountOwner(cell, entry.OwnerBit, 1);
                }
            entry = entry.WithTargetSlot(-1);
        }

        private void UpdateShiftedTargetSlots(in UnsafeList<C3UnitSpatialTarget> list, int fromSlot)
        {
            for (int slot = fromSlot; slot < list.Length; slot++)
            {
                Entity moved = list[slot].Entity;
                if (entries.TryGetValue(moved, out C3UnitSpatialEntry movedEntry) &&
                    movedEntry.TargetSlot >= 0)
                {
                    entries[moved] = movedEntry.WithTargetSlot(slot);
                }
            }
        }

        private void RemoveFromTargetCells(C3UnitSpatialEntry entry)
        {
            int2 minimum = C3UnitSpatialTarget.First(entry.Range);
            int2 maximum = C3UnitSpatialTarget.Last(entry.Range);
            if (entry.IsHull)
                for (int row = minimum.y; row <= maximum.y; row++)
                    for (int column = minimum.x; column <= maximum.x; column++)
                        hullCells.RemoveEntity(new int2(column, row), entry.Entity, out _, out _);
            if (entry.TargetSlot >= 0)
            {
                UnsafeList<C3UnitSpatialTarget> list = targetCells.RemoveAt(minimum, entry.TargetSlot);
                UpdateShiftedTargetSlots(in list, entry.TargetSlot);
                CountOwner(minimum, entry.OwnerBit, -1);
                return;
            }
            for (int row = minimum.y; row <= maximum.y; row++)
                for (int column = minimum.x; column <= maximum.x; column++)
                {
                    var cell = new int2(column, row);
                    if (!targetCells.RemoveEntity(cell, entry.Entity, out UnsafeList<C3UnitSpatialTarget> list, out int removedSlot))
                        continue;
                    UpdateShiftedTargetSlots(in list, removedSlot);
                    CountOwner(cell, entry.OwnerBit, -1);
                }
        }

        private void AddToFineCells(C3UnitSpatialEntry entry)
        {
            for (int row = entry.Range.Minimum.y; row <= entry.Range.Maximum.y; row++)
                for (int column = entry.Range.Minimum.x; column <= entry.Range.Maximum.x; column++)
                {
                    int index = cells.GetOrAdd(CellKey(new int2(column, row)));
                    C3CollisionEntitySet members = cells.Sets[index];
                    if (members.Add(entry.Entity)) cells.Sets[index] = members;
                }
        }

        private void LeaveFineCells(C3UnitSpatialEntry current, C3UnitSpatialCellRange next)
        {
            for (int row = current.Range.Minimum.y; row <= current.Range.Maximum.y; row++)
                for (int column = current.Range.Minimum.x; column <= current.Range.Maximum.x; column++)
                {
                    var cell = new int2(column, row);
                    if (!cells.Indices.TryGetValue(CellKey(cell), out int index)) continue;
                    C3CollisionEntitySet members = cells.Sets[index];
                    if (!LeavesCell(members, next, cell)) continue;
                    members.Remove(current.Entity);
                    cells.Sets[index] = members;
                }
        }

        private void RemoveFromFineCells(C3UnitSpatialEntry entry)
        {
            for (int row = entry.Range.Minimum.y; row <= entry.Range.Maximum.y; row++)
                for (int column = entry.Range.Minimum.x; column <= entry.Range.Maximum.x; column++)
                {
                    if (!cells.Indices.TryGetValue(CellKey(new int2(column, row)), out int index)) continue;
                    C3CollisionEntitySet members = cells.Sets[index];
                    members.Remove(entry.Entity);
                    cells.Sets[index] = members;
                }
        }

        internal static long CellKey(int2 cell) =>
            ((long)cell.x << 32) ^ (uint)cell.y;

    }
}
