// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // Unity's clickCount can span unrelated elements. Lists own their click
    // pair, and any click outside the list interrupts it.
    internal sealed class C3DoubleClickGesture
    {
        private const long MaximumIntervalMilliseconds = 500;
        private const float MaximumDistancePixels = 4;
        private VisualElement? previous;
        private Vector2 position;
        private long timestamp;

        internal C3DoubleClickGesture(VisualElement owner, Func<VisualElement, VisualElement, bool>? contains = null)
        {
            VisualElement? root = null;
            void Interrupt(PointerDownEvent evt)
            {
                if (evt.button != 0 || evt.target is not VisualElement target ||
                    previous != null && !(contains?.Invoke(previous, target) ?? (target == previous || previous.Contains(target)))) Reset();
            }
            owner.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                root = owner.panel.visualTree;
                root.RegisterCallback<PointerDownEvent>(Interrupt, TrickleDown.TrickleDown);
            });
            owner.RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                root?.UnregisterCallback<PointerDownEvent>(Interrupt, TrickleDown.TrickleDown);
                root = null;
                Reset();
            });
        }

        internal bool Click(VisualElement element, PointerDownEvent evt)
        {
            Vector2 point = (Vector2)evt.position;
            bool doubleClick = previous == element && evt.timestamp - timestamp <= MaximumIntervalMilliseconds &&
                (point - position).sqrMagnitude <= MaximumDistancePixels * MaximumDistancePixels;
            previous = doubleClick ? null : element;
            position = point;
            timestamp = evt.timestamp;
            return doubleClick;
        }

        internal void Reset() => previous = null;
    }
}
