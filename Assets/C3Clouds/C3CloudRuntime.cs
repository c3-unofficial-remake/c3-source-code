// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Rendering;
using Unity.Mathematics;

namespace C3Clouds
{
    internal struct C3CloudState
    {
        public byte Active;
        public float3 Center;
        public float BillboardFactor;
        public float AlphaLerpDistance;
        public float SpeedFactor;
        public float Height;
        public float Width;
        public float SpawnTime;
        public int MaterialIndex;

        public static C3CloudState FromMap(
            C3MapCloud cloud,
            int materialIndex)
        {
            return new C3CloudState
            {
                Active = cloud.Visible && cloud.Active ? (byte)1 : (byte)0,
                Center = new float3(
                    cloud.Coordinates.x,
                    cloud.Coordinates.y,
                    -cloud.Coordinates.z),
                BillboardFactor = cloud.BillboardFactor,
                AlphaLerpDistance = cloud.AlphaLerpDistance,
                SpeedFactor = cloud.SpeedFactor,
                Height = cloud.Height,
                Width = cloud.Width,
                SpawnTime = 0f,
                MaterialIndex = materialIndex
            };
        }
    }

    internal readonly struct C3CloudSpawnDefinition
    {
        public C3CloudSpawnDefinition(
            int materialIndex,
            float minimumUpHeight,
            float maximumUpHeight,
            float minimumHeight,
            float maximumHeight,
            float minimumWidth,
            float maximumWidth,
            float billboardFactor,
            float speedFactor)
        {
            MaterialIndex = materialIndex;
            MinimumUpHeight = minimumUpHeight;
            MaximumUpHeight = maximumUpHeight;
            MinimumHeight = minimumHeight;
            MaximumHeight = maximumHeight;
            MinimumWidth = minimumWidth;
            MaximumWidth = maximumWidth;
            BillboardFactor = billboardFactor;
            SpeedFactor = speedFactor;
        }

        public int MaterialIndex { get; }
        public float MinimumUpHeight { get; }
        public float MaximumUpHeight { get; }
        public float MinimumHeight { get; }
        public float MaximumHeight { get; }
        public float MinimumWidth { get; }
        public float MaximumWidth { get; }
        public float BillboardFactor { get; }
        public float SpeedFactor { get; }
    }
}
