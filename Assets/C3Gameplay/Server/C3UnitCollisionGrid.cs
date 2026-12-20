// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // Persistent centre-cell membership. Compact occupants permit a
    // bounded rotating sample without walking holes or a crowded hash chain.
    internal struct C3UnitCollisionGrid : IDisposable
    {
        internal const int VisitsPerLayer = 64;
        private const int CellsPerLayer = 128;
        // L1/L2-resident occupancy bitsets covering [-512, 512) in 1m cells
        // and [-64, 64) in 8m cells (1024m x 1024m). Coordinates outside fall
        // back to the hash map directly.
        private const int CellBitShift = 10;
        private const int CellBitWindow = 1 << CellBitShift;
        private const int CellBitHalf = CellBitWindow >> 1;
        private const int LargeBitShift = 7;
        private const int LargeBitWindow = 1 << LargeBitShift;
        private const int LargeBitHalf = LargeBitWindow >> 1;

        private NativeParallelHashMap<int2, UnsafeList<Member>> cells;
        private NativeParallelHashMap<int2, UnsafeList<Member>> largeCells;
        private NativeArray<ulong> cellBits;
        private NativeArray<ulong> largeCellBits;
        internal NativeParallelHashMap<Entity, Entry> Entries;
        private NativeArray<float> maximumRadii;
        private NativeArray<int> maximumOccupants;
        private NativeArray<int> stateCapacity;
        private NativeList<int> freeStates;
        internal int StateCapacity => stateCapacity[0];
        internal float MaximumRadius => math.max(maximumRadii[0], maximumRadii[1]);

        // An entity without an owner component.
        internal const uint NoOwner = uint.MaxValue;

        internal struct Member
        {
            public Entity Entity;
            public ulong Id;
            // The owner slot, so contact checks skip same-owner pairs without a lookup.
            public uint Owner;
            // Stable state slot matching Entry.StateIndex, fits in existing tail padding.
            public int StateIndex;
        }

        internal struct Entry
        {
            public Member Member;
            public int2 Cell;
            public bool Large;
            public float Radius;
            public int Slot;
            // Stable across cell moves; recycled only after membership removal.
            public int StateIndex;

            public static Entry At(Entity entity, ulong id, float2 position, C3UnitCollisionBody body) =>
                At(entity, id, position, math.max(body.Radius, body.BroadphaseRadius));

            public static Entry At(Entity entity, ulong id, float2 position, float radius,
                uint owner = NoOwner, bool forceFineCell = false)
            {
                bool large = !forceFineCell && radius > 1f;
                return new Entry { Member = new Member { Entity = entity, Id = id, Owner = owner },
                    Cell = (int2)math.floor(position / (large ? 8f : 1f)), Large = large, Radius = radius };
            }
        }

        public C3UnitCollisionGrid(int capacity)
        {
            cells = new NativeParallelHashMap<int2, UnsafeList<Member>>(capacity, Allocator.Persistent);
            largeCells = new NativeParallelHashMap<int2, UnsafeList<Member>>(capacity, Allocator.Persistent);
            cellBits = new NativeArray<ulong>((CellBitWindow * CellBitWindow) >> 6, Allocator.Persistent);
            largeCellBits = new NativeArray<ulong>((LargeBitWindow * LargeBitWindow) >> 6, Allocator.Persistent);
            Entries = new NativeParallelHashMap<Entity, Entry>(capacity, Allocator.Persistent);
            maximumRadii = new NativeArray<float>(2, Allocator.Persistent);
            maximumOccupants = new NativeArray<int>(2, Allocator.Persistent);
            stateCapacity = new NativeArray<int>(1, Allocator.Persistent);
            freeStates = new NativeList<int>(capacity, Allocator.Persistent);
        }

        public void Dispose()
        {
            foreach (var cell in cells) { var list = cell.Value; list.Dispose(); }
            foreach (var cell in largeCells) { var list = cell.Value; list.Dispose(); }
            cells.Dispose();
            largeCells.Dispose();
            cellBits.Dispose();
            largeCellBits.Dispose();
            Entries.Dispose();
            maximumRadii.Dispose();
            maximumOccupants.Dispose();
            stateCapacity.Dispose();
            freeStates.Dispose();
        }

        internal void EnsureCapacity(int count)
        {
            // Doubling: an exact fit rehashes the whole map at every spawn.
            if (Entries.Capacity < count) Entries.Capacity = math.max(count, Entries.Capacity * 2);
            if (cells.Capacity < count) cells.Capacity = math.max(count, cells.Capacity * 2);
            if (largeCells.Capacity < count) largeCells.Capacity = math.max(count, largeCells.Capacity * 2);
        }

        internal bool HasMoved(Entry next) => !Entries.TryGetValue(next.Member.Entity, out var old) ||
            old.Large != next.Large || math.any(old.Cell != next.Cell) || old.Radius != next.Radius ||
            old.Member.Owner != next.Member.Owner;

        private bool HasCell(int layer, int2 cell)
        {
            if (layer == 0)
            {
                uint ux = (uint)(cell.x + CellBitHalf);
                uint uy = (uint)(cell.y + CellBitHalf);
                if (ux >= CellBitWindow || uy >= CellBitWindow) return true;
                int bit = (int)((uy << CellBitShift) | ux);
                return (cellBits[bit >> 6] & (1UL << (bit & 63))) != 0;
            }
            else
            {
                uint ux = (uint)(cell.x + LargeBitHalf);
                uint uy = (uint)(cell.y + LargeBitHalf);
                if (ux >= LargeBitWindow || uy >= LargeBitWindow) return true;
                int bit = (int)((uy << LargeBitShift) | ux);
                return (largeCellBits[bit >> 6] & (1UL << (bit & 63))) != 0;
            }
        }

        private void SetCellBit(bool large, int2 cell, bool present)
        {
            if (!large)
            {
                uint ux = (uint)(cell.x + CellBitHalf);
                uint uy = (uint)(cell.y + CellBitHalf);
                if (ux >= CellBitWindow || uy >= CellBitWindow) return;
                int bit = (int)((uy << CellBitShift) | ux);
                int word = bit >> 6;
                ulong mask = 1UL << (bit & 63);
                cellBits[word] = present ? cellBits[word] | mask : cellBits[word] & ~mask;
            }
            else
            {
                uint ux = (uint)(cell.x + LargeBitHalf);
                uint uy = (uint)(cell.y + LargeBitHalf);
                if (ux >= LargeBitWindow || uy >= LargeBitWindow) return;
                int bit = (int)((uy << LargeBitShift) | ux);
                int word = bit >> 6;
                ulong mask = 1UL << (bit & 63);
                largeCellBits[word] = present ? largeCellBits[word] | mask : largeCellBits[word] & ~mask;
            }
        }

        private void RemoveFromCell(in Entry old)
        {
            var grid = old.Large ? largeCells : cells;
            var occupants = grid[old.Cell];
            var last = occupants[occupants.Length - 1];
            occupants[old.Slot] = last;
            occupants.Length--;
            if (last.Entity != old.Member.Entity)
            {
                var moved = Entries[last.Entity];
                moved.Slot = old.Slot;
                Entries[last.Entity] = moved;
            }
            if (occupants.Length == 0)
            {
                occupants.Dispose();
                grid.Remove(old.Cell);
                SetCellBit(old.Large, old.Cell, false);
            }
            else grid[old.Cell] = occupants;
        }

        internal void Move(Entry next)
        {
            if (Entries.TryGetValue(next.Member.Entity, out var old))
            {
                next.StateIndex = old.StateIndex;
                next.Member.StateIndex = old.StateIndex;
                if (old.Large == next.Large && math.all(old.Cell == next.Cell))
                {
                    var sameGrid = next.Large ? largeCells : cells;
                    var sameOccupants = sameGrid[next.Cell];
                    sameOccupants[old.Slot] = next.Member;
                    sameGrid[next.Cell] = sameOccupants;
                    next.Slot = old.Slot;
                    Entries[next.Member.Entity] = next;
                    int sameLayer = next.Large ? 1 : 0;
                    maximumRadii[sameLayer] = math.max(maximumRadii[sameLayer], next.Radius);
                    return;
                }
                RemoveFromCell(in old);
            }
            else
            {
                if (freeStates.Length > 0)
                {
                    next.StateIndex = freeStates[freeStates.Length - 1];
                    freeStates.Length--;
                }
                else next.StateIndex = stateCapacity[0]++;
                next.Member.StateIndex = next.StateIndex;
            }
            var grid = next.Large ? largeCells : cells;
            if (!grid.TryGetValue(next.Cell, out var occupants))
            {
                occupants = new UnsafeList<Member>(4, Allocator.Persistent);
                grid.Add(next.Cell, occupants);
                SetCellBit(next.Large, next.Cell, true);
            }
            next.Slot = occupants.Length;
            occupants.Add(next.Member);
            grid[next.Cell] = occupants;
            Entries[next.Member.Entity] = next;
            // Conservative maxima avoid a population scan when a body shrinks.
            int layer = next.Large ? 1 : 0;
            maximumRadii[layer] = math.max(maximumRadii[layer], next.Radius);
            maximumOccupants[layer] = math.max(maximumOccupants[layer], occupants.Length);
        }

        internal void Remove(Entry old)
        {
            old = Entries[old.Member.Entity];
            RemoveFromCell(in old);
            Entries.Remove(old.Member.Entity);
            freeStates.Add(old.StateIndex);
        }

        internal FixedList4096Bytes<Entity> Neighbours(float2 position, float radius, ulong id, ulong tick) =>
            Neighbours(position, radius, id, tick, out _);

        internal FixedList4096Bytes<Entity> Neighbours(float2 position, float radius, ulong id, ulong tick,
            out int scanPeriod)
        {
            FixedList4096Bytes<Entity> result = default;
            using var members = new NativeArray<Member>(MembersPerQuery, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var found = NeighbourMembers(position, radius, id, tick, out scanPeriod, members);
            for (int index = 0; index < found.Length; index++)
                result.Add(found[index].Entity);
            return result;
        }

        // The most members one query gathers: VisitsPerLayer per layer.
        internal const int MembersPerQuery = VisitsPerLayer * 2;

        // A query's members, in the caller's storage: a list a query fills
        // without clearing or copying a fixed-size buffer each time.
        internal struct Members
        {
            private NativeArray<Member> items;
            public int Length { get; private set; }

            public Members(NativeArray<Member> storage)
            {
                items = storage;
                Length = 0;
            }

            public Member this[int index] => items[index];

            public void Add(Member member) => items[Length++] = member;
        }

        // At most VisitsPerLayer members per layer, written to the start of
        // storage, which holds MembersPerQuery.
        internal Members NeighbourMembers(float2 position, float radius, ulong id, ulong tick,
            out int scanPeriod, NativeArray<Member> storage)
        {
            var result = new Members(storage);
            scanPeriod = 1;
            // Rotate the first cell as well as its occupant window. A full cell
            // cannot permanently hide the next cell or a ship's outer footprint.
            for (int layer = 1; layer >= 0; layer--)
            {
                float maximum = maximumRadii[layer];
                if (maximum <= 0) continue;
                float size = layer == 1 ? 8f : 1f;
                var grid = layer == 1 ? largeCells : cells;
                int2 center = (int2)math.floor(position / size);
                int rings = (int)math.ceil((radius + maximum) / size);
                int width = rings * 2 + 1;
                int cellCount = width * width;
                // The odd square cell count is coprime with this power-of-two
                // stride: every cell gets first priority, while sparse wide
                // queries cover their reach in blocks rather than one-cell shifts.
                int firstCell = (int)(tick * CellsPerLayer % (ulong)cellCount);
                int2 delta = new(firstCell % width - rings, firstCell / width - rings);
                int visited = 0, visitedCells = 0;
                bool truncated = cellCount > CellsPerLayer;
                for (; visitedCells < math.min(cellCount, CellsPerLayer) && visited < VisitsPerLayer; visitedCells++)
                {
                    int2 key = center + delta;
                    if (++delta.x > rings)
                    {
                        delta.x = -rings;
                        if (++delta.y > rings) delta.y = -rings;
                    }
                    if (!HasCell(layer, key) || !grid.TryGetValue(key, out var occupants)) continue;
                    int first = (int)((id + tick / (ulong)cellCount * VisitsPerLayer) % (ulong)occupants.Length);
                    int count = math.min(occupants.Length, VisitsPerLayer - visited);
                    truncated |= count < occupants.Length;
                    for (int index = 0; index < count; index++)
                    {
                        result.Add(occupants[first]);
                        if (++first == occupants.Length) first = 0;
                    }
                    visited += count;
                }
                truncated |= visitedCells < cellCount;
                if (truncated)
                    scanPeriod = math.max(scanPeriod, cellCount * ((maximumOccupants[layer] + VisitsPerLayer - 1) / VisitsPerLayer));
            }
            return result;
        }
    }
}
