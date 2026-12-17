// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Effect Sprite"
{
    Properties
    {
        _MainTex ("Packed atlas", 2D) = "black" {}
        _Palette ("Fire palette", 2D) = "black" {}
        _Fire ("Fire", Float) = 0
        _Plain ("Plain colour texture", Float) = 0
        _DiffuseColor ("Material diffuse", Vector) = (1, 1, 1, 1)
        _DstBlend ("Destination blend", Float) = 10
        _ZTest ("Depth test", Float) = 4
        _AmbientColor ("Material ambient", Vector) = (0, 0, 0, 1)
        _EmissionColor ("Material emission", Vector) = (0, 0, 0, 1)
        _SpecularColor ("Material specular", Vector) = (0, 0, 0, 1)
        _Shininess ("Shininess", Float) = 1
        _UseLifeColor ("Animate material emission", Float) = 0
        _OffsetFactor ("Depth bias factor", Float) = 0
        _OffsetUnits ("Depth bias units", Float) = 0
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" "RenderType" = "Transparent" }
        Pass
        {
            Tags { "LightMode" = "SRPDefaultUnlit" }
            Blend SrcAlpha [_DstBlend]
            Cull Off
            ZWrite Off
            ZTest [_ZTest]
            Offset [_OffsetFactor], [_OffsetUnits]
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "../C3Rendering/C3Lighting.hlsl"
            TEXTURE2D(_MainTex); SAMPLER(sampler_MainTex);
            TEXTURE2D(_Palette); SAMPLER(sampler_Palette);
            CBUFFER_START(UnityPerMaterial)
                float _Fire;
                float _Plain;
                float4 _DiffuseColor;
                float4 _AmbientColor;
                float4 _EmissionColor;
                float4 _SpecularColor;
                float _Shininess;
                float _UseLifeColor;
            CBUFFER_END
            struct Attributes
            {
                float3 position : POSITION;
                float3 uv : TEXCOORD0;
                float2 offset : TEXCOORD1;
                float4 color : COLOR;
            };
            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
                nointerpolation uint channel : TEXCOORD3;
                float4 color : COLOR;
                float3 lightVector : TEXCOORD1;
                float3 halfVector : TEXCOORD2;
            };
            Varyings Vert(Attributes input)
            {
                Varyings output;
                float3 viewPosition = TransformWorldToView(input.position);
                viewPosition.xy += input.offset;
                output.position = mul(UNITY_MATRIX_P, float4(viewPosition, 1));
                output.uv = input.uv.xy;
                // A packed animation channel must stay constant across the sprite.
                output.channel = (uint)input.uv.z;
                output.color = input.color;
                // The original's light rides with the camera: _C3LightVector is a
                // camera-relative position, as C3MapObject and C3Decal read it.
                float3 lightDirection = normalize(_C3LightVector.xyz +
                    (_WorldSpaceCameraPos - input.position) * _C3LightVector.w);
                float3 viewDirection = normalize(_WorldSpaceCameraPos - input.position);
                output.lightVector = mul((float3x3)UNITY_MATRIX_V, lightDirection);
                output.halfVector = mul((float3x3)UNITY_MATRIX_V, normalize(lightDirection + viewDirection));
                return output;
            }
            half4 Frag(Varyings input) : SV_Target
            {
                float4 packed = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv.xy);
                if (_Plain > 0.5)
                {
                    // fx.id29: lit texture colour, texture alpha times material alpha.
                    float3 plainAmbient = _EmissionColor.rgb + _AmbientColor.rgb *
                        (_C3LightModelAmbient.rgb + _C3LightAmbient.rgb);
                    float3 plainDiffuse = max(input.lightVector.z, 0) * _DiffuseColor.rgb *
                        _C3LightDiffuse.rgb;
                    return half4(packed.rgb * (plainAmbient + plainDiffuse) * input.color.rgb,
                        packed.a * input.color.a);
                }
                float density = packed[input.channel];
                if (_Fire > 0.5)
                {
                    float3 fire = SAMPLE_TEXTURE2D(_Palette, sampler_Palette, float2(density, 0.5)).rgb;
                    return half4(fire * input.color.rgb, input.color.a);
                }
                float alpha = input.color.a * density + saturate(density - (1 - input.color.a));
                float3 emission = lerp(_EmissionColor.rgb, input.color.rgb, _UseLifeColor);
                float3 ambient = emission + _AmbientColor.rgb *
                    (_C3LightModelAmbient.rgb + _C3LightAmbient.rgb);
                float3 diffuse = max(input.lightVector.z, 0) * _DiffuseColor.rgb * input.color.rgb * _C3LightDiffuse.rgb;
                float3 specular = pow(max(input.halfVector.z, 0), _Shininess) *
                    _SpecularColor.rgb * _C3LightSpecular.rgb;
                return half4(density * (ambient + diffuse) + specular, alpha);
            }
            ENDHLSL
        }
    }
}
