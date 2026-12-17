// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Lua;
using C3Assets;
using UnityEngine;

namespace C3Rendering
{
    public sealed class C3MapCameraBlock
    {
        internal C3MapCameraBlock(C3MapMainCamera mainCamera) => MainCamera = mainCamera;

        public C3MapMainCamera MainCamera { get; }
    }

    public sealed class C3MapMainCamera
    {
        internal C3MapMainCamera(
            Vector3 target,
            Vector3 position,
            Vector3 up,
            float focalLength,
            float depthOfView)
        {
            Target = target;
            Position = position;
            Up = up;
            FocalLength = focalLength;
            DepthOfView = depthOfView;
        }

        public Vector3 Target { get; }

        public Vector3 Position { get; }

        public Vector3 Up { get; }

        public float FocalLength { get; }

        public float DepthOfView { get; }
    }

    public static class C3MapCameraReader
    {
        public static C3MapMainCamera ReadDefault(string gameRoot)
        {
            C3DefaultCameraRow settings = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("environment").Camera;
            float height = settings.SphereLength;
            float angle = -settings.MaxHeightMaxAngle;
            float focalLength = settings.MaxFocalLength;
            if (!float.IsFinite(height) || height <= 0f ||
                !float.IsFinite(angle) || angle <= 0f || angle >= 90f ||
                !float.IsFinite(focalLength) || focalLength <= 0f)
            {
                throw new InvalidDataException(
                    "The default camera height, angle, or focal length is invalid.");
            }

            float radians = angle * Mathf.Deg2Rad;
            return new C3MapMainCamera(
                new Vector3(0f, height, Mathf.Atan(angle) * height),
                new Vector3(0f, 0.1f * Mathf.Sin(radians),
                    0.1f * Mathf.Cos(radians)),
                Vector3.up,
                focalLength,
                depthOfView: 1200f);
        }
    }


    // The default camera's height limit, steepest angle and focal length.
    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultCameraRow
    {
        public float SphereLength;
        public float MaxHeightMaxAngle;
        public float MaxFocalLength;
    }
}
