// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // Fog of war groups (Assign). The original shows a player what it and
    // every same-team, non-neutral player sees. Team numbers partition the
    // non-neutral participants; a participant without a team, and every
    // neutral participant, is a group of its own.
    [InternalBufferCapacity(0)]
    public struct C3VisionTeam : IBufferElementData
    {
        public const int Maximum = 64;

        public uint PlayerSlot;
        // Dense group index: the group's bit in visibility masks.
        public byte Team;
        // The group's balloon fog reveal comes from research or the cheats'
        // fog toggle, independently of any balloon entity in the world.
        public bool Revealed;

        // Whether the group sees the whole map: the balloon rule forces it,
        // else its own balloon decides, so a match continued under the
        // default again gets it back.
        public readonly bool RevealedUnder(C3BalloonRule rule) => rule == C3BalloonRule.With || Revealed;

        // Server and client derive the same groups from the participants.
        public static List<C3VisionTeam> Assign(IReadOnlyList<WorldParticipant> participants)
        {
            List<C3VisionTeam> teams = new(participants.Count);
            Dictionary<int, byte> groups = new();
            foreach (WorldParticipant participant in participants)
            {
                bool neutral = participant.DisplayName.Equals("neutral", StringComparison.OrdinalIgnoreCase);
                int key = participant.Team != 0 && !neutral ? participant.Team : -(int)participant.SlotId.Value;
                if (!groups.TryGetValue(key, out byte team))
                {
                    if (groups.Count == Maximum)
                        throw new InvalidOperationException("The world has more fog of war groups than visibility masks hold.");
                    team = (byte)groups.Count;
                    groups.Add(key, team);
                }

                teams.Add(new C3VisionTeam { PlayerSlot = participant.SlotId.Value, Team = team });
            }

            return teams;
        }
    }

    public readonly struct C3VisionFlip
    {
        public C3VisionFlip(int team, int cell, bool visible)
        {
            Team = team;
            Cell = cell;
            Visible = visible;
        }

        public int Team { get; }
        public int Cell { get; }
        public bool Visible { get; }
    }

    // Per-team sight coverage on square cells. A source adds a precomputed
    // disk of +1 around its cell and removes it with -1, so a cell is visible
    // to a team while any of its sources covers it. Stamps only record which
    // stretch of each row they touched; Publish turns the counts that crossed
    // zero there into flips. Team-major arrays: team * CellCount + cell.
    //
    // Cells are CellSize of the original's world units wide and aligned to
    // the original's one-unit grid, whose cell of a position is
    // floor(position + mapSize / 2). The original sees
    // a cell when round(|source cell - cell|) < radius for an eligible source.
    // A disk holds every cell of which some one-unit cell is seen from some
    // one-unit cell of the source's cell: a coarse grid shows a superset of
    // what the original shows, and a one-unit grid shows exactly what it
    // shows.
    public struct C3VisionGrid : IDisposable
    {
        public const byte NoTeam = byte.MaxValue;

        public int CellSize;
        public int Columns;
        public int Rows;
        public int TeamCount;
        // World XZ of the corner of cell (0, 0).
        public float2 Origin;
        public NativeArray<ushort> Counts;
        // Count > 0 as of the last Publish.
        public NativeArray<byte> Visible;
        // Touched stretch (first, last column) of each team row since the
        // last Publish; an untouched row starts at int.MaxValue.
        private NativeArray<int2> touched;
        private NativeList<int> touchedRows;
        // Half widths of the rows of each disk, its top row first.
        private NativeList<int> diskRows;
        // (first row, reach) per disk.
        private NativeList<int2> disks;

        public C3VisionGrid(float width, float height, int cellSize, int teamCount, Allocator allocator)
        {
            if (teamCount is < 0 or > C3VisionTeam.Maximum)
                throw new ArgumentOutOfRangeException(nameof(teamCount));
            if (cellSize < 1) throw new ArgumentOutOfRangeException(nameof(cellSize));
            CellSize = cellSize;
            Columns = math.max(1, (int)math.ceil(width / cellSize));
            Rows = math.max(1, (int)math.ceil(height / cellSize));
            TeamCount = teamCount;
            Origin = new float2(-width, -height) * 0.5f;
            int length = checked(Columns * Rows * teamCount);
            Counts = new NativeArray<ushort>(length, allocator);
            Visible = new NativeArray<byte>(length, allocator);
            touched = new NativeArray<int2>(Rows * teamCount, allocator);
            for (int row = 0; row < touched.Length; row++) touched[row] = new int2(int.MaxValue, int.MinValue);
            touchedRows = new NativeList<int>(allocator);
            diskRows = new NativeList<int>(allocator);
            disks = new NativeList<int2>(allocator);
        }

        public readonly int CellCount => Columns * Rows;
        public readonly bool IsCreated => Counts.IsCreated;

        public void Dispose()
        {
            if (!Counts.IsCreated) return;
            Counts.Dispose();
            Visible.Dispose();
            touched.Dispose();
            touchedRows.Dispose();
            diskRows.Dispose();
            disks.Dispose();
        }

        // Positions outside the map clamp to its edge cells.
        public readonly int CellOf(float2 position)
        {
            int2 cell = math.clamp((int2)math.floor((position - Origin) / CellSize), 0,
                new int2(Columns - 1, Rows - 1));
            return cell.y * Columns + cell.x;
        }

        public readonly bool IsVisible(int team, int cell) => Visible[team * CellCount + cell] != 0;

        // Every team whose published view shows the cell.
        public readonly ulong VisibleTeams(int cell)
        {
            ulong mask = 0;
            for (int team = 0; team < TeamCount; team++)
                if (Visible[team * CellCount + cell] != 0) mask |= 1UL << team;
            return mask;
        }

        // The original's sight test between two of its one-unit cells this
        // far apart (strength = radius - round(distance), visible while
        // positive). A distance between cells is never an exact half, so the
        // rounding mode does not matter.
        public static bool RadiusSees(int radius, int2 offset) =>
            (int)math.round(math.sqrt(math.lengthsq(offset))) < radius;

        // Returns the disk for a sight radius in the original's world units,
        // adding it when new. Cells d apart on an axis hold one-unit cells at least
        // max(0, CellSize * |d| - (CellSize - 1)) apart on it.
        public int AddDisk(int radius)
        {
            int reach = 0;
            while (RadiusSees(radius, new int2(Closest(reach + 1), 0))) reach++;
            int first = diskRows.Length;
            for (int z = -reach; z <= reach; z++)
            {
                int half = 0;
                while (RadiusSees(radius, new int2(Closest(half + 1), Closest(z)))) half++;
                diskRows.Add(half);
            }
            disks.Add(new int2(first, reach));
            return disks.Length - 1;
        }

        private readonly int Closest(int offset) => math.max(0, CellSize * math.abs(offset) - (CellSize - 1));

        public void Stamp(int team, int cell, int disk, int delta)
        {
            int2 center = new(cell % Columns, cell / Columns);
            int2 range = disks[disk];
            int top = math.max(center.y - range.y, 0);
            int bottom = math.min(center.y + range.y, Rows - 1);
            for (int row = top; row <= bottom; row++)
            {
                int2 span = Span(center, disk, row);
                Add(team, row, span.x, span.y, delta);
            }
        }

        // Moves a source: the same as removing it at one cell and adding it at
        // another, but for the same team and disk only the cells where the two
        // disks differ change, a few per row for a short move.
        public void Move(int team, int from, int fromDisk, int nextTeam, int to, int toDisk)
        {
            if (team != nextTeam || fromDisk != toDisk)
            {
                Stamp(team, from, fromDisk, -1);
                Stamp(nextTeam, to, toDisk, 1);
                return;
            }
            if (from == to) return;
            int2 old = new(from % Columns, from / Columns);
            int2 next = new(to % Columns, to / Columns);
            int reach = disks[toDisk].y;
            int top = math.max(math.min(old.y, next.y) - reach, 0);
            int bottom = math.min(math.max(old.y, next.y) + reach, Rows - 1);
            for (int row = top; row <= bottom; row++)
            {
                int2 a = Span(old, fromDisk, row);
                int2 b = Span(next, toDisk, row);
                // Old cells the new disk leaves, then new cells it adds.
                Add(team, row, a.x, math.min(a.y, b.x - 1), -1);
                Add(team, row, math.max(a.x, b.y + 1), a.y, -1);
                Add(team, row, b.x, math.min(b.y, a.x - 1), 1);
                Add(team, row, math.max(b.x, a.y + 1), b.y, 1);
            }
        }

        // The columns a disk centred on a cell covers in a row; empty (first
        // after last) when it misses the row.
        private readonly int2 Span(int2 center, int disk, int row)
        {
            int2 range = disks[disk];
            int z = row - center.y;
            if (math.abs(z) > range.y) return new int2(0, -1);
            int half = diskRows[range.x + range.y + z];
            return new int2(math.max(0, center.x - half), math.min(Columns - 1, center.x + half));
        }

        private void Add(int team, int row, int low, int high, int delta)
        {
            if (low > high) return;
            int start = team * CellCount + row * Columns;
            for (int x = low; x <= high; x++)
                Counts[start + x] = (ushort)(Counts[start + x] + delta);
            int teamRow = team * Rows + row;
            int2 span = touched[teamRow];
            if (span.x == int.MaxValue) touchedRows.Add(teamRow);
            touched[teamRow] = new int2(math.min(span.x, low), math.max(span.y, high));
        }

        // Publishes the touched cells whose visibility changed since the last
        // call; a cell that dropped to zero and came back in between is no flip.
        public void Publish(NativeList<C3VisionFlip> flips)
        {
            foreach (int teamRow in touchedRows)
            {
                int2 span = touched[teamRow];
                touched[teamRow] = new int2(int.MaxValue, int.MinValue);
                int team = teamRow / Rows;
                int start = team * CellCount + teamRow % Rows * Columns;
                for (int x = span.x; x <= span.y; x++)
                {
                    int slot = start + x;
                    byte visible = Counts[slot] != 0 ? (byte)1 : (byte)0;
                    if (visible == Visible[slot]) continue;
                    Visible[slot] = visible;
                    flips.Add(new C3VisionFlip(team, slot - team * CellCount, visible != 0));
                }
            }

            touchedRows.Clear();
        }
    }
}
