// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_RANGE_ZONES_INCLUDED
#define C3_RANGE_ZONES_INCLUDED
// Weapon ranges tinted onto the ground and water (C3RangeZones.cs).
// _C3RangeZones holds, top-down over _C3RangeZonesRect, the signed distance
// in metres to the union of every shown range: negative on ground some
// weapon reaches. Green, blue and alpha hold the same for the outlines of
// each number.
TEXTURE2D(_C3RangeZones);
SAMPLER(sampler_C3RangeZones);
float _C3RangeZonesEnabled;
// xy: the rectangle's minimum corner; zw: one over its size.
float4 _C3RangeZonesRect;

half3 C3ApplyRangeZones(half3 color, float2 world)
{
    if (_C3RangeZonesEnabled < 0.5) return color;
    float2 uv = (world - _C3RangeZonesRect.xy) * _C3RangeZonesRect.zw;
    if (any(uv < 0) || any(uv > 1)) return color;
    float4 distances = SAMPLE_TEXTURE2D_LOD(_C3RangeZones, sampler_C3RangeZones, uv, 0);
    float4 blur = max(fwidth(distances), 0.02);
    // A light fill over the reachable ground, a bright line on its border
    // and a dark one just outside, so the border reads on snow and grass.
    // Outlines draw the same lines without the fill.
    half fill = (1 - smoothstep(-blur.x, blur.x, distances.x)) * 0.07h;
    float4 borders = 1 - smoothstep(0.07 - blur, 0.07 + blur, abs(distances));
    float4 rims = 1 - smoothstep(0.2 - blur, 0.2 + blur, abs(distances - 0.12));
    half border = max(max(borders.x, borders.y), max(borders.z, borders.w));
    half rim = max(max(rims.x, rims.y), max(rims.z, rims.w)) * (1 - border);
    color = lerp(color, half3(1.0h, 0.93h, 0.72h), fill);
    color = lerp(color, half3(0.05h, 0.04h, 0.03h), rim * 0.25h);
    return lerp(color, half3(1.0h, 0.95h, 0.8h), border * 0.5h);
}
#endif
