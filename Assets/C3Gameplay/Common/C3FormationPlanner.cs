// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Gameplay
{
    public readonly struct C3FormationMemberSnapshot
    {
        public C3FormationMemberSnapshot(
            ulong entityId,
            float2 position,
            float radiusTiles)
        {
            EntityId = entityId;
            Position = position;
            RadiusTiles = radiusTiles;
        }

        public ulong EntityId { get; }
        public float2 Position { get; }
        public float RadiusTiles { get; }
    }

    public readonly struct C3FormationPlan
    {
        internal C3FormationPlan(
            float2 center,
            float2 direction,
            float spacing,
            ulong[] entityIds,
            float2[] destinations,
            int[] occupiedCells,
            int[] cellMembers,
            int columns,
            int rows,
            bool centerOnFirstRow)
        {
            Center = center;
            Middle = centerOnFirstRow ? center - direction * ((rows - 1) * 0.5f * spacing) : center;
            Direction = direction;
            Spacing = spacing;
            EntityIds = entityIds;
            Destinations = destinations;
            OccupiedCells = occupiedCells;
            CellMembers = cellMembers;
            Columns = columns;
            Rows = rows;
        }

        public float2 Center { get; }
        // The grid's middle, wherever the plan centred.
        public float2 Middle { get; }
        public float2 Direction { get; }
        public float Spacing { get; }
        public ulong[] EntityIds { get; }
        public float2[] Destinations { get; }
        public int[] OccupiedCells { get; }
        public int[] CellMembers { get; }
        public int Columns { get; }
        public int Rows { get; }
    }

    // One group of a move: a squad, or the selection's loose units.
    public struct C3MoveGroup
    {
        public bool Squad;
        public float2 Position;
        public float2 Facing;
        // The grid's extent, and how far its front edge lies ahead of the
        // point a plan centres on.
        public float Width;
        public float Depth;
        public float Front;
        public float2 Target;
        public float2 Direction;
    }

    public static class C3FormationPlanner
    {
        private static readonly ProfilerMarker BuildMarker = new("C3.Formation.TryBuild");
        private const float MinimumRadiusTiles = 0.1875f;
        private const float TileDiameterScale = 4f;
        private const float LineShift = 1f;

        public static bool TryBuild(
            IReadOnlyList<C3FormationMemberSnapshot> members,
            float2 targetCenter,
            float2 targetDirection,
            out C3FormationPlan plan,
            bool centerOnFirstRow = false,
            bool linear = false)
        {
            using var buildScope = BuildMarker.Auto();
            if (members == null || members.Count == 0 ||
                !math.all(math.isfinite(targetCenter)) ||
                !math.all(math.isfinite(targetDirection)) ||
                math.lengthsq(targetDirection) <= 0.000001f)
            {
                plan = default;
                return false;
            }

            float2 direction = math.normalize(targetDirection);
            float2 side = new(-direction.y, direction.x);
            AssignedMember[] orderedMembers = new AssignedMember[members.Count];
            HashSet<ulong> uniqueMembers = new(members.Count);
            float maximumRadius = MinimumRadiusTiles;
            for (int index = 0; index < members.Count; index++)
            {
                C3FormationMemberSnapshot member = members[index];
                if (member.EntityId == 0 ||
                    !uniqueMembers.Add(member.EntityId) ||
                    !math.all(math.isfinite(member.Position)) ||
                    !math.isfinite(member.RadiusTiles) ||
                    member.RadiusTiles < 0f)
                {
                    plan = default;
                    return false;
                }

                float2 offset = member.Position - targetCenter;
                orderedMembers[index] = new AssignedMember(
                    member,
                    index,
                    math.dot(offset, side),
                    math.dot(offset, -direction));
                maximumRadius = math.max(maximumRadius, member.RadiusTiles);
            }

            Array.Sort(orderedMembers, static (left, right) =>
            {
                int projection = left.LateralProjection.CompareTo(
                    right.LateralProjection);
                return projection != 0
                    ? projection
                    : left.Ordinal.CompareTo(right.Ordinal);
            });
            float spacing = maximumRadius * TileDiameterScale;
            int columns, rows;
            if (linear)
            {
                columns = members.Count;
                rows = 1;
            }
            else
            {
                CalculateGrid(members.Count, out columns, out rows);
            }
            ulong[] entityIds = new ulong[members.Count];
            float2[] destinations = new float2[members.Count];
            int[] occupiedCells = new int[members.Count];
            int[] cellMembers = new int[columns * rows];
            Array.Fill(cellMembers, -1);
            IComparer<AssignedMember> depthComparer =
                Comparer<AssignedMember>.Create(static (left, right) =>
                {
                    int projection = left.DepthProjection.CompareTo(
                        right.DepthProjection);
                    return projection != 0
                        ? projection
                        : left.Ordinal.CompareTo(right.Ordinal);
                });

            int memberIndex = 0;
            for (int column = 0; column < columns; column++)
            {
                int remainder = members.Count % rows;
                int countInColumn = column == 0 && remainder != 0
                    ? remainder
                    : rows;
                Array.Sort(
                    orderedMembers,
                    memberIndex,
                    countInColumn,
                    depthComparer);
                int startRow = rows - countInColumn;
                for (int row = startRow; row < rows; row++)
                {
                    float lateral =
                        (column - columns * 0.5f + 0.5f) * spacing;
                    float depth =
                        (centerOnFirstRow ? -row : rows * 0.5f - row - 0.5f) * spacing;
                    destinations[memberIndex] =
                        targetCenter + side * lateral + direction * depth;
                    entityIds[memberIndex] =
                        orderedMembers[memberIndex].Member.EntityId;
                    int cell = row * columns + column;
                    occupiedCells[memberIndex] = cell;
                    cellMembers[cell] = orderedMembers[memberIndex].Ordinal;
                    memberIndex++;
                }
            }

            plan = new C3FormationPlan(
                targetCenter,
                direction,
                spacing,
                entityIds,
                destinations,
                occupiedCells,
                cellMembers,
                columns,
                rows,
                centerOnFirstRow);
            return true;
        }

        // The original's rotating group formation, set up on a move: squads
        // keep their offsets from the squads' mean position, turned from their
        // mean facing to the move's and negated past 90 degrees (UseReflect);
        // each keeps its facing relative to that mean. Under StaticDir (Ctrl)
        // offsets and facings stay as they are. Loose units take the target.
        public static void LayoutGroups(C3MoveGroup[] groups, float2 target, float2 direction, in C3FormationBrush brush,
            bool keepFacing = false)
        {
            direction = math.normalizesafe(direction, new float2(0, 1));
            float2 anchor = default;
            float2 facing = default;
            int squads = 0;
            foreach (C3MoveGroup group in groups)
            {
                if (!group.Squad) continue;
                anchor += group.Position;
                facing += group.Facing;
                squads++;
            }

            anchor /= math.max(squads, 1);
            facing = math.lengthsq(facing) > 1e-12f ? math.normalize(facing) : new float2(1, 0);
            // Ctrl keeps every squad's own facing and offset, scattered or not.
            if (!keepFacing && Scattered(groups, brush.MaxGroupsAngle, brush.MaxGroupsDistance))
            {
                LayoutLines(groups, target, direction, facing, brush.MaxLineWidth, brush.RowShift);
                return;
            }

            float2 turn = keepFacing ? new float2(1, 0)
                : new float2(math.dot(direction, facing), direction.y * facing.x - direction.x * facing.y);
            float reflect = turn.x < 0 ? -1 : 1;
            for (int index = 0; index < groups.Length; index++)
            {
                ref C3MoveGroup group = ref groups[index];
                group.Target = target;
                group.Direction = direction;
                if (!group.Squad) continue;
                group.Target += reflect * Rotate(group.Position - anchor, turn);
                group.Direction = Rotate(group.Facing, turn);
            }
        }

        // The original scatters a formation when any two groups face more
        // than MaxGroupsAngle apart, or squads are not chained by links
        // shorter than MaxGroupsDist.
        private static bool Scattered(C3MoveGroup[] groups, float maxGroupsAngle, float maxGroupsDistance)
        {
            float cosine = math.cos(math.radians(maxGroupsAngle));
            for (int i = 0; i < groups.Length; i++)
                for (int j = 0; j < i; j++)
                    if (math.dot(groups[i].Facing, groups[j].Facing) < cosine) return true;

            bool[] chained = new bool[groups.Length];
            int last = Array.FindLastIndex(groups, group => group.Squad);
            if (last < 0) return false;
            chained[last] = true;
            for (bool grew = true; grew;)
            {
                grew = false;
                for (int i = 0; i < groups.Length; i++)
                    for (int j = 0; j < groups.Length && groups[i].Squad && !chained[i]; j++)
                        if (chained[j] && math.distance(Edge(groups[i]), Edge(groups[j])) < maxGroupsDistance)
                            chained[i] = grew = true;
            }

            for (int i = 0; i < groups.Length; i++)
                if (groups[i].Squad && !chained[i]) return true;
            return false;
        }

        // The original's line formation: groups sorted across the old facing;
        // the middle one takes the target and the rest pack outward until
        // MaxWidth, the overflow forming rows behind. Every group takes the
        // move's facing with its front edge on its row.
        private static void LayoutLines(C3MoveGroup[] groups, float2 target, float2 direction, float2 facing,
            float maxLineWidth, float rowShift)
        {
            int[] order = new int[groups.Length];
            float[] across = new float[groups.Length];
            for (int index = 0; index < groups.Length; index++)
            {
                order[index] = index;
                across[index] = math.dot(Edge(groups[index]), new float2(-facing.y, facing.x));
            }

            // The original's sort exchanges on strictly smaller keys, which
            // decides ties.
            for (int i = 0; i < order.Length - 1; i++)
                for (int j = i + 1; j < order.Length; j++)
                    if (across[order[j]] < across[order[i]])
                        (order[i], order[j]) = (order[j], order[i]);
            bool[] placed = new bool[groups.Length];
            float2 right = new(direction.y, -direction.x);
            float2 row = target;
            for (int remaining = groups.Length; remaining > 0; remaining = Array.FindAll(placed, done => !done).Length)
            {
                int middle = 0;
                for (int seen = 0; middle < order.Length; middle++)
                    if (!placed[order[middle]] && ++seen == (remaining + 1) / 2) break;
                C3MoveGroup first = groups[order[middle]];
                float depth = first.Depth;
                Place(ref groups[order[middle]], row, direction);
                placed[order[middle]] = true;
                if (remaining == 1) break;
                float room = maxLineWidth * 0.5f - first.Width * 0.5f - LineShift;
                float2 edge = right * (first.Width * 0.5f + LineShift);
                Locate(groups, order, placed, middle - 1, -1, row + edge, right, room, direction, ref depth);
                Locate(groups, order, placed, middle + 1, 1, row - edge, -right, room, direction, ref depth);
                row -= direction * (depth + rowShift);
            }
        }

        private static void Locate(C3MoveGroup[] groups, int[] order, bool[] placed, int index, int step,
            float2 start, float2 side, float room, float2 direction, ref float depth)
        {
            float2 cursor = start;
            for (; index >= 0 && index < order.Length; index += step)
            {
                ref C3MoveGroup group = ref groups[order[index]];
                if (placed[order[index]]) continue;
                if (math.distance(cursor, start) + group.Width > room) return;
                Place(ref group, cursor + side * (group.Width * 0.5f), direction);
                placed[order[index]] = true;
                cursor += side * (group.Width + LineShift);
                depth = math.max(depth, group.Depth);
            }
        }

        // The group's position as the original keeps it: a squad's front
        // edge; the loose units' selection group already stands there.
        private static float2 Edge(in C3MoveGroup group) =>
            group.Squad ? group.Position + group.Facing * group.Front : group.Position;

        private static void Place(ref C3MoveGroup group, float2 front, float2 direction)
        {
            group.Target = front - direction * group.Front;
            group.Direction = direction;
        }

        private static float2 Rotate(float2 value, float2 turn) =>
            new(turn.x * value.x - turn.y * value.y, turn.x * value.y + turn.y * value.x);

        private readonly struct AssignedMember
        {
            public AssignedMember(
                C3FormationMemberSnapshot member,
                int ordinal,
                float lateralProjection,
                float depthProjection)
            {
                Member = member;
                Ordinal = ordinal;
                LateralProjection = lateralProjection;
                DepthProjection = depthProjection;
            }

            public C3FormationMemberSnapshot Member { get; }
            public int Ordinal { get; }
            public float LateralProjection { get; }
            public float DepthProjection { get; }
        }

        private static void CalculateGrid(
            int memberCount,
            out int columns,
            out int rows)
        {
            int rowCount = (int)math.floor(math.sqrt(memberCount));
            int columnCount = rowCount << 1;
            rowCount >>= 1;
            if (memberCount < 4)
            {
                rowCount = 1;
                columnCount = memberCount;
            }

            for (int pass = 0; pass < 2; pass++)
            {
                int capacity = rowCount * columnCount;
                if (capacity >= memberCount)
                {
                    break;
                }

                if (capacity + rowCount >= memberCount)
                {
                    columnCount++;
                }
                else if (capacity + columnCount >= memberCount)
                {
                    rowCount++;
                }
                else
                {
                    rowCount++;
                    columnCount++;
                }
            }

            for (int pass = 0; pass < 4; pass++)
            {
                if (rowCount * (columnCount - 1) >= memberCount)
                {
                    columnCount--;
                }
                else if ((rowCount - 1) * columnCount >= memberCount)
                {
                    rowCount--;
                }
                else
                {
                    break;
                }
            }

            columns = columnCount;
            rows = rowCount;
        }
    }
}
