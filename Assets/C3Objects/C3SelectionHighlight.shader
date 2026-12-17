// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Selection Highlight"
{
    Properties
    {
        [HideInInspector] _C3Drape("Terrain drape", Float) = 0
        [HideInInspector] _C3DrapeLift("Terrain lift", Float) = 0.02
        [HideInInspector] _C3TerrainGrid("Terrain grid", Float) = 0
        [HideInInspector] _C3GridBounds("Grid footprint", Vector) = (0,0,1,1)
        [HideInInspector] _C3GridUvX("Grid UV X", Vector) = (1,0,0,0)
        [HideInInspector] _C3GridUvZ("Grid UV Z", Vector) = (0,1,0,0)
        [HideInInspector] _C3GridUvOrigin("Grid UV origin", Vector) = (0,0,0,0)
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest("Z test", Float) = 2
        _BaseMap("Texture", 2D) = "white" {}
        _BaseColor("Color", Vector) = (1, 1, 1, 1)
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent-11"
        }

        Pass
        {
            Name "SelectionHighlight"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            Blend SrcAlpha OneMinusSrcAlpha
            Cull Off
            ZWrite Off
            ZTest [_ZTest]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            float _C3TerrainGrid;
            float4 _C3GridBounds;
            float4 _C3GridUvX;
            float4 _C3GridUvZ;
            float4 _C3GridUvOrigin;
            UNITY_INSTANCING_BUFFER_START(C3Indicator)
                UNITY_DEFINE_INSTANCED_PROP(float4, _BaseColor)
            UNITY_INSTANCING_BUFFER_END(C3Indicator)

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
                float2 footprint : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings Vertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                float3 world = TransformObjectToWorld(input.positionOS.xyz);
                output.uv = input.uv;
                output.footprint = 0.5;
                if (_C3TerrainGrid > 0.5)
                {
                    float2 minimum = TransformObjectToWorld(float3(_C3GridBounds.x, 0, _C3GridBounds.y)).xz;
                    float2 maximum = TransformObjectToWorld(float3(_C3GridBounds.z, 0, _C3GridBounds.w)).xz;
                    float2 gridOrigin = -_C3SurfaceSize.xy * 0.5;
                    float2 first = floor(minimum - gridOrigin) + gridOrigin;
                    float2 last = ceil(maximum - gridOrigin) + gridOrigin;
                    float2 step = max(1, ceil((last - first) / 32));
                    float2 gridPosition = min(first + input.positionOS.xz * step, last);
                    world = float3(gridPosition.x, 0, gridPosition.y);
                    float2 local = TransformWorldToObject(world).xz;
                    output.uv = _C3GridUvOrigin.xy + local.x * _C3GridUvX.xy + local.y * _C3GridUvZ.xy;
                    output.footprint = (local - _C3GridBounds.xy) / (_C3GridBounds.zw - _C3GridBounds.xy);
                }
                // A unit on a bridge stands over the terrain: its ring lies
                // where the instance puts it, on the walkway, not draped below.
                float3 origin = TransformObjectToWorld(float3(0, 0, 0));
                bool raised = _C3TerrainGrid < 0.5 && _C3Drape > 0.5 && _C3SurfaceReady > 0.5 &&
                    origin.y > C3SurfaceHeight(origin.xz) + 0.1;
                output.positionCS = TransformWorldToHClip(raised
                    ? world + float3(0, _C3DrapeLift + input.positionOS.y, 0)
                    : C3DrapePosition(world, input.positionOS.y));
                return output;
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                clip(min(input.footprint, 1 - input.footprint));
                half4 color = SAMPLE_TEXTURE2D(
                    _BaseMap,
                    sampler_BaseMap,
                    input.uv) * UNITY_ACCESS_INSTANCED_PROP(C3Indicator, _BaseColor);
                clip(color.a - (0.5h / 255.0h));
                return color;
            }
            ENDHLSL
        }
    }
}
