// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // The mark after a notice with a place: a vector glyph in the line's own
    // colour with the log text's drop shadow, so it reads as part of the
    // line and stays sharp at every interface scale.
    public sealed class C3HudPlaceMark : VisualElement
    {
        // The log text's shadow: 2 px down and right, black, half as dark
        // under a pulsing warning (--c3-shadow-log, --c3-shadow-log-warning).
        private static readonly Vector2 ShadowOffset = new(2, 2);

        private Color colour = Color.white;
        private bool softShadow;

        public C3HudPlaceMark()
        {
            AddToClassList("c3-hud-place-mark");
            pickingMode = PickingMode.Ignore;
            generateVisualContent += Draw;
        }

        public void Paint(Color value, bool soft)
        {
            if (colour == value && softShadow == soft) return;
            colour = value;
            softShadow = soft;
            MarkDirtyRepaint();
        }

        private void Draw(MeshGenerationContext context)
        {
            Rect box = contentRect;
            if (box.width <= 0 || box.height <= 0) return;
            Painter2D painter = context.painter2D;
            Color shadow = new(0, 0, 0, softShadow ? .5f : 1f);
            shadow.a *= colour.a;
            Trace(painter, box, ShadowOffset, shadow);
            Trace(painter, box, Vector2.zero, colour);
        }

        private void Trace(Painter2D painter, Rect box, Vector2 offset, Color paint)
        {
            float size = Mathf.Min(box.width, box.height);
            Vector2 origin = box.center + offset;
            painter.fillColor = paint;
            // A map pin: a teardrop with a hole, its head's centre a third of
            // the way down, its point on the baseline.
            float radius = size * .36f;
            Vector2 head = origin + new Vector2(0, -size * .5f + radius);
            Vector2 tip = origin + new Vector2(0, size * .5f);
            painter.BeginPath();
            painter.MoveTo(tip);
            painter.Arc(head, radius, 145f, 395f);
            painter.ClosePath();
            painter.MoveTo(head + new Vector2(radius * .42f, 0));
            painter.Arc(head, radius * .42f, 0f, 360f);
            painter.ClosePath();
            painter.Fill(FillRule.OddEven);
        }
    }
}
