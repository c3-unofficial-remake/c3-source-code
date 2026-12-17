// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_EDGE_MIST_INCLUDED
#define C3_EDGE_MIST_INCLUDED

#include "Assets/C3Rendering/C3Lighting.hlsl"

// The horizon mist past the playable map (C3EdgeWorldInstance): xy, the
// map's half extents; z and w, the distances past its edge where the mist
// begins and where it is whole. Zero when the edge world is off.
float4 _C3EdgeMist;

half C3EdgeMistAmount(float3 positionWS)
{
    if (_C3EdgeMist.w <= 0.0)
    {
        return 0.0h;
    }

    float2 outside = max(abs(positionWS.xz) - _C3EdgeMist.xy, 0.0);
    return smoothstep(_C3EdgeMist.z, _C3EdgeMist.w, length(outside));
}

// A pale haze in the map's light. The sky's own colours are unusable: maps
// the original never shows the sky over leave them black.
half3 C3EdgeMistColor()
{
    half light = clamp(dot(_C3LightDiffuse.rgb, half3(0.299h, 0.587h, 0.114h)), 0.3h, 1.0h);
    return half3(0.66h, 0.70h, 0.74h) * light;
}

#endif
