// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // A press on a window's handle (its header, a resize grip) drags with the
    // pointer until released. Each move reports what origin gave at the press
    // and the pointer's travel since, in the units of the window's layout.
    internal static class C3PointerDrag
    {
        internal static void Register(VisualElement handle, VisualElement window, Func<Vector2> origin,
            Action<Vector2, Vector2> moved, Func<PointerDownEvent, bool>? starts = null, Action? released = null)
        {
            Vector2 pressStart = default;
            Vector2 pressOrigin = default;
            handle.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || starts?.Invoke(evt) == false) return;
                pressStart = (Vector2)evt.position;
                pressOrigin = origin();
                handle.CapturePointer(evt.pointerId);
                evt.StopPropagation();
            });
            handle.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!handle.HasPointerCapture(evt.pointerId)) return;
                Vector2 scale = window.worldTransform.lossyScale;
                moved(pressOrigin, ((Vector2)evt.position - pressStart) / Mathf.Max(0.01f, scale.x));
            });
            handle.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!handle.HasPointerCapture(evt.pointerId)) return;
                handle.ReleasePointer(evt.pointerId);
                released?.Invoke();
            });
        }
    }
}
