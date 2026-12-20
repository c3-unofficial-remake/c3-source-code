// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using System.Collections.Generic;
using System.Linq;
using C3Navigation;
using C3Objects;
using C3Replication;
using C3Terrain;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // The editor's object tools while the cheats window is open
    // (C3WorldEditingClient.Tools), in place of the game's selection and
    // orders: a click picks the object nearest under the pointer, scenery
    // included, Shift adding or removing it, and a drag from open ground
    // picks them, as it goes, by the bar's shape (a box, a lasso or a circle from the
    // press) in the bar's space: on the screen, as the game's box, or on the
    // ground, the box along the world's axes; a drag from a selected object carries the selection (with
    // Alt, copies of it, as ghosts, and leaves it), Alt
    // and the wheel turn it, Delete takes it, Ctrl+C/X/V copy, cut and
    // paste at the pointer, Ctrl+D duplicates it, Ctrl+Z/Y undo and redo;
    // a paste or duplicate selects what it placed. Selected units and
    // buildings are ringed as the game rings them, scenery is outlined;
    // the client shows a move at once. The selection's gizmo
    // (C3EditorGizmo): an arrow's drag moves it along x or z only, the
    // square's on the ground freely, the ring's turns the selection about
    // the bar's pivot (its centre, each object's own spot, the object
    // picked last, or the cursor a right-click places), where the gizmo
    // stands. Buildings turn by quarter turns (C3BuildingTurn). No editor
    // object has a scale.
    internal sealed class C3EditorObjectTool
    {
        private const float TurnStep = 15f;
        // Reach of a click, by kind: a building's footprint is wider.
        private const float PickRadius = 2f;
        private const float BuildingPickRadius = 4f;
        private const float DragPixels = 6f;
        private static readonly float2 DuplicateOffset = new(2f, -2f);
        // A unit ring's side, in metres.
        private const float RingSide = 1.5f;
        // How long an edit waits for its answer, and its new ids for their
        // replicas, which come after the answer.
        private const float AnswerSeconds = 2f;
        // How near the moved replicas' centre comes to the held gizmo before
        // it follows them again: a building's grid snap moves it less.
        private const float MovedReach = .75f;

        private readonly C3ClientSession client;
        private readonly C3GroundProjection projection;
        private readonly UnitControlView unitControl;
        private readonly C3MoveOrderFeedback feedback;
        private readonly HashSet<ulong> selected = new();
        // The selection at the press, which a Shift box adds to.
        private readonly HashSet<ulong> pressSelected = new();
        private bool pressHadGround;
        private bool balloonDrag;
        private float2? balloonPlanePress;
        private float2 balloonPlaneMin, balloonPlaneMax;
        private readonly HashSet<PlayerSlotId> pressStarts = new();
        // The live box's last pointer, Shift and camera: it picks again only when one changes.
        private (Vector2, bool, Vector3, Quaternion) boxedAt;
        private readonly List<C3WallGhostPiece> ghosts = new();
        private bool active;
        private bool pressed;
        private bool moving;
        private bool boxing;
        private Vector2 pressScreen;
        // The press's point on the ground: a screen shape starts where it shows
        // now, so the camera moving under a drag keeps it there, as the game's box.
        private Vector3 pressPoint;
        private float2 pressGround;
        private float2 offset;
        private float pressAlong;
        private float turn;
        private C3EditorGizmo.Handle handle;
        // The selection's centre, held through a gizmo drag.
        private float3? pivot;
        // Where an applied move left the gizmo, held until the moved
        // replicas arrive: for a few frames they are gone, then respawned at
        // their old pose.
        private float3? moved;
        private C3EditorGizmo? gizmo;
        private readonly HashSet<Entity> balloonOutlines = new();
        private (int Frame, Camera Camera, C3EditorGizmo.Handle Hover) balloonGizmo;
        private float3? drawnBalloonGizmo;
        private float answerDue;
        private float replicasDue;
        // A gesture takes one starting pose; only its presentation is moved
        // until authority replaces the edited objects.
        private readonly List<(Entity Entity, LocalTransform Pose)> shifted = new();
        // An applied move's old replicas, marked until the new ones draw.
        private readonly List<Entity> standing = new();
        // Where the start tool's ghost stands, under the pointer.
        private float2? startGhost;
        internal float2? StartGhost => startGhost;
        // The ground under the pointer this frame, off the HUD.
        internal Vector3? Pointer { get; private set; }
        // Selected scenery's outline materials (C3EditorOutline.shader), by the model's.
        private readonly Dictionary<Material, (Material Mask, Material Line)> outlineMaterials = new();
        // The outline's shifts each way. The mask is the shape grown by its
        // width, which closes the gaps between leaves; the line lies past it.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Vector4[] OutlineShifts =
        {
            new(1, 0), new(-1, 0), new(0, 1), new(0, -1), new(0.7f, 0.7f), new(-0.7f, 0.7f), new(0.7f, -0.7f), new(-0.7f, -0.7f)
        };
        private MaterialPropertyBlock[]? outlineShifts;
        internal event Action<Entity, Mesh, Matrix4x4>? BalloonOutlineDrawn;

        private readonly C3Runtime.C3Process process;
        private readonly C3ClientReplicationReceiveSystem replication;
        private readonly C3ReplicaBalloonSystem? balloons;
        private readonly C3UI.C3UiScale uiScale;
        private readonly C3UI.C3HotkeyInput hotkeys;

        public C3EditorObjectTool(C3Runtime.C3Process process, C3ClientSession client,
            C3GroundProjection projection, UnitControlView unitControl, C3MoveOrderFeedback feedback)
        {
            this.process = process;
            uiScale = process.UiScale;
            hotkeys = process.Hotkeys;
            this.client = client;
            this.projection = projection;
            this.unitControl = unitControl;
            this.feedback = feedback;
            replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            replication.ReplicaRespawningInPlace += OnReplicaRespawning;
            balloons = client.World.GetExistingSystemManaged<C3ReplicaBalloonSystem>();
            if (balloons != null) balloons.PosesBaked += DrawBalloonSelection;
            client.Editing.ObjectsEdited += OnEdited;
            client.Editing.PlacementReplied += OnPlaced;
        }

        public IReadOnlyCollection<ulong> Selected => selected;

        // Starts are editor objects too: selected, moved by the gizmo and
        // deleted as the others, kept apart for they are no world objects.
        private readonly HashSet<PlayerSlotId> selectedStarts = new();
        internal IReadOnlyCollection<PlayerSlotId> SelectedStarts => selectedStarts;
        // A start's reach for a click, in pixels.
        private const float StartPixels = 24f;

        private void Deselect()
        {
            selected.Clear();
            selectedStarts.Clear();
            drawnBalloonGizmo = null;
        }

        // The start drawn nearest the pointer, within reach.
        private PlayerSlotId? StartAt(Camera camera, Vector2 screen)
        {
            PlayerSlotId? nearest = null;
            float closest = StartPixels;
            foreach (PlayerSlotId side in client.Editing.Starts.Keys)
            {
                Vector3 shown = camera.WorldToScreenPoint(StartPoint(side)!.Value);
                float distance = Vector2.Distance(shown, screen);
                if (shown.z <= 0f || distance >= closest) continue;
                closest = distance;
                nearest = side;
            }
            return nearest;
        }

        // A start where the held drag takes it: about the gizmo's centre, then shifted.
        private float2 Dragged(float2 at, float2? around)
        {
            if (around is { } centre)
                at = centre + math.rotate(quaternion.RotateY(math.radians(turn)), new float3(at.x - centre.x, 0f, at.y - centre.y)).xz;
            return at + offset;
        }

        internal void ChangeOwner(PlayerSlotId owner)
        {
            if (client.IsEditorMode && selected.Count != 0)
                Send(() => client.Editing.ChangeOwner(selected, owner));
        }

        // Selects these objects, as a box over them would; their replicas
        // may come after.
        internal void Select(IEnumerable<ulong> ids)
        {
            selected.Clear();
            selected.UnionWith(ids);
            replicasDue = Time.realtimeSinceStartup + AnswerSeconds;
        }

        // Escape drops the selection first.
        public bool CancelOnEscape()
        {
            if (active && client.Editing.PlacingStart != null)
            {
                client.Editing.PlacingStart = null;
                return true;
            }
            if (!active || selected.Count + selectedStarts.Count == 0) return false;
            Deselect();
            return true;
        }

        // Takes the frame's input while the tools are on.
        public bool Process(Camera? camera)
        {
            if (!client.Editing.Tools || !client.Editing.Available)
            {
                if (active)
                {
                    active = false;
                    pressed = moving = boxing = false;
                    handle = C3EditorGizmo.Handle.None;
                    offset = 0f;
                    turn = 0f;
                    Restore();
                    Deselect();
                    feedback.HideWallPreview();
                    Markers()?.Clear();
                    feedback.HideSelectionShape();
                    rectangle?.Hide();
                    Pointer = null;
                    client.Editing.PlacingStart = null;
                    feedback.ShowStartPoints(Array.Empty<(Vector2, Color)>());
                    feedback.ShowCursor(null);
                    if (camera != null && camera.GetComponent<C3TerrainCameraController>() is { } controller) controller.Home = null;
                    unitControl.HasPlacementTool = client.Editing.PlacementDefinition.HasValue;
                }
                return false;
            }
            active = true;
            // Home goes to the controlled side's start.
            if (camera != null && camera.GetComponent<C3TerrainCameraController>() is { } cameraController)
                cameraController.Home ??= () => StartPoint(client.PrimarySlot);
            // Keeps the game's selection gestures off (UnitControlView.IsSelectionInputBlocked).
            unitControl.HasPlacementTool = true;
            Mouse? mouse = Mouse.current;
            Keyboard? keyboard = Keyboard.current;
            if (mouse == null || camera == null) return true;
            Vector2 screen = mouse.position.ReadValue();
            Vector3 point = default;
            bool overViewport = !unitControl.IsWorldInputBlocked(screen);
            bool overWorld = overViewport && projection.TryProject(camera, screen, out point);
            Pointer = overWorld ? point : null;
            float2 ground = overWorld ? new float2(point.x, point.z) : pressGround + offset;
            bool waiting = Time.realtimeSinceStartup < answerDue;
            startGhost = null;
            if (client.Editing.PlacingStart is { } placing && !pressed)
            {
                if (mouse.rightButton.wasPressedThisFrame) client.Editing.PlacingStart = null;
                // One use: the click places the side's start and ends the tool.
                else if (mouse.leftButton.wasPressedThisFrame && overWorld)
                {
                    client.Editing.EditStarts(new[] { (placing, (float2?)ground) });
                    client.Editing.PlacingStart = null;
                }
                // Its ghost follows the pointer.
                else if (overWorld) startGhost = ground;
                ShowGhosts();
                return true;
            }
            // No answer came: what the client moved goes back.
            if (!waiting && !pressed) Restore();
            if (!waiting) Keys(keyboard, ground, overWorld);
            if (!pressed)
            {
                pivot = client.Editing.Pivot switch
                {
                    C3PivotMode.Active when Rendered(picked) is { } last => last,
                    C3PivotMode.Cursor when cursor is { } placed => placed,
                    _ => Centre()
                };
                if (client.Editing.Pivot == C3PivotMode.Cursor && cursor != null) moved = null;
                else if (moved is { } held && Time.realtimeSinceStartup < replicasDue &&
                    (pivot is not { } centre || math.distance(held.xz, centre.xz) > MovedReach)) pivot = held;
                else moved = null;
            }
            // A right-click places the cursor and does nothing else: orders
            // are the game's, and a click on open ground deselects.
            if (mouse.rightButton.wasPressedThisFrame && !pressed && overWorld) cursor = point;
            bool aiming = mouse.leftButton.wasPressedThisFrame && overViewport;
            bool free = aiming && keyboard?.shiftKey.isPressed != true && !waiting;
            C3EditorGizmo.Handle hitHandle = free ? HandleAt(camera, screen) : C3EditorGizmo.Handle.None;
            ulong? hit = aiming && hitHandle == C3EditorGizmo.Handle.None ? Pick(camera, screen, overWorld ? ground : null) : null;
            if (aiming && (overWorld || hit.HasValue || hitHandle != C3EditorGizmo.Handle.None))
            {
                pressed = true;
                pressScreen = screen;
                pressPoint = point;
                pressGround = ground;
                pressHadGround = overWorld;
                offset = 0f;
                turn = 0f;
                // Not while an edit waits: its moved replicas are not settled.
                // The gizmo's handles come first, as Unity's do; elsewhere a
                // selected object under the pointer carries the selection freely.
                handle = hitHandle;
                moving = handle != C3EditorGizmo.Handle.None || hit is ulong id && selected.Contains(id) && free ||
                    free && StartAt(camera, screen) is { } start && selectedStarts.Contains(start);
                if (handle is C3EditorGizmo.Handle.X or C3EditorGizmo.Handle.Z)
                    pressAlong = Along(camera.ScreenPointToRay(screen), handle) ?? 0f;
                balloonDrag = false;
                balloonPlanePress = null;
                if (moving)
                {
                    Take();
                    if (handle is C3EditorGizmo.Handle.None or C3EditorGizmo.Handle.Plane or C3EditorGizmo.Handle.Turn &&
                        pivot is { } centre)
                        BeginBalloonPlane(camera.ScreenPointToRay(screen), centre);
                }
                boxing = false;
                pressSelected.Clear();
                pressSelected.UnionWith(selected);
                pressStarts.Clear();
                pressStarts.UnionWith(selectedStarts);
                boxedAt = default;
                lasso.Clear();
                lasso.Add(point);
                shapeEnd = ground;
            }
            else if (pressed && mouse.leftButton.isPressed)
            {
                if (moving)
                {
                    if (handle == C3EditorGizmo.Handle.Turn)
                    {
                        float2? at = balloonDrag
                            ? (overViewport ? OnPlane(camera.ScreenPointToRay(screen), pivot!.Value.y) : null)
                            : (overWorld ? ground : null);
                        if (at is { } to)
                        {
                            float2 from = balloonDrag ? balloonPlanePress ??= to : pressGround;
                            float by = Yaw(to - pivot!.Value.xz) - Yaw(from - pivot.Value.xz);
                            turn = (by % 360f + 540f) % 360f - 180f;
                        }
                    }
                    else if (balloonDrag)
                    {
                        if (overViewport && OnPlane(camera.ScreenPointToRay(screen), pivot!.Value.y) is { } at)
                        {
                            float2 start = balloonPlanePress ??= at;
                            offset = ClampBalloonOffset(at - start, balloonPlaneMin, balloonPlaneMax);
                        }
                    }
                    else if (handle is not (C3EditorGizmo.Handle.X or C3EditorGizmo.Handle.Z)) offset = ground - pressGround;
                    // An arrow moves along its axis to where the pointer's ray passes nearest it.
                    else if (Along(camera.ScreenPointToRay(screen), handle) is float along)
                        offset = C3EditorGizmo.Axis(handle).xz * (along - pressAlong);
                    Drag(offset, turn, handle != C3EditorGizmo.Handle.Turn && Copying(keyboard), Around());
                }
                else boxing |= (screen - pressScreen).magnitude > DragPixels;
                if (overWorld) shapeEnd = ground;
                // The pointer's spot on the ground, past the map too, for the lasso.
                if (boxing && client.Editing.SelectionShape == C3SelectionShape.Lasso)
                {
                    Vector3? at = WorldShape ? new Vector3(shapeEnd.x, 0f, shapeEnd.y)
                        : projection.TryProject(camera, screen, out Vector3 beyond, beyondMap: true) ? beyond : (Vector3?)null;
                    if (at is { } next && (WorldShape
                            ? math.distance(((float3)lasso[^1]).xz, shapeEnd) >= LassoStep
                            : Vector2.Distance(camera.WorldToScreenPoint(lasso[^1]), screen) >= LassoStepPixels))
                        lasso.Add(next);
                }
                if (boxing)
                {
                    ShowShape(camera, screen);
                    // As the game's box, the selection follows the drag.
                    bool adding = keyboard?.shiftKey.isPressed == true;
                    var boxAt = (screen, adding, camera.transform.position, camera.transform.rotation);
                    if (boxAt != boxedAt) Box(camera, screen, adding);
                    boxedAt = boxAt;
                }
            }
            else if (pressed)
            {
                pressed = false;
                bool append = keyboard?.shiftKey.isPressed == true;
                bool changed = math.lengthsq(offset) > 0.0001f || math.abs(turn) > 0.01f;
                if (moving && changed && !waiting && handle != C3EditorGizmo.Handle.Turn && Copying(keyboard))
                {
                    Restore();
                    feedback.Settle(ghosts);
                    Send(() => client.Editing.Duplicate(selected, offset));
                }
                else if (moving && changed && !waiting)
                {
                    moved = GizmoAt;
                    if (selected.Count != 0) Send(() => client.Editing.Move(selected, offset, turn, Around()));
                    float2? around = Around();
                    client.Editing.EditStarts(selectedStarts.Where(client.Editing.Starts.ContainsKey)
                        .Select(side => (side, (float2?)Dragged(client.Editing.Starts[side], around))).ToList());
                }
                else if (moving) Restore();
                else if (boxing) Box(camera, screen, append);
                else if (StartAt(camera, pressScreen) is { } start)
                {
                    if (!append) Deselect();
                    if (!selectedStarts.Remove(start) || !append) selectedStarts.Add(start);
                }
                else Click(Pick(camera, pressScreen, pressHadGround ? pressGround : null), append);
                moving = boxing = false;
                lasso.Clear();
                handle = C3EditorGizmo.Handle.None;
                // The gizmo stands where it was dropped from this frame on.
                if (moved is { } dropped) pivot = dropped;
                offset = 0f;
                turn = 0f;
                feedback.HideSelectionShape();
                rectangle?.Hide();
            }
            ShowGhosts();
            DrawGizmo(camera, pressed ? handle : HandleAt(camera, screen));
            return true;
        }

        internal float3? Pivot => pivot;

        // The editor's cursor: a spot on the ground the Cursor pivot turns and
        // mirrors about. It stays until placed again, whatever is selected.
        private float3? cursor;
        internal float3? Cursor => cursor;

        // Where the gizmo is drawn: a held drag carries it.
        internal float3? GizmoAt => drawnBalloonGizmo ?? (pivot + new float3(offset.x, 0f, offset.y));

        internal float GizmoLength(Camera camera) => pivot is { } at ? C3EditorGizmo.Length(camera, at) : 0f;

        // The selection's drawn centre.
        private float3? Centre(bool dragStarts = false)
        {
            EntityManager entities = client.World.EntityManager;
            var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            float3 sum = 0f;
            int count = 0;
            foreach (PlayerSlotId side in selectedStarts)
                if (StartPoint(side) is { } start)
                {
                    if (dragStarts)
                    {
                        float2 at = Dragged(new float2(start.x, start.z), Around());
                        start = new Vector3(at.x, projection.Height(at.x, at.y), at.y);
                    }
                    sum += (float3)start;
                    count++;
                }
            foreach (ulong id in selected)
                if (replication.TryGetReplicaEntity(id, out Entity entity) && entities.HasComponent<LocalTransform>(entity))
                {
                    sum += SelectionPoint(entities, entity);
                    count++;
                }
            return count == 0 ? null : sum / count;
        }

        internal C3EditorGizmo.Handle HandleAt(Camera camera, Vector2 screen) =>
            pivot is { } at && selected.Count + selectedStarts.Count != 0 ? C3EditorGizmo.At(camera, at, screen) : C3EditorGizmo.Handle.None;

        private void DrawGizmo(Camera camera, C3EditorGizmo.Handle hover)
        {
            drawnBalloonGizmo = null;
            if (pivot is not { } centre || selected.Count + selectedStarts.Count == 0) return;
            if (balloonOutlines.Count != 0 && (client.Editing.Pivot != C3PivotMode.Cursor || cursor == null) &&
                !(pressed && moving && handle != C3EditorGizmo.Handle.Turn && Copying(Keyboard.current)))
            {
                balloonGizmo = (Time.frameCount, camera, hover);
                return;
            }
            ShowGizmo(camera, hover, centre + new float3(offset.x, 0f, offset.y));
        }

        private void ShowGizmo(Camera camera, C3EditorGizmo.Handle hover, float3 at)
        {
            C3EditorGizmo.Handle held = pressed && moving ? handle : C3EditorGizmo.Handle.None;
            float2 from = balloonPlanePress ?? pressGround;
            (gizmo ??= new C3EditorGizmo()).Show(camera, at, hover, held, Yaw(from - pivot!.Value.xz), turn);
        }

        // The canopy mesh and its transform are ready together only after the morph bake.
        private void DrawBalloonSelection()
        {
            if (ShownFrame != Time.frameCount) return;
            if (balloonGizmo.Frame == Time.frameCount && balloonGizmo.Camera != null)
            {
                drawnBalloonGizmo = (client.Editing.Pivot == C3PivotMode.Active ? Rendered(picked) : null) ??
                    Centre(dragStarts: pressed && moving);
                if (GizmoAt is { } at) ShowGizmo(balloonGizmo.Camera, balloonGizmo.Hover, at);
            }
            foreach (Entity entity in balloonOutlines)
                if (client.World.EntityManager.Exists(entity)) Outline(entity, balloon: true);
        }

        // The ring turns the selection about its centre, as Unity's pivot does.
        private float2? Around() =>
            handle == C3EditorGizmo.Handle.Turn && client.Editing.Pivot != C3PivotMode.Individual ? pivot?.xz : null;

        // The object picked last, while it stays selected: the Active pivot.
        private ulong? picked;

        private float3? Rendered(ulong? id)
        {
            var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            return id is ulong each && selected.Contains(each) && replication.TryGetReplicaEntity(each, out Entity entity) &&
                client.World.EntityManager.HasComponent<LocalTransform>(entity)
                ? SelectionPoint(client.World.EntityManager, entity)
                : null;
        }

        // The Edit menu's Mirror selection: about the pivot, each object about
        // itself with the Individual one.
        internal void Mirror(C3MirrorMode axis, bool copy)
        {
            if (selected.Count == 0 || pivot is not { } at || Time.realtimeSinceStartup < answerDue) return;
            float2? around = client.Editing.Pivot == C3PivotMode.Individual ? null : at.xz;
            Send(() => client.Editing.MirrorObjects(selected, axis, around, copy));
        }

        // How far along the handle's axis, from the gizmo's centre, the ray
        // passes nearest it; null for a ray along the axis.
        private float? Along(Ray ray, C3EditorGizmo.Handle axisHandle)
        {
            if (pivot is not { } at) return null;
            float3 axis = C3EditorGizmo.Axis(axisHandle), direction = ray.direction, from = (float3)ray.origin - at;
            float facing = math.dot(axis, direction), across = 1f - facing * facing;
            if (across < 1e-5f) return null;
            return (math.dot(axis, from) - facing * math.dot(direction, from)) / across;
        }

        // Gameplay yaw, in Unity degrees, of a direction on the ground.
        private static float Yaw(float2 direction) => math.degrees(math.atan2(direction.x, direction.y));

        // Not while a text field (a cheats stock box) has the keyboard.
        private void Keys(Keyboard? keyboard, float2 ground, bool overWorld)
        {
            if (keyboard == null || unitControl.IsKeyboardInputBlocked) return;
            bool control = C3Runtime.C3ControlKey.EditChordHeld(keyboard, hotkeys.MacOS);
            C3UI.C3KeyboardLayout layout = hotkeys.Layout(keyboard);
            foreach (Key key in new[] { Key.Delete, Key.C, Key.X, Key.V, Key.D })
                if (keyboard[layout.Physical(key)].wasPressedThisFrame && (control || key == Key.Delete))
                {
                    Edit(key, ground, overWorld);
                    return;
                }
        }

        // The editor menu's Delete, Cut, Copy, Paste and Duplicate: a paste
        // lands at the screen's centre.
        internal void Edit(Key key)
        {
            Camera? camera = Camera.main;
            Vector3 point = default;
            bool overWorld = camera != null && projection.TryProject(camera, camera.pixelRect.center, out point);
            if (Time.realtimeSinceStartup >= answerDue) Edit(key, new float2(point.x, point.z), overWorld);
        }

        private void Edit(Key key, float2 ground, bool overWorld)
        {
            if (key == Key.Delete) DeleteSelection();
            else if (key == Key.C) client.Editing.Copy(selected);
            else if (key == Key.X && client.Editing.Copy(selected) != 0)
            {
                Send(() => client.Editing.Delete(selected));
                selected.Clear();
            }
            else if (key == Key.V && overWorld) Send(() => client.Editing.Paste(ground));
            else if (key == Key.D) Send(() => client.Editing.Duplicate(selected, DuplicateOffset));
        }

        // Delete: the selected objects and starts go.
        public void DeleteSelection()
        {
            if (selected.Count + selectedStarts.Count == 0) return;
            if (selected.Count != 0) Send(() => client.Editing.Delete(selected));
            client.Editing.EditStarts(selectedStarts.Select(side => (side, (float2?)null)).ToList());
            Deselect();
        }

        // Ctrl+Z and Ctrl+Y, whichever tool window has the map (a brush or a
        // placement takes the frame before Process), but not while a text
        // field has the keyboard.
        public void History()
        {
            Keyboard? keyboard = Keyboard.current;
            if (!client.Editing.Tools || !client.Editing.Available || keyboard == null || unitControl.IsKeyboardInputBlocked ||
                !C3Runtime.C3ControlKey.EditChordHeld(keyboard, hotkeys.MacOS)) return;
            C3UI.C3KeyboardLayout layout = hotkeys.Layout(keyboard);
            if (keyboard[layout.Physical(Key.Z)].wasPressedThisFrame) Send(client.Editing.Undo);
            else if (keyboard[layout.Physical(Key.Y)].wasPressedThisFrame) Send(client.Editing.Redo);
        }

        // Alt+drag leaves the objects and drops copies, as Ctrl+D does.
        private static bool Copying(Keyboard? keyboard) => keyboard?.altKey.isPressed == true;

        // The selected replicas as they stand, for a drag or turn to move on
        // the client at once. The server's new ones replace them; a refusal
        // puts them back.
        private void Take()
        {
            EntityManager entities = client.World.EntityManager;
            var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            Restore();
            standing.Clear();
            foreach (ulong id in selected)
                if (replication.TryGetReplicaEntity(id, out Entity entity) && entities.HasComponent<C3NetworkPose>(entity))
                    shifted.Add((entity, entities.GetComponentData<LocalTransform>(entity)));
        }

        private void BeginBalloonPlane(Ray ray, float3 centre)
        {
            EntityManager entities = client.World.EntityManager;
            float2 halfMap = new float2(projection.Heightmap.Width, projection.Heightmap.Height) * .5f;
            float2 minimum = float.MinValue, maximum = float.MaxValue;
            foreach ((Entity entity, LocalTransform pose) in shifted)
            {
                if (!entities.HasComponent<C3Balloon>(entity)) continue;
                float2 low = pose.Position.xz, high = pose.Position.xz;
                if (BalloonBounds(entities, entity) is { } canopy)
                {
                    low = math.min(low, ((float3)canopy.min).xz);
                    high = math.max(high, ((float3)canopy.max).xz);
                }
                minimum = math.max(minimum, -halfMap - low);
                maximum = math.min(maximum, halfMap - high);
            }
            if (minimum.x == float.MinValue) return;
            balloonDrag = true;
            balloonPlanePress = OnPlane(ray, centre.y);
            balloonPlaneMin = minimum;
            balloonPlaneMax = maximum;
        }

        // A shared shift cannot fit canopies that overhang opposite edges.
        // Keep that axis still and allow the remaining axis to move.
        internal static float2 ClampBalloonOffset(float2 offset, float2 minimum, float2 maximum) =>
            math.select(float2.zero, math.clamp(offset, minimum, maximum), minimum <= maximum);

        private static float2? OnPlane(Ray ray, float height)
        {
            var plane = new Plane(Vector3.up, new Vector3(0f, height, 0f));
            return plane.Raycast(ray, out float distance) ? ((float3)ray.GetPoint(distance)).xz : null;
        }

        // Where an object stands at a point: scenery as its kind does
        // (C3CombatMath.StandHeight, as its move stands it), others on the drawn surface.
        private float StandHeight(EntityManager entities, Entity entity, float2 at)
        {
            if (entities.HasComponent<C3UnitNavigationTraversal>(entity) &&
                entities.GetComponentData<C3UnitNavigationTraversal>(entity).Kind == C3NavigationTraversalKind.Water)
                return client.Editing.ShipHeight(at);
            if (entities.GetComponentData<WorldEntityType>(entity).Kind != WorldObjectKind.Environment) return projection.Height(at.x, at.y);
            string content = client.Bootstrap!.Catalog.Content(entities.GetComponentData<WorldContentReference>(entity).Id).Value;
            return client.Editing.StandHeight(content[(content.LastIndexOf('/') + 1)..], at);
        }

        // The taken replicas moved by the offset and turn; a copy leaves them.
        private void Drag(float2 by, float turn, bool copying, float2? around)
        {
            EntityManager entities = client.World.EntityManager;
            foreach ((Entity entity, LocalTransform pose) in shifted)
            {
                if (!IsReplica(entities, entity)) continue;
                if (copying)
                {
                    ClearPreview(entities, entity);
                    continue;
                }
                float3 at = pose.Position + new float3(by.x, 0f, by.y);
                if (around is { } centre)
                    at.xz = centre + math.rotate(quaternion.RotateY(math.radians(turn)), new float3(at.x - centre.x, 0f, at.z - centre.y)).xz;
                bool building = entities.GetComponentData<WorldEntityType>(entity).Kind == WorldObjectKind.Building;
                if (entities.HasComponent<C3WallPiece>(entity))
                {
                    float2 cell = C3WallLayout.UnityCenter(C3WallLayout.WallCellAt(at.xz));
                    at.xz = cell;
                }
                else if (building) at.xz = C3ConstructionPlacement.SnapGround(at.xz);
                at.y = StandHeight(entities, entity, at.xz);
                // A building turns by the nearest quarter turn, as the move turns
                // it (C3ObjectEditAuthority.MoveEdit).
                float turnBy = !building ? turn : Turns(entities, entity) ? C3BuildingTurn.Nearest(turn) * 90f : 0f;
                quaternion rotation = math.mul(quaternion.RotateY(math.radians(turnBy)), pose.Rotation);
                if (entities.HasComponent<C3ResourceDeposit>(entity))
                {
                    float3 facing = math.mul(rotation, math.forward());
                    string content = client.Bootstrap!.Catalog.Content(entities.GetComponentData<WorldContentReference>(entity).Id).Value;
                    (float2 position, float yaw) = client.Editing.DepositPose(content[(content.LastIndexOf('/') + 1)..],
                        at.xz, math.degrees(math.atan2(facing.x, facing.z)));
                    at = new float3(position.x, StandHeight(entities, entity, position), position.y);
                    rotation = quaternion.RotateY(math.radians(yaw));
                }
                Stand(entities, entity, at, rotation);
            }
        }

        private static bool Turns(EntityManager entities, Entity entity) =>
            entities.HasComponent<C3NationUnitIndex>(entity) && C3WorldCatalogAccess.Get(entities) is var catalogs &&
            C3ObjectPalette.Turns(catalogs, catalogs.NationUnits.DefinitionAt(entities.GetComponentData<C3NationUnitIndex>(entity)));

        // The taken replicas back where they stood.
        private void Restore()
        {
            EntityManager entities = client.World.EntityManager;
            foreach ((Entity entity, LocalTransform _) in shifted) ClearPreview(entities, entity);
            shifted.Clear();
        }

        private void Stand(EntityManager entities, Entity entity, float3 at, quaternion rotation)
        {
            if (!entities.HasComponent<C3EntitiesGraphicsBinding>(entity)) return;
            float scale = entities.GetComponentData<LocalTransform>(entity).Scale;
            C3EntitiesGraphicsBinding binding = entities.GetComponentData<C3EntitiesGraphicsBinding>(entity);
            binding.SetPreview(LocalTransform.FromPositionRotationScale(at, rotation, scale));
            entities.SetComponentData(entity, binding);
            C3PresentationDirtyQueueCommands.EnqueueTransform(client.World, entities, entity);
        }

        private void ClearPreview(EntityManager entities, Entity entity)
        {
            if (!entities.Exists(entity) || !entities.HasComponent<C3EntitiesGraphicsBinding>(entity)) return;
            C3EntitiesGraphicsBinding binding = entities.GetComponentData<C3EntitiesGraphicsBinding>(entity);
            binding.ClearPreview();
            entities.SetComponentData(entity, binding);
            C3PresentationDirtyQueueCommands.EnqueueTransform(client.World, entities, entity);
        }

        private void OnReplicaRespawning(Entity entity) => ClearPreview(client.World.EntityManager, entity);

        // An edit asked waits for its answer before the next. A local
        // server answers within the send, so the wait starts before it.
        private void Send(Func<bool> edit)
        {
            answerDue = Time.realtimeSinceStartup + AnswerSeconds;
            if (edit()) return;
            answerDue = 0f;
            moved = null;
            Restore();
        }

        // A side's start on the ground, for the camera to go to.
        internal Vector3? StartPoint(PlayerSlotId side) => client.Editing.Starts.TryGetValue(side, out float2 at)
            ? new Vector3(at.x, projection.Height(at.x, at.y), at.y) : null;

        internal void JumpToStart(PlayerSlotId side)
        {
            if (StartPoint(side) is { } at && Camera.main?.GetComponent<C3TerrainCameraController>() is { } controller)
                controller.CenterOnWorldPoint(at, int.MaxValue, int.MaxValue, smooth: true);
        }

        private Color StartColor(PlayerSlotId side) =>
            C3PlayerColors.In(C3InterfaceData.Of(process, client.World.EntityManager).PlayerColors,
                client.Bootstrap?.Blueprint.Participants.FirstOrDefault(each => each.SlotId == side)?.Color ?? 0);

        // Shift+wheel turns a placement ghost; a tilted wheel or trackpad may
        // scroll sideways. Null without a turn.
        internal static float? Turn(Mouse mouse, Camera camera)
        {
            Vector2 wheel = mouse.scroll.ReadValue();
            float scroll = Mathf.Abs(wheel.y) >= Mathf.Abs(wheel.x) ? wheel.y : wheel.x;
            if (Mathf.Abs(scroll) <= 0.01f) return null;
            camera.GetComponent<C3TerrainCameraController>()?.ConsumeMouseWheel();
            return Mathf.Sign(scroll) * TurnStep;
        }

        // A move, paste, placement or undo selects what it left.
        private void OnEdited(C3ObjectEditReply reply)
        {
            answerDue = 0f;
            // Moved ones stand in, marked, until the server's replicas come.
            if (reply.Applied)
            {
                foreach ((Entity entity, LocalTransform _) in shifted) standing.Add(entity);
                shifted.Clear();
            }
            else
            {
                moved = null;
                Restore();
            }
            // A placement tool may hold every frame since the tools came on.
            if (!client.Editing.Tools || !reply.Applied) return;
            Select(reply.Ids);
        }

        // A palette placement selects what it placed, as an edit does.
        private void OnPlaced(C3ObjectPlacementReply reply)
        {
            if (!client.Editing.Tools || reply.Result != C3ObjectPlacementResult.Placed) return;
            Select(reply.EntityIds);
        }

        private void Click(ulong? hit, bool append)
        {
            if (!append) Deselect();
            if (hit is not ulong id) return;
            if (append && selected.Contains(id)) selected.ExceptWith(Bridges(new[] { id }));
            else
            {
                selected.UnionWith(Bridges(new[] { id }));
                picked = id;
            }
        }


        // The objects, with every piece of each bridge one is a piece of: a
        // bridge is selected whole (C3Bridge.Bridges).
        private HashSet<ulong> Bridges(IEnumerable<ulong> objects)
        {
            var whole = new HashSet<ulong>(objects);
            EntityManager entities = client.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldContentReference>(), ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<WorldEntityIdentity> ids = query.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            using NativeArray<WorldContentReference> contents = query.ToComponentDataArray<WorldContentReference>(Allocator.Temp);
            using NativeArray<LocalTransform> poses = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            C3BridgeRules rules = C3WorldCatalogAccess.Get(entities).Rules.Bridge;
            var pieces = new List<(ulong Id, float2 Position, float Yaw)>();
            for (int index = 0; index < ids.Length; index++)
                if (rules.IsPiece(client.Bootstrap!.Catalog.Content(contents[index].Id).Value.Split('/')[^1]))
                {
                    float3 forward = math.mul(poses[index].Rotation, new float3(0f, 0f, 1f));
                    pieces.Add((ids[index].Id.Value, poses[index].Position.xz, math.degrees(math.atan2(forward.x, forward.z))));
                }
            if (!pieces.Any(piece => whole.Contains(piece.Id))) return whole;
            int[] bridge = C3Bridge.Bridges(rules, pieces.Select(piece => (piece.Position, piece.Yaw)).ToList());
            var touched = new HashSet<int>(Enumerable.Range(0, pieces.Count).Where(index => whole.Contains(pieces[index].Id))
                .Select(index => bridge[index]));
            for (int index = 0; index < pieces.Count; index++)
                if (touched.Contains(bridge[index])) whole.Add(pieces[index].Id);
            return whole;
        }

        // Screen shapes pick what shows inside them; World ones, what stands
        // inside them on the ground (C3SelectionSpace).
        private bool WorldShape => client.Editing.SelectionSpace == C3SelectionSpace.World;

        // The drag's shape, from the press to the pointer: a box (on the
        // ground, along the world's axes), a circle about the press, or the
        // lasso.
        private void Box(Camera camera, Vector2 screen, bool append)
        {
            Deselect();
            if (append)
            {
                selected.UnionWith(pressSelected);
                selectedStarts.UnionWith(pressStarts);
            }
            bool world = WorldShape;
            Vector2 from = ShapeStart(camera), to = world ? shapeEnd : screen;
            List<Vector2> path = Lasso(camera);
            Rect area = Rect.MinMaxRect(Mathf.Min(from.x, to.x), Mathf.Min(from.y, to.y),
                Mathf.Max(from.x, to.x), Mathf.Max(from.y, to.y));
            float radius = Vector2.Distance(from, to);
            Func<Vector2, bool> inside = client.Editing.SelectionShape switch
            {
                C3SelectionShape.Lasso => point => Inside(path, point),
                C3SelectionShape.Circle => point => Vector2.Distance(point, from) <= radius,
                _ => point => area.Contains(point)
            };
            bool Picks(float3 position) => world ? inside(position.xz)
                : camera.WorldToScreenPoint(position) is { z: > 0f } shown && inside(shown);
            foreach (PlayerSlotId side in client.Editing.Starts.Keys)
                if (Picks(StartPoint(side)!.Value)) selectedStarts.Add(side);
            foreach ((ulong id, Entity _, float3 position, _) in Objects())
                if (Picks(position)) selected.Add(id);
            selected.UnionWith(Bridges(selected));
        }

        // The lasso's path, on the screen or the ground, closed back to its
        // first point.
        private readonly List<Vector3> lasso = new();
        private const float LassoStep = .5f;
        private const float LassoStepPixels = 4f;
        private C3SelectionRectangleOverlay? rectangle;
        // The ground under the drag's pointer, kept while it is off the world.
        private float2 shapeEnd;

        private Vector2 ShapeStart(Camera camera) => WorldShape ? (Vector2)pressGround : (Vector2)camera.WorldToScreenPoint(pressPoint);

        private List<Vector2> Lasso(Camera camera) =>
            lasso.Select(at => WorldShape ? new Vector2(at.x, at.z) : (Vector2)camera.WorldToScreenPoint(at)).ToList();

        private static bool Inside(IReadOnlyList<Vector2> polygon, Vector2 point)
        {
            bool inside = false;
            for (int index = 0, previous = polygon.Count - 1; index < polygon.Count; previous = index++)
            {
                Vector2 a = polygon[index], b = polygon[previous];
                if ((a.y > point.y) != (b.y > point.y) && point.x < (b.x - a.x) * (point.y - a.y) / (b.y - a.y) + a.x)
                    inside = !inside;
            }
            return inside;
        }

        // The drag's shape: on the screen, the game's rectangle or a HUD line;
        // on the ground, a thin line drawn as a placement footprint is.
        private void ShowShape(Camera camera, Vector2 screen)
        {
            bool world = WorldShape;
            Vector2 from = ShapeStart(camera), to = world ? shapeEnd : screen;
            IReadOnlyList<Vector2>? outline = null;
            switch (client.Editing.SelectionShape)
            {
                case C3SelectionShape.Lasso:
                    outline = Lasso(camera);
                    break;
                case C3SelectionShape.Circle:
                    float radius = Vector2.Distance(from, to);
                    outline = Enumerable.Range(0, 48).Select(step =>
                        from + radius * new Vector2(Mathf.Cos(step * Mathf.PI / 24), Mathf.Sin(step * Mathf.PI / 24))).ToList();
                    break;
                default:
                    if (world) outline = new[] { from, new Vector2(to.x, from.y), to, new Vector2(from.x, to.y) };
                    break;
            }
            if (world)
            {
                feedback.ShowSelectionShape(outline!, Color.yellow);
                return;
            }
            rectangle ??= new C3SelectionRectangleOverlay(uiScale, unitControl, camera);
            if (outline == null) rectangle.Show(from, to);
            else rectangle.ShowOutline(outline);
        }

        // The object drawn under the pointer: the nearest whose drawn parts
        // the pointer's ray meets, or, failing that, one without drawn parts
        // by its spot on the ground.
        internal ulong? Pick(Camera camera, Vector2 screen, float2? ground)
        {
            EntityManager entities = client.World.EntityManager;
            Ray ray = camera.ScreenPointToRay(screen);
            ulong? hit = null, spot = null;
            float nearest = float.MaxValue, closest = 1f;
            foreach ((ulong id, Entity entity, float3 position, bool building) in Objects())
            {
                if (entities.HasComponent<C3Balloon>(entity))
                {
                    if (BalloonBounds(entities, entity) is { } airborne && airborne.IntersectRay(ray, out float distance) &&
                        distance < nearest)
                    {
                        nearest = distance;
                        hit = id;
                    }
                    continue;
                }
                if (Drawn(entities, entity) is { } bounds)
                {
                    if (bounds.IntersectRay(ray, out _) &&
                        C3SelectionPicker.TryEnterDrawn(entities, entity, null, ray.origin, ray.GetPoint(camera.farClipPlane),
                            out float entry) && entry * camera.farClipPlane < nearest)
                    {
                        nearest = entry * camera.farClipPlane;
                        hit = id;
                    }
                    continue;
                }
                if (ground is not { } at) continue;
                float reach = math.distance(position.xz, at) / (building ? BuildingPickRadius : PickRadius);
                if (reach < closest)
                {
                    closest = reach;
                    spot = id;
                }
            }
            return hit ?? spot;
        }

        private static Bounds? BalloonBounds(EntityManager entities, Entity entity)
        {
            if (!entities.HasBuffer<LinkedEntityGroup>(entity)) return null;
            foreach (LinkedEntityGroup link in entities.GetBuffer<LinkedEntityGroup>(entity, true))
            {
                Entity part = link.Value;
                if (!entities.HasComponent<C3RenderPart>(part) || entities.GetComponentData<C3RenderPart>(part).IsMain == 0 ||
                    !entities.HasComponent<RenderBounds>(part) || !entities.HasComponent<LocalToWorld>(part) ||
                    !entities.IsComponentEnabled<MaterialMeshInfo>(part) ||
                    entities.HasComponent<DisableRendering>(part)) continue;
                AABB bounds = AABB.Transform(entities.GetComponentData<LocalToWorld>(part).Value,
                    entities.GetComponentData<RenderBounds>(part).Value);
                return new Bounds(bounds.Center, bounds.Size);
            }
            return null;
        }

        private static float3 SelectionPoint(EntityManager entities, Entity entity) =>
            entities.HasComponent<C3Balloon>(entity) && BalloonBounds(entities, entity) is { } bounds
                ? (float3)bounds.center : RenderedPose(entities, entity).Position;

        // The bounds of the object's parts as Entities Graphics draws them.
        private static Bounds? Drawn(EntityManager entities, Entity entity)
        {
            if (!entities.HasBuffer<LinkedEntityGroup>(entity)) return null;
            Bounds? drawn = null;
            DynamicBuffer<LinkedEntityGroup> parts = entities.GetBuffer<LinkedEntityGroup>(entity, true);
            for (int index = 0; index < parts.Length; index++)
            {
                Entity part = parts[index].Value;
                if (!entities.HasComponent<Unity.Rendering.WorldRenderBounds>(part)) continue;
                var aabb = entities.GetComponentData<Unity.Rendering.WorldRenderBounds>(part).Value;
                var bounds = new Bounds(aabb.Center, aabb.Size);
                if (drawn is { } grown)
                {
                    grown.Encapsulate(bounds);
                    drawn = grown;
                }
                else drawn = bounds;
            }
            return drawn;
        }

        // Every unit, building and scenery object the replica holds.
        private IEnumerable<(ulong Id, Entity Entity, float3 Position, bool Building)> Objects()
        {
            EntityManager entities = client.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<WorldEntityType>());
            using NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp);
            var found = new List<(ulong, Entity, float3, bool)>(all.Length);
            foreach (Entity entity in all)
            {
                WorldObjectKind kind = entities.GetComponentData<WorldEntityType>(entity).Kind;
                if (kind is not (WorldObjectKind.Unit or WorldObjectKind.Building or WorldObjectKind.Environment) &&
                    !entities.HasComponent<C3Balloon>(entity)) continue;
                found.Add((entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value, entity,
                    SelectionPoint(entities, entity), kind == WorldObjectKind.Building));
            }
            return found;
        }

        // The selection's outlines and rings on a frame the tools take no input.
        internal void ShowSelection()
        {
            if (client.Editing.Tools && client.Editing.Available) ShowGhosts();
        }

        // The last frame the selection was drawn.
        internal int ShownFrame { get; private set; }

        // Rings under the selection; while Alt drags copies, their ghosts.
        private void ShowGhosts()
        {
            ShownFrame = Time.frameCount;
            balloonOutlines.Clear();
            // A held drag shows its starts where it takes them.
            selectedStarts.RemoveWhere(side => !client.Editing.Starts.ContainsKey(side));
            float2? around = Around();
            List<(Vector2, Color)> starts = client.Editing.Starts.Select(start => ((Vector2)(pressed && moving && selectedStarts.Contains(start.Key)
                ? Dragged(start.Value, around) : start.Value), StartColor(start.Key))).ToList();
            if (startGhost is { } ghost && client.Editing.PlacingStart is { } placing) starts.Add((ghost, StartColor(placing)));
            feedback.ShowStartPoints(starts);
            feedback.ShowCursor(cursor is { } placed ? placed.xz : null);
            ghosts.Clear();
            List<Matrix4x4>? markers = Markers();
            markers?.Clear();
            EntityManager entities = client.World.EntityManager;
            var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            var graphics = client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            NamedIdCatalog? catalog = client.Bootstrap?.Catalog;
            // The answer comes before its objects' replicas: they stay selected meanwhile.
            if (!pressed && Time.realtimeSinceStartup > replicasDue)
                selected.RemoveWhere(id => !replication.TryGetReplicaEntity(id, out _));
            bool copying = moving && math.lengthsq(offset) > 0.0001f && Copying(Keyboard.current);
            bool arriving = false;
            foreach (ulong id in selected)
            {
                if (catalog == null || !replication.TryGetReplicaEntity(id, out Entity entity) ||
                    !entities.HasComponent<WorldContentReference>(entity))
                {
                    arriving = true;
                    continue;
                }
                LocalTransform pose = entities.GetComponentData<LocalTransform>(entity);
                WorldObjectKind kind = entities.GetComponentData<WorldEntityType>(entity).Kind;
                Vector3 at = RenderedPose(entities, entity).Position;
                ContentKey content = catalog.Content(entities.GetComponentData<WorldContentReference>(entity).Id);
                float3 forward = math.mul(pose.Rotation, new float3(0, 0, 1));
                arriving |= !Mark(entities, entity, markers);
                if (!copying) continue;
                Vector3 copy = at + new Vector3(offset.x, 0f, offset.y);
                if (entities.HasComponent<C3WallPiece>(entity))
                {
                    float2 cell = C3WallLayout.UnityCenter(C3WallLayout.WallCellAt(new float2(copy.x, copy.z)));
                    copy = new Vector3(cell.x, copy.y, cell.y);
                }
                else if (kind == WorldObjectKind.Building)
                {
                    float2 cell = C3ConstructionPlacement.SnapGround(new float2(copy.x, copy.z));
                    copy = new Vector3(cell.x, copy.y, cell.y);
                }
                float yaw = math.degrees(math.atan2(forward.x, forward.z));
                if (entities.HasComponent<C3ResourceDeposit>(entity))
                {
                    (float2 position, float facing) = client.Editing.DepositPose(content.Value[(content.Value.LastIndexOf('/') + 1)..],
                        new float2(copy.x, copy.z), yaw);
                    copy = new Vector3(position.x, copy.y, position.y);
                    yaw = facing;
                }
                copy.y = StandHeight(entities, entity, new float2(copy.x, copy.z));
                ghosts.Add(new C3WallGhostPiece(graphics?.RequestPlacementPreview(content, kind, copy), copy, true,
                    yaw, unit: kind == WorldObjectKind.Unit,
                    ownPose: kind != WorldObjectKind.Building, content: content));
            }
            standing.RemoveAll(entity => !IsReplica(entities, entity));
            if (arriving)
                foreach (Entity entity in standing)
                    Mark(entities, entity, markers);
            if (ghosts.Count != 0) feedback.ShowWallPreview(ghosts);
            else if (feedback.ShownPieces == ghosts) feedback.HideWallPreview();
        }

        // A unit's ring; a building's, wall's or scenery object's outline; false
        // while the object is not drawn yet.
        private bool Mark(EntityManager entities, Entity entity, List<Matrix4x4>? markers)
        {
            if (entities.HasComponent<C3Balloon>(entity))
            {
                balloonOutlines.Add(entity);
                return entities.HasBuffer<LinkedEntityGroup>(entity);
            }
            WorldObjectKind kind = entities.GetComponentData<WorldEntityType>(entity).Kind;
            if (kind is WorldObjectKind.Environment or WorldObjectKind.Building || entities.HasComponent<C3WallPiece>(entity))
                return Outline(entity);
            Vector3 at = RenderedPose(entities, entity).Position;
            markers?.Add(Matrix4x4.TRS(at + Vector3.up * 0.005f, Quaternion.identity, new Vector3(RingSide, 1f, RingSide)));
            return true;
        }

        // A replica held across frames may have gone since. A destroyed
        // building's entity still exists for a frame or more, a husk of
        // cleanup components with none of its data; with safety checks off,
        // reading one reads freed memory.
        private static bool IsReplica(EntityManager entities, Entity entity) =>
            entities.HasComponent<WorldEntityType>(entity);

        private static LocalTransform RenderedPose(EntityManager entities, Entity entity)
        {
            LocalTransform pose = entities.GetComponentData<LocalTransform>(entity);
            return entities.HasComponent<C3EntitiesGraphicsBinding>(entity)
                ? entities.GetComponentData<C3EntitiesGraphicsBinding>(entity).GroundedTransform(pose)
                : pose;
        }

        // Draws the outline over each of the object's drawn parts, as Entities
        // Graphics draws them this frame.
        // False while the object has no drawn parts yet.
        private bool Outline(Entity entity, bool balloon = false)
        {
            EntityManager entities = client.World.EntityManager;
            var graphics = client.World.GetExistingSystemManaged<Unity.Rendering.EntitiesGraphicsSystem>();
            if (graphics == null || !entities.HasBuffer<LinkedEntityGroup>(entity)) return false;
            bool drawn = false;
            DynamicBuffer<LinkedEntityGroup> parts = entities.GetBuffer<LinkedEntityGroup>(entity, true);
            for (int index = 0; index < parts.Length; index++)
            {
                Entity part = parts[index].Value;
                if (!entities.HasComponent<Unity.Rendering.MaterialMeshInfo>(part) ||
                    !entities.IsComponentEnabled<Unity.Rendering.MaterialMeshInfo>(part) ||
                    entities.HasComponent<Unity.Rendering.DisableRendering>(part) ||
                    !entities.HasComponent<LocalToWorld>(part)) continue;
                var info = entities.GetComponentData<Unity.Rendering.MaterialMeshInfo>(part);
                Mesh? mesh = graphics.GetMesh(info.MeshID);
                Material? material = graphics.GetMaterial(info.MaterialID);
                if (mesh == null || material == null) continue;
                (Material mask, Material line) = OutlineMaterials(material);
                Matrix4x4 matrix = entities.GetComponentData<LocalToWorld>(part).Value;
                Graphics.RenderMesh(new RenderParams(mask), mesh, info.SubMesh, matrix);
                outlineShifts ??= Array.ConvertAll(OutlineShifts, shift =>
                {
                    var properties = new MaterialPropertyBlock();
                    properties.SetVector("_Direction", shift);
                    return properties;
                });
                foreach (MaterialPropertyBlock shift in outlineShifts)
                {
                    Graphics.RenderMesh(new RenderParams(mask) { matProps = shift }, mesh, info.SubMesh, matrix);
                    Graphics.RenderMesh(new RenderParams(line) { matProps = shift }, mesh, info.SubMesh, matrix);
                }
                if (balloon) BalloonOutlineDrawn?.Invoke(part, mesh, matrix);
                drawn = true;
            }
            if (drawn) process.Graphics.EditorOutlineFrame = Time.frameCount;
            return drawn;
        }

        // The outline keeps the model's cut-out leaves. Every mask draws
        // before any line: the line's queue is later.
        private (Material Mask, Material Line) OutlineMaterials(Material source)
        {
            if (outlineMaterials.TryGetValue(source, out (Material Mask, Material Line) materials)) return materials;
            Material Make(string role, int queue)
            {
                var material = new Material(Resources.Load<Shader>("C3EditorOutline"))
                {
                    name = source.name + " (Editor Outline " + role + ")",
                    renderQueue = queue
                };
                material.SetTexture("_BaseMap", source.GetTexture("_BaseMap"));
                material.SetFloat("_AlphaClip", source.GetFloat("_AlphaClip"));
                material.SetFloat("_AlphaCutoff", source.GetFloat("_AlphaCutoff"));
                return material;
            }
            Material line = Make("Line", (int)RenderQueue.Transparent + 11);
            line.SetFloat("_StencilComp", (float)CompareFunction.NotEqual);
            line.SetFloat("_StencilPass", (float)StencilOp.Keep);
            line.SetFloat("_ZTest", (float)CompareFunction.Always);
            line.SetFloat("_ColorMask", 15f);
            line.SetFloat("_Width", 5f);
            Material mask = Make("Mask", (int)RenderQueue.Transparent + 10);
            mask.SetFloat("_Width", 3f);
            materials = (mask, line);
            outlineMaterials.Add(source, materials);
            return materials;
        }

        private List<Matrix4x4>? Markers() => client.World.GetExistingSystemManaged<C3SelectionSystem>()?.highlights?.EditorMarkers;

        public void Dispose()
        {
            replication.ReplicaRespawningInPlace -= OnReplicaRespawning;
            if (balloons != null) balloons.PosesBaked -= DrawBalloonSelection;
            client.Editing.ObjectsEdited -= OnEdited;
            client.Editing.PlacementReplied -= OnPlaced;
            gizmo?.Dispose();
            foreach ((Material mask, Material line) in outlineMaterials.Values)
            {
                UnityEngine.Object.Destroy(mask);
                UnityEngine.Object.Destroy(line);
            }
        }
    }
}
