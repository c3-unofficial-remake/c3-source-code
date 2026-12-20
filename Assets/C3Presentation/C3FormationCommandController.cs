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
using C3UI.Localization;
using C3UI;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Profiling;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using C3Replication;

namespace C3Presentation
{
    internal sealed partial class C3FormationCommandController : IDisposable,
        UnitControlActions
    {
        private readonly List<WorldEntityId> entityIds = new();
        private readonly List<Entity> ownSelected = new();
        private readonly C3SelectionPicker picker;
        private readonly List<Entity> resourceTargets = new();
        private readonly List<Entity> attackTargets = new();
        private readonly List<Entity> cursorTargets = new();
        private readonly C3GameCursorSet cursors;
        private readonly EntityQuery cursorObjects;
        private readonly EntityQuery cursorSelection;
        private readonly EntityQuery recordedSelection;
        // The recorded selection, sorted, taken again only when the selection changes.
        private WorldEntityId[] recordedSelectionIds = Array.Empty<WorldEntityId>();
        private bool recordedBox;
        private int recordedGroupsVersion;
        private int recordedDoubleClicks;
        private int recordedConfirmations;
        private bool keyboardWasBlocked;
        private double keyboardScanned = double.NegativeInfinity;
        private Vector2? hoverPointer;
        private (string Name, Vector2 Position)? hoverElement;
        // Every C3Selected, enabled or not: its change and order versions
        // tell whether the selection changed since the last frame.
        private readonly EntityQuery selectionStates;
        private NativeReference<bool> selectionStateChanged;
        private uint selectionCheckVersion;
        private int selectionOrderVersion = -1;
        private readonly EntityQuery cursorNavigationMaps;
        private readonly EntityQuery cursorDiplomacy;
        private readonly C3ClientSession client;
        private readonly C3GroundProjection projection;
        internal readonly UnitControlView unitControl;
        private readonly C3Process process;
        internal readonly C3MatchNotices notices;
        private readonly C3ConstructionPlacementMode constructionPlacement;
        private readonly C3WallPlacementMode wallPlacement;
        // The palette's wall tool: the same line as builders lay, placed finished.
        private readonly C3WallPlacementMode cheatWallPlacement;
        private C3NationUnitId? cheatWall;
        // The palette's building tool: the build command's ghost and rules.
        internal readonly C3ConstructionPlacementMode cheatBuildingPlacement;
        private C3NationUnitId? cheatBuilding;
        private readonly C3FormationMovePreviewMode formationPreview;
        internal readonly C3RallyPointController rallyPoints;
        private readonly C3PatrolRoutes patrolRoutes;
        internal readonly C3RangeIndicatorController rangeIndicators;
        internal C3MoveOrderFeedback? feedback;
        internal C3CommandInteraction interaction;
        private C3CommandInteraction? leftPressOwner;
        private int formationSelectionVersion = -1;
        private readonly List<WorldEntityId> armedBuilders = new();
        private bool attackMoveBrush;
        // A selection change the rally markers have not seen yet: frames
        // without controlled slots skip them.
        private bool rallyStale = true;
        private readonly EntityQuery selectedCommandUnits;
        private readonly EntityQuery definitionCatalogs;
        private readonly EntityQuery selectedUnits;
        private readonly EntityQuery interiorUnits;
        private readonly EntityQuery selectedConstructionSites;
        // Predicted sites the renderer has not drawn yet.
        private readonly EntityQuery pendingSites;
        private readonly List<(Vector3 Position, IReadOnlyList<int2> Footprint)> pendingSiteOutlines = new();
        private readonly List<List<int2>> pendingFootprints = new();
        private int pendingSiteVersion = -1;
        private int pendingBindingVersion = -1;
        private readonly EntityQuery surfaceResources;
        private readonly EntityQuery selectedObjects;
        private readonly EntityQuery selectionView;
        private readonly EntityQuery selectionRequests;
        private static readonly ProfilerMarker FeedbackMarker = new("C3.Command.Feedback");
        private static readonly ProfilerMarker RallyPointsMarker = new("C3.Command.RallyPoints");
        private static readonly ProfilerMarker CursorMarker = new("C3.Command.Cursor");
        private readonly Camera? commandCamera;
        private Camera? CommandCamera => commandCamera != null ? commandCamera : Camera.main;
        private static readonly ProfilerMarker InputMarker = new("C3.Command.Input");

        private readonly struct ProductionRequest
        {
            private ProductionRequest(int amount, int repeatTargetCount)
            {
                Amount = amount;
                RepeatTargetCount = repeatTargetCount;
            }

            public int Amount { get; }
            public int RepeatTargetCount { get; }
            public bool IsRepeat => RepeatTargetCount > 0;

            public static ProductionRequest From(EventModifiers modifiers, bool noRepeatOnClick, bool repeatsOnLeftClick)
            {
                bool control = (modifiers & EventModifiers.Control) != 0;
                bool shift = (modifiers & EventModifiers.Shift) != 0;
                bool alt = (modifiers & EventModifiers.Alt) != 0;
                if (control && alt) return new ProductionRequest(100, 0);
                if (control && shift) return new ProductionRequest(0, 5);
                if (shift) return new ProductionRequest(5, 0);
                // Some never repeat on a left click (C3ObjectEconomyDefinition.NoRepeatOnClick).
                bool repeatOnClick = repeatsOnLeftClick && !noRepeatOnClick;
                return control != repeatOnClick
                    ? new ProductionRequest(0, 1) : new ProductionRequest(1, 0);
            }
        }

        private struct ProductionProducer
        {
            public WorldEntityId Id;
            public int Load;
            public bool HasQueuedProduct;
            public bool RepeatsProduct;
            // A research suspends its production: among equally loaded
            // producers an idle one goes first. The load decides otherwise, as
            // in the original.
            public bool Researching;
        }

        public C3FormationCommandController(
            C3Process process,
            Transform parent,
            string gameRoot,
            C3ClientSession client,
            C3GroundProjection projection,
            C3ObjectVisualResolver visualResolver,
            C3ObjectSeason objectSeason,
            UnitControlView unitControl,
            C3MatchNotices notices,
            Camera? commandCamera = null)
        {
            this.process = process;
            this.notices = notices;
            notices.Refused += DropSettling;
            this.commandCamera = commandCamera;
            if (parent == null)
            {
                throw new ArgumentNullException(nameof(parent));
            }

            this.client = client;
            selectedCommandUnits = client.World.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<C3SquadRuntime>(),
                ComponentType.ReadOnly<WorldEntityIdentity>(), ComponentType.ReadOnly<C3Owner>(),
                ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3LifeState>());
            EntityManager entities = client.World.EntityManager;
            definitionCatalogs = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            selectedUnits = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<C3Unit>(),
                ComponentType.ReadOnly<C3Owner>(),
                ComponentType.ReadOnly<C3NationUnitIndex>());
            interiorUnits = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Interior>());
            drawnObjects = entities.CreateEntityQuery(ComponentType.ReadOnly<C3EntitiesGraphicsBinding>(),
                ComponentType.ReadOnly<LocalTransform>());
            pendingSites = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3PredictedSite, LocalTransform, C3Navigation.C3NavigationObstacleCell>()
                .WithNone<C3EntitiesGraphicsBinding>()
                .Build(entities);
            selectedConstructionSites = entities.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<C3ConstructionSite>(),
                        ComponentType.ReadOnly<C3MapObject>(),
                        ComponentType.ReadOnly<C3Owner>(),
                        ComponentType.ReadOnly<C3Selectable>(),
                        ComponentType.ReadOnly<C3Selected>(),
                        ComponentType.ReadOnly<LocalTransform>()
                    },
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            surfaceResources = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3SurfaceResource>(),
                ComponentType.ReadOnly<C3MapObject>(),
                ComponentType.ReadOnly<C3Selectable>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<WorldEntityIdentity>());
            selectedObjects = entities.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<C3MapObject>(),
                        ComponentType.ReadOnly<C3Owner>(),
                        ComponentType.ReadOnly<C3Selectable>(),
                        ComponentType.ReadOnly<C3Selected>()
                    },
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            selectionView = entities.CreateEntityQuery(ComponentType.ReadOnly<C3SelectionView>());
            selectionRequests = entities.CreateEntityQuery(ComponentType.ReadWrite<C3SelectionRequest>());
            this.projection = projection;
            this.unitControl = unitControl;
            picker = new C3SelectionPicker(projection, interfacePlayerIndex: 0);
            cursors = new C3GameCursorSet(process, gameRoot);
            cursorObjects = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MapObject>(),
                ComponentType.ReadOnly<C3Selectable>(), ComponentType.ReadOnly<LocalTransform>());
            cursorPriority = CursorPriority;
            cursorNavigationMaps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            cursorDiplomacy = entities.CreateEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            cursorSelection = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<C3Owner>(), ComponentType.ReadOnly<C3LifeState>(),
                ComponentType.ReadOnly<C3NationUnitIndex>());
            recordedSelection = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<WorldEntityIdentity>());
            selectionStates = new EntityQueryBuilder(Allocator.Temp).WithAll<C3Selected>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState).Build(entities);
            selectionStateChanged = new NativeReference<bool>(Allocator.Persistent);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(
                this.client.World.EntityManager);
            C3MoveOrderFeedback activeFeedback = new(
                process,
                this.client.World,
                parent,
                gameRoot,
                visualResolver,
                this.client.Control);
            feedback = activeFeedback;
            this.client.Editing.PlacementReplied += OnObjectPlaced;
            this.client.Editing.PlacementChanged += OnPlacementChanged;
            constructionPlacement = new C3ConstructionPlacementMode(
                process.Settings,
                this.client,
                this.projection,
                activeFeedback,
                notices.ShowEconomyResult);
            constructionPlacement.IsFocused = () => Application.isFocused || process.InputFlow != null;
            wallPlacement = new C3WallPlacementMode(this.client, this.projection, activeFeedback, constructionPlacement);
            cheatWallPlacement = new C3WallPlacementMode(this.client, this.projection, activeFeedback);
            cheatBuildingPlacement = new C3ConstructionPlacementMode(process.Settings, this.client, this.projection, activeFeedback,
                notices.ShowEconomyResult);
            cheatBuildingPlacement.IsFocused = () => Application.isFocused || process.InputFlow != null;
            formationPreview = new C3FormationMovePreviewMode(
                process.Settings,
                this.client,
                this.projection,
                activeFeedback,
                catalogs.Formations);
            patrolRoutes = new C3PatrolRoutes(this.client, this.projection, cursors);
            rallyPoints = new C3RallyPointController(
                this.client,
                this.projection, activeFeedback);
            rangeIndicators = new C3RangeIndicatorController(process.Settings, this.client, this.projection, activeFeedback);
            editorTool = new C3EditorObjectTool(process, this.client, this.projection, unitControl, activeFeedback);
            this.unitControl.EditorOwnerRequested += editorTool.ChangeOwner;
            this.unitControl.EditorStartRequested += editorTool.JumpToStart;
            this.unitControl.EditorEditRequested += editorTool.Edit;
            this.unitControl.EditorMirrorRequested += editorTool.Mirror;
            this.unitControl.EditorPointer = () => editorTool.Pointer;
            this.unitControl.EditorSelection = () => editorTool.Selected;
            this.unitControl.EditorStartSelection = () => editorTool.SelectedStarts;
            brushes = new C3EditorBrushTool(this.client, this.projection, unitControl, activeFeedback);
            this.unitControl.SetActions(this);
        }

        public void Update(bool processInput = true)
        {
            client.World.GetExistingSystemManaged<C3DepositTerrainSystem>()?.SetPreviewSource(feedback);
            ShowPingMarkers();
            if (client.Editing.ShowLandmass && client.Editing.Available) (landmass ??= new C3LandmassOverlay()).Draw(client.World);
            else landmass?.Hide();
            SettleFormedSquads();
            bool selectionChanged = SelectionChanged();
            rallyStale |= selectionChanged;
            if (selectionChanged) cursorPick.Invalidate();
            rangeIndicators.Update(selectionChanged);
            patrolRoutes.Update();
            // A focused text field takes the keys, not the editor selection's outlines.
            if (!processInput || unitControl.IsKeyboardInputBlocked) editorTool.ShowSelection();
            if (client.ControlledSlots.IsEmpty)
            {
                Cancel();
                if (client.Followed is { } followed) ShowFollowed(followed);
                else
                {
                    if (followedShown) HideFollowed();
                    rallyPoints.Update(rallyStale);
                    rallyStale = false;
                }
                // A followed order's arrow and site ghosts expire as a live
                // one's do, also once following stops.
                feedback?.Update();
                UpdateSettling();
                UpdateCursor();
                ReportPlayerView(selectionChanged);
                if (processInput && !unitControl.IsKeyboardInputBlocked) ProcessInput();
                return;
            }
            // One selection snapshot for cursor picking and command confirmation this frame.
            cursorSelectionCached = false;
            cursorMaterialFlags.Clear();
            if (formationSelectionVersion >= 0 && formationSelectionVersion != SelectionVersion())
                Cancel();
            if (selectionChanged) CancelBuildWithoutBuilders();
            using (FeedbackMarker.Auto())
            {
                feedback?.Update();
                UpdateSettling();
                ShowPendingSites();
            }
            using (RallyPointsMarker.Auto()) rallyPoints.Update(rallyStale);
            rallyStale = false;
            using (CursorMarker.Auto()) UpdateCursor();
            ReportPlayerView(selectionChanged);
            // Photo mode keeps the keys, not the mouse: a cheat placement still lands.
            if (processInput && unitControl.PhotoMode && !unitControl.IsTypingBlocked && ProcessObjectPlacement()) return;
            if (!processInput || unitControl.IsKeyboardInputBlocked)
            {
                // A chat or menu can hide a gesture's mouse release.
                leftPressOwner = null;
                if (constructionPlacement.IsPlanning) constructionPlacement.ClearPlan();
                cheatBuildingPlacement.ClearPlan();
                bridgeFrom = null;
                if (objectRowDragging)
                {
                    objectRowDragging = false;
                    dragPath.Clear();
                    dragQueue.Clear();
                    objectRowGhosts.Clear();
                    feedback?.HideWallPreview();
                }
                return;
            }
            using (InputMarker.Auto()) ProcessInput();
        }

        private void OnPlacementChanged()
        {
            cheatWallPlacement.Cancel();
            cheatWall = null;
            cheatBuildingPlacement.Cancel();
            cheatBuilding = null;
            placementPending = false;
            dragPath.Clear();
            dragQueue.Clear();
            dragInFlight = null;
            objectRowDragging = false;
            bridgeFrom = null;
            finishPlacementAfterDrag = false;
            objectRowGhosts.Clear();
            feedback?.HideWallPreview();
            terrainGhost?.Hide();
            Reveal();
            if (client.Editing.PlacementDefinition.HasValue) CancelInteraction();
            unitControl.HasPlacementTool = client.Editing.PlacementDefinition.HasValue;
            if (!unitControl.HasPlacementTool)
            {
                unitControl.SetSelectedCommand(string.Empty);
                feedback?.HideConstructionPreview();
            }
        }

        internal void OnObjectPlaced(C3ObjectPlacementReply reply)
        {
            placementPending = false;
            // The server takes one request a tick and refuses a second whole;
            // a refused drag batch goes out again.
            if (reply.Result == C3ObjectPlacementResult.Forbidden && dragInFlight != null)
            {
                dragQueue.InsertRange(0, dragInFlight);
                // A drag under way ghosts the queue's tail only: show it all again.
                objectRowGhosts.Clear();
            }
            dragInFlight = null;
            // A drag keeps trying along the cursor's path; overlaps there are expected.
            if (reply.Result is not (C3ObjectPlacementResult.Placed or C3ObjectPlacementResult.Forbidden))
                feedback?.DropSettling();
            if (reply.Result != C3ObjectPlacementResult.Placed && !dragPlacement)
                unitControl.Notify(unitControl.Text.Key("ui.cheats.blocked", "Cannot place this object here."), C3NotificationKind.Error);
            if (reply.Result != C3ObjectPlacementResult.Forbidden && finishPlacementAfterDrag && dragQueue.Count == 0)
                client.Editing.CancelPlacement();
        }

        internal readonly C3EditorObjectTool editorTool;
        private C3LandmassOverlay? landmass;
        internal C3LandmassOverlay? Landmass => landmass;
        internal readonly C3EditorBrushTool brushes;
        private (C3NationUnitId Definition, ContentKey Content)? placementPreview;
        internal bool placementPending;
        private bool dragPlacement;
        // A Shift-drag previews its whole path before the release sends it.
        private readonly C3DragPath dragPath = new();
        private readonly List<float2> dragQueue = new();
        internal readonly List<C3WallGhostPiece> objectRowGhosts = new();
        private bool objectRowDragging;
        // A Shift row's press point, and how many queued spots at the
        // queue's end are its line's.
        private float2? objectLine;
        private int objectLineCount;
        private readonly List<float2> rowSpots = new();
        private int settleGeneration;
        private int settleBindingVersion = -1;
        private readonly HashSet<Entity> drawnBefore = new();
        // Newly drawn objects by 0.1-unit cell: a ghost goes once one stands
        // within 0.1 of its spot.
        private readonly Dictionary<long, List<float2>> arrivals = new();
        private EntityQuery drawnObjects;
        private bool finishPlacementAfterDrag;
        internal float2[]? dragInFlight;
        // Bodies exactly a diameter apart count as touching.
        private const float DragClearance = 0.1f;

        private bool ProcessObjectPlacement()
        {
            if (client.Editing.PlacementDefinition is not { } definition) return false;
            var mouse = Mouse.current;
            var keyboard = Keyboard.current;
            if (client.Editing.PlacementScenery is { } scenery)
            {
                ProcessSceneryPlacement(scenery, mouse, keyboard);
                return true;
            }
            if (client.Editing.PlacementPattern is { } pattern)
            {
                ProcessPatternPlacement(pattern, mouse, keyboard);
                return true;
            }
            var catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
            if (definition.Equals(C3ObjectPalette.Balloon(catalogs)))
            {
                ProcessBalloonPlacement(definition, catalogs, mouse);
                return true;
            }
            // The wall tool owns right click: it drops corners.
            if (catalogs.Construction.TryGetDefinition(definition, out var wall) && wall.Wall != null)
            {
                if (!cheatWall.Equals(definition))
                {
                    cheatWallPlacement.Begin(wall, client.PrimarySlot, cells => client.Editing.PlaceWall(definition, cells));
                    cheatWall = definition;
                }
                if (mouse == null || CommandCamera is not { } wallCamera) return true;
                if (!client.Editing.Available || !cheatWallPlacement.Process(mouse, wallCamera, unitControl,
                        keepPlacing: true))
                    client.Editing.CancelPlacement();
                return true;
            }
            // A mine needs a deposit, which the build tool would demand; it keeps the free ghost below.
            if (catalogs.Construction.TryGetDefinition(definition, out var ground) &&
                ground.PlacementKind == C3ConstructionPlacementKind.Ground)
            {
                if (!cheatBuilding.Equals(definition))
                {
                    cheatBuildingPlacement.Begin(ground, positions =>
                    {
                        dragQueue.AddRange(positions);
                        FlushDrag(definition, drag: positions.Length > 1);
                        return true;
                    });
                    cheatBuilding = definition;
                }
                if (mouse == null || CommandCamera is not { } buildingCamera) return true;
                if (!client.Editing.Available)
                {
                    client.Editing.CancelPlacement();
                    return true;
                }
                // Shift+wheel turns it by a quarter turn (C3BuildingTurn).
                if (keyboard?.shiftKey.isPressed == true && C3EditorObjectTool.Turn(mouse, buildingCamera) is float quarter)
                    client.Editing.RotatePlacement(90f * Mathf.Sign(quarter));
                cheatBuildingPlacement.Quarters = C3BuildingTurn.Nearest(client.Editing.PlacementFacing);
                if (!finishPlacementAfterDrag && !cheatBuildingPlacement.Process(mouse, buildingCamera, unitControl,
                        keepPlacing: true))
                {
                    if (placementPending || dragQueue.Count > 0) finishPlacementAfterDrag = true;
                    else client.Editing.CancelPlacement();
                }
                else if (!cheatBuildingPlacement.IsPlanning && cheatBuildingPlacement.Ground is { } at)
                    ShowMirror(new Vector3(at.x, 0f, at.y), cheatBuildingPlacement.Quarters * 90f, client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>()?
                        .RequestPlacementPreview(ground), unit: false, ownPose: false, turns: false);
                FlushDrag(definition);
                return true;
            }
            if (!client.Editing.Available || mouse?.rightButton.wasPressedThisFrame == true)
            {
                client.Editing.CancelPlacement();
                feedback?.HideConstructionPreview();
                return true;
            }
            if (mouse == null || CommandCamera is not { } camera) return true;
            bool projected = projection.TryProject(camera, mouse.position.ReadValue(), out Vector3 point);
            // Finish an already-started gesture even when the release is over UI
            // or outside the terrain, using the last projected row.
            if (objectRowDragging)
            {
                if (mouse.leftButton.isPressed && keyboard?.shiftKey.isPressed == true &&
                    !unitControl.IsWorldInputBlocked(mouse.position.ReadValue()) &&
                    catalogs.NationUnits.TryGet(definition, out var rowUnit) && !rowUnit.Definition.Building &&
                    C3EditorObjectTool.Turn(mouse, camera) is float rowTurn)
                {
                    client.Editing.RotatePlacement(rowTurn);
                    objectRowGhosts.Clear();
                }
                // The release sends the row last shown: the release point adds no spot.
                if (projected && mouse.leftButton.isPressed) ExtendObjectRow(definition, catalogs, new float2(point.x, point.z));
                ShowObjectRow(definition, catalogs);
                if (mouse.leftButton.isPressed) return true;
                feedback?.Settle(objectRowGhosts);
                objectRowDragging = false;
                objectRowGhosts.Clear();
                feedback?.HideWallPreview();
                if (dragQueue.Count == 0 && !placementPending)
                    unitControl.Notify(unitControl.Text.Key("ui.cheats.blocked", "Cannot place this object here."), C3NotificationKind.Error);
                FlushDrag(definition, drag: dragQueue.Count > 1);
                return true;
            }
            FlushDrag(definition);
            if (finishPlacementAfterDrag || !client.Editing.PlacementDefinition.HasValue) return true;
            if (unitControl.IsWorldInputBlocked(mouse.position.ReadValue()) || !projected) return true;
            var graphics = client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            if (catalogs.Construction.TryGetDefinition(definition, out var building))
            {
                float2 snapped = C3Navigation.C3ConstructionPlacement.SnapGround(new float2(point.x, point.z));
                point = new Vector3(snapped.x, projection.Height(snapped.x, snapped.y), snapped.y);
                // Shift+wheel turns a mine by a quarter turn; its deposit stays.
                if (keyboard?.shiftKey.isPressed == true && C3EditorObjectTool.Turn(mouse, camera) is float quarter)
                    client.Editing.RotatePlacement(90f * Mathf.Sign(quarter));
                float facing = catalogs.NationUnits.TryGet(definition, out var placed) ? PlacementFacing(catalogs, placed) : 0f;
                feedback?.ShowConstructionPreview(building, point, true, graphics?.RequestPlacementPreview(building, point), facing);
                ShowMirror(point, facing, graphics?.RequestPlacementPreview(building, point), unit: false, ownPose: false, turns: false);
            }
            else if (catalogs.NationUnits.TryGet(definition, out var gameplay))
            {
                // Shift+wheel turns the unit; Shift-drag lays a row. A tilted wheel or
                // trackpad may scroll sideways.
                if (!gameplay.Definition.Building && keyboard?.shiftKey.isPressed == true &&
                    C3EditorObjectTool.Turn(mouse, camera) is float turn)
                    client.Editing.RotatePlacement(turn);
                bool ship = gameplay.Definition.Medium == C3ObjectMedium.Water;
                if (ship) point.y = client.Editing.ShipHeight(new float2(point.x, point.z));
                var kind = gameplay.Definition.Building ? WorldObjectKind.Building : WorldObjectKind.Unit;
                feedback?.ShowObjectPreview(definition.ObjectSid.ToString(), point,
                    graphics?.RequestPlacementPreview(PreviewContent(definition), kind, point),
                    PlacementFacing(catalogs, gameplay));
                // A placement's mirror images keep its facing (C3WorldEditingClient.Place).
                ShowMirror(point, PlacementFacing(catalogs, gameplay), graphics?.RequestPlacementPreview(PreviewContent(definition), kind),
                    unit: kind == WorldObjectKind.Unit, ownPose: true, turns: false, ship: ship);
                if (feedback != null) rangeIndicators.ShowPlacement(definition, point);
            }
            if (mouse.leftButton.wasPressedThisFrame)
            {
                // A press lays a row along the drag, or with Shift a line from
                // the press point; the release sends it.
                var at = new float2(point.x, point.z);
                objectRowDragging = true;
                objectLine = keyboard?.shiftKey.isPressed == true ? at : null;
                objectLineCount = 0;
                dragPath.Begin(at);
                ExtendObjectRow(definition, catalogs, at, press: true);
                ShowObjectRow(definition, catalogs);
            }
            return true;
        }

        private void ProcessBalloonPlacement(C3NationUnitId definition, C3WorldCatalogs catalogs, Mouse? mouse)
        {
            if (!client.Editing.Available || mouse?.rightButton.wasPressedThisFrame == true)
            {
                client.Editing.CancelPlacement();
                feedback?.HideConstructionPreview();
                return;
            }
            if (mouse == null || CommandCamera is not { } camera) return;
            Vector2 screen = mouse.position.ReadValue();
            if (unitControl.IsWorldInputBlocked(screen) || !projection.TryProject(camera, screen, out Vector3 point))
            {
                feedback?.HideConstructionPreview();
                return;
            }
            if (client.World.GetExistingSystemManaged<C3ReplicaBalloonSystem>() is { } balloons &&
                client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>() is { } graphics)
            {
                var content = new ContentKey(catalogs.Rules.Balloon.Content);
                var template = graphics.RequestPlacementPreview(content, WorldObjectKind.Miscellaneous, point);
                point.y = balloons.PlacementHeight(new float2(point.x, point.z));
                feedback?.ShowObjectPreview(definition.ObjectSid.ToString(), point, template, client.Editing.PlacementFacing,
                    balloons.PlacementCanopy());
            }
            if (mouse.leftButton.wasPressedThisFrame)
                client.Editing.PlaceBalloon(definition, new float2(point.x, point.z), client.Editing.PlacementFacing);
        }

        // A line's spots are laid anew from its press point; a path only
        // grows.
        private void ExtendObjectRow(C3NationUnitId definition, C3WorldCatalogs catalogs, float2 cursor, bool press = false)
        {
            float step = catalogs.Construction.TryGetDefinition(definition, out var mine) ? FootprintSpan(mine)
                : catalogs.NationUnits.TryGet(definition, out var unit) && unit.Definition.UnitCollision is { } body
                    ? 2f * body.Radius + DragClearance : 1f;
            rowSpots.Clear();
            if (objectLine is { } from)
            {
                dragQueue.RemoveRange(dragQueue.Count - objectLineCount, objectLineCount);
                C3DragPath.Line(from, cursor, step, rowSpots, C3ObjectPlacement.MaximumPositions - dragQueue.Count);
                objectRowGhosts.Clear();
            }
            else if (press) rowSpots.Add(cursor);
            else dragPath.Extend(cursor, step, rowSpots, C3ObjectPlacement.MaximumPositions - dragQueue.Count);
            int before = dragQueue.Count;
            QueueStandable(definition, catalogs);
            if (objectLine != null) objectLineCount = dragQueue.Count - before;
        }

        // Scenery from the palette: its ghost under the pointer, Shift+wheel
        // turns it, a click places it (and its mirror images) and keeps the tool.
        private void ProcessSceneryPlacement(string scenery, Mouse? mouse, Keyboard? keyboard)
        {
            if (!client.Editing.Available || mouse?.rightButton.wasPressedThisFrame == true)
            {
                client.Editing.CancelPlacement();
                feedback?.HideConstructionPreview();
                return;
            }
            if (mouse == null || CommandCamera is not { } camera) return;
            Vector2 screen = mouse.position.ReadValue();
            if (unitControl.IsWorldInputBlocked(screen) || !projection.TryProject(camera, screen, out Vector3 point)) return;
            C3BridgeRules bridge = C3WorldCatalogAccess.Get(client.World.EntityManager).Rules.Bridge;
            if (bridge.IsPiece(scenery))
            {
                ProcessBridgePlacement(bridge, new float2(point.x, point.z), mouse);
                return;
            }
            // Shift+wheel turns it; Ctrl+wheel takes another of its variants.
            if (keyboard?.shiftKey.isPressed == true && C3EditorObjectTool.Turn(mouse, camera) is float turn)
                client.Editing.RotatePlacement(turn);
            else if (keyboard != null && C3Runtime.C3ControlKey.EditChordHeld(keyboard, process.Hotkeys.MacOS) && C3EditorObjectTool.Turn(mouse, camera) is float step)
                client.Editing.CycleScenery(step > 0f ? 1 : -1);
            var content = new ContentKey("c3.object:env/" + scenery);
            C3ReplicaRenderTemplate? template = client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>()?
                .RequestPlacementPreview(content, WorldObjectKind.Environment, point);
            (float2 aligned, float yaw) = client.Editing.SceneryPose(scenery, new float2(point.x, point.z), client.Editing.PlacementFacing);
            point = new Vector3(aligned.x, client.Editing.StandHeight(scenery, aligned), aligned.y);
            // A click takes another variant at another turn: while the placed
            // one's ghost waits for its object under a still pointer, the next
            // one's ghost would stand over it in another pose.
            if (feedback?.IsSettling == true && sceneryClickedAt == screen)
            {
                feedback.HideConstructionPreview();
                if (feedback.ShownPieces == mirrorGhosts) feedback.HideWallPreview();
            }
            else
            {
                sceneryClickedAt = null;
                feedback?.ShowObjectPreview(scenery, point, template, yaw);
                ShowMirror(point, yaw, template, unit: false, ownPose: true, turns: true, scenery: scenery);
            }
            if (!mouse.leftButton.wasPressedThisFrame) return;
            if (!client.Editing.PlaceScenery(scenery, new float2(point.x, point.z), yaw)) return;
            settledScenery.Clear();
            settledScenery.Add(new C3WallGhostPiece(template, point, true, yaw, ownPose: true, content: content));
            if (client.Editing.Mirror != C3MirrorMode.Off) settledScenery.AddRange(mirrorGhosts);
            feedback?.Settle(settledScenery);
            sceneryClickedAt = screen;
            client.Editing.NextScenery();
        }

        private readonly List<C3WallGhostPiece> settledScenery = new();
        private Vector2? sceneryClickedAt;

        // A bridge from the palette: a press sets one end, the release the
        // other, its pieces ghosted between as they will lie (C3Bridge.Layout).
        private void ProcessBridgePlacement(C3BridgeRules bridge, float2 at, Mouse mouse)
        {
            if (mouse.leftButton.wasPressedThisFrame) (bridgeFrom, bridgeSeed) = (at, System.Environment.TickCount);
            var pieces = C3Bridge.Layout(bridge, bridgeFrom ?? at, at, new System.Random(bridgeSeed));
            var graphics = client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            bridgeGhosts.Clear();
            foreach ((string sid, float2 position, float yaw) in bridgeFrom == null ? pieces.GetRange(0, 1) : pieces)
            {
                var content = new ContentKey(bridge.ContentKey(sid));
                bridgeGhosts.Add(new C3WallGhostPiece(graphics?.RequestPlacementPreview(content, WorldObjectKind.Building),
                    new Vector3(position.x, bridge.Height, position.y), true, yaw, ownPose: true, content: content));
            }
            feedback?.HideConstructionPreview();
            feedback?.ShowWallPreview(bridgeGhosts);
            if (bridgeFrom == null || !mouse.leftButton.wasReleasedThisFrame) return;
            bridgeFrom = null;
            client.Editing.PlaceBridge(pieces);
        }

        private float2? bridgeFrom;
        private int bridgeSeed;
        private readonly List<C3WallGhostPiece> bridgeGhosts = new();

        // A pattern from the Landscape templates window: its objects' ghosts
        // and the ground it sets (C3PatternTerrainGhost) under the pointer; Shift+wheel turns
        // it, a quarter at a time with its terrain. A click places it and keeps the tool.
        private void ProcessPatternPlacement(string pattern, Mouse? mouse, Keyboard? keyboard)
        {
            if (!client.Editing.Available || mouse?.rightButton.wasPressedThisFrame == true)
            {
                client.Editing.CancelPlacement();
                return;
            }
            if (mouse == null || CommandCamera is not { } camera) return;
            Vector2 screen = mouse.position.ReadValue();
            if (unitControl.IsWorldInputBlocked(screen) || !projection.TryProject(camera, screen, out Vector3 point)) return;
            if (keyboard?.shiftKey.isPressed == true && C3EditorObjectTool.Turn(mouse, camera) is float turn)
                client.Editing.RotatePlacement(client.Editing.PatternTerrain ? 90f * Mathf.Sign(turn) : turn);
            var at = new float2(point.x, point.z);
            var graphics = client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            patternGhosts.Clear();
            patternDeposits.Clear();
            C3Scenery scenery = C3WorldCatalogAccess.Get(client.World.EntityManager).Construction.Scenery;
            foreach (C3EditedObject item in client.Editing.PatternObjects(pattern, at))
            {
                var content = new ContentKey("c3.object:env/" + item.Sid);
                // A deposit's ghost cuts no hole in the ground (C3DepositTerrainSystem), which would
                // open onto nothing behind its see-through pit: its pit draws over the ground, and the
                // ground ghost leaves its cutout open (C3PatternTerrainGhost).
                bool deposit = scenery.DepositKind(item.Sid) != 0;
                if (deposit) patternDeposits.Add((item.Sid, new Unity.Mathematics.RigidTransform(quaternion.RotateY(math.radians(item.Yaw)),
                    new float3(item.Position.x, 0f, item.Position.y))));
                patternGhosts.Add(new C3WallGhostPiece(graphics?.RequestPlacementPreview(content, WorldObjectKind.Environment,
                        new Vector3(item.Position.x, 0f, item.Position.y)),
                    new Vector3(item.Position.x, client.Editing.StandHeight(item.Sid, item.Position), item.Position.y), true, item.Yaw,
                    ownPose: true, content: deposit ? null : content, through: deposit));
            }
            feedback?.ShowWallPreview(patternGhosts);
            if (client.Editing.PatternKey(pattern, at) is { } key &&
                client.World.GetExistingSystemManaged<C3DepositTerrainSystem>() is { } deposits)
                (terrainGhost ??= new C3PatternTerrainGhost()).Show(camera, (key, client.Editing.Map?.Revision ?? 0),
                    () => client.Editing.PatternTerrainPreview(pattern, at), deposits.Terrain,
                    () => patternDeposits.ConvertAll(each => deposits.Cutout(each.Model, each.Pose)),
                    () => client.Editing.PatternLake(pattern, at), deposits.Water);
            else terrainGhost?.Hide();
            // What the template would take goes from view while its ghost shows, and comes back when it moves on.
            int build = client.Editing.PatternKey(pattern, at) != null && terrainGhost != null ? terrainGhost.Builds : -1;
            if (build != concealedBuild)
            {
                Reveal();
                concealedBuild = build;
                if (build >= 0) Conceal(client.Editing.PatternClears(pattern, at, terrainGhost!.Flooded));
            }
            if (!mouse.leftButton.wasPressedThisFrame) return;
            if (!client.Editing.PlacePattern(pattern, at)) return;
            feedback?.Settle(patternGhosts);
            client.Editing.NextPattern();
        }

        internal readonly List<C3WallGhostPiece> patternGhosts = new();
        private readonly List<(string Model, Unity.Mathematics.RigidTransform Pose)> patternDeposits = new();
        internal C3PatternTerrainGhost? terrainGhost;
        // The drawn parts of the scenery the shown template would take, hidden
        // (C3WorldEditingServer.PatternClears), and the ghost build they follow.
        internal readonly List<Entity> concealed = new();
        private int concealedBuild = -1;

        private void Conceal(ulong[] ids)
        {
            EntityManager entities = client.World.EntityManager;
            var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (replication == null) return;
            foreach (ulong id in ids)
            {
                if (!replication.TryGetReplicaEntity(id, out Entity entity) || !entities.HasBuffer<LinkedEntityGroup>(entity)) continue;
                DynamicBuffer<LinkedEntityGroup> parts = entities.GetBuffer<LinkedEntityGroup>(entity, true);
                for (int index = 0; index < parts.Length; index++)
                    if (entities.HasComponent<C3RenderPart>(parts[index].Value) &&
                        !entities.HasComponent<Unity.Rendering.DisableRendering>(parts[index].Value))
                        concealed.Add(parts[index].Value);
            }
            foreach (Entity part in concealed) entities.AddComponent<Unity.Rendering.DisableRendering>(part);
        }

        private void Reveal()
        {
            concealedBuild = -1;
            if (concealed.Count == 0 || client.World is not { IsCreated: true } world) return;
            foreach (Entity part in concealed)
                if (world.EntityManager.Exists(part)) world.EntityManager.RemoveComponent<Unity.Rendering.DisableRendering>(part);
            concealed.Clear();
        }

        // The mirror's images of the ghost under the pointer
        // (C3WorldEditingClient.Mirror); turns: whether they mirror the yaw too.
        internal void ShowMirror(Vector3 point, float yaw, C3ReplicaRenderTemplate? template, bool unit, bool ownPose, bool turns,
            string? scenery = null, bool ship = false)
        {
            mirrorGhosts.Clear();
            if (client.Editing.Mirror != C3MirrorMode.Off)
                foreach ((float2 at, float turned) in client.Editing.Mirrored(new float2(point.x, point.z), yaw))
                    if (!at.Equals(new float2(point.x, point.z)))
                    {
                        (float2 placed, float facing) = scenery == null ? (at, turned) : client.Editing.SceneryPose(scenery, at, turned);
                        float height = ship ? client.Editing.ShipHeight(placed) : scenery == null
                            ? projection.Height(placed.x, placed.y) : client.Editing.StandHeight(scenery, placed);
                        mirrorGhosts.Add(new C3WallGhostPiece(template, new Vector3(placed.x, height, placed.y),
                            true, turns ? facing : yaw, unit, ownPose,
                            scenery == null ? null : new ContentKey("c3.object:env/" + scenery)));
                    }
            if (mirrorGhosts.Count != 0) feedback?.ShowWallPreview(mirrorGhosts);
            else if (feedback?.ShownPieces == mirrorGhosts) feedback.HideWallPreview();
        }

        private readonly List<C3WallGhostPiece> mirrorGhosts = new();

        private ContentKey PreviewContent(C3NationUnitId definition)
        {
            if (placementPreview is not { } cached || !cached.Definition.Equals(definition))
                placementPreview = (definition, new ContentKey($"c3.object:{definition}"));
            return placementPreview.Value.Content;
        }

        // Ghosts the row's queued positions.
        private void ShowObjectRow(C3NationUnitId definition, C3WorldCatalogs catalogs)
        {
            if (!catalogs.NationUnits.TryGet(definition, out var gameplay)) return;
            C3ReplicaRenderTemplate? template = PlacementTemplate(definition, catalogs, gameplay, out bool site);
            // A path only grows during a drag.
            if (objectRowGhosts.Count > dragQueue.Count ||
                (objectRowGhosts.Count > 0 && !ReferenceEquals(objectRowGhosts[0].Template, template)))
                objectRowGhosts.Clear();
            if (objectRowGhosts.Count < dragQueue.Count)
            {
                float facing = PlacementFacing(catalogs, gameplay);
                for (int index = objectRowGhosts.Count; index < dragQueue.Count; index++)
                {
                    float2 at = dragQueue[index];
                    float2 position = gameplay.Definition.Building ? C3ConstructionPlacement.SnapGround(at) : at;
                    float height = gameplay.Definition.Medium == C3ObjectMedium.Water
                        ? client.Editing.ShipHeight(position) : projection.Height(position.x, position.y);
                    objectRowGhosts.Add(new C3WallGhostPiece(template, new Vector3(position.x, height, position.y),
                        true, facing, unit: !gameplay.Definition.Building, ownPose: !site, content: PreviewContent(definition)));
                }
            }
            feedback?.HideConstructionPreview();
            feedback?.ShowWallPreview(objectRowGhosts);
        }

        // A mine's ghosts are the ones its single preview shows.
        private C3ReplicaRenderTemplate? PlacementTemplate(C3NationUnitId definition, C3WorldCatalogs catalogs,
            C3NationUnit gameplay, out bool site)
        {
            var graphics = client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            site = catalogs.Construction.TryGetDefinition(definition, out var building);
            return site
                ? graphics?.RequestPlacementPreview(building!)
                : graphics?.RequestPlacementPreview(PreviewContent(definition),
                    gameplay.Definition.Building ? WorldObjectKind.Building : WorldObjectKind.Unit);
        }

        // A ghost left by a click goes once a newly drawn object stands on its spot.
        // A followed replay player's armed command, placement ghosts, formation
        // drag, new orders' feedback and notices, and their rally markers.
        private bool followedShown;
        // The track followed and how many of its entries were seen: a seek
        // or another player brings a new one, whose restored entries are old.
        private C3RecordedPlayerView? followedTrack;
        private (int Commands, int Notices, int Inputs) followedSeen;
        private IReadOnlyList<C3PlayerGhost>? followedGhosts;
        private readonly List<C3WallGhostPiece> followedPieces = new();
        private (C3ConstructionDefinition Definition, C3PlayerGhost Ghost)? followedPreview;
        private bool followedLoading;

        private void ShowFollowed(C3RecordedPlayerView track)
        {
            EntityManager entities = client.World.EntityManager;
            followedShown = true;
            if (!ReferenceEquals(track, followedTrack))
            {
                followedTrack = track;
                followedSeen = (track.CommandsAdded, track.NoticesAdded, track.InputsAdded);
                followedGhosts = null;
            }
            // The kept entries that came after the ones seen.
            static int FirstNew<T>(IReadOnlyList<T> kept, int added, int seen) => Math.Max(0, kept.Count - (added - seen));
            var seen = followedSeen;
            followedSeen = (track.CommandsAdded, track.NoticesAdded, track.InputsAdded);
            unitControl.ShowFollowedCommand(track.ArmedCommand);
            C3SelectionUiSystem? followedUi = client.World.GetExistingSystemManaged<C3SelectionUiSystem>();
            followedUi?.FollowMarket(track.Market);
            if (track.FormationChoice is { } choice) followedUi?.FollowFormationChoice(choice);
            followedUi?.FollowPlans(track.Plans, client.FollowedSlot);
            if (feedback == null) return;
            if (!ReferenceEquals(track.Ghosts, followedGhosts) || followedLoading) FollowGhosts(track.Ghosts);
            if (followedPreview is { } preview)
                feedback.ShowConstructionPreview(preview.Definition, preview.Ghost.Position,
                    (preview.Ghost.Flags & C3PlayerGhostFlags.Valid) != 0, Graphics()?.RequestPlacementPreview(preview.Definition, preview.Ghost.Position),
                    preview.Ghost.Facing);
            else feedback.HideConstructionPreview();
            if (track.Formation is { } formation)
                feedback.ShowFormation(formation.Center, formation.Columns, formation.Rows, formation.Occupied,
                    formation.Direction, formation.Cell.x, formation.Cell.y);
            else feedback.HideFormation();
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            for (int index = FirstNew(track.Commands, track.CommandsAdded, seen.Commands); index < track.Commands.Count; index++)
            {
                C3RecordedPlayerCommand command = track.Commands[index].Command;
                C3PlayerOrderIntent intent;
                try { intent = command.Decode(catalogs); }
                catch (C3WireFormatException) { continue; }
                if (intent is C3PlayerOrderIntent<C3MoveFormationCommand> { Command: var move })
                {
                    unitControl.NotifyMoveOrdered();
                    if (!move.AttackMove && !move.Patrol && !move.AttackPoint)
                        feedback.ShowDestination(new Vector3(move.TargetPosition.x,
                            projection.Height(move.TargetPosition.x, move.TargetPosition.y), move.TargetPosition.y));
                }
                // Sending builders on to a site they have not finished places
                // nothing and sounds nothing, as their right click did not.
                else if (intent is C3PlayerOrderIntent<C3ConstructBuildingCommand> { Command: var construct } &&
                         construct.Target.Kind != C3ConstructionTargetKind.ExistingBuilding &&
                         catalogs.Construction.TryGetDefinition(construct.Definition, out C3ConstructionDefinition? building))
                {
                    unitControl.NotifyConstructionPlaced();
                    // The sites a click leaves, until their buildings show up.
                    C3ReplicaRenderTemplate? template = Graphics()?.RequestPlacementPreview(building);
                    IReadOnlyList<float2> sites = construct.Target.Kind == C3ConstructionTargetKind.Ground
                        ? new[] { construct.Target.GroundPosition } : construct.Target.Sites;
                    List<C3WallGhostPiece> settled = new();
                    foreach (float2 site in sites)
                        settled.Add(new C3WallGhostPiece(template, new Vector3(site.x, projection.Height(site.x, site.y), site.y), true));
                    feedback.Settle(settled);
                }
            }
            // Their clicks on the panel's buttons.
            for (int index = FirstNew(track.Inputs, track.InputsAdded, seen.Inputs); index < track.Inputs.Count; index++)
            {
                C3RecordedPlayerInput input = track.Inputs[index].Input;
                if (input.Kind == C3PlayerInputKind.Press && input.Input.Code is 0 or 1 &&
                    input.UiHover is C3PlayerUiHover.Command) unitControl.Session?.Ui.Sounds.Click();
            }
            C3ClientReplicationReceiveSystem? receiver = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            for (int index = FirstNew(track.Notices, track.NoticesAdded, seen.Notices); index < track.Notices.Count; index++)
                receiver?.ReceiveRecorded(track.Notices[index].Notice);
            rallyPoints.Update(rallyStale);
            rallyStale = false;
        }

        // Ghosts resolve to their models once per change, again while one loads.
        private void FollowGhosts(IReadOnlyList<C3PlayerGhost> ghosts)
        {
            followedGhosts = ghosts;
            followedLoading = false;
            followedPreview = null;
            followedPieces.Clear();
            if (client.Bootstrap is not C3ReplicaBootstrap bootstrap) return;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
            for (int index = 0; index < ghosts.Count; index++)
            {
                C3PlayerGhost ghost = ghosts[index];
                if (ghost.Content == 0 || ghost.Content > bootstrap.Catalog.ContentCount) continue;
                ContentKey key = bootstrap.Catalog.Content(new ContentId(ghost.Content));
                if ((ghost.Flags & C3PlayerGhostFlags.Preview) != 0)
                {
                    foreach (C3ConstructionDefinition definition in catalogs.Construction.Definitions)
                        if (definition.ContentKey.Equals(key)) followedPreview = (definition, ghost);
                    continue;
                }
                bool unit = (ghost.Flags & C3PlayerGhostFlags.Unit) != 0;
                C3ReplicaRenderTemplate? template = Graphics()?.RequestPlacementPreview(key,
                    unit ? WorldObjectKind.Unit : WorldObjectKind.Building);
                followedLoading |= template == null;
                followedPieces.Add(new C3WallGhostPiece(template, ghost.Position, (ghost.Flags & C3PlayerGhostFlags.Valid) != 0,
                    ghost.Facing, unit, (ghost.Flags & C3PlayerGhostFlags.OwnPose) != 0));
            }
            if (followedPieces.Count > 0) feedback!.ShowWallPreview(followedPieces);
            else feedback!.HideWallPreview();
        }

        private void HideFollowed()
        {
            followedShown = false;
            followedTrack = null;
            unitControl.ShowFollowedCommand(string.Empty);
            client.World.GetExistingSystemManaged<C3SelectionUiSystem>()?.FollowMarket(null);
            client.World.GetExistingSystemManaged<C3SelectionUiSystem>()?.FollowPlans(null, default);
            feedback?.HideConstructionPreview();
            feedback?.HideWallPreview();
            feedback?.HideFormation();
            feedback?.DropSettling();
        }

        private C3ReplicaEntitiesGraphicsSystem? Graphics() =>
            client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();

        private void UpdateSettling()
        {
            if (feedback == null || !feedback.IsSettling) return;
            EntityManager entities = client.World.EntityManager;
            if (feedback.SettleGeneration != settleGeneration)
            {
                settleGeneration = feedback.SettleGeneration;
                drawnBefore.Clear();
                using NativeArray<Entity> known = drawnObjects.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in known) drawnBefore.Add(entity);
                settleBindingVersion = -1;
            }
            int version = entities.GetComponentOrderVersion<C3EntitiesGraphicsBinding>();
            if (version != settleBindingVersion)
            {
                settleBindingVersion = version;
                arrivals.Clear();
                using NativeArray<Entity> drawn = drawnObjects.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in drawn)
                {
                    if (drawnBefore.Contains(entity)) continue;
                    float2 position = entities.GetComponentData<LocalTransform>(entity).Position.xz;
                    long key = ArrivalCell((int2)math.floor(position / 0.1f));
                    if (!arrivals.TryGetValue(key, out List<float2>? cell)) arrivals.Add(key, cell = new List<float2>());
                    cell.Add(position);
                }
            }
            feedback.UpdateSettling(at =>
            {
                float2 spot = new(at.x, at.z);
                int2 center = (int2)math.floor(spot / 0.1f);
                for (int row = center.y - 1; row <= center.y + 1; row++)
                    for (int column = center.x - 1; column <= center.x + 1; column++)
                        if (arrivals.TryGetValue(ArrivalCell(new int2(column, row)), out List<float2>? cell))
                            foreach (float2 arrived in cell)
                                if (math.distancesq(arrived, spot) < 0.01f) return true;
                return false;
            });
        }

        private static long ArrivalCell(int2 cell) => ((long)cell.x << 32) ^ (uint)cell.y;

        // Queues the row's spots but those where a unit cannot stand by the
        // server's water and navigation rule. Units never refuse a unit:
        // collision parts them.
        private void QueueStandable(C3NationUnitId definition, C3WorldCatalogs catalogs)
        {
            EntityManager entities = client.World.EntityManager;
            using EntityQuery maps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            var obstacles = client.World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (!catalogs.NationUnits.TryGet(definition, out var unit) || unit.Definition.Building ||
                maps.CalculateEntityCount() != 1 || obstacles == null)
            {
                dragQueue.AddRange(rowSpots);
                return;
            }
            ref var map = ref maps.GetSingleton<C3NavigationMap>().Blob.Value;
            var profile = unit.Definition.Medium == C3ObjectMedium.Water
                ? C3NavigationTraversalProfiles.Water : C3NavigationTraversalProfiles.Land;
            foreach (float2 spot in rowSpots)
                if (C3NavigationMapQueries.TryWorldToCell(ref map, new float3(spot.x, 0, spot.y), out var cell) &&
                    !C3NavigationMapQueries.IsBlocked(ref map, obstacles.DynamicTags, cell, profile))
                    dragQueue.Add(spot);
        }

        // As C3ObjectPlacementAuthority faces a placed object.
        private float PlacementFacing(C3WorldCatalogs catalogs, C3NationUnit gameplay) =>
            C3ObjectPalette.Facing(catalogs, gameplay, client.Editing.PlacementFacing);

        private void FlushDrag(C3NationUnitId definition, bool drag = true)
        {
            if (placementPending || dragQueue.Count == 0) return;
            int count = math.min(dragQueue.Count, C3ObjectPlacement.MaximumPositions);
            float2[] batch = dragQueue.GetRange(0, count).ToArray();
            dragQueue.RemoveRange(0, count);
            // An in-process server replies inside Place.
            placementPending = true;
            dragPlacement = drag;
            dragInFlight = batch;
            if (client.Editing.Place(definition, batch, client.Editing.PlacementFacing)) return;
            placementPending = false;
            dragInFlight = null;
        }

        // A building's widest footprint extent: a row packs them side by side.
        private static float FootprintSpan(C3ConstructionDefinition building) =>
            math.cmax(C3DragPath.FootprintSize(building));

        private void ReportPlayerView(bool selectionChanged)
        {
            // A click or box that picked something goes with the selection it
            // made, read now: the change may show in the next frame's check.
            C3SelectionSystem? picking = client.World.GetExistingSystemManaged<C3SelectionSystem>();
            bool confirmed = picking != null && picking.Confirmations != recordedConfirmations;
            if (picking != null) recordedConfirmations = picking.Confirmations;
            if (selectionChanged || confirmed)
            {
                using NativeArray<WorldEntityIdentity> selected =
                    recordedSelection.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
                recordedSelectionIds = new WorldEntityId[selected.Length];
                for (int index = 0; index < selected.Length; index++) recordedSelectionIds[index] = selected[index].Id;
                Array.Sort(recordedSelectionIds, (left, right) => left.Value.CompareTo(right.Value));
            }
            Mouse mouse = Mouse.current;
            Keyboard keyboard = Keyboard.current;
            Camera camera = CommandCamera;
            C3ClientPlayerView view = client.PlayerView;
            float3? cursor = null;
            view.UiHover = null;
            view.Viewport = camera != null ? new int2(camera.pixelWidth, camera.pixelHeight) : new int2(Screen.width, Screen.height);
            view.Modifiers = keyboard == null ? C3PlayerModifiers.None :
                (keyboard.shiftKey.isPressed ? C3PlayerModifiers.Shift : 0) |
                (keyboard.ctrlKey.isPressed ? C3PlayerModifiers.Control : 0) |
                (keyboard.altKey.isPressed ? C3PlayerModifiers.Alt : 0);
            view.CursorEntity = cursorEntity != Entity.Null && client.World.EntityManager.Exists(cursorEntity) &&
                client.World.EntityManager.HasComponent<WorldEntityIdentity>(cursorEntity)
                ? client.World.EntityManager.GetComponentData<WorldEntityIdentity>(cursorEntity).Id : null;
            if (mouse != null)
            {
                Vector2 position = mouse.position.ReadValue();
                view.Pointer = position;
                C3UI.C3UiPointerTarget? target = unitControl.PointerTarget(position);
                if (target is C3UI.C3UiPointerTarget.Command command)
                    view.UiHover = new C3PlayerUiHover.Command(command.CommandId, command.Position);
                else if (target is C3UI.C3UiPointerTarget.Minimap minimap)
                {
                    view.UiHover = new C3PlayerUiHover.Minimap(minimap.Position);
                    cursor = (float3)MinimapGround(minimap.Position);
                }
                else
                {
                    // Picking the panels again only when the pointer moved, or
                    // for a due sample when the interface changed under it.
                    if (position != hoverPointer || view.Due) hoverElement = unitControl.Session?.Ui.Pointer.ElementAt(position);
                    hoverPointer = position;
                    if (hoverElement is { } element) view.UiHover = new C3PlayerUiHover.Element(element.Name, element.Position);
                }
                if (view.UiHover == null && camera != null && !unitControl.IsWorldInputBlocked(position) &&
                    projection.TryProject(camera, position, out Vector3 point)) cursor = (float3)point;
                ButtonInputs(view, 0, mouse.leftButton);
                ButtonInputs(view, 1, mouse.rightButton);
                ButtonInputs(view, 2, mouse.middleButton);
                float wheel = mouse.scroll.ReadValue().y;
                if (wheel != 0) view.Input(C3PlayerInputKind.Wheel, value: (int)math.round(wheel));
            }
            if (client.World.GetExistingSystemManaged<C3SelectionSystem>() is { } selection)
            {
                if (selection.BoxStart is { } start && !recordedBox) view.Input(C3PlayerInputKind.DragStart, at: start);
                else if (selection.BoxStart == null && recordedBox) view.Input(C3PlayerInputKind.DragEnd);
                recordedBox = selection.BoxStart.HasValue;
                if (selection.DoubleClicks != recordedDoubleClicks) view.Input(C3PlayerInputKind.DoubleClick);
                recordedDoubleClicks = selection.DoubleClicks;
                if (confirmed) view.Input(C3PlayerInputKind.Selected);
            }
            // Keys typed into chat or a menu stay private. Enter can close the
            // chat in the frame it is typed in: that frame is skipped too.
            bool blocked = unitControl.IsKeyboardInputBlocked;
            if (keyboard != null && !blocked && !keyboardWasBlocked && keyboard.lastUpdateTime != keyboardScanned)
            {
                keyboardScanned = keyboard.lastUpdateTime;
                foreach (UnityEngine.InputSystem.Controls.KeyControl key in keyboard.allKeys)
                {
                    if (key == null) continue;
                    if (key.wasPressedThisFrame) view.Input(C3PlayerInputKind.KeyDown, (int)key.keyCode);
                    else if (key.wasReleasedThisFrame) view.Input(C3PlayerInputKind.KeyUp, (int)key.keyCode);
                }
            }
            keyboardWasBlocked = blocked;
            view.ArmedCommand = unitControl.SelectedCommandId;
            if (client.World.GetExistingSystemManaged<C3SelectionUiSystem>() is { } selectionUi)
            {
                view.Market = selectionUi.MarketView;
                view.FormationChoice = selectionUi.FormationChoice;
                view.Plans = selectionUi.PlanReport();
            }
            view.MinimapView = C3PlayerMinimapView.Of(unitControl.MinimapView);
            if (client.World.GetExistingSystemManaged<C3SelectionSystem>() is { } groups &&
                groups.ControlGroupsVersion != recordedGroupsVersion)
            {
                recordedGroupsVersion = groups.ControlGroupsVersion;
                view.ControlGroups = groups.ControlGroupMembers();
            }
            view.CursorKind = process.Cursor.Kind is { } kind ? (byte)((int)kind + 1) : (byte)0;
            view.InMenu = unitControl.Session?.Ui.IsMenuInputBlocked == true;
            if (view.Due) RecordGhosts(view);
            view.Sample(recordedSelectionIds, cursor);
        }

        // The placement ghosts and the formation preview, as the track holds them.
        private void RecordGhosts(C3ClientPlayerView view)
        {
            view.Ghosts.Clear();
            view.Formation = feedback?.ShownFormation;
            if (feedback == null || client.Bootstrap is not C3ReplicaBootstrap bootstrap) return;
            if (feedback.ShownPreview is { } preview &&
                bootstrap.Catalog.TryResolve(preview.Definition.ContentKey, out ContentId previewContent))
                view.Ghosts.Add(new C3PlayerGhost
                {
                    Content = previewContent.Value, Position = preview.Position, Facing = preview.Facing,
                    Flags = C3PlayerGhostFlags.Preview | (preview.Valid ? C3PlayerGhostFlags.Valid : 0)
                });
            IReadOnlyList<C3WallGhostPiece> pieces = feedback.ShownPieces;
            for (int index = 0; index < pieces.Count; index++)
                if (pieces[index] is { Content: { } key } piece && bootstrap.Catalog.TryResolve(key, out ContentId content))
                    view.Ghosts.Add(new C3PlayerGhost
                    {
                        Content = content.Value, Position = piece.Position, Facing = piece.Facing,
                        Flags = (piece.Valid ? C3PlayerGhostFlags.Valid : 0) | (piece.Unit ? C3PlayerGhostFlags.Unit : 0) |
                            (piece.OwnPose ? C3PlayerGhostFlags.OwnPose : 0)
                    });
        }

        private static void ButtonInputs(C3ClientPlayerView view, int code,
            UnityEngine.InputSystem.Controls.ButtonControl button)
        {
            if (button.wasPressedThisFrame) view.Input(C3PlayerInputKind.Press, code);
            if (button.wasReleasedThisFrame) view.Input(C3PlayerInputKind.Release, code);
        }

        // C3SelectionView.Version is not enough: scenario fixtures set
        // C3Selected directly. A write in the same system version as this
        // check still counts on the next frame.
        private bool SelectionChanged()
        {
            EntityManager entities = client.World.EntityManager;
            int orderVersion = selectionStates.GetCombinedComponentOrderVersion(includeEntityType: false);
            bool changed = orderVersion != selectionOrderVersion;
            if (!changed)
            {
                selectionStateChanged.Value = false;
                new SelectionChangeJob
                {
                    Selected = entities.GetComponentTypeHandle<C3Selected>(true),
                    Since = selectionCheckVersion,
                    Changed = selectionStateChanged
                }.Run(selectionStates);
                changed = selectionStateChanged.Value;
            }

            selectionOrderVersion = orderVersion;
            selectionCheckVersion = entities.GlobalSystemVersion - 1;
            return changed;
        }

        [BurstCompile]
        private struct SelectionChangeJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<C3Selected> Selected;
            public uint Since;
            public NativeReference<bool> Changed;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (chunk.DidChange(ref Selected, Since)) Changed.Value = true;
            }
        }

        private void ShowPendingSites()
        {
            // Predicted sites never move, so the outlines change only with
            // the set of sites waiting for their model: a site or a binding
            // comes or goes. Any other entity churn leaves them alone.
            if (feedback == null) return;
            EntityManager entities = client.World.EntityManager;
            int siteVersion = entities.GetComponentOrderVersion<C3PredictedSite>();
            int bindingVersion = entities.GetComponentOrderVersion<C3EntitiesGraphicsBinding>();
            if (siteVersion == pendingSiteVersion && bindingVersion == pendingBindingVersion) return;
            pendingSiteVersion = siteVersion;
            pendingBindingVersion = bindingVersion;
            using NativeArray<Entity> sites = pendingSites.ToEntityArray(Allocator.Temp);
            while (pendingFootprints.Count < sites.Length) pendingFootprints.Add(new List<int2>());
            pendingSiteOutlines.Clear();
            for (int index = 0; index < sites.Length; index++)
            {
                List<int2> footprint = pendingFootprints[index];
                footprint.Clear();
                foreach (C3Navigation.C3NavigationObstacleCell cell in
                         entities.GetBuffer<C3Navigation.C3NavigationObstacleCell>(sites[index]))
                    footprint.Add(cell.Offset);
                pendingSiteOutlines.Add((entities.GetComponentData<LocalTransform>(sites[index]).Position, footprint));
            }

            feedback.ShowPendingSites(pendingSiteOutlines);
        }

        public bool CancelOnEscape()
        {
            if (!client.Editing.PlacementDefinition.HasValue && client.Editing.Tools) return editorTool.CancelOnEscape();
            if (!unitControl.HasSelectedCommand)
            {
                client.World.GetExistingSystemManaged<C3SelectionSystem>()?.ClearOnEscape();
                return false;
            }
            // The build and wall tools answer with the interface's cancel sound.
            if (interaction is C3CommandInteraction.Construction or C3CommandInteraction.Wall ||
                cheatWall != null || cheatBuilding != null)
                unitControl.NotifyInterfaceCancelled();
            Cancel();
            feedback?.HideConstructionPreview();
            return true;
        }

        public void Cancel()
        {
            client.Editing.CancelPlacement();
            CancelNormalInteraction();
        }

        public bool CanUseFreeCamera => C3FreeCamera.Allowed(client);
        public bool FreeCameraEnabled => C3FreeCamera.Enabled(CommandCamera);
        public void SetFreeCamera(bool enabled) => C3FreeCamera.Set(client, CommandCamera, enabled);

        public void CancelNormalInteraction()
        {
            CancelInteraction();
            unitControl.SetSelectedCommand(string.Empty);
        }

        private void DropSettling() => feedback?.DropSettling();

        public void Dispose()
        {
            unitControl.EditorOwnerRequested -= editorTool.ChangeOwner;
            unitControl.EditorStartRequested -= editorTool.JumpToStart;
            unitControl.EditorEditRequested -= editorTool.Edit;
            unitControl.EditorMirrorRequested -= editorTool.Mirror;
            editorTool.Dispose();
            landmass?.Dispose();
            notices.Refused -= DropSettling;
            Cancel();
            client.Editing.PlacementReplied -= OnObjectPlaced;
            terrainGhost?.Destroy();
            Reveal();
            client.Editing.PlacementChanged -= OnPlacementChanged;
            constructionPlacement.Dispose();
            cheatBuildingPlacement.Dispose();
            pendingSites.Dispose();
            selectedCommandUnits.Dispose();
            definitionCatalogs.Dispose();
            selectedUnits.Dispose();
            interiorUnits.Dispose();
            selectedConstructionSites.Dispose();
            surfaceResources.Dispose();
            selectedObjects.Dispose();
            selectionView.Dispose();
            selectionRequests.Dispose();
            rallyPoints.Dispose();
            patrolRoutes.Dispose();
            rangeIndicators.Dispose();
            feedback?.Destroy();
            feedback = null;
            pingOverlay?.Dispose();
            pingOverlay = null;
            cursorObjects.Dispose();
            cursorSelection.Dispose();
            recordedSelection.Dispose();
            selectionStates.Dispose();
            selectionStateChanged.Dispose();
            cursorNavigationMaps.Dispose();
            cursorDiplomacy.Dispose();
            cursors.Dispose();
        }

        // EntityManager hands out no lookups; any client system does.
        private SystemBase Lookups => client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();

        private bool Controls(Entity entity) => client.World.EntityManager.HasComponent<WorldEntityOwner>(entity) &&
            client.ControlledSlots.Contains(client.World.EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId);

        private void ProcessInput()
        {
            C3ClientReplicationReceiveSystem? replication = client.World?
                .GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (replication?.IsReady != true)
            {
                Cancel();
                return;
            }

            var keyboard = Keyboard.current;
            if (process.Hotkeys.Pressed("camera:event"))
            {
                if (notices.TryLastEvent(out Entity subject, out Vector3 position))
                {
                    Cancel();
                    if (subject != Entity.Null)
                    {
                        using var subjects = new NativeArray<Entity>(new[] { subject }, Allocator.TempJob);
                        client.World.GetExistingSystemManaged<C3SelectionSystem>().ApplySelection(subjects, append: false);
                    }
                    position.y = projection.Height(position.x, position.z);
                    CommandCamera?.GetComponent<C3TerrainCameraController>()?.CenterOnWorldPoint(position,
                        projection.Heightmap.Width, projection.Heightmap.Height);
                }
                return;
            }
            editorTool.History();
            // Shift+wheel turns in the editor and never zooms, whether or not
            // what it points at turns.
            if (client.Editing.Available && (client.Editing.Tools || client.Editing.PlacementDefinition.HasValue) &&
                keyboard?.shiftKey.isPressed == true)
                CommandCamera?.GetComponent<C3TerrainCameraController>()?.ConsumeMouseWheel();
            if (brushes.Process(CommandCamera)) return;
            if (ProcessObjectPlacement()) return;
            if (editorTool.Process(CommandCamera)) return;
            if (client.ControlledSlots.IsEmpty) return;
            if (ProcessPing()) return;
            if (Keyboard.current?.deleteKey.wasPressedThisFrame == true)
            {
                DeleteSelectedEntities();
                CancelInteraction();
                return;
            }
            if (unitControl.ActivateHotkeys()) return;
            if (process.Hotkeys.Pressed("unit:guard") &&
                client.World.GetExistingSystemManaged<C3SelectionUiSystem>().GuardShortcut is UnitControlCommandKind guard)
            {
                SelectCommand(guard == UnitControlCommandKind.CancelGuard ? "unit:cancelguard" : "unit:guard",
                    new UnitControlCommand(guard), new UnitControlCommandInput(0, EventModifiers.None));
                return;
            }
            // Ctrl+S is unit|stop; the panel has no stop button.
            if (process.Hotkeys.Pressed("unit:stop"))
            {
                StopSelectedUnits();
                return;
            }

            if (process.Hotkeys.Pressed("unit:patrol"))
            {
                // Peasants show their construction menu, but still accept P.
                using NativeArray<Entity> objects = selectedObjects.ToEntityArray(Allocator.Temp);
                var catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
                EntityManager entities = client.World.EntityManager;
                bool eligible = false;
                foreach (Entity entity in objects)
                {
                    if (!entities.IsComponentEnabled<C3Selected>(entity) ||
                        !Controls(entity) ||
                        !entities.GetComponentData<C3LifeState>(entity).IsAlive) continue;
                    if (entities.HasComponent<C3SquadRuntime>(entity))
                    {
                        var squad = entities.GetComponentData<C3SquadRuntime>(entity);
                        if (squad.SquadId != 0 && squad.FormationDefinitionId > 0) return;
                    }
                    var index = entities.GetComponentData<C3NationUnitIndex>(entity);
                    eligible |= index.IsResolved && C3Patrol.Allowed(ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex));
                }
                if (eligible) SelectCommand("unit:patrol", new UnitControlCommand(UnitControlCommandKind.Patrol), new UnitControlCommandInput(0, EventModifiers.None));
                return;
            }

            if (process.Hotkeys.Pressed("unit:attackpoint"))
            {
                // The shortcut accepts a mixed selection if any member can
                // fire at a point; the panel button requires a single type.
                using NativeArray<Entity> objects = selectedObjects.ToEntityArray(Allocator.Temp);
                var catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
                EntityManager entities = client.World.EntityManager;
                foreach (Entity entity in objects)
                {
                    if (!entities.IsComponentEnabled<C3Selected>(entity) ||
                        !Controls(entity) ||
                        !entities.GetComponentData<C3LifeState>(entity).IsAlive) continue;
                    var index = entities.GetComponentData<C3NationUnitIndex>(entity);
                    if (!index.IsResolved || !C3GroundFire.Allowed(ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex))) continue;
                    SelectCommand("unit:attackpoint", new UnitControlCommand(UnitControlCommandKind.GroundAttack), new UnitControlCommandInput(0, EventModifiers.None));
                    break;
                }
                return;
            }

            Mouse mouse = Mouse.current;
            Camera camera = CommandCamera;
            if (mouse == null || camera == null)
            {
                leftPressOwner = null;
                return;
            }

            if (interaction != C3CommandInteraction.None) formationPreview.EndHover();
            switch (interaction)
            {
                case C3CommandInteraction.Construction:
                    if (!constructionPlacement.Process(mouse, camera, unitControl))
                    {
                        CancelInteraction();
                    }

                    return;
                case C3CommandInteraction.Wall:
                    if (!wallPlacement.Process(mouse, camera, unitControl))
                    {
                        CancelInteraction();
                    }

                    return;
                case C3CommandInteraction.Formation:
                    ProcessFormationInput(mouse, camera);
                    return;
                case C3CommandInteraction.AttackMove:
                    if (!attackMoveBrush)
                    {
                        if (unitControl.IsWorldInputBlocked(mouse.position.ReadValue())) return;
                        if (mouse.leftButton.wasPressedThisFrame) { Cancel(); return; }
                        if (!mouse.rightButton.wasPressedThisFrame) return;
                        // Armed attack-move starts the same rotate brush as a
                        // move; only the order differs.
                        if (TrySubmitAttack(camera, mouse.position.ReadValue()) ||
                            !projection.TryProjectOnMap(camera, mouse.position.ReadValue(), out Vector3 pressed) ||
                            !formationPreview.Begin(pressed))
                        {
                            Cancel();
                            return;
                        }
                        attackMoveBrush = true;
                    }
                    if (mouse.rightButton.isPressed)
                    {
                        if (projection.TryProjectOnMap(camera, mouse.position.ReadValue(), out Vector3 dragged))
                            formationPreview.Update(dragged, keyboard?.ctrlKey.isPressed == true);
                        return;
                    }
                    attackMoveBrush = false;
                    formationPreview.Complete(keyboard?.shiftKey.isPressed == true, attackMove: true);
                    // Shift or Ctrl keeps attack mode armed.
                    if (keyboard == null || !keyboard.shiftKey.isPressed && !keyboard.ctrlKey.isPressed) Cancel();
                    return;
                case C3CommandInteraction.SetRally:
                    if (TryTakeLeftCommandRelease(mouse))
                    {
                        if (projection.TryProjectOnMap(camera, mouse.position.ReadValue(), out Vector3 rallyDestination))
                            rallyPoints.TrySetSelectedRallyPoints(rallyDestination);
                        Cancel();
                    }
                    return;
                case C3CommandInteraction.Patrol:
                case C3CommandInteraction.Guard:
                case C3CommandInteraction.GroundAttack:
                    if (!TryTakeLeftCommandRelease(mouse)) return;
                    if (interaction == C3CommandInteraction.Patrol)
                    {
                        if (projection.TryProjectOnMap(camera, mouse.position.ReadValue(), out Vector3 patrolDestination))
                        {
                            using NativeArray<Entity> units = selectedCommandUnits.ToEntityArray(Allocator.Temp);
                            entityIds.Clear();
                            foreach (Entity entity in units)
                                if (Controls(entity)) entityIds.Add(client.World.EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id);
                            if (entityIds.Count > 0) client.Commands.PatrolEntities(entityIds,
                                new float2(patrolDestination.x, patrolDestination.z), keyboard?.shiftKey.isPressed == true);
                        }
                    }
                    else if (interaction == C3CommandInteraction.Guard)
                        SubmitGuard(camera, mouse.position.ReadValue());
                    else
                        TrySubmitGroundAttack(camera, mouse.position.ReadValue());
                    Cancel();
                    return;
            }

            ProcessWorldInput(mouse, camera);
        }

        // Switching tools cannot transfer a press to the replacement tool.
        private bool TryTakeLeftCommandRelease(Mouse mouse)
        {
            if (unitControl.IsWorldInputBlocked(mouse.position.ReadValue()))
            {
                leftPressOwner = null;
                return false;
            }
            if (mouse.rightButton.wasPressedThisFrame) { Cancel(); return false; }
            if (mouse.leftButton.wasPressedThisFrame) leftPressOwner = interaction;
            if (!mouse.leftButton.wasReleasedThisFrame) return false;
            bool ownsPress = leftPressOwner == interaction;
            leftPressOwner = null;
            return ownsPress;
        }

        private void ProcessWorldInput(Mouse mouse, Camera camera)
        {
            if (mouse.middleButton.isPressed)
            {
                Cancel();
                return;
            }

            Vector2 mousePosition = mouse.position.ReadValue();
            // Ctrl over a landing with only ferries selected shows their own
            // places; the move click sends them. Where fog
            // hides the ground there is no landing to show, as for the cursor.
            bool blocked = unitControl.IsWorldInputBlocked(mousePosition);
            formationPreview.Hover(!blocked && Keyboard.current is { ctrlKey: { isPressed: true } } &&
                projection.TryProjectOnMap(camera, mousePosition, out Vector3 hovered) && FogShows(hovered)
                    ? hovered : null, SelectionVersion(), cursorNavigationMaps);
            if (blocked || !mouse.rightButton.wasPressedThisFrame)
            {
                return;
            }

            // A selected building takes the right click as its rally point.
            if (projection.TryProjectOnMap(camera, mousePosition, out Vector3 rallyPoint) &&
                rallyPoints.TrySetSelectedRallyPoints(rallyPoint))
            {
                return;
            }

            if (TrySubmitBuildExisting(camera, mousePosition) ||
                TrySubmitBoard(camera, mousePosition) ||
                TrySubmitGather(camera, mousePosition) ||
                TrySubmitHealing(camera, mousePosition) ||
                TrySubmitAttack(camera, mousePosition))
            {
                return;
            }

            if (formationPreview.SendHover(Keyboard.current?.shiftKey.isPressed == true))
            {
                unitControl.NotifyMoveOrdered();
                return;
            }

            formationPreview.EndHover();
            if (projection.TryProjectOnMap(camera, mousePosition, out Vector3 point) &&
                formationPreview.Begin(point))
            {
                formationSelectionVersion = SelectionVersion();
                interaction = C3CommandInteraction.Formation;
                // The original sounds the order's drummer and officer as the
                // move brush starts.
                unitControl.NotifyMoveOrdered();
            }
        }

        private void ProcessFormationInput(Mouse mouse, Camera camera)
        {
            if (mouse.middleButton.isPressed ||
                (!mouse.rightButton.isPressed &&
                 !mouse.rightButton.wasReleasedThisFrame))
            {
                CancelInteraction();
                return;
            }

            Vector2 mousePosition = mouse.position.ReadValue();
            if (mouse.rightButton.isPressed &&
                projection.TryProjectOnMap(camera, mousePosition, out Vector3 point))
            {
                // Ctrl keeps the formation's facing.
                formationPreview.Update(point, Keyboard.current is { } keyboard && keyboard.ctrlKey.isPressed);
            }

            if (mouse.rightButton.wasReleasedThisFrame)
            {
                formationPreview.Complete(
                    Keyboard.current?.shiftKey.isPressed == true);
                interaction = C3CommandInteraction.None;
                formationSelectionVersion = -1;
                unitControl.SetSelectedCommand(string.Empty);
            }
        }

        public void OpenGameMenu()
        {
            Cancel();
            UnityEngine.Object.FindFirstObjectByType<C3UIHost>()?.OpenGameMenu();
        }

        public void SetPaused(bool paused) => UnityEngine.Object.FindFirstObjectByType<C3UIHost>()?.SetPaused(paused);

        public void SendServerCommand(string name, IReadOnlyList<string> arguments) =>
            client.Control.SendCommand(name, arguments);

        public bool CanOpenCheats => client.Editing.Available;

        // None under the Helpers rule Off: the queue takes no click or wheel.
        public C3PlanQueue? Plans => client.ControlledSlots.IsEmpty || process.Settings.HelpersOff ? null
            : client.World.GetExistingSystemManaged<C3SelectionUiSystem>()?.Plans;

        // As the item's unit control cell would, which takes each click of a
        // double click as one more: a unit or research with the hosts the
        // click acts as if selected; a building's placement with
        // the selected builders, through its cell's own path.
        public void MakePlanned(UnitControlCommand command)
        {
            if (client.ControlledSlots.IsEmpty ||
                client.World.GetExistingSystemManaged<C3SelectionUiSystem>() is not { } ui) return;
            if (!ui.TryPlanAction(command, out WorldEntityId host)) return;
            string value = command.Value;
            int slash = value.IndexOf('/');
            switch (command.Kind)
            {
                case UnitControlCommandKind.Build:
                    if (C3WorldCatalogAccess.Get(client.World.EntityManager).Construction.TryGetDefinition(
                            new C3NationUnitId(value[..slash], value[(slash + 1)..]), out C3ConstructionDefinition? definition))
                        SelectCommand(definition.CommandId, command, new UnitControlCommandInput(0, EventModifiers.None));
                    return;
                case UnitControlCommandKind.Produce:
                    Cancel();
                    SubmitPlannedProduction(new C3NationUnitId(value[..slash], value[(slash + 1)..]));
                    break;
                case UnitControlCommandKind.Research:
                    Cancel();
                    client.Commands.SubmitResearch(client.Commands.OwnerOf(host), new[] { host },
                        new C3ResearchId(value[..slash], value[(slash + 1)..]), C3ResearchCommandKind.Start);
                    break;
                default:
                    return;
            }
            unitControl.SetSelectedCommand(string.Empty);
        }

        public bool CanExecute => Debug.isDebugBuild || client.Editing.Available;

        public void Execute(string line, Action<string> answer, Action<string> fail)
        {
            if (client.Scripts is { } scripts) scripts.Execute(line, answer, fail);
            else fail("This match runs no client scripts.");
        }

        public void StopScenario() => UnityEngine.Object.FindFirstObjectByType<C3UIHost>()?.StopScenario();

        public void OpenCheats()
        {
            C3UIHost? host = UnityEngine.Object.FindFirstObjectByType<C3UIHost>();
            // OpenCheats toggles; /cheats only opens.
            if (host != null && host.CheatsBar == null) host.OpenCheats();
        }

        public void FilterSelectionTypes(IReadOnlyCollection<string> types, UnitControlTypeFilter filter)
        {
            Cancel();
            DynamicBuffer<C3SelectionRequest> requests = selectionRequests.GetSingletonBuffer<C3SelectionRequest>();
            C3SelectionRequestKind kind = filter == UnitControlTypeFilter.Keep
                ? C3SelectionRequestKind.KeepType
                : C3SelectionRequestKind.ExcludeType;
            foreach (string type in types)
                requests.Add(new C3SelectionRequest { Kind = kind, TypeKey = type });
        }

        private int SelectionVersion() => selectionView.GetSingleton<C3SelectionView>().Version;

        // A double click on an idle button or a formation slot, after its
        // first click selected.
        private void CentreOnSelection()
        {
            Camera? camera = CommandCamera;
            C3TerrainCameraController? controller = camera == null
                ? null : camera.GetComponent<C3TerrainCameraController>();
            if (controller == null) return;
            EntityManager entities = client.World.EntityManager;
            using NativeArray<Entity> selected = selectedObjects.ToEntityArray(Allocator.Temp);
            Vector3 centre = Vector3.zero;
            int count = 0;
            foreach (Entity entity in selected)
            {
                if (!entities.IsComponentEnabled<C3Selected>(entity) ||
                    !entities.HasComponent<LocalTransform>(entity)) continue;
                centre += (Vector3)entities.GetComponentData<LocalTransform>(entity).Position;
                count++;
            }
            if (count == 0) return;
            centre /= count;
            centre.y = projection.Height(centre.x, centre.z);
            controller.CenterOnWorldPoint(centre, projection.Heightmap.Width, projection.Heightmap.Height);
        }

        public void SelectCommand(string commandId, UnitControlCommand command, UnitControlCommandInput input)
        {
            // A click on the selection's portrait jumps as Space does, for
            // any selection and without touching an order mode.
            if (command.Kind == UnitControlCommandKind.CentreSelection)
            {
                if (input.IsPrimary)
                    client.World.GetExistingSystemManaged<C3SelectionSystem>()?.CenterSelection(CommandCamera!);
                return;
            }
            client.Editing.CancelPlacement();
            // A spectator browses the panels as a player does, nothing
            // reaching the server: formations, control groups, idle peasants and
            // mines, the formation choices and the market's.
            bool spectator = client.ControlledSlots.IsEmpty;
            if (spectator && command.Kind is not (UnitControlCommandKind.SelectFormation or
                    UnitControlCommandKind.SelectControlGroup or UnitControlCommandKind.SelectControlGroupType or
                    UnitControlCommandKind.SelectIdlePeasants or UnitControlCommandKind.SelectIdleMines or
                    UnitControlCommandKind.FormationShape or UnitControlCommandKind.FormationSize or
                    UnitControlCommandKind.Market))
            {
                Cancel();
                return;
            }

            // The HUD's control groups select as the number keys do, a
            // spectator's groups too.
            if (command.Kind is UnitControlCommandKind.SelectControlGroup or UnitControlCommandKind.SelectControlGroupType)
            {
                string[] parts = command.Value.Split(':', 2);
                if (!input.IsPrimary || !int.TryParse(parts[0], out int number) ||
                    client.World.GetExistingSystemManaged<C3SelectionSystem>() is not { } groups) return;
                Cancel();
                bool shift = (input.Modifiers & EventModifiers.Shift) != 0;
                if (command.Kind == UnitControlCommandKind.SelectControlGroup)
                    groups.RecallControlGroup(number, (input.Modifiers & EventModifiers.Control) != 0, shift, CommandCamera);
                else if (parts.Length == 2) groups.SelectControlGroupType(number, parts[1], shift);
                return;
            }

            // Formation slots can select our units over a foreign inspection.
            if (command.Kind == UnitControlCommandKind.SelectFormation)
            {
                if (!input.IsPrimary || !ulong.TryParse(command.Value, out ulong formation)) return;
                Cancel();
                if (input.ClickCount == 2) CentreOnSelection();
                else client.World.GetExistingSystemManaged<C3SelectionUiSystem>()
                    .SelectFormation(formation, append: (input.Modifiers & EventModifiers.Shift) != 0);
                return;
            }

            if (!spectator)
            {
                using NativeArray<Entity> selection = selectedObjects.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in selection)
                    if (client.World.EntityManager.IsComponentEnabled<C3Selected>(entity) &&
                        !client.ControlledSlots.Contains(client.World.EntityManager
                            .GetComponentData<WorldEntityOwner>(entity).SlotId))
                    {
                        Cancel();
                        return;
                    }
            }

            switch (command.Kind)
            {
                case UnitControlCommandKind.SelectIdlePeasants:
                case UnitControlCommandKind.SelectIdleMines:
                    if (!input.IsPrimary) return;
                    Cancel();
                    if (input.ClickCount == 2) CentreOnSelection();
                    else client.World.GetExistingSystemManaged<C3SelectionUiSystem>()
                        .SelectIdleEconomy(command.Kind == UnitControlCommandKind.SelectIdleMines);
                    return;
                case UnitControlCommandKind.AttackMove:
                case UnitControlCommandKind.Guard:
                case UnitControlCommandKind.GroundAttack:
                case UnitControlCommandKind.Patrol:
                case UnitControlCommandKind.SetRally:
                    if (command.Kind == UnitControlCommandKind.Patrol && !client.PatrolEnabled) return;
                    Cancel();
                    interaction = command.Kind switch
                    {
                        UnitControlCommandKind.Guard => C3CommandInteraction.Guard,
                        UnitControlCommandKind.SetRally => C3CommandInteraction.SetRally,
                        UnitControlCommandKind.Patrol => C3CommandInteraction.Patrol,
                        UnitControlCommandKind.GroundAttack => C3CommandInteraction.GroundAttack,
                        UnitControlCommandKind.AttackMove => C3CommandInteraction.AttackMove,
                        _ => throw new ArgumentOutOfRangeException(nameof(command))
                    };
                    formationSelectionVersion = SelectionVersion();
                    unitControl.SetSelectedCommand(commandId);
                    return;
                case UnitControlCommandKind.CancelGuard:
                case UnitControlCommandKind.HoldPosition:
                case UnitControlCommandKind.ReleasePosition:
                case UnitControlCommandKind.EnableAttack:
                case UnitControlCommandKind.DisableAttack:
                {
                    Cancel();
                    C3CombatEntityCommandKind kind = command.Kind switch
                    {
                        UnitControlCommandKind.CancelGuard => C3CombatEntityCommandKind.CancelGuard,
                        UnitControlCommandKind.HoldPosition => C3CombatEntityCommandKind.HoldPosition,
                        UnitControlCommandKind.ReleasePosition => C3CombatEntityCommandKind.ReleasePosition,
                        UnitControlCommandKind.EnableAttack => C3CombatEntityCommandKind.EnableAttack,
                        UnitControlCommandKind.DisableAttack => C3CombatEntityCommandKind.DisableAttack,
                        _ => throw new ArgumentOutOfRangeException(nameof(command))
                    };
                    using NativeArray<Entity> units = selectedCommandUnits.ToEntityArray(Allocator.Temp);
                    entityIds.Clear();
                    foreach (Entity entity in units)
                        if (Controls(entity) && client.World.EntityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                            entityIds.Add(client.World.EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id);
                    if (entityIds.Count > 0) client.Commands.SetCombatStance(entityIds, kind);
                    return;
                }
                case UnitControlCommandKind.FormationShape:
                    if (int.TryParse(command.Value, out int shape))
                        client.World.GetExistingSystemManaged<C3SelectionUiSystem>().SelectFormationShape(shape);
                    return;
                case UnitControlCommandKind.FormationSize:
                    if (int.TryParse(command.Value, out int delta))
                        client.World.GetExistingSystemManaged<C3SelectionUiSystem>().ChangeFormationSize(delta);
                    return;
                case UnitControlCommandKind.FillSquad:
                case UnitControlCommandKind.DisbandSquad:
                {
                    Cancel();
                    using NativeArray<Entity> entities = selectedCommandUnits.ToEntityArray(Allocator.Temp);
                    entityIds.Clear();
                    foreach (Entity entity in entities)
                        if (Controls(entity) && client.World.EntityManager.HasComponent<C3SquadRuntime>(entity) &&
                            client.World.EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId != 0)
                            entityIds.Add(client.World.EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id);
                    if (entityIds.Count > 0)
                    {
                        if (command.Kind == UnitControlCommandKind.FillSquad) client.Commands.FillSquads(entityIds);
                        else if (client.Commands.DisbandSquads(entityIds) == PlayerCommandSubmissionResult.Queued)
                            PredictDisband(entities);
                    }
                    return;
                }
                case UnitControlCommandKind.CreateSquad:
                case UnitControlCommandKind.SetFormation:
                    SetSquadFormation(command);
                    return;
            }

            Cancel();
            switch (command.Kind)
            {
                case UnitControlCommandKind.Market:
                    client.World.GetExistingSystemManaged<C3SelectionUiSystem>()
                        .Market(command.Value, (input.Modifiers & EventModifiers.Shift) != 0);
                    break;
                case UnitControlCommandKind.MarketAccept:
                    var selectionUi = client.World.GetExistingSystemManaged<C3SelectionUiSystem>();
                    if (TryFindSelectedProducer(out var market) && selectionUi.TryMarketTrade(market, out var trade))
                        client.Commands.SubmitMarketTrade(client.Commands.OwnerOf(market), trade);
                    break;
                case UnitControlCommandKind.Research:
                {
                    // Left starts, right cancels.
                    bool cancelResearch = input.IsSecondary;
                    string value = command.Value;
                    int slash = value.IndexOf('/');
                    if (slash > 0 && slash < value.Length - 1)
                    {
                        var research = new C3ResearchId(value[..slash], value[(slash + 1)..]);
                        if (client.World.GetExistingSystemManaged<C3SelectionUiSystem>()
                                .TryResearchHosts(research, cancelResearch, out WorldEntityId[] hosts))
                            client.Commands.SubmitResearch(client.Commands.OwnerOf(hosts[0]), hosts, research,
                                cancelResearch ? C3ResearchCommandKind.Cancel : C3ResearchCommandKind.Start);
                    }
                    break;
                }
                case UnitControlCommandKind.Produce:
                    SubmitProduction(command.Value, input);
                    break;
                case UnitControlCommandKind.OpenGate:
                case UnitControlCommandKind.CloseGate:
                    SubmitGateCommand(command.Kind == UnitControlCommandKind.OpenGate);
                    break;
                case UnitControlCommandKind.UnloadMine:
                case UnitControlCommandKind.UnloadFerry:
                {
                    var orders = new List<(WorldEntityId Host, int Amount)>();
                    foreach (var (host, _) in client.World.GetExistingSystemManaged<C3SelectionUiSystem>().ReleaseHosts(null))
                        orders.Add((host, 0));
                    if (orders.Count != 0) client.Commands.SubmitProduction(orders, C3ProductionCommandKind.UnloadAll);
                    break;
                }
                case UnitControlCommandKind.ReleaseMineWorkers:
                case UnitControlCommandKind.UnloadPassengers:
                {
                    string value = command.Value;
                    int slash = value.IndexOf('/');
                    if (slash <= 0) break;
                    var type = new C3NationUnitId(value[..slash], value[(slash + 1)..]);
                    int amount = input.Modifiers.HasFlag(EventModifiers.Control) ? 100
                        : input.Modifiers.HasFlag(EventModifiers.Shift) ? 5 : 1;
                    var orders = new List<(WorldEntityId Host, int Amount)>();
                    foreach (var (host, count) in client.World.GetExistingSystemManaged<C3SelectionUiSystem>().ReleaseHosts(type))
                    {
                        int taken = Math.Min(count, amount);
                        if (taken == 0) continue;
                        orders.Add((host, taken));
                        amount -= taken;
                    }
                    if (orders.Count != 0)
                        client.Commands.SubmitProduction(orders, command.Kind == UnitControlCommandKind.ReleaseMineWorkers
                            ? C3ProductionCommandKind.ReleaseMineWorkers : C3ProductionCommandKind.Unload, type);
                    break;
                }
                case UnitControlCommandKind.Build:
                {
                    string value = command.Value;
                    int separator = value.IndexOf('/');
                    C3ConstructionCatalog construction = C3WorldCatalogAccess.Get(client.World.EntityManager).Construction;
                    if (separator > 0 && separator < value.Length - 1 &&
                        construction.TryGetDefinition(new C3NationUnitId(value[..separator], value[(separator + 1)..]),
                            out C3ConstructionDefinition? definition))
                        BeginConstruction(definition, commandId);
                    return;
                }
                case UnitControlCommandKind.None:
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(command));
            }
            unitControl.SetSelectedCommand(string.Empty);
        }

        private void SetSquadFormation(UnitControlCommand command)
        {
            bool create = command.Kind == UnitControlCommandKind.CreateSquad;
            Cancel();
            string[] parts = command.Value.Split(':');
            if (!int.TryParse(parts[0], out int definitionId)) return;
            // A new squad forms from the panel's officer, whoever comes first
            // in the selection.
            if (create)
            {
                if (parts.Length == 2) CreateSquad(definitionId, parts[1]);
                return;
            }
            using NativeArray<Entity> selected = selectedCommandUnits.ToEntityArray(Allocator.Temp);
            using var members = new NativeList<Entity>(Allocator.Temp);
            foreach (Entity entity in selected)
                if (Controls(entity)) members.Add(entity);
            if (members.Length == 0) return;
            var manager = client.World.EntityManager;
            var squad = manager.GetComponentData<C3SquadRuntime>(members[0]);
            if (squad.SquadId != 0)
            {
                entityIds.Clear();
                float2 center = default, direction = default;
                foreach (Entity member in members)
                {
                    if (manager.GetComponentData<C3SquadRuntime>(member).SquadId != squad.SquadId) return;
                    entityIds.Add(manager.GetComponentData<WorldEntityIdentity>(member).Id);
                    var pose = manager.GetComponentData<LocalTransform>(member);
                    center += pose.Position.xz;
                    direction += math.mul(pose.Rotation, new float3(0, 0, 1)).xz;
                }
                client.Commands.MoveFormation(entityIds, center / members.Length,
                    math.normalizesafe(direction, new float2(0, 1)), formationDefinitionId: definitionId);
            }
            return;
        }

        // The panel's officer forms the squad its tiles offered, by the rule
        // the server forms it by. The click selects the troops it predicts at
        // once, and they count as taken until the server answers.
        // A click that would form nothing sends nothing, as in the original.
        private void CreateSquad(int formationId, string troopSid)
        {
            EntityManager manager = client.World.EntityManager;
            if (client.World.GetExistingSystemManaged<C3SelectionUiSystem>() is not { } ui) return;
            Entity officer = ui.FormationLeader;
            // The troops are of the officer's country.
            if (officer == Entity.Null || !manager.Exists(officer) || !Controls(officer) ||
                !C3ClientGameplayDefinitionLookup.TryGet(client, manager, officer, out C3NationUnitId officerId)) return;
            var troop = new C3NationUnitId(officerId.NationSid.ToString(), troopSid);
            if (ui.RecruitFormation(formationId, troop, recruits) != C3SquadCreationResult.Created) return;
            WorldEntityId leader = manager.GetComponentData<WorldEntityIdentity>(officer).Id;
            recruitIds.Clear();
            foreach (Entity member in recruits) recruitIds.Add(manager.GetComponentData<WorldEntityIdentity>(member).Id);
            // The server forms the squad of exactly these, so what the
            // prediction shows is what forms.
            if (client.Commands.CreateSquad(leader, formationId, troop, recruitIds) != PlayerCommandSubmissionResult.Queued)
                return;
            using NativeArray<Entity> previous = selectedCommandUnits.ToEntityArray(Allocator.Temp);
            Entity[] predicted = recruits.ToArray();
            formingSquads.Add((predicted, previous.ToArray()));
            client.World.GetExistingSystemManaged<C3CommandPredictionSystem>()?
                .PredictSquad(client.Commands.LastRequestId, leader, predicted, formationId);
            if (client.World.GetExistingSystemManaged<C3SelectionSystem>() is { } selection) selection.squadsStale = true;
            // Exactly the troops sent: a group-priority selection would drop
            // a guarding drummer the rule takes.
            Select(predicted);
        }

        private readonly List<Entity> recruits = new();
        private readonly List<WorldEntityId> recruitIds = new();

        // Every member of the selected squads is a loose troop at once and
        // stays selected, as the original adds them to the selection.
        private void PredictDisband(NativeArray<Entity> selected)
        {
            EntityManager manager = client.World.EntityManager;
            var disbanded = new HashSet<ulong>();
            // The units the command named, as the disband click sent them.
            var named = new List<Entity>();
            foreach (Entity entity in selected)
                if (Controls(entity) && manager.GetComponentData<C3SquadRuntime>(entity).SquadId is var squad and not 0)
                {
                    disbanded.Add(squad);
                    named.Add(entity);
                }
            using EntityQuery squadMembers = manager.CreateEntityQuery(
                ComponentType.ReadOnly<C3SquadRuntime>(), ComponentType.ReadOnly<WorldEntityOwner>());
            using NativeArray<Entity> candidates = squadMembers.ToEntityArray(Allocator.Temp);
            var members = new List<Entity>();
            foreach (Entity entity in candidates)
                if (Controls(entity) && disbanded.Contains(manager.GetComponentData<C3SquadRuntime>(entity).SquadId) &&
                    (!manager.HasComponent<C3LifeState>(entity) || manager.GetComponentData<C3LifeState>(entity).IsAlive))
                    members.Add(entity);
            if (members.Count == 0) return;
            Entity[] loose = members.ToArray();
            using NativeArray<Entity> previous = selectedCommandUnits.ToEntityArray(Allocator.Temp);
            formingSquads.Add((loose, previous.ToArray()));
            client.World.GetExistingSystemManaged<C3CommandPredictionSystem>()?
                .PredictDisband(client.Commands.LastRequestId, loose, named);
            if (client.World.GetExistingSystemManaged<C3SelectionSystem>() is { } selection) selection.squadsStale = true;
            Select(loose);
        }
        // Each squad create or disband this client predicted, with the
        // selection before the click; the prediction system hands back the
        // same members array.
        private readonly List<(Entity[] Members, Entity[] Previous)> formingSquads = new();

        private int squadsDropped;

        // A squad command's answer settles it. The selection becomes exactly
        // the server's result, the squad formed (the original selects only
        // the squad it formed) or the members a disband set loose; a refusal
        // or an answer that never came gives back the selection before the
        // click. Either holds only while the player kept the click's
        // selection.
        private void SettleFormedSquads()
        {
            if (client.World.GetExistingSystemManaged<C3CommandPredictionSystem>() is not { } predictions) return;
            predictions.SettleSquads();
            // The replica started over: no predicted squad is answered any more.
            if (predictions.SquadsDropped != squadsDropped)
            {
                squadsDropped = predictions.SquadsDropped;
                formingSquads.Clear();
            }
            while (predictions.TryTakeSquadOutcome(out C3CommandPredictionSystem.C3SquadOutcome outcome))
            {
                int index = formingSquads.FindIndex(squad => squad.Members == outcome.Members);
                if (index < 0) continue;
                Entity[] previous = formingSquads[index].Previous;
                formingSquads.RemoveAt(index);
                // A later click (a disband of the predicted squad) owns the
                // troops and the selection now.
                if (outcome.Superseded || !SelectionIs(outcome.Members)) continue;
                if (client.World.GetExistingSystemManaged<C3SelectionSystem>() is { } selection)
                    selection.squadsStale = true;
                Select(outcome.Result ?? Array.FindAll(previous, entity => client.World.EntityManager.Exists(entity)));
            }
        }

        // The selection is still the click's, less any member that died
        // meanwhile (a dead unit leaves the selection).
        private bool SelectionIs(Entity[] members)
        {
            EntityManager manager = client.World.EntityManager;
            using NativeArray<Entity> selected = selectedCommandUnits.ToEntityArray(Allocator.Temp);
            int living = 0;
            foreach (Entity member in members)
                if (manager.Exists(member) && (!manager.HasComponent<C3LifeState>(member) ||
                        manager.GetComponentData<C3LifeState>(member).IsAlive))
                    living++;
            if (selected.Length != living) return false;
            foreach (Entity entity in selected)
                if (Array.IndexOf(members, entity) < 0) return false;
            return true;
        }

        // The predicted members as they are, or whole squads.
        private void Select(Entity[] entities, bool expand = false)
        {
            using var selection = new NativeArray<Entity>(entities, Allocator.TempJob);
            client.World.GetExistingSystemManaged<C3SelectionSystem>()?.ApplySelection(selection, append: false,
                prioritizeGroup: expand, filterGuards: false);
        }

        // Opens or closes every selected gate.
        private void SubmitGateCommand(bool open)
        {
            EntityManager entities = client.World.EntityManager;
            using EntityQuery selected = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<C3Gate>(),
                ComponentType.ReadOnly<C3Owner>(), ComponentType.ReadOnly<WorldEntityIdentity>());
            using NativeArray<Entity> gates = selected.ToEntityArray(Allocator.Temp);
            var orders = new List<(WorldEntityId Host, int Amount)>();
            foreach (Entity gate in gates)
                if (Controls(gate)) orders.Add((entities.GetComponentData<WorldEntityIdentity>(gate).Id, 0));
            if (orders.Count != 0)
                client.Commands.SubmitProduction(orders, open ? C3ProductionCommandKind.OpenGate : C3ProductionCommandKind.CloseGate);
        }

        private List<Entity> CollectOwnSelected(EntityQuery query)
        {
            ownSelected.Clear();
            EntityManager entities = client.World.EntityManager;
            using NativeArray<Entity> selected = query.ToEntityArray(Allocator.Temp);
            // Lookups, not an EntityManager call per unit: a selection runs to
            // thousands, and every order collects it.
            entities.CompleteDependencyBeforeRO<WorldEntityOwner>();
            ComponentLookup<C3Owner> interfaceOwners = Lookups.GetComponentLookup<C3Owner>(true);
            ComponentLookup<WorldEntityIdentity> identities = Lookups.GetComponentLookup<WorldEntityIdentity>(true);
            ComponentLookup<WorldEntityOwner> owners = Lookups.GetComponentLookup<WorldEntityOwner>(true);
            C3ControlSet controls = client.ControlledSlots;
            foreach (Entity entity in selected)
                if (interfaceOwners.HasComponent(entity) && identities.HasComponent(entity) &&
                    owners.TryGetComponent(entity, out WorldEntityOwner owner) && controls.Contains(owner.SlotId))
                    ownSelected.Add(entity);
            return ownSelected;
        }

        private void StopSelectedUnits()
        {
            EntityManager entities = client.World.EntityManager;
            entityIds.Clear();
            foreach (Entity entity in CollectOwnSelected(recordedSelection))
                if (entities.HasComponent<C3LifeState>(entity) &&
                    entities.GetComponentData<C3LifeState>(entity).IsAlive)
                    entityIds.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id);
            if (entityIds.Count > 0) client.Commands.StopUnits(entityIds);
        }

        private void DeleteSelectedEntities()
        {
            EntityManager entities = client.World.EntityManager;
            entityIds.Clear();
            foreach (Entity entity in CollectOwnSelected(recordedSelection))
            {
                if (!entities.HasComponent<C3LifeState>(entity) ||
                    !entities.GetComponentData<C3LifeState>(entity).IsAlive ||
                    !entities.HasComponent<C3Unit>(entity) &&
                    !entities.HasComponent<C3Building>(entity))
                {
                    continue;
                }

                entityIds.Add(entities.GetComponentData<WorldEntityIdentity>(
                    entity).Id);
            }

            if (entityIds.Count > 0)
            {
                client.Commands.DeleteEntities(entityIds);
            }
        }

        private void BeginConstruction(
            C3ConstructionDefinition definition,
            string commandId)
        {
            CancelInteraction();
            if (definition.Wall != null)
            {
                wallPlacement.Begin(definition);
                interaction = C3CommandInteraction.Wall;
            }
            else
            {
                constructionPlacement.Begin(definition);
                interaction = C3CommandInteraction.Construction;
            }

            unitControl.SetSelectedCommand(commandId);
        }

        private void SubmitProduction(string productValue, UnitControlCommandInput input)
        {
            if (string.IsNullOrWhiteSpace(productValue))
            {
                return;
            }

            int separator = productValue.IndexOf('/');
            if (separator <= 0 || separator == productValue.Length - 1)
            {
                return;
            }

            var product = new C3NationUnitId(
                productValue[..separator],
                productValue[(separator + 1)..]);
            if (!product.IsValid)
            {
                return;
            }

            bool noRepeatOnClick = C3WorldCatalogAccess.Get(client.World.EntityManager).Economy
                .TryGet(product, out C3ObjectEconomyDefinition productEconomy) && productEconomy.NoRepeatOnClick;
            ProductionRequest request = ProductionRequest.From(input.Modifiers, noRepeatOnClick,
                process.Settings.Current.RepeatingProductionOnLeftClick);
            C3ProductionCommandKind kind = input.IsSecondary
                ? C3ProductionCommandKind.Cancel
                : C3ProductionCommandKind.Enqueue;
            var producers = new List<ProductionProducer>();
            bool field = CollectProducers(product, kind, producers, selectedOnly: true);
            if (producers.Count == 0)
            {
                return;
            }

            var orders = new List<(WorldEntityId Host, int Amount)>();
            // As in the Renaissance mod, a single or repeat field click orders
            // one field per selected mill.
            if (field && producers.Count > 1 && (request.IsRepeat || request.Amount == 1))
            {
                SubmitFinite(producers, kind, producers.Count, orders);
            }
            else if (request.IsRepeat)
            {
                SubmitRepeat(producers, kind, request.RepeatTargetCount, orders);
            }
            else
            {
                SubmitFinite(producers, kind, request.Amount, orders);
            }
            if (orders.Count != 0) client.Commands.SubmitProduction(orders, kind, product);
        }

        private static void SubmitRepeat(
            List<ProductionProducer> producers,
            C3ProductionCommandKind kind,
            int targetCount,
            List<(WorldEntityId Host, int Amount)> orders)
        {
            for (int count = 0; count < targetCount; count++)
            {
                int index = FindLeastLoadedProducer(
                    producers,
                    requireRepeat: kind == C3ProductionCommandKind.Cancel,
                    skipRepeat: kind == C3ProductionCommandKind.Enqueue);
                if (index < 0)
                {
                    return;
                }

                ProductionProducer producer = producers[index];
                orders.Add((producer.Id, -1));
                if (kind == C3ProductionCommandKind.Enqueue)
                {
                    producer.Load++;
                    producer.HasQueuedProduct = true;
                    producer.RepeatsProduct = true;
                }
                else
                {
                    producer.Load = Math.Max(0, producer.Load - 1);
                    producer.HasQueuedProduct = false;
                    producer.RepeatsProduct = false;
                }
                producers[index] = producer;
            }
        }

        private static void SubmitFinite(
            List<ProductionProducer> producers,
            C3ProductionCommandKind kind,
            int amount,
            List<(WorldEntityId Host, int Amount)> orders)
        {
            int pending = -1, pendingAmount = 0;
            void Flush()
            {
                if (pending < 0) return;
                orders.Add((producers[pending].Id, pendingAmount));
                pending = -1;
                pendingAmount = 0;
            }
            for (int count = 0; count < amount; count++)
            {
                int index = kind == C3ProductionCommandKind.Enqueue
                    ? FindLeastLoadedProducer(producers, requireRepeat: false, skipRepeat: true)
                    : FindMostLoadedProducer(producers);
                if (index < 0)
                {
                    Flush();
                    if (kind == C3ProductionCommandKind.Cancel)
                    {
                        SubmitRepeat(producers, kind, amount - count, orders);
                    }
                    return;
                }

                ProductionProducer producer = producers[index];
                // Merge only consecutive requests. Regrouping every host's
                // items would change who gets paid first when stock runs out.
                if (pending != index) Flush();
                pending = index;
                pendingAmount++;
                producer.Load += kind == C3ProductionCommandKind.Enqueue ? 1 : -1;
                producers[index] = producer;
            }
            Flush();
        }

        // The plan item's click orders one as a click on the product's cell
        // would with the selected producers that make it, or with everything
        // the player owns when none is selected. False when none
        // can take it, as for the cell.
        private bool SubmitPlannedProduction(C3NationUnitId product)
        {
            var producers = new List<ProductionProducer>();
            var orders = new List<(WorldEntityId Host, int Amount)>();
            CollectProducers(product, C3ProductionCommandKind.Enqueue, producers, selectedOnly: true);
            if (producers.Count == 0)
                CollectProducers(product, C3ProductionCommandKind.Enqueue, producers, selectedOnly: false);
            SubmitFinite(producers, C3ProductionCommandKind.Enqueue, 1, orders);
            if (orders.Count == 0) return false;
            client.Commands.SubmitProduction(orders, C3ProductionCommandKind.Enqueue, product);
            return true;
        }

        // A new order goes to the producer with the least queued, a cancel to
        // the one with the most of the product, counting this client's
        // unsettled orders. selectedOnly: the selection's producers, else
        // every one the player controls. Returns whether the product is a
        // field.
        private bool CollectProducers(
            C3NationUnitId product,
            C3ProductionCommandKind kind,
            List<ProductionProducer> producers,
            bool selectedOnly)
        {
            C3CommandPredictionSystem predictions = client.World.GetExistingSystemManaged<C3CommandPredictionSystem>();
            C3SelectionUiSystem selectionUi = client.World.GetExistingSystemManaged<C3SelectionUiSystem>();
            EntityManager entityManager = client.World.EntityManager;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entityManager);
            var components = new List<ComponentType>
            {
                ComponentType.ReadOnly<C3Building>(),
                ComponentType.ReadOnly<C3ConstructionSite>(),
                ComponentType.ReadOnly<C3NationUnitIndex>(),
                ComponentType.ReadOnly<C3LifeState>(),
                ComponentType.ReadOnly<C3Owner>(),
                ComponentType.ReadOnly<WorldEntityIdentity>()
            };
            if (selectedOnly) components.Add(ComponentType.ReadOnly<C3Selected>());
            using EntityQuery candidates = entityManager.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = components.ToArray(),
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            using NativeArray<Entity> entities = candidates.ToEntityArray(Allocator.Temp);
            bool field = false;
            foreach (Entity entity in entities)
            {
                if (selectedOnly && !entityManager.IsComponentEnabled<C3Selected>(entity) ||
                    entityManager.GetComponentData<C3ConstructionSite>(entity).Status !=
                        C3ConstructionStatus.Complete ||
                    !entityManager.GetComponentData<C3LifeState>(entity).IsAlive ||
                    !Controls(entity))
                {
                    continue;
                }

                C3NationUnitId producerId = C3WorldCatalogAccess.IdOf(entityManager, entity);
                if (!catalogs.Production.TryGetProducer(producerId,
                        out C3ProductionProducer? producerDefinition) ||
                    Option(producerDefinition, product) is not { } option)
                {
                    continue;
                }

                field = option.Kind == C3ProductionKind.Field;

                C3QueuedProduct queued = predictions.Queued(entity, product);
                producers.Add(new ProductionProducer
                {
                    Id = entityManager.GetComponentData<WorldEntityIdentity>(entity).Id,
                    Load = kind == C3ProductionCommandKind.Enqueue ? predictions.QueuedTotal(entity) : queued.Count,
                    HasQueuedProduct = queued.Count > 0 || queued.Repeat,
                    RepeatsProduct = queued.Repeat,
                    Researching = selectionUi.Researching(entity)
                });
            }
            return field;
        }

        private static C3ProductionOption? Option(
            C3ProductionProducer producer,
            C3NationUnitId product)
        {
            foreach (C3ProductionOption option in producer.Options)
                if (option.Product.Equals(product)) return option;
            return null;
        }

        private static int FindLeastLoadedProducer(
            List<ProductionProducer> producers,
            bool requireRepeat,
            bool skipRepeat)
        {
            int result = -1;
            for (int index = 0; index < producers.Count; index++)
            {
                ProductionProducer producer = producers[index];
                if (requireRepeat && !producer.RepeatsProduct ||
                    skipRepeat && producer.RepeatsProduct ||
                    result >= 0 && (producer.Load, producer.Researching).CompareTo(
                        (producers[result].Load, producers[result].Researching)) >= 0)
                {
                    continue;
                }

                result = index;
            }

            return result;
        }

        private static int FindMostLoadedProducer(List<ProductionProducer> producers)
        {
            int result = -1;
            for (int index = 0; index < producers.Count; index++)
            {
                ProductionProducer producer = producers[index];
                if (!producer.HasQueuedProduct || producer.RepeatsProduct ||
                    result >= 0 && producer.Load <= producers[result].Load)
                {
                    continue;
                }

                result = index;
            }

            return result;
        }

        // A right click on an own moored ferry sends the selected land units
        // aboard.
        private bool TrySubmitBoard(Camera camera, Vector2 mousePosition)
        {
            if (client.World == null || !client.World.IsCreated)
            {
                return false;
            }

            EntityManager entityManager = client.World.EntityManager;
            using EntityQuery selectable = entityManager.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<C3MapObject>(),
                        ComponentType.ReadOnly<C3Owner>(),
                        ComponentType.ReadOnly<C3Selectable>(),
                        ComponentType.ReadOnly<C3Selected>()
                    },
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            attackTargets.Clear();
            if (!picker.PickUnderCursor(entityManager, selectable, camera, mousePosition,
                    C3PickTargets.OwnObjects, attackTargets) || attackTargets.Count == 0)
            {
                return false;
            }

            Entity ferry = attackTargets[0];
            attackTargets.Clear();
            if (!entityManager.HasComponent<C3ReplicatedUnitActivityStep>(ferry) ||
                entityManager.GetComponentData<C3ReplicatedUnitActivityStep>(ferry).Moored == 0 ||
                !Controls(ferry))
            {
                return false;
            }

            using EntityQuery selected = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<C3Unit>(),
                ComponentType.ReadOnly<C3Owner>(),
                ComponentType.ReadOnly<C3UnitNavigationTraversal>(),
                ComponentType.ReadOnly<WorldEntityIdentity>());
            using NativeArray<Entity> selectedEntities = selected.ToEntityArray(Allocator.Temp);
            entityIds.Clear();
            foreach (Entity entity in selectedEntities)
            {
                if (Controls(entity) &&
                    entityManager.GetComponentData<C3UnitNavigationTraversal>(entity).Kind ==
                        C3NavigationTraversalKind.Land)
                {
                    entityIds.Add(entityManager.GetComponentData<WorldEntityIdentity>(entity).Id);
                }
            }

            if (entityIds.Count == 0) return false;
            PlayerCommandSubmissionResult result = client.Commands.BoardTransport(entityIds,
                entityManager.GetComponentData<WorldEntityIdentity>(ferry).Id,
                Keyboard.current?.shiftKey.isPressed ?? false);
            entityIds.Clear();
            return result == PlayerCommandSubmissionResult.Queued;
        }

        private bool TryFindSelectedProducer(out WorldEntityId producer) =>
            client.World.GetExistingSystemManaged<C3SelectionUiSystem>().TryPanelBuilding(out producer);

        // A playing player pings outside the editor's tools, unless the
        // Helpers rule binds it; a spectator, a replay or a followed player
        // has no team to ping.
        private bool CanPing => !client.ControlledSlots.IsEmpty && client.Players.IsJoined &&
            !(client.Editing.Available && client.Editing.Tools) && !process.Settings.HelpersOff;

        // An armed order keeps its clicks, on the ground and the minimap.
        public bool PingHeld => CanPing && !unitControl.HasSelectedCommand && Keyboard.current is { } keyboard &&
            process.Hotkeys.HeldThroughCommands("interface:ping", keyboard);

        public void PingMinimap(Vector2 normalizedPosition)
        {
            if (!CanPing) return;
            Vector3 point = MinimapGround(normalizedPosition);
            client.Control.SendPing(C3PingSend.At(new float2(point.x, point.z)));
        }

        public void DrawMinimap(uint strokeId, uint sequence, uint offset, IReadOnlyList<Vector2> normalizedPoints)
        {
            if (!CanPing || normalizedPoints.Count == 0) return;
            var stroke = new float2[normalizedPoints.Count];
            for (int index = 0; index < stroke.Length; index++)
            {
                Vector3 point = MinimapGround(normalizedPoints[index]);
                stroke[index] = new float2(point.x, point.z);
            }
            client.Control.SendPing(C3PingSend.Draw(strokeId, sequence, offset, stroke));
        }

        public bool DrawHeld => CanPing && !unitControl.HasSelectedCommand && Keyboard.current is { } keyboard &&
            C3ControlKey.DrawPressed(keyboard, process.Hotkeys.MacOS);

        public void ShowOwnDrawing(uint strokeId, IReadOnlyList<Vector2> normalizedPoints)
        {
            if (!CanPing) return;
            var stroke = new float2[normalizedPoints.Count];
            for (int index = 0; index < stroke.Length; index++)
            {
                Vector3 point = MinimapGround(normalizedPoints[index]);
                stroke[index] = new float2(point.x, point.z);
            }
            notices.ShowOwnDrawing(strokeId, stroke);
        }

        // The cell's item travels as its nation and id, so each reader names
        // it in its own language; any other cell by its title.
        // An item's ping tells what the sender lacks to make it now, and
        // what it may not make yet for want of a building or research.
        public void PingCommand(UnitControlCommandState command)
        {
            C3SelectionUiSystem? ui = client.World.GetExistingSystemManaged<C3SelectionUiSystem>();
            string[] needs = Array.Empty<string>();
            bool locked = ui?.Locked(command.Command, out needs) == true;
            Ping(command.Command, command.Id ?? string.Empty, command.Title, SelectionHost(), ui?.Lacking(command.Command),
                locked, needs);
        }

        public void PingInfo(string topic, string label, uint[] values, bool aboutSelection)
        {
            if (!CanPing) return;
            ulong host = aboutSelection ? SelectionHost() : 0;
            client.Control.SendPing(C3PingSend.Info(topic, label, values, host != 0 ? SelectionPoint() : default, host));
        }

        // The panel's object is the ping's subject; the server names it as
        // the sender's side sees it.
        public void PingSelection()
        {
            if (!CanPing) return;
            ulong host = SelectionHost();
            if (host == 0) return;
            client.Control.SendPing(C3PingSend.At(SelectionPoint(), host));
        }

        public void PingPlan(UnitControlCommand command, string title, uint count)
        {
            if (!CanPing || PingAction(command.Kind) == C3PingAction.Command) return;
            int slash = command.Value.IndexOf('/');
            if (slash < 0) return;
            client.Control.SendPing(C3PingSend.Planned(PingAction(command.Kind), command.Value[..slash],
                command.Value[(slash + 1)..], title, count));
        }

        private static C3PingAction PingAction(UnitControlCommandKind kind) => kind switch
        {
            UnitControlCommandKind.Build => C3PingAction.Build,
            UnitControlCommandKind.Produce => C3PingAction.Produce,
            UnitControlCommandKind.Research => C3PingAction.Research,
            _ => C3PingAction.Command
        };

        private void Ping(UnitControlCommand command, string id, string title, ulong host, uint[]? missing = null,
            bool locked = false, string[]? needs = null)
        {
            if (!CanPing) return;
            C3PingAction action = PingAction(command.Kind);
            // Any other cell travels by its id, so a click on the ping's line
            // can outline it.
            string value = action == C3PingAction.Command ? id : command.Value;
            int slash = action == C3PingAction.Command ? -1 : value.IndexOf('/');
            client.Control.SendPing(C3PingSend.For(action, slash < 0 ? string.Empty : value[..slash],
                slash < 0 ? value : value[(slash + 1)..], title, SelectionPoint(), host, missing, locked, needs));
        }

        public bool TryOwnMaker(UnitControlCommand command, out ulong maker, out Vector3 position)
        {
            maker = 0;
            position = default;
            int slash = command.Value.IndexOf('/');
            if (slash < 0) return false;
            string nation = command.Value[..slash], item = command.Value[(slash + 1)..];
            EntityManager entities = client.World.EntityManager;
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(entities);
            using EntityQuery owned = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<C3NationUnitIndex>(), ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<Entity> found = owned.ToEntityArray(Allocator.Temp);
            var thing = new C3NationUnitId(nation, item);
            bool Makes(C3NationUnitId id)
            {
                switch (command.Kind)
                {
                    case UnitControlCommandKind.Produce when catalogs.Production.TryGetMenu(id, out var options):
                        foreach (C3ProductionOption option in options)
                            if (option.Product.Equals(thing)) return true;
                        return false;
                    case UnitControlCommandKind.Build when catalogs.Construction.TryGetMenu(id, out var slots):
                        foreach (var slot in slots)
                            if (slot.Definition.Id.Equals(thing)) return true;
                        return false;
                    case UnitControlCommandKind.Research:
                        foreach (C3ResearchId research in catalogs.Research.Menu(id))
                            if (research.Equals(new C3ResearchId(nation, item))) return true;
                        return false;
                    default:
                        return false;
                }
            }
            foreach (Entity entity in found)
            {
                if (!Controls(entity) ||
                    entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive ||
                    entities.HasComponent<C3ConstructionSite>(entity) &&
                    entities.GetComponentData<C3ConstructionSite>(entity).Status == C3ConstructionStatus.Unfinished)
                    continue;
                if (!Makes(C3WorldCatalogAccess.IdOf(entities, entity))) continue;
                maker = entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
                position = entities.GetComponentData<LocalTransform>(entity).Position;
                return true;
            }
            return false;
        }

        // The object whose unit control shows the cell: the panel's
        // building, else the first selected object this player commands,
        // else the first selected one, an ally's or one only inspected.
        private ulong SelectionHost()
        {
            if (TryFindSelectedProducer(out WorldEntityId producer)) return producer.Value;
            EntityManager entities = client.World.EntityManager;
            using NativeArray<Entity> selected = selectedObjects.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in selected)
                if (entities.IsComponentEnabled<C3Selected>(entity) && Controls(entity) &&
                    entities.HasComponent<WorldEntityIdentity>(entity))
                    return entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
            // An ally's, or an object only inspected.
            foreach (Entity entity in selected)
                if (entities.IsComponentEnabled<C3Selected>(entity) && entities.HasComponent<WorldEntityIdentity>(entity))
                    return entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
            return 0;
        }

        public bool SelectOwn(ulong entityId)
        {
            EntityManager entities = client.World.EntityManager;
            if (entityId == 0 ||
                client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>() is not { } replication ||
                !replication.TryGetEntity(entityId, out Entity entity) || !entities.Exists(entity) || !Controls(entity) ||
                entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive)
                return false;
            Cancel();
            using var selected = new NativeArray<Entity>(new[] { entity }, Allocator.TempJob);
            client.World.GetExistingSystemManaged<C3SelectionSystem>().ApplySelection(selected, append: false);
            client.World.GetExistingSystemManaged<C3SelectionUiSystem>()?.Update();
            return true;
        }

        // Where an action ping points: the building whose panel shows the
        // cell, else the middle of the selection.
        private float2 SelectionPoint()
        {
            EntityManager entities = client.World.EntityManager;
            C3ClientReplicationReceiveSystem? replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            if (TryFindSelectedProducer(out WorldEntityId producer) && replication != null &&
                replication.TryGetReplicaEntity(producer.Value, out Entity building) &&
                entities.HasComponent<LocalTransform>(building))
                return entities.GetComponentData<LocalTransform>(building).Position.xz;
            using NativeArray<Entity> selected = selectedObjects.ToEntityArray(Allocator.Temp);
            float2 sum = default;
            int count = 0;
            foreach (Entity entity in selected)
            {
                if (!entities.IsComponentEnabled<C3Selected>(entity) || !entities.HasComponent<LocalTransform>(entity)) continue;
                sum += entities.GetComponentData<LocalTransform>(entity).Position.xz;
                count++;
            }
            return count > 0 ? sum / count : default;
        }

        // Alt and a left click on the ground, with no order armed, ping that
        // point; the selection leaves the click alone (PingHeld).
        private bool ProcessPing()
        {
            if (!PingHeld || Mouse.current is not { } mouse ||
                !mouse.leftButton.wasPressedThisFrame) return false;
            Vector2 screen = mouse.position.ReadValue();
            Camera camera = CommandCamera;
            if (camera == null || unitControl.IsPointerOverInterface(screen)) return false;
            if (!projection.TryProjectOnMap(camera, screen, out Vector3 ground)) return true;
            // An object under the pointer is the ping's subject; the server
            // names it as the sender's side sees it.
            Entity target = CursorTarget(camera, screen);
            EntityManager entities = client.World.EntityManager;
            if (target == Entity.Null || !entities.HasComponent<WorldEntityIdentity>(target)) target = ResourceAt(ground);
            ulong subject = target != Entity.Null && entities.HasComponent<WorldEntityIdentity>(target)
                ? entities.GetComponentData<WorldEntityIdentity>(target).Id.Value : 0;
            client.Control.SendPing(C3PingSend.At(new float2(ground.x, ground.z), subject));
            return true;
        }

        // A tree, stone or deposit at the clicked ground that this player
        // sees, a deposit fog hides also under Geology; the server judges
        // again.
        private Entity ResourceAt(Vector3 ground)
        {
            EntityManager entities = client.World.EntityManager;
            C3ClientFogView fog = client.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;
            bool geology = C3ClientReplicationReceiveSystem.LocalEconomyOf(entities)?.Player.Geology == true;
            Entity nearest = Entity.Null;
            float best = PingResourceReach * PingResourceReach;
            var point = new float2(ground.x, ground.z);
            foreach (ComponentType kind in new[] { ComponentType.ReadOnly<C3ResourceDeposit>(), ComponentType.ReadOnly<C3SurfaceResource>() })
            {
                using EntityQuery query = entities.CreateEntityQuery(kind, ComponentType.ReadOnly<WorldEntityIdentity>(),
                    ComponentType.ReadOnly<LocalTransform>());
                using NativeArray<Entity> found = query.ToEntityArray(Allocator.Temp);
                bool deposit = kind.TypeIndex == ComponentType.ReadOnly<C3ResourceDeposit>().TypeIndex;
                foreach (Entity entity in found)
                {
                    float2 place = entities.GetComponentData<LocalTransform>(entity).Position.xz;
                    float distance = math.distancesq(place, point);
                    if (distance > best || !fog.IsVisible(place) && !(deposit && geology)) continue;
                    best = distance;
                    nearest = entity;
                }
            }
            return nearest;
        }

        // How far from a tree, stone or deposit an Alt click still pings it.
        private const float PingResourceReach = 2f;

        private C3PingOverlay? pingOverlay;
        internal C3PingOverlay PingOverlay => pingOverlay ??= new C3PingOverlay(unitControl);
        private readonly List<Vector2> shownPings = new();
        internal IReadOnlyList<Vector2> ShownPings => shownPings;

        // Every frame while a ping shows: its pulse and fade move.
        private void ShowPingMarkers()
        {
            if (notices.Pings.Count == 0 && shownPings.Count == 0) return;
            shownPings.Clear();
            foreach (C3PingMarker ping in notices.Pings)
                if (ping.Stroke.Length == 0) shownPings.Add(new Vector2(ping.Point.x, ping.Point.y));
            PingOverlay.Show(CommandCamera, projection, notices.Pings, notices.RealClock());
        }

        // The server relays the line to every player, this one too; the
        // notice collector shows it on arrival.
        public bool CanChatToAllies => client.SpectatorChatSender == null && client.Control.CanChatToAllies;
        public bool CanChatToTeam => client.SpectatorChatSender == null && client.Control.HasTeammates;

        public void SubmitChatMessage(string message, bool alliesOnly)
        {
            // Where the match allows cheats, its chat code opens them and is
            // sent to nobody; elsewhere it is a line like any other.
            if (client.Editing.Available && C3WorldEditingClient.CheatsCode(message) is { } open)
            {
                client.Editing.RequestCheats(open);
                return;
            }
            if (client.SpectatorChatSender is { } sendSpectator) sendSpectator(message);
            else client.Control.SendChat(message, alliesOnly);
        }

        public float MatchSpeed => client.Control.Speed;
        public C3MatchPresets MatchPresets => C3WorldCatalogAccess.Get(client.World.EntityManager).Presets;
        public void RequestMatchSpeed(float speed) => client.Control.RequestSpeed(speed);

        public void MoveCameraToMinimap(Vector2 normalizedPosition, bool smooth)
        {
            Camera? camera = CommandCamera;
            C3TerrainCameraController? controller = camera == null
                ? null
                : camera.GetComponent<C3TerrainCameraController>();
            if (controller == null)
            {
                return;
            }

            controller.CenterOnWorldPoint(
                MinimapGround(normalizedPosition),
                projection.Heightmap.Width,
                projection.Heightmap.Height,
                smooth);
        }

        // As Ctrl+Space jumps to the last event: the view centres there at once.
        public void MoveCameraToPlace(ulong entityId, Vector3 position)
        {
            Camera? camera = CommandCamera;
            C3TerrainCameraController? controller = camera == null
                ? null
                : camera.GetComponent<C3TerrainCameraController>();
            if (controller == null) return;
            position = notices.PlaceNow(entityId, position);
            position.y = projection.Height(position.x, position.z);
            controller.CenterOnWorldPoint(position, projection.Heightmap.Width, projection.Heightmap.Height);
        }

        // The original replays the right click at the minimap's ground point:
        // a selected building's rally point, otherwise a move of the selected
        // units.
        public void OrderToMinimap(Vector2 normalizedPosition, bool append)
        {
            if (client.ControlledSlots.IsEmpty) return;
            Vector3 point = MinimapGround(normalizedPosition);
            // The replayed right press leaves attack-move armed, and its
            // release attack-moves.
            if (interaction == C3CommandInteraction.AttackMove)
            {
                SubmitToPoint(point, append, attackMove: true);
                return;
            }
            if (interaction != C3CommandInteraction.None)
            {
                Cancel();
                return;
            }

            if (!rallyPoints.TrySetSelectedRallyPoints(point))
                SubmitToPoint(point, append, attackMove: false);
        }

        // A minimap order skips the brush and its too-close check, sends every
        // group to the point itself and stands the front row on it. Every
        // group keeps the facing of its last map order: the server gives each
        // squad its own, the loose units take this one, angle 0 before any.
        private void SubmitToPoint(Vector3 destination, bool append, bool attackMove)
        {
            using NativeArray<Entity> units = selectedCommandUnits.ToEntityArray(Allocator.Temp);
            entityIds.Clear();
            bool loose = false;
            EntityManager entities = client.World.EntityManager;
            foreach (Entity entity in units)
            {
                if (!Controls(entity)) continue;
                entityIds.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id);
                loose |= !entities.HasComponent<C3SquadRuntime>(entity) || entities.GetComponentData<C3SquadRuntime>(entity).SquadId == 0;
            }
            if (entityIds.Count > 0)
            {
                float2 target = new(destination.x, destination.z);
                float2 direction = formationPreview.LooseFacing ?? new float2(0, 1);
                if (loose) formationPreview.RememberLoose(target, direction);
                if (attackMove)
                    client.Commands.AttackMoveFormation(entityIds, target, direction, append, centerOnFirstRow: true, onPoint: true);
                else if (client.Commands.MoveFormation(entityIds, target, direction, append, centerOnFirstRow: true, onPoint: true) ==
                    PlayerCommandSubmissionResult.Queued)
                    feedback?.ShowDestination(destination);
            }
            // Shift or Ctrl keeps attack mode armed.
            if (attackMove && (Keyboard.current is not { } keyboard || !keyboard.shiftKey.isPressed && !keyboard.ctrlKey.isPressed))
                Cancel();
        }

        private Vector3 MinimapGround(Vector2 normalizedPosition)
        {
            float mapSize = Mathf.Max(
                projection.Heightmap.Width,
                projection.Heightmap.Height);
            float worldX = (Mathf.Clamp01(normalizedPosition.x) - 0.5f) *
                mapSize;
            float worldZ = (Mathf.Clamp01(normalizedPosition.y) - 0.5f) *
                mapSize;
            return new Vector3(worldX, projection.Height(worldX, worldZ), worldZ);
        }

        private bool TrySubmitBuildExisting(
            Camera camera,
            Vector2 mousePosition)
        {
            if (client.World == null || !client.World.IsCreated)
            {
                return false;
            }

            EntityManager entityManager = client.World.EntityManager;
            using EntityQuery buildings = entityManager.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<C3ConstructionSite>(),
                        ComponentType.ReadOnly<C3MapObject>(),
                        ComponentType.ReadOnly<C3Owner>(),
                        ComponentType.ReadOnly<C3Selectable>(),
                        ComponentType.ReadOnly<C3Selected>(),
                        ComponentType.ReadOnly<LocalTransform>(),
                        ComponentType.ReadOnly<WorldEntityIdentity>(),
                        ComponentType.ReadOnly<C3NationUnitIndex>()
                    },
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            cursorTargets.Clear();
            if (!picker.PickUnderCursor(
                    entityManager,
                    buildings,
                    camera,
                    mousePosition,
                    C3PickTargets.OwnObjects,
                    cursorTargets) || cursorTargets.Count == 0)
            {
                return false;
            }

            Entity target = cursorTargets[0];
            C3ConstructionSite site = entityManager.GetComponentData<
                C3ConstructionSite>(target);
            bool damaged = entityManager.HasComponent<C3Health>(target) &&
                entityManager.GetComponentData<C3Health>(target) is { } siteHealth &&
                siteHealth.CurrentHitPoints < siteHealth.MaximumHitPoints;
            if ((site.Status == C3ConstructionStatus.Complete && !damaged) ||
                !C3ClientGameplayDefinitionLookup.TryGet(
                    client,
                    entityManager,
                    target,
                    out C3NationUnitId targetDefinition))
            {
                return false;
            }

            C3ConstructionCatalog construction = C3WorldCatalogAccess.Get(
                client.World.EntityManager).Construction;
            if (!construction.TryGetDefinition(targetDefinition, out _))
            {
                return false;
            }

            using EntityQuery selected = entityManager.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<C3Selected>(),
                        ComponentType.ReadOnly<C3Unit>(),
                        ComponentType.ReadOnly<C3Owner>(),
                        ComponentType.ReadOnly<C3NationUnitIndex>(),
                        ComponentType.ReadOnly<WorldEntityIdentity>()
                    },
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            using NativeArray<Entity> selectedEntities = selected.ToEntityArray(
                Allocator.Temp);
            entityIds.Clear();
            // Finishing a site acts for its country: builders of that owner.
            PlayerSlotId slot = entityManager.GetComponentData<WorldEntityOwner>(target).SlotId;
            foreach (Entity entity in selectedEntities)
            {
                if (!entityManager.IsComponentEnabled<C3Selected>(entity) ||
                    !Controls(entity) ||
                    entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId != slot ||
                    (entityManager.HasComponent<C3LifeState>(entity) &&
                     !entityManager.GetComponentData<C3LifeState>(entity).IsAlive))
                {
                    continue;
                }

                if (!C3ClientGameplayDefinitionLookup.TryGet(
                        client,
                        entityManager,
                        entity,
                        out C3NationUnitId builderDefinition) ||
                    !construction.TryGetMenu(builderDefinition, out _))
                {
                    continue;
                }

                entityIds.Add(entityManager.GetComponentData<WorldEntityIdentity>(
                    entity).Id);
            }

            PlayerCommandSubmissionResult result = entityIds.Count == 0
                ? PlayerCommandSubmissionResult.InvalidMemberList
                : client.Commands.ConstructBuilding(
                    slot,
                    entityIds,
                    targetDefinition,
                    C3ConstructionTarget.Existing(
                        entityManager.GetComponentData<WorldEntityIdentity>(target)
                            .Id),
                    append: Keyboard.current?.shiftKey.isPressed == true);
            entityIds.Clear();
            cursorTargets.Clear();
            return result == PlayerCommandSubmissionResult.Queued;
        }

        private Entity GuardTarget(Camera camera, Vector2 mousePosition)
        {
            EntityManager entities = client.World.EntityManager;
            cursorPeasantSelected = (SelectedCursorFlags() & CursorSelection.Peasant) != 0;
            Entity target = CursorTarget(camera, mousePosition);
            if (target == Entity.Null || !entities.HasComponent<WorldEntityOwner>(target)) return Entity.Null;
            if (!entities.HasComponent<C3LifeState>(target) ||
                !entities.GetComponentData<C3LifeState>(target).IsAlive ||
                C3Diplomacy.IsHostile(entities,
                    entities.GetComponentData<WorldEntityOwner>(target).SlotId.Value, client.PrimarySlot.Value))
            {
                return Entity.Null;
            }
            return target;
        }

        private void SubmitGuard(Camera camera, Vector2 mousePosition)
        {
            Entity target = GuardTarget(camera, mousePosition);
            if (target == Entity.Null) return;
            EntityManager entities = client.World.EntityManager;
            C3NationUnitCatalogReference catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
            float2 targetPosition = entities.GetComponentData<LocalTransform>(target).Position.xz;

            // A unit may guard itself; the player's order assigns at most two
            // nearest non-capturable units and deselects them from the selection.
            var candidates = new List<(Entity Entity, WorldEntityId Id, float DistanceSq)>();
            foreach (Entity entity in CollectOwnSelected(recordedSelection))
            {
                if (!entities.HasComponent<C3Unit>(entity) ||
                    !entities.GetComponentData<C3LifeState>(entity).IsAlive ||
                    !entities.HasComponent<C3NationUnitIndex>(entity))
                {
                    continue;
                }

                C3NationUnitIndex index = entities.GetComponentData<C3NationUnitIndex>(entity);
                if (!index.IsResolved || index.BlobArrayIndex >= catalog.Blob.Value.NationUnits.Length ||
                    !C3Guard.Allowed(ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex)))
                {
                    continue;
                }

                float distSq = math.distancesq(entities.GetComponentData<LocalTransform>(entity).Position.xz, targetPosition);
                candidates.Add((entity, entities.GetComponentData<WorldEntityIdentity>(entity).Id, distSq));
            }

            candidates.Sort((left, right) =>
            {
                int dist = left.DistanceSq.CompareTo(right.DistanceSq);
                return dist != 0 ? dist : left.Id.Value.CompareTo(right.Id.Value);
            });

            entityIds.Clear();
            int count = math.min(candidates.Count, C3Guard.MaximumOrderCount);
            for (int index = 0; index < count; index++)
                entityIds.Add(candidates[index].Id);

            if (entityIds.Count > 0)
            {
                client.Commands.GuardEntities(
                    entityIds,
                    entities.GetComponentData<WorldEntityIdentity>(target).Id,
                    Keyboard.current?.shiftKey.isPressed == true);
                C3SelectionSystem? selection = client.World.GetExistingSystemManaged<C3SelectionSystem>();
                if (selection != null)
                {
                    for (int index = 0; index < count; index++)
                        selection.Deselect(candidates[index].Entity);
                }
            }

            entityIds.Clear();
            attackTargets.Clear();
        }

        private bool TrySubmitGroundAttack(Camera camera, Vector2 mousePosition)
        {
            if (!projection.TryProjectOnMap(camera, mousePosition, out Vector3 point))
            {
                return false;
            }

            EntityManager entities = client.World.EntityManager;
            EntityQuery catalogs = definitionCatalogs;
            C3NationUnitCatalogReference catalog =
                catalogs.GetSingleton<C3NationUnitCatalogReference>();
            entityIds.Clear();
            foreach (Entity entity in CollectOwnSelected(recordedSelection))
            {
                if (entities.HasComponent<C3LifeState>(entity) &&
                    !entities.GetComponentData<C3LifeState>(entity).IsAlive)
                {
                    continue;
                }

                if (!entities.HasComponent<C3NationUnitIndex>(entity)) continue;
                C3NationUnitIndex index = entities.GetComponentData<
                    C3NationUnitIndex>(entity);
                if (!index.IsResolved ||
                    index.BlobArrayIndex >= catalog.Blob.Value.NationUnits.Length)
                {
                    continue;
                }

                ref C3GameplayDefinitionBlob definition = ref catalog.Blob.Value
                    .DefinitionAt(index.BlobArrayIndex);
                if (!C3GroundFire.Allowed(ref definition))
                {
                    continue;
                }

                entityIds.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id);
            }

            bool submitted = entityIds.Count > 0;
            if (submitted)
            {
                client.Commands.AttackPointFormation(
                    entityIds,
                    new float2(point.x, point.z),
                    new float2(0f, 1f),
                    Keyboard.current?.shiftKey.isPressed == true);
            }

            entityIds.Clear();
            return submitted;
        }

        private bool TrySubmitHealing(Camera camera, Vector2 mousePosition)
        {
            EntityManager entities = client.World.EntityManager;
            EntityQuery catalogs = definitionCatalogs;
            if (catalogs.IsEmpty) return false;
            C3NationUnitCatalogReference catalog = catalogs.GetSingleton<C3NationUnitCatalogReference>();
            entityIds.Clear();
            foreach (Entity unit in CollectOwnSelected(selectedUnits))
            {
                if (!entities.GetComponentData<C3LifeState>(unit).IsAlive) continue;
                C3NationUnitIndex index = entities.GetComponentData<C3NationUnitIndex>(unit);
                if (!index.IsResolved) return false;
                ref C3GameplayDefinitionBlob definition = ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex);
                if (!definition.IsHealer)
                    return false;
                entityIds.Add(entities.GetComponentData<WorldEntityIdentity>(unit).Id);
            }
            if (entityIds.Count == 0) return false;

            using EntityQuery targets = entities.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<C3MapObject>(), ComponentType.ReadOnly<C3Owner>(),
                    ComponentType.ReadOnly<C3Selectable>(), ComponentType.ReadOnly<C3Selected>(),
                    ComponentType.ReadOnly<C3Health>() },
                Options = EntityQueryOptions.IgnoreComponentEnabledState
            });
            attackTargets.Clear();
            if (!picker.PickUnderCursor(entities, targets, camera, mousePosition,
                    C3PickTargets.AllObjects, attackTargets) || attackTargets.Count == 0) return false;
            Entity target = attackTargets[0];
            C3Health health = entities.GetComponentData<C3Health>(target);
            if (!entities.GetComponentData<C3LifeState>(target).IsAlive ||
                health.CurrentHitPoints >= health.MaximumHitPoints) return false;
            // The authority owns diplomacy and validates the selected ally.
            return client.Commands.AttackEntities(entityIds,
                entities.GetComponentData<WorldEntityIdentity>(target).Id,
                Keyboard.current?.shiftKey.isPressed == true) == PlayerCommandSubmissionResult.Queued;
        }

        private bool TrySubmitAttack(Camera camera, Vector2 mousePosition)
        {
            if (client.World == null || !client.World.IsCreated)
            {
                return false;
            }

            EntityManager entityManager = client.World.EntityManager;
            using EntityQuery selectable = entityManager.CreateEntityQuery(
                new EntityQueryDesc
                {
                    All = new[]
                    {
                        ComponentType.ReadOnly<C3MapObject>(),
                        ComponentType.ReadOnly<C3Owner>(),
                        ComponentType.ReadOnly<C3Selectable>(),
                        ComponentType.ReadOnly<C3Selected>()
                    },
                    Options = EntityQueryOptions.IgnoreComponentEnabledState
                });
            attackTargets.Clear();
            if (!picker.PickUnderCursor(
                    entityManager,
                    selectable,
                    camera,
                    mousePosition,
                    C3PickTargets.Opponents,
                    attackTargets) || attackTargets.Count == 0)
            {
                return false;
            }

            Entity target = attackTargets[0];
            if (entityManager.HasComponent<C3MissionUnplayable>(target) ||
                !C3Diplomacy.MayAttack(entityManager, client.PrimarySlot.Value,
                    entityManager.GetComponentData<WorldEntityOwner>(target).SlotId.Value))
            {
                attackTargets.Clear();
                return false;
            }
            // The original right-click handler falls through to the formation
            // move when the selection cannot attack, including Capture cursors.
            if ((SelectedCursorFlags(target) & CursorSelection.Attack) == 0)
                return false;
            if (entityManager.HasComponent<C3LifeState>(target) &&
                !entityManager.GetComponentData<C3LifeState>(target).IsAlive)
            {
                attackTargets.Clear();
                return false;
            }

            entityIds.Clear();
            List<Entity> own = CollectOwnSelected(recordedSelection);
            entityManager.CompleteDependencyBeforeRO<C3LifeState>();
            entityManager.CompleteDependencyBeforeRO<WorldEntityIdentity>();
            ComponentLookup<C3Unit> units = Lookups.GetComponentLookup<C3Unit>(true);
            ComponentLookup<C3LifeState> lives = Lookups.GetComponentLookup<C3LifeState>(true);
            ComponentLookup<WorldEntityIdentity> identities = Lookups.GetComponentLookup<WorldEntityIdentity>(true);
            foreach (Entity entity in own)
            {
                if (!units.HasComponent(entity) ||
                    lives.TryGetComponent(entity, out C3LifeState life) && !life.IsAlive)
                {
                    continue;
                }

                entityIds.Add(identities[entity].Id);
            }

            if (entityIds.Count == 0)
            {
                attackTargets.Clear();
                return false;
            }

            bool append = Keyboard.current?.shiftKey.isPressed ?? false;
            PlayerCommandSubmissionResult result = client.Commands.AttackEntities(
                entityIds,
                entityManager.GetComponentData<WorldEntityIdentity>(target).Id,
                append,
                preferLongRange: Keyboard.current is { } keyboard && keyboard.ctrlKey.isPressed);
            entityIds.Clear();
            attackTargets.Clear();
            return result == PlayerCommandSubmissionResult.Queued;
        }

        private bool TrySubmitGather(Camera camera, Vector2 mousePosition)
        {
            if (client.World == null || !client.World.IsCreated)
            {
                return false;
            }

            EntityManager entityManager = client.World.EntityManager;
            using EntityQuery resources = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3SurfaceResource>(),
                ComponentType.ReadOnly<C3MapObject>(),
                ComponentType.ReadOnly<C3Selectable>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<WorldEntityIdentity>());
            resourceTargets.Clear();
            bool hasTarget = picker.PickUnderCursor(
                    entityManager,
                    resources,
                    camera,
                    mousePosition,
                    C3PickTargets.Resources,
                    resourceTargets) && resourceTargets.Count > 0;
            if (!hasTarget)
            {
                using EntityQuery mines = entityManager.CreateEntityQuery(
                    new EntityQueryDesc
                    {
                        All = new[]
                        {
                            ComponentType.ReadOnly<C3ConstructionSite>(),
                            ComponentType.ReadOnly<C3MapObject>(),
                            ComponentType.ReadOnly<C3Owner>(),
                            ComponentType.ReadOnly<C3Selectable>(),
                            ComponentType.ReadOnly<C3Selected>(),
                            ComponentType.ReadOnly<LocalTransform>(),
                            ComponentType.ReadOnly<WorldEntityIdentity>()
                        },
                        Options = EntityQueryOptions.IgnoreComponentEnabledState
                    });
                resourceTargets.Clear();
                hasTarget = picker.PickUnderCursor(
                    entityManager,
                    mines,
                    camera,
                    mousePosition,
                    C3PickTargets.Mines,
                    resourceTargets) && resourceTargets.Count > 0;
            }

            if (!hasTarget)
            {
                return false;
            }

            EntityQuery catalogs = definitionCatalogs;
            if (catalogs.CalculateEntityCount() != 1)
            {
                resourceTargets.Clear();
                return false;
            }

            C3NationUnitCatalogReference catalog = catalogs.GetSingleton<
                C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                resourceTargets.Clear();
                return false;
            }

            entityIds.Clear();
            foreach (Entity entity in CollectOwnSelected(selectedUnits))
            {
                C3NationUnitIndex definition = entityManager
                    .GetComponentData<C3NationUnitIndex>(entity);
                if (!definition.IsResolved ||
                    definition.BlobArrayIndex >=
                        catalog.Blob.Value.NationUnits.Length ||
                    catalog.Blob.Value.DefinitionAt(definition.BlobArrayIndex)
                        .Usage != C3ObjectUsage.Peasant ||
                    (entityManager.HasComponent<C3LifeState>(entity) &&
                     !entityManager.GetComponentData<C3LifeState>(entity).IsAlive))
                {
                    continue;
                }

                entityIds.Add(entityManager.GetComponentData<WorldEntityIdentity>(
                    entity).Id);
            }

            if (entityIds.Count == 0)
            {
                resourceTargets.Clear();
                return false;
            }

            Entity target = resourceTargets[0];
            bool append = Keyboard.current?.shiftKey.isPressed ?? false;
            PlayerCommandSubmissionResult result = client.Commands.GatherEntities(
                entityIds,
                entityManager.GetComponentData<WorldEntityIdentity>(target).Id,
                append);
            entityIds.Clear();
            resourceTargets.Clear();
            return result == PlayerCommandSubmissionResult.Queued;
        }

        // A build tool stays only while the selection still holds a unit that
        // can build what it places.
        private void CancelBuildWithoutBuilders()
        {
            C3ConstructionDefinition? armed = interaction switch
            {
                C3CommandInteraction.Construction => constructionPlacement.Definition,
                C3CommandInteraction.Wall => wallPlacement.Definition,
                _ => null
            };
            if (armed == null) return;
            if (interaction == C3CommandInteraction.Wall) wallPlacement.InvalidateBuilders();
            C3ConstructionPlacementMode.SelectedBuilders(client.World.EntityManager, client.ControlledSlots,
                armedBuilders, armed);
            if (armedBuilders.Count == 0) CancelInteraction();
        }

        private void CancelInteraction()
        {
            leftPressOwner = null;
            switch (interaction)
            {
                case C3CommandInteraction.Construction:
                    constructionPlacement.Cancel();
                    unitControl.SetSelectedCommand(string.Empty);
                    break;
                case C3CommandInteraction.Wall:
                    wallPlacement.Cancel();
                    unitControl.SetSelectedCommand(string.Empty);
                    break;
                case C3CommandInteraction.Formation:
                case C3CommandInteraction.AttackMove:
                    formationPreview.Cancel();
                    break;
            }

            attackMoveBrush = false;

            formationSelectionVersion = -1;
            unitControl.SetSelectedCommand(string.Empty);
            interaction = C3CommandInteraction.None;
        }

        internal enum C3CommandInteraction : byte
        {
            None,
            Construction,
            Wall,
            Formation,
            AttackMove,
            Patrol,
            GroundAttack,
            SetRally,
            Guard
        }
    }
}
