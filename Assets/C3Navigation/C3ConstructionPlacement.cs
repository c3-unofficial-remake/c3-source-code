// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3World;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Navigation
{
    // What a wall piece is placed against: every standing wall piece by its
    // cell in the original's grid, the wall being laid, and the original's
    // half-cells that non-wall buildings occupy.
    public sealed class C3WallPlacementContext
    {
        public Dictionary<int2, (uint Owner, int Sprite, bool Gate)> Walls { get; } = new();

        // The original puts a ghost piece in every cell of the wall being
        // laid before it checks any, so the rules see the whole new wall as
        // standing.
        public Dictionary<int2, int> Laying { get; } = new();
        public HashSet<int2> BuildingCells { get; } = new();
        internal readonly Dictionary<int2, int> BlockerHeads = new();
        internal readonly List<int> BlockerLinks = new();
        internal readonly List<int> NearIndices = new();
        internal readonly List<C3ConstructionPlacementBlocker> NearBlockers = new();
        internal readonly HashSet<int2> Laid = new();

        public void Clear()
        {
            Walls.Clear();
            Laying.Clear();
            BuildingCells.Clear();
        }

        public void SetLaying(IReadOnlyList<int2> cells, IReadOnlyList<int> sprites)
        {
            Laying.Clear();
            for (int index = 0; index < cells.Count; index++) Laying[cells[index]] = sprites[index];
        }

        // A wall of any owner or a ghost; gates do not count.
        public bool IsWall(int2 cell) =>
            (Walls.TryGetValue(cell, out var wall) && !wall.Gate) || Laying.ContainsKey(cell);

        // A wall whose sprite is neither straight along an axis nor a tower.
        public bool IsDiagonalWall(int2 cell)
        {
            int sprite;
            if (Walls.TryGetValue(cell, out var wall) && !wall.Gate) sprite = wall.Sprite;
            else if (!Laying.TryGetValue(cell, out sprite)) return false;
            return sprite != 0 && sprite != 2 && sprite != 12;
        }

        // The original's half-cells an obstacle at a Unity position covers
        // (C3NavigationObstacleStamping's anchor and offsets).
        public void AddBuilding(float2 position, IEnumerable<int2> offsets)
        {
            int2 anchor = new((int)math.floor(position.x / C3ConstructionPlacement.NavigationCellSize),
                (int)math.floor(-position.y / C3ConstructionPlacement.NavigationCellSize));
            foreach (int2 offset in offsets) BuildingCells.Add(anchor + offset);
        }
    }

    public readonly struct C3ConstructionPlacementBlocker
    {
        public C3ConstructionPlacementBlocker(
            float2 position,
            float radius,
            ulong entityId,
            C3ResourceKind? resourceKind)
        {
            Position = position;
            Radius = radius;
            EntityId = entityId;
            ResourceKind = resourceKind;
        }

        public float2 Position { get; }
        public float Radius { get; }
        public ulong EntityId { get; }
        public C3ResourceKind? ResourceKind { get; }
        public bool IsResource => ResourceKind.HasValue;
    }

    public static class C3ConstructionPlacement
    {
        private static readonly ProfilerMarker WallLineMarker = new("C3.Construction.ValidateWallLine");
        internal static readonly IReadOnlyList<float2> AdjustedGroundOffsets = new float2[]
        {
            new(0f, 0f),
            new(-0.5f, 0f),
            new(0.5f, 0f),
            new(0f, -0.5f),
            new(0f, 0.5f),
            new(-0.5f, -0.5f),
            new(-0.5f, 0.5f),
            new(0.5f, -0.5f),
            new(0.5f, 0.5f),
            new(-1f, 0f),
            new(1f, 0f),
            new(0f, -1f),
            new(0f, 1f),
            new(-1f, -0.5f),
            new(-1f, 0.5f),
            new(-0.5f, -1f),
            new(0.5f, -1f),
            new(1f, -0.5f),
            new(1f, 0.5f),
            new(-0.5f, 1f),
            new(0.5f, 1f),
            new(-1f, -1f),
            new(-1f, 1f),
            new(1f, -1f),
            new(1f, 1f)
        };

        // The clearances, height delta and port point distance are the
        // gameplay data's (C3PlacementRules, on the construction catalog and
        // each definition).
        public const float NavigationCellSize = 0.5f;

        public static bool TryEnvironmentResourceKind(
            C3Scenery scenery,
            ContentKey content,
            out C3ResourceKind kind)
        {
            if (scenery.TryDepositKind(
                    content,
                    out C3ResourceDepositKind deposit))
            {
                kind = deposit switch
                {
                    C3ResourceDepositKind.Gold => C3ResourceKind.Gold,
                    C3ResourceDepositKind.Iron => C3ResourceKind.Iron,
                    C3ResourceDepositKind.Coal => C3ResourceKind.Coal,
                    _ => throw new System.ArgumentOutOfRangeException(
                        nameof(content))
                };
                return true;
            }

            if (content.Value.Equals(
                    scenery.FieldContent.Value,
                    System.StringComparison.Ordinal))
            {
                kind = C3ResourceKind.Food;
                return true;
            }

            kind = default;
            return false;
        }

        // A resource as the placement rule keeps a building off it: the
        // server's blockers and a bot's known resources are made alike.
        public static C3ConstructionPlacementBlocker ResourceBlocker(float2 position, ulong entityId, C3ResourceKind kind) =>
            new(position, 0f, entityId, kind);

        public static float2 SnapGround(float2 position) =>
            math.floor(position * 2f) * 0.5f + 0.25f;

        // result: Valid with the place found, or why the snapped cursor
        // itself is refused. occupied: as in Validate.
        public static bool TryFindAdjustedGround(
            C3ConstructionDefinition definition,
            float2 cursorPosition,
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            IReadOnlyList<C3ConstructionPlacementBlocker> blockers,
            float unitMargin,
            out float2 position,
            out C3ConstructionPlacementResult result,
            HashSet<int>? occupied = null,
            int quarters = 0)
        {
            float2 snapped = SnapGround(cursorPosition);
            result = C3ConstructionPlacementResult.Valid;
            for (int index = 0; index < AdjustedGroundOffsets.Count; index++)
            {
                float2 candidate = snapped + AdjustedGroundOffsets[index];
                C3ConstructionPlacementResult verdict = Validate(
                    definition,
                    candidate,
                    targetDepositEntityId: 0,
                    ref map,
                    dynamicTags,
                    ref terrain,
                    blockers,
                    unitMargin,
                    occupied,
                    quarters);
                if (verdict == C3ConstructionPlacementResult.Valid)
                {
                    position = candidate;
                    result = verdict;
                    return true;
                }

                if (index == 0) result = verdict;
            }

            position = cursorPosition;
            return false;
        }

        // occupied: map cells of sites the dynamic layer does not hold yet,
        // such as a client's ghosts; they count as obstacles. quarters: the
        // building's editor turn (C3BuildingTurn).
        public static C3ConstructionPlacementResult Validate(
            C3ConstructionDefinition definition,
            float2 position,
            ulong targetDepositEntityId,
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            IReadOnlyList<C3ConstructionPlacementBlocker> blockers,
            float unitMargin = 0f,
            HashSet<int>? occupied = null,
            int quarters = 0)
        {
            float minimumHeight = float.PositiveInfinity;
            float maximumHeight = float.NegativeInfinity;
            IReadOnlyList<int2> footprint = quarters == 0 ? definition.Footprint : C3BuildingTurn.Turn(definition.Footprint, quarters);
            for (int index = 0; index < footprint.Count; index++)
            {
                int2 offset = footprint[index];
                float2 cellPosition = position + new float2(
                    offset.x * NavigationCellSize,
                    -offset.y * NavigationCellSize);
                if (!C3NavigationMapQueries.TryWorldToCell(
                        ref map,
                        new float3(cellPosition.x, 0f, cellPosition.y),
                        out C3NavigationCell cell))
                {
                    return C3ConstructionPlacementResult.OutsideMap;
                }

                // The land profile stands in on water: the original's water
                // collision tags are not known.
                if (IsClosed(ref map, dynamicTags, occupied, cell))
                {
                    return C3ConstructionPlacementResult.BlockedTerrain;
                }

                float height = GroundHeight(ref terrain, ref map, cellPosition);
                minimumHeight = math.min(minimumHeight, height);
                maximumHeight = math.max(maximumHeight, height);
            }

            C3PlacementRules rules = definition.Placement;
            if (maximumHeight - minimumHeight > rules.MaximumHeightDelta)
            {
                return C3ConstructionPlacementResult.UnevenTerrain;
            }

            // The original's placement test keeps every footprint cell clear of other
            // obstacles within the building clearance cells (Chebyshev), so buildings
            // never touch and builders keep a way round them. Mines check only
            // their footprint. Only the dynamic layer counts: water and cliffs
            // are the footprint's concern, and a port stands at the shore.
            if (definition.PlacementKind != C3ConstructionPlacementKind.ResourceDeposit &&
                HasObstacleNearby(footprint, position, ref map, dynamicTags, occupied, world: true, rules.BuildingClearanceCells))
            {
                return C3ConstructionPlacementResult.BuildingNearby;
            }

            C3ConstructionPlacementResult blocked = FindBlocker(footprint,
                position, targetDepositEntityId, definition.PlacementKind, blockers, unitMargin, rules);
            if (blocked != C3ConstructionPlacementResult.Valid) return blocked;
            if (definition.IsPort && !TryPortResourcePoint(position, ref map, out _, rules.PortPointMinimumDistance, quarters))
                return C3ConstructionPlacementResult.NoWater;

            // The client runs this on its replicas: a blocker hidden in its fog
            // or a unit that moved since is the server's to find, and the
            // server's reply names it (C3EconomyCommandResult).
            return C3ConstructionPlacementResult.Valid;
        }

        // Whether the building's clearance ring at position reaches an
        // occupied cell, whatever the dynamic layer holds.
        // Whether land is closed at the cell: by the map, its dynamic layer
        // or the occupied cells.
        private static bool IsClosed(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags,
            HashSet<int>? occupied, C3NavigationCell cell) =>
            C3NavigationMapQueries.IsBlocked(ref map, dynamicTags, cell, C3NavigationTraversalProfiles.Land) ||
            occupied != null && occupied.Contains(cell.Row * map.Width + cell.Column);

        public static bool NearOccupied(C3ConstructionDefinition definition, float2 position,
            ref C3NavigationMapBlob map, HashSet<int> occupied, int quarters = 0) =>
            HasObstacleNearby(quarters == 0 ? definition.Footprint : C3BuildingTurn.Turn(definition.Footprint, quarters), position,
                ref map, default, occupied, world: false, definition.Placement.BuildingClearanceCells);

        public static void AddFootprintCells(IReadOnlyList<int2> footprint, float2 position,
            ref C3NavigationMapBlob map, HashSet<int> into)
        {
            for (int index = 0; index < footprint.Count; index++)
            {
                float2 cellPosition = position + new float2(
                    footprint[index].x * NavigationCellSize,
                    -footprint[index].y * NavigationCellSize);
                if (C3NavigationMapQueries.TryWorldToCell(ref map,
                        new float3(cellPosition.x, 0f, cellPosition.y), out C3NavigationCell cell))
                    into.Add(cell.Row * map.Width + cell.Column);
            }
        }

        private static bool HasObstacleNearby(IReadOnlyList<int2> footprint, float2 position,
            ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags, HashSet<int>? occupied, bool world,
            int clearanceCells)
        {
            for (int index = 0; index < footprint.Count; index++)
            {
                float2 cellPosition = position + new float2(
                    footprint[index].x * NavigationCellSize,
                    -footprint[index].y * NavigationCellSize);
                if (!C3NavigationMapQueries.TryWorldToCell(ref map,
                        new float3(cellPosition.x, 0f, cellPosition.y), out C3NavigationCell cell))
                    continue;
                int rowEnd = math.min(map.Height - 1, cell.Row + clearanceCells);
                int columnEnd = math.min(map.Width - 1, cell.Column + clearanceCells);
                for (int row = math.max(0, cell.Row - clearanceCells); row <= rowEnd; row++)
                {
                    for (int column = math.max(0, cell.Column - clearanceCells); column <= columnEnd; column++)
                    {
                        int cellIndex = row * map.Width + column;
                        if (occupied != null && occupied.Contains(cellIndex) || world &&
                            !C3NavigationTraversalProfiles.Land.CanEnterTag(dynamicTags.Resolve(cellIndex, 0)))
                            return true;
                    }
                }
            }

            return false;
        }

        // A laid wall: the original checks the cells last to first against
        // the whole new wall, and each cell is laid once. results[i] is Valid
        // for each cell the server lays, WallExists for a repeat of a cell
        // already laid by a later index. occupied: map cells closed beside
        // the dynamic layer, as Validate takes them.
        public static void ValidateWallLine(
            C3WallDefinition wall,
            IReadOnlyList<int2> cells,
            IReadOnlyList<int> sprites,
            uint playerSlot,
            C3WallPlacementContext context,
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            IReadOnlyList<C3ConstructionPlacementBlocker> blockers,
            List<C3ConstructionPlacementResult> results,
            float unitMargin = 0f,
            HashSet<int>? occupied = null)
        {
            using var sample = WallLineMarker.Auto();
            context.SetLaying(cells, sprites);
            results.Clear();
            for (int index = 0; index < cells.Count; index++) results.Add(C3ConstructionPlacementResult.Valid);
            // Each piece checks only the blockers within its reach, in their
            // order: every piece against every blocker of a long wall's
            // bounds took most of its ghost's frame.
            float widest = 0f, reach = 0f;
            foreach (C3ConstructionPlacementBlocker blocker in blockers)
                if (!blocker.IsResource) widest = math.max(widest, blocker.Radius);
            for (int index = 0; index < cells.Count; index++)
                reach = math.max(reach, BlockerReach(wall.Piece(sprites[index]).Footprint, widest, unitMargin, wall.Placement));
            Dictionary<int2, int> heads = context.BlockerHeads;
            List<int> links = context.BlockerLinks;
            heads.Clear();
            links.Clear();
            for (int index = 0; index < blockers.Count; index++)
            {
                int2 bucket = (int2)math.floor(blockers[index].Position / reach);
                links.Add(heads.TryGetValue(bucket, out int head) ? head : -1);
                heads[bucket] = index;
            }

            List<int> nearIndices = context.NearIndices;
            List<C3ConstructionPlacementBlocker> near = context.NearBlockers;
            HashSet<int2> laid = context.Laid;
            laid.Clear();
            for (int index = cells.Count - 1; index >= 0; index--)
            {
                if (laid.Contains(cells[index]))
                {
                    results[index] = C3ConstructionPlacementResult.WallExists;
                    continue;
                }

                nearIndices.Clear();
                int2 center = (int2)math.floor(C3WallLayout.UnityCenter(cells[index]) / reach);
                for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                        if (heads.TryGetValue(center + new int2(x, y), out int head))
                            for (int member = head; member >= 0; member = links[member])
                                nearIndices.Add(member);
                nearIndices.Sort();
                near.Clear();
                foreach (int blocker in nearIndices) near.Add(blockers[blocker]);
                results[index] = ValidateWallPiece(wall.Piece(sprites[index]), cells[index], playerSlot, context,
                    ref map, dynamicTags, ref terrain, near, unitMargin, occupied);
                if (results[index] == C3ConstructionPlacementResult.Valid) laid.Add(cells[index]);
            }
        }

        // The original's precise port point search, where a port's ships
        // appear and its fishing boats unload: of 72 rays whose point 11 out
        // is open water, the one reaching open water nearest (3..10 out),
        // pushed to at least minimumDistance (the rules') from the port. The original freezes the
        // point once the port is built; terrain never changes water, so
        // computing it at placement gives the same point. The original has
        // no water side: a port turned in the editor (C3BuildingTurn) turns
        // its rays, so ties fall as they would unturned.
        public static bool TryPortResourcePoint(float2 position, ref C3NavigationMapBlob map,
            out float2 point, float minimumDistance, int quarters = 0)
        {
            const int rays = 72;
            const int nearest = 3;
            const int farthest = 11;
            float bestDistance = float.MaxValue;
            int bestRay = -1;
            for (int ray = 0; ray < rays; ray++)
            {
                float2 direction = C3BuildingTurn.Turn(PortRayDirection(ray), quarters);
                if (!IsOpenWater(ref map, position + direction * farthest)) continue;
                float distance = farthest;
                for (int step = nearest; step < farthest; step++)
                {
                    if (!IsOpenWater(ref map, position + direction * step)) continue;
                    distance = step;
                    // The original's case ranges divide by the ray's own angle,
                    // so only rays 1 and 6 take the 1.1 handicap.
                    if (ray is 1 or 6) distance *= 1.1f;
                    break;
                }

                if (distance >= bestDistance) continue;
                bestDistance = distance;
                bestRay = ray;
            }

            point = bestRay < 0
                ? default
                : position + C3BuildingTurn.Turn(PortRayDirection(bestRay), quarters) *
                    math.max(bestDistance, minimumDistance);
            return bestRay >= 0;
        }

        // VectorRotateY of the original +X axis by 5 degrees per ray,
        // reflected into Unity's Z.
        private static float2 PortRayDirection(int ray)
        {
            math.sincos(math.radians(ray * 5f), out float sin, out float cos);
            return new float2(cos, -sin);
        }

        // GetMapCollisionTagInRadius(x, z, 1, True) is water: every map cell
        // within one unit is open water, so shore borders never pass.
        private static bool IsOpenWater(ref C3NavigationMapBlob map, float2 center)
        {
            const float radius = 1f;
            for (float x = -radius; x <= radius; x += NavigationCellSize)
            {
                for (float y = -radius; y <= radius; y += NavigationCellSize)
                {
                    if (x * x + y * y > radius * radius) continue;
                    float2 sample = center + new float2(x, y);
                    if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(sample.x, 0f, sample.y),
                            out C3NavigationCell cell) ||
                        C3NavigationMapQueries.GetTag(ref map, cell) != C3NavigationTraversalProfiles.WaterTag)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        // The original's wall placement check for one piece at a cell of its
        // grid, in its order. The original lays a piece over blocked cells as
        // long as one quarter of its own cell is open; it keeps clear of
        // other buildings and of other players' walls, and a piece near a
        // wall or an obstacle must close the gap to it. It never lays a
        // piece where a wall already stands.
        public static C3ConstructionPlacementResult ValidateWallPiece(
            C3WallPieceDefinition piece,
            int2 gridCell,
            uint playerSlot,
            C3WallPlacementContext context,
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            ref C3CombatTerrainBlob terrain,
            IReadOnlyList<C3ConstructionPlacementBlocker> blockers,
            float unitMargin = 0f,
            HashSet<int>? occupied = null)
        {
            if (context.Walls.TryGetValue(gridCell, out var standing) && !standing.Gate)
                return C3ConstructionPlacementResult.WallExists;
            float2 position = C3WallLayout.UnityCenter(gridCell);
            bool open = false;
            for (int quarter = 0; quarter < 4; quarter++)
            {
                if (!TryQuarterCell(ref map, position, quarter, out C3NavigationCell cell))
                    return C3ConstructionPlacementResult.OutsideMap;
                open |= !IsClosed(ref map, dynamicTags, occupied, cell);
            }

            if (!open) return C3ConstructionPlacementResult.BlockedTerrain;

            // The building scan covers half-cells -4-margin..3+margin around
            // the piece; a piece wider than one cell cuts its corners.
            int2 minimum = int.MaxValue, maximum = int.MinValue;
            foreach (int2 offset in piece.Footprint)
            {
                minimum = math.min(minimum, offset);
                maximum = math.max(maximum, offset);
            }

            int extent = math.cmax(maximum - minimum + 1);
            int margin = (extent - 2) / 2 + (extent % 2);
            int2 center = gridCell * 2 + 1;
            for (int i = -4 - margin; i <= 3 + margin; i++)
            {
                for (int j = -4 - margin; j <= 3 + margin; j++)
                {
                    if (margin == 1 && math.abs(i) + math.abs(j) > 7) continue;
                    if (context.BuildingCells.Contains(center + new int2(i, j)))
                        return C3ConstructionPlacementResult.BuildingNearby;
                }
            }

            for (int i = -2; i <= 2; i++)
            {
                for (int j = -2; j <= 2; j++)
                {
                    if ((i != 0 || j != 0) &&
                        context.Walls.TryGetValue(gridCell + new int2(i, j), out var wall) &&
                        wall.Owner != playerSlot && !wall.Gate)
                    {
                        return C3ConstructionPlacementResult.EnemyWall;
                    }
                }
            }

            int obstacles = 0;
            for (int i = -2; i <= 2; i++)
            {
                for (int j = -2; j <= 2; j++)
                {
                    if (IsObstacleCell(ref map, gridCell + new int2(i, j)))
                        obstacles |= 1 << NeighbourBit(i, j);
                }
            }

            if (!(ClosesWallGaps(gridCell, context) && ClosesObstacleGaps(obstacles)) &&
                !BridgesObstacle(gridCell, context, obstacles))
            {
                return C3ConstructionPlacementResult.WallGap;
            }

            float minimumHeight = float.PositiveInfinity;
            float maximumHeight = float.NegativeInfinity;
            foreach (int2 offset in piece.Footprint)
            {
                float2 cellPosition = position + new float2(
                    offset.x * NavigationCellSize,
                    -offset.y * NavigationCellSize);
                if (!C3NavigationMapQueries.TryWorldToCell(ref map,
                        new float3(cellPosition.x, 0f, cellPosition.y), out C3NavigationCell cell))
                {
                    return C3ConstructionPlacementResult.OutsideMap;
                }

                if (IsClosed(ref map, dynamicTags, occupied, cell)) continue;

                float height = GroundHeight(ref terrain, ref map, cellPosition);
                minimumHeight = math.min(minimumHeight, height);
                maximumHeight = math.max(maximumHeight, height);
                if (maximumHeight - minimumHeight > piece.Placement.MaximumHeightDelta)
                    return C3ConstructionPlacementResult.UnevenTerrain;
            }

            return FindBlocker(piece.Footprint, position, 0,
                C3ConstructionPlacementKind.Wall, blockers, unitMargin, piece.Placement);
        }

        // Every wall within two cells must connect to the piece through the
        // walls between them. Offsets are the original's cells; y runs along
        // the original's +Z.
        private static bool ClosesWallGaps(int2 cell, C3WallPlacementContext context)
        {
            bool W(int x, int y) => context.IsWall(cell + new int2(x, y));
            bool D(int x, int y) => context.IsDiagonalWall(cell + new int2(x, y));
            for (int i = -2; i <= 2; i++)
            {
                for (int j = -2; j <= 2; j++)
                {
                    int distance = math.abs(i) + math.abs(j);
                    if (distance == 0 || !W(i, j)) continue;
                    bool allowed = distance == 1 || (i, j) switch
                    {
                        (2, 0) => W(1, 0),
                        (0, 2) => W(0, 1),
                        (-2, 0) => W(-1, 0),
                        (0, -2) => W(0, -1),
                        (1, 1) => D(1, 1) || W(1, 0) || W(0, 1),
                        (-1, 1) => D(-1, 1) || W(-1, 0) || W(0, 1),
                        (-1, -1) => D(-1, -1) || W(-1, 0) || W(0, -1),
                        (1, -1) => D(1, -1) || W(1, 0) || W(0, -1),
                        (2, 1) => W(1, 0) || W(1, 1),
                        (1, 2) => W(1, 1) || W(0, 1),
                        (-1, 2) => W(0, 1) || W(-1, 1),
                        (-2, 1) => W(-1, 1) || W(-1, 0),
                        (-2, -1) => W(-1, 0) || W(-1, -1),
                        (-1, -2) => W(-1, -1) || W(0, -1),
                        (1, -2) => W(0, -1) || W(1, -1),
                        (2, -1) => W(1, -1) || W(1, 0),
                        (2, 2) => W(1, 1) || W(1, 0) || W(0, 1),
                        (-2, 2) => W(-1, 1) || W(-1, 0) || W(0, 1),
                        (-2, -2) => W(-1, -1) || W(-1, 0) || W(0, -1),
                        _ => W(1, -1) || W(1, 0) || W(0, -1)
                    };
                    if (!allowed) return false;
                }
            }

            return true;
        }

        // The nearest obstacle cell, searched by distance and then in the
        // original's order, decides: next to the piece is fine, two cells
        // away leaves a gap, farther needs obstacles between.
        private static bool ClosesObstacleGaps(int obstacles)
        {
            bool C(int x, int y) => (obstacles & (1 << NeighbourBit(x, y))) != 0;
            for (int distance = 1; distance <= 4; distance++)
            {
                for (int i = -2; i <= 2; i++)
                {
                    for (int j = -2; j <= 2; j++)
                    {
                        if (math.abs(i) + math.abs(j) != distance || !C(i, j)) continue;
                        return distance switch
                        {
                            1 => true,
                            2 => false,
                            3 => (i, j) switch
                            {
                                (2, 1) => C(1, 0) || C(1, 1),
                                (1, 2) => C(1, 1) || C(0, 1),
                                (-1, 2) => C(0, 1) || C(-1, 1),
                                (-2, 1) => C(-1, 1) || C(-1, 0),
                                (-2, -1) => C(-1, 0) || C(-1, -1),
                                (-1, -2) => C(-1, -1) || C(0, -1),
                                (1, -2) => C(0, -1) || C(1, -1),
                                _ => C(1, -1) || C(1, 0)
                            },
                            _ => (i, j) switch
                            {
                                (2, 2) => C(1, 1) || C(1, 0) || C(0, 1),
                                (-2, 2) => C(-1, 1) || C(-1, 0) || C(0, 1),
                                (-2, -2) => C(-1, -1) || C(-1, 0) || C(0, -1),
                                _ => C(1, -1) || C(1, 0) || C(0, -1)
                            }
                        };
                    }
                }
            }

            return true;
        }

        // Run when either rule above refuses: a wall that already bridges the
        // obstacle lets the piece through. Two of the original's branches test
        // other cells than their mirror images (the (-1, +1) corner and the
        // (-2, +1) knight move); they are kept.
        private static bool BridgesObstacle(int2 cell, C3WallPlacementContext context, int obstacles)
        {
            bool C(int x, int y) => (obstacles & (1 << NeighbourBit(x, y))) != 0;
            bool W(int x, int y) => context.IsWall(cell + new int2(x, y));
            bool allowed = false;
            bool corner = false;
            if (C(-1, -1)) { allowed = W(-1, 0) || W(0, -1); corner = true; }
            if (C(1, -1)) { allowed = W(1, 0) || W(0, -1); corner = true; }
            if (C(-1, 1)) { allowed = W(1, 0) || W(0, -1); corner = true; }
            if (C(1, 1)) { allowed = W(1, 0) || W(0, 1); corner = true; }
            if (!corner && C(2, 0)) { allowed = W(1, 0); corner = true; }
            if (!corner && C(-2, 0)) { allowed = W(-1, 0); corner = true; }
            if (!corner && C(0, 2)) { allowed = W(0, 1); corner = true; }
            if (!corner && C(0, -2)) allowed = W(0, -1);
            if (!allowed && C(-2, -2)) allowed = W(-1, -1);
            if (!allowed && C(2, -2)) allowed = W(1, -1);
            if (!allowed && C(-2, 2)) allowed = W(-1, 1);
            if (!allowed && C(2, 2)) allowed = W(1, 1);
            if (!allowed && C(-2, -1) && !C(-1, -2)) allowed = W(-1, -1) || W(-1, 0);
            if (!allowed && C(-1, -2) && !C(-2, -1)) allowed = W(-1, -1) || W(0, -1);
            if (!allowed && C(2, -1) && !C(1, -2)) allowed = W(1, -1) || W(1, 0);
            if (!allowed && C(1, -2) && !C(2, -1)) allowed = W(1, -1) || W(0, -1);
            if (!allowed && C(2, 1) && !C(1, 2)) allowed = W(1, 1) || W(1, 0);
            if (!allowed && C(1, 2) && !C(2, 1)) allowed = W(1, 1) || W(0, 1);
            if (!allowed && C(-2, 1) && !C(-1, 2)) allowed = W(-1, -1) || W(-1, 0);
            if (!allowed && C(-1, 2) && !C(-2, 1)) allowed = W(-1, 1) || W(0, 1);
            return allowed;
        }

        private static int NeighbourBit(int x, int y) => (x + 2) * 5 + y + 2;

        // All four quarters of the cell carry map collision. Buildings and
        // walls are obstacle stamps, not map collision, so they never count.
        private static bool IsObstacleCell(ref C3NavigationMapBlob map, int2 cell)
        {
            float2 position = C3WallLayout.UnityCenter(cell);
            for (int quarter = 0; quarter < 4; quarter++)
            {
                if (!TryQuarterCell(ref map, position, quarter, out C3NavigationCell sample) ||
                    !C3NavigationMapQueries.IsBlocked(ref map, sample, C3NavigationTraversalProfiles.Land))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryQuarterCell(ref C3NavigationMapBlob map, float2 cellCenter, int quarter,
            out C3NavigationCell cell)
        {
            float2 sample = cellCenter + new float2(
                (quarter & 1) == 0 ? -0.25f : 0.25f,
                (quarter & 2) == 0 ? -0.25f : 0.25f);
            return C3NavigationMapQueries.TryWorldToCell(ref map, new float3(sample.x, 0f, sample.y), out cell);
        }

        // How far, on either axis, a blocker can stand from a cursor point and
        // still refuse the building there or at any place TryFindAdjustedGround
        // tries: the snap, the adjustment, the footprint, a cell's half and
        // the widest clearance a blocker keeps. widestRadius: the widest unit
        // blocker's radius.
        public static float BlockerReach(IReadOnlyList<int2> footprint, float widestRadius, float unitMargin,
            in C3PlacementRules rules)
        {
            int extent = 0;
            for (int index = 0; index < footprint.Count; index++)
                extent = math.max(extent, math.cmax(math.abs(footprint[index])));
            float clearance = math.max(math.max(rules.DepositClearance, rules.StoneClearance),
                math.max(rules.FoodClearance, math.max(widestRadius, rules.UnitClearance) + unitMargin));
            return extent * NavigationCellSize + 2f + clearance;
        }

        internal static C3ConstructionPlacementResult FindBlocker(
            IReadOnlyList<int2> footprint,
            float2 position,
            ulong targetDepositEntityId,
            C3ConstructionPlacementKind placementKind,
            IReadOnlyList<C3ConstructionPlacementBlocker> blockers,
            float unitMargin,
            in C3PlacementRules rules)
        {
            for (int blockerIndex = 0;
                 blockerIndex < blockers.Count;
                 blockerIndex++)
            {
                C3ConstructionPlacementBlocker blocker = blockers[blockerIndex];
                float clearance = Clearance(blocker, targetDepositEntityId, placementKind, unitMargin, rules);
                if (clearance <= 0f)
                {
                    continue;
                }

                for (int footprintIndex = 0;
                     footprintIndex < footprint.Count;
                     footprintIndex++)
                {
                    int2 offset = footprint[footprintIndex];
                    float2 cellPosition = position + new float2(
                        offset.x * NavigationCellSize,
                        -offset.y * NavigationCellSize);
                    if (Overlaps(blocker, clearance, cellPosition))
                    {
                        return blocker.IsResource
                            ? C3ConstructionPlacementResult.ResourceCollision
                            : C3ConstructionPlacementResult.UnitCollision;
                    }
                }
            }

            return C3ConstructionPlacementResult.Valid;
        }

        // How near a footprint cell the blocker refuses it; 0 when it refuses
        // none. A mine checks no deposit, its own or another: maps stand
        // deposits on one point or side by side, each one a mine's.
        internal static float Clearance(in C3ConstructionPlacementBlocker blocker, ulong targetDepositEntityId,
            C3ConstructionPlacementKind placementKind, float unitMargin, in C3PlacementRules rules)
        {
            if (blocker.EntityId == targetDepositEntityId || blocker.ResourceKind == C3ResourceKind.Wood ||
                placementKind == C3ConstructionPlacementKind.ResourceDeposit &&
                blocker.ResourceKind is C3ResourceKind.Gold or C3ResourceKind.Iron or C3ResourceKind.Coal)
            {
                return 0f;
            }

            return blocker.ResourceKind switch
            {
                C3ResourceKind.Stone => placementKind ==
                    C3ConstructionPlacementKind.ResourceDeposit
                        ? rules.MineStoneClearance
                        : rules.StoneClearance,
                C3ResourceKind.Food => rules.FoodClearance,
                C3ResourceKind.Gold or C3ResourceKind.Iron or
                    C3ResourceKind.Coal => rules.DepositClearance,
                _ => math.max(blocker.Radius, rules.UnitClearance) + unitMargin
            };
        }

        internal static bool Overlaps(in C3ConstructionPlacementBlocker blocker, float clearance, float2 cellPosition) =>
            blocker.IsResource
                ? ResourceOverlapsCell(
                    cellPosition,
                    blocker.Position,
                    clearance,
                    blocker.ResourceKind is C3ResourceKind.Gold or
                        C3ResourceKind.Iron or C3ResourceKind.Coal)
                : CellOverlapsCircle(
                    cellPosition,
                    blocker.Position,
                    clearance * clearance);

        internal static bool ResourceOverlapsCell(
            float2 cellPosition,
            float2 resourcePosition,
            float clearance,
            bool deposit)
        {
            float2 testPosition = SnapGround(cellPosition);
            float2 distance = math.abs(resourcePosition - testPosition);
            if (deposit && math.degrees(math.atan2(
                    math.min(distance.x, distance.y),
                    math.max(distance.x, distance.y))) > 44f)
            {
                distance += 1.5f;
            }

            return distance.x < clearance && distance.y < clearance;
        }

        internal static bool CellOverlapsCircle(
            float2 cellCenter,
            float2 circleCenter,
            float radiusSquared)
        {
            float2 distance = math.max(
                math.abs(circleCenter - cellCenter) -
                NavigationCellSize * 0.5f,
                0f);
            return math.lengthsq(distance) < radiusSquared;
        }

        // The ground at a point as what stands there meets it: the terrain,
        // or a bridge's walkway over its deck and ramps (C3Bridge.Stand).
        // Units, buildings, ghosts, the pointer and shots all ask this.
        public static float GroundHeight(ref C3CombatTerrainBlob terrain, ref C3NavigationMapBlob map, float2 position) =>
            C3Bridge.Stand(TerrainHeight(ref terrain, position), ref map, new float3(position.x, 0f, position.y));

        public static float TerrainHeight(
            ref C3CombatTerrainBlob terrain,
            float2 position)
        {
            float x = math.clamp(position.x + terrain.Width * 0.5f, 0f,
                terrain.Width);
            float z = math.clamp(position.y + terrain.Height * 0.5f, 0f,
                terrain.Height);
            int left = (int)math.floor(x);
            int bottom = (int)math.floor(z);
            int right = math.min(left + 1, terrain.Width);
            int top = math.min(bottom + 1, terrain.Height);
            float horizontal = x - left;
            float vertical = z - bottom;
            float lower = math.lerp(
                terrain.Heights[left * (terrain.Height + 1) + bottom],
                terrain.Heights[right * (terrain.Height + 1) + bottom],
                horizontal);
            float upper = math.lerp(
                terrain.Heights[left * (terrain.Height + 1) + top],
                terrain.Heights[right * (terrain.Height + 1) + top],
                horizontal);
            return math.lerp(lower, upper, vertical);
        }
    }
}
