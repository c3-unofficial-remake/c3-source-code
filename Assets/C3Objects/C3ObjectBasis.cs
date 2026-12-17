// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Objects
{
    // How the original draws one object type's model: its prop's
    // scaleproperty and directionupproperty, resolved through the ref*.prop
    // chain once when the object catalog is built. A map
    // object may carry its own saved scale and orientation; every other
    // transform of a model starts from this.
    internal readonly struct C3ObjectBasis
    {
        public C3ObjectBasis(Vector3 scale, float rollAngle, bool randomScale,
            float minimumScaleFactor, float maximumScaleFactor,
            Vector3 offset = default, bool collideWater = false)
        {
            Scale = scale;
            RollAngle = rollAngle;
            RandomScale = randomScale;
            MinimumScaleFactor = minimumScaleFactor;
            MaximumScaleFactor = maximumScaleFactor;
            Offset = offset;
            CollideWater = collideWater;
        }

        // DefaultScale.
        public Vector3 Scale { get; }
        // DefaultRollAngle, in degrees.
        public float RollAngle { get; }
        // Placing the object picks a factor between the two (trees, plants).
        public bool RandomScale { get; }
        public float MinimumScaleFactor { get; }
        public float MaximumScaleFactor { get; }
        // Placement offset in Unity axes (Z reflected).
        public Vector3 Offset { get; }
        // Stands on the water surface when the terrain lies beneath it.
        public bool CollideWater { get; }

        public Vector2 Orientation => C3ObjectTransform.RollOrientation(RollAngle);

        public Matrix4x4 ModelToWorld(Vector3 position) =>
            C3ObjectTransform.ModelToWorld(position, Scale, Orientation);

        public Matrix4x4 ModelToWorld(Vector3 position, Vector2 orientation) =>
            C3ObjectTransform.ModelToWorld(position, Scale, orientation);
    }

    // The one model-to-world mapping. Original models are z-up and
    // right-handed; the basis folds the handedness flip into model X, so
    // positions convert separately (C3MapObjectBuilder.ToUnityPosition) and
    // vertices never get a world reflection.
    internal static class C3ObjectTransform
    {
        // Orientation (0, 1) puts model X along Unity -X and model Y along
        // Unity -Z; (x, y) turns the model about Unity up.
        public static Matrix4x4 ModelToWorld(Vector3 position, Vector3 scale, Vector2 orientation)
        {
            Vector3 side = Vector3.back;
            Vector3 forward = Vector3.right;
            Vector3 xAxis = side * orientation.x - forward * orientation.y;
            Vector3 yAxis = side * orientation.y + forward * orientation.x;
            Matrix4x4 matrix = Matrix4x4.identity;
            matrix.SetColumn(0, xAxis * scale.x);
            matrix.SetColumn(1, yAxis * scale.y);
            matrix.SetColumn(2, Vector3.up * scale.z);
            matrix.SetColumn(3, new Vector4(position.x, position.y, position.z, 1f));
            return matrix;
        }

        // A roll angle as the orientation ModelToWorld takes.
        public static Vector2 RollOrientation(float rollDegrees)
        {
            float angle = -rollDegrees * Mathf.Deg2Rad;
            return new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
        }
    }
}
