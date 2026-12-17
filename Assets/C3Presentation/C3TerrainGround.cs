// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Terrain
{
    // Converts an input-system screen point into the active map's terrain point.
    // Callers pass desktop screen coordinates unchanged; the camera owns pixelRect.
    public sealed class C3GroundProjection
    {
        private readonly C3Heightmap heightmap;

        public C3GroundProjection(C3Heightmap heightmap)
        {
            this.heightmap = heightmap;
        }

        internal C3Heightmap Heightmap => heightmap;

        // With these, the pointer lands on the water's drawn surface where a
        // field covers the ground, not on the floor under it.
        internal Unity.Entities.EntityQuery? Water { get; set; }
        internal float WaterOffset { get; set; }
        // With this, the pointer lands on a bridge's walkway over its deck and
        // ramps, as units and buildings stand (C3ConstructionPlacement.GroundHeight).
        internal Unity.Entities.EntityQuery? Walkways { get; set; }

        public float Height(float x, float z)
        {
            float ground = heightmap.SampleHeight(x, z);
            if (Water is { } water && water.TryGetSingleton(out C3Gameplay.C3CombatTerrain terrain) &&
                C3Gameplay.C3CombatMath.TryWaterHeight(ref terrain.Blob.Value, new Unity.Mathematics.float2(x, z),
                    out float level))
                ground = Mathf.Max(ground, level + WaterOffset);
            if (Walkways is { } walkways && walkways.TryGetSingleton(out C3Navigation.C3NavigationMap map))
                ground = C3Navigation.C3Bridge.Stand(ground, ref map.Blob.Value, new Unity.Mathematics.float3(x, 0f, z));
            return ground;
        }

        public bool TrySample(float x, float z, out float height)
        {
            if (x < -heightmap.Width * 0.5f ||
                x > heightmap.Width * 0.5f ||
                z < -heightmap.Height * 0.5f ||
                z > heightmap.Height * 0.5f)
            {
                height = default;
                return false;
            }

            height = Height(x, z);
            return true;
        }

        // Off the map nothing is hit, unless beyondMap: then the ground past
        // it carries the border's heights on (box selection starts there).
        public bool TryProject(
            Camera camera,
            Vector2 screenPosition,
            out Vector3 target,
            bool beyondMap = false)
        {
            if (camera == null || !camera.pixelRect.Contains(screenPosition))
            {
                target = default;
                return false;
            }

            Ray ray = camera.ScreenPointToRay(new Vector3(
                screenPosition.x,
                screenPosition.y,
                0f));
            return TryIntersect(ray, beyondMap, out target);
        }

        // A command's point: past the map's edge it is the nearest point on
        // the map, so a click there still moves, rallies or places, as the
        // original pulls its placement cursor back onto the map.
        public bool TryProjectOnMap(Camera camera, Vector2 screenPosition, out Vector3 target)
        {
            if (!TryProject(camera, screenPosition, out target, beyondMap: true)) return false;
            target = ClampToMap(target);
            return true;
        }

        // Kept just inside the edge: a point on it would floor into the
        // cell past the map.
        private Vector3 ClampToMap(Vector3 point)
        {
            const float inset = 0.01f;
            float halfWidth = heightmap.Width * 0.5f - inset;
            float halfHeight = heightmap.Height * 0.5f - inset;
            if (point.x >= -halfWidth && point.x <= halfWidth && point.z >= -halfHeight && point.z <= halfHeight)
                return point;
            float x = Mathf.Clamp(point.x, -halfWidth, halfWidth);
            float z = Mathf.Clamp(point.z, -halfHeight, halfHeight);
            return new Vector3(x, Height(x, z), z);
        }

        // Where a ray meets the ground. Beyond the map, the ground carries
        // the border's heights on, as Height samples them.
        public bool TryIntersect(Ray ray, bool beyondMap, out Vector3 target)
        {
            // A zero-thickness height slab can round to one side of a flat map.
            // Bracket the surface so the crossing search still sees both sides.
            const float heightPadding = 0.001f;
            float entry = 0f;
            float exit = float.PositiveInfinity;
            float zEntry = 0f;
            float zExit = float.PositiveInfinity;
            if (ray.direction.y >= 0f ||
                !beyondMap && !TryIntersectAxis(
                    ray.origin.x,
                    ray.direction.x,
                    -heightmap.Width * 0.5f,
                    heightmap.Width * 0.5f,
                    out entry,
                    out exit) ||
                !beyondMap && !TryIntersectAxis(
                    ray.origin.z,
                    ray.direction.z,
                    -heightmap.Height * 0.5f,
                    heightmap.Height * 0.5f,
                    out zEntry,
                    out zExit) ||
                !TryIntersectAxis(
                    ray.origin.y,
                    ray.direction.y,
                    heightmap.MinHeight - heightPadding,
                    heightmap.MaxHeight + heightPadding,
                    out float yEntry,
                    out float yExit))
            {
                target = default;
                return false;
            }

            entry = Mathf.Max(entry, zEntry, yEntry, 0f);
            exit = Mathf.Min(exit, zExit, yExit);
            if (entry > exit)
            {
                target = default;
                return false;
            }

            const int samples = 32;
            float previousDistance = entry;
            float previousHeight = HeightAboveGround(ray, previousDistance);
            for (int index = 1; index <= samples; index++)
            {
                float currentDistance = Mathf.Lerp(
                    entry,
                    exit,
                    index / (float)samples);
                float currentHeight = HeightAboveGround(ray, currentDistance);
                if (previousHeight < 0f || currentHeight > 0f)
                {
                    previousDistance = currentDistance;
                    previousHeight = currentHeight;
                    continue;
                }

                for (int iteration = 0; iteration < 12; iteration++)
                {
                    float middle = (previousDistance + currentDistance) * 0.5f;
                    if (HeightAboveGround(ray, middle) > 0f)
                    {
                        previousDistance = middle;
                    }
                    else
                    {
                        currentDistance = middle;
                    }
                }

                target = ray.GetPoint(currentDistance);
                target.y = Height(target.x, target.z);
                return true;
            }

            target = default;
            return false;
        }

        private float HeightAboveGround(Ray ray, float distance)
        {
            Vector3 point = ray.GetPoint(distance);
            return point.y - Height(point.x, point.z);
        }

        internal static bool TryIntersectAxis(
            float origin,
            float direction,
            float minimum,
            float maximum,
            out float entry,
            out float exit)
        {
            if (Mathf.Abs(direction) <= 0.000001f)
            {
                entry = 0f;
                exit = float.PositiveInfinity;
                return origin >= minimum && origin <= maximum;
            }

            float first = (minimum - origin) / direction;
            float second = (maximum - origin) / direction;
            entry = Mathf.Min(first, second);
            exit = Mathf.Max(first, second);
            return true;
        }
    }
}
