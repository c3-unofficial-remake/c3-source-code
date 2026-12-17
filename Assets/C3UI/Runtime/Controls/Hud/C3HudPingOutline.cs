// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // A pulsing frame over the part of the HUD a ping's line points at: a
    // unit control cell, a resource, a stat. It sits on a layer of its own
    // and follows the part, so the part keeps its size and place.
    public sealed class C3HudPingOutline : VisualElement
    {
        // How long the frame shows, and one breath of its pulse.
        public const float Seconds = 4f;
        public const float PulseSeconds = 0.9f;
        // How far outside the part the frame stands.
        private const float Outset = 2f;
        private Func<VisualElement?>? find;
        private VisualElement? within;
        private double shownAt = double.NegativeInfinity;

        public C3HudPingOutline()
        {
            AddToClassList("c3-ping-outline");
            pickingMode = PickingMode.Ignore;
            style.display = DisplayStyle.None;
            schedule.Execute(Follow).Every(16);
        }

        public Func<double> Clock { get; set; } = () => Time.realtimeSinceStartupAsDouble;
        public double ShownAt => shownAt;

        // The part framed now; none once the time runs out or it is gone.
        public VisualElement? Target => find != null && Clock() - shownAt < Seconds &&
            find() is { panel: not null } part && part.resolvedStyle.display != DisplayStyle.None &&
            part.resolvedStyle.visibility != Visibility.Hidden ? part : null;

        // find: the part as the HUD shows it at each frame, as a cell comes
        // back for a new selection; within: an element whose height the frame
        // keeps to, for a part whose hit area reaches past what it draws.
        public void Show(Func<VisualElement?> part, VisualElement? within = null)
        {
            find = part;
            this.within = within;
            shownAt = Clock();
            Follow();
        }

        // What the frame stands around, in panel space: the part, kept to the
        // height of what it draws where that differs.
        public Rect Frame => Target is { } part ? FrameOf(part) : Rect.zero;

        private Rect FrameOf(VisualElement part)
        {
            Rect world = part.worldBound;
            if (within is not { panel: not null }) return world;
            Rect clip = within.worldBound;
            return Rect.MinMaxRect(world.xMin, Mathf.Max(world.yMin, clip.yMin), world.xMax, Mathf.Min(world.yMax, clip.yMax));
        }

        public void Hide()
        {
            find = null;
            Follow();
        }

        // Places and pulses the frame for now; the HUD calls it every frame.
        public void Follow()
        {
            if (Target is not { } part || parent == null)
            {
                style.display = DisplayStyle.None;
                return;
            }
            Rect bounds = parent.WorldToLocal(FrameOf(part));
            style.left = bounds.x - Outset;
            style.top = bounds.y - Outset;
            style.width = bounds.width + 2 * Outset;
            style.height = bounds.height + 2 * Outset;
            float phase = (float)((Clock() - shownAt) / PulseSeconds);
            style.opacity = 0.6f + 0.4f * Mathf.Cos(phase * 2f * Mathf.PI);
            style.display = DisplayStyle.Flex;
        }
    }
}
