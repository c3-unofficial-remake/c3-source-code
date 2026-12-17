// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Effects
{
    internal readonly struct C3DebrisTrajectory
    {
        public C3DebrisTrajectory(Vector3 origin, Vector3 velocity, float gravity)
        {
            Origin = origin;
            Velocity = velocity;
            Gravity = gravity;
        }

        public float Gravity { get; }
        public Vector3 Origin { get; }
        public Vector3 Velocity { get; }

        public Vector3 PositionAt(float age) => Origin + Velocity * age +
            Vector3.down * (0.5f * Gravity * age * age);

        public Vector3 VelocityAt(float age) => Velocity + Vector3.down * (Gravity * age);
    }
}
