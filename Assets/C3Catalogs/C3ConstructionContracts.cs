// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using C3Catalogs;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public enum C3ConstructionPlacementKind : byte
    {
        Ground = 1,
        ResourceDeposit = 2,
        Wall = 3
    }

    public enum C3ResourceDepositKind : byte
    {
        Gold = 1,
        Iron = 2,
        Coal = 3
    }

    public enum C3ConstructionStatus : byte
    {
        Unfinished = 1,
        Complete = 2
    }

    public struct C3ResourceDeposit : IComponentData
    {
        public C3ResourceDepositKind Kind;
        public ulong ClaimedByEntityId;
    }

    public struct C3EnvironmentResource : IComponentData
    {
    }

    [C3ScriptComponent]
    public struct C3ConstructionSite : IComponentData
    {
        public float Progress;
        public float RepairProgress;
        public float DurationSeconds;
        public int MaximumHitPoints;
        public ulong BoundDepositEntityId;
        public byte VisualStage;
        public byte ActiveBuilderCount;
        public C3ConstructionStatus Status;
    }

    // A wall or gate piece and its original sprite (C3WallLayout). Its cell is
    // the one its position lies in.
    [C3ScriptComponent]
    public struct C3WallPiece : IComponentData
    {
        public byte Sprite;
    }

    // Gate state; the original's gates start closed and open or close for
    // everybody.
    [C3ScriptComponent]
    public struct C3Gate : IComponentData
    {
        public bool Open;
    }

    // A building the editor turned, in quarter turns clockwise seen from
    // above, as Unity's yaw turns; none is unturned. Its navigation cells are
    // stored turned, and its authored points turn as they are read.
    public struct C3BuildingTurn : IComponentData
    {
        public byte Quarters;

        public static int Of(EntityManager entities, Entity building) =>
            entities.HasComponent<C3BuildingTurn>(building) ? entities.GetComponentData<C3BuildingTurn>(building).Quarters : 0;

        // The quarter turns nearest a yaw in degrees.
        public static int Nearest(float yaw) => ((int)math.round(yaw / 90f) % 4 + 4) % 4;

        // A footprint cell: x along +x, y along -z.
        public static int2 Turn(int2 cell, int quarters)
        {
            for (int quarter = 0; quarter < (quarters & 3); quarter++) cell = new int2(-cell.y, cell.x);
            return cell;
        }

        // An offset on the ground, x and z.
        public static float2 Turn(float2 offset, int quarters)
        {
            for (int quarter = 0; quarter < (quarters & 3); quarter++) offset = new float2(offset.y, -offset.x);
            return offset;
        }

        public static float3 Turn(float3 offset, int quarters)
        {
            float2 ground = Turn(offset.xz, quarters);
            return new float3(ground.x, offset.y, ground.y);
        }

        public static int2[] Turn(IReadOnlyList<int2> cells, int quarters)
        {
            var turned = new int2[cells.Count];
            for (int index = 0; index < turned.Length; index++) turned[index] = Turn(cells[index], quarters);
            return turned;
        }

        public static float2[] Turn(IReadOnlyList<float2> offsets, int quarters)
        {
            var turned = new float2[offsets.Count];
            for (int index = 0; index < turned.Length; index++) turned[index] = Turn(offsets[index], quarters);
            return turned;
        }
    }

    public struct C3MillState : IComponentData
    {
        public byte InitialOrderQueued;
    }

    [InternalBufferCapacity(1)]
    public struct C3MillSeedRequest : IBufferElementData, IEnableableComponent
    {
        public static void Enqueue(EntityManager entities, Entity mill)
        {
            if (!entities.HasBuffer<C3MillSeedRequest>(mill)) return;
            DynamicBuffer<C3MillSeedRequest> requests = entities.GetBuffer<C3MillSeedRequest>(mill);
            if (requests.IsEmpty) requests.Add(default);
            entities.SetComponentEnabled<C3MillSeedRequest>(mill, true);
        }
    }

    public readonly struct C3ConstructionMenuSlot
    {
        internal C3ConstructionMenuSlot(
            int slot,
            C3ConstructionDefinition definition)
        {
            Slot = slot;
            Definition = definition;
        }

        public int Slot { get; }
        public C3ConstructionDefinition Definition { get; }
    }

    public readonly struct C3ConstructionDecalDefinition
    {
        public C3ConstructionDecalDefinition(
            float scale,
            float2 offset,
            float angleDegrees,
            string name = "")
        {
            Name = name;
            Scale = scale;
            Offset = offset;
            AngleDegrees = angleDegrees;
        }

        // Its name in the decal library.
        public string Name { get; }
        public float Scale { get; }
        public float2 Offset { get; }
        public float AngleDegrees { get; }
        public bool IsDefined => Scale > 0f;
    }

    public sealed class C3ConstructionAssetMetadata
    {
        private readonly float2[] builderPoints;
        private readonly float3[] exitPoints;
        private readonly IReadOnlyList<float2> builderPointView;
        private readonly IReadOnlyList<float3> exitPointView;

        public C3ConstructionAssetMetadata(
            string? objectSid,
            IEnumerable<float2>? sourceBuilderPoints,
            IEnumerable<float3>? sourceExitPoints,
            float2? resourcePoint,
            C3ConstructionDecalDefinition decal)
        {
            ObjectSid = string.IsNullOrWhiteSpace(objectSid)
                ? throw new ArgumentException("Object SID is empty.", nameof(objectSid))
                : objectSid.Trim().ToLowerInvariant();
            builderPoints = sourceBuilderPoints == null
                ? Array.Empty<float2>()
                : new List<float2>(sourceBuilderPoints).ToArray();
            builderPointView = Array.AsReadOnly(builderPoints);
            exitPoints = sourceExitPoints == null
                ? Array.Empty<float3>()
                : new List<float3>(sourceExitPoints).ToArray();
            exitPointView = Array.AsReadOnly(exitPoints);
            if (resourcePoint.HasValue &&
                !math.all(math.isfinite(resourcePoint.Value)))
            {
                throw new ArgumentException(
                    "A building resource point is invalid.",
                    nameof(resourcePoint));
            }

            ResourcePoint = resourcePoint;
            Decal = decal;
        }

        public string ObjectSid { get; }
        public IReadOnlyList<float2> BuilderPoints => builderPointView;
        public IReadOnlyList<float3> ExitPoints => exitPointView;
        public float2? ResourcePoint { get; }
        public C3ConstructionDecalDefinition Decal { get; }
    }

    // One wall or gate object of a wall family (eurswa_02, eursga_14, ...).
    public sealed class C3WallPieceDefinition
    {
        internal C3WallPieceDefinition(int sprite, string objectSid, float rollAngle, int priority,
            int2[] footprint, int2[] openFootprint, float2[] builderPoints, float contactRadius)
        {
            Sprite = sprite;
            ObjectSid = objectSid;
            RollAngle = rollAngle;
            Priority = priority;
            Footprint = Array.AsReadOnly(footprint);
            OpenFootprint = Array.AsReadOnly(openFootprint);
            BuilderPoints = Array.AsReadOnly(builderPoints);
            ContactRadius = contactRadius;
        }

        public int Sprite { get; }
        public string ObjectSid { get; }
        public bool IsGate => Sprite >= C3WallLayout.GateSpriteFirst;
        // The object's DefaultRollAngle, in degrees.
        public float RollAngle { get; }
        public int Priority { get; }
        public float ContactRadius { get; }
        // A gate's footprint is its closed one; walls never open.
        public IReadOnlyList<int2> Footprint { get; }
        public IReadOnlyList<int2> OpenFootprint { get; }
        public IReadOnlyList<float2> BuilderPoints { get; }
        public ContentKey ContentKey => new($"c3.object:buildings/{ObjectSid}");
        // The catalog's placement rules.
        public C3PlacementRules Placement { get; internal set; }
    }

    // A buildable wall (usage hardwall or weakwall) and the gate its pieces
    // convert to (the build-gate research).
    public sealed class C3WallDefinition
    {
        private readonly C3WallPieceDefinition?[] pieces;

        internal C3WallDefinition(C3NationUnitId gate,
            C3WallPieceDefinition?[] pieces)
        {
            Gate = gate;
            this.pieces = pieces;
        }

        public C3NationUnitId Gate { get; }
        // The catalog's placement rules.
        public C3PlacementRules Placement { get; internal set; }

        public C3WallPieceDefinition Piece(int sprite) =>
            TryPiece(sprite, out C3WallPieceDefinition piece) ? piece : throw new ArgumentOutOfRangeException(nameof(sprite));

        // The piece a sprite draws, where the wall has one.
        public bool TryPiece(int sprite, out C3WallPieceDefinition piece)
        {
            piece = sprite >= 0 && sprite < pieces.Length ? pieces[sprite]! : null!;
            return piece != null;
        }

        public IEnumerable<C3WallPieceDefinition> Pieces
        {
            get
            {
                foreach (C3WallPieceDefinition? piece in pieces)
                    if (piece != null) yield return piece;
            }
        }
    }

    public sealed class C3MineDefinition
    {
        private readonly float3[] exitPoints;
        private readonly IReadOnlyList<float3> exitPointView;

        internal C3MineDefinition(
            C3ResourceDepositKind resourceKind,
            IReadOnlyList<float3> sourceExitPoints,
            int capacity,
            int produce,
            float exitMaximumDelaySeconds)
        {
            if (capacity <= 0 || produce <= 0 ||
                !float.IsFinite(exitMaximumDelaySeconds) || exitMaximumDelaySeconds < 0f)
            {
                throw new ArgumentException(
                    "A mine has an invalid capacity, produce, or exit delay.");
            }

            if (sourceExitPoints == null || sourceExitPoints.Count != 2)
            {
                throw new ArgumentException(
                    "A standard mine must have exactly two exit points.",
                    nameof(sourceExitPoints));
            }

            ResourceKind = resourceKind;
            Capacity = capacity;
            Produce = produce;
            ExitMaximumDelaySeconds = exitMaximumDelaySeconds;
            exitPoints = new float3[sourceExitPoints.Count];
            for (int index = 0; index < sourceExitPoints.Count; index++)
            {
                if (!math.all(math.isfinite(sourceExitPoints[index])))
                {
                    throw new ArgumentException(
                        "A mine exit point is invalid.",
                        nameof(sourceExitPoints));
                }

                exitPoints[index] = sourceExitPoints[index];
            }

            exitPointView = Array.AsReadOnly(exitPoints);
        }

        // Inline buffer capacity only; stock mines hold five workers.
        public const int OccupantBufferCapacity = 5;

        public C3ResourceDepositKind ResourceKind { get; }

        // The mine object's original peasantabsorber, produce and exitmaxdelay.
        public int Capacity { get; }
        public int Produce { get; }
        public float ExitMaximumDelaySeconds { get; }
        public IReadOnlyList<float3> ExitPoints => exitPointView;
    }

    public sealed class C3ConstructionDefinition
    {
        public const int BuilderCountLimit = 30;
        private const float BuilderPointSpacing = 1f;
        private const float BuilderPointShift = 0.5f;
        private const float CollisionCellSize = 0.5f;
        private readonly int2[] footprint;
        private readonly int2 collisionMaskSize;
        private readonly float2[] authoredBuilderPoints;
        private readonly float2[] builderPoints;
        private readonly float2[] contourBuilderPoints;
        private readonly IReadOnlyList<int2> footprintView;
        private readonly IReadOnlyList<float2> builderPointView;
        private readonly IReadOnlyList<C3ResourceCost> costView;

        internal C3ConstructionDefinition(
            C3NationUnitId id,
            string contentKind,
            float durationSeconds,
            C3ConstructionPlacementKind placementKind,
            int2[] sourceFootprint,
            int2 collisionMaskSize,
            float2[] sourceBuilderPoints,
            C3ConstructionDecalDefinition decal,
            C3MineDefinition? mine,
            C3WallDefinition? wall,
            bool isPort,
            C3ResourceCost[] costs,
            string unitLockId,
            int unitLockCount)
        {
            Id = id;
            IsPort = isPort;
            ContentKind = contentKind;
            DurationSeconds = durationSeconds;
            PlacementKind = placementKind;
            footprint = sourceFootprint;
            this.collisionMaskSize = collisionMaskSize;
            authoredBuilderPoints = sourceBuilderPoints;
            contourBuilderPoints = authoredBuilderPoints.Length > 0
                ? Array.Empty<float2>()
                : CalculateBuilderPoints(collisionMaskSize);
            builderPoints = authoredBuilderPoints.Length > 0
                ? CopyAuthoredBuilderPoints(authoredBuilderPoints)
                : Array.ConvertAll(contourBuilderPoints, ShiftBuilderPoint);
            Decal = decal;
            Mine = mine;
            Wall = wall;
            costView = Array.AsReadOnly(costs);
            UnitLockId = unitLockId;
            UnitLockCount = unitLockCount;
            footprintView = Array.AsReadOnly(footprint);
            builderPointView = Array.AsReadOnly(builderPoints);
        }

        public C3NationUnitId Id { get; }
        public string ContentKind { get; }
        public string ObjectSid => Id.ObjectSid.ToString();
        public float DurationSeconds { get; }
        public C3ConstructionPlacementKind PlacementKind { get; }
        public C3ConstructionDecalDefinition Decal { get; }
        public C3MineDefinition? Mine { get; }
        public C3WallDefinition? Wall { get; }
        // The catalog's placement rules (C3ConstructionCatalog.Placement).
        public C3PlacementRules Placement { get; internal set; }
        // A port stands on land and needs open water within reach of its
        // ships (C3ConstructionPlacement.TryPortResourcePoint).
        public bool IsPort { get; }
        public IReadOnlyList<int2> Footprint => footprintView;
        public int2 CollisionMaskSize => collisionMaskSize;
        public IReadOnlyList<C3ResourceCost> Costs => costView;
        public string UnitLockId { get; }
        public int UnitLockCount { get; }
        public DefinitionKey DefinitionKey => new(
            $"c3.country-unit:{Id.NationSid}/{Id.ObjectSid}");
        public ContentKey ContentKey => new(
            $"c3.object:{ContentKind}/{Id.ObjectSid}");
        public string CommandId => $"build:{Id.NationSid}/{Id.ObjectSid}";
        public int MaximumBuilderCount => builderPoints.Length;
        // Whether the builder points are the object's authored ones rather
        // than computed from its footprint.
        public bool HasAuthoredBuilderPoints => authoredBuilderPoints.Length > 0;

        // The computed builder points as the footprint's outline gives them,
        // before the nudge onto open ground at the first site and the shift
        // outward (ShiftBuilderPoint); empty where the points are authored.
        public IReadOnlyList<float2> ContourBuilderPoints => contourBuilderPoints;

        public static float2 ShiftBuilderPoint(float2 point)
        {
            float length = math.length(point);
            return length > 0f ? point + point / length * BuilderPointShift : point;
        }

        public IReadOnlyList<float2> BuilderPoints(int count)
        {
            if (count <= 0)
            {
                return Array.Empty<float2>();
            }

            count = math.min(count, builderPoints.Length);
            if (count == builderPoints.Length)
            {
                return builderPointView;
            }

            float2[] result = new float2[count];
            Array.Copy(builderPoints, result, count);
            return result;
        }

        private static float2[] CopyAuthoredBuilderPoints(float2[] source)
        {
            int count = math.min(source.Length, BuilderCountLimit);
            float2[] result = new float2[count];
            Array.Copy(source, result, count);
            return result;
        }

        private float2[] CalculateBuilderPoints(int2 collisionMaskSize)
        {
            if (collisionMaskSize.x <= 0 || collisionMaskSize.y <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(collisionMaskSize),
                    "A construction collision mask has an invalid size.");
            }

            int centerColumn = collisionMaskSize.x / 2;
            int centerRow = collisionMaskSize.y / 2;
            HashSet<int2> occupied = new();
            foreach (int2 relativeCell in footprint)
            {
                int2 cell = relativeCell + new int2(centerColumn, centerRow);
                if ((uint)cell.x >= (uint)collisionMaskSize.x ||
                    (uint)cell.y >= (uint)collisionMaskSize.y)
                {
                    throw new ArgumentException(
                        "A construction footprint cell lies outside its mask.",
                        nameof(collisionMaskSize));
                }

                occupied.Add(cell);
            }

            if (occupied.Count == 0)
            {
                return FallbackBuilderPoints();
            }

            int2 firstCell = default;
            bool foundFirstCell = false;
            for (int row = 0; row < collisionMaskSize.y && !foundFirstCell; row++)
            {
                for (int column = 0; column < collisionMaskSize.x; column++)
                {
                    int2 candidate = new(column, row);
                    if (!occupied.Contains(candidate))
                    {
                        continue;
                    }

                    firstCell = candidate;
                    foundFirstCell = true;
                    break;
                }
            }

            int currentRow = firstCell.y;
            int currentColumn = firstCell.x;
            int startRow = currentRow;
            int startColumn = currentColumn;
            int currentX = currentColumn + 1;
            int currentY = currentRow;
            int directionX = -1;
            int directionY = 0;
            const int startDirectionX = -1;
            const int startDirectionY = 0;
            List<float2> gridPoints = new(BuilderCountLimit);
            float distanceSincePoint = 0f;
            int steps = 0;
            while (true)
            {
                AddSamples(
                    gridPoints,
                    new int2(currentX, currentY),
                    new int2(directionX, directionY),
                    collisionMaskSize,
                    ref distanceSincePoint);
                currentX += directionX;
                currentY += directionY;
                AdvanceContour(
                    occupied,
                    currentX,
                    currentY,
                    ref currentRow,
                    ref currentColumn,
                    ref directionX,
                    ref directionY);
                steps++;
                if (steps > occupied.Count * 8)
                {
                    throw new InvalidOperationException(
                        "A construction collision-mask contour does not close.");
                }

                if (currentRow == startRow &&
                    currentColumn == startColumn &&
                    directionX == startDirectionX &&
                    directionY == startDirectionY)
                {
                    break;
                }
            }

            if (distanceSincePoint > BuilderPointSpacing * 0.5f &&
                gridPoints.Count < BuilderCountLimit)
            {
                gridPoints.Add(VertexPosition(
                    new int2(currentX, currentY),
                    collisionMaskSize));
            }

            float2[] result = new float2[gridPoints.Count];
            for (int index = 0; index < gridPoints.Count; index++)
                result[index] = new float2(gridPoints[index].x, -gridPoints[index].y);

            return result;
        }

        private static void AdvanceContour(
            HashSet<int2> occupied,
            int currentX,
            int currentY,
            ref int currentRow,
            ref int currentColumn,
            ref int directionX,
            ref int directionY)
        {
            if (directionX == -1)
            {
                int row = currentY == currentRow
                    ? currentRow - 1
                    : currentRow + 1;
                if (IsOccupied(occupied, row, currentColumn - 1))
                {
                    currentRow = row;
                    currentColumn--;
                    directionX = 0;
                    directionY = currentY == currentRow ? 1 : -1;
                }
                else if (IsOccupied(
                             occupied,
                             currentRow,
                             currentColumn - 1))
                {
                    currentColumn--;
                }
                else
                {
                    directionX = 0;
                    directionY = currentY == currentRow ? 1 : -1;
                }

                return;
            }

            if (directionX == 1)
            {
                int row = currentY == currentRow
                    ? currentRow - 1
                    : currentRow + 1;
                if (IsOccupied(occupied, row, currentColumn + 1))
                {
                    currentRow = row;
                    currentColumn++;
                    directionX = 0;
                    directionY = currentY == currentRow ? 1 : -1;
                }
                else if (IsOccupied(
                             occupied,
                             currentRow,
                             currentColumn + 1))
                {
                    currentColumn++;
                }
                else
                {
                    directionX = 0;
                    directionY = currentY == currentRow ? 1 : -1;
                }

                return;
            }

            if (directionY == -1)
            {
                int column = currentX == currentColumn
                    ? currentColumn - 1
                    : currentColumn + 1;
                if (IsOccupied(occupied, currentRow - 1, column))
                {
                    currentRow--;
                    currentColumn = column;
                    directionX = currentX == currentColumn ? 1 : -1;
                    directionY = 0;
                }
                else if (IsOccupied(
                             occupied,
                             currentRow - 1,
                             currentColumn))
                {
                    currentRow--;
                }
                else
                {
                    directionX = currentX == currentColumn ? 1 : -1;
                    directionY = 0;
                }

                return;
            }

            int nextColumn = currentX == currentColumn
                ? currentColumn - 1
                : currentColumn + 1;
            if (IsOccupied(occupied, currentRow + 1, nextColumn))
            {
                currentRow++;
                currentColumn = nextColumn;
                directionX = currentX == currentColumn ? 1 : -1;
                directionY = 0;
            }
            else if (IsOccupied(
                         occupied,
                         currentRow + 1,
                         currentColumn))
            {
                currentRow++;
            }
            else
            {
                directionX = currentX == currentColumn ? 1 : -1;
                directionY = 0;
            }
        }

        private static bool IsOccupied(
            HashSet<int2> occupied,
            int row,
            int column) => occupied.Contains(new int2(column, row));

        private static void AddSamples(
            List<float2> points,
            int2 vertex,
            int2 direction,
            int2 collisionMaskSize,
            ref float distanceSincePoint)
        {
            float remaining = CollisionCellSize;
            float2 start = VertexPosition(vertex, collisionMaskSize);
            while (distanceSincePoint + remaining >=
                   BuilderPointSpacing)
            {
                remaining -= BuilderPointSpacing - distanceSincePoint;
                if (points.Count < BuilderCountLimit)
                {
                    points.Add(start + new float2(direction.x, direction.y) *
                        (CollisionCellSize - remaining));
                }

                distanceSincePoint = 0f;
            }

            distanceSincePoint += remaining;
        }

        private static float2 VertexPosition(
            int2 vertex,
            int2 collisionMaskSize) => new(
            (vertex.x - collisionMaskSize.x * 0.5f) *
                CollisionCellSize,
            (vertex.y - collisionMaskSize.y * 0.5f) *
                CollisionCellSize);

        private static float2[] FallbackBuilderPoints()
        {
            const int count = 20;
            const float radius = 2.5f;
            float2[] result = new float2[count];
            for (int index = 0; index < count; index++)
            {
                float angle = math.PI * 2f * index / count;
                math.sincos(angle, out float sine, out float cosine);
                result[index] = new float2(cosine, sine) * radius;
            }

            return result;
        }

    }

    public sealed class C3ConstructionCatalog
    {
        private readonly Dictionary<C3NationUnitId,
            C3ConstructionDefinition> definitions;
        private readonly Dictionary<C3NationUnitId,
            IReadOnlyList<C3ConstructionMenuSlot>> menus;
        private readonly Dictionary<string, Dictionary<C3ResourceDepositKind,
            C3ConstructionDefinition>> mineVariantsByCountry;
        private readonly C3ConstructionDefinition[] allDefinitions;
        private readonly IReadOnlyList<C3ConstructionDefinition>
            allDefinitionView;
        private readonly Dictionary<string, C3WallPieceDefinition> wallPieces =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<C3NationUnitId, C3ConstructionDefinition> wallFamilies = new();

        internal C3ConstructionCatalog(
            Dictionary<C3NationUnitId, C3ConstructionDefinition>
                sourceDefinitions,
            Dictionary<C3NationUnitId,
                IReadOnlyList<C3ConstructionMenuSlot>>
                sourceMenus,
            Dictionary<string, Dictionary<C3ResourceDepositKind,
                C3ConstructionDefinition>> sourceMineVariantsByCountry,
            C3ConstructionDefinition[] sourceAllDefinitions,
            C3PlacementRules placement = default,
            C3Scenery? scenery = null)
        {
            Placement = placement;
            Scenery = scenery ?? new C3Scenery();
            definitions = sourceDefinitions;
            menus = sourceMenus;
            mineVariantsByCountry = sourceMineVariantsByCountry;
            allDefinitions = sourceAllDefinitions;
            allDefinitionView = Array.AsReadOnly(allDefinitions);
            foreach (C3ConstructionDefinition definition in allDefinitions)
            {
                definition.Placement = placement;
                if (definition.Wall == null) continue;
                definition.Wall.Placement = placement;
                foreach (C3WallPieceDefinition piece in definition.Wall.Pieces) piece.Placement = placement;
                wallFamilies.TryAdd(definition.Id, definition);
                wallFamilies.TryAdd(definition.Wall.Gate, definition);
                foreach (C3WallPieceDefinition piece in definition.Wall.Pieces)
                {
                    wallPieces.TryAdd(piece.ObjectSid, piece);
                    wallFamilies.TryAdd(new C3NationUnitId(definition.Id.NationSid.ToString(), piece.ObjectSid), definition);
                }
            }
        }

        // A placed wall or gate object (eurswa_02, eursga_14). Countries that
        // share a wall share its piece objects.
        public bool TryGetWallPiece(string objectSid,
            [NotNullWhen(true)] out C3WallPieceDefinition? piece) =>
            wallPieces.TryGetValue(objectSid, out piece);

        public bool TryGetWallFamily(C3NationUnitId id,
            [NotNullWhen(true)] out C3ConstructionDefinition? definition) => wallFamilies.TryGetValue(id, out definition);

        public IReadOnlyList<C3ConstructionDefinition> Definitions =>
            allDefinitionView;

        // Where a building may stand (C3ConstructionPlacement).
        public C3PlacementRules Placement { get; }

        public bool TryGetDefinition(
            C3NationUnitId id,
            [NotNullWhen(true)] out C3ConstructionDefinition? definition) =>
            definitions.TryGetValue(id, out definition);

        public bool TryGetMenu(
            C3NationUnitId builder,
                [NotNullWhen(true)] out IReadOnlyList<C3ConstructionMenuSlot>? slots)
        {
            if (menus.TryGetValue(
                    builder,
                    out IReadOnlyList<C3ConstructionMenuSlot> menu))
            {
                slots = menu;
                return true;
            }

            slots = null;
            return false;
        }

        public C3ConstructionDefinition MineVariant(
            string countrySid,
            C3ResourceDepositKind depositKind)
        {
            return mineVariantsByCountry.TryGetValue(
                    countrySid,
                    out Dictionary<C3ResourceDepositKind,
                        C3ConstructionDefinition> variants) &&
                variants.TryGetValue(
                    depositKind,
                    out C3ConstructionDefinition definition)
                    ? definition
                    : throw new ArgumentOutOfRangeException(
                        nameof(depositKind),
                        $"Country '{countrySid}' has no {depositKind} mine.");
        }

        // What the gameplay data says of scenery: the deposits mines stand
        // on and the field a mill sows among it.
        public C3Scenery Scenery { get; }
    }

    // One look of a deposit: its model, the deposit it is, whether it is
    // the desert look, the summer model it stands for, and the generator's
    // patterns that cut the ground under it.
    public readonly struct C3DepositModel
    {
        public C3DepositModel(string model, C3ResourceDepositKind kind, bool desert, string summerModel,
            IReadOnlyList<string> patterns)
        {
            Model = model;
            Kind = kind;
            Desert = desert;
            SummerModel = summerModel;
            Patterns = patterns;
        }

        public readonly string Model;
        public readonly C3ResourceDepositKind Kind;
        public readonly bool Desert;
        public readonly string SummerModel;
        public readonly IReadOnlyList<string> Patterns;
    }
}
