// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal static class C3UnitCollisionResolution
    {
        internal static float Dot(float2 first, float2 second) => math.dot(first, second);

        internal static float Length(float2 value) => math.sqrt(Dot(value, value));
        internal static float Distance(float2 first, float2 second) => Length(second - first);

        internal static float2 NormalizeSafe(float2 value, float2 fallback)
        {
            return math.normalizesafe(value, fallback);
        }

        internal static float2 Facing(LocalTransform transform)
        {
            float3 forward = math.mul(transform.Rotation, new float3(0f, 0f, 1f));
            return NormalizeSafe(forward.xz, new float2(0f, 1f));
        }

        // A land unit moved across the ground, by a step or a push, changes
        // its height only by the change in its stand, so a unit on a wall
        // stays on it. A push that kept the height would lift or sink it on
        // a slope, where the client still draws it on the ground and its
        // shots start at the server's height.
        internal static void FollowSurface(ref float3 position, float2 from, C3NavigationTraversalKind traversal,
            ref C3CombatTerrainBlob ground, ref C3NavigationMapBlob map)
        {
            if (traversal == C3NavigationTraversalKind.Water)
            {
                position.y = ground.ShipHeight(position.xz);
                return;
            }
            float before = C3Bridge.Stand(C3ConstructionPlacement.TerrainHeight(ref ground, from), ref map,
                new float3(from.x, position.y, from.y));
            position.y += C3Bridge.Stand(C3ConstructionPlacement.TerrainHeight(ref ground, position.xz), ref map,
                position) - before;
        }

        public static bool ApplyBirthContact(
            ref C3NavigationMapBlob map,
            in C3NavigationDynamicTags dynamicTags,
            float3 birthPosition,
            C3UnitCollisionBody birthBody,
            ref LocalTransform targetTransform,
            C3UnitCollisionBody targetBody,
            C3NavigationTraversalProfile traversal)
        {
            float2 delta = targetTransform.Position.xz - birthPosition.xz;
            float distance = math.length(delta);
            float overlap = birthBody.Radius + targetBody.Radius - distance;
            if (!targetBody.CanMove || overlap <= 0f)
            {
                return false;
            }

            // The original moves the existing target, not the hidden newborn.
            // Coincident centers use world +X, with no random scatter.
            float2 direction = math.normalizesafe(delta, new float2(1f, 0f));
            float step = math.min(
                overlap + birthBody.SeparationEpsilon,
                birthBody.MaximumSeparationStep);
            float2 displacement = C3NavigationMapQueries.ClampPush(ref map, dynamicTags, targetTransform.Position.xz, direction * step, traversal);
            if (math.lengthsq(displacement) <= 1e-10f) return false;
            targetTransform.Position.xz += displacement;
            return true;
        }
    }
}
