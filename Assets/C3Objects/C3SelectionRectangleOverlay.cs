// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3UI;
using C3UI.Screens.UnitControl;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Objects
{
    internal sealed class C3SelectionRectangleOverlay
    {
        private readonly C3UiScale uiScale;
        private readonly UnitControlView view;
        private readonly Camera camera;
        private readonly float opacity;

        public C3SelectionRectangleOverlay(C3UiScale uiScale, UnitControlView view, Camera camera, float opacity = 1)
        {
            this.uiScale = uiScale;
            this.view = view;
            this.camera = camera;
            this.opacity = opacity;
        }

        public void Show(Vector2 screenStart, Vector2 screenEnd)
        {
            VisualElement? rectangle = view.SelectionRectangle;
            if (rectangle?.panel == null) return;
            float height = camera.pixelHeight;
            Vector2 start = RuntimePanelUtils.ScreenToPanel(rectangle.panel, new Vector2(screenStart.x, height - screenStart.y));
            Vector2 end = RuntimePanelUtils.ScreenToPanel(rectangle.panel, new Vector2(screenEnd.x, height - screenEnd.y));
            start = rectangle.parent.WorldToLocal(start);
            end = rectangle.parent.WorldToLocal(end);
            float scale = uiScale.Multiplier;
            rectangle.style.scale = new Scale(new Vector2(scale, scale));
            rectangle.style.left = Mathf.Min(start.x, end.x);
            rectangle.style.top = Mathf.Min(start.y, end.y);
            rectangle.style.width = Mathf.Abs(end.x - start.x) / scale;
            rectangle.style.height = Mathf.Abs(end.y - start.y) / scale;
            rectangle.style.opacity = opacity;
            rectangle.style.display = DisplayStyle.Flex;
        }

        // A closed outline through these screen points: the lasso, the circle.
        public void ShowOutline(System.Collections.Generic.IReadOnlyList<Vector2> screenPoints)
        {
            if (view.SelectionOutline is not { panel: { } panel } outline) return;
            Hide();
            float height = camera.pixelHeight;
            var points = new System.Collections.Generic.List<Vector2>(screenPoints.Count);
            foreach (Vector2 point in screenPoints)
                points.Add(outline.WorldToLocal(RuntimePanelUtils.ScreenToPanel(panel, new Vector2(point.x, height - point.y))));
            outline.Show(points, opacity);
        }

        public void Hide()
        {
            if (view.SelectionRectangle is { } rectangle) rectangle.style.display = DisplayStyle.None;
            view.SelectionOutline?.Show(System.Array.Empty<Vector2>(), opacity);
        }
    }
}
