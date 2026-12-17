// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // The editor's lasso or circle selection: a closed one-pixel line in the
    // selection rectangle's yellow, over the whole HUD.
    public sealed class C3SelectionOutline : VisualElement
    {
        private readonly List<Vector2> points = new();
        private float opacity = 1f;

        public C3SelectionOutline()
        {
            name = "selection-outline";
            pickingMode = PickingMode.Ignore;
            style.position = Position.Absolute;
            style.left = style.top = style.right = style.bottom = 0;
            generateVisualContent += Draw;
        }

        // An empty list hides it.
        public void Show(IReadOnlyList<Vector2> local, float alpha)
        {
            points.Clear();
            points.AddRange(local);
            opacity = alpha;
            MarkDirtyRepaint();
        }

        private void Draw(MeshGenerationContext context)
        {
            if (points.Count < 2) return;
            Painter2D painter = context.painter2D;
            painter.strokeColor = new Color(1f, 1f, 0f, opacity);
            painter.lineWidth = 1f;
            painter.BeginPath();
            painter.MoveTo(points[0]);
            for (int index = 1; index < points.Count; index++) painter.LineTo(points[index]);
            painter.ClosePath();
            painter.Stroke();
        }
    }
}
