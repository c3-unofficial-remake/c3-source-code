// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Water Spray"
{
    Properties
    {
        _WaveMap("Wave noise", 2D) = "gray" {}
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent+2"
        }

        Pass
        {
            Name "Water Spray"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Assets/C3Rendering/C3Lighting.hlsl"
            #include "Assets/C3EdgeWorld/C3EdgeMist.hlsl"

            TEXTURE2D(_WaveMap);
            SAMPLER(sampler_linear_repeat);

            struct Attributes
            {
                float3 center : POSITION;
                // xy: the corner, -1..1; z: half the puff's size; w: its opacity.
                float4 corner : TEXCOORD0;
                // x: a per-puff offset into the noise; y: 1 for a single drop.
                float2 seed : TEXCOORD1;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float4 corner : TEXCOORD1;
                float2 seed : TEXCOORD2;
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                float3 right = UNITY_MATRIX_V[0].xyz;
                float3 up = UNITY_MATRIX_V[1].xyz;
                float3 position = input.center +
                    (right * input.corner.x + up * input.corner.y) * input.corner.z;
                output.positionCS = TransformWorldToHClip(position);
                output.positionWS = position;
                output.corner = input.corner;
                output.seed = input.seed;
                return output;
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                float radius = length(input.corner.xy);
                float2 noiseUv = input.corner.xy * 0.18 + input.seed.x;
                float droplets = SAMPLE_TEXTURE2D(_WaveMap, sampler_linear_repeat, noiseUv).r;
                float grain = SAMPLE_TEXTURE2D(_WaveMap, sampler_linear_repeat, noiseUv * 2.7 + 0.31).r;
                // A drop is a soft dot; a puff has a broken rim and holes, so
                // it reads as spray, not as a disc.
                float dot = 1.0 - smoothstep(0.35, 1.0, radius);
                float puff = (1.0 - smoothstep(0.2, 1.0, radius + (droplets - 0.5) * 0.6)) *
                    smoothstep(0.25, 0.75, grain + 0.2);
                float density = saturate(lerp(puff, dot, input.seed.y));
                if (density <= 0.0)
                {
                    discard;
                }

                float3 lightDirection = normalize(_C3LightVector.xyz + _WorldSpaceCameraPos - input.positionWS);
                half3 stages = saturate(_C3LightingStages.xyz);
                half3 ambient = C3AmbientStageTerm(_C3LightModelAmbient.rgb + _C3LightAmbient.rgb) * stages.x;
                half3 direct = _C3LightDiffuse.rgb * (0.4h + 0.4h * saturate(lightDirection.y)) * stages.y;
                // Lit as the scene is, dimmed at night and under cloud like
                // the water it falls on; spray is grey-white, never a glare.
                half3 light = min(ambient + direct, 1.0h) * C3SkyLightGain();
                half3 color = half3(0.7h, 0.75h, 0.78h) * light;
                half mist = C3EdgeMistAmount(input.positionWS);
                return half4(color, density * input.corner.w * 0.65h * (1.0h - mist));
            }
            ENDHLSL
        }
    }
}
