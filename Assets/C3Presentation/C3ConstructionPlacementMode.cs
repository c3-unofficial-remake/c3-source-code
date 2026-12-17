// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using C3Replication;

namespace C3Presentation
{
    // The construction ghost. Its verdict is the server's rule
    // (C3ConstructionPlacement) on this client's replicas, its own predicted
    // sites included; on a click it also asks what the server asks next
    // (builders that can walk there, the price) and refuses at once rather
    // than send a command the server would reject. What it cannot see
    // (blockers hidden in fog, units that moved since) the server's reply
    // names.
    internal sealed class C3ConstructionPlacementMode : IDisposable
    {
        private const float EnvironmentCellSize = 4f;

        // A replica unit may stand PositionTolerance off the server before a
        // correction, and the display pushes it up to as much again; the
        // ghost keeps that much further from units so the server, judging
        // where they really are, does not refuse what the ghost allowed.
        internal const float UnitMargin = 2f * C3MovementEvaluation.PositionTolerance;
        private readonly C3SeenObstacles seen = new();

        private readonly C3ClientSession client;
        private readonly C3GroundProjection projection;
        private readonly C3MoveOrderFeedback feedback;
        private readonly Action<C3EconomyBlockReason, C3ConstructionPlacementResult> refuse;
        private readonly C3ConstructionBuilderPoints builderPoints = new();
        private readonly List<float2> builderPositions = new();
        private readonly List<float2> buoys = new(4);
        internal readonly List<C3RangeIndicator> ranges = new(2);
        private readonly HashSet<int> takenPoints = new();
        private readonly List<C3ResourceCost> price = new(6);
        private readonly List<WorldEntityId> builders = new();
        private readonly EntityQuery resources;
        private readonly EntityQuery topologyMaps;
        private readonly EntityQuery definitionCatalogs;
        private readonly EntityQuery environments;
        private readonly EntityQuery collidables;
        private readonly List<C3ConstructionPlacementBlocker> blockers = new();
        private readonly Dictionary<long, List<int>> blockerCells = new();
        private readonly List<int> nearIndices = new();
        private readonly List<C3ConstructionPlacementBlocker> nearBlockers = new();
        private readonly List<C3ConstructionPlacementBlocker> groundBlockers = new();
        private float blockerReach;
        private readonly Dictionary<long, List<C3ConstructionPlacementBlocker>>
            environmentCells = new();
        private C3ConstructionDefinition? definition;
        internal C3ConstructionDefinition? Definition => definition;
        // The definition the server builds: a mine's variant for its deposit.
        private C3ConstructionDefinition? site;
        private C3ConstructionTarget? target;
        private Vector3 position;
        internal bool isValid;
        // Why the ghost is red, when this client can tell.
        internal C3ConstructionPlacementResult refusal;
        private int environmentCount = -1;
        private int environmentOrderVersion = -1;
        private C3ReplicaBootstrap? environmentBootstrap;
        private readonly Dictionary<ContentId, C3ResourceKind?> contentResourceKinds = new();
        // A mill's ghost shows the patches it would sow.
        private NativeParallelMultiHashMap<int2, C3MillSeedingSystem.MillResource> millResources;
        private int millResourceCount = -1;
        private int millResourceOrderVersion = -1;
        private int millResourceFog = -1;
        private bool millResourceGeology;
        // Deposit ids among the environment blockers. What fog hides is no
        // blocker, but for deposits once Geology shows the player them.
        private readonly HashSet<ulong> environmentDeposits = new();
        private readonly HashSet<int> millCells = new();
        internal readonly List<(float2 Position, bool Sowable)> fieldPatches = new();
        private readonly List<C3WallGhostPiece> fieldGhosts = new();

        // With ShiftPlansBuildings, a Shift press previews a line of ghosts
        // from the press to the cursor until mouse up submits it; a palette
        // press without Shift lays them along the drag. Shift keeps a match's
        // tool ready for the next gesture.
        private readonly C3DragPath rowPath = new();
        private float2 lineFrom;
        private int2 lineEnd;
        private readonly List<float2> rowPoints = new();
        internal readonly List<(float3 Position, bool Valid)> row = new();
        // Map cells of the planned ghosts and of this player's sites still to
        // build: each next ghost goes where the placement rule, counting them
        // as obstacles, would take it.
        private readonly HashSet<int> rowOccupied = new();
        private readonly List<C3WallGhostPiece> rowGhosts = new();
        private readonly List<float2> planned = new();
        private readonly List<Vector3> plannedSites = new();
        private readonly List<C3WallGhostPiece> settledSites = new();
        private enum Gesture { None, Single, Path, Line }
        private Gesture gesture;

        internal bool IsPlanning => row.Count > 0 || gesture != Gesture.None;

        // The most sites one editor placement or one construct command takes.
        private int RowLimit => place != null
            ? C3ObjectPlacement.MaximumPositions : C3ConstructBuildingCommandCodec.MaximumSiteCount;

        internal Func<bool> IsFocused { get; set; } = static () => Application.isFocused;

        // Finished-object placement from the palette always offers rows.
        private bool PlansRows => (place != null || settings.Effective.ShiftPlansBuildings) &&
            definition?.PlacementKind == C3ConstructionPlacementKind.Ground;

        private readonly C3Settings settings;

        public C3ConstructionPlacementMode(
            C3Settings settings,
            C3ClientSession client,
            C3GroundProjection projection,
            C3MoveOrderFeedback feedback,
            Action<C3EconomyBlockReason, C3ConstructionPlacementResult> refuse)
        {
            this.settings = settings;
            this.client = client;
            this.projection = projection;
            this.feedback = feedback;
            this.refuse = refuse;
            EntityManager entityManager = client.World.EntityManager;
            resources = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayerResourceState>());
            topologyMaps = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>(), ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
            definitionCatalogs = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            environments = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3EnvironmentResource>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            collidables = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3ReplicatedCollisionShape>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
        }

        public void Dispose()
        {
            builderPoints.Dispose();
            seen.Dispose();
            if (millResources.IsCreated) millResources.Dispose();
            if (!client.World.IsCreated) return;
            resources.Dispose();
            topologyMaps.Dispose();
            definitionCatalogs.Dispose();
            environments.Dispose();
            collidables.Dispose();
        }

        // The cheat tool places on the ground directly, without builders or price.
        private Func<float2[], bool>? place;

        public void Begin(C3ConstructionDefinition constructionDefinition, Func<float2[], bool>? place = null)
        {
            // Another building starts a plan of its own.
            ClearPlan();
            definition = constructionDefinition;
            this.place = place;
        }

        // The editor's quarter turns of the ghost (C3BuildingTurn); a match's
        // build tool never turns.
        internal int Quarters { get; set; }

        private IReadOnlyList<int2> Footprint(C3ConstructionDefinition construction) =>
            Quarters == 0 ? construction.Footprint : C3BuildingTurn.Turn(construction.Footprint, Quarters);

        // Where the ghost stands on the ground now.
        internal float2? Ground => target is { Kind: C3ConstructionTargetKind.Ground } ground ? ground.GroundPosition : null;

        // The deposit the ghost stands on now.
        internal ulong? Deposit => target is { Kind: C3ConstructionTargetKind.ResourceDeposit } deposit
            ? deposit.DepositEntityId.Value : null;

        // Where a click would place the ghost now, if it may.
        internal float2? ValidGround => isValid && target is { Kind: C3ConstructionTargetKind.Ground } ground
            ? ground.GroundPosition : null;

        public bool Process(
            Mouse mouse,
            Camera camera,
            UnitControlView unitControl,
            bool keepPlacing = false)
        {
            if (mouse.rightButton.wasPressedThisFrame)
            {
                // Cancelling drops every planned ghost with the tool.
                ClearPlan();
                unitControl.NotifyInterfaceCancelled();
                return false;
            }

            // Focus loss can reset the mouse too: that release must never
            // submit. Changing the row setting also drops an unfinished row.
            if (IsPlanning && (!IsFocused() || gesture is Gesture.Path or Gesture.Line && !PlansRows))
            {
                ClearPlan();
                return true;
            }
            bool shift = Keyboard.current?.shiftKey.isPressed == true;
            Vector2 mousePosition = mouse.position.ReadValue();
            bool projectedCursor = projection.TryProjectOnMap(camera, mousePosition, out Vector3 projected);
            if (gesture is Gesture.Path or Gesture.Line)
            {
                // The release sends the row last shown: the release point adds no site.
                if (projectedCursor && mouse.leftButton.isPressed) ExtendGroup(projected);
                if (mouse.leftButton.isPressed)
                {
                    ShowRow();
                    return true;
                }

                if (!mouse.leftButton.wasReleasedThisFrame || unitControl.IsWorldInputBlocked(mousePosition))
                {
                    ClearPlan();
                    return true;
                }

                return ReleaseRow(unitControl, shift) || keepPlacing;
            }

            if (!projectedCursor)
            {
                if (mouse.leftButton.wasReleasedThisFrame) gesture = Gesture.None;
                isValid = false;
                feedback.HideFormation();
                feedback.HideConstructionPreview();
                fieldGhosts.Clear();
                ShowRow();
                return true;
            }

            UpdatePreview(projected);
            ShowRow();
            if (mouse.leftButton.wasPressedThisFrame && !unitControl.IsWorldInputBlocked(mousePosition))
            {
                gesture = Gesture.Single;
                if (PlansRows && (shift || place != null))
                {
                    BeginGroup(projected, line: shift);
                    ShowRow();
                    if (mouse.leftButton.wasReleasedThisFrame) return ReleaseRow(unitControl, shift) || keepPlacing;
                }
            }

            if (!mouse.leftButton.wasReleasedThisFrame || gesture != Gesture.Single)
                return true;

            gesture = Gesture.None;
            if (unitControl.IsWorldInputBlocked(mousePosition)) return true;
            return Click(unitControl, shift) || keepPlacing;
        }

        private bool ReleaseRow(UnitControlView unitControl, bool shift)
        {
            // A Shift press next to this player's own site lays no row ghost
            // (AddRowSites passes crowded points over) while the single ghost,
            // adjusted clear of the site, shows valid: the release places that
            // ghost as a click does.
            if (row.Count == 0)
            {
                ClearPlan();
                return Click(unitControl, shift);
            }

            bool sent = SendPlan();
            if (sent && place == null) unitControl.NotifyConstructionPlaced();
            return !sent || shift;
        }

        private bool Click(UnitControlView unitControl, bool shift)
        {
            if (!isValid)
            {
                if (refusal != C3ConstructionPlacementResult.Valid)
                    refuse(C3EconomyBlockReason.InvalidConstruction, refusal);
                return true;
            }

            bool submitted = Submit(shift);
            if (submitted)
            {
                plannedSites.Clear();
                plannedSites.Add(position);
                Settle();
            }
            if (submitted && place == null)
            {
                unitControl.NotifyConstructionPlaced();
            }

            // Holding Shift keeps the construction ghost active so a series of
            // buildings can be placed without reopening the command.
            return !submitted || shift;
        }

        public void Cancel()
        {
            ClearPlan();
            definition = null;
            site = null;
            target = null;
            position = default;
            isValid = false;
            refusal = C3ConstructionPlacementResult.Valid;
            feedback.HideFormation();
            feedback.HideConstructionPreview();
        }

        internal void UpdatePreview(Vector3 projected)
        {
            if (definition is not C3ConstructionDefinition construction ||
                client.World == null || !client.World.IsCreated)
            {
                isValid = false;
                return;
            }

            refusal = C3ConstructionPlacementResult.Valid;
            EntityManager entityManager = client.World.EntityManager;
            float2 cursorPosition = new(projected.x, projected.z);
            float2 placementPosition;
            ulong targetDeposit = 0;
            if (construction.PlacementKind ==
                C3ConstructionPlacementKind.ResourceDeposit)
            {
                if (!TryFindDeposit(
                        entityManager,
                        projected,
                        out Entity deposit,
                        out placementPosition,
                        out float depositHeight))
                {
                    isValid = false;
                    placementPosition = cursorPosition;
                    target = null;
                }
                else
                {
                    projected.y = depositHeight;
                    targetDeposit = entityManager.GetComponentData<
                        WorldEntityIdentity>(deposit).Id.Value;
                    target = C3ConstructionTarget.Deposit(
                        new WorldEntityId(targetDeposit));
                    site = C3WorldCatalogAccess.Get(entityManager).Construction.MineVariant(
                        construction.Id.NationSid.ToString(),
                        entityManager.GetComponentData<C3ResourceDeposit>(deposit).Kind);
                }
            }
            else
            {
                placementPosition = cursorPosition;
                target = null;
                site = construction;
            }

            position = new Vector3(
                placementPosition.x,
                projected.y,
                placementPosition.y);
            using EntityQuery maps = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>());
            using EntityQuery terrains = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3CombatTerrain>());
            C3NavigationObstacleSystem? obstacles = client.World
                .GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (maps.CalculateEntityCount() != 1 ||
                terrains.CalculateEntityCount() != 1 ||
                obstacles == null ||
                (construction.PlacementKind ==
                    C3ConstructionPlacementKind.ResourceDeposit &&
                 targetDeposit == 0))
            {
                isValid = false;
            }
            else
            {
                GatherBlockers(entityManager, cursorPosition, construction);
                C3NavigationMap map = maps.GetSingleton<C3NavigationMap>();
                C3NavigationDynamicTags seenObstacles = seen.Of(entityManager, obstacles, map.Blob, client.ControlledSlots);
                C3CombatTerrain terrain = terrains.GetSingleton<C3CombatTerrain>();
                if (construction.PlacementKind == C3ConstructionPlacementKind.Ground)
                {
                    isValid = C3ConstructionPlacement.TryFindAdjustedGround(
                        construction,
                        cursorPosition,
                        ref map.Blob.Value,
                        seenObstacles,
                        ref terrain.Blob.Value,
                        blockers,
                        UnitMargin,
                        out placementPosition,
                        out refusal,
                        quarters: Quarters);
                    if (isValid)
                    {
                        target = C3ConstructionTarget.Ground(placementPosition);
                        position = new Vector3(
                            placementPosition.x,
                            C3ConstructionPlacement.GroundHeight(
                                ref terrain.Blob.Value,
                                ref map.Blob.Value,
                                placementPosition),
                            placementPosition.y);
                    }
                    else
                    {
                        position = projected;
                    }
                }
                else
                {
                    refusal = C3ConstructionPlacement.Validate(
                        site!,
                        placementPosition,
                        targetDeposit,
                        ref map.Blob.Value,
                        seenObstacles,
                        ref terrain.Blob.Value,
                        blockers,
                        UnitMargin);
                    isValid = refusal == C3ConstructionPlacementResult.Valid;
                }
            }

            // A client without presentation draws no ghost.
            C3ReplicaEntitiesGraphicsSystem? graphics = client.World
                .GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            C3ReplicaRenderTemplate? template = graphics?.RequestPlacementPreview(construction, position);
            feedback.ShowConstructionPreview(construction, position, isValid, template, Quarters * 90f);
            ShowRanges(entityManager, site ?? construction);
            // A port that can be placed marks its water point with four
            // buoys 3 units out.
            buoys.Clear();
            if (isValid && construction.IsPort && maps.CalculateEntityCount() == 1 &&
                C3ConstructionPlacement.TryPortResourcePoint(placementPosition,
                    ref maps.GetSingleton<C3NavigationMap>().Blob.Value, out float2 water,
                    construction.Placement.PortPointMinimumDistance, Quarters))
            {
                buoys.Add(water + new float2(3f, 0f));
                buoys.Add(water + new float2(0f, 3f));
                buoys.Add(water + new float2(-3f, 0f));
                buoys.Add(water + new float2(0f, -3f));
            }

            graphics?.ShowPlacementBuoys(buoys);
            PreviewFields(entityManager, construction, graphics);
        }

        // The mill's field grid where its ghost stands, grown, without the
        // patches on the mill itself, red where the seeding rule would skip
        // the patch. The original
        // draws none; its fields appear only once the mill is built.
        private void PreviewFields(EntityManager entityManager, C3ConstructionDefinition construction,
            C3ReplicaEntitiesGraphicsSystem? graphics)
        {
            fieldGhosts.Clear();
            // A mill that cannot stand there shows no wheat.
            if (!isValid || !TryPlacementWorld(out C3NavigationMap map, out _, out _)) return;
            float2 mill = new(position.x, position.z);
            millCells.Clear();
            C3ConstructionPlacement.AddFootprintCells(Footprint(construction), mill, ref map.Blob.Value, millCells);
            AddFieldGhosts(entityManager, construction.Id, mill, millCells, graphics, fieldGhosts);
        }

        // A mill's field grid, grown, by the seeding layout (C3MillSeedingSystem):
        // red where the rule would skip a patch.
        private void AddFieldGhosts(EntityManager entityManager, C3NationUnitId building, float2 mill,
            HashSet<int>? occupied, C3ReplicaEntitiesGraphicsSystem? graphics, List<C3WallGhostPiece> into)
        {
            fieldPatches.Clear();
            if (!settings.Effective.ShowMillFields ||
                C3MillSeedingSystem.FieldOption(C3WorldCatalogAccess.Get(entityManager), building) == null ||
                !TryPlacementWorld(out C3NavigationMap map, out C3CombatTerrain terrain,
                    out C3NavigationObstacleSystem? obstacles))
                return;

            int count = environments.CalculateEntityCount();
            int orderVersion = entityManager.GetComponentOrderVersion<C3EnvironmentResource>();
            if (!millResources.IsCreated)
                millResources = new NativeParallelMultiHashMap<int2, C3MillSeedingSystem.MillResource>(
                    math.max(1, count), Allocator.Persistent);
            int fogChanges = entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.Changes ?? 0;
            bool geology = Geology(entityManager);
            if (count != millResourceCount || orderVersion != millResourceOrderVersion ||
                fogChanges != millResourceFog || geology != millResourceGeology)
            {
                C3ClientFogView fog = Fog(entityManager);
                millResources.Clear();
                environments.CompleteDependency();
                var transformType = entityManager.GetComponentTypeHandle<LocalTransform>(true);
                var depositType = entityManager.GetComponentTypeHandle<C3ResourceDeposit>(true);
                using NativeArray<ArchetypeChunk> chunks = environments.ToArchetypeChunkArray(Allocator.Temp);
                foreach (ArchetypeChunk chunk in chunks)
                {
                    bool deposit = chunk.Has(ref depositType);
                    foreach (LocalTransform transform in chunk.GetNativeArray(ref transformType))
                        if (fog.IsVisible(transform.Position.xz) || deposit && geology)
                            C3MillSeedingSystem.AddResource(millResources, transform.Position.xz, deposit);
                }
                millResourceCount = count;
                millResourceOrderVersion = orderVersion;
                millResourceFog = fogChanges;
                millResourceGeology = geology;
            }

            C3WorldCatalogs sowingCatalogs = C3WorldCatalogAccess.Get(entityManager);
            C3SowingRule sowing = sowingCatalogs.Rules.Sowing;
            C3MillSeedingSystem.FieldPatches(sowing, mill, Quarters, ref map.Blob.Value,
                seen.Of(entityManager, obstacles!, map.Blob, client.ControlledSlots), millResources,
                occupied, fieldPatches);
            C3ReplicaRenderTemplate? template = graphics?.GrownFieldPreview;
            if (template == null) return;
            foreach ((float2 field, bool sowable) in fieldPatches)
                into.Add(new C3WallGhostPiece(template,
                    new Vector3(field.x, C3ConstructionPlacement.GroundHeight(ref terrain.Blob.Value, ref map.Blob.Value, field), field.y),
                    sowable, C3MillSeedingSystem.FieldYaw(sowing, Quarters), ownPose: true,
                    content: sowingCatalogs.Construction.Scenery.FieldContent));
        }

        // A press starts a ghost group: a line from the press point, or a
        // path along the drag.
        internal void BeginGroup(Vector3 projected, bool line = false)
        {
            gesture = line ? Gesture.Line : Gesture.Path;
            feedback.HideConstructionPreview();
            float2 cursor = new(projected.x, projected.z);
            row.Clear();
            rowOccupied.Clear();
            OccupyOwnSites();
            rowPath.Begin(cursor);
            lineFrom = cursor;
            lineEnd = (int2)math.floor(cursor / C3ConstructionPlacement.NavigationCellSize);
            rowPoints.Clear();
            rowPoints.Add(cursor);
            AddRowSites();
        }

        // A path only grows; a line is laid anew each time the cursor
        // reaches another cell.
        internal void ExtendGroup(Vector3 projected)
        {
            float2 cursor = new(projected.x, projected.z);
            rowPoints.Clear();
            if (gesture == Gesture.Path)
                rowPath.Extend(cursor, C3ConstructionPlacement.NavigationCellSize, rowPoints, int.MaxValue);
            else if (gesture == Gesture.Line)
            {
                int2 end = (int2)math.floor(cursor / C3ConstructionPlacement.NavigationCellSize);
                if (end.Equals(lineEnd)) return;
                lineEnd = end;
                row.Clear();
                rowOccupied.Clear();
                OccupyOwnSites();
                C3DragPath.Line(lineFrom, cursor, C3ConstructionPlacement.NavigationCellSize, rowPoints, int.MaxValue);
            }
            else return;
            AddRowSites();
        }

        internal void EndGroup() => gesture = Gesture.None;

        // Orders the planned ghosts, in the order they went down, as one
        // command, each through the checks a click makes; ghosts past what
        // the resources pay for are dropped with the shortage notice.
        internal bool SendPlan()
        {
            EntityManager entityManager = client.World.EntityManager;
            if (definition is not C3ConstructionDefinition construction || row.Count == 0)
            {
                ClearPlan();
                return false;
            }

            if (place != null)
            {
                planned.Clear();
                plannedSites.Clear();
                foreach ((float3 position, bool _) in row)
                {
                    planned.Add(position.xz);
                    plannedSites.Add(position);
                }
                ClearPlan();
                if (planned.Count == 0 || !place(planned.ToArray())) return false;
                Settle();
                return true;
            }

            PlayerSlotId slot = SelectedBuilders(entityManager, client.ControlledSlots, builders, construction);
            C3EconomyBlockReason economy = builders.Count == 0
                ? C3EconomyBlockReason.None
                : Economy(entityManager, construction);
            if (builders.Count == 0 || economy != C3EconomyBlockReason.None)
            {
                if (economy != C3EconomyBlockReason.None) refuse(economy, C3ConstructionPlacementResult.Valid);
                ClearPlan();
                return false;
            }

            int affordable = Affordable(client, construction, row.Count);
            planned.Clear();
            plannedSites.Clear();
            bool shortage = false;
            foreach ((float3 position, bool _) in row)
            {
                if (!CanReach(entityManager, construction, position, builders)) continue;
                if (planned.Count == affordable)
                {
                    shortage = true;
                    break;
                }

                planned.Add(position.xz);
                plannedSites.Add(position);
            }

            ClearPlan();
            if (shortage) refuse(C3EconomyBlockReason.InsufficientResources, C3ConstructionPlacementResult.Valid);
            if (planned.Count == 0 || client.Commands.ConstructBuilding(slot, builders, construction.Id,
                    C3ConstructionTarget.Ground(planned.ToArray()), append: true) != PlayerCommandSubmissionResult.Queued)
                return false;
            Settle();
            return true;
        }

        // The sent sites keep their ghosts until the sites show up.
        private void Settle()
        {
            if (definition is not C3ConstructionDefinition construction) return;
            C3ReplicaRenderTemplate? template = client.World
                .GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>()?.RequestPlacementPreview(construction);
            settledSites.Clear();
            foreach (Vector3 site in plannedSites) settledSites.Add(new C3WallGhostPiece(template, site, true, Quarters * 90f));
            feedback.Settle(settledSites);
        }

        internal void ClearPlan()
        {
            gesture = Gesture.None;
            rowPath.Clear();
            row.Clear();
            rowOccupied.Clear();
            fieldGhosts.Clear();
            feedback.HideWallPreview();
        }

        // Every cell along the drag is a candidate. One the row's ghosts, the
        // player's own sites, terrain, buildings or resources refuse is passed
        // over; the first the building clears gets a ghost. A ghost only units
        // refuse stays, red, and goes out with the rest: the server, judging
        // where they stand by then, lays or skips it.
        private void AddRowSites()
        {
            if (rowPoints.Count == 0 || definition is not C3ConstructionDefinition construction ||
                !TryPlacementWorld(out C3NavigationMap map, out C3CombatTerrain terrain,
                    out C3NavigationObstacleSystem? obstacles))
                return;
            float2 minimum = rowPoints[0], maximum = rowPoints[0];
            foreach (float2 point in rowPoints)
            {
                minimum = math.min(minimum, point);
                maximum = math.max(maximum, point);
            }

            GatherBlockers(client.World.EntityManager, (minimum + maximum) * 0.5f, construction,
                math.distance(minimum, maximum) * 0.5f);
            IndexBlockers(construction);
            C3NavigationDynamicTags seenObstacles = seen.Of(client.World.EntityManager, obstacles!, map.Blob, client.ControlledSlots);
            IReadOnlyList<int2> footprint = Footprint(construction);
            foreach (float2 point in rowPoints)
            {
                if (row.Count >= RowLimit) return;
                float2 snapped = C3ConstructionPlacement.SnapGround(point);
                if (C3ConstructionPlacement.NearOccupied(construction, snapped, ref map.Blob.Value, rowOccupied, Quarters))
                    continue;
                bool valid = C3ConstructionPlacement.TryFindAdjustedGround(construction, point,
                    ref map.Blob.Value, seenObstacles, ref terrain.Blob.Value, BlockersNear(point), UnitMargin,
                    out float2 placed, out _, rowOccupied, Quarters);
                if (!valid)
                {
                    groundBlockers.Clear();
                    foreach (C3ConstructionPlacementBlocker blocker in nearBlockers)
                        if (blocker.ResourceKind.HasValue) groundBlockers.Add(blocker);
                    if (!C3ConstructionPlacement.TryFindAdjustedGround(construction, point, ref map.Blob.Value,
                            seenObstacles, ref terrain.Blob.Value, groundBlockers, UnitMargin, out placed, out _,
                            rowOccupied, Quarters))
                        continue;
                }
                C3ConstructionPlacement.AddFootprintCells(footprint, placed, ref map.Blob.Value,
                    rowOccupied);
                float height = C3ConstructionPlacement.GroundHeight(ref terrain.Blob.Value, ref map.Blob.Value, placed);
                row.Add((new float3(placed.x, height, placed.y), valid));
            }
        }

        // Sites placed earlier, predicted or the server's, that are not built yet.
        private void OccupyOwnSites()
        {
            if (!TryPlacementWorld(out C3NavigationMap map, out _, out _)) return;
            EntityManager entityManager = client.World.EntityManager;
            using EntityQuery sites = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3ConstructionSite>(),
                ComponentType.ReadOnly<WorldEntityOwner>(), ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<C3NavigationObstacleCell>());
            using NativeArray<Entity> entities = sites.ToEntityArray(Allocator.Temp);
            List<int2> footprint = new();
            foreach (Entity site in entities)
            {
                if (entityManager.GetComponentData<C3ConstructionSite>(site).Status == C3ConstructionStatus.Complete ||
                    !client.ControlledSlots.Contains(entityManager.GetComponentData<WorldEntityOwner>(site).SlotId))
                    continue;
                footprint.Clear();
                foreach (C3NavigationObstacleCell cell in entityManager.GetBuffer<C3NavigationObstacleCell>(site))
                    footprint.Add(cell.Offset);
                C3ConstructionPlacement.AddFootprintCells(footprint,
                    entityManager.GetComponentData<LocalTransform>(site).Position.xz, ref map.Blob.Value, rowOccupied);
            }
        }

        // The gathered blockers by cell, and how far from a ghost's point one
        // can refuse it.
        private void IndexBlockers(C3ConstructionDefinition construction)
        {
            blockerCells.Clear();
            float widest = 0f;
            for (int index = 0; index < blockers.Count; index++)
            {
                C3ConstructionPlacementBlocker blocker = blockers[index];
                long key = EnvironmentCell(blocker.Position);
                if (!blockerCells.TryGetValue(key, out List<int>? cell))
                    blockerCells.Add(key, cell = new List<int>());
                cell.Add(index);
                widest = math.max(widest, blocker.Radius);
            }

            blockerReach = C3ConstructionPlacement.BlockerReach(Footprint(construction), widest, UnitMargin,
                construction.Placement);
        }

        // The indexed blockers that could refuse a ghost at or adjusted from
        // point, in the order gathered: the rule names the first it meets.
        private List<C3ConstructionPlacementBlocker> BlockersNear(float2 point)
        {
            nearIndices.Clear();
            int2 first = (int2)math.floor((point - blockerReach) / EnvironmentCellSize);
            int2 last = (int2)math.floor((point + blockerReach) / EnvironmentCellSize);
            for (int row = first.y; row <= last.y; row++)
                for (int column = first.x; column <= last.x; column++)
                    if (blockerCells.TryGetValue(EnvironmentCell(new int2(column, row)), out List<int>? cell))
                        nearIndices.AddRange(cell);
            nearIndices.Sort();
            nearBlockers.Clear();
            foreach (int index in nearIndices) nearBlockers.Add(blockers[index]);
            return nearBlockers;
        }

        private bool TryPlacementWorld(out C3NavigationMap map, out C3CombatTerrain terrain,
            out C3NavigationObstacleSystem? obstacles)
        {
            EntityManager entityManager = client.World.EntityManager;
            using EntityQuery maps = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            using EntityQuery terrains = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            obstacles = client.World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            map = default;
            terrain = default;
            if (maps.CalculateEntityCount() != 1 || terrains.CalculateEntityCount() != 1 || obstacles == null)
                return false;
            map = maps.GetSingleton<C3NavigationMap>();
            terrain = terrains.GetSingleton<C3CombatTerrain>();
            return true;
        }

        // The planned ghosts, red where a site is refused or past what the
        // resources pay for.
        internal void ShowRow()
        {
            if (definition is not C3ConstructionDefinition construction || row.Count == 0)
            {
                if (fieldGhosts.Count > 0) feedback.ShowWallPreview(fieldGhosts);
                else feedback.HideWallPreview();
                return;
            }

            C3ReplicaRenderTemplate? template = client.World
                .GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>()?.RequestPlacementPreview(construction);
            int affordable = place != null ? row.Count : Affordable(client, construction, row.Count);
            rowGhosts.Clear();
            for (int index = 0; index < row.Count; index++)
            {
                (float3 position, bool valid) = row[index];
                if (valid) valid = affordable-- > 0;
                rowGhosts.Add(new C3WallGhostPiece(template, position, valid, Quarters * 90f, content: construction.ContentKey));
            }

            feedback.ShowWallPreview(rowGhosts);
        }

        // How many of up to `wanted` buildings this client can pay for, after
        // what its unsettled commands spend (also the paid wall's pieces).
        internal static int Affordable(C3ClientSession client, C3ConstructionDefinition building, int wanted)
        {
            EntityManager entityManager = client.World.EntityManager;
            C3LocalEconomyState? local = C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager);
            using EntityQuery resources = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayerResourceState>());
            if (local == null || resources.CalculateEntityCount() != 1) return wanted;
            C3PlayerResourceLedger available = client.World.GetExistingSystemManaged<C3CommandPredictionSystem>()
                .Available(resources.GetSingleton<C3LocalPlayerResourceState>());
            IReadOnlyList<C3ResourceCost> price = C3EconomyRules.CurrentPrice(local.Player, C3WorldCatalogAccess.Get(entityManager),
                building.Id);
            if (price.Count == 0) return wanted;
            if (price.Count == 1 && price[0].Amount > 0)
                return math.clamp(available.Available(price[0].Kind) / price[0].Amount, 0, wanted);
            int count = 0;
            while (count < wanted && available.CanAfford(price))
            {
                available.Debit(price);
                count++;
            }

            return count;
        }

        // A tower's weapon ranges, as its selection would show them.
        private void ShowRanges(EntityManager entityManager, C3ConstructionDefinition construction)
        {
            ranges.Clear();
            if (definitionCatalogs.CalculateEntityCount() == 1 &&
                C3WorldCatalogAccess.Get(entityManager).NationUnits.TryResolve(
                    construction.Id, out C3NationUnitIndex index, out _))
            {
                ref C3NationUnitCatalogBlob catalog = ref definitionCatalogs
                    .GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
                ref C3GameplayDefinitionBlob definition = ref catalog.DefinitionAt(index.BlobArrayIndex);
                if (C3RangeIndicatorController.HasRange(ref definition, catalog.Combat.MeleeAttackRadius))
                    C3RangeIndicatorController.Add(ranges, position, ref definition,
                        C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager)?.Player
                            .DefinitionResearch(construction.Id) ?? C3DefinitionResearch.None,
                        catalog.Combat.MeleeAttackRadius);
            }
            feedback.ShowPlacementRanges(ranges);
        }

        // The free deposit under the cursor. One fog hides is known only with
        // Geology, as its minimap cross shows it, and then not whether a mine
        // holds it: the authority judges that.
        private static bool TryFindDeposit(
            EntityManager entityManager,
            Vector3 projected,
            out Entity result,
            out float2 position,
            out float height)
        {
            result = Entity.Null;
            position = default;
            height = 0f;
            float bestDistance = 1.5f * 1.5f;
            using EntityQuery deposits = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3ResourceDeposit>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> entities = deposits.ToEntityArray(
                Allocator.Temp);
            C3ClientFogView fog = entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;
            bool geology = C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager)?.Player.Geology == true;
            foreach (Entity entity in entities)
            {
                LocalTransform transform = entityManager.GetComponentData<
                    LocalTransform>(entity);
                float2 candidate = transform.Position.xz;
                bool seen = fog.IsVisible(candidate);
                if (!seen && !geology ||
                    seen && entityManager.GetComponentData<C3ResourceDeposit>(entity).ClaimedByEntityId != 0)
                {
                    continue;
                }

                float distance = math.distancesq(
                    candidate,
                    new float2(projected.x, projected.z));
                if (distance <= bestDistance)
                {
                    bestDistance = distance;
                    result = entity;
                    position = candidate;
                    height = transform.Position.y;
                }
            }

            return result != Entity.Null;
        }

        // reach: how far past center the sites to check spread.
        private void GatherBlockers(
            EntityManager entityManager,
            float2 center,
            C3ConstructionDefinition construction,
            float reach = 0f)
        {
            blockers.Clear();
            C3ReplicaBootstrap? bootstrap = client.World
                .GetExistingSystemManaged<C3ClientContentStreamingSystem>()
                ?.Bootstrap;
            float footprintRadius = 0f;
            foreach (int2 cell in construction.Footprint)
            {
                footprintRadius = math.max(
                    footprintRadius,
                    math.length(new float2(cell.x, cell.y)) *
                    C3ConstructionPlacement.NavigationCellSize);
            }

            float adjustmentRadius = construction.PlacementKind ==
                C3ConstructionPlacementKind.Ground
                ? math.sqrt(2f)
                : 0f;
            float resourceClearance = construction.PlacementKind ==
                C3ConstructionPlacementKind.ResourceDeposit
                ? construction.Placement.MineStoneClearance
                : construction.Placement.DepositClearance;
            float searchRadius = footprintRadius + adjustmentRadius +
                resourceClearance + C3ConstructionPlacement.NavigationCellSize + reach;

            // Any structural change to an environment resource, a tree felled
            // or one arriving, moves its version; other entities' churn, such
            // as replicas spawning, leaves the cache alone.
            int currentEnvironmentCount = environments.CalculateEntityCount();
            int currentEnvironmentOrderVersion = entityManager.GetComponentOrderVersion<C3EnvironmentResource>();
            if (currentEnvironmentCount != environmentCount ||
                currentEnvironmentOrderVersion != environmentOrderVersion ||
                !ReferenceEquals(bootstrap, environmentBootstrap))
            {
                environmentCells.Clear();
                // Content ids are the bootstrap's.
                if (!ReferenceEquals(bootstrap, environmentBootstrap)) contentResourceKinds.Clear();
                environments.CompleteDependency();
                var transformType = entityManager.GetComponentTypeHandle<LocalTransform>(true);
                var identityType = entityManager.GetComponentTypeHandle<WorldEntityIdentity>(true);
                var surfaceType = entityManager.GetComponentTypeHandle<C3SurfaceResource>(true);
                var contentType = entityManager.GetComponentTypeHandle<WorldContentReference>(true);
                var depositType = entityManager.GetComponentTypeHandle<C3ResourceDeposit>(true);
                environmentDeposits.Clear();
                var shapeType = entityManager.GetComponentTypeHandle<C3ReplicatedCollisionShape>(true);
                using NativeArray<ArchetypeChunk> chunks = environments.ToArchetypeChunkArray(Allocator.Temp);
                foreach (ArchetypeChunk chunk in chunks)
                {
                    if (chunk.Has(ref shapeType)) continue;
                    NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref transformType);
                    NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref identityType);
                    NativeArray<C3SurfaceResource> surfaces = chunk.Has(ref surfaceType)
                        ? chunk.GetNativeArray(ref surfaceType) : default;
                    NativeArray<WorldContentReference> contents = chunk.Has(ref contentType)
                        ? chunk.GetNativeArray(ref contentType) : default;
                    bool deposits = chunk.Has(ref depositType);
                    for (int index = 0; index < chunk.Count; index++)
                    {
                        if (deposits) environmentDeposits.Add(identities[index].Id.Value);
                        C3ResourceKind? resourceKind = surfaces.IsCreated ? surfaces[index].Kind
                            : contents.IsCreated && bootstrap != null
                                ? ContentResourceKind(bootstrap, contents[index].Id) : null;
                        if (!resourceKind.HasValue)
                        {
                            continue;
                        }

                        float2 environmentPosition = transforms[index].Position.xz;
                        C3ConstructionPlacementBlocker blocker = new(
                            environmentPosition,
                            0f,
                            identities[index].Id.Value,
                            resourceKind);
                        long key = EnvironmentCell(environmentPosition);
                        if (!environmentCells.TryGetValue(
                                key,
                                out List<C3ConstructionPlacementBlocker>? cell))
                        {
                            cell = new List<C3ConstructionPlacementBlocker>();
                            environmentCells.Add(key, cell);
                        }

                        cell.Add(blocker);
                    }
                }

                environmentCount = currentEnvironmentCount;
                environmentOrderVersion = currentEnvironmentOrderVersion;
                environmentBootstrap = bootstrap;
            }

            C3ClientFogView fog = Fog(entityManager);
            bool geology = Geology(entityManager);
            int2 minimumCell = (int2)math.floor(
                (center - searchRadius) / EnvironmentCellSize);
            int2 maximumCell = (int2)math.floor(
                (center + searchRadius) / EnvironmentCellSize);
            for (int row = minimumCell.y; row <= maximumCell.y; row++)
            {
                for (int column = minimumCell.x;
                     column <= maximumCell.x;
                     column++)
                {
                    if (environmentCells.TryGetValue(
                            EnvironmentCell(new int2(column, row)),
                            out List<C3ConstructionPlacementBlocker>? cell))
                    {
                        foreach (C3ConstructionPlacementBlocker blocker in cell)
                            if (fog.IsVisible(blocker.Position) || geology && environmentDeposits.Contains(blocker.EntityId))
                                blockers.Add(blocker);
                    }
                }
            }

            // Every collidable replica is a candidate: a Burst pass keeps the
            // ones in reach, in the query's order.
            collidables.CompleteDependency();
            using var found = new NativeList<Collidable>(Allocator.TempJob);
            new GatherCollidables
            {
                Fog = Fog(entityManager),
                Owners = entityManager.GetComponentTypeHandle<C3Owner>(true),
                Transforms = entityManager.GetComponentTypeHandle<LocalTransform>(true),
                Shapes = entityManager.GetComponentTypeHandle<C3ReplicatedCollisionShape>(true),
                Identities = entityManager.GetComponentTypeHandle<WorldEntityIdentity>(true),
                Lives = entityManager.GetComponentTypeHandle<C3LifeState>(true),
                Center = center,
                SearchRadius = searchRadius,
                Found = found
            }.Run(collidables);
            foreach (Collidable collidable in found)
                blockers.Add(new C3ConstructionPlacementBlocker(collidable.Position, collidable.Radius, collidable.Id,
                    null));
        }

        private struct Collidable
        {
            public float2 Position;
            public float Radius;
            public ulong Id;
        }

        // What fog hides is left to the authority: a placement the ghost
        // refused for it would tell that something stands there.
        private static C3ClientFogView Fog(EntityManager entityManager) =>
            entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;

        [BurstCompile]
        private struct GatherCollidables : IJobChunk
        {
            public C3ClientFogView Fog;
            [ReadOnly] public ComponentTypeHandle<C3Owner> Owners;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<C3ReplicatedCollisionShape> Shapes;
            [ReadOnly] public ComponentTypeHandle<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Lives;
            public float2 Center;
            public float SearchRadius;
            public NativeList<Collidable> Found;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref Transforms);
                NativeArray<C3ReplicatedCollisionShape> shapes = chunk.GetNativeArray(ref Shapes);
                NativeArray<WorldEntityIdentity> identities = chunk.GetNativeArray(ref Identities);
                bool hasLives = chunk.Has(ref Lives);
                NativeArray<C3LifeState> lives = hasLives ? chunk.GetNativeArray(ref Lives) : default;
                NativeArray<C3Owner> owners = chunk.Has(ref Owners) ? chunk.GetNativeArray(ref Owners) : default;
                for (int index = 0; index < chunk.Count; index++)
                {
                    if (hasLives && !lives[index].IsAlive) continue;
                    float2 position = transforms[index].Position.xz;
                    if ((!owners.IsCreated || owners[index].PlayerIndex != C3SelectionSystem.InterfacePlayerIndex) &&
                        !Fog.IsVisible(position)) continue;
                    float radius = shapes[index].Radius;
                    float range = SearchRadius + radius;
                    if (math.distancesq(position, Center) > range * range) continue;
                    Found.Add(new Collidable { Position = position, Radius = radius, Id = identities[index].Id.Value });
                }
            }
        }

        private C3ResourceKind? ContentResourceKind(C3ReplicaBootstrap bootstrap, ContentId content)
        {
            if (!contentResourceKinds.TryGetValue(content, out C3ResourceKind? kind))
            {
                kind = C3ConstructionPlacement.TryEnvironmentResourceKind(
                    C3WorldCatalogAccess.Get(client.World.EntityManager).Construction.Scenery, bootstrap.Catalog.Content(content),
                    out C3ResourceKind found) ? found : null;
                contentResourceKinds.Add(content, kind);
            }

            return kind;
        }

        private static long EnvironmentCell(float2 position)
        {
            return EnvironmentCell((int2)math.floor(position / EnvironmentCellSize));
        }

        private static long EnvironmentCell(int2 cell)
        {
            return ((long)cell.x << 32) ^ (uint)cell.y;
        }

        // The selected units that can build this, of one country: the first
        // builder's. Returns that builder's slot. The server refuses a
        // command naming a builder whose menu lacks the building.
        internal static PlayerSlotId SelectedBuilders(EntityManager entityManager, C3ControlSet controls,
            List<WorldEntityId> builders, C3ConstructionDefinition definition)
        {
            C3ConstructionCatalog catalog = C3WorldCatalogAccess.Get(
                entityManager).Construction;
            using EntityQuery selected = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<C3Unit>(),
                ComponentType.ReadOnly<C3Selectable>(), ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldEntityOwner>());
            using NativeArray<Entity> entities = selected.ToEntityArray(
                Allocator.Temp);
            builders.Clear();
            // A construction acts for one country: the first builder's.
            PlayerSlotId slot = default;
            foreach (Entity entity in entities)
            {
                PlayerSlotId owner = entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId;
                if (!controls.Contains(owner))
                {
                    continue;
                }

                C3Selectable selectable = entityManager.GetComponentData<
                    C3Selectable>(entity);
                C3NationUnitId builder = new(
                    selectable.CountryId.ToString(),
                    selectable.TypeId.ToString());
                if (!catalog.TryGetMenu(builder, out IReadOnlyList<C3ConstructionMenuSlot>? menu) ||
                    !MenuContains(menu, definition.Id))
                {
                    continue;
                }

                if (slot.IsValid && owner != slot)
                {
                    continue;
                }

                slot = owner;
                builders.Add(entityManager.GetComponentData<WorldEntityIdentity>(
                    entity).Id);
            }

            return slot;
        }

        private static bool MenuContains(IReadOnlyList<C3ConstructionMenuSlot> menu, C3NationUnitId id)
        {
            foreach (C3ConstructionMenuSlot slot in menu)
                if (slot.Definition.Id.Equals(id)) return true;
            return false;
        }

        private bool Submit(bool append)
        {
            if (definition is not C3ConstructionDefinition construction ||
                site is not C3ConstructionDefinition building ||
                target is not C3ConstructionTarget constructionTarget)
            {
                return false;
            }

            if (place != null)
                return constructionTarget.Kind == C3ConstructionTargetKind.Ground && place(new[] { constructionTarget.GroundPosition });
            EntityManager entityManager = client.World.EntityManager;
            PlayerSlotId slot = SelectedBuilders(entityManager, client.ControlledSlots, builders, construction);
            if (builders.Count == 0) return false;
            C3EconomyBlockReason economy = Economy(entityManager, building);
            if (economy != C3EconomyBlockReason.None)
            {
                refuse(economy, C3ConstructionPlacementResult.Valid);
                return false;
            }

            if (!CanReach(entityManager, building, position, builders))
            {
                refuse(C3EconomyBlockReason.InvalidConstruction, C3ConstructionPlacementResult.Unreachable);
                return false;
            }

            return client.Commands.ConstructBuilding(
                    slot,
                    builders,
                    construction.Id,
                    constructionTarget,
                    append) == PlayerCommandSubmissionResult.Queued;
        }

        // The server's economy check (C3ConstructionPlacementSystem) on the
        // replicated economy, after what this client's unsettled commands
        // spend and refund.
        private C3EconomyBlockReason Economy(EntityManager entityManager, C3ConstructionDefinition building)
        {
            C3LocalEconomyState? local = C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager);
            if (local == null || resources.CalculateEntityCount() != 1)
                return C3EconomyBlockReason.None;
            C3PlayerEconomyState economy = local.Player;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entityManager);
            C3EconomyBlockReason access = C3EconomyRules.ObjectAccess(economy, catalogs, building.Id,
                building.UnitLockId, building.UnitLockCount);
            if (access != C3EconomyBlockReason.None) return access;
            C3LocalPlayerResourceState state = resources.GetSingleton<C3LocalPlayerResourceState>();
            C3PlayerResourceLedger available = client.World.GetExistingSystemManaged<C3CommandPredictionSystem>()
                .Available(state);
            C3EconomyRules.CurrentPrice(economy, catalogs, building.Id, price);
            return available.CanAfford(price) ? C3EconomyBlockReason.None : C3EconomyBlockReason.InsufficientResources;
        }

        // The server's builder points (C3ConstructionBuilderPoints), walked to
        // from where this client draws the builders. The server keeps the
        // nearest builders, those with the fewest orders first; the client
        // knows no orders and keeps the nearest. Unless the Unreachable construction
        // rule forbids it every site is reachable, as in the original.
        private bool CanReach(EntityManager entityManager, C3ConstructionDefinition building, Vector3 sitePosition,
            List<WorldEntityId> builders) =>
            CanReach(entityManager, building.BuilderPoints(building.MaximumBuilderCount), building.MaximumBuilderCount,
                new float2(sitePosition.x, sitePosition.z), builders);

        internal bool CanReach(EntityManager entityManager, IReadOnlyList<float2> points, int maximumBuilders,
            float2 position, List<WorldEntityId> builders)
        {
            if ((client.LiveRules?.UnreachableConstructionForbidden ?? client.Bootstrap?.UnreachableConstructionForbidden) != true ||
                FogActive(entityManager))
                return true;
            EntityQuery maps = topologyMaps;
            C3NavigationObstacleSystem? obstacles = client.World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (maps.CalculateEntityCount() != 1 || obstacles == null) return true;
            C3NavigationTopologySnapshot topology = entityManager.GetComponentData<C3NavigationTopologyRuntime>(
                maps.GetSingletonEntity()).Snapshot;
            if (!topology.IsCreated) return true;
            GatherBuilderPositions(entityManager, builders, builderPositions);
            builderPositions.Sort((left, right) =>
                math.distancesq(left, position).CompareTo(math.distancesq(right, position)));
            if (builderPositions.Count > maximumBuilders)
                builderPositions.RemoveRange(maximumBuilders, builderPositions.Count - maximumBuilders);
            takenPoints.Clear();
            C3NavigationMap map = maps.GetSingleton<C3NavigationMap>();
            return builderPoints.TryAssign(points, position,
                builderPositions, takenPoints, ref map.Blob.Value, topology, obstacles.DynamicTags, any: true);
        }

        // The dynamic obstacles a ghost may weigh (C3SeenObstacles).
        internal C3NavigationDynamicTags SeenObstacles(EntityManager entityManager, C3NavigationObstacleSystem obstacles,
            BlobAssetReference<C3NavigationMapBlob> map) => seen.Of(entityManager, obstacles, map, client.ControlledSlots);

        // Geology shows the player every deposit, fog or not.
        private static bool Geology(EntityManager entityManager) =>
            C3ClientReplicationReceiveSystem.LocalEconomyOf(entityManager)?.Player.Geology == true;

        // While fog hides anything, reachability is the authority's to judge:
        // the regions the builders walk are shaped by every obstacle, those
        // fog hides included, and by ground the player has not seen, so any
        // answer, or whether the ghost could give one, would tell of them.
        private static bool FogActive(EntityManager entityManager) => Fog(entityManager).Pixels.IsCreated;

        internal C3NavigationTopologySnapshot Topology =>
            topologyMaps.TryGetSingleton(out C3NavigationTopologyRuntime runtime) ? runtime.Snapshot : default;

        internal bool CanReachWallPiece(IReadOnlyList<float2> points, float2 position, List<float2> positions,
            ref C3NavigationMapBlob map, in C3NavigationTopologySnapshot topology, in C3NavigationDynamicTags dynamicTags)
        {
            if (!topology.IsCreated || FogActive(client.World.EntityManager)) return true;
            builderPositions.Clear();
            builderPositions.AddRange(positions);
            builderPositions.Sort((left, right) =>
                math.distancesq(left, position).CompareTo(math.distancesq(right, position)));
            takenPoints.Clear();
            return builderPoints.TryAssign(points, position, builderPositions, takenPoints, ref map, topology,
                dynamicTags, any: true, reuseTopologyPaths: true);
        }

        internal static void GatherBuilderPositions(EntityManager entityManager, List<WorldEntityId> builders, List<float2> positions)
        {
            C3ClientReplicationReceiveSystem replication =
                entityManager.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            positions.Clear();
            foreach (WorldEntityId builder in builders)
                if (replication.TryGetReplicaEntity(builder.Value, out Entity entity))
                    positions.Add(entityManager.GetComponentData<LocalTransform>(entity).Position.xz);
        }
    }
}
