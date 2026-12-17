// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// The wakes' foam buffer (C3WakeFoam): the first pass ages it, the second
// lays this frame's brushes into it.
Shader "C3/Wake Foam"
{
    Properties
    {
        _MainTex("Foam", 2D) = "black" {}
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        ZWrite Off
        ZTest Always
        Cull Off

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        ENDHLSL

        Pass
        {
            Name "Fade"

            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            float4 _Shift;
            float4 _Fade;
            float _Spread;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = input.uv;
                return output;
            }

            float2 Tap(float2 uv)
            {
                // What scrolled in from beyond the old buffer holds nothing,
                // rather than its edge smeared inward.
                if (any(uv < 0.0) || any(uv > 1.0)) return 0.0;
                return SAMPLE_TEXTURE2D_LOD(_MainTex, sampler_MainTex, uv, 0).rg;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                float2 uv = input.uv + _Shift.xy;
                // Four taps a fraction of a texel apart: a blur that grows
                // with the step, and none at all while paused.
                float2 foam = 0.25 * (
                    Tap(uv + float2(_Spread, _Spread)) + Tap(uv + float2(-_Spread, _Spread)) +
                    Tap(uv + float2(_Spread, -_Spread)) + Tap(uv + float2(-_Spread, -_Spread)));
                foam *= _Fade.xy;
                // Half floats never reach zero by fading alone.
                foam = foam < 1.0 / 512.0 ? 0.0 : foam;
                return float4(foam, 0.0, 0.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Brush"
            // Brushes that overlap keep the stronger, so a slow ship's
            // stamps never pile up whiter than a fast one's.
            BlendOp Max
            Blend One One

            HLSLPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment

            struct Attributes
            {
                float4 positionOS : POSITION;
                // x, y: the point along and across the segment; z: its
                // length; w: its half width, all in metres.
                float4 shape : TEXCOORD0;
                // r, g: strength at the start and the end; b: 1 for a crest.
                float4 color : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float4 shape : TEXCOORD0;
                float4 color : COLOR;
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.shape = input.shape;
                output.color = input.color;
                return output;
            }

            float4 Fragment(Varyings input) : SV_Target
            {
                float along = clamp(input.shape.x, 0.0, input.shape.z);
                float distance = length(float2(input.shape.x - along, input.shape.y));
                float body = smoothstep(1.0, 0.0, distance / max(input.shape.w, 1e-4));
                float strength = lerp(input.color.r, input.color.g, along / max(input.shape.z, 1e-4));
                float value = body * strength;
                return input.color.b > 0.5 ? float4(0.0, value, 0.0, 0.0) : float4(value, 0.0, 0.0, 0.0);
            }
            ENDHLSL
        }
    }
}
