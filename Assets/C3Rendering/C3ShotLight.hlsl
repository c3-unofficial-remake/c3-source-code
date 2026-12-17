// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_SHOT_LIGHT_INCLUDED
#define C3_SHOT_LIGHT_INCLUDED

// The shot light enhancement's flashes (C3ShotLights); its capacity there
// matches this one.
#define C3_SHOT_LIGHT_CAPACITY 64

float _C3ShotLightCount;
// xyz: centre, w: radius squared.
float4 _C3ShotLights[C3_SHOT_LIGHT_CAPACITY];
// rgb: colour times its current intensity.
float4 _C3ShotLightColors[C3_SHOT_LIGHT_CAPACITY];

// The light the flashes add per unit of albedo. No flash adds exactly zero,
// so the look without the enhancement stays as it was.
half3 C3ShotLight(float3 positionWS, float3 normalWS)
{
    half3 sum = 0;
    uint count = (uint)_C3ShotLightCount;
    [loop]
    for (uint index = 0; index < count; index++)
    {
        float3 toLight = _C3ShotLights[index].xyz - positionWS;
        float distanceSquared = dot(toLight, toLight);
        float falloff = saturate(1.0 - distanceSquared / _C3ShotLights[index].w);
        if (falloff <= 0.0) continue;
        // A surface turned away still catches a little, as a flash in smoke
        // lights everything around it; a back is never as bright as a face.
        float facing = dot(normalWS, toLight * rsqrt(max(distanceSquared, 1e-4)));
        float wrap = saturate(facing * 0.5 + 0.5);
        sum += _C3ShotLightColors[index].rgb * (falloff * falloff * wrap * wrap);
    }

    // Overlapping flashes of a big volley approach a ceiling instead of adding
    // up to white.
    half peak = max(sum.r, max(sum.g, sum.b));
    return sum * rcp(1.0h + peak);
}

#endif
