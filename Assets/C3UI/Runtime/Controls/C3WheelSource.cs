// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // Tells a touchpad's wheel events from a mouse wheel's: Unity names no
    // device. On macOS with the Touchpad setting on, the trackpad library
    // says which sent the latest scroll (C3Trackpad.ScrollIsPrecise).
    // Otherwise the delta tells: a mouse wheel turns in whole notches; a
    // precise touchpad (macOS, a Windows precision touchpad) streams
    // fractions of one, its momentum after the fingers lift too, so a whole
    // notch amid that stream (a fast swipe can land on one) is still the
    // touchpad's, and a notch after a pause is a wheel's again. A
    // smooth-scrolling or high-resolution wheel reports fractions too and
    // reads as a touchpad.
    internal sealed class C3WheelSource
    {
        // Seconds after a touchpad's event that a whole notch still belongs
        // to its stream.
        internal const double TouchpadRun = 0.25;

        // macOS reports a trackpad's scroll in points, much finer than the
        // lines a wheel turns: this brings it to a Windows precision
        // touchpad's scale for the same swipe. Tuned by feel on a MacBook.
        internal const float MacTrackpadScale = 0.4f;

        private double touchpadAt = double.NegativeInfinity;

        // now: seconds on any steady clock.
        public bool IsTouchpad(Vector2 delta, double now)
        {
            bool touchpad = !IsWholeNotches(delta.x) || !IsWholeNotches(delta.y) ||
                now - touchpadAt < TouchpadRun;
            if (touchpad) touchpadAt = now;
            return touchpad;
        }

        // Whether a touchpad sent evt, and its delta in a Windows touchpad's
        // or a wheel's units. owner: the element under a C3ControlsRoot
        // whose process holds the trackpad.
        public (bool Touchpad, Vector2 Delta) Read(WheelEvent evt, VisualElement owner)
        {
            C3Runtime.C3Process? process = C3ControlsRoot.ProcessOf(owner);
            bool? precise = process?.Trackpad.ScrollIsPrecise;
            double now = Time.realtimeSinceStartupAsDouble;
            // A wheel the library names still goes by its delta, as it
            // always has.
            bool touchpad = precise == true || IsTouchpad(evt.delta, now);
            if (precise == true) touchpadAt = now;
            Vector2 delta = precise == true ? evt.delta * MacTrackpadScale : evt.delta;
            // To tune the scales above from a player's log.
            if (process?.Config.Dev.LogScroll == true)
                Debug.Log($"Scroll delta {evt.delta.x:0.###},{evt.delta.y:0.###} precise {precise?.ToString() ?? "unknown"} " +
                    $"touchpad {touchpad} at {now:0.000}");
            return (touchpad, delta);
        }

        private static bool IsWholeNotches(float delta)
        {
            if (delta == 0f) return true;
            float notches = Mathf.Abs(delta) / WheelEvent.scrollDeltaPerTick;
            return notches >= .99f && Mathf.Abs(notches - Mathf.Round(notches)) < .01f;
        }
    }
}
