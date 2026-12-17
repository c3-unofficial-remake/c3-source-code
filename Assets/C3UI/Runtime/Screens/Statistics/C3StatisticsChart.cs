// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3UI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    public sealed class C3ChartSeries
    {
        private readonly Func<float, float>? evaluate;

        public C3ChartSeries(string name, Color color, IReadOnlyList<Vector2> points) : this(name, color, points, null)
        {
        }

        internal C3ChartSeries(string name, Color color, IReadOnlyList<Vector2> points, Func<float, float>? evaluate)
        {
            Name = name;
            Color = color;
            Points = points;
            this.evaluate = evaluate;
        }

        public string Name { get; }
        public Color Color { get; }
        // x in game seconds, y the value; x ascending.
        public IReadOnlyList<Vector2> Points { get; }
        public float Width { get; set; } = 2f;
        public bool Fill { get; set; }
        internal bool MarkEnd { get; set; }
        internal float? FinishedAt { get; set; }
        internal string? FinishedStatus { get; set; }
        internal bool SampleBetweenPoints => evaluate != null;

        // The value at a time on the drawn line, or null outside it.
        public float? ValueAt(float seconds)
        {
            if (Points.Count == 0) return null;
            if (evaluate != null)
                return seconds < Points[0].x || seconds > Points[^1].x ? null : evaluate(seconds);
            if (seconds < Points[0].x - 0.001f || seconds > Points[^1].x + 0.001f) return null;
            int low = 0, high = Points.Count - 1;
            while (low + 1 < high)
            {
                int middle = (low + high) / 2;
                if (Points[middle].x < seconds) low = middle;
                else high = middle;
            }
            Vector2 a = Points[low], b = Points[high];
            return b.x <= a.x ? b.y : Mathf.Lerp(a.y, b.y, (seconds - a.x) / (b.x - a.x));
        }
    }

    // A line chart drawn on paper: lines, ticks and end markers redraw when
    // the data or size changes; the hover guide, the pinned time and their
    // dots on a layer of their own, so moving the pointer never redraws the
    // lines. A click pins a time, a drag zooms.
    public sealed class C3StatisticsChart : VisualElement
    {
        // Inset the scales, header and time rail from the burnt edges.
        internal const float Left = 110, Right = 60;
        private const float Top = 62, Bottom = 68;
        private const int Divisions = 7;
        // A press that moves less than this is a click: it pins, never zooms.
        private const float ClickSlop = 4;
        private static readonly Color Ink = new(0.24f, 0.17f, 0.10f);
        private static readonly Color Grid = new(0.24f, 0.17f, 0.10f, 0.40f);
        private static readonly Color Outline = new(0.14f, 0.10f, 0.07f, 0.66f);
        private readonly VisualElement plot;
        private readonly VisualElement hover;
        private readonly VisualElement labels;
        private readonly VisualElement anchor;
        private readonly C3Flex readout;
        private IReadOnlyList<C3ChartSeries> series = Array.Empty<C3ChartSeries>();
        private readonly List<List<Vector2>> visiblePoints = new();
        private float startSeconds;
        private float endSeconds = 1;
        private float maximum = Divisions;
        private float? hoverSeconds;
        private float? guideSeconds;
        private float? pinnedSeconds;
        private C3Tooltip? chartTooltip;
        private int? selecting;
        private float pressX;
        private float currentX;
        private Vector2 pressedAt;
        // The press went past the click slop at some point: it is a drag
        // even if it comes back.
        private bool dragged;
        internal event Action<Vector2?>? RangeSelected;
        // A click pinned a time, or cleared it with null.
        internal event Action<float?>? PinChanged;
        // The pinned time in view, or null; the tracks below draw it too.
        internal event Action<float?>? PinShown;

        public C3StatisticsChart()
        {
            AddToClassList("c3-statistics-chart");
            generateVisualContent += ShadeEdges;
            plot = new VisualElement { name = "plot", pickingMode = PickingMode.Ignore };
            plot.AddToClassList("c3-fill");
            plot.generateVisualContent += DrawLines;
            Add(plot);
            labels = new VisualElement { name = "labels", pickingMode = PickingMode.Ignore };
            labels.AddToClassList("c3-fill");
            Add(labels);
            hover = new VisualElement { name = "hover" };
            hover.AddToClassList("c3-fill");
            hover.generateVisualContent += DrawHover;
            Add(hover);
            anchor = new VisualElement { name = "hover-anchor", pickingMode = PickingMode.Ignore };
            anchor.style.position = Position.Absolute;
            anchor.style.width = 1;
            anchor.style.height = 1;
            Add(anchor);
            readout = new C3Flex { name = "pin-readout", Gap = C3Space.Hairline, pickingMode = PickingMode.Ignore };
            readout.AddToClassList("c3-statistics-pin-readout");
            readout.style.display = DisplayStyle.None;
            readout.RegisterCallback<GeometryChangedEvent>(_ => PlaceReadout());
            Add(readout);
            hover.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button == 1 && selecting == null && pinnedSeconds != null && PlotRect.Contains(evt.localPosition))
                {
                    Pin(null);
                    evt.StopPropagation();
                    return;
                }
                if (evt.button != 0 || selecting != null || !PlotRect.Contains(evt.localPosition)) return;
                selecting = evt.pointerId;
                pressX = currentX = evt.localPosition.x;
                pressedAt = evt.localPosition;
                dragged = false;
                Hover(null);
                hover.CapturePointer(evt.pointerId);
                evt.StopPropagation();
            });
            hover.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (selecting == null) Hover(evt.localPosition);
                else if (selecting == evt.pointerId)
                {
                    Vector2 moved = (Vector2)evt.localPosition - pressedAt;
                    dragged |= Mathf.Abs(moved.x) >= ClickSlop || Mathf.Abs(moved.y) >= ClickSlop;
                    currentX = Mathf.Clamp(evt.localPosition.x, PlotRect.xMin, PlotRect.xMax);
                    hover.MarkDirtyRepaint();
                }
            });
            hover.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (selecting != evt.pointerId || evt.button != 0) return;
                Vector2 released = evt.localPosition;
                Vector2 moved = released - pressedAt;
                bool click = !dragged && Mathf.Abs(moved.x) < ClickSlop && Mathf.Abs(moved.y) < ClickSlop &&
                    PlotRect.Contains(released);
                Vector2? interval = Selection(pressX, released.x);
                CancelSelection(evt.pointerId);
                if (interval.HasValue) RangeSelected?.Invoke(interval);
                else if (click) PinAt(pressX);
                evt.StopPropagation();
            });
            hover.RegisterCallback<PointerCaptureOutEvent>(evt => CancelSelection(evt.pointerId));
            hover.RegisterCallback<PointerCancelEvent>(evt => CancelSelection(evt.pointerId));
            hover.RegisterCallback<DetachFromPanelEvent>(_ => selecting = null);
            hover.RegisterCallback<PointerLeaveEvent>(_ => Hover(null));
            RegisterCallback<GeometryChangedEvent>(_ => Layout());
        }

        private void CancelSelection(int pointerId)
        {
            if (selecting != pointerId) return;
            selecting = null;
            if (hover.HasPointerCapture(pointerId)) hover.ReleasePointer(pointerId);
            hover.MarkDirtyRepaint();
        }

        private Vector2? Selection(float from, float to)
        {
            to = Mathf.Clamp(to, PlotRect.xMin, PlotRect.xMax);
            if (Mathf.Abs(to - from) < ClickSlop) return null;
            float start = Mathf.Max(startSeconds, Mathf.Round(SecondsAt(Mathf.Min(from, to))));
            float end = Mathf.Min(endSeconds, Mathf.Round(SecondsAt(Mathf.Max(from, to))));
            return end - start >= 1 && (start > startSeconds || end < endSeconds) ? new Vector2(start, end) : null;
        }

        public string Title { get; set; } = string.Empty;

        // The shared tooltip; a chart without one shows no hover tooltip.
        public C3Tooltip? Tooltip
        {
            get => chartTooltip;
            set => chartTooltip = value;
        }

        // The tooltip for a time, given the visible series.
        public Func<float, C3TooltipContent?>? HoverContent { get; set; }
        // A line's value at a time as the pinned readout shows it.
        internal Func<C3ChartSeries, float, string>? ValueText { get; set; }
        internal float? Pinned => pinnedSeconds;
        // The pinned time lies in the visible range.
        internal bool PinVisible => pinnedSeconds is { } at && Contains(at);
        public Func<long, string> FormatValue { get; set; } = C3StatisticsReport.Number;
        // The hovered time, so a timeline below can draw the same guide.
        public event Action<float?>? Hovered;

        public Vector2 Range => new(startSeconds, endSeconds);

        internal IReadOnlyList<C3ChartSeries> Series => series;
        internal float Maximum => maximum;
        internal Rect PlotRect => Rect.MinMaxRect(Left, Top, contentRect.width - Right, contentRect.height - Bottom);

        public void SetData(IReadOnlyList<C3ChartSeries> values, float end, Vector2? range = null)
        {
            series = values;
            SetRange(range ?? new Vector2(0, Mathf.Max(1, end)));
        }

        internal void SetRange(Vector2 range)
        {
            startSeconds = range.x;
            endSeconds = range.y;
            visiblePoints.Clear();
            float highest = 0;
            foreach (C3ChartSeries line in series)
            {
                var slice = new List<Vector2>();
                foreach (Vector2 point in line.Points)
                    if (point.x >= startSeconds && point.x <= endSeconds &&
                        (point.x < endSeconds || slice.Count == 0 || slice[^1].x < endSeconds))
                        slice.Add(point);
                if (line.ValueAt(startSeconds) is { } first && (slice.Count == 0 || slice[0].x > startSeconds))
                    slice.Insert(0, new Vector2(startSeconds, first));
                if (line.ValueAt(endSeconds) is { } last && (slice.Count == 0 || slice[^1].x < endSeconds))
                    slice.Add(new Vector2(endSeconds, last));
                visiblePoints.Add(slice);
                foreach (Vector2 point in slice)
                    highest = Mathf.Max(highest, point.y);
            }
            maximum = Mathf.Max(1, Mathf.Ceil(highest / Divisions)) * Divisions;
            if (hoverSeconds is { } hoverAt && !Contains(hoverAt)) hoverSeconds = null;
            if (guideSeconds is { } guideAt && !Contains(guideAt)) guideSeconds = null;
            Layout();
            RefreshHover();
        }

        // The pinned time, kept while it is out of view and drawn again when
        // the range shows it.
        internal void SetPin(float? seconds)
        {
            pinnedSeconds = seconds;
            ShowPin();
        }

        // Clicking the pinned line again clears it; anywhere else moves it.
        private void PinAt(float x)
        {
            // Nothing drawn, nothing to read at a time.
            if (!HasData) return;
            if (PinVisible && Mathf.Abs(X(pinnedSeconds!.Value) - x) <= ClickSlop)
            {
                Pin(null);
                return;
            }
            // Kept fractional: a range of a second or two still pins where clicked.
            Pin(Mathf.Clamp(SecondsAt(x), startSeconds, endSeconds));
        }

        private bool HasData
        {
            get
            {
                foreach (C3ChartSeries line in series)
                    if (line.Points.Count > 0) return true;
                return false;
            }
        }

        private void Pin(float? seconds)
        {
            SetPin(seconds);
            PinChanged?.Invoke(seconds);
        }

        private void ShowPin()
        {
            hover.MarkDirtyRepaint();
            readout.Clear();
            bool shown = PinVisible && !float.IsNaN(contentRect.width) && contentRect.width > 0;
            readout.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            PinShown?.Invoke(PinVisible ? pinnedSeconds : null);
            if (!shown) return;
            float seconds = pinnedSeconds!.Value;
            readout.Add(ReadoutLabel(C3StatisticsReport.Clock(seconds), "c3-statistics-pin-time"));
            foreach (C3ChartSeries line in series)
            {
                var row = new C3Flex
                {
                    Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Tight, pickingMode = PickingMode.Ignore
                };
                var swatch = new VisualElement { pickingMode = PickingMode.Ignore };
                swatch.AddToClassList("c3-statistics-legend-swatch");
                swatch.style.backgroundColor = line.Color;
                row.Add(swatch);
                string value = ValueText?.Invoke(line, seconds) ??
                    (line.ValueAt(seconds) is { } amount ? FormatValue((long)Mathf.Round(amount)) : "—");
                row.Add(ReadoutLabel(line.Name + ": " + value));
                readout.Add(row);
            }
            PlaceReadout();
        }

        private static Label ReadoutLabel(string text, string? extra = null)
        {
            var label = new Label(text) { enableRichText = false, pickingMode = PickingMode.Ignore };
            label.AddToClassList("c3-statistics-ink");
            if (extra != null) label.AddToClassList(extra);
            return label;
        }

        // Beside the pinned line at the top of the plot, on the side with room.
        private void PlaceReadout()
        {
            if (!PinVisible || float.IsNaN(readout.layout.width)) return;
            float x = X(pinnedSeconds!.Value), gap = (float)C3Space.Inset;
            float left = x + gap + readout.layout.width <= PlotRect.xMax ? x + gap : x - gap - readout.layout.width;
            readout.style.left = Mathf.Max(PlotRect.xMin, left);
            readout.style.top = PlotRect.yMin + gap;
        }

        // A guide drawn without a pointer here, from the timeline below.
        public void SetGuide(float? seconds)
        {
            guideSeconds = seconds is { } at && Contains(at) ? at : null;
            hover.MarkDirtyRepaint();
            Hovered?.Invoke(hoverSeconds ?? guideSeconds);
        }

        internal bool Contains(float seconds) => seconds >= startSeconds && seconds <= endSeconds;

        public float X(float seconds) =>
            Left + (contentRect.width - Left - Right) * Mathf.InverseLerp(startSeconds, endSeconds, seconds);

        private float Y(float value) =>
            Top + (contentRect.height - Top - Bottom) * (1 - Mathf.Clamp01(value / maximum));

        public float SecondsAt(float x) =>
            Mathf.Lerp(startSeconds, endSeconds, (x - Left) / Mathf.Max(1, contentRect.width - Left - Right));

        internal static float[] TimeTicks(float start, float end)
        {
            var ticks = new float[Divisions + 1];
            for (int i = 0; i <= Divisions; i++) ticks[i] = Mathf.Lerp(start, end, (float)i / Divisions);
            return ticks;
        }

        private void Layout()
        {
            if (float.IsNaN(contentRect.width) || contentRect.width <= 0) return;
            labels.Clear();
            for (int index = 1; index <= Divisions; index++)
            {
                float value = maximum * index / Divisions;
                Label tick = Tick(FormatValue((long)Mathf.Round(value)));
                tick.style.right = contentRect.width - Left + 8;
                tick.style.top = Y(value) - 10;
                tick.style.unityTextAlign = TextAnchor.MiddleRight;
                labels.Add(tick);
            }
            foreach (float seconds in TimeTicks(startSeconds, endSeconds))
            {
                if (endSeconds - startSeconds < Divisions && seconds != startSeconds && seconds != endSeconds) continue;
                Label tick = Tick(C3StatisticsReport.Clock(seconds));
                tick.style.left = X(seconds) - 45;
                tick.style.width = 90;
                tick.style.top = contentRect.height - Bottom + 1;
                tick.style.unityTextAlign = TextAnchor.UpperCenter;
                labels.Add(tick);
            }
            plot.MarkDirtyRepaint();
            hover.MarkDirtyRepaint();
            ShowPin();
        }

        private static Label Tick(string text)
        {
            var label = new Label(text) { pickingMode = PickingMode.Ignore, enableRichText = false };
            label.AddToClassList("c3-statistics-chart-tick");
            label.style.position = Position.Absolute;
            return label;
        }

        // Extend the dark paper grain behind the scales without outlining the series.
        private void ShadeEdges(MeshGenerationContext context)
        {
            float w = contentRect.width, h = contentRect.height;
            if (w <= Left + Right || h <= Top + Bottom) return;
            Fade(new(0, 0), new(0, h), new(Left + 32, 0), 0.75f);
            Fade(new(w, 0), new(0, 0), new(0, Top + 12), 0.7f);
            Fade(new(0, h), new(w, h), new(0, -Bottom - 12), 0.65f);

            void Fade(Vector2 a, Vector2 b, Vector2 depth, float opacity)
            {
                MeshWriteData mesh = context.Allocate(6, 12);
                void Pair(float amount, float alpha)
                {
                    Color tint = new(0.10f, 0.045f, 0.015f, alpha);
                    mesh.SetNextVertex(new Vertex { position = a + depth * amount, tint = tint });
                    mesh.SetNextVertex(new Vertex { position = b + depth * amount, tint = tint });
                }
                Pair(0, opacity);
                Pair(0.64f, opacity * 0.75f);
                Pair(1, 0);
                for (ushort i = 0; i < 4; i += 2)
                {
                    mesh.SetNextIndex(i);
                    mesh.SetNextIndex((ushort)(i + 3));
                    mesh.SetNextIndex((ushort)(i + 1));
                    mesh.SetNextIndex(i);
                    mesh.SetNextIndex((ushort)(i + 2));
                    mesh.SetNextIndex((ushort)(i + 3));
                }
            }
        }

        private void DrawLines(MeshGenerationContext context)
        {
            float width = contentRect.width - Left - Right, height = contentRect.height - Top - Bottom;
            if (width <= 0 || height <= 0) return;
            Painter2D painter = context.painter2D;
            painter.lineWidth = 1;
            painter.strokeColor = Grid;
            for (int index = 0; index <= Divisions; index++)
            {
                float y = Y(maximum * index / Divisions);
                painter.BeginPath();
                painter.MoveTo(new Vector2(Left, y));
                painter.LineTo(new Vector2(Left + width, y));
                painter.Stroke();
            }
            foreach (float seconds in TimeTicks(startSeconds, endSeconds))
            {
                float x = X(seconds);
                painter.BeginPath();
                painter.MoveTo(new Vector2(x, Top));
                painter.LineTo(new Vector2(x, Top + height));
                painter.Stroke();
            }

            for (int index = 0; index < series.Count; index++)
            {
                C3ChartSeries line = series[index];
                List<Vector2> points = Screen(line, visiblePoints[index], width);
                if (points.Count == 0) continue;
                if (line.Fill && points.Count > 1)
                {
                    painter.fillColor = new Color(line.Color.r, line.Color.g, line.Color.b, 0.12f);
                    painter.BeginPath();
                    painter.MoveTo(new Vector2(points[0].x, Top + height));
                    painter.LineTo(points[0]);
                    Polyline(painter, points);
                    painter.LineTo(new Vector2(points[^1].x, Top + height));
                    painter.ClosePath();
                    painter.Fill();
                }
                painter.lineJoin = LineJoin.Bevel;
                painter.strokeColor = line.Color;
                painter.lineWidth = line.Width;
                Stroke(painter, points);
                if (line.MarkEnd && Contains(line.Points[^1].x)) Cross(painter, points[^1], Ink);
            }
        }

        private static void Stroke(Painter2D painter, List<Vector2> points)
        {
            if (points.Count == 1)
            {
                painter.BeginPath();
                painter.MoveTo(points[0]);
                painter.LineTo(points[0] + Vector2.right);
                painter.Stroke();
                return;
            }
            painter.BeginPath();
            painter.MoveTo(points[0]);
            Polyline(painter, points);
            painter.Stroke();
        }

        private static void Polyline(Painter2D painter, List<Vector2> points)
        {
            for (int index = 1; index < points.Count; index++) painter.LineTo(points[index]);
        }

        // At most two points per pixel column: the column's lowest and highest.
        private List<Vector2> Screen(C3ChartSeries line, IReadOnlyList<Vector2> values, float width)
        {
            var points = new List<Vector2>(Mathf.Min(values.Count, (int)width * 2 + 2));
            if (!line.SampleBetweenPoints && values.Count <= width)
            {
                foreach (Vector2 value in values) points.Add(new Vector2(X(value.x), Y(value.y)));
                return points;
            }
            int column = int.MinValue;
            Vector2 low = default, high = default;
            bool lowFirst = true;
            float nextPixel = values.Count == 0 ? 0 : Mathf.Floor(X(values[0].x)) + 1;
            foreach (Vector2 value in values)
            {
                float x = X(value.x);
                if (line.SampleBetweenPoints)
                    for (; nextPixel < x; nextPixel++)
                        if (line.ValueAt(SecondsAt(nextPixel)) is { } sample) Plot(new Vector2(nextPixel, Y(sample)));
                Plot(new Vector2(x, Y(value.y)));
                nextPixel = Mathf.Max(nextPixel, Mathf.Floor(x) + 1);
            }
            if (column != int.MinValue) Flush();
            return points;

            void Plot(Vector2 point)
            {
                int at = Mathf.FloorToInt(point.x);
                if (at != column)
                {
                    if (column != int.MinValue) Flush();
                    column = at;
                    low = high = point;
                    lowFirst = true;
                }
                else
                {
                    if (point.y > low.y)
                    {
                        low = point;
                        lowFirst = false;
                    }
                    if (point.y < high.y)
                    {
                        high = point;
                        lowFirst = true;
                    }
                }
            }

            void Flush()
            {
                if (low == high) points.Add(low);
                else if (lowFirst) { points.Add(low); points.Add(high); }
                else { points.Add(high); points.Add(low); }
            }
        }

        private static void Cross(Painter2D painter, Vector2 at, Color color)
        {
            painter.strokeColor = color;
            painter.lineWidth = 2;
            painter.BeginPath();
            painter.MoveTo(at + new Vector2(-5, -5));
            painter.LineTo(at + new Vector2(5, 5));
            painter.MoveTo(at + new Vector2(5, -5));
            painter.LineTo(at + new Vector2(-5, 5));
            painter.Stroke();
        }

        private static void Dot(Painter2D painter, Vector2 at, float radius, Color fill, Color edge)
        {
            painter.fillColor = edge;
            painter.BeginPath();
            painter.Arc(at, radius + 1.5f, 0, 360);
            painter.Fill();
            painter.fillColor = fill;
            painter.BeginPath();
            painter.Arc(at, radius, 0, 360);
            painter.Fill();
        }

        private void DrawHover(MeshGenerationContext context)
        {
            if (PinVisible)
            {
                Painter2D pin = context.painter2D;
                float pinX = X(pinnedSeconds!.Value);
                pin.strokeColor = Ink;
                pin.lineWidth = 2;
                pin.BeginPath();
                pin.MoveTo(new Vector2(pinX, PlotRect.yMin));
                pin.LineTo(new Vector2(pinX, PlotRect.yMax));
                pin.Stroke();
                foreach (C3ChartSeries line in series)
                    if (line.ValueAt(pinnedSeconds.Value) is { } value)
                        Dot(pin, new Vector2(pinX, Y(value)), 3.5f, line.Color, Outline);
            }
            if (selecting != null)
            {
                if (Selection(pressX, currentX) is not { } interval) return;
                float left = X(interval.x), right = X(interval.y);
                Painter2D band = context.painter2D;
                band.fillColor = new Color(Ink.r, Ink.g, Ink.b, 0.2f);
                band.strokeColor = Ink;
                band.lineWidth = 1;
                band.BeginPath();
                band.MoveTo(new Vector2(left, PlotRect.yMin));
                band.LineTo(new Vector2(right, PlotRect.yMin));
                band.LineTo(new Vector2(right, PlotRect.yMax));
                band.LineTo(new Vector2(left, PlotRect.yMax));
                band.ClosePath();
                band.Fill();
                band.Stroke();
                return;
            }
            float? seconds = hoverSeconds ?? guideSeconds;
            if (seconds == null) return;
            Painter2D painter = context.painter2D;
            float x = X(seconds.Value), height = contentRect.height - Top - Bottom;
            painter.strokeColor = new Color(Ink.r, Ink.g, Ink.b, 0.7f);
            painter.lineWidth = 1;
            painter.BeginPath();
            for (float y = Top; y < Top + height; y += 7)
            {
                painter.MoveTo(new Vector2(x, y));
                painter.LineTo(new Vector2(x, Mathf.Min(y + 4, Top + height)));
            }
            painter.Stroke();
            if (hoverSeconds == null) return;
            foreach (C3ChartSeries line in series)
            {
                float? value = line.ValueAt(seconds.Value);
                if (value != null) Dot(painter, new Vector2(x, Y(value.Value)), 4, line.Color, Outline);
            }
        }

        // The pointer at a point in the chart, or gone.
        internal void HoverAt(Vector2? position) => Hover(position);

        private void Hover(Vector2? position)
        {
            if (position is { } at && at.x >= Left - 4 && at.x <= contentRect.width - Right + 4 &&
                at.y >= Top - 8 && at.y <= contentRect.height - Bottom + 4)
            {
                hoverSeconds = SecondsAt(at.x);
            }
            else hoverSeconds = null;
            hover.MarkDirtyRepaint();
            Hovered?.Invoke(hoverSeconds);
            RefreshHover();
        }

        private void RefreshHover()
        {
            if (chartTooltip == null) return;
            C3TooltipContent? content = hoverSeconds is { } seconds ? HoverContent?.Invoke(seconds) : null;
            if (content == null || hoverSeconds == null)
            {
                chartTooltip.Hide();
                return;
            }
            // Right of the guide, low in the plot: the tooltip opens above it.
            anchor.style.left = X(hoverSeconds.Value) + 14;
            anchor.style.top = contentRect.height - Bottom - 10;
            chartTooltip.SetContent(content);
            if (chartTooltip.Anchor != anchor) chartTooltip.Show(anchor);
        }
    }
}
