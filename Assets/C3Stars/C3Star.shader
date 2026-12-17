// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Star"
{
    Properties
    {
        [HideInInspector] _C3SkyScale("Sky scale", Vector) = (1, 0.8, 1, 0)
        [HideInInspector] _C3StarRadius("Star radius", Float) = 1
        [HideInInspector] _C3StarTwinkle("Star twinkle", Float) = 1
        [HideInInspector] _C3StarDirection("Star direction", Vector) = (0, 1, 0, 0)
        [HideInInspector] _C3StarColor("Star color", Vector) = (1, 1, 1, 1)
        [HideInInspector] _C3StarSeed("Star seed", Vector) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Background+1"
            "RenderType" = "Opaque"
        }
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            Name "Star"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex StarVertex
            #pragma fragment StarFragment
            #pragma multi_compile _ DOTS_INSTANCING_ON

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _C3SkyScale;
                float _C3StarRadius;
                float _C3StarTwinkle;
                float4 _C3StarDirection;
                float4 _C3StarColor;
                float4 _C3StarSeed;
            CBUFFER_END

            #ifdef UNITY_DOTS_INSTANCING_ENABLED
                UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3StarDirection)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3StarColor)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3StarSeed)
                UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)

                static float4 unity_DOTS_Sampled_C3StarDirection;
                static float4 unity_DOTS_Sampled_C3StarColor;
                static float4 unity_DOTS_Sampled_C3StarSeed;

                void SetupDOTSC3StarPropertyCaches()
                {
                    unity_DOTS_Sampled_C3StarDirection =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3StarDirection);
                    unity_DOTS_Sampled_C3StarColor =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3StarColor);
                    unity_DOTS_Sampled_C3StarSeed =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3StarSeed);
                }

                #undef UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES
                #define UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES() \
                    SetupDOTSC3StarPropertyCaches()
                #define _C3StarDirection unity_DOTS_Sampled_C3StarDirection
                #define _C3StarColor unity_DOTS_Sampled_C3StarColor
                #define _C3StarSeed unity_DOTS_Sampled_C3StarSeed
            #endif

            struct Attributes
            {
                float3 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                half4 color : COLOR;
                float seed : TEXCOORD0;
                float pointSize : PSIZE;
            };

            Varyings StarVertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                float radius = max(_ProjectionParams.z * 0.5, 1.0) *
                    _C3StarRadius;
                float3 positionWS = _WorldSpaceCameraPos +
                    _C3StarDirection.xyz * _C3SkyScale.xyz * radius;
                output.positionCS = TransformWorldToHClip(positionWS);
                output.color = _C3StarColor;
                output.seed = _C3StarSeed.x;
                output.pointSize = 1.0;
                return output;
            }

            half4 StarFragment(Varyings input) : SV_Target
            {
                if (_C3StarTwinkle > 0.5)
                {
                    float frame = floor(_Time.y * 60.0);
                    float randomValue = frac(sin(dot(
                        float2(input.seed, frame),
                        float2(12.9898, 78.233))) * 43758.5453);
                    clip(randomValue - 0.1);
                }

                return input.color;
            }
            ENDHLSL
        }
    }
}
