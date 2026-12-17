// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Terrain;
using C3UI.Controls;
using C3UI.Screens.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The pings in the world, drawn over the view and under every HUD panel,
    // light and translucent in the sender's colour so the ground shows
    // through. On the ground: two rings that breathe and a
    // half-ring that sweeps around them, each fading across its width or
    // along its length; over the point: an exclamation mark that rises from
    // it, or an action's item icon, more opaque than the rings so it reads,
    // and above that a still arrow pointing down at the point. A ping fades
    // and grows in as it comes, stays this lively until it expires, then
    // fades out; off the screen it is an arrow at the screen's edge that
    // points at it. Placed by viewport, so a capture at another size than
    // the screen draws it in place; the rings keep a least and a most size
    // on the screen, so they read at every zoom without covering a battle.
    internal sealed class C3PingOverlay : IDisposable
    {
        private const float InnerRingMetres = 1.4f;
        private const float OuterRingMetres = 2.6f;
        private const float SweepRingMetres = 3.4f;
        // The rings' band: this share of a ring's radius, fading outward.
        private const float BandShare = 0.22f;
        private const float BreathSeconds = 0.9f;
        private const float BreathShare = 0.08f;
        private const float SweepDegreesPerSecond = 240f;
        private const float SweepDegrees = 180f;
        // The outer ring's least and most radius on the screen.
        private const float LeastRingPixels = 48f;
        private const float MostRingPixels = 260f;
        // The mark's rise over the point, then its bob.
        private const float RisePixels = 18f;
        private const float RiseSeconds = 0.35f;
        private const float BobPixels = 4f;
        private const float MarkPixels = 44f;
        // The still arrow's tip over the point.
        private const float PointerPixels = 104f;
        private const float PointerWidthPixels = 30f;
        // The fade and growth in as a ping comes, and the fade out at its end.
        private const float AppearSeconds = 0.25f;
        private const float AppearFromScale = 0.8f;
        private const float FadeSeconds = 0.5f;
        // The rings' and arrow's most opacity, under the mark's.
        private const float RingOpacity = 0.55f;
        private const float MarkOpacity = 0.9f;
        private const int RingSegments = 48;
        private const int SweepSegments = 24;
        private const float IconPixels = 40f;
        private const float ArrowPixels = 26f;
        private const float EdgePixels = 48f;
        private static readonly Color Shade = new(0f, 0f, 0f, 0.35f);

        private readonly UnitControlView hud;
        private readonly VisualElement root = new() { name = "ping-markers", pickingMode = PickingMode.Ignore };
        private readonly List<VisualElement> plates = new();
        private readonly List<C3Image> images = new();
        private readonly List<(Vector2[] Points, int Count, bool Closed, Color Colour, float Width, bool Tapered)> lines = new();
        private readonly List<(Vector2 At, Color Colour)> marks = new();
        private readonly List<(Vector2 Tip, Color Colour)> pointers = new();
        private readonly List<(Vector2 At, Vector2 Direction, Color Colour)> arrows = new();
        private readonly List<string> icons = new();
        private readonly List<Vector2[]> pool = new();
        private int pooled;

        public C3PingOverlay(UnitControlView hud)
        {
            this.hud = hud;
            root.style.position = Position.Absolute;
            root.style.left = root.style.top = root.style.right = root.style.bottom = 0;
            root.generateVisualContent += Draw;
            hud.SetPingMarkers(root);
        }

        // What the last frame showed: pings drawn in the view, arrows at the
        // edge, and the icons over the actions.
        internal int Rings { get; private set; }
        internal int Arrows => arrows.Count;
        internal IReadOnlyList<string> Icons => icons;

        public void Show(Camera? camera, C3GroundProjection projection, IReadOnlyList<C3PingMarker> pings, double now)
        {
            lines.Clear();
            marks.Clear();
            pointers.Clear();
            arrows.Clear();
            icons.Clear();
            pooled = 0;
            Rings = 0;
            int plate = 0;
            if (camera != null && root.panel != null)
            {
                foreach (C3PingMarker ping in pings)
                {
                    if (ping.Stroke.Length > 0) continue;
                    float age = (float)(now - ping.Created);
                    float left = C3MatchNotices.PingSeconds - age;
                    if (age < 0f || left <= 0f) continue;
                    float appear = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(age / AppearSeconds));
                    float fade = appear * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(left / FadeSeconds));
                    float grow = Mathf.Lerp(AppearFromScale, 1f, appear);
                    Color colour = ping.Colour;
                    Vector3 ground = new(ping.Point.x, projection.Height(ping.Point.x, ping.Point.y), ping.Point.y);
                    Vector3 seen = camera.WorldToViewportPoint(ground);
                    bool inView = seen.z > camera.nearClipPlane && seen.x >= 0f && seen.x <= 1f && seen.y >= 0f && seen.y <= 1f;
                    if (!inView)
                    {
                        Arrow(camera, seen, WithAlpha(colour, fade));
                        continue;
                    }
                    Rings++;
                    Vector2 centre = PanelPoint(seen);
                    // Metres to pixels here, for the rings' least and most size.
                    float pixels = Vector2.Distance(centre, PanelPoint(camera.WorldToViewportPoint(ground + Vector3.right)));
                    float scale = grow * (pixels <= 0f ? 1f
                        : Mathf.Clamp(1f, LeastRingPixels / (OuterRingMetres * pixels), MostRingPixels / (OuterRingMetres * pixels)));
                    float breath = Mathf.Sin(age * Mathf.PI * 2f / BreathSeconds);
                    Band(camera, projection, ground, InnerRingMetres * scale * (1f + BreathShare * breath), colour, fade);
                    Band(camera, projection, ground, OuterRingMetres * scale * (1f - BreathShare * breath), colour, fade);
                    Sweep(camera, projection, ground, SweepRingMetres * scale, age * SweepDegreesPerSecond, colour, fade);
                    // The mark rises from the point, then bobs above it.
                    float rise = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(age / RiseSeconds)) * RisePixels +
                        Mathf.Sin(age * Mathf.PI * 2f / BreathSeconds) * BobPixels * Mathf.Clamp01(age / RiseSeconds - 1f);
                    Vector2 mark = centre - new Vector2(0f, rise);
                    pointers.Add((centre - new Vector2(0f, PointerPixels * grow), WithAlpha(colour, fade * RingOpacity)));
                    if (ping.Icon.Length == 0)
                    {
                        marks.Add((mark, WithAlpha(colour, fade * MarkOpacity)));
                        continue;
                    }
                    icons.Add(ping.Icon);
                    Plate(plate++, ping.Icon, mark, colour, fade);
                }
            }
            for (int index = plate; index < plates.Count; index++) plates[index].style.display = DisplayStyle.None;
            root.MarkDirtyRepaint();
        }

        // A ring on the ground, its points raised a little over the terrain
        // so it follows slopes without sinking into them: loops from its
        // radius outward, each fainter than the last.
        private void Band(Camera camera, C3GroundProjection projection, Vector3 centre, float radius, Color colour, float fade)
        {
            const int Loops = 5;
            float width = radius * BandShare;
            Lines(Ring(camera, projection, centre, radius, 0f, 360f, RingSegments), RingSegments, true,
                WithAlpha(Shade, Shade.a * fade), 5f, false);
            for (int loop = 0; loop < Loops; loop++)
            {
                float t = loop / (float)(Loops - 1);
                Lines(Ring(camera, projection, centre, radius + width * t, 0f, 360f, RingSegments), RingSegments, true,
                    WithAlpha(colour, fade * RingOpacity * Mathf.Lerp(1f, 0.1f, t)), Mathf.Lerp(3.4f, 2.2f, t), false);
            }
        }

        // A half-ring that sweeps around the point, bright at its head and
        // fading along its tail.
        private void Sweep(Camera camera, C3GroundProjection projection, Vector3 centre, float radius, float head,
            Color colour, float fade)
        {
            Vector2[] points = Ring(camera, projection, centre, radius, head - SweepDegrees, head, SweepSegments + 1);
            Lines(points, SweepSegments + 1, false, WithAlpha(Shade, Shade.a * fade), 6f, true);
            Lines(points, SweepSegments + 1, false, WithAlpha(colour, fade * RingOpacity), 3.6f, true);
        }

        private Vector2[] Ring(Camera camera, C3GroundProjection projection, Vector3 centre, float radius,
            float fromDegrees, float toDegrees, int count)
        {
            if (pooled == pool.Count) pool.Add(new Vector2[RingSegments + 1]);
            Vector2[] points = pool[pooled++];
            bool closed = toDegrees - fromDegrees >= 360f;
            for (int index = 0; index < count; index++)
            {
                float t = closed ? index / (float)count : index / (float)(count - 1);
                float angle = Mathf.Lerp(fromDegrees, toDegrees, t) * Mathf.Deg2Rad;
                float x = centre.x + Mathf.Cos(angle) * radius, z = centre.z + Mathf.Sin(angle) * radius;
                points[index] = PanelPoint(camera.WorldToViewportPoint(new Vector3(x, projection.Height(x, z) + 0.1f, z)));
            }
            return points;
        }

        private void Lines(Vector2[] points, int count, bool closed, Color colour, float width, bool tapered) =>
            lines.Add((points, count, closed, colour, width, tapered));

        // An arrow inside the screen's edge, on the line from its centre
        // towards the point; behind the camera, the line flips.
        private void Arrow(Camera camera, Vector3 seen, Color colour)
        {
            Vector2 size = root.layout.size;
            Vector2 toward = new Vector2(seen.x - 0.5f, 0.5f - seen.y) * size;
            if (seen.z <= camera.nearClipPlane) toward = -toward;
            if (toward.sqrMagnitude < 1e-4f) return;
            Vector2 half = size * 0.5f - new Vector2(EdgePixels, EdgePixels);
            float scale = Mathf.Min(half.x / Mathf.Max(Mathf.Abs(toward.x), 1e-4f), half.y / Mathf.Max(Mathf.Abs(toward.y), 1e-4f));
            arrows.Add((size * 0.5f + toward * scale, toward.normalized, colour));
        }

        private void Plate(int index, string icon, Vector2 at, Color colour, float fade)
        {
            while (plates.Count <= index)
            {
                var plate = new VisualElement { pickingMode = PickingMode.Ignore };
                plate.style.position = Position.Absolute;
                plate.style.width = plate.style.height = IconPixels;
                plate.style.backgroundColor = Shade;
                plate.style.borderTopWidth = plate.style.borderBottomWidth =
                    plate.style.borderLeftWidth = plate.style.borderRightWidth = 1.5f;
                plate.style.borderTopLeftRadius = plate.style.borderTopRightRadius =
                    plate.style.borderBottomLeftRadius = plate.style.borderBottomRightRadius = 4f;
                var image = new C3Image { pickingMode = PickingMode.Ignore };
                image.style.flexGrow = 1;
                plate.Add(image);
                root.Add(plate);
                plates.Add(plate);
                images.Add(image);
            }
            VisualElement shown = plates[index];
            shown.style.display = DisplayStyle.Flex;
            shown.style.left = at.x - IconPixels * 0.5f;
            shown.style.top = at.y - IconPixels;
            shown.style.opacity = fade * MarkOpacity;
            shown.style.borderTopColor = shown.style.borderBottomColor =
                shown.style.borderLeftColor = shown.style.borderRightColor = colour;
            if (images[index].Source != icon) images[index].Source = icon;
        }

        private void Draw(MeshGenerationContext context)
        {
            Painter2D painter = context.painter2D;
            painter.lineJoin = LineJoin.Round;
            painter.lineCap = LineCap.Round;
            foreach ((Vector2[] points, int count, bool closed, Color colour, float width, bool tapered) in lines)
            {
                if (!tapered)
                {
                    painter.strokeColor = colour;
                    painter.lineWidth = width;
                    painter.BeginPath();
                    painter.MoveTo(points[0]);
                    for (int index = 1; index < count; index++) painter.LineTo(points[index]);
                    if (closed) painter.ClosePath();
                    painter.Stroke();
                    continue;
                }
                // Brightest at the head, the last point.
                for (int index = 1; index < count; index++)
                {
                    float t = index / (float)(count - 1);
                    painter.strokeColor = WithAlpha(colour, colour.a * t);
                    painter.lineWidth = width * Mathf.Lerp(0.5f, 1f, t);
                    painter.BeginPath();
                    painter.MoveTo(points[index - 1]);
                    painter.LineTo(points[index]);
                    painter.Stroke();
                }
            }
            foreach ((Vector2 tip, Color colour) in pointers)
                Chevron(painter, tip, PointerWidthPixels, colour);
            foreach ((Vector2 at, Color colour) in marks)
            {
                // An exclamation mark standing in the rings' middle, risen
                // from the point.
                Vector2 top = at - new Vector2(0f, MarkPixels), bottom = at - new Vector2(0f, MarkPixels * 0.38f);
                Vector2 dot = at - new Vector2(0f, MarkPixels * 0.1f);
                Color shade = WithAlpha(Shade, Shade.a * colour.a * 1.4f);
                Bar(painter, top, bottom, shade, 10f);
                Disc(painter, dot, 6.5f, shade);
                Bar(painter, top, bottom, colour, 6f);
                Disc(painter, dot, 4f, colour);
            }
            foreach ((Vector2 at, Vector2 direction, Color colour) in arrows)
                Triangle(painter, at + direction * ArrowPixels * 0.6f, direction, ArrowPixels * 1.4f, colour);
        }

        // A triangle with its tip at the point, pointing along the direction.
        private static void Triangle(Painter2D painter, Vector2 tip, Vector2 direction, float width, Color colour)
        {
            Vector2 side = new(-direction.y, direction.x);
            Vector2 back = tip - direction * width * 0.75f;
            painter.strokeColor = WithAlpha(Shade, Shade.a * colour.a);
            painter.fillColor = colour;
            painter.lineWidth = 3f;
            painter.BeginPath();
            painter.MoveTo(tip);
            painter.LineTo(back + side * width * 0.5f);
            painter.LineTo(back - side * width * 0.5f);
            painter.ClosePath();
            painter.Fill();
            painter.Stroke();
        }

        // A light arrow pointing down at the point: a translucent fill
        // under a thin outline in the same colour.
        private static void Chevron(Painter2D painter, Vector2 tip, float width, Color colour)
        {
            Vector2 left = tip + new Vector2(-width * 0.5f, -width * 0.6f);
            Vector2 right = tip + new Vector2(width * 0.5f, -width * 0.6f);
            Vector2 notch = tip + new Vector2(0f, -width * 0.35f);
            painter.fillColor = WithAlpha(colour, colour.a * 0.6f);
            painter.strokeColor = WithAlpha(colour, Mathf.Min(1f, colour.a * 1.5f));
            painter.lineWidth = 2.5f;
            painter.BeginPath();
            painter.MoveTo(tip);
            painter.LineTo(left);
            painter.LineTo(notch);
            painter.LineTo(right);
            painter.ClosePath();
            painter.Fill();
            painter.Stroke();
        }

        private static void Bar(Painter2D painter, Vector2 from, Vector2 to, Color colour, float width)
        {
            painter.strokeColor = colour;
            painter.lineWidth = width;
            painter.BeginPath();
            painter.MoveTo(from);
            painter.LineTo(to);
            painter.Stroke();
        }

        private static void Disc(Painter2D painter, Vector2 at, float radius, Color colour)
        {
            painter.fillColor = colour;
            painter.BeginPath();
            painter.Arc(at, radius, 0f, 360f);
            painter.Fill();
        }

        private static Color WithAlpha(Color colour, float alpha) => new(colour.r, colour.g, colour.b, alpha);

        // A viewport point in the overlay's own space, which fills the screen.
        private Vector2 PanelPoint(Vector3 viewport) =>
            new(viewport.x * root.layout.width, (1f - viewport.y) * root.layout.height);

        public void Dispose()
        {
            root.generateVisualContent -= Draw;
            hud.SetPingMarkers(null);
        }
    }
}
