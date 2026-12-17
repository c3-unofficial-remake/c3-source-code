// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using C3Bot;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace C3Perception
{
    // A run of rows in an index's block: plain memory any thread reads.
    internal readonly unsafe struct C3Table<T> where T : unmanaged
    {
        public readonly T* Rows;
        public readonly int Count;

        public C3Table(T* rows, int count)
        {
            Rows = rows;
            Count = count;
        }

        public ReadOnlySpan<T> Span => new(Rows, Count);
        public ref readonly T this[int index] => ref Rows[index];
    }

    // The per-cell layers of a team section, layer-major.
    // Each medium's danger is a block: the total, by source, by weapon kind.
    internal enum C3PerceptionLayer
    {
        LandDanger,
        LandDangerBuildings,
        LandDangerShips,
        LandDangerUnits,
        LandDangerMelee,
        LandDangerRanged,
        LandDangerArtillery,
        WaterDanger,
        WaterDangerBuildings,
        WaterDangerShips,
        WaterDangerUnits,
        WaterDangerMelee,
        WaterDangerRanged,
        WaterDangerArtillery,
        HostileStrength,
        OwnStrength,
        Count
    }

    internal struct C3IdRow
    {
        public double Id;
        public int Row;

        public static int? Find(C3Table<C3IdRow> ids, double id)
        {
            int index = FindIndex(ids, id);
            return index < 0 ? null : ids[index].Row;
        }

        public static ReadOnlySpan<C3IdRow> Matching(C3Table<C3IdRow> ids, ulong id)
        {
            double key = id;
            if ((ulong)key != id) return default;
            int index = FindIndex(ids, key);
            if (index < 0) return default;
            int first = index, end = index + 1;
            // Large world entity IDs can share the same Luau number.
            while (first > 0 && ids[first - 1].Id == key) first--;
            while (end < ids.Count && ids[end].Id == key) end++;
            return ids.Span.Slice(first, end - first);
        }

        private static int FindIndex(C3Table<C3IdRow> ids, double id)
        {
            int low = 0, high = ids.Count - 1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                double found = ids[middle].Id;
                if (found == id) return middle;
                if (found < id) low = middle + 1;
                else high = middle - 1;
            }

            return -1;
        }
    }

    // A run of own rows: one slot's objects of one class.
    internal struct C3OwnRun
    {
        public int Slot;
        public int Class;
        public int Start;
        public int Count;
    }

    internal struct C3SlotRun
    {
        public int Slot;
        public int Start;
        public int Count;
    }

    // What became of an army id that ended.
    internal enum C3ArmyFate : byte
    {
        Merged = 1,
        Lost,
        Destroyed
    }

    internal struct C3ArmyEnd
    {
        public int Id;
        public int Into;
        public C3ArmyFate Fate;
    }

    // One team's tables of an index: what the team knows, and nothing else.
    internal struct C3TeamSection
    {
        public int Team;
        public bool Revealed;
        // Sorted by slot, class and id; runs name each slot's classes.
        public C3Table<OwnRow> Own;
        public C3Table<C3OwnRun> OwnRuns;
        public C3Table<C3IdRow> OwnIds;
        // A cell's run in OwnCellRows, whose entries index Own.
        public C3Table<int> OwnCells;
        public C3Table<int> OwnCellRows;
        // Sorted by cell and id; KnownCells[cell] is the first row of a
        // cell, KnownCells[cells] the count.
        public C3Table<SeenRow> Known;
        public C3Table<int> KnownCells;
        public C3Table<C3IdRow> KnownIds;
        public C3Table<PatchRow> Patches;
        public C3Table<DepositRow> Deposits;
        // The resources other than wood in the cells the team sees now, by
        // id: what keeps a building off the ground beside the deposits.
        public C3Table<C3PerceptionResource> Resources;
        public C3Table<ArmyRow> Armies;
        // Each army's members: ArmyRuns[army] in ArmyMembers.
        public C3Table<int2> ArmyRuns;
        public C3Table<double> ArmyMembers;
        public C3Table<C3ArmyEnd> ArmyEnds;
        public C3Table<CensusRow> Census;
        public C3Table<C3SlotRun> CensusRuns;
        public C3Table<EventRow> Events;
        public C3Table<float> Layers;
        // The known hostile sources of fire, a row a cell and definition.
        public C3Table<SourceRow> Sources;
        public C3Table<byte> Visible;
        public C3Table<byte> Explored;
        // By cell: the edges the obstacles the team knows close.
        public C3Table<byte> Closed;
        // The buildings and wall pieces the team owns, sees or remembers.
        public C3Table<C3KnownStructure> Structures;
    }

    // The immutable tables one turn's thinks read: the
    // public map, then a section a team. One block of unmanaged memory with
    // plain pointers, published once built and read by any thread; seats
    // pin it while they think, and a block no seat pins is built over again.
    internal sealed unsafe class C3PerceptionIndex : IDisposable
    {
        private byte* block;
        private long capacity;
        private long used;
        private int pins;
        private C3TeamSection[] sections = Array.Empty<C3TeamSection>();

        public ulong Tick { get; private set; }
        public int TicksPerSecond { get; private set; }
        public C3PerceptionGrid Grid { get; private set; }
        public C3PerceptionMap Map { get; private set; } = null!;
        // Bits of the slots each slot is hostile to; index by slot.
        public ulong[] Hostile { get; } = new ulong[65];
        // The fog group of each slot; -1 for none.
        public int[] TeamOfSlot { get; } = new int[65];
        public long Bytes => used;
        public bool Pinned => Volatile.Read(ref pins) != 0;

        public void Pin() => Interlocked.Increment(ref pins);

        public void Unpin()
        {
            if (Interlocked.Decrement(ref pins) < 0) throw new InvalidOperationException("The index was unpinned more than pinned.");
        }

        public bool TryGetSection(int team, out C3TeamSection section)
        {
            foreach (C3TeamSection candidate in sections)
                if (candidate.Team == team)
                {
                    section = candidate;
                    return true;
                }

            section = default;
            return false;
        }

        public bool IsHostile(int slot, int other) => slot is >= 0 and <= 64 && other is >= 1 and <= 64 &&
            (Hostile[slot] & 1UL << (other - 1)) != 0;

        // Starts a build over this block: everything it held goes.
        internal void Begin(ulong tick, int ticksPerSecond, C3PerceptionGrid grid, C3PerceptionMap map, long bytes,
            int teams)
        {
            if (Pinned) throw new InvalidOperationException("A pinned index cannot be built over.");
            Tick = tick;
            TicksPerSecond = ticksPerSecond;
            Grid = grid;
            Map = map;
            used = 0;
            if (bytes > capacity)
            {
                if (block != null) UnsafeUtility.Free(block, Allocator.Persistent);
                capacity = Math.Max(bytes, capacity * 3 / 2);
                block = (byte*)UnsafeUtility.Malloc(capacity, 16, Allocator.Persistent);
            }

            if (sections.Length != teams) sections = new C3TeamSection[teams];
        }

        internal C3Table<T> Copy<T>(NativeArray<T> rows) where T : unmanaged
        {
            int size = UnsafeUtility.SizeOf<T>();
            long start = (used + 15) & ~15L;
            long end = start + (long)size * rows.Length;
            if (end > capacity) throw new InvalidOperationException("The index block is smaller than its build.");
            T* target = (T*)(block + start);
            if (rows.Length > 0) UnsafeUtility.MemCpy(target, rows.GetUnsafeReadOnlyPtr(), (long)size * rows.Length);
            used = end;
            return new C3Table<T>(target, rows.Length);
        }

        internal static long Size<T>(int count) where T : unmanaged => (long)UnsafeUtility.SizeOf<T>() * count + 16;

        internal void SetSection(int at, in C3TeamSection section) => sections[at] = section;

        public void Dispose()
        {
            if (Pinned) throw new InvalidOperationException("A pinned index cannot be freed.");
            if (block != null) UnsafeUtility.Free(block, Allocator.Persistent);
            block = null;
            capacity = used = 0;
            sections = Array.Empty<C3TeamSection>();
        }
    }
}
