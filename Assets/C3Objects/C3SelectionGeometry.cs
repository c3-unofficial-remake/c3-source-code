// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Objects
{

    // Mirrors SpaceChild.BoundingBoxTransformed. Its eight vertices form an OBB;
    // the original's segment test checks its faces rather than a world AABB.
    public readonly struct C3SelectionRayBox
    {
        private const float Epsilon = 0.000001f;

        private readonly float3 first;
        private readonly float3 second;
        private readonly float3 third;
        private readonly float3 fourth;
        private readonly float3 fifth;
        private readonly float3 sixth;
        private readonly float3 seventh;
        private readonly float3 eighth;

        private C3SelectionRayBox(
            float3 first,
            float3 second,
            float3 third,
            float3 fourth,
            float3 fifth,
            float3 sixth,
            float3 seventh,
            float3 eighth)
        {
            this.first = first;
            this.second = second;
            this.third = third;
            this.fourth = fourth;
            this.fifth = fifth;
            this.sixth = sixth;
            this.seventh = seventh;
            this.eighth = eighth;
        }

        // The corners' enclosing box with Bounds.Encapsulate's centre/extents
        // rounding, so Burst picks match the managed Bounds bit for bit.
        public void EnclosingBox(out float3 center, out float3 extents)
        {
            center = first;
            extents = float3.zero;
            for (int index = 1; index < 8; index++)
            {
                float3 low = math.min(center - extents, Corner(index));
                float3 high = math.max(center + extents, Corner(index));
                extents = (high - low) * 0.5f;
                center = low + extents;
            }
        }

        public static C3SelectionRayBox Create(
            C3Selectable selectable,
            LocalTransform root)
        {
            float3 minimum = selectable.UsesCustomRayBounds != 0
                ? selectable.CustomRayBoundsMinimum
                : selectable.LocalBoundsCenter - selectable.LocalBoundsExtents;
            float3 maximum = selectable.UsesCustomRayBounds != 0
                ? selectable.CustomRayBoundsMaximum
                : selectable.LocalBoundsCenter + selectable.LocalBoundsExtents;
            if (selectable.UsesCustomRayBounds == 0)
            {
                return FromRootBounds(minimum, maximum, root);
            }

            if (selectable.UsesCustomRayTransform == 0)
            {
                // Custom bounds already use the canonical Unity coordinate system
                // (X, Y, -sourceZ). The original only translates these when the flag is off.
                return FromTranslation(minimum, maximum, root.Position);
            }

            float3 scale = selectable.CustomRaySceneScale;
            if (math.any(math.abs(scale) <= Epsilon))
            {
                throw new InvalidOperationException(
                    "A transformed native selection AABB has a zero scene scale.");
            }

            float4x4 matrix = math.mul(root.ToMatrix(),
                selectable.CustomRayLocalMatrix);
            return FromModelTransformedBounds(minimum, maximum, scale, matrix);
        }

        // The drawn model's bounds, posed like it, through any animation
        // frame: where a selection click can meet it. The custom box above
        // is the order pick shape, often only a footprint (a house's walls,
        // a ship's hull below deck).
        public static C3SelectionRayBox Drawn(
            C3Selectable selectable,
            LocalTransform root)
        {
            DrawnBounds(selectable, out float3 center, out float3 extents);
            if (math.all(extents == 0f)) return Create(selectable, root);
            return FromRootBounds(center - extents, center + extents, root);
        }

        // Selectables without drawn bounds of their own draw what their
        // local bounds hold.
        public static void DrawnBounds(C3Selectable selectable, out float3 center, out float3 extents)
        {
            bool own = math.any(selectable.DrawnBoundsExtents != 0f);
            center = own ? selectable.DrawnBoundsCenter : selectable.LocalBoundsCenter;
            extents = own ? selectable.DrawnBoundsExtents : selectable.LocalBoundsExtents;
        }

        public float3 Corner(int index)
        {
            return index switch
            {
                0 => first,
                1 => second,
                2 => third,
                3 => fourth,
                4 => fifth,
                5 => sixth,
                6 => seventh,
                7 => eighth,
                _ => throw new ArgumentOutOfRangeException(nameof(index))
            };
        }

        public bool IntersectsSegment(float3 start, float3 end)
        {
            return IntersectsFace(start, end, 0, 4, 5, 1) ||
                IntersectsFace(start, end, 2, 3, 7, 6) ||
                IntersectsFace(start, end, 0, 2, 6, 4) ||
                IntersectsFace(start, end, 1, 5, 7, 3) ||
                IntersectsFace(start, end, 0, 1, 3, 2) ||
                IntersectsFace(start, end, 4, 6, 7, 5);
        }

        // Where along the segment, 0 at start and 1 at end, it first meets a face.
        public bool TryIntersectSegment(float3 start, float3 end, out float entry)
        {
            entry = float.PositiveInfinity;
            IntersectFace(start, end, 0, 4, 5, 1, ref entry);
            IntersectFace(start, end, 2, 3, 7, 6, ref entry);
            IntersectFace(start, end, 0, 2, 6, 4, ref entry);
            IntersectFace(start, end, 1, 5, 7, 3, ref entry);
            IntersectFace(start, end, 0, 1, 3, 2, ref entry);
            IntersectFace(start, end, 4, 6, 7, 5, ref entry);
            return entry != float.PositiveInfinity;
        }

        // Where along the segment it meets the bottom face.
        public bool TryIntersectFloor(float3 start, float3 end, out float entry)
        {
            entry = float.PositiveInfinity;
            IntersectFace(start, end, 0, 4, 5, 1, ref entry);
            return entry != float.PositiveInfinity;
        }

        private static C3SelectionRayBox FromRootBounds(
            float3 minimum,
            float3 maximum,
            LocalTransform root)
        {
            return new C3SelectionRayBox(
                root.TransformPoint(new float3(minimum.x, minimum.y, minimum.z)),
                root.TransformPoint(new float3(maximum.x, minimum.y, minimum.z)),
                root.TransformPoint(new float3(minimum.x, maximum.y, minimum.z)),
                root.TransformPoint(new float3(maximum.x, maximum.y, minimum.z)),
                root.TransformPoint(new float3(minimum.x, minimum.y, maximum.z)),
                root.TransformPoint(new float3(maximum.x, minimum.y, maximum.z)),
                root.TransformPoint(new float3(minimum.x, maximum.y, maximum.z)),
                root.TransformPoint(new float3(maximum.x, maximum.y, maximum.z)));
        }

        private static C3SelectionRayBox FromTranslation(
            float3 minimum,
            float3 maximum,
            float3 translation)
        {
            return new C3SelectionRayBox(
                translation + new float3(minimum.x, minimum.y, minimum.z),
                translation + new float3(maximum.x, minimum.y, minimum.z),
                translation + new float3(minimum.x, maximum.y, minimum.z),
                translation + new float3(maximum.x, maximum.y, minimum.z),
                translation + new float3(minimum.x, minimum.y, maximum.z),
                translation + new float3(maximum.x, minimum.y, maximum.z),
                translation + new float3(minimum.x, maximum.y, maximum.z),
                translation + new float3(maximum.x, maximum.y, maximum.z));
        }

        private static C3SelectionRayBox FromModelTransformedBounds(
            float3 minimum,
            float3 maximum,
            float3 scale,
            float4x4 matrix)
        {
            return new C3SelectionRayBox(
                TransformModelCorner(minimum.x, minimum.y, minimum.z, scale, matrix),
                TransformModelCorner(maximum.x, minimum.y, minimum.z, scale, matrix),
                TransformModelCorner(minimum.x, maximum.y, minimum.z, scale, matrix),
                TransformModelCorner(maximum.x, maximum.y, minimum.z, scale, matrix),
                TransformModelCorner(minimum.x, minimum.y, maximum.z, scale, matrix),
                TransformModelCorner(maximum.x, minimum.y, maximum.z, scale, matrix),
                TransformModelCorner(minimum.x, maximum.y, maximum.z, scale, matrix),
                TransformModelCorner(maximum.x, maximum.y, maximum.z, scale, matrix));
        }

        private static float3 TransformModelCorner(
            float x,
            float y,
            float z,
            float3 scale,
            float4x4 matrix)
        {
            return math.transform(matrix, new float3(
                x / scale.x,
                -z / scale.z,
                y / scale.y));
        }

        private bool IntersectsFace(
            float3 start,
            float3 end,
            int firstIndex,
            int secondIndex,
            int thirdIndex,
            int fourthIndex)
        {
            return IntersectsTriangle(start, end, Corner(firstIndex), Corner(secondIndex),
                    Corner(thirdIndex), out _) ||
                IntersectsTriangle(start, end, Corner(firstIndex), Corner(thirdIndex),
                    Corner(fourthIndex), out _);
        }

        private void IntersectFace(
            float3 start,
            float3 end,
            int firstIndex,
            int secondIndex,
            int thirdIndex,
            int fourthIndex,
            ref float entry)
        {
            if (IntersectsTriangle(start, end, Corner(firstIndex), Corner(secondIndex),
                    Corner(thirdIndex), out float first))
                entry = math.min(entry, first);
            if (IntersectsTriangle(start, end, Corner(firstIndex), Corner(thirdIndex),
                    Corner(fourthIndex), out float second))
                entry = math.min(entry, second);
        }

        private static bool IntersectsTriangle(
            float3 start,
            float3 end,
            float3 first,
            float3 second,
            float3 third,
            out float distance)
        {
            distance = 0f;
            float3 direction = end - start;
            float3 firstEdge = second - first;
            float3 secondEdge = third - first;
            float3 perpendicular = math.cross(direction, secondEdge);
            float determinant = math.dot(firstEdge, perpendicular);
            if (math.abs(determinant) <= Epsilon)
            {
                return false;
            }

            float inverse = 1f / determinant;
            float3 offset = start - first;
            float u = math.dot(offset, perpendicular) * inverse;
            if (u < -Epsilon || u > 1f + Epsilon)
            {
                return false;
            }

            float3 perpendicularOffset = math.cross(offset, firstEdge);
            float v = math.dot(direction, perpendicularOffset) * inverse;
            if (v < -Epsilon || u + v > 1f + Epsilon)
            {
                return false;
            }

            distance = math.dot(secondEdge, perpendicularOffset) * inverse;
            return distance >= -Epsilon && distance <= 1f + Epsilon;
        }
    }
}
