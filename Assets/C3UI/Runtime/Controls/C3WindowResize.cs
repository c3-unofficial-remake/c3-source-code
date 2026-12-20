// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    internal static class C3WindowResize
    {
        // The grip lies over its parent's bottom-right corner and takes no
        // room from the content; a scrollbar that runs down to it keeps
        // clear of it (C3ScrollView.ClearsGrip).
        public static VisualElement Grip(VisualElement window, Vector2 minimum, Vector2 maximum) =>
            CreateGrip(window, minimum, maximum, null, null);

        public static VisualElement HorizontalGrip(VisualElement window, float minimumWidth, float maximumWidth, C3ScrollView scroll,
            float maximumHeight = float.PositiveInfinity) =>
            CreateGrip(window, new Vector2(minimumWidth, 0), new Vector2(maximumWidth, maximumHeight), scroll,
                () => window.resolvedStyle.height + RowsHeight(scroll.contentContainer) - scroll.contentViewport.layout.height);

        // The content is never shorter than its view (C3ScrollView), so its
        // own height cannot shrink the window: its rows' extent can.
        private static float RowsHeight(VisualElement content)
        {
            float bottom = 0;
            foreach (VisualElement row in content.Children())
                if (row.resolvedStyle.position != Position.Absolute && row.resolvedStyle.display != DisplayStyle.None)
                    bottom = Mathf.Max(bottom, row.layout.yMax + row.resolvedStyle.marginBottom);
            return bottom + content.resolvedStyle.paddingBottom + content.resolvedStyle.borderBottomWidth;
        }

        private static VisualElement CreateGrip(VisualElement window, Vector2 minimum, Vector2 maximum,
            C3ScrollView? scroll, Func<float>? contentHeight)
        {
            var grip = new VisualElement { name = "window-resize" };
            grip.AddToClassList("c3-window-resize");
            grip.AddToClassList("c3-cursor-resize-nwse");
            void Fit()
            {
                if (window.parent is not { panel: not null } parent ||
                    !float.IsFinite(window.resolvedStyle.width) || !float.IsFinite(window.resolvedStyle.height)) return;
                Rect area = parent.LocalToWorld(parent.contentRect);
                if (area.width <= 0 || area.height <= 0) return;
                float scale = Mathf.Max(.01f, window.worldTransform.lossyScale.x);
                Vector2 upper = Vector2.Min(maximum, area.size / scale);
                Vector2 lower = Vector2.Min(minimum, upper);
                float width = Mathf.Clamp(window.resolvedStyle.width, lower.x, upper.x);
                bool bodyShown = true;
                for (VisualElement? part = grip; part != null && part != window; part = part.parent)
                    bodyShown &= part.resolvedStyle.display != DisplayStyle.None;
                // A body shown again reads back at once, but until the next
                // layout the window keeps its folded height, and an auto
                // height would be pinned at the minimum: the grip, laid out
                // only while shown, tells that layout has caught up.
                if (bodyShown && !(grip.layout.height > 0)) return;
                // A display set inline reads back at once, the height only
                // after the next layout: a window just expanded still has its
                // collapsed height, so the height it asks for is what fits.
                StyleLength asked = window.style.height;
                float current = asked.keyword == StyleKeyword.Undefined && asked.value.unit == LengthUnit.Pixel
                    ? asked.value.value
                    : window.resolvedStyle.height;
                float height = bodyShown ? Mathf.Clamp(current, lower.y, upper.y) : Mathf.Min(current, upper.y);
                if (contentHeight != null && bodyShown)
                {
                    float natural = contentHeight();
                    if (!float.IsFinite(natural) || natural <= 0) return;
                    height = Mathf.Min(natural, upper.y);
                    window.style.minHeight = height;
                    window.style.maxHeight = height;
                }
                bool resized = false;
                if (Mathf.Abs(window.resolvedStyle.width - width) > .1f) { window.style.width = width; resized = true; }
                if (Mathf.Abs(window.resolvedStyle.height - height) > .1f) { window.style.height = height; resized = true; }
                if (resized) return;
                Rect bounds = window.worldBound;
                float x = bounds.xMin < area.xMin ? area.xMin - bounds.xMin : Mathf.Min(0, area.xMax - bounds.xMax);
                float y = bounds.yMin < area.yMin ? area.yMin - bounds.yMin : Mathf.Min(0, area.yMax - bounds.yMax);
                if (Mathf.Abs(x) <= .1f && Mathf.Abs(y) <= .1f) return;
                Vector2 parentScale = parent.worldTransform.lossyScale;
                window.style.right = StyleKeyword.Auto;
                window.style.left = window.layout.x + x / Mathf.Max(.01f, parentScale.x);
                window.style.top = window.layout.y + y / Mathf.Max(.01f, parentScale.y);
            }
            VisualElement? canvas = null;
            EventCallback<GeometryChangedEvent> changed = _ => Fit();
            window.RegisterCallback(changed);
            // A window as tall as its content follows it at once, as a page grows.
            if (contentHeight != null) scroll!.contentContainer.RegisterCallback(changed);
            window.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                canvas = window.parent;
                canvas?.RegisterCallback(changed);
                Fit();
            });
            window.RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                canvas?.UnregisterCallback(changed);
                canvas = null;
            });
            // Ancestor scale changes need not produce a layout geometry event.
            window.schedule.Execute(Fit).Every(100);
            C3PointerDrag.Register(grip, window, () => new Vector2(window.resolvedStyle.width, window.resolvedStyle.height),
                (start, delta) =>
                {
                    Vector2 available = maximum;
                    Vector2 lower = minimum;
                    if (window.parent is { } parent)
                    {
                        Rect area = parent.LocalToWorld(parent.contentRect);
                        float scale = Mathf.Max(.01f, window.worldTransform.lossyScale.x);
                        lower = Vector2.Min(minimum, area.size / scale);
                        available = Vector2.Max(lower, Vector2.Min(maximum, (area.max - window.worldBound.min) / scale));
                    }
                    window.style.width = Mathf.Clamp(start.x + delta.x, lower.x, available.x);
                    if (contentHeight == null) window.style.height = Mathf.Clamp(start.y + delta.y, lower.y, available.y);
                });
            return grip;
        }
    }
}
