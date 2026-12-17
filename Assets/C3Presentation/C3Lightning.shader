// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// A storm's bolts (C3LightningBolts): camera-facing ribbons, a bright core
// down the middle of each and a soft bluish glow about it, and a glow flat on
// the ground at the foot, their brightness in the vertex alpha, added to the
// frame. They write no depth, so the fog of war covers a bolt as it covers
// the ground behind it.
Shader "C3/Lightning"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        Pass
        {
            Tags { "LightMode" = "SRPDefaultUnlit" }
            Blend One One
            Cull Off
            ZWrite Off
            ZTest LEqual
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            // The core's colour, past white so it saturates, and the glow's.
            static const half3 Core = half3(1.6h, 1.65h, 1.8h);
            static const half3 Glow = half3(0.45h, 0.55h, 1.0h);

            struct Attributes
            {
                float3 positionOS : POSITION;
                half4 color : COLOR;
                // x: across the ribbon, -1 to 1; y: 0 on a ribbon, over 1.5
                // on the ground's glow, whose place is (x, y - 3).
                float2 across : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                half4 color : COLOR;
                float2 across : TEXCOORD0;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS);
                output.color = input.color;
                output.across = input.across;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half3 light;
                if (input.across.y > 1.5)
                {
                    float r = length(float2(input.across.x, input.across.y - 3.0));
                    light = Glow * (exp(-r * r * 5.0) * (1.0 - smoothstep(0.7, 1.0, r))) +
                        Core * 0.6 * exp(-r * r * 60.0);
                }
                else
                {
                    float d = abs(input.across.x);
                    light = Core * saturate(1.0 - d * 9.0) + Glow * (0.55 * exp(-d * d * 7.0) * (1.0 - d));
                }
                return half4(light * input.color.a, 1.0);
            }
            ENDHLSL
        }
    }
}
