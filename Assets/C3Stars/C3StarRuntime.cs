// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Rendering;
using Unity.Mathematics;

namespace C3Stars
{
    internal struct C3StarState
    {
        public byte Active;
        public float3 Direction;
        public float4 Color;
        public float Seed;

        public static C3StarState FromMap(C3MapStar source)
        {
            return Create(
                new float4(
                    source.Color.x,
                    source.Color.y,
                    source.Color.z,
                    source.Color.w),
                source.Phi,
                source.Theta,
                source.Magnitude);
        }

        public static C3StarState Create(
            float4 color,
            float phi,
            float theta,
            float seed)
        {
            float horizontal = math.cos(theta);
            return new C3StarState
            {
                Active = 1,
                Direction = new float3(
                    math.cos(phi) * horizontal,
                    math.sin(theta),
                    -math.sin(phi) * horizontal),
                Color = color,
                Seed = seed
            };
        }
    }
}
