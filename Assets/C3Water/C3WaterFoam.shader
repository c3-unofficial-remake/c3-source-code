// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Water Foam"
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
            "Queue" = "Transparent+1"
        }

        Pass
        {
            Name "Water Foam"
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
            // The water's own sampler follows the texture filtering setting; foam
            // stays smooth at every setting.
            SAMPLER(sampler_linear_repeat);

            struct Attributes
            {
                float3 positionWS : POSITION;
                // xy: the point relative to the ring's centre; z: its
                // strength.
                float4 shape : TEXCOORD0;
                // x: a ring's radius, y: half its band, both in shape units.
                float2 ring : TEXCOORD1;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float4 shape : TEXCOORD1;
                float2 ring : TEXCOORD2;
            };

            float Noise(float2 value)
            {
                return SAMPLE_TEXTURE2D(_WaveMap, sampler_linear_repeat, value).r;
            }

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformWorldToHClip(input.positionWS);
                output.positionWS = input.positionWS;
                output.shape = input.shape;
                output.ring = input.ring;
                return output;
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                float distanceToCore = abs(length(input.shape.xy) - input.ring.x);
                float halfBand = input.ring.y;
                // Soft across its whole width, with no flat core.
                float body = smoothstep(0.0, 1.0, saturate(1.0 - distanceToCore / halfBand));
                float coverage = saturate(body * input.shape.z);

                // Foam as soft bubbles: two coarse octaves of the water's own
                // noise, drifting apart, with a threshold that falls as the
                // ring fades, so it thins out gently.
                float2 world = input.positionWS.xz;
                float time = _Time.y;
                // A fine third octave gives the foam grain up close; far off
                // the texture's mips average it out.
                float bubbles = 0.5 * Noise(world * 0.04 + float2(time * 0.004, -time * 0.003)) +
                    0.3 * Noise(world * 0.1 + float2(-time * 0.009, time * 0.007)) +
                    0.2 * Noise(world * 0.37 + float2(time * 0.017, time * 0.013));
                float threshold = 1.0 - coverage * 0.7;
                float foam = smoothstep(threshold - 0.2, threshold + 0.4, bubbles + coverage * 0.15);
                // No stray bubbles where the ring has faded out.
                foam *= saturate(coverage * 4.0);
                // Thinner patches here and there, so the ring is not even.
                foam *= lerp(1.0, smoothstep(0.2, 0.6, Noise(world * 0.12 + float2(-time * 0.006, -time * 0.005))), 0.4);
                // The churned water around the foam reads a little lighter
                // than the water itself.
                float veil = coverage * 0.3;

                float3 lightDirection = normalize(_C3LightVector.xyz + _WorldSpaceCameraPos - input.positionWS);
                half3 stages = saturate(_C3LightingStages.xyz);
                half3 ambient = C3AmbientStageTerm(_C3LightModelAmbient.rgb + _C3LightAmbient.rgb) * stages.x;
                half3 direct = _C3LightDiffuse.rgb * saturate(lightDirection.y) * stages.y;
                // Dimmed at night and under cloud like the water under it.
                half3 light = min(ambient + direct, 1.0h) * C3SkyLightGain();

                half3 foamColor = half3(0.8h, 0.87h, 0.89h) * light;
                half3 veilColor = half3(0.42h, 0.6h, 0.66h) * light;
                half mist = C3EdgeMistAmount(input.positionWS);

                half alpha = saturate(foam * 0.45 + veil * (1.0 - foam));
                half3 color = lerp(veilColor, foamColor, saturate(foam / max(alpha, 0.001h)));
                return half4(color, alpha * (1.0h - mist));
            }
            ENDHLSL
        }
    }
}
