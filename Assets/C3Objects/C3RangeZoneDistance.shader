// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "Hidden/C3/Range Zone Distance"
{
    // Writes each range's signed distance into the top-down zone texture
    // (C3RangeZones.cs); the minimum blend keeps the union. A zone writes
    // red, an outline the channel of its number. One quad per range:
    // positions are world xz, uv0 the centre, uv1 the minimum and maximum
    // range, uv2.x the outline number.
    SubShader
    {
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always
            BlendOp Min
            Blend One One

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment

            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"

            float4 _C3RangeZonesRect;
            float _C3RangeZonesMargin;

            struct Attributes
            {
                float3 position : POSITION;
                float2 center : TEXCOORD0;
                float2 range : TEXCOORD1;
                float2 outline : TEXCOORD2;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 world : TEXCOORD0;
                float2 center : TEXCOORD1;
                float2 range : TEXCOORD2;
                float outline : TEXCOORD3;
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                float2 uv = (input.position.xz - _C3RangeZonesRect.xy) * _C3RangeZonesRect.zw;
                output.positionCS = float4(uv * 2 - 1, 0.5, 1);
                #if UNITY_UV_STARTS_AT_TOP
                output.positionCS.y = -output.positionCS.y;
                #endif
                output.world = input.position.xz;
                output.center = input.center;
                output.range = input.range;
                output.outline = input.outline.x;
                return output;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                float radius = length(input.world - input.center);
                float signedDistance = max(radius - input.range.y, input.range.x - radius);
                float4 channel = float4(0, 1, 2, 3) == round(input.outline);
                return lerp(_C3RangeZonesMargin, min(signedDistance, _C3RangeZonesMargin), channel);
            }
            ENDHLSL
        }
    }
}
