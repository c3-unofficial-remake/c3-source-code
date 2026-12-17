// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // A long list of headed groups on its owner's skin: lines of a set
    // height, built as they come near the view (a long list builds only what
    // shows), a line growing to what its content needs, and the heading of
    // the group scrolled into pinned over the list's top until the next one
    // pushes it off.
    public sealed class C3GroupedList : VisualElement
    {
        public const string LineClass = "c3-grouped-list-line";
        private readonly VisualElement rows = new() { name = "lines" };
        // The pinned heading in its own clip over the view: at a fractional
        // scale a pixel of its own above the view's top, as the rows show in
        // the screen pixel that edge falls in.
        private readonly VisualElement pinClip = new() { name = "pinned-clip", pickingMode = PickingMode.Ignore };
        private readonly VisualElement pinned = new() { name = "pinned-heading", pickingMode = PickingMode.Ignore };
        private readonly List<VisualElement> lines = new();
        private float[] tops = Array.Empty<float>(), heights = Array.Empty<float>();
        private bool[] built = Array.Empty<bool>();
        private (int Line, float Strip)[] headings = Array.Empty<(int, float)>();
        private Func<int, VisualElement>? build;
        private Func<int, VisualElement>? pinnedHeading;
        private float pinnedHeight;
        private int pinnedIndex = -1;
        private bool everyLine;

        public C3GroupedList()
        {
            AddToClassList("c3-grouped-list");
            Scroll = new C3ScrollView { ShowMetalDivider = true };
            Scroll.style.flexGrow = 1;
            // The rail stays, so the lines hold still as others come and go.
            Scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            Scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            rows.style.paddingTop = rows.style.paddingBottom = Pad;
            Scroll.Add(rows);
            Add(Scroll);
            pinClip.style.position = pinned.style.position = Position.Absolute;
            pinClip.style.overflow = Overflow.Hidden;
            pinned.style.left = pinned.style.right = 0;
            pinClip.Add(pinned);
            Add(pinClip);
            Scroll.verticalScroller.valueChanged += _ =>
            {
                Fill();
                Pin();
            };
            Scroll.contentViewport.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                Fill();
                Pin();
            });
        }

        // The list's padding over its first line and under its last.
        private const float Pad = (float)C3Space.Tight;

        public C3ScrollView Scroll { get; }

        // Every line built at once, as a test that reads them all needs.
        public bool BuildsEveryLine
        {
            get => everyLine;
            set
            {
                everyLine = value;
                Fill();
            }
        }

        // lineHeights: each line's own; headings: the heading lines and where
        // each one's strip starts within it; pinnedHeading: a heading as the
        // list pins it, pinnedHeight tall. The scroll stays where it was.
        public void SetLines(IReadOnlyList<float> lineHeights, IReadOnlyList<(int Line, float Strip)> headingLines,
            Func<int, VisualElement> line, Func<int, VisualElement> heading, float headingHeight)
        {
            float scroll = Scroll.scrollOffset.y;
            rows.Clear();
            lines.Clear();
            heights = new float[lineHeights.Count];
            tops = new float[lineHeights.Count];
            built = new bool[lineHeights.Count];
            for (int index = 0; index < heights.Length; index++)
            {
                heights[index] = lineHeights[index];
                var element = new VisualElement();
                element.AddToClassList(LineClass);
                element.style.height = heights[index];
                element.style.flexShrink = 0;
                rows.Add(element);
                lines.Add(element);
            }
            Measure();
            headings = new (int, float)[headingLines.Count];
            for (int index = 0; index < headings.Length; index++) headings[index] = headingLines[index];
            build = line;
            pinnedHeading = heading;
            pinnedHeight = headingHeight;
            pinnedIndex = -1;
            Scroll.schedule.Execute(() => Scroll.scrollOffset = new Vector2(0, scroll));
            Fill(scroll);
            Pin();
        }

        // A line at least this tall, as its content needs.
        public void Grow(int index, float height)
        {
            if (index >= heights.Length || height <= heights[index] + 0.5f) return;
            heights[index] = height;
            lines[index].style.height = height;
            Measure();
            Pin();
        }

        private void Measure()
        {
            float y = Pad;
            for (int index = 0; index < tops.Length; index++)
            {
                tops[index] = y;
                y += heights[index];
            }
        }

        private void Fill() => Fill(Scroll.scrollOffset.y);

        // The lines within a view's height of the shown part, built once.
        private void Fill(float top)
        {
            if (build == null) return;
            float view = Scroll.contentViewport.layout.height;
            if (float.IsNaN(view) || view < 1) view = 1000;
            for (int index = 0; index < lines.Count; index++)
            {
                if (built[index]) continue;
                if (!everyLine && (tops[index] + heights[index] < top - view || tops[index] > top + 2 * view)) continue;
                built[index] = true;
                lines[index].Add(build(index));
            }
        }

        // The last heading whose strip has reached the list's top, pushed up
        // by the next as it arrives. From the lines' own layout, not their
        // drawn bounds, which lag a scroll by a frame.
        private void Pin()
        {
            float top = Scroll.scrollOffset.y;
            float StripTop(int index) => tops[headings[index].Line] + headings[index].Strip;
            int current = -1;
            for (int index = 0; index < headings.Length && StripTop(index) <= top + 0.5f; index++) current = index;
            pinClip.style.display = pinned.style.display = current < 0 ? DisplayStyle.None : DisplayStyle.Flex;
            if (current < 0 || pinnedHeading == null) return;
            if (current != pinnedIndex)
            {
                pinned.Clear();
                pinned.Add(pinnedHeading(headings[current].Line));
                pinnedIndex = current;
            }
            float next = current + 1 < headings.Length ? StripTop(current + 1) - top : float.PositiveInfinity;
            VisualElement viewport = Scroll.contentViewport;
            if (float.IsNaN(viewport.layout.width)) return;
            Vector2 at = this.WorldToLocal(viewport.worldBound.position);
            float edge = viewport.worldBound.yMin * (panel?.scaledPixelsPerPoint ?? 1);
            float lift = edge - Mathf.Floor(edge + 0.001f) > 0.001f ? 1 : 0;
            pinClip.style.left = at.x;
            pinClip.style.top = at.y - lift;
            pinClip.style.width = viewport.layout.width;
            pinClip.style.height = viewport.layout.height + lift;
            pinned.style.top = Math.Min(0, next - pinnedHeight);
        }
    }
}
