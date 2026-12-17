// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_LIGHTING_INCLUDED
#define C3_LIGHTING_INCLUDED

float4 _C3LightDirection;
float4 _C3LightVector;
float4 _C3LightModelAmbient;
float4 _C3LightAmbient;
float4 _C3LightDiffuse;
float4 _C3LightSpecular;
float4 _C3TerrainAmbient;
float4 _C3TerrainDiffuse;
float4 _C3ShadowColor;
float4 _C3LightingStages;
float _C3RimStage;
float _C3TreeLuminanceContrast;
float _C3ShaderQuality;
// How much the view's light (C3SkyLight) dims the world against a clear
// noon, for what the light model does not reach and what must not dim.
float _C3SkyLightDim;

// How much it dims, by colour, what lights itself (C3SkyLight.Emission),
// one minus its factor, so unset it dims nothing.
float4 _C3SkyEmissionDim;

half C3SkyLightGain()
{
    return 1.0h - saturate(_C3SkyLightDim);
}

half3 C3SkyEmissionGain()
{
    return 1.0h - min(_C3SkyEmissionDim.rgb, 1.0h);
}

bool C3UsesShaderModel3()
{
    return _C3ShaderQuality > 0.5;
}

half3 C3AmbientStageTerm(half3 ambient)
{
    half peak = max(ambient.r, max(ambient.g, ambient.b));
    half3 preview = peak > 0.0001h
        ? ambient / peak
        : half3(1.0h, 1.0h, 1.0h);
    half nativeLightingEnabled = saturate(
        _C3LightingStages.y + _C3LightingStages.z);
    return lerp(preview, ambient, nativeLightingEnabled);
}

half3 C3ShadowTint(half shadowAttenuation)
{
    return lerp(_C3ShadowColor.rgb, half3(1.0h, 1.0h, 1.0h), shadowAttenuation);
}

#endif
