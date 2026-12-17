// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Runtime;
using UnityEngine;

namespace C3Rendering
{
    // A scaled macOS display mode gives windows a backing store denser than
    // the panel, then shrinks the composited screen to panel pixels. World
    // pixels beyond the panel's density cost GPU time and are never shown.
    internal sealed class C3DisplayDensity
    {
        private const float RefreshSeconds = 1f;
        private float nextRefresh;
        private Vector2Int lastOutput;
        private bool lastFullscreen;

        // Physical viewport pixels per Unity output pixel, at most 1.
        internal float PanelRatio { get; private set; } = 1f;

        // Returns whether the ratio changed.
        internal bool Refresh()
        {
            if (Application.platform != RuntimePlatform.OSXPlayer) return false;
            var output = new Vector2Int(Screen.width, Screen.height);
            bool fullscreen = Screen.fullScreen;
            if (Time.unscaledTime < nextRefresh && output == lastOutput && fullscreen == lastFullscreen) return false;
            nextRefresh = Time.unscaledTime + RefreshSeconds;
            lastOutput = output;
            lastFullscreen = fullscreen;
            float ratio = MacDisplays.WindowPanelRatio(output, fullscreen);
            if (ratio == PanelRatio) return false;
            PanelRatio = ratio;
            Debug.Log($"C3 display density: panel to output pixel ratio {ratio:F3}.");
            return true;
        }

        internal static float OutputRatio(Vector2Int panel, Vector2Int backing, Vector2Int output, bool fullscreen)
        {
            // Fullscreen scales Unity's selected output to fit the display;
            // windowed output already follows the window's backing pixels.
            Vector2Int viewport = fullscreen ? output : backing;
            return Mathf.Min(1f, Mathf.Min((float)panel.x / viewport.x, (float)panel.y / viewport.y));
        }

        // macOS players only.
        private static class MacDisplays
        {
            [C3Runtime.C3ProcessShared("each display's native size, a hardware fact keyed by display")]
            private static readonly Dictionary<uint, Vector2Int> NativeSizes = new();

            internal static float WindowPanelRatio(Vector2Int output, bool fullscreen)
            {
                uint display = C3Platform.DisplayCurrent(out int backingWidth, out int backingHeight);
                if (display == 0) return 1f;
                var backing = new Vector2Int(backingWidth, backingHeight);
                if (!NativeSizes.TryGetValue(display, out Vector2Int native))
                {
                    C3Platform.DisplayNative(display, out int nativeWidth, out int nativeHeight);
                    native = new Vector2Int(nativeWidth, nativeHeight);
                    NativeSizes[display] = native;
                }
                if (native.x <= 0 || native.y <= 0 || backing.x <= 0 || backing.y <= 0 ||
                    output.x <= 0 || output.y <= 0) return 1f;
                return OutputRatio(native, backing, output, fullscreen);
            }
        }
    }
}
