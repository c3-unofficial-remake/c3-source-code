// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Sky"
{
    Properties
    {
        [HideInInspector] _C3SkyScale("Sky scale", Vector) = (1, 0.8, 1, 0)
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Background"
            "RenderType" = "Opaque"
        }
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            Name "Sky"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex SkyVertex
            #pragma fragment SkyFragment
            #pragma multi_compile _ DOTS_INSTANCING_ON

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Assets/C3EdgeWorld/C3EdgeMist.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _C3SkyScale;
            CBUFFER_END

            float4 _C3SkyDomeHorizon;
            float4 _C3SkyDomeTop;
            // The free camera sees the sky the original never shows
            // (C3EdgeWorldInstance); where the map leaves its colours black,
            // its horizon is the edge mist's, so the far edge world fades into
            // it, and its top a blue, both in the map's light.
            float _C3FreeSky;

            struct Attributes
            {
                float3 positionOS : POSITION;
                half4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                half horizonWeight : TEXCOORD0;
                float3 direction : TEXCOORD1;
            };

            Varyings SkyVertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                float radius = max(_ProjectionParams.z * 0.5, 1.0);
                float3 positionWS = _WorldSpaceCameraPos +
                    input.positionOS * _C3SkyScale.xyz * radius;
                output.positionCS = TransformWorldToHClip(positionWS);
                output.horizonWeight = input.color.r;
                output.direction = positionWS - _WorldSpaceCameraPos;
                return output;
            }

            half4 SkyFragment(Varyings input) : SV_Target
            {
                half3 top = _C3SkyDomeTop.rgb;
                half3 horizon = _C3SkyDomeHorizon.rgb;
                if (_C3FreeSky > 0.5 && max(dot(top, top), dot(horizon, horizon)) < 0.01)
                {
                    // By the view's height over the horizon: the dome's own
                    // weights put its top colour on the band under it. Its
                    // area blooms (C3Tone), so it sits under the mist's brightness.
                    half light = clamp(dot(_C3LightDiffuse.rgb, half3(0.299h, 0.587h, 0.114h)), 0.3h, 1.0h);
                    half up = saturate(normalize(input.direction).y);
                    return half4(lerp(C3EdgeMistColor() * 0.7h, half3(0.12h, 0.22h, 0.42h) * light, sqrt(up)), 1.0);
                }
                return half4(lerp(top, horizon, input.horizonWeight), 1.0);
            }
            ENDHLSL
        }
    }
}
