// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;

namespace C3Gameplay
{
    // Ballistic flight in authored frames. The server checks each frame for
    // impacts; a replica flies the same frames from the projectile's last
    // replicated state.
    public static class C3ProjectileFlight
    {
        public const float Quantum = C3AuthoredTime.SecondsPerAuthoredFrame;
        // The collision radius the original gives every projectile.
        public const float CollisionRadius = 0.01f;

        public static float3 Step(float3 start, ref float3 velocity, float gravity)
        {
            float3 end = start + velocity * Quantum +
                new float3(0f, -0.5f * gravity * Quantum * Quantum, 0f);
            velocity.y -= gravity * Quantum;
            return end;
        }

        public static quaternion Rotation(float3 velocity) =>
            quaternion.LookRotationSafe(math.normalizesafe(velocity, math.forward()), math.up());

        // Free flight over deltaTime, frame by frame as the server advances.
        public static void Advance(ref float3 position, ref float3 velocity, ref float remainder,
            float gravity, float deltaTime)
        {
            remainder += math.max(deltaTime, 0f);
            while (remainder + 0.000001f >= Quantum)
            {
                remainder = math.max(0f, remainder - Quantum);
                position = Step(position, ref velocity, gravity);
            }
        }
    }
}
