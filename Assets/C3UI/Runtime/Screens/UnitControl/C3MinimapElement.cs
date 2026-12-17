// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;
using C3UI.Assets;
using C3UI.Controls;
using UnityEngine;
using Unity.Profiling;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine.UIElements;

namespace C3UI.Screens.UnitControl
{
    // Every minimap. Its sprites come from minimap.cfg through C3InterfaceAssetCatalog.
    internal sealed class C3MinimapElement : VisualElement, IDisposable
    {
        // UI Toolkit mesh indices are 16-bit.
        private const int MarkersPerMesh = ushort.MaxValue / 4;
        // A ping's disc: its radius between these, this many pulses over the
        // ping's life, fading in over its first share and out over its last.
        private const float PingLeastPixels = 7f;
        private const float PingMostPixels = 10f;
        private const float PingPulses = 18f;
        private const float PingFadeShare = 0.05f;
        private const float PingAppearShare = 0.025f;
        private static readonly ProfilerMarker DrawMarker = new("C3.Minimap.DrawMarkers");
        private readonly C3MinimapState state;
        private readonly C3Process? process;
        private readonly C3UiAssetProvider? matchAssets;
        private readonly C3InterfaceAssetCatalog? previewAssets;
        private readonly Color[]? previewPalette;
        private readonly string? gameRoot;
        private readonly IDisposable? source;
        private readonly List<(C3MinimapLayers Layer, VisualElement Element)> layers = new();
        private C3InterfaceAssetCatalog? catalog;
        private Texture2D? atlas;
        private FixedList128Bytes<Color32> fallbackColors;
        private bool disposed;
        private NativeList<Vertex> markerVertices;
        private NativeList<ushort> markerIndices;

        // Without a process no sprite layer draws. source: what fills the
        // state, released with the element.
        public C3MinimapElement(C3MinimapState state, C3MinimapLayers shown, C3Process? process = null,
            string? gameRoot = null, IDisposable? source = null, C3UiAssetProvider? matchAssets = null,
            C3InterfaceAssetCatalog? previewAssets = null, Color[]? previewPalette = null)
        {
            this.state = state;
            this.process = process;
            this.gameRoot = gameRoot;
            this.source = source;
            this.matchAssets = matchAssets;
            this.previewAssets = previewAssets;
            this.previewPalette = previewPalette;
            pickingMode = PickingMode.Ignore;
            this.StretchToParentSize();
            style.backgroundColor = new StyleColor(new Color32(0x26, 0x26, 0x26, 0xff));
            for (var layer = C3MinimapLayers.Terrain; layer <= C3MinimapLayers.Pings; layer = (C3MinimapLayers)((int)layer << 1))
            {
                if ((shown & layer) == 0) continue;
                // The terrain draws as an image does, aligned to the device's
                // pixels and unclipped.
                VisualElement element = layer == C3MinimapLayers.Terrain
                    ? new Image { scaleMode = ScaleMode.StretchToFill, image = state.Terrain }
                    : new VisualElement { style = { overflow = Overflow.Hidden } };
                element.pickingMode = PickingMode.Ignore;
                element.StretchToParentSize();
                C3MinimapLayers drawn = layer;
                if (layer is not (C3MinimapLayers.Starts or C3MinimapLayers.Terrain))
                    element.generateVisualContent += context =>
                    {
                        if (element.contentRect.width > 0f && element.contentRect.height > 0f)
                            Draw(drawn, context, element.contentRect, Shown(element.contentRect));
                    };
                // The shadows lie over the map, under the start spots.
                if (layer == C3MinimapLayers.Starts) Add(shadows);
                Add(element);
                layers.Add((layer, element));
            }
            if (shadows.parent == null) Add(shadows);
            shadows.pickingMode = PickingMode.Ignore;
            shadows.StretchToParentSize();
            shadows.generateVisualContent += DrawShadows;
            state.Changed += Repaint;
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                if (process == null || disposed) return;
                if (previewAssets != null)
                {
                    // Replay samples temporarily detach this element from the render panel.
                    if (catalog == null) LoadSprites();
                    return;
                }
                if (matchAssets != null) matchAssets.Changed += ReloadSprites;
                else
                {
                    process.Install.Overrides.Changed += RefreshAssets;
                    process.Settings.Changed += RefreshAssets;
                }
                LoadSprites();
            });
            RegisterCallback<DetachFromPanelEvent>(_ => Release());
            Repaint(C3MinimapLayers.Starts);
        }

        internal C3MinimapState State => state;

        // Each wheel step zooms by this factor, up to MaximumZoomSteps.
        private const float ZoomStep = 1.25f;
        private const int MaximumZoomSteps = 9;
        // How many times the map's width the deepest zoom shows across.
        internal static readonly float MaximumZoom = Mathf.Pow(ZoomStep, MaximumZoomSteps);
        // A touchpad's two-finger move pans this many of the minimap's
        // pixels per unit of wheel delta, and its pinch zooms this many wheel
        // steps per doubling of the fingers' spread. Tuned by feel on real
        // touchpads.
        private const float TouchpadPanPixels = 10f;
        private const float TouchpadPinchSteps = 3f;
        // A Windows touchpad pinch arrives as Ctrl+wheel: the spread one
        // wheel notch of it stands for, as the camera reads it.
        private const float PinchPerWheelNotch = .2f;
        private const float ShadowWidth = 24f;
        // A wheel step moves the whole view at once; its shadows ease to the
        // new view over this time, while a pan sets them as it goes.
        private const float ShadowFadeSeconds = .15f;
        // How strong each side's shadow is now, left, right, top, bottom.
        private readonly float[] sideShadows = new float[4];
        private readonly float[] fadeFrom = new float[4];
        private float fadeStart = -1f;
        private IVisualElementScheduledItem? fade;
        // Wheel steps zoomed in, fractional after a pinch.
        private float zoomSteps;
        private readonly C3WheelSource wheelSource = new();
        private readonly VisualElement shadows = new() { name = "minimap-shadows" };
        // The middle button's pointer while it pans, and where it was.
        private int panPointer = -1;
        private Vector2 panPosition;
        // Whether the middle press moved past ClickSlopPixels: a pan, not a click.
        private bool panned;
        // How far a middle press may move before it pans, as far as a start
        // marker's left press may before it drags.
        private const float ClickSlopPixels = 4f;
        private VisualElement? surface;
        private IVisualElementScheduledItem? pinchPoll;

        // The wheel over surface zooms this minimap and a middle drag pans
        // it, while the minimap zoom setting is on.
        public void ZoomFrom(VisualElement surface)
        {
            this.surface = surface;
            surface.RegisterCallback<WheelEvent>(OnWheel);
            surface.RegisterCallback<PointerDownEvent>(OnPanDown);
            surface.RegisterCallback<PointerMoveEvent>(OnPanMove);
            surface.RegisterCallback<PointerUpEvent>(OnPanUp);
            surface.RegisterCallback<PointerCaptureOutEvent>(OnPanCaptureOut);
            // Runs only while the surface is on a panel.
            pinchPoll = surface.schedule.Execute(PollPinch).Every(0);
            if (process != null) process.Settings.Changed += UnzoomWhenOff;
        }

        // A macOS pinch never reaches the interface as a wheel: the trackpad
        // hands it to every minimap, and the one under the pointer takes it.
        private void PollPinch()
        {
            float spread = process?.Trackpad.InterfacePinch ?? 0f;
            if (spread != 0f && UnityEngine.InputSystem.Mouse.current is { } mouse)
                PinchAt(mouse.position.ReadValue(), spread);
        }

        // Turned off, the setting leaves no zoom that nothing could undo.
        private void UnzoomWhenOff()
        {
            if (Zoomable) return;
            StopPan();
            if (own != null)
            {
                own = (new Rect(0f, 0f, 1f, 1f), 0);
                return;
            }
            zoomSteps = 0;
            Show(new Rect(0f, 0f, 1f, 1f), fadeShadows: true);
        }

        private bool Zoomable => process?.Settings.Effective.MinimapZoom ?? true;

        // A panel point as a share of the minimap, from its left and bottom edge.
        public Vector2 Fraction(Vector2 point)
        {
            Rect bounds = worldBound;
            return new Vector2(
                Mathf.InverseLerp(bounds.xMin, bounds.xMax, point.x),
                1f - Mathf.InverseLerp(bounds.yMin, bounds.yMax, point.y));
        }

        // The world's camera never takes the wheel over the minimap, which
        // is interface to its pointer gate; with zoom off a screen around
        // the minimap may scroll with it. A mouse wheel zooms in steps; a
        // touchpad's two-finger move pans and its pinch, Ctrl+wheel on
        // Windows, zooms as far as the fingers spread.
        private void OnWheel(WheelEvent evt)
        {
            if (!Zoomable) return;
            evt.StopPropagation();
            (bool touchpad, Vector2 delta) = wheelSource.Read(evt, this);
            Vector2 fraction = Fraction(evt.mousePosition);
            if (touchpad && evt.ctrlKey)
            {
                Pinch(fraction, -delta.y / WheelEvent.scrollDeltaPerTick * PinchPerWheelNotch);
                return;
            }
            if (touchpad)
            {
                TouchpadPan(delta);
                return;
            }
            if (Mathf.Abs(evt.delta.y) < .01f) return;
            Zoom(fraction, evt.delta.y < 0 ? 1 : -1);
        }

        // A wheel delta scrolls the view as it would a list: positive y
        // further down the map, positive x further right.
        internal void TouchpadPan(Vector2 delta)
        {
            Rect bounds = worldBound;
            if (bounds.width > 0f && bounds.height > 0f)
                Pan(new Vector2(delta.x / bounds.width, -delta.y / bounds.height) * TouchpadPanPixels);
        }

        // A pinch: the fingers' spread minus one, positive spreading them.
        public void Pinch(Vector2 fraction, float spread)
        {
            if (spread == 0f) return;
            Zoom(fraction, Mathf.Log(Mathf.Max(1f + spread, .01f), 2f) * TouchpadPinchSteps, fadeShadows: false);
        }

        // A pinch at a screen point (y up); false when not over this minimap.
        public bool PinchAt(Vector2 screen, float spread)
        {
            if (!Zoomable || surface?.panel == null) return false;
            Vector2 point = RuntimePanelUtils.ScreenToPanel(surface.panel, new Vector2(screen.x, Screen.height - screen.y));
            if (!surface.worldBound.Contains(point)) return false;
            Pinch(Fraction(point), spread);
            return true;
        }

        private void OnPanDown(PointerDownEvent evt)
        {
            if (evt.button != 2 || panPointer >= 0 || !Zoomable) return;
            panPointer = evt.pointerId;
            panPosition = evt.position;
            panned = false;
            surface!.CapturePointer(evt.pointerId);
            evt.StopPropagation();
        }

        private void OnPanMove(PointerMoveEvent evt)
        {
            if (panPointer != evt.pointerId) return;
            if ((evt.pressedButtons & 4) == 0)
            {
                StopPan();
                return;
            }
            // The map follows the cursor as a grabbed sheet does, once the
            // press moved too far to be a click.
            Vector2 moved = (Vector2)evt.position - panPosition;
            evt.StopPropagation();
            if (!panned && moved.sqrMagnitude < ClickSlopPixels * ClickSlopPixels) return;
            panned = true;
            panPosition = evt.position;
            Rect bounds = worldBound;
            if (Zoomable && bounds.width > 0f && bounds.height > 0f)
                Pan(new Vector2(-moved.x / bounds.width, moved.y / bounds.height));
        }

        private void OnPanUp(PointerUpEvent evt)
        {
            if (evt.button != 2 || panPointer != evt.pointerId) return;
            StopPan();
            evt.StopPropagation();
        }

        private void OnPanCaptureOut(PointerCaptureOutEvent evt)
        {
            if (panPointer == evt.pointerId) panPointer = -1;
        }

        private void StopPan()
        {
            int pointer = panPointer;
            panPointer = -1;
            if (pointer >= 0 && surface!.HasPointerCapture(pointer)) surface.ReleasePointer(pointer);
        }

        // The part of the map shown, in minimap coordinates: the whole map
        // until zoomed in.
        public Rect View { get; private set; } = new(0f, 0f, 1f, 1f);

        // Zooms in (steps > 0) or out around a point of the element (0..1
        // from its left and bottom edge), which keeps its map point.
        public void Zoom(Vector2 fraction, float steps, bool fadeShadows = true)
        {
            if (own != null) return;
            float zoomed = Mathf.Clamp(zoomSteps + steps, 0f, MaximumZoomSteps);
            if (zoomed == zoomSteps) return;
            Vector2 anchor = ToMap(fraction);
            zoomSteps = zoomed;
            float size = 1f / Mathf.Pow(ZoomStep, zoomSteps);
            Show(zoomSteps == 0f ? new Rect(0f, 0f, 1f, 1f) : new Rect(anchor - fraction * size, new Vector2(size, size)),
                fadeShadows);
        }

        // Moves the shown part by a share of the element's size.
        public void Pan(Vector2 fraction)
        {
            if (zoomSteps > 0f && own == null) Show(new Rect(View.position + Vector2.Scale(fraction, View.size), View.size), fadeShadows: false);
        }

        // The viewer's own view and zoom steps, kept while another's shows.
        private (Rect View, float Steps)? own;

        // The viewer's own view, also while another's shows.
        public Rect OwnView => own?.View ?? View;

        // Shows another player's view, read-only whatever the zoom setting,
        // until none: then the viewer's own comes back.
        public void Follow(Rect? view)
        {
            if (view is { } followed)
            {
                own ??= (View, zoomSteps);
                StopPan();
                Show(followed, fadeShadows: !Mathf.Approximately(followed.width, View.width));
            }
            else if (own is { } mine)
            {
                own = null;
                zoomSteps = mine.Steps;
                Show(mine.View, fadeShadows: true);
            }
        }

        // The map point at a point of the element, both 0..1 from the left
        // and bottom edge.
        public Vector2 ToMap(Vector2 fraction) => View.position + Vector2.Scale(fraction, View.size);

        public Vector2 ToElement(Vector2 map) => (map - View.position) / View.size;

        private void Show(Rect view, bool fadeShadows)
        {
            view.position = new Vector2(
                Mathf.Clamp(view.x, 0f, 1f - view.width),
                Mathf.Clamp(view.y, 0f, 1f - view.height));
            if (view == View) return;
            View = view;
            // Start spots move without being made again: screens hold them.
            Repaint(C3MinimapLayers.All & ~C3MinimapLayers.Starts);
            foreach ((C3MinimapLayers layer, VisualElement element) in layers)
                if (layer == C3MinimapLayers.Starts)
                    foreach (VisualElement label in element.Children()) Place(label);
            if (fadeShadows)
            {
                Array.Copy(sideShadows, fadeFrom, sideShadows.Length);
                fadeStart = Time.realtimeSinceStartup;
                fade ??= shadows.schedule.Execute(FadeShadows).Every(16);
                fade.Resume();
            }
            else
            {
                fade?.Pause();
                fadeStart = -1f;
            }
            FadeShadows();
        }

        // Each side's shadow by how much map lies beyond it, in the
        // minimap's pixels: full from a shadow's width on, none at the
        // map's edge, so a pan toward an edge fades it out.
        private float SideTarget(int side)
        {
            Rect rect = shadows.contentRect;
            float beyond = side switch
            {
                0 => View.xMin / View.width * rect.width,
                1 => (1f - View.xMax) / View.width * rect.width,
                2 => (1f - View.yMax) / View.height * rect.height,
                _ => View.yMin / View.height * rect.height
            };
            return Mathf.Clamp01(beyond / ShadowWidth);
        }

        private void FadeShadows()
        {
            float progress = fadeStart < 0f ? 1f : Mathf.Clamp01((Time.realtimeSinceStartup - fadeStart) / ShadowFadeSeconds);
            for (int side = 0; side < sideShadows.Length; side++)
                sideShadows[side] = Mathf.Lerp(fadeStart < 0f ? 0f : fadeFrom[side], SideTarget(side), progress);
            if (progress >= 1f)
            {
                fade?.Pause();
                fadeStart = -1f;
            }
            shadows.MarkDirtyRepaint();
        }

        // How strong a side's shadow is now: 0 left, 1 right, 2 top, 3 bottom.
        internal float SideShadow(int side) => sideShadows[side];

        // Darkness of the shadow from a side inward: a dense band at the
        // side, apart from the frame's own dark rim, then a long soft tail,
        // so it reads on snow and on forest alike.
        private readonly (float Depth, float Alpha)[] shadowStops = { (0f, .95f), (.35f, .65f), (1f, 0f) };

        // An inner shadow along each side with more map beyond it.
        private void DrawShadows(MeshGenerationContext context)
        {
            Rect rect = shadows.contentRect;
            float width = Mathf.Min(ShadowWidth, rect.width * .5f, rect.height * .5f);
            if (width <= 0f) return;
            void Side(int side, Vector2 a, Vector2 b, Vector2 inward)
            {
                if (sideShadows[side] <= 0f) return;
                MeshWriteData mesh = context.Allocate(shadowStops.Length * 2, (shadowStops.Length - 1) * 6);
                foreach ((float depth, float alpha) in shadowStops)
                {
                    var tint = new Color(0f, 0f, 0f, alpha * sideShadows[side]);
                    Vector2 offset = inward * (depth * width);
                    mesh.SetNextVertex(Vertex(a.x + offset.x, a.y + offset.y, 0f, 0f, tint));
                    mesh.SetNextVertex(Vertex(b.x + offset.x, b.y + offset.y, 0f, 0f, tint));
                }
                // Clockwise on screen, as every panel mesh: a runtime panel
                // drawn to the screen culls the other winding.
                for (int band = 0; band < shadowStops.Length - 1; band++)
                {
                    int first = band * 2;
                    foreach (int index in new[] { first, first + 3, first + 1, first, first + 2, first + 3 })
                        mesh.SetNextIndex((ushort)index);
                }
            }
            Side(0, new(rect.xMin, rect.yMin), new(rect.xMin, rect.yMax), new(1f, 0f));
            Side(1, new(rect.xMax, rect.yMax), new(rect.xMax, rect.yMin), new(-1f, 0f));
            Side(2, new(rect.xMax, rect.yMin), new(rect.xMin, rect.yMin), new(0f, 1f));
            Side(3, new(rect.xMin, rect.yMax), new(rect.xMax, rect.yMax), new(0f, -1f));
        }

        // The rectangle the whole map covers so that View fills shown.
        private Rect Shown(Rect shown) => new(
            shown.xMin - View.xMin / View.width * shown.width,
            shown.yMin - (1f - View.yMax) / View.height * shown.height,
            shown.width / View.width,
            shown.height / View.height);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            state.Changed -= Repaint;
            if (surface != null)
            {
                StopPan();
                pinchPoll?.Pause();
                surface.UnregisterCallback<WheelEvent>(OnWheel);
                surface.UnregisterCallback<PointerDownEvent>(OnPanDown);
                surface.UnregisterCallback<PointerMoveEvent>(OnPanMove);
                surface.UnregisterCallback<PointerUpEvent>(OnPanUp);
                surface.UnregisterCallback<PointerCaptureOutEvent>(OnPanCaptureOut);
                if (process != null) process.Settings.Changed -= UnzoomWhenOff;
            }
            Release();
            source?.Dispose();
        }

        private void Repaint(C3MinimapLayers changed)
        {
            foreach ((C3MinimapLayers layer, VisualElement element) in layers)
            {
                if ((changed & layer) == 0) continue;
                if (element is Image terrain)
                {
                    terrain.image = state.Terrain;
                    // Zoomed in, the whole map's image reaches past the
                    // element, which clips it.
                    terrain.style.left = Length.Percent(-View.xMin / View.width * 100f);
                    terrain.style.right = Length.Percent(-(1f - View.xMax) / View.width * 100f);
                    terrain.style.top = Length.Percent(-(1f - View.yMax) / View.height * 100f);
                    terrain.style.bottom = Length.Percent(-View.yMin / View.height * 100f);
                    style.overflow = View == new Rect(0f, 0f, 1f, 1f) ? Overflow.Visible : Overflow.Hidden;
                }
                else if (layer == C3MinimapLayers.Starts) ShowStarts(element);
                else element.MarkDirtyRepaint();
            }
        }

        private void Release()
        {
            if (matchAssets != null) matchAssets.Changed -= ReloadSprites;
            else if (process != null && previewAssets == null)
            {
                process.Install.Overrides.Changed -= RefreshAssets;
                process.Settings.Changed -= RefreshAssets;
            }
            if (previewAssets == null || disposed)
            {
                catalog = null;
                fallbackColors = default;
                C3GeneratedObject.Destroy(atlas);
                atlas = null;
            }
            if (markerVertices.IsCreated) markerVertices.Dispose();
            if (markerIndices.IsCreated) markerIndices.Dispose();
        }

        private void RefreshAssets()
        {
            if (catalog?.HasAssetChanges(process!, matchAssets != null ? catalog.Addons : process!.ActiveAddons) == true) ReloadSprites();
        }

        private void ReloadSprites()
        {
            C3GeneratedObject.Destroy(atlas);
            atlas = null;
            LoadSprites();
            Repaint(C3MinimapLayers.PeaceBorders | C3MinimapLayers.Objects | C3MinimapLayers.Deposits |
                C3MinimapLayers.Alarms | C3MinimapLayers.Starts);
        }

        private void LoadSprites()
        {
            if (process == null || disposed) return;
            catalog = previewAssets ?? (matchAssets != null
                ? C3InterfaceAssetCatalog.From(matchAssets.Catalog.AssetSet)
                : C3InterfaceAssetCatalog.Load(process, gameRoot ?? process.Install.ResolveGameRoot()));
            atlas = C3Presentation.C3MinimapPresentation.LoadMarkerAtlas(catalog.TexturePath);

            Color[] palette = previewPalette ?? C3Objects.C3PlayerColors.All(process, catalog.Addons);
            fallbackColors.Clear();
            int count = Math.Min(palette.Length, fallbackColors.Capacity);
            for (int index = 0; index < count; index++) fallbackColors.Add(palette[index]);
        }

        // shown: the element's rectangle; destination: the whole map's.
        private void Draw(C3MinimapLayers layer, MeshGenerationContext context, Rect shown, Rect destination)
        {
            if (layer == C3MinimapLayers.Fog)
            {
                if (state.Fog == null) return;
                Vector2 low = ToElementPosition(state.FogBounds.min, destination);
                Vector2 high = ToElementPosition(state.FogBounds.max, destination);
                WriteQuad(context.Allocate(4, 6, state.Fog), Rect.MinMaxRect(low.x, high.y, high.x, low.y), Color.black);
            }
            else if (layer == C3MinimapLayers.CameraFrame)
            {
                if (!state.HasCameraFrame) return;
                Painter2D painter = context.painter2D;
                painter.strokeColor = new Color(1f, 1f, 1f, 0.85f);
                painter.lineWidth = 1.5f;
                painter.BeginPath();
                painter.MoveTo(ToElementPosition(state.CameraFrame[0], destination));
                for (int index = 1; index < state.CameraFrame.Count; index++)
                    painter.LineTo(ToElementPosition(state.CameraFrame[index], destination));
                painter.ClosePath();
                painter.Stroke();
            }
            else if (layer == C3MinimapLayers.Pings)
            {
                // A light disc in the sender's colour that pulses in size,
                // with a white exclamation mark: it fades in as it comes, stays
                // lively for its whole life and fades out at its end.
                Painter2D painter = context.painter2D;
                // A drawing is its line, fading over its life; a point not
                // yet arrived (NaN) breaks it.
                void Line(IReadOnlyList<Vector2> stroke, Color colour)
                {
                    painter.lineWidth = 2f;
                    painter.lineJoin = LineJoin.Round;
                    painter.lineCap = LineCap.Round;
                    painter.strokeColor = colour;
                    painter.BeginPath();
                    bool drawing = false;
                    foreach (Vector2 point in stroke)
                    {
                        if (float.IsNaN(point.x))
                        {
                            drawing = false;
                            continue;
                        }
                        Vector2 at = ToElementPosition(point, destination);
                        if (drawing) painter.LineTo(at);
                        else painter.MoveTo(at);
                        drawing = true;
                    }
                    painter.Stroke();
                }
                foreach (C3MinimapPing ping in state.Pings)
                {
                    Vector2 at = ToElementPosition(ping.Position, destination);
                    if (ping.Stroke.Count >= 2)
                    {
                        // A drawing fades over its life, which its last
                        // point restarts: it shows whole while it grows, and a
                        // new chunk never blinks it.
                        Line(ping.Stroke, new Color(ping.Color.r, ping.Color.g, ping.Color.b,
                            Mathf.Clamp01(1f - ping.Age)));
                        continue;
                    }
                    float fade = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(ping.Age / PingAppearShare)) *
                        Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((1f - ping.Age) / PingFadeShare));
                    float pulse = 0.5f + 0.5f * Mathf.Sin(ping.Age * PingPulses * Mathf.PI * 2f);
                    float radius = Mathf.Lerp(PingLeastPixels, PingMostPixels, pulse);
                    Color colour = ping.Color;
                    painter.fillColor = new Color(colour.r, colour.g, colour.b, 0.55f * fade);
                    painter.strokeColor = new Color(colour.r, colour.g, colour.b, 0.9f * fade);
                    painter.lineWidth = 1.5f;
                    painter.BeginPath();
                    painter.Arc(at, radius, 0f, 360f);
                    painter.Fill();
                    painter.Stroke();
                    float mark = PingLeastPixels * 0.6f;
                    painter.strokeColor = new Color(1f, 1f, 1f, fade);
                    painter.lineWidth = 2.2f;
                    painter.lineCap = LineCap.Round;
                    painter.BeginPath();
                    painter.MoveTo(at + new Vector2(0f, -mark));
                    painter.LineTo(at + new Vector2(0f, mark * 0.25f));
                    painter.Stroke();
                    painter.fillColor = new Color(1f, 1f, 1f, fade);
                    painter.BeginPath();
                    painter.Arc(at + new Vector2(0f, mark * 0.8f), 1.3f, 0f, 360f);
                    painter.Fill();
                }
            }
            else if (atlas != null && catalog != null)
            {
                C3MinimapSpriteSet sprites = catalog!.Markers;
                (NativeArray<C3MinimapObject>.ReadOnly markers, C3MinimapSprite? sprite) = layer switch
                {
                    C3MinimapLayers.PeaceBorders => (state.PeaceBorders, sprites.PeaceBorder),
                    C3MinimapLayers.Deposits => (state.Deposits, sprites.Deposit),
                    C3MinimapLayers.Alarms => (state.Alarms, sprites.Alarm),
                    _ => (state.Objects, (C3MinimapSprite?)null)
                };
                using var markerScope = DrawMarker.Auto();
                DrawMarkers(context, markers, sprite, shown, destination);
            }
        }

        private void ShowStarts(VisualElement layer)
        {
            layer.Clear();
            foreach ((Vector2 position, string text, int color, string name, float offset) in state.Starts)
            {
                Label label = new(text) { name = name };
                label.AddToClassList("c3-spawn-marker");
                if (color >= 0)
                {
                    label.AddToClassList("c3-spawn-color-" + color);
                    if (process != null)
                    {
                        Color ring = C3Objects.C3PlayerColors.Of(process, color, catalog?.Addons);
                        label.style.borderTopColor = label.style.borderBottomColor =
                            label.style.borderLeftColor = label.style.borderRightColor = ring;
                    }
                }
                if (offset != 0) label.style.translate = new Translate(offset, 0);
                label.userData = position;
                Place(label);
                layer.Add(label);
            }
        }

        private void Place(VisualElement label)
        {
            Vector2 shown = ToElement((Vector2)label.userData);
            label.style.left = Length.Percent(shown.x * 100);
            label.style.top = Length.Percent((1 - shown.y) * 100);
        }

        // sprite: one for every marker, or none to pick each object's own.
        private void DrawMarkers(MeshGenerationContext context, NativeArray<C3MinimapObject>.ReadOnly markers,
            C3MinimapSprite? sprite, Rect shown, Rect destination)
        {
            VisualElement layer = context.visualElement;
            float pointPixels = layer.panel.scaledPixelsPerPoint;
            Rect world = layer.worldBound;
            if (!markerVertices.IsCreated)
            {
                markerVertices = new NativeList<Vertex>(Allocator.Persistent);
                markerIndices = new NativeList<ushort>(Allocator.Persistent);
            }
            for (int offset = 0; offset < markers.Length; offset += MarkersPerMesh)
            {
                int count = Math.Min(MarkersPerMesh, markers.Length - offset);
                MeshWriteData mesh = context.Allocate(count * 4, count * 6, atlas);
                markerVertices.ResizeUninitialized(count * 4);
                markerIndices.ResizeUninitialized(count * 6);
                new BuildMarkerMeshJob
                {
                    Markers = markers,
                    Offset = offset,
                    Sprites = catalog!.Markers,
                    FallbackColors = fallbackColors,
                    Fixed = sprite.HasValue,
                    Sprite = sprite.GetValueOrDefault(),
                    Destination = destination,
                    // Markers keep their size at any zoom.
                    Scale = shown.size / catalog!.WidgetSize,
                    Texels = new Vector2(atlas!.width, atlas.height),
                    Origin = world.position * pointPixels,
                    Pixels = pointPixels * world.width / shown.width,
                    Vertices = markerVertices.AsArray(),
                    Indices = markerIndices.AsArray()
                }.Run();
                mesh.SetAllVertices(markerVertices.AsArray());
                mesh.SetAllIndices(markerIndices.AsArray());
            }
        }

        [BurstCompile]
        private struct BuildMarkerMeshJob : IJob
        {
            [ReadOnly] public NativeArray<C3MinimapObject>.ReadOnly Markers;
            public int Offset;
            public C3MinimapSpriteSet Sprites;
            public FixedList128Bytes<Color32> FallbackColors;
            public bool Fixed;
            public C3MinimapSprite Sprite;
            public Rect Destination;
            public Vector2 Scale, Texels, Origin;
            public float Pixels;
            public NativeArray<Vertex> Vertices;
            public NativeArray<ushort> Indices;

            public void Execute()
            {
                for (int index = 0; index < Vertices.Length / 4; index++)
                {
                    C3MinimapObject marker = Markers[Offset + index];
                    C3MinimapSprite sprite = Fixed ? Sprite : Sprites.Of(marker);
                    Color tint = Color.white;
                    if (!Fixed && !marker.Selected && marker.Color >= Sprites.Units.Length && FallbackColors.Length > 0)
                        tint = FallbackColors[Mathf.Clamp(marker.Color, 0, FallbackColors.Length - 1)];
                    // Whole screen pixels on the pixel grid, never fewer than the
                    // cell's texels: point sampling then drops no outline texel
                    // and draws every marker alike.
                    Rect uv = sprite.Uv;
                    Vector2 texels = uv.size * Texels;
                    Vector2 size = new(
                        Mathf.Max(Mathf.Round(texels.x), Mathf.Round(sprite.Size.x * Scale.x * Pixels)),
                        Mathf.Max(Mathf.Round(texels.y), Mathf.Round(sprite.Size.y * Scale.y * Pixels)));
                    Vector2 corner = ToElementPosition(marker.Position, Destination) * Pixels + Origin - size * .5f;
                    corner = new Vector2(Mathf.Round(corner.x), Mathf.Round(corner.y));
                    Vector2 half = size * (.5f / Pixels);
                    Vector2 point = (corner - Origin) / Pixels + half;
                    int first = index * 4;
                    Vertices[first] = Vertex(point.x - half.x, point.y - half.y, uv.xMin, uv.yMax, tint);
                    Vertices[first + 1] = Vertex(point.x + half.x, point.y - half.y, uv.xMax, uv.yMax, tint);
                    Vertices[first + 2] = Vertex(point.x + half.x, point.y + half.y, uv.xMax, uv.yMin, tint);
                    Vertices[first + 3] = Vertex(point.x - half.x, point.y + half.y, uv.xMin, uv.yMin, tint);
                    int triangle = index * 6;
                    Indices[triangle] = (ushort)first;
                    Indices[triangle + 1] = (ushort)(first + 1);
                    Indices[triangle + 2] = (ushort)(first + 2);
                    Indices[triangle + 3] = (ushort)(first + 2);
                    Indices[triangle + 4] = (ushort)(first + 3);
                    Indices[triangle + 5] = (ushort)first;
                }
            }
        }

        private static Vector2 ToElementPosition(Vector2 position, Rect destination) => new(
            destination.xMin + position.x * destination.width,
            destination.yMax - position.y * destination.height);

        private static void WriteQuad(MeshWriteData mesh, Rect rect, Color tint)
        {
            mesh.SetNextVertex(Vertex(rect.xMin, rect.yMin, 0f, 1f, tint));
            mesh.SetNextVertex(Vertex(rect.xMax, rect.yMin, 1f, 1f, tint));
            mesh.SetNextVertex(Vertex(rect.xMax, rect.yMax, 1f, 0f, tint));
            mesh.SetNextVertex(Vertex(rect.xMin, rect.yMax, 0f, 0f, tint));
            mesh.SetNextIndex(0);
            mesh.SetNextIndex(1);
            mesh.SetNextIndex(2);
            mesh.SetNextIndex(2);
            mesh.SetNextIndex(3);
            mesh.SetNextIndex(0);
        }

        private static Vertex Vertex(float x, float y, float u, float v, Color tint) => new()
        {
            position = new Vector3(x, y, UnityEngine.UIElements.Vertex.nearZ),
            tint = tint,
            uv = new Vector2(u, v)
        };
    }
}
