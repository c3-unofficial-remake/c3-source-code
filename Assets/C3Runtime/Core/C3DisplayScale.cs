// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Runtime
{
    // Physical pixels per logical point on the window's display: the scale
    // other applications use there. Interface scale multiplies it.
    public sealed class C3DisplayScale
    {
        private float? current;

        // A pinned scale: tests keep layouts off the machine's display.
        public C3DisplayScale(float? pinned = null) => Override = pinned;

        public float Current => Override ?? (current ??= Read());

        internal float? Override { get; set; }

        // Rereads the display; returns whether the scale changed.
        public bool Refresh()
        {
            float scale = Read();
            if (scale == current) return false;
            bool changed = current.HasValue && Override == null;
            current = scale;
            return changed;
        }

        private static float Read()
        {
            float scale = ReadSystemScale();
            return float.IsFinite(scale) && scale > 0 ? Math.Clamp(scale, 0.5f, 8f) : 1;
        }

        private static float ReadSystemScale()
        {
#if UNITY_EDITOR
            return UnityEditor.EditorGUIUtility.pixelsPerPoint;
#elif UNITY_STANDALONE_OSX || UNITY_STANDALONE_WIN
            return C3Platform.DisplayScale();
#else
            return 1;
#endif
        }
    }
}
