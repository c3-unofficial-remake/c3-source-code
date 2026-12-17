// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Statistics
{
    internal sealed class C3StatisticsTimeRange : C3Flex
    {
        private readonly C3Slider timeline = new() { name = "statistics-time-range", focusable = false };
        private readonly C3Image span = new() { Source = "hud-material://misc.color.orange", pickingMode = PickingMode.Ignore };
        private readonly C3IconButton reset = new("refresh") { name = "full-match" };
        private readonly C3Image start;
        private readonly C3Image finish;
        private Vector2 shown;
        public event Action<Vector2?>? Changed;

        public C3StatisticsTimeRange(C3UiText text)
        {
            AddToClassList("c3-statistics-time-range");
            Direction = C3FlexDirection.Row;
            Align = C3FlexAlign.Center;
            style.left = C3StatisticsChart.Left;
            style.right = C3StatisticsChart.Right;
            Add(timeline);
            span.AddToClassList("c3-statistics-range-span");
            timeline.Q(className: BaseSlider<float>.trackerUssClassName).Add(span);

            // The two endpoints own the gesture instead of the slider's single playhead.
            var handles = new VisualElement { tooltip = text.Key("ui.statistics.time_range", "Time range") };
            handles.AddToClassList("c3-fill");
            Add(handles);
            start = Marker("range-start", true);
            finish = Marker("range-end", false);
            handles.RegisterCallback<GeometryChangedEvent>(_ => PlaceHandles());
            handles.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || evt.clickCount != 2) return;
                evt.StopImmediatePropagation();
                Changed?.Invoke(null);
            }, TrickleDown.TrickleDown);
            C3PointerDrag.Register(handles, handles, () => shown, (range, delta) =>
            {
                float shift = Mathf.Clamp(Seconds(delta), -range.x, timeline.highValue - range.y);
                Change(range + Vector2.one * shift);
            }, evt => evt.target == handles);
            reset.tooltip = text.Key("ui.statistics.full_match", "Full match");
            reset.clicked += () => Changed?.Invoke(null);
            Add(reset);

            float Seconds(Vector2 delta) => Mathf.Round(delta.x * timeline.highValue / handles.contentRect.width);

            C3Image Marker(string name, bool left)
            {
                var marker = new C3Image { name = name, Source = "hud-material://slider.btn.normal", pickingMode = PickingMode.Position };
                marker.AddToClassList("c3-statistics-range-marker");
                handles.Add(marker);
                C3PointerDrag.Register(marker, handles, () => shown, (range, delta) =>
                    Change(left ? new Vector2(range.x + Seconds(delta), range.y) : new Vector2(range.x, range.y + Seconds(delta))));
                return marker;
            }
        }

        private void Change(Vector2 value)
        {
            Vector2 range = Clamp(value, timeline.highValue, shown);
            if (range == shown) return;
            Changed?.Invoke(range.x == 0 && range.y == timeline.highValue ? null : range);
        }

        internal static Vector2 Clamp(Vector2 range, float end, Vector2 previous = default)
        {
            end = Mathf.Max(1, end);
            float start = Mathf.Clamp(range.x, 0, end - 1);
            float finish = Mathf.Clamp(range.y, 1, end);
            if (finish - start < 1)
            {
                if (range.x == previous.x) finish = start + 1;
                else start = finish - 1;
            }
            return new Vector2(start, finish);
        }

        // A one-second range can be narrower than a pixel. Keep both handles reachable.
        private void PlaceHandles()
        {
            float width = start.parent.contentRect.width;
            if (!float.IsFinite(width) || width <= 0 || !float.IsFinite(start.layout.width)) return;
            float left = width * shown.x / timeline.highValue;
            float right = width * shown.y / timeline.highValue;
            float offset = Mathf.Max(0, start.layout.width - (right - left)) / 2;
            start.style.left = left - offset;
            finish.style.left = right + offset;
        }

        public void Show(float end, Vector2? range)
        {
            timeline.highValue = end;
            shown = range ?? new Vector2(0, end);
            span.style.left = Length.Percent(100 * shown.x / end);
            PlaceHandles();
            span.style.width = Length.Percent(100 * (shown.y - shown.x) / end);
            reset.style.display = shown.x > 0 || shown.y < end ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }
}
