// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    // The wind the tree sway enhancement bends trees by (C3TreeSway.hlsl):
    // the sky's, as the environment presentation shows it, with its gust
    // (C3Weather).
    public static class C3TreeWind
    {
        // The original's wind length that bends trees as far as they go; the
        // original's default wind is about a third of it.
        public const float GaleWind = 3f;

        // The one wind global every shader that moves with it reads: x and z
        // of the downwind direction, the force from 0 to 1 with its gust in
        // it, and the gust alone.
        private static readonly int WindId = Shader.PropertyToID("_C3Wind");

        // Along the original's wind X and Z, as the fog clouds drift
        // (C3FogClouds). A map without wind keeps the shader's calm breeze.
        public static void Blow(float2 wind, float gust = 1f)
        {
            float length = math.length(wind);
            float2 direction = length > 0f ? new float2(wind.x, -wind.y) / length : float2.zero;
            Shader.SetGlobalVector(WindId, new Vector4(direction.x, direction.y, math.saturate(length * gust / GaleWind), gust));
        }
    }
}
