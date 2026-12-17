// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Mathematics;

namespace C3Navigation
{
    // The original's bridge: a start piece, spans and an end piece in a
    // line, owned by nobody. Each piece lies over a corridor of
    // bridge-tagged navigation cells, which land units cross and ships,
    // entering only open water, do not. Its pieces and sizes are the
    // gameplay data's (C3BridgeRules); the walkway a land unit stands on
    // rides on the navigation map.
    public static class C3Bridge
    {
        // A start or end piece's ramp falls from the deck, steeply past a
        // knee, to a foot pad on the ground. Its cells take RampTag, and land
        // units walk it by their distance from the deck's cells: the deck is
        // as wide as the ramp, so that distance runs along the bridge only.
        public const int RampTag = 11;
        // Land beside a piece takes SideTag, which no land unit enters: a
        // bridge is entered and left at its ends only. It lies above the
        // topology's build priority, as a steep slope's lock does, so no
        // region spans it and no path leads into it.
        public const int SideTag = 100;

        // The walkway over a map's pieces, which lie at the bridge's map
        // scale: the deck at the collider walkway's height over the pieces,
        // a ramp falling from it to its foot under them, by its knee its
        // share of the drop.
        public static C3BridgeWalkway Walkway(float mapScale, float height, float walkway, float footDepth,
            float modelScale, float kneeShare, float knee, float foot)
        {
            float deck = (height + walkway) * mapScale;
            float footHeight = (height - footDepth * modelScale) * mapScale;
            return new C3BridgeWalkway
            {
                Deck = deck, FootHeight = footHeight, KneeHeight = deck - (deck - footHeight) * kneeShare,
                Knee = knee, Foot = foot
            };
        }

        // Which bridge each piece belongs to: pieces in line, turned alike
        // and a span or less apart join one bridge (Layout). A bridge is
        // selected and deleted whole, never moved.
        public static int[] Bridges(C3BridgeRules bridge, IReadOnlyList<(float2 Position, float Yaw)> pieces)
        {
            var group = new int[pieces.Count];
            for (int index = 0; index < group.Length; index++) group[index] = index;
            int Root(int index)
            {
                while (group[index] != index) index = group[index] = group[group[index]];
                return index;
            }
            for (int first = 0; first < pieces.Count; first++)
                for (int second = first + 1; second < pieces.Count; second++)
                {
                    float turn = math.abs(((pieces[first].Yaw - pieces[second].Yaw) % 180f + 180f) % 180f);
                    if (math.min(turn, 180f - turn) > 1f) continue;
                    float2 apart = pieces[second].Position - pieces[first].Position;
                    float yaw = math.radians(pieces[first].Yaw - 90f);
                    float2 axis = new(math.sin(yaw), math.cos(yaw));
                    // An original map lays its pieces MapScale apart.
                    if (math.length(apart) > bridge.Span * bridge.MapScale * 1.1f || math.abs(axis.x * apart.y - axis.y * apart.x) > 0.3f) continue;
                    group[Root(second)] = Root(first);
                }
            for (int index = 0; index < group.Length; index++) group[index] = Root(index);
            return group;
        }

        // The pieces from one end to the other as the original lays them,
        // each span one of its two models at random; yaw in Unity degrees.
        // The end piece comes as near the far end as whole spans allow, where
        // the original adds up to two spans past it.
        public static List<(string Sid, float2 Position, float Yaw)> Layout(C3BridgeRules bridge, float2 from, float2 to,
            System.Random random)
        {
            float span = bridge.Span, end = bridge.EndOffset;
            float distance = math.distance(from, to);
            float2 direction = distance > 0.01f ? (to - from) / distance : new float2(1f, 0f);
            float yaw = math.degrees(math.atan2(direction.x, direction.y)) + 90f;
            int spans = math.max((int)math.round((distance - 2f * end) / span), 1);
            var pieces = new List<(string, float2, float)> { (bridge.Start, from, yaw) };
            float2 at = from + (end + span * 0.5f) * direction;
            for (int index = 0; index < spans; index++, at += direction * span)
                pieces.Add((bridge.Spans[random.Next(bridge.Spans.Count)], at, yaw));
            pieces.Add((bridge.End, at + direction * (end - span * 0.5f), yaw));
            return pieces;
        }

        // The navigation cells (map indices) a piece's corridor covers, with
        // their tags: its walkway along the bridge, so neighbours' walkways
        // meet and never overlap, and a cell's width of side beyond each
        // edge; a piece taken up leaves the others' cells alone. A ramp runs
        // from its pad behind the piece to the deck, which starts EndOffset
        // in front.
        public static void Corridor(ref C3NavigationMapBlob map, C3BridgeRules bridge, string sid, float2 position, float yaw,
            Dictionary<int, int> cells) =>
            Corridor(map.Width, map.Height, map.CellSize, map.RowDirection, bridge, sid, position, yaw, 1f, cells);

        // As above on a grid of the given size, for pieces at `scale` times
        // their own size: a map's are at the bridge's map scale.
        public static void Corridor(int width, int height, float cellSize, C3NavigationGridRowDirection rows,
            C3BridgeRules bridge, string sid, float2 position, float yaw, float scale, Dictionary<int, int> cells)
        {
            (float from, float to, int tag) = bridge.Role(sid) switch
            {
                C3BridgePieceRole.Start => (-bridge.Pad, bridge.EndOffset, RampTag),
                C3BridgePieceRole.End => (-bridge.EndOffset, bridge.Pad, RampTag),
                _ => (-bridge.Span * 0.5f, bridge.Span * 0.5f, C3ShoreBand.BridgeTag)
            };
            from *= scale;
            to *= scale;
            float radius = bridge.Radius * scale;
            float angle = math.radians(yaw - 90f);
            float2 axis = new(math.sin(angle), math.cos(angle));
            // A side wider than a cell's diagonal: a one-cell band along a
            // turned bridge is a staircase whose corners let a unit through.
            float side = cellSize * 1.5f;
            float reach = math.max(-from, to) + radius + side;
            float2 half = new float2(width, height) * cellSize * 0.5f;
            for (float x = position.x - reach; x <= position.x + reach; x += cellSize)
                for (float z = position.y - reach; z <= position.y + reach; z += cellSize)
                {
                    if (!C3NavigationMapQueries.TryWorldToCell(width, height, cellSize, rows, new float3(x, 0f, z), out int2 cell)) continue;
                    float2 center = new((cell.x + 0.5f) * cellSize - half.x, rows == C3NavigationGridRowDirection.NegativeZ
                        ? half.y - (cell.y + 0.5f) * cellSize
                        : (cell.y + 0.5f) * cellSize - half.y);
                    float2 offset = center - position;
                    float along = math.dot(offset, axis), across = math.abs(math.dot(offset, new float2(axis.y, -axis.x)));
                    if (along < from || along >= to || across > radius + side) continue;
                    int index = cell.y * width + cell.x;
                    // The sides close up to the pad's end: an opening beside the
                    // walkway lets a unit following its edge slip outside.
                    if (across <= radius) cells[index] = tag;
                    else cells.TryAdd(index, SideTag);
                }
        }

        // A map's bridges as the editor lays them: the original draws one
        // line of bridge cells over ramps and deck alike, which would lift a
        // unit onto the deck at once. Its cells the pieces' walkways leave go
        // back to land; sides close plain land only.
        public static void Restamp(C3BridgeRules bridge, int[] tags, int width, int height, float cellSize,
            C3NavigationGridRowDirection rows, IEnumerable<(string Sid, float2 Position, float Yaw)> pieces)
        {
            var corridor = new Dictionary<int, int>();
            var centers = new List<float2>();
            foreach ((string sid, float2 position, float yaw) in pieces)
            {
                Corridor(width, height, cellSize, rows, bridge, sid, position, yaw, bridge.MapScale, corridor);
                centers.Add(position);
            }
            if (centers.Count == 0) return;
            float2 half = new float2(width, height) * cellSize * 0.5f;
            float near = (bridge.Pad + bridge.Radius + 2f) * bridge.MapScale;
            for (int index = 0; index < tags.Length; index++)
            {
                if (tags[index] != C3ShoreBand.BridgeTag || corridor.ContainsKey(index)) continue;
                int column = index % width, row = index / width;
                float2 center = new((column + 0.5f) * cellSize - half.x, rows == C3NavigationGridRowDirection.NegativeZ
                    ? half.y - (row + 0.5f) * cellSize
                    : (row + 0.5f) * cellSize - half.y);
                foreach (float2 piece in centers)
                    if (math.distance(piece, center) < near)
                    {
                        tags[index] = 0;
                        break;
                    }
            }
            foreach ((int index, int tag) in corridor)
                if (tag != SideTag || tags[index] == 0) tags[index] = tag;
        }

        // Whether the straight line between two points passes a bridge's
        // side: a unit pushed outside it cannot follow its path along it.
        public static bool CrossesSide(ref C3NavigationMapBlob map, float2 from, float2 to)
        {
            int steps = (int)math.ceil(math.distance(from, to) / (map.CellSize * 0.25f));
            for (int step = 0; step <= steps; step++)
            {
                float2 at = math.lerp(from, to, steps == 0 ? 0f : step / (float)steps);
                if (C3NavigationMapQueries.TryWorldToCell(ref map, new float3(at.x, 0f, at.y), out C3NavigationCell cell) &&
                    map.Tags[cell.Row * map.Width + cell.Column] == SideTag) return true;
            }
            return false;
        }

        // A land unit's height over ground: on the deck over a bridge cell,
        // on the ramp's walkway over a ramp cell, smooth from the ground up.
        public static float Stand(float ground, ref C3NavigationMapBlob map, float3 at)
        {
            if (!C3NavigationMapQueries.TryWorldToCell(ref map, at, out C3NavigationCell cell)) return ground;
            int tag = map.Tags[cell.Row * map.Width + cell.Column];
            ref C3BridgeWalkway walkway = ref map.Bridge;
            if (tag == C3ShoreBand.BridgeTag) return math.max(ground, walkway.Deck);
            if (tag != RampTag) return ground;
            // The distance to the nearest deck cell's edge.
            float foot = walkway.Foot, knee = walkway.Knee;
            float half = map.CellSize * 0.5f, nearest = foot;
            int reach = (int)math.ceil(foot / map.CellSize);
            for (int row = math.max(cell.Row - reach, 0); row <= math.min(cell.Row + reach, map.Height - 1); row++)
                for (int column = math.max(cell.Column - reach, 0); column <= math.min(cell.Column + reach, map.Width - 1); column++)
                    if (map.Tags[row * map.Width + column] == C3ShoreBand.BridgeTag)
                        nearest = math.min(nearest, math.length(math.max(math.abs(at.xz -
                            C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(column, row)).xz) - half, 0f)));
            float height = nearest < knee
                ? math.lerp(walkway.Deck, walkway.KneeHeight, nearest / knee)
                : math.lerp(walkway.KneeHeight, walkway.FootHeight, (nearest - knee) / (foot - knee));
            return math.max(ground, height);
        }
    }
}
