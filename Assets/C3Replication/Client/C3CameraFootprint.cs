// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;

namespace C3Replication
{
    public static class C3CameraFootprint
    {
        // Clip the complete frustum, including its near edges, to the terrain slab.
        // Projecting only onto its two height planes misses nearby raised ground.
        public static bool TryVisibleBounds(Camera camera, float minimumHeight, float maximumHeight, out Rect bounds)
        {
            Span<Vector3> corners = stackalloc Vector3[8];
            Vector2 minimum = new(float.MaxValue, float.MaxValue);
            Vector2 maximum = new(float.MinValue, float.MinValue);
            for (int layer = 0; layer < 2; layer++)
                for (int corner = 0; corner < 4; corner++)
                {
                    Vector3 point = camera.ViewportToWorldPoint(new Vector3(corner is 1 or 2 ? 1 : 0,
                        corner >= 2 ? 1 : 0, layer == 0 ? camera.nearClipPlane : camera.farClipPlane));
                    corners[layer * 4 + corner] = point;
                    if (point.y >= minimumHeight && point.y <= maximumHeight) Include(point, ref minimum, ref maximum);
                }
            for (int corner = 0; corner < 4; corner++)
            {
                Intersections(corners[corner], corners[(corner + 1) % 4], minimumHeight, maximumHeight, ref minimum, ref maximum);
                Intersections(corners[corner + 4], corners[(corner + 1) % 4 + 4], minimumHeight, maximumHeight, ref minimum, ref maximum);
                Intersections(corners[corner], corners[corner + 4], minimumHeight, maximumHeight, ref minimum, ref maximum);
            }
            bool visible = minimum.x != float.MaxValue;
            bounds = visible ? Rect.MinMaxRect(minimum.x, minimum.y, maximum.x, maximum.y) : default;
            return visible;
        }

        private static void Include(Vector3 point, ref Vector2 minimum, ref Vector2 maximum)
        {
            minimum = Vector2.Min(minimum, new Vector2(point.x, point.z));
            maximum = Vector2.Max(maximum, new Vector2(point.x, point.z));
        }

        private static void Intersections(Vector3 a, Vector3 b, float low, float high, ref Vector2 minimum, ref Vector2 maximum)
        {
            float rise = b.y - a.y;
            if (Mathf.Abs(rise) < .0000001f) return;
            for (int plane = 0; plane < 2; plane++)
            {
                float fraction = ((plane == 0 ? low : high) - a.y) / rise;
                if (fraction >= 0 && fraction <= 1) Include(Vector3.LerpUnclamped(a, b, fraction), ref minimum, ref maximum);
            }
        }

        public static Rect Bounds(Camera camera, float minimumHeight, float maximumHeight)
        {
            Vector2 minimum = new(float.MaxValue, float.MaxValue);
            Vector2 maximum = new(float.MinValue, float.MinValue);
            Vector3 forward = camera.transform.forward;
            for (int level = 0; level < 2; level++)
            {
                Plane plane = new(Vector3.up, Vector3.up * (level == 0 ? minimumHeight : maximumHeight));
                for (int corner = 0; corner < 4; corner++)
                {
                    Ray ray = camera.ViewportPointToRay(new Vector3(corner is 1 or 2 ? 1 : 0, corner >= 2 ? 1 : 0, 0));
                    float far = camera.farClipPlane / Vector3.Dot(ray.direction, forward);
                    float distance = plane.Raycast(ray, out float hit) ? Mathf.Min(hit, far) : far;
                    Vector3 point = ray.GetPoint(distance);
                    minimum = Vector2.Min(minimum, new Vector2(point.x, point.z));
                    maximum = Vector2.Max(maximum, new Vector2(point.x, point.z));
                }
            }
            return Rect.MinMaxRect(minimum.x, minimum.y, maximum.x, maximum.y);
        }
    }
}
