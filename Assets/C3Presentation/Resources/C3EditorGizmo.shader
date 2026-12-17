// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// The editor's transform gizmo (C3EditorGizmo): one colour per handle,
// shaded by the normal against a light over the camera's shoulder, drawn on
// top of everything as Unity draws its handles. Back faces are culled, so
// the convex cones and shafts keep their shape without a depth test. In
// Resources so player builds include it.
Shader "Hidden/C3/EditorGizmo"
{
    Properties
    {
        _Color ("Color", Vector) = (1, 1, 1, 1)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Overlay" "RenderType"="Transparent" }
        Pass
        {
            Cull Back
            ZWrite Off
            ZTest Always
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float4 _Color;
            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };
            struct v2f
            {
                float4 position : SV_POSITION;
                float lit : TEXCOORD0;
            };
            v2f vert(appdata input)
            {
                v2f output;
                output.position = UnityObjectToClipPos(input.vertex);
                float3 normal = normalize(mul((float3x3)UNITY_MATRIX_IT_MV, input.normal));
                output.lit = 0.8 + 0.3 * dot(normal, normalize(float3(-0.4, 0.6, 1.0)));
                return output;
            }
            float4 frag(v2f input) : SV_Target
            {
                return float4(_Color.rgb * input.lit, _Color.a);
            }
            ENDHLSL
        }
    }
}
