// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Terrain;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using C3Replication;

namespace C3Presentation
{
    // The original's wall build mode: a click starts the wall or keeps the
    // current run as a corner, the cursor drags the open run, a double click
    // lays the wall, and a right click drops the last corner, then the start,
    // then leaves the mode.
    internal sealed class C3WallPlacementMode
    {
        private const float DoubleClickSeconds = 0.35f;
        // Units and walls change under a still cursor.
        private const float ContextRefreshSeconds = 0.25f;
        private const float ContextPadding = 32f;
        private static readonly ProfilerMarker GatherMarker = new("C3.WallPreview.GatherContext");
        private static readonly ProfilerMarker ReachMarker = new("C3.WallPreview.Reachability");

        private readonly C3ClientSession client;
        private readonly C3GroundProjection projection;
        private readonly C3MoveOrderFeedback feedback;
        private readonly C3WallLayout.Cluster cluster = new();
        private readonly List<int> sprites = new();
        private readonly List<C3WallGhostPiece> ghosts = new();
        private readonly List<WorldEntityId> builders = new();
        private readonly List<C3ConstructionPlacementBlocker> blockers = new();
        private readonly List<C3ConstructionPlacementBlocker> previewBlockers = new();
        private readonly List<(float2 Center, List<int2> Offsets)> contextBuildings = new();
        private int contextBuildingCount;
        private readonly C3WallPlacementContext context = new();
        private readonly List<int2> previewCells = new();
        private C3ConstructionDefinition? definition;
        internal C3ConstructionDefinition? Definition => definition;
        // The cheat tool lays the wall for a side directly, without builders.
        private PlayerSlotId? side;
        private System.Func<int2[], bool>? place;
        private bool started;
        private int2 cursorCell;
        private float lastClickTime = float.NegativeInfinity;
        private int2 lastClickCell;
        private readonly List<C3ConstructionPlacementResult> results = new();
        private ContextCoverage? contextCoverage;
        private int contextSight;
        private float4 previewBounds;
        private float selectionTime = float.NegativeInfinity;
        private float reachTime = float.NegativeInfinity;
        private bool layoutDirty;
        private bool previewReady;
        private bool templatesPending;
        private int affordablePieces;
        private int2 previewCursor;
        private PlayerSlotId previewSlot;
        private PlayerSlotId builderSlot;
        private readonly List<WorldEntityId> reachBuilders = new();
        private List<float2> reachPositions = new();
        private List<float2> currentPositions = new();
        private bool reachRequired;
        private ulong topologyRevision;
        private readonly C3ConstructionPlacementMode? reach;
        private readonly Dictionary<(int2 Cell, int Sprite), bool> reachable = new();
        private int reachFog;

        public C3WallPlacementMode(
            C3ClientSession client,
            C3GroundProjection projection,
            C3MoveOrderFeedback feedback,
            C3ConstructionPlacementMode? reach = null)
        {
            this.client = client;
            this.projection = projection;
            this.feedback = feedback;
            this.reach = reach;
        }

        public void Begin(C3ConstructionDefinition wall, PlayerSlotId? side = null, System.Func<int2[], bool>? place = null)
        {
            definition = wall;
            this.side = side;
            this.place = place;
            cluster.Clear();
            started = false;
            layoutDirty = true;
            previewReady = false;
            contextCoverage = null;
            InvalidateBuilders();
            reachTime = float.NegativeInfinity;
            reachable.Clear();
        }

        internal void InvalidateBuilders() => selectionTime = float.NegativeInfinity;

        public bool Process(Mouse mouse, Camera camera, UnitControlView unitControl, bool keepPlacing = false)
        {
            if (definition == null)
            {
                unitControl.NotifyInterfaceCancelled();
                return false;
            }

            Vector2 mousePosition = mouse.position.ReadValue();
            bool projected = projection.TryProjectOnMap(camera, mousePosition, out Vector3 point);
            if (projected) cursorCell = C3WallLayout.WallCellAt(new float2(point.x, point.z));

            if (mouse.rightButton.wasPressedThisFrame)
            {
                if (cluster.CornerCount > 1)
                {
                    layoutDirty = true;
                    cluster.SetPreviousSegment();
                    if (cluster.Cells.Count > 0)
                    {
                        cluster.UndoSegment();
                        cluster.ConnectToPoint(cursorCell);
                    }
                }
                else if (cluster.CornerCount > 0)
                {
                    layoutDirty = true;
                    cluster.Clear();
                    started = false;
                }
                else
                {
                    unitControl.NotifyInterfaceCancelled();
                    return false;
                }
            }
            else if (started && projected && !cluster.Final.Equals(cursorCell))
            {
                layoutDirty = true;
                cluster.UndoSegment();
                cluster.ConnectToPoint(cursorCell);
            }

            if (projected && mouse.leftButton.wasPressedThisFrame &&
                !unitControl.IsWorldInputBlocked(mousePosition))
            {
                bool doubleClick = started &&
                    Time.unscaledTime - lastClickTime < DoubleClickSeconds &&
                    lastClickCell.Equals(cursorCell);
                lastClickTime = Time.unscaledTime;
                lastClickCell = cursorCell;
                if (doubleClick)
                {
                    if (Submit())
                    {
                        if (place == null) unitControl.NotifyConstructionPlaced();
                        cluster.Clear();
                        layoutDirty = true;
                        started = false;
                        // The original drops the wall cursor after laying a wall.
                        if (!keepPlacing && Keyboard.current?.shiftKey.isPressed != true)
                        {
                            feedback.HideWallPreview();
                            return false;
                        }
                    }
                }
                else
                {
                    layoutDirty = true;
                    if (started) cluster.KeepSegment();
                    started = true;
                    if (cluster.Cells.Count > 0) cluster.UndoSegment();
                    cluster.ConnectToPoint(cursorCell);
                }
            }

            UpdatePreview(projected);
            return true;
        }

        // Benchmarks drag the open run without a mouse: the first call
        // starts the wall, a corner keeps the run so far.
        internal void Drag(int2 cell, bool corner = false)
        {
            cursorCell = cell;
            if (corner || cluster.Cells.Count == 0 || !cluster.Final.Equals(cell))
            {
                if (corner) cluster.KeepSegment();
                else if (cluster.Cells.Count > 0) cluster.UndoSegment();
                cluster.ConnectToPoint(cell);
                layoutDirty = true;
            }
            UpdatePreview(true);
        }

        public void Cancel()
        {
            definition = null;
            cluster.Clear();
            started = false;
            feedback.HideWallPreview();
        }

        private bool UpdatePreview(bool projected, bool forSubmission = false)
        {
            if (definition?.Wall is not C3WallDefinition wall || client.World == null ||
                !client.World.IsCreated || !projected && cluster.Cells.Count == 0)
            {
                feedback.HideWallPreview();
                return false;
            }

            EntityManager entityManager = client.World.EntityManager;
            C3NavigationObstacleSystem? obstacles = client.World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (obstacles == null)
            {
                feedback.HideWallPreview();
                return false;
            }

            bool geometryChanged = layoutDirty || cluster.Cells.Count == 0 && !previewCursor.Equals(cursorCell);
            if (geometryChanged)
            {
                // Before the first click the cursor shows one straight piece.
                previewCells.Clear();
                if (cluster.Cells.Count == 0) previewCells.Add(cursorCell);
                else previewCells.AddRange(cluster.Cells);
                C3WallLayout.CreateSprites(previewCells, sprites);
                float2 minimum = float.MaxValue, maximum = float.MinValue;
                foreach (int2 cell in previewCells)
                {
                    float2 position = C3WallLayout.UnityCenter(cell);
                    minimum = math.min(minimum, position);
                    maximum = math.max(maximum, position);
                }
                previewBounds = new float4(minimum - 4f, maximum + 4f);
                previewCursor = cursorCell;
                layoutDirty = false;
            }

            if (side == null && Time.unscaledTime - selectionTime >= ContextRefreshSeconds)
            {
                builderSlot = C3ConstructionPlacementMode.SelectedBuilders(entityManager, client.ControlledSlots, builders, definition);
                selectionTime = Time.unscaledTime;
            }
            PlayerSlotId slot = side ?? builderSlot;
            float now = Time.unscaledTime;
            ulong obstacleVersion = obstacles.Snapshot.Revision;
            bool navigationChanged = obstacleVersion != (contextCoverage?.ObstacleRevision ?? 0);
            // What fog hides, and Geology's deposits, decide what the context holds.
            int sight = (client.World.GetExistingSystemManaged<C3ClientFogSystem>()?.Changes ?? 0) * 2 +
                (C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager)?.Player.Geology == true ? 1 : 0);
            bool gather = contextCoverage is not ContextCoverage cached ||
                cached.NeedsRefresh(previewBounds, now, obstacleVersion, forSubmission) || sight != contextSight;
            C3NavigationTopologySnapshot topology = side == null && reach != null ? reach.Topology : default;
            bool reachChanged = RefreshReachability(entityManager, topology.Revision, navigationChanged, forSubmission);
            bool validate = !previewReady || geometryChanged || gather || reachChanged ||
                !slot.Equals(previewSlot);
            // Paid walls: a piece past what the player can pay for shows red.
            int affordable = !forSubmission && side == null && (client.LiveRules?.PaidWalls ?? client.Bootstrap?.PaidWalls) == true
                ? C3ConstructionPlacementMode.Affordable(client, definition, previewCells.Count)
                : previewCells.Count;
            if (!validate && affordable == affordablePieces)
            {
                if ((templatesPending && LoadPendingTemplates()) || !ReferenceEquals(feedback.ShownPieces, ghosts))
                    feedback.ShowWallPreview(ghosts);
                else
                    feedback.PulseWallPreview();
                return true;
            }

            using EntityQuery maps = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            using EntityQuery terrains = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            if (!maps.TryGetSingleton(out C3NavigationMap map) || !terrains.TryGetSingleton(out C3CombatTerrain terrain))
            {
                previewReady = false;
                feedback.HideWallPreview();
                return false;
            }

            if (gather)
            {
                float4 bounds = new(previewBounds.xy - ContextPadding, previewBounds.zw + ContextPadding);
                GatherContext(entityManager, bounds.xy, bounds.zw);
                contextCoverage = new ContextCoverage(bounds, now, obstacleVersion);
                contextSight = sight;
            }
            if (validate)
                Validate(wall, slot.Value, ref map.Blob.Value, topology,
                    reach?.SeenObstacles(entityManager, obstacles, map.Blob) ?? obstacles.DynamicTags, ref terrain.Blob.Value);

            if (forSubmission)
            {
                // Validation ran for the prediction. Any preview still on screen needs to be redrawn.
                previewReady = false;
                return true;
            }

            previewSlot = slot;
            affordablePieces = affordable;
            previewReady = true;
            ghosts.Clear();
            templatesPending = false;
            C3ReplicaEntitiesGraphicsSystem? graphics =
                client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            for (int index = 0; index < previewCells.Count; index++)
            {
                C3WallPieceDefinition piece = wall.Piece(sprites[index]);
                C3ConstructionPlacementResult result = results[index];
                // A cell that already holds a wall gets no ghost, as in the original.
                if (result == C3ConstructionPlacementResult.WallExists) continue;
                float2 position = C3WallLayout.UnityCenter(previewCells[index]);
                Vector3 at = new(position.x,
                    C3ConstructionPlacement.GroundHeight(ref terrain.Blob.Value, ref map.Blob.Value, position), position.y);
                C3ReplicaRenderTemplate? template = graphics?.RequestPlacementPreview(piece.ContentKey, at: at);
                templatesPending |= template == null && graphics != null;
                ghosts.Add(new C3WallGhostPiece(template, at, result == C3ConstructionPlacementResult.Valid && affordable-- > 0,
                    content: piece.ContentKey));
            }
            feedback.ShowWallPreview(ghosts);
            return true;
        }

        internal readonly struct ContextCoverage
        {
            private readonly float4 bounds;
            private readonly float gatheredAt;
            public readonly ulong ObstacleRevision;

            public ContextCoverage(float4 bounds, float gatheredAt, ulong obstacleRevision)
            {
                this.bounds = bounds;
                this.gatheredAt = gatheredAt;
                ObstacleRevision = obstacleRevision;
            }

            // Units can move without changing the obstacle revision.
            public bool NeedsRefresh(float4 outline, float now, ulong obstacleRevision, bool forSubmission) =>
                forSubmission || obstacleRevision != ObstacleRevision || now - gatheredAt >= ContextRefreshSeconds ||
                math.any(outline.xy < bounds.xy) || math.any(outline.zw > bounds.zw);
        }

        private bool RefreshReachability(EntityManager entityManager, ulong revision, bool navigationChanged, bool forSubmission)
        {
            bool required = side == null && reach != null &&
                (client.LiveRules?.UnreachableConstructionForbidden ?? client.Bootstrap?.UnreachableConstructionForbidden) == true;
            bool changed = required != reachRequired;
            reachRequired = required;
            if (!required) return changed;
            // Whether fog hides anything decides who judges reachability.
            int fog = entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.Changes ?? 0;
            changed |= fog != reachFog;
            reachFog = fog;

            bool selectionChanged = !SameItems(builders, reachBuilders);
            if (forSubmission || Time.unscaledTime - reachTime >= ContextRefreshSeconds || selectionChanged ||
                navigationChanged || revision != topologyRevision || changed)
            {
                C3ConstructionPlacementMode.GatherBuilderPositions(entityManager, builders, currentPositions);
                changed |= selectionChanged || !SameItems(currentPositions, reachPositions) ||
                    navigationChanged || revision != topologyRevision;
                (currentPositions, reachPositions) = (reachPositions, currentPositions);
                reachBuilders.Clear();
                reachBuilders.AddRange(builders);
                topologyRevision = revision;
                reachTime = Time.unscaledTime;
            }
            if (changed) reachable.Clear();
            return changed;
        }

        private static bool SameItems<T>(List<T> left, List<T> right) where T : IEquatable<T>
        {
            if (left.Count != right.Count) return false;
            for (int index = 0; index < left.Count; index++)
                if (!left[index].Equals(right[index])) return false;
            return true;
        }

        private void Validate(C3WallDefinition wall, uint slot, ref C3NavigationMapBlob map,
            in C3NavigationTopologySnapshot topology, in C3NavigationDynamicTags tags, ref C3CombatTerrainBlob terrain)
        {
            context.BuildingCells.Clear();
            for (int index = 0; index < contextBuildingCount; index++)
            {
                (float2 center, List<int2> offsets) = contextBuildings[index];
                if (math.all(center >= previewBounds.xy - 4f) && math.all(center <= previewBounds.zw + 4f))
                    context.AddBuilding(center, offsets);
            }
            previewBlockers.Clear();
            foreach (C3ConstructionPlacementBlocker blocker in blockers)
                if (math.all(blocker.Position >= previewBounds.xy) && math.all(blocker.Position <= previewBounds.zw))
                    previewBlockers.Add(blocker);
            C3ConstructionPlacement.ValidateWallLine(wall, previewCells, sprites, slot, context, ref map,
                tags, ref terrain, previewBlockers, results, C3ConstructionPlacementMode.UnitMargin);

            // Unreachable construction forbidden: a piece none of the selected builders can walk to shows red.
            if (reachRequired)
            {
                using var sample = ReachMarker.Auto();
                if (reachable.Count > math.max(8192, previewCells.Count * 2)) reachable.Clear();
                for (int index = 0; index < previewCells.Count; index++)
                {
                    if (results[index] != C3ConstructionPlacementResult.Valid) continue;
                    (int2, int) key = (previewCells[index], sprites[index]);
                    if (!reachable.TryGetValue(key, out bool reached))
                        reachable[key] = reached = reach!.CanReachWallPiece(wall.Piece(sprites[index]).BuilderPoints,
                            C3WallLayout.UnityCenter(previewCells[index]), reachPositions, ref map, topology, tags);
                    if (!reached) results[index] = C3ConstructionPlacementResult.Unreachable;
                }
            }
        }

        private bool LoadPendingTemplates()
        {
            C3ReplicaEntitiesGraphicsSystem? graphics =
                client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            if (graphics == null) return false;
            bool loaded = false;
            templatesPending = false;
            for (int index = 0; index < ghosts.Count; index++)
            {
                C3WallGhostPiece piece = ghosts[index];
                if (piece.Template != null || piece.Content is not { } content) continue;
                C3ReplicaRenderTemplate? template = graphics.RequestPlacementPreview(content, at: piece.Position);
                templatesPending |= template == null;
                if (template == null) continue;
                ghosts[index] = new C3WallGhostPiece(template, piece.Position, piece.Valid, content: content);
                loaded = true;
            }
            return loaded;
        }

        // Walls and buildings the pieces are checked against, and the units
        // and resources that block them (C3ConstructionPlacement).
        private void GatherContext(EntityManager entityManager, float2 minimum, float2 maximum)
        {
            using var sample = GatherMarker.Auto();
            context.Clear();
            contextBuildingCount = 0;
            blockers.Clear();
            C3ConstructionCatalog catalog = C3WorldCatalogAccess.Get(entityManager).Construction;
            C3ReplicaBootstrap? bootstrap = client.World.GetExistingSystemManaged<C3ClientContentStreamingSystem>()
                ?.Bootstrap;
            if (bootstrap == null) return;
            using EntityQuery buildings = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Building>(), ComponentType.ReadOnly<WorldContentReference>(),
                ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> buildingEntities = buildings.ToEntityArray(Allocator.Temp);
            // What fog hides is the authority's to judge, as for any ghost:
            // a foreign wall or building there neither refuses nor joins.
            C3ClientFogView fog = entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;
            bool geology = C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager)?.Player.Geology == true;
            foreach (Entity entity in buildingEntities)
            {
                if (entityManager.HasComponent<C3LifeState>(entity) &&
                    !entityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                {
                    continue;
                }

                float2 position = entityManager.GetComponentData<LocalTransform>(entity).Position.xz;
                if (math.any(position < minimum - 4f) || math.any(position > maximum + 4f)) continue;
                if (!client.ControlledSlots.Contains(entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId) &&
                    !fog.IsVisible(position)) continue;
                string content = bootstrap.Catalog.Content(
                    entityManager.GetComponentData<WorldContentReference>(entity).Id).Value;
                if (catalog.TryGetWallPiece(content[(content.LastIndexOf('/') + 1)..],
                        out C3WallPieceDefinition? piece))
                {
                    context.Walls[C3WallLayout.WallCellAt(position)] = (
                        entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value, piece.Sprite,
                        piece.IsGate);
                }
                else if (entityManager.HasBuffer<C3NavigationObstacleCell>(entity))
                {
                    DynamicBuffer<C3NavigationObstacleCell> cells =
                        entityManager.GetBuffer<C3NavigationObstacleCell>(entity, true);
                    if (contextBuildingCount == contextBuildings.Count)
                        contextBuildings.Add((position, new List<int2>(cells.Length)));
                    List<int2> offsets = contextBuildings[contextBuildingCount].Offsets;
                    offsets.Clear();
                    foreach (C3NavigationObstacleCell cell in cells) offsets.Add(cell.Offset);
                    contextBuildings[contextBuildingCount++] = (position, offsets);
                }
            }

            using EntityQuery collidables = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3ReplicatedCollisionShape>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<LocalTransform>());
            using EntityQuery resources = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3EnvironmentResource>(), ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            entityManager.CompleteDependencyBeforeRO<C3ReplicatedCollisionShape>();
            entityManager.CompleteDependencyBeforeRO<WorldEntityIdentity>();
            entityManager.CompleteDependencyBeforeRO<LocalTransform>();
            entityManager.CompleteDependencyBeforeRO<C3LifeState>();
            entityManager.CompleteDependencyBeforeRO<C3SurfaceResource>();
            entityManager.CompleteDependencyBeforeRO<WorldContentReference>();
            var transforms = entityManager.GetComponentTypeHandle<LocalTransform>(true);
            var identities = entityManager.GetComponentTypeHandle<WorldEntityIdentity>(true);
            var shapes = entityManager.GetComponentTypeHandle<C3ReplicatedCollisionShape>(true);
            var lifeStates = entityManager.GetComponentTypeHandle<C3LifeState>(true);
            var owners = entityManager.GetComponentTypeHandle<C3Owner>(true);
            using NativeArray<ArchetypeChunk> collidableChunks = collidables.ToArchetypeChunkArray(Allocator.Temp);
            foreach (ArchetypeChunk chunk in collidableChunks)
            {
                NativeArray<LocalTransform> positions = chunk.GetNativeArray(ref transforms);
                NativeArray<C3ReplicatedCollisionShape> radii = chunk.GetNativeArray(ref shapes);
                NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref identities);
                NativeArray<C3LifeState> lives = chunk.Has(ref lifeStates) ? chunk.GetNativeArray(ref lifeStates) : default;
                NativeArray<C3Owner> owned = chunk.Has(ref owners) ? chunk.GetNativeArray(ref owners) : default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    float2 position = positions[index].Position.xz;
                    if (math.any(position < minimum) || math.any(position > maximum) ||
                        (lives.IsCreated && !lives[index].IsAlive) ||
                        (!owned.IsCreated || owned[index].PlayerIndex != C3SelectionSystem.InterfacePlayerIndex) &&
                        !fog.IsVisible(position)) continue;
                    blockers.Add(new C3ConstructionPlacementBlocker(position, radii[index].Radius, ids[index].Id.Value, null));
                }
            }

            var surfaces = entityManager.GetComponentTypeHandle<C3SurfaceResource>(true);
            var contents = entityManager.GetComponentTypeHandle<WorldContentReference>(true);
            var depositType = entityManager.GetComponentTypeHandle<C3ResourceDeposit>(true);
            using NativeArray<ArchetypeChunk> resourceChunks = resources.ToArchetypeChunkArray(Allocator.Temp);
            foreach (ArchetypeChunk chunk in resourceChunks)
            {
                NativeArray<LocalTransform> positions = chunk.GetNativeArray(ref transforms);
                NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref identities);
                NativeArray<C3SurfaceResource> surface = chunk.Has(ref surfaces) ? chunk.GetNativeArray(ref surfaces) : default;
                NativeArray<WorldContentReference> content = chunk.Has(ref contents) ? chunk.GetNativeArray(ref contents) : default;
                // What fog hides is no blocker, but for deposits once Geology
                // shows the player them.
                bool deposits = chunk.Has(ref depositType);
                for (int index = 0; index < chunk.Count; index++)
                {
                    float2 position = positions[index].Position.xz;
                    if (math.any(position < minimum) || math.any(position > maximum) ||
                        !fog.IsVisible(position) && !(deposits && geology)) continue;
                    C3ResourceKind kind;
                    if (surface.IsCreated) kind = surface[index].Kind;
                    else if (!content.IsCreated || !C3ConstructionPlacement.TryEnvironmentResourceKind(catalog.Scenery,
                                 bootstrap.Catalog.Content(content[index].Id), out kind)) continue;
                    // Clearing a tree is allowed; its obstacle tag is still checked.
                    if (kind != C3ResourceKind.Wood)
                        blockers.Add(new C3ConstructionPlacementBlocker(position, 0f, ids[index].Id.Value, kind));
                }
            }
        }

        private bool Submit()
        {
            if (definition == null || cluster.Cells.Count == 0) return false;
            if (place != null)
            {
                int2[] line = new int2[cluster.Cells.Count];
                for (int index = 0; index < line.Length; index++) line[index] = C3WallLayout.ToUnityCell(cluster.Cells[index]);
                return place(line);
            }
            builderSlot = C3ConstructionPlacementMode.SelectedBuilders(client.World.EntityManager, client.ControlledSlots, builders,
                definition);
            if (builders.Count == 0) return false;
            selectionTime = Time.unscaledTime;
            bool validated = UpdatePreview(projected: true, forSubmission: true);
            int2[] cells = new int2[cluster.Cells.Count];
            var laid = new List<int2>();
            for (int index = 0; index < cells.Length; index++)
            {
                cells[index] = C3WallLayout.ToUnityCell(cluster.Cells[index]);
                if (validated && results[index] == C3ConstructionPlacementResult.Valid)
                    laid.Add(cells[index]);
            }

            return client.Commands.ConstructBuilding(builderSlot, builders, definition.Id,
                C3ConstructionTarget.Wall(cells),
                append: Keyboard.current?.shiftKey.isPressed == true,
                predictedWallCells: laid) == PlayerCommandSubmissionResult.Queued;
        }
    }
}
