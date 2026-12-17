// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public static class C3PoseCommands
    {
        public static bool AlignFacing(
            EntityManager entityManager,
            Entity entity,
            quaternion rotation,
            float2 direction,
            float deltaTime)
        {
            float2 facing = C3UnitKinematics.Facing(rotation, direction);
            float angle = math.atan2(facing.y * direction.x - facing.x * direction.y,
                math.dot(facing, direction));
            if (math.abs(angle) <= 0.001f) return true;

            TurnToward(entityManager, entity, direction,
                entityManager.GetComponentData<C3UnitLocomotion>(entity).TurnSpeedRadians * deltaTime);
            return false;
        }

        public static void Face(
            EntityManager entityManager,
            Entity entity,
            float2 direction)
        {
            if (!entityManager.HasBuffer<C3PoseFacingRequest>(entity) ||
                !math.all(math.isfinite(direction)) ||
                math.lengthsq(direction) <= 0.000001f)
            {
                return;
            }

            entityManager.GetBuffer<C3PoseFacingRequest>(entity).Add(
                new C3PoseFacingRequest
                {
                    Direction = math.normalize(direction)
                });
        }

        public static void TurnToward(
            EntityManager entityManager,
            Entity entity,
            float2 direction,
            float maximumRadians)
        {
            if (!entityManager.HasBuffer<C3PoseFacingRequest>(entity) ||
                !math.all(math.isfinite(direction)) ||
                math.lengthsq(direction) <= 0.000001f ||
                !float.IsFinite(maximumRadians) || maximumRadians < 0f)
            {
                return;
            }

            entityManager.GetBuffer<C3PoseFacingRequest>(entity).Add(
                new C3PoseFacingRequest
                {
                    Direction = math.normalize(direction),
                    LimitTurn = 1,
                    MaximumRadians = maximumRadians
                });
        }

        // The last request of a tick wins, so a teleport carries its facing.
        public static void Teleport(
            EntityManager entityManager,
            Entity entity,
            float3 position,
            float2 direction = default)
        {
            if (!entityManager.HasBuffer<C3PoseFacingRequest>(entity) ||
                !math.all(math.isfinite(position)))
            {
                return;
            }

            entityManager.GetBuffer<C3PoseFacingRequest>(entity).Add(
                new C3PoseFacingRequest
                {
                    Direction = math.normalizesafe(direction),
                    Position = position,
                    SetPosition = 1
                });
        }
    }

    [InternalBufferCapacity(2)]
    public struct C3PoseFacingRequest : IBufferElementData
    {
        public float2 Direction;
        public float3 Position;
        public byte SetPosition;
        public byte LimitTurn;
        public float MaximumRadians;
    }

}
