// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace C3Navigation
{
    // C3ConstructionPlacement.Validate for many ground points of one
    // definition near one place, with the same answers: each blocker and
    // occupied cell is drawn once onto the points of the ground grid
    // (SnapGround) it refuses as a footprint cell, so a candidate reads only
    // its footprint's points. Terrain is read once a point, when first asked.
    // A Burst direct call, so a bot's think runs it on its own thread.
    [BurstCompile]
    public sealed unsafe class C3ConstructionPlacementField
    {
        private const byte Known = 1;
        private const byte Refused = 2;
        private const byte Blocked = 4;
        // What keeps the ground round a site from being free: a building, a
        // resource or a deposit. A unit walks off, so it holds none.
        private const byte Held = 8;

        private enum Shape : byte
        {
            Unit,
            Resource,
            Deposit
        }

        private struct Drawn
        {
            public float2 Position;
            public float Clearance;
            public Shape Shape;
            public byte Flags;
        }

        private struct Query
        {
            public int2 Low, Size;
            public byte* Flags;
            public float* Heights;
            public byte* NearOccupied;
            public Drawn* Blockers;
            public int BlockerCount;
            public int* Occupied;
            public int OccupiedCount;
            public int2* Offsets;
            public int OffsetCount;
            public float2* Candidates;
            public int CandidateCount;
            public int Limit;
            public int* Found;
            public int FoundCount;
            public byte Port;
            public float Clearance;
            public C3PlacementRules Rules;
        }

        private byte[] flags = Array.Empty<byte>();
        private float[] heights = Array.Empty<float>();
        private byte[] nearOccupied = Array.Empty<byte>();
        private Drawn[] drawn = Array.Empty<Drawn>();
        private int[] cells = Array.Empty<int>();
        private int2[] offsets = Array.Empty<int2>();

        // The first limit of the snapped candidates, in their order, where
        // Validate finds the definition valid with no dynamic layer and no
        // unit margin, into found as indices. A candidate farther than
        // radius from near is refused. With a clearance, so is one with
        // ground within it that is not free: blocked or off the map, a
        // building's or within the building gap of one, a resource's or a
        // deposit's as the rule keeps a footprint off them, or a tree's.
        public int Find(C3ConstructionDefinition definition, float2 near, float radius, ref C3NavigationMapBlob map,
            ref C3CombatTerrainBlob terrain, IReadOnlyList<C3ConstructionPlacementBlocker> blockers,
            HashSet<int> occupied, ReadOnlySpan<float2> candidates, int limit, Span<int> found, float clearance = 0f)
        {
            clearance = math.max(clearance, 0f);
            IReadOnlyList<int2> footprint = definition.Footprint;
            if (offsets.Length != footprint.Count) offsets = new int2[footprint.Count];
            int extent = 0;
            for (int index = 0; index < footprint.Count; index++)
            {
                offsets[index] = new int2(footprint[index].x, -footprint[index].y);
                extent = math.max(extent, math.cmax(math.abs(footprint[index])));
            }

            float reach = radius + 1f + math.max(extent * C3ConstructionPlacement.NavigationCellSize, clearance);
            int2 low = Lattice(near - reach), size = Lattice(near + reach) - low + 1;
            // The ground points and, one cell and the clearance round them,
            // the navigation cells they lie in.
            int count = size.x * size.y;
            int nearCount = (size.x + 3) * (size.y + 3);
            if (flags.Length < count)
            {
                flags = new byte[count];
                heights = new float[count];
            }

            if (nearOccupied.Length < nearCount) nearOccupied = new byte[nearCount];
            if (drawn.Length < blockers.Count) drawn = new Drawn[blockers.Count];
            int blockerCount = 0;
            for (int index = 0; index < blockers.Count; index++)
            {
                C3ConstructionPlacementBlocker blocker = blockers[index];
                float kept = C3ConstructionPlacement.Clearance(blocker, 0, definition.PlacementKind, 0f, definition.Placement);
                if (kept <= 0f)
                {
                    // A tree refuses no footprint; it holds the ground it stands on.
                    if (clearance > 0f && blocker.ResourceKind == C3ResourceKind.Wood)
                        drawn[blockerCount++] = new Drawn
                        {
                            Position = blocker.Position, Clearance = definition.Placement.UnitClearance,
                            Shape = Shape.Unit, Flags = Held
                        };
                    continue;
                }

                drawn[blockerCount++] = new Drawn
                {
                    Position = blocker.Position, Clearance = kept,
                    Shape = !blocker.IsResource ? Shape.Unit
                        : blocker.ResourceKind is C3ResourceKind.Gold or C3ResourceKind.Iron or C3ResourceKind.Coal
                            ? Shape.Deposit
                            : Shape.Resource,
                    Flags = blocker.IsResource ? (byte)(Refused | Held) : Refused
                };
            }

            int occupiedCount = definition.PlacementKind == C3ConstructionPlacementKind.ResourceDeposit ? 0 : occupied.Count;
            if (cells.Length < occupiedCount) cells = new int[occupiedCount];
            if (occupiedCount > 0) occupied.CopyTo(cells);

            fixed (byte* flagsAt = flags)
            fixed (float* heightsAt = heights)
            fixed (byte* nearAt = nearOccupied)
            fixed (Drawn* drawnAt = drawn)
            fixed (int* cellsAt = cells)
            fixed (int2* offsetsAt = offsets)
            fixed (float2* candidatesAt = candidates)
            fixed (int* foundAt = found)
            {
                var query = new Query
                {
                    Low = low, Size = size, Flags = flagsAt, Heights = heightsAt, NearOccupied = nearAt,
                    Blockers = drawnAt, BlockerCount = blockerCount, Occupied = cellsAt, OccupiedCount = occupiedCount,
                    Offsets = offsetsAt, OffsetCount = offsets.Length, Candidates = candidatesAt,
                    CandidateCount = candidates.Length, Limit = math.min(limit, found.Length), Found = foundAt,
                    Port = (byte)(definition.IsPort ? 1 : 0), Clearance = clearance, Rules = definition.Placement
                };
                Search(ref query, ref map, ref terrain);
                return query.FoundCount;
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static void Search(ref Query query, ref C3NavigationMapBlob map, ref C3CombatTerrainBlob terrain)
        {
            UnsafeUtility.MemClear(query.Flags, (long)query.Size.x * query.Size.y);
            for (int index = 0; index < query.BlockerCount; index++) Draw(ref query, query.Blockers[index]);
            DrawOccupied(ref query, ref map, out int2 nearLow, out int2 nearSize);
            for (int candidate = 0; candidate < query.CandidateCount && query.FoundCount < query.Limit; candidate++)
            {
                if (Fits(ref query, query.Candidates[candidate], nearLow, nearSize, ref map, ref terrain))
                    query.Found[query.FoundCount++] = candidate;
            }
        }

        private static bool Fits(ref Query query, float2 position, int2 nearLow, int2 nearSize,
            ref C3NavigationMapBlob map, ref C3CombatTerrainBlob terrain)
        {
            int2 at = Lattice(position) - query.Low;
            // The blockers drawn first: in a crowded town most points fail on
            // them without reading the ground.
            for (int index = 0; index < query.OffsetCount; index++)
            {
                int2 cell = at + query.Offsets[index];
                if ((uint)cell.x >= (uint)query.Size.x || (uint)cell.y >= (uint)query.Size.y) return false;
                if ((query.Flags[cell.y * query.Size.x + cell.x] & Refused) != 0) return false;
            }

            float lowest = float.PositiveInfinity, highest = float.NegativeInfinity;
            for (int index = 0; index < query.OffsetCount; index++)
            {
                int2 cell = at + query.Offsets[index];
                int slot = cell.y * query.Size.x + cell.x;
                byte state = query.Flags[slot];
                if ((state & Known) == 0)
                    state = Learn(ref query, slot, cell + query.Low, nearLow, nearSize, ref map, ref terrain);
                if ((state & (Refused | Blocked)) != 0) return false;
                lowest = math.min(lowest, query.Heights[slot]);
                highest = math.max(highest, query.Heights[slot]);
            }

            if (highest - lowest > query.Rules.MaximumHeightDelta) return false;
            if (query.Clearance > 0f && !Clear(ref query, position, nearLow, nearSize, ref map, ref terrain)) return false;
            return query.Port == 0 ||
                C3ConstructionPlacement.TryPortResourcePoint(position, ref map, out _, query.Rules.PortPointMinimumDistance);
        }

        // Whether every ground point within the clearance of a position is free.
        private static bool Clear(ref Query query, float2 position, int2 nearLow, int2 nearSize,
            ref C3NavigationMapBlob map, ref C3CombatTerrainBlob terrain)
        {
            float squared = query.Clearance * query.Clearance;
            int2 from = Lattice(position - query.Clearance) - query.Low;
            int2 to = Lattice(position + query.Clearance) - query.Low;
            for (int y = from.y; y <= to.y; y++)
            for (int x = from.x; x <= to.x; x++)
            {
                int2 cell = new int2(x, y);
                if (math.distancesq(World(cell + query.Low), position) > squared) continue;
                if ((uint)x >= (uint)query.Size.x || (uint)y >= (uint)query.Size.y) return false;
                int slot = y * query.Size.x + x;
                byte state = query.Flags[slot];
                if ((state & Known) == 0)
                    state = Learn(ref query, slot, cell + query.Low, nearLow, nearSize, ref map, ref terrain);
                if ((state & (Held | Blocked)) != 0) return false;
            }

            return true;
        }

        private static int2 Lattice(float2 position) => (int2)math.floor(position * 2f);

        private static float2 World(int2 lattice) => (float2)lattice * 0.5f + 0.25f;

        private static byte Learn(ref Query query, int slot, int2 lattice, int2 nearLow, int2 nearSize,
            ref C3NavigationMapBlob map, ref C3CombatTerrainBlob terrain)
        {
            float2 position = World(lattice);
            byte state = (byte)(query.Flags[slot] | Known);
            if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(position.x, 0f, position.y),
                    out C3NavigationCell cell) ||
                C3NavigationMapQueries.IsBlocked(ref map, default, cell, C3NavigationTraversalProfiles.Land))
                state |= Blocked;
            else
            {
                int2 near = new int2(cell.Column, cell.Row) - nearLow;
                if ((uint)near.x < (uint)nearSize.x && (uint)near.y < (uint)nearSize.y &&
                    query.NearOccupied[near.y * nearSize.x + near.x] != 0)
                    state |= Refused | Held;
                else query.Heights[slot] = C3ConstructionPlacement.GroundHeight(ref terrain, ref map, position);
            }

            query.Flags[slot] = state;
            return state;
        }

        // The ground points whose cell the blocker overlaps, as FindBlocker
        // tests them.
        private static void Draw(ref Query query, in Drawn blocker)
        {
            // A cell's half reaches a unit; a deposit's diagonal widening
            // only shrinks what it reaches.
            float reach = blocker.Clearance + (blocker.Shape == Shape.Unit ? 0.25f : 0f);
            int2 from = math.max((int2)math.floor((blocker.Position - reach - 0.25f) * 2f), query.Low);
            int2 to = math.min((int2)math.ceil((blocker.Position + reach - 0.25f) * 2f), query.Low + query.Size - 1);
            float squared = blocker.Clearance * blocker.Clearance;
            for (int y = from.y; y <= to.y; y++)
            for (int x = from.x; x <= to.x; x++)
            {
                float2 point = World(new int2(x, y));
                bool overlaps = blocker.Shape == Shape.Unit
                    ? C3ConstructionPlacement.CellOverlapsCircle(point, blocker.Position, squared)
                    : C3ConstructionPlacement.ResourceOverlapsCell(point, blocker.Position, blocker.Clearance,
                        blocker.Shape == Shape.Deposit);
                if (overlaps) query.Flags[(y - query.Low.y) * query.Size.x + x - query.Low.x] |= blocker.Flags;
            }
        }

        // The navigation cells within the building clearance of an occupied
        // one, over the cells the field's points lie in.
        private static void DrawOccupied(ref Query query, ref C3NavigationMapBlob map, out int2 low, out int2 size)
        {
            low = size = default;
            if (query.OccupiedCount == 0) return;
            int2 first = Cell(ref map, World(query.Low)), last = Cell(ref map, World(query.Low + query.Size - 1));
            int clearance = query.Rules.BuildingClearanceCells;
            low = math.max(math.min(first, last) - 1, 0);
            int2 high = math.min(math.max(first, last) + 1, new int2(map.Width, map.Height) - 1);
            size = math.max(high - low + 1, 0);
            UnsafeUtility.MemClear(query.NearOccupied, (long)size.x * size.y);
            for (int index = 0; index < query.OccupiedCount; index++)
            {
                int2 cell = new int2(query.Occupied[index] % map.Width, query.Occupied[index] / map.Width) - low;
                int2 from = math.max(cell - clearance, 0);
                int2 to = math.min(cell + clearance, size - 1);
                for (int y = from.y; y <= to.y; y++)
                for (int x = from.x; x <= to.x; x++)
                    query.NearOccupied[y * size.x + x] = 1;
            }
        }

        // TryWorldToCell's column and row, unclamped.
        private static int2 Cell(ref C3NavigationMapBlob map, float2 position)
        {
            float halfWidth = map.Width * map.CellSize * 0.5f, halfHeight = map.Height * map.CellSize * 0.5f;
            int column = (int)math.floor((position.x + halfWidth) / map.CellSize);
            int row = map.RowDirection == C3NavigationGridRowDirection.NegativeZ
                ? (int)math.floor((halfHeight - position.y) / map.CellSize)
                : (int)math.floor((position.y + halfHeight) / map.CellSize);
            return new int2(column, row);
        }
    }
}
