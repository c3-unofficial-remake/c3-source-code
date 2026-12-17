// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Patrol Route"
{
    Properties
    {
        [HideInInspector] _C3Drape("Terrain drape", Float) = 0
        [HideInInspector] _C3DrapeLift("Terrain lift", Float) = 0.02
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest("Z test", Float) = 4
        _BaseMap("Texture", 2D) = "white" {}
        _Opacity("Opacity", Range(0, 1)) = 1
        _Ring("Ring", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent+110"
        }

        Pass
        {
            Name "PatrolRoute"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            Blend SrcAlpha OneMinusSrcAlpha
            Cull Off
            ZWrite Off
            ZTest [_ZTest]
            Offset -1, -1

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile_local_fragment _ C3_MARKER_OVERLAY
            #pragma multi_compile_instancing
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Assets/C3Rendering/C3Lighting.hlsl"
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            float4 _BaseMap_ST;
            float _Opacity;
            float _Ring;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float length : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings Vertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                output.positionWS = C3DrapePosition(TransformObjectToWorld(input.positionOS.xyz), input.positionOS.y);
                output.positionCS = TransformWorldToHClip(output.positionWS);
                output.uv = input.uv;
                output.length = length(TransformObjectToWorldDir(float3(0, 0, 1), false));
                return output;
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                C3ClipMarker(input.positionCS);
                float2 p = input.uv - .5;
                half4 color = half4(.9, .65, .2, .55);
                float mask = 1;
                if (_Ring > .5)
                {
                    float radius = length(p);
                    float pulse = .015 * sin(_Time.y * 3);
                    mask = 1 - smoothstep(.025, .055, abs(radius - .36 - pulse));
                }
                else
                {
                    float along = input.uv.y * input.length;
                    float2 bead = float2(p.x, (frac(along / 1.4) - .5) * 3);
                    mask = 1 - smoothstep(.3, .48, length(bead));
                }
                color.a *= mask * _Opacity;
                Light mainLight = GetMainLight(TransformWorldToShadowCoord(input.positionWS));
                color.rgb *= lerp(
                    half3(1.0h, 1.0h, 1.0h),
                    C3ShadowTint(mainLight.shadowAttenuation),
                    saturate(_C3LightingStages.w));
                return color;
            }
            ENDHLSL
        }
    }
}
