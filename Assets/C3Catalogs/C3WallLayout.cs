// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3Gameplay
{
    // The original's wall raster. A wall is a chain of one-unit cells; each
    // cell holds one piece at its centre. Cells are the original's cells:
    // x = floor(original X), y = floor(original Z). A Unity cell
    // (floor(x), floor(z)) is the original's (x, -z - 1); that is the only
    // conversion, done by FromUnityCell/UnityCenter.
    public static class C3WallLayout
    {
        public const int GateSpriteFirst = 14;
        public const int SpriteCount = 18;

        // The original's direction tables.
        [C3ProcessShared("constant table")]
        private static readonly int[] Gd8 = { 7, 6, 5, 0, 0, 4, 1, 2, 3 };
        [C3ProcessShared("constant table")]
        private static readonly int[] Dx8 = { 0, 1, 1, 1, 0, -1, -1, -1 };
        [C3ProcessShared("constant table")]
        private static readonly int[] Dy8 = { -1, -1, 0, 1, 1, 1, 0, -1 };

        public static int2 FromUnityCell(int2 unityCell) =>
            new(unityCell.x, -unityCell.y - 1);

        public static int2 ToUnityCell(int2 gridCell) =>
            new(gridCell.x, -gridCell.y - 1);

        public static float2 UnityCenter(int2 gridCell) =>
            new(gridCell.x + 0.5f, -(gridCell.y + 0.5f));

        public static int2 WallCellAt(float2 unityPosition) =>
            new((int)math.floor(unityPosition.x),
                (int)math.floor(-unityPosition.y));

        public static int Direction(int2 delta) => Gd8[delta.x * 3 + delta.y + 4];

        public static int2 Delta(int direction) =>
            new(Dx8[direction & 7], Dy8[direction & 7]);

        public static bool AreAdjacent(int2 left, int2 right)
        {
            int2 delta = math.abs(right - left);
            return math.cmax(delta) == 1;
        }

        // The sprite of each cell, as the original picks it.
        public static void CreateSprites(IReadOnlyList<int2> cells, List<int> sprites)
        {
            sprites.Clear();
            if (cells.Count == 0) return;
            if (cells.Count == 1)
            {
                sprites.Add(2);
                return;
            }

            for (int index = 0; index < cells.Count; index++)
            {
                if (index == 0)
                {
                    sprites.Add(Direction(cells[1] - cells[0]) & 3);
                    continue;
                }

                int incoming = Direction(cells[index] - cells[index - 1]);
                if (index == cells.Count - 1)
                {
                    sprites.Add(incoming & 3);
                    continue;
                }

                int outgoing = Direction(cells[index + 1] - cells[index]);
                int turn = (outgoing - incoming) & 7;
                if (turn > 3) turn -= 8;
                sprites.Add(math.abs(turn) switch
                {
                    0 => incoming & 3,
                    1 => turn < 0 ? 4 + ((incoming + 4) & 7) : 4 + ((incoming + 9) & 7),
                    _ => 12
                });
            }
        }

        // The center of a gate: a straight piece converts to the gate sprite
        // that spans it.
        public static int GateSprite(int wallSprite) => wallSprite switch
        {
            0 => 15,
            1 => 16,
            2 => 14,
            3 => 17,
            _ => -1
        };

        // The line a straight sprite runs along: sprite s is direction s or s+4.
        public static int2 StraightDelta(int wallSprite) => Delta(wallSprite);

        // The gate footprint: its object mask (the posts) plus the door cells
        // drawn as wall. MapDrawCollision writes the map's own collision
        // layer, under the object masks, so a '0' only clears what the door
        // drew and never a post; open diagonal gates keep their towers.
        // Door and mask cells are both centered on the gate's anchor cell.
        // door: the gate's door cells (C3WallCustomRow.DoorOpen/DoorClosed),
        // '1' a door cell, rows along original +Z like mask rows.
        public static int2[] GateFootprint(IReadOnlyList<int2> objectMask, IReadOnlyList<string> door)
        {
            HashSet<int2> cells = new(objectMask);
            int rows = door.Count, columns = door[0].Length;
            for (int row = 0; row < rows; row++)
            {
                for (int column = 0; column < columns; column++)
                {
                    if (door[row][column] == '1')
                        cells.Add(new int2(column - columns / 2, row - rows / 2));
                }
            }

            int2[] result = new int2[cells.Count];
            cells.CopyTo(result);
            Array.Sort(result, static (left, right) =>
                left.y != right.y ? left.y.CompareTo(right.y) : left.x.CompareTo(right.x));
            return result;
        }

        // The wall being laid in build mode. Corners are the cell counts kept
        // by earlier clicks (cornPt).
        public sealed class Cluster
        {
            private const int MaximumSteps = 4096;
            private readonly List<int2> cells = new();
            private readonly List<int> corners = new();
            private int2 last;

            public IReadOnlyList<int2> Cells => cells;
            public int CornerCount => corners.Count;
            public int2 Final { get; private set; }

            public void Clear()
            {
                cells.Clear();
                corners.Clear();
            }

            public void UndoSegment()
            {
                if (corners.Count == 0) return;
                int count = corners[^1];
                if (count < cells.Count) cells.RemoveRange(count, cells.Count - count);
                if (cells.Count > 0) last = cells[^1];
            }

            public void SetPreviousSegment()
            {
                if (corners.Count == 0) return;
                UndoSegment();
                if (corners.Count > 1)
                {
                    corners.RemoveAt(corners.Count - 1);
                    UndoSegment();
                }
            }

            public void KeepSegment()
            {
                corners.Add(cells.Count);
                last = cells[^1];
            }

            // ConnectToPoint: extends the last kept cell to the target one cell
            // per step, turning at most 45 degrees per piece (90 from a straight
            // run), so corners come out as the original's corner sprites.
            public void ConnectToPoint(int2 target)
            {
                if (cells.Count == 0)
                {
                    last = Final = target;
                    cells.Add(target);
                    corners.Add(1);
                    return;
                }

                Final = target;
                if (target.Equals(last)) return;
                int2 current = last;
                for (int step = 0; ; step++)
                {
                    if (step == MaximumSteps)
                        throw new InvalidOperationException("The wall raster did not reach its target.");
                    if (cells.Count < 2)
                    {
                        current = last + math.clamp(target - last, -1, 1);
                        cells.Add(current);
                    }
                    else
                    {
                        int2 head = cells[^1];
                        int incoming = Direction(head - cells[^2]);
                        int2 delta = math.clamp(target - current, -1, 1);
                        int turn = (Direction(delta) - incoming) & 7;
                        if (turn > 3) turn -= 8;
                        bool straight = (incoming & 1) == 0;
                        if (math.abs(turn) > 1 && !(math.abs(turn) == 2 && straight))
                        {
                            int limit = straight ? 2 : 1;
                            delta = Delta(incoming + (turn < 0 ? -limit : limit));
                        }

                        current = head + delta;
                        cells.Add(current);
                    }

                    if (current.Equals(target)) break;
                }
            }
        }
        // C3Runtime.C3ProcessSharedAttribute, which this assembly cannot see;
        // C3StaticStateTests matches it by name.
        [System.AttributeUsage(System.AttributeTargets.Field | System.AttributeTargets.Property)]
        private sealed class C3ProcessSharedAttribute : System.Attribute
        {
            public C3ProcessSharedAttribute(string reason) => Reason = reason;

            public string Reason { get; }
        }
    }
}
