// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// The editor's selection mark on scenery (C3EditorObjectTool): a line
// around the selected objects' combined shape and nothing inside. The mask
// material marks the shape, grown a few pixels each way, in the stencil;
// the line material then draws it grown further, only where the mask is not.
// Cut-out leaves keep their shape. In Resources so player builds include it.
Shader "Hidden/C3/EditorOutline"
{
    Properties
    {
        _BaseMap("Texture", 2D) = "white" {}
        _Color("Color", Vector) = (0.2, 1, 0.3, 1)
        _Width("Width in pixels", Float) = 2
        _Direction("Shift direction", Vector) = (0, 0, 0, 0)
        _AlphaClip("Alpha clip", Float) = 0
        _AlphaCutoff("Alpha cutoff", Float) = 0.5
        [Enum(UnityEngine.Rendering.CompareFunction)] _StencilComp("Stencil comparison", Float) = 8
        [Enum(UnityEngine.Rendering.StencilOp)] _StencilPass("Stencil pass", Float) = 2
        [Enum(UnityEngine.Rendering.CompareFunction)] _ZTest("Depth test", Float) = 8
        _ColorMask("Color mask", Float) = 0
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Tags { "LightMode"="C3EditorOutline" }
            Cull Off
            ZWrite Off
            ZTest [_ZTest]
            ColorMask [_ColorMask]
            Stencil
            {
                Ref 64
                ReadMask 64
                WriteMask 64
                Comp [_StencilComp]
                Pass [_StencilPass]
            }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);
            float4 _Color;
            float _C3OutlineEncode;
            float _Width;
            float4 _Direction;
            float _AlphaClip;
            float _AlphaCutoff;
            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };
            struct v2f
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
            };
            v2f vert(appdata input)
            {
                v2f output;
                output.position = TransformObjectToHClip(input.vertex.xyz);
                output.position.xy += _Direction.xy * _Width * 2 / _ScaledScreenParams.xy * output.position.w;
                output.uv = input.uv;
                return output;
            }
            float4 frag(v2f input) : SV_Target
            {
                if (_AlphaClip > 0.5) clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).a - _AlphaCutoff);
                return float4(_C3OutlineEncode > 0.5 ? SRGBToLinear(_Color.rgb) : _Color.rgb, _Color.a);
            }
            ENDHLSL
        }
    }
}
