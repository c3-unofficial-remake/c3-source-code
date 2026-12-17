// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    public static class C3UnitSeparation
    {
        // MoveObjectWithMass leaves ten percent of the overlap. Each owner
        // reads the same pre-commit poses and computes only its own share.
        public static float2 Displacement(LocalTransform owner, C3UnitCollisionBody body, WorldEntityId id,
            LocalTransform other, C3UnitCollisionBody otherBody, WorldEntityId otherId, bool moving, bool otherMoving)
        {
            if (!body.CanMove) return default;
            float2 delta = owner.Position.xz - other.Position.xz;
            float distance = math.length(delta);
            float overlap = body.Radius + otherBody.Radius - distance;
            if (overlap <= 0) return default;
            float2 direction = math.normalizesafe(delta, id.Value < otherId.Value ? new float2(-1, 0) : new float2(1, 0));
            float share = otherBody.CanMove ? otherBody.Mass / (body.Mass + otherBody.Mass) : 1f;
            float movement = otherBody.CanMove ? overlap * .9f * share : overlap;
            float2 displacement = direction * math.min(movement + body.SeparationEpsilon, body.MaximumSeparationStep);
            if (moving && otherMoving)
            {
                float2 facing = math.normalizesafe(math.mul(owner.Rotation, new float3(0, 0, 1)).xz);
                float2 otherFacing = math.normalizesafe(math.mul(other.Rotation, new float3(0, 0, 1)).xz);
                if (math.dot(facing, -direction) > .7f && math.dot(otherFacing, direction) > .7f)
                    displacement += new float2(facing.y, -facing.x) * math.length(displacement);
            }
            float length = math.length(displacement);
            return length > body.MaximumSeparationStep && length > 0
                ? displacement * (body.MaximumSeparationStep / length)
                : displacement;
        }
    }
}
