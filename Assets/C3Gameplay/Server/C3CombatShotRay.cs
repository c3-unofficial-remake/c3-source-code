// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal readonly struct C3CombatShotRay
    {
        private readonly float3 start;
        private readonly float3 end;

        public C3CombatShotRay(float3 start, float3 end)
        {
            // Box raycasts start above the water surface even for a low hull.
            start.y = math.max(0.05f, start.y + 0.5f);
            end.y = math.max(0.05f, end.y + 0.5f);
            this.start = start;
            this.end = end;
        }

        public C3UnitSpatialIndex.C3UnitSpatialCellRange Range(float radius) =>
            C3UnitSpatialIndex.C3UnitSpatialCellRange.From(
                math.min(start.xz, end.xz) - radius, math.max(start.xz, end.xz) + radius);

        public static quaternion OrientObstacle(in LocalTransform pose, byte quarters, ref C3ShotObstacleBounds bounds)
        {
            if (bounds.Transformed) return math.inverse(pose.Rotation);
            // A building's world-aligned box turns only with its editor turn.
            if (quarters == 0) return quaternion.identity;
            bounds = new C3ShotObstacleBounds(bounds.Minimum, bounds.Maximum, transformed: true);
            return quaternion.RotateY(-quarters * math.PI / 2f);
        }

        public bool Hits(in C3ShotObstacleBounds bounds, float3 position, quaternion inverse, out float enter)
        {
            float3 from = start - position, to = end - position;
            if (bounds.Transformed)
            {
                from = math.rotate(inverse, from);
                to = math.rotate(inverse, to);
            }
            float3 delta = to - from;
            enter = 0;
            float exit = 1;
            for (int axis = 0; axis < 3; axis++)
            {
                if (math.abs(delta[axis]) < 0.000001f)
                {
                    if (from[axis] < bounds.Minimum[axis] || from[axis] > bounds.Maximum[axis]) return false;
                    continue;
                }
                float low = (bounds.Minimum[axis] - from[axis]) / delta[axis];
                float high = (bounds.Maximum[axis] - from[axis]) / delta[axis];
                enter = math.max(enter, math.min(low, high));
                exit = math.min(exit, math.max(low, high));
            }
            return enter <= exit;
        }
    }
}
