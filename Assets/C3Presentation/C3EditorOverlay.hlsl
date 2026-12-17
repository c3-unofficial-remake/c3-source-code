// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_EDITOR_OVERLAY_INCLUDED
#define C3_EDITOR_OVERLAY_INCLUDED
// The editor's landmass overlay (C3LandmassOverlay.cs):
// one texel a navigation cell, top-down over _C3EditorOverlayRect, its
// colour blended over the ground by its alpha.
TEXTURE2D(_C3EditorOverlay);
SAMPLER(sampler_point_clamp_C3EditorOverlay);
float _C3EditorOverlayEnabled;
// xy: the rectangle's minimum corner; zw: one over its size.
float4 _C3EditorOverlayRect;

half3 C3ApplyEditorOverlay(half3 color, float2 world)
{
    if (_C3EditorOverlayEnabled < 0.5) return color;
    float2 uv = (world - _C3EditorOverlayRect.xy) * _C3EditorOverlayRect.zw;
    if (any(uv < 0) || any(uv > 1)) return color;
    half4 tint = SAMPLE_TEXTURE2D_LOD(_C3EditorOverlay, sampler_point_clamp_C3EditorOverlay, uv, 0);
    return lerp(color, tint.rgb, tint.a);
}

// The bot debugger's ground overlay (C3DebugLines.Area): its areas painted
// top-down over _C3DebugGroundRect, filtered, blended over the ground by
// their alpha.
TEXTURE2D(_C3DebugGround);
SAMPLER(sampler_C3DebugGround);
float _C3DebugGroundEnabled;
// xy: the rectangle's minimum corner; zw: one over its size.
float4 _C3DebugGroundRect;

half3 C3ApplyDebugGround(half3 color, float2 world)
{
    if (_C3DebugGroundEnabled < 0.5) return color;
    float2 uv = (world - _C3DebugGroundRect.xy) * _C3DebugGroundRect.zw;
    if (any(uv < 0) || any(uv > 1)) return color;
    half4 tint = SAMPLE_TEXTURE2D_LOD(_C3DebugGround, sampler_C3DebugGround, uv, 0);
    return lerp(color, tint.rgb, tint.a);
}
#endif
