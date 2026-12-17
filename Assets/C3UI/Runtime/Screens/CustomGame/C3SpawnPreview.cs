// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C3Lobby;
using C3MapGenerator;
using C3Runtime;
using C3UI.Controls;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    // A generated map as the minimap shows it: its terrain image, start spots
    // and, with peace time on, peace borders.
    internal sealed class C3SpawnPreview
    {
        private readonly VisualElement square;
        private readonly C3MinimapState state = new(Array.Empty<Vector2>());
        private readonly C3MinimapElement minimap;
        private readonly Action<int, int> move;
        private int dragged = -1;
        private int pointer;
        private VisualElement? source;
        private Vector2 down;
        // Where the pointer took the dragged marker, from its centre.
        private Vector2 grab;
        private bool moving;
        private VisualElement? ghost;
        // How far apart the discs of players who share a point stand, in pixels.
        private const float SharedSpacing = 16f;
        private readonly List<(int Point, int Seat, VisualElement Marker)> points = new();
        private readonly Dictionary<int, int> colors = new();
        private readonly C3Image logo;
        private C3MapPreview mode;
        public bool Draggable { get; set; }

        // Drawing with Ctrl held, as on the match minimap (C3MinimapSketch):
        // on a shown map alone, never under Hidden. The map's square takes
        // the pointer; the minimap over it takes none. Drawn: each chunk, its
        // points 0..1 of the map from its bottom left. A left click with the
        // ping key held (Alt) pings the point as on the match minimap, on the
        // same maps: Pinged, 0..1 of the map from its bottom left.
        public C3PreviewDrawings? Drawings { get; set; }
        public Func<Color>? DrawColour { get; set; }
        public event Action<uint, uint, uint, Vector2[]>? Drawn;
        public event Action<Vector2>? Pinged;
        private C3MinimapSketch? sketch;
        private int sketchPointer = -1;
        private int drawingsShown = -1;

        private bool DrawHeld => process != null && UnityEngine.InputSystem.Keyboard.current is { } keyboard &&
            C3ControlKey.DrawPressed(keyboard, process.Hotkeys.MacOS);

        private bool PingHeld => process != null && UnityEngine.InputSystem.Keyboard.current is { } keyboard &&
            process.Hotkeys.HeldThroughCommands("interface:ping", keyboard);

        private bool CanDraw => Drawings != null && content == null && mode != C3MapPreview.Hidden &&
            square.resolvedStyle.display != DisplayStyle.None;

        private Vector2 MapPoint(Vector2 position) => minimap.ToMap(minimap.Fraction(position));

        private void BindSketch()
        {
            var line = new C3MinimapSketch((stroke, sequence, offset, chunk) => Drawn?.Invoke(stroke, sequence, offset, chunk),
                (stroke, points) =>
                {
                    Drawings?.AddOwn(stroke, points, DrawColour?.Invoke() ?? Color.white);
                    ShowDrawings();
                },
                _ => { }, () => Drawings?.NextStroke() ?? 0);
            sketch = line;
            // Ahead of the square's own pan and the start points' drags; the
            // ping key first, as on the match minimap.
            square.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || !CanDraw) return;
                if (PingHeld)
                {
                    Vector2 point = MapPoint(evt.position);
                    Drawings!.AddOwnPing(point, DrawColour?.Invoke() ?? Color.white);
                    ShowDrawings();
                    Pinged?.Invoke(point);
                    evt.StopImmediatePropagation();
                    return;
                }
                if (!DrawHeld) return;
                line.Begin(MapPoint(evt.position));
                sketchPointer = evt.pointerId;
                square.CapturePointer(evt.pointerId);
                evt.StopImmediatePropagation();
            }, TrickleDown.TrickleDown);
            square.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!line.Drawing || evt.pointerId != sketchPointer) return;
                line.Add(MapPoint(evt.position));
                if ((evt.pressedButtons & 1) == 0) EndSketch(false);
                evt.StopImmediatePropagation();
            }, TrickleDown.TrickleDown);
            square.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!line.Drawing || evt.pointerId != sketchPointer || evt.button != 0) return;
                EndSketch(false);
                evt.StopImmediatePropagation();
            }, TrickleDown.TrickleDown);
            square.RegisterCallback<PointerCaptureOutEvent>(_ => EndSketch(true));
            // The lines, this player's and the team's, refreshed as they grow
            // and fade.
            minimap.schedule.Execute(ShowDrawings).Every(16);
        }

        // The drawer's own line repaints with each point it adds.
        private void ShowDrawings()
        {
            if (Drawings == null) return;
            IReadOnlyList<C3MinimapPing> lines = Drawings.Shown();
            if (lines.Count == 0 && drawingsShown == 0) return;
            drawingsShown = lines.Count;
            state.ShowPings(lines);
        }

        private void EndSketch(bool cancel)
        {
            if (sketch == null || !sketch.Drawing) return;
            if (cancel) sketch.Cancel();
            else sketch.Finish();
            if (sketchPointer >= 0 && square.HasPointerCapture(sketchPointer)) square.ReleasePointer(sketchPointer);
            sketchPointer = -1;
        }
        // Owners show in any mode: the caller passes only the starts the
        // viewer may know.
        public bool Owners { get; set; }

        // Only a preview that shows peace needs it.
        private readonly C3Process? process;
        private NativeArray<C3MinimapObject> borderMarkers;
        private bool peace;
        private GeneratedMap? borderMap;
        private int[] borderStarts = Array.Empty<int>();
        private int bordersVersion;
        // The map the shown borders belong to.
        private GeneratedMap? bordersMap;

        // With peace time on, the territory borders between the shown starts
        // (C3CombatTerritory.PeaceBorderMarkers), drawn as the minimap draws them.
        public bool Peace
        {
            get => peace;
            set
            {
                if (peace == value) return;
                peace = value;
                DrawBorders();
            }
        }

        public C3MapPreview Mode
        {
            get => mode;
            set
            {
                mode = value;
                Refresh();
            }
        }

        // The map's picture; the screen owns it.
        public Texture? Terrain
        {
            get => state.Terrain;
            set
            {
                state.Terrain = value;
                state.NotifyChanged(C3MinimapLayers.Terrain);
                Refresh();
            }
        }

        // Hidden while a save fixes the map.
        public Visibility MapVisibility { set => minimap.style.visibility = value; }

        // The game logo stands in whenever there is no map picture to show.
        // A room's save shows its own minimap in the square instead.
        public void ShowContent(VisualElement? shown)
        {
            content?.RemoveFromHierarchy();
            content = shown;
            if (shown != null) square.Add(shown);
            minimap.style.display = shown == null ? DisplayStyle.Flex : DisplayStyle.None;
            Refresh();
        }

        private VisualElement? content;

        public void Refresh()
        {
            bool shown = content != null || mode != C3MapPreview.Hidden && state.Terrain != null;
            square.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            logo.style.display = shown ? DisplayStyle.None : DisplayStyle.Flex;
        }

        // parent: the surface the square preview centres in.
        public C3SpawnPreview(VisualElement parent, Action<int, int> move, C3Process? process = null)
        {
            this.process = process;
            this.move = move;
            square = new VisualElement { name = "spawn-preview" };
            square.AddToClassList("c3-spawn-preview");
            parent.Insert(0, square);
            minimap = new C3MinimapElement(state,
                C3MinimapLayers.Terrain | C3MinimapLayers.PeaceBorders | C3MinimapLayers.Starts | C3MinimapLayers.Pings, process)
            {
                name = "map-preview"
            };
            minimap.style.backgroundColor = Color.clear;
            square.Add(minimap);
            minimap.ZoomFrom(square);
            BindSketch();
            square.RegisterCallback<DetachFromPanelEvent>(_ => ClearBorders());
            square.RegisterCallback<AttachToPanelEvent>(_ => DrawBorders());
            logo = new C3Image
            {
                name = "map-logo", Source = "hud-material://logo_small", BackgroundSize = C3BackgroundSize.Contain,
                BackgroundPosition = new Vector2(0.5f, 0.5f), pickingMode = PickingMode.Ignore
            };
            logo.AddToClassList("c3-spawn-logo");
            parent.Insert(1, logo);
            Refresh();
            parent.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                float size = Mathf.Max(0, Mathf.Min(parent.contentRect.width, parent.contentRect.height));
                square.style.width = square.style.height = size;
                square.style.left = (parent.contentRect.width - size) / 2;
                square.style.top = (parent.contentRect.height - size) / 2;
            });
        }

        public void Show(GeneratedMap? map, IReadOnlyList<(int Seat, int Team, int Color)> players, IReadOnlyList<int> assignments)
        {
            points.Clear();
            colors.Clear();
            foreach (var player in players) colors.Add(player.Seat, player.Color);
            // The match claims territory from every start point, taken or
            // not, so the areas never depend on who takes which.
            int[] starts = map == null || mode == C3MapPreview.Hidden ? Array.Empty<int>()
                : Enumerable.Range(0, map.PlayerSpawns.Count).ToArray();
            if (map != borderMap || !starts.SequenceEqual(borderStarts))
            {
                borderMap = map;
                borderStarts = starts;
                DrawBorders();
            }
            var spots = new List<(Vector2, string, int, string, float)>();
            var seats = new List<(int Point, int Seat, string Name)>();
            // Terrain only marks no start but the ones shown with their owners.
            bool owners = mode == C3MapPreview.Full || Owners;
            for (int point = 0; map != null && mode != C3MapPreview.Hidden && point < map.PlayerSpawns.Count; point++)
            {
                List<(int Seat, int Team, int Color)> held = owners
                    ? players.Where(player => player.Seat < assignments.Count && assignments[player.Seat] == point).ToList()
                    : new List<(int Seat, int Team, int Color)>();
                GeneratorVector2 position = map.PlayerSpawns[point];
                // Generated coordinates convert once to world: map UV has +Z up.
                var at = new Vector2(position.X / map.Width + 0.5f, 1 - (position.Z / map.Height + 0.5f));
                if (held.Count == 0 && mode == C3MapPreview.Full)
                {
                    spots.Add((at, "?", -1, "spawn-" + point, 0f));
                    seats.Add((point, -1, "spawn-" + point));
                }
                // Players that share a point stand side by side on it, each their own disc.
                for (int index = 0; index < held.Count; index++)
                {
                    string name = index == 0 ? "spawn-" + point : $"spawn-{point}-{index}";
                    spots.Add((at, (held[index].Seat + 1).ToString(), held[index].Color, name, (index - (held.Count - 1) / 2f) * SharedSpacing));
                    seats.Add((point, held[index].Seat, name));
                }
            }
            state.Starts = spots;
            state.NotifyChanged(C3MinimapLayers.Starts);
            foreach ((int point, int seat, string name) in seats)
            {
                Label marker = minimap.Q<Label>(name);
                marker.EnableInClassList("c3-spawn-draggable", Draggable && seat >= 0);
                var ring = new VisualElement { pickingMode = PickingMode.Ignore };
                ring.AddToClassList("c3-spawn-drop-ring");
                marker.Add(ring);
                points.Add((point, seat, marker));
                BindDrag(marker, () => seat);
            }
        }

        // The shown borders stay until the new ones are ready, so a drag
        // never flashes them; another map's go at once.
        private void DrawBorders()
        {
            int version = ++bordersVersion;
            if (!peace || process == null || borderMap is not { } map || borderStarts.Length < 2 || square.panel == null)
            {
                ClearBorders();
                return;
            }

            if (map != bordersMap) ClearBorders();
            C3TerritoryStart[] starts = borderStarts.Select(point => new C3TerritoryStart(
                new PlayerSlotId((uint)point + 1), new float2(map.PlayerSpawns[point].X, -map.PlayerSpawns[point].Z))).ToArray();
            _ = RenderBordersAsync(map, starts, version);
        }

        private void ClearBorders()
        {
            bordersMap = null;
            state.PeaceBorders = default;
            state.NotifyChanged(C3MinimapLayers.PeaceBorders);
            if (borderMarkers.IsCreated) borderMarkers.Dispose();
        }

        // Off the main thread: a large map's territory takes a while.
        private async Task RenderBordersAsync(GeneratedMap map, C3TerritoryStart[] starts, int version)
        {
            try
            {
                C3TerritoryLand land = Land(map);
                float2[] positions = await Task.Run(() => new C3CombatTerritory(map.Width, map.Height, starts, land)
                    .PeaceBorderMarkers(_ => false).Select(marker => marker.Position).ToArray());
                if (version != bordersVersion) return;
                // As C3MinimapPresentation places them: the map's longer side spans the square.
                float size = math.max(map.Width, map.Height);
                NativeArray<C3MinimapObject> shown = borderMarkers;
                borderMarkers = new NativeArray<C3MinimapObject>(positions.Length, Allocator.Persistent);
                for (int index = 0; index < positions.Length; index++)
                    borderMarkers[index] = new C3MinimapObject(math.saturate(positions[index] / size + .5f));
                bordersMap = map;
                state.PeaceBorders = borderMarkers.AsReadOnly();
                state.NotifyChanged(C3MinimapLayers.PeaceBorders);
                if (shown.IsCreated) shown.Dispose();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        // The navigation the match builds from the map (C3GeneratedWorldSource):
        // half-metre cells, rows toward -Z.
        private static C3TerritoryLand Land(GeneratedMap map) => new(map.Collision.GetLength(0),
            map.Collision.GetLength(1), 0.5f, true, (column, row) => map.Collision[column, row]);

        public VisualElement PlayerCell(VisualElement control, int seat)
        {
            var cell = new VisualElement();
            cell.AddToClassList("c3-spawn-player-cell");
            var index = new Label((seat + 1).ToString()) { name = "player-index-" + (seat + 1) };
            index.AddToClassList("c3-player-index");
            cell.Add(index);
            cell.Add(control);
            // Only the index drags: the rest of the row is its select.
            BindDrag(index, () => seat);
            BindLook(index, () => seat);
            return cell;
        }

        // Another handle that drags the seat's player onto a spawn point.
        public void BindPlayer(VisualElement element, int seat)
        {
            // Tables reuse persistent cells; one binding per element.
            if (element.ClassListContains("c3-spawn-source")) return;
            element.AddToClassList("c3-spawn-source");
            BindDrag(element, () => seat);
            BindLook(element, () => seat);
        }

        // Handles look draggable the way markers do, checked on hover.
        private void BindLook(VisualElement element, Func<int> seat) =>
            element.RegisterCallback<PointerEnterEvent>(_ =>
                element.EnableInClassList("c3-spawn-draggable", Draggable && colors.ContainsKey(seat())));

        private void BindDrag(VisualElement element, Func<int> seat)
        {
            element.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (!Draggable || !colors.ContainsKey(seat()) || evt.button != 0) return;
                dragged = seat();
                down = evt.position;
                // A marker keeps where it was taken; a row's handle brings it centred.
                grab = points.Exists(point => point.Marker == element) ? (Vector2)evt.position - element.worldBound.center : Vector2.zero;
                source = element;
                pointer = evt.pointerId;
                moving = false;
            }, TrickleDown.TrickleDown);
            element.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (source != element) return;
                // The press ended elsewhere (a select took the release): not a drag.
                if ((evt.pressedButtons & 1) == 0)
                {
                    CancelDrag();
                    return;
                }
                Vector2 position = evt.position;
                if (!moving && (position - down).sqrMagnitude < 16) return;
                moving = true;
                if (!element.HasPointerCapture(pointer)) element.CapturePointer(pointer);
                if (ghost == null)
                {
                    var made = new Label((dragged + 1).ToString()) { pickingMode = PickingMode.Ignore };
                    made.AddToClassList("c3-spawn-marker");
                    made.AddToClassList("c3-spawn-ghost");
                    made.AddToClassList("c3-spawn-color-" + colors[dragged]);
                    if (process != null)
                    {
                        Color ring = C3Objects.C3PlayerColors.Of(process, colors[dragged]);
                        made.style.borderTopColor = made.style.borderBottomColor =
                            made.style.borderLeftColor = made.style.borderRightColor = ring;
                    }
                    square.Add(made);
                    ghost = made;
                    // The marker that is carried fades where it stood.
                    if (points.Exists(point => point.Marker == element)) element.AddToClassList("c3-spawn-lifted");
                }
                Vector2 local = square.WorldToLocal(position - grab);
                ghost.style.left = local.x;
                ghost.style.top = local.y;
                // Every disc of the point under the pointer rings.
                int over = Target(position);
                foreach (var point in points) point.Marker.EnableInClassList("c3-spawn-drop", point.Point == over);
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            element.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (source != element) return;
                int target = Target(evt.position);
                bool dragging = moving;
                int player = dragged;
                CancelDrag();
                if (!dragging) return;
                // A drag is not a click: the flag keeps its colour.
                evt.StopPropagation();
                if (target >= 0) move(player, target);
            }, TrickleDown.TrickleDown);
            element.RegisterCallback<PointerCaptureOutEvent>(_ => { if (moving && source == element) CancelDrag(); });
        }

        private void CancelDrag()
        {
            VisualElement? captured = source;
            source = null;
            captured?.RemoveFromClassList("c3-spawn-lifted");
            if (captured?.HasPointerCapture(pointer) == true) captured.ReleasePointer(pointer);
            ghost?.RemoveFromHierarchy();
            ghost = null;
            dragged = -1;
            foreach (var point in points) point.Marker.RemoveFromClassList("c3-spawn-drop");
        }

        // The point a marker under a position stands for, or -1.
        private int Target(Vector2 position)
        {
            foreach (var point in points)
                if (point.Marker.worldBound.Contains(position)) return point.Point;
            return -1;
        }
    }
}
