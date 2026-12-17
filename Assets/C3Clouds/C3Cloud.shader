// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Cloud"
{
    Properties
    {
        _MainTex("Cloud texture", 2D) = "white" {}
        [HideInInspector] _C3CloudBlock("Cloud block", Vector) = (0, 5000, 1, 0)
        [HideInInspector] _C3CloudCenter("Cloud center", Vector) = (0, 0, 0, 0)
        [HideInInspector] _C3CloudShape("Cloud shape", Vector) = (1, 1, 0, 100)
        [HideInInspector] _C3CloudMotion("Cloud motion", Vector) = (1, 0, 0, 0)
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry-100"
            "RenderType" = "Opaque"
        }
        Blend SrcAlpha OneMinusSrcAlpha
        Cull Off
        ZWrite Off
        ZTest LEqual

        Pass
        {
            Name "Cloud"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex CloudVertex
            #pragma fragment CloudFragment
            #pragma multi_compile _ DOTS_INSTANCING_ON

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float4 _C3CloudBlock;
                float4 _C3CloudCenter;
                float4 _C3CloudShape;
                float4 _C3CloudMotion;
            CBUFFER_END

            // Absolute presented travel, shared by every billboard. The
            // motion's zw stores the travel at that cloud's spawn, so a seek
            // does not accumulate a different path from the same sky tick.
            float4 _C3CloudDrift;

            #ifdef UNITY_DOTS_INSTANCING_ENABLED
                UNITY_DOTS_INSTANCING_START(MaterialPropertyMetadata)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CloudCenter)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CloudShape)
                    UNITY_DOTS_INSTANCED_PROP(float4, _C3CloudMotion)
                UNITY_DOTS_INSTANCING_END(MaterialPropertyMetadata)

                static float4 unity_DOTS_Sampled_C3CloudCenter;
                static float4 unity_DOTS_Sampled_C3CloudShape;
                static float4 unity_DOTS_Sampled_C3CloudMotion;

                void SetupDOTSC3CloudPropertyCaches()
                {
                    unity_DOTS_Sampled_C3CloudCenter =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CloudCenter);
                    unity_DOTS_Sampled_C3CloudShape =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CloudShape);
                    unity_DOTS_Sampled_C3CloudMotion =
                        UNITY_ACCESS_DOTS_INSTANCED_PROP_WITH_DEFAULT(
                            float4,
                            _C3CloudMotion);
                }

                #undef UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES
                #define UNITY_SETUP_DOTS_MATERIAL_PROPERTY_CACHES() \
                    SetupDOTSC3CloudPropertyCaches()
                #define _C3CloudCenter unity_DOTS_Sampled_C3CloudCenter
                #define _C3CloudShape unity_DOTS_Sampled_C3CloudShape
                #define _C3CloudMotion unity_DOTS_Sampled_C3CloudMotion
            #endif

            float4 _C3CloudColor;
            float4 _C3ReflectedCameraOffset;

            struct Attributes
            {
                float3 corner : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float alpha : TEXCOORD1;
            };

            Varyings CloudVertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                float3 center = _C3CloudCenter.xyz;
                center.xz += (_C3CloudDrift.xz - _C3CloudMotion.zw) *
                    _C3CloudBlock.z * _C3CloudMotion.x;

                float3 direction = normalize(float3(
                    center.x,
                    _C3CloudShape.z + center.y,
                    center.z));
                float3 rightAxis = cross(float3(1.0, 0.0, 0.0), direction);
                float3 upAxis = cross(rightAxis, direction);
                float3 offset =
                    rightAxis * input.corner.x * _C3CloudShape.x * 0.5 +
                    upAxis * input.corner.y * _C3CloudShape.y * 0.5;
                // Clouds follow the viewer's camera. The water reflection draws
                // from the mirrored camera, below the water: anchored there, the
                // clouds sink under the water as the view climbs.
                float3 centerWS = _WorldSpaceCameraPos + _C3ReflectedCameraOffset.xyz + center;
                centerWS.y += _C3CloudBlock.x;
                float3 positionWS = centerWS + offset;
                output.positionCS = TransformWorldToHClip(positionWS);
                output.uv = TRANSFORM_TEX(input.uv, _MainTex);

                float radius = length(center.xz);
                float alpha = _C3CloudColor.a;
                if (radius > _C3CloudShape.w)
                {
                    alpha = saturate(
                        1.0 -
                        (radius - _C3CloudShape.w) /
                        (_C3CloudBlock.y - _C3CloudShape.w)) - 0.1;
                }

                output.alpha = alpha;
                return output;
            }

            half4 CloudFragment(Varyings input) : SV_Target
            {
                half4 textureColor = SAMPLE_TEXTURE2D(
                    _MainTex,
                    sampler_MainTex,
                    input.uv);
                half alpha = textureColor.a * input.alpha;
                clip(alpha);
                return half4(textureColor.rgb * _C3CloudColor.rgb, alpha);
            }
            ENDHLSL
        }
    }
}
