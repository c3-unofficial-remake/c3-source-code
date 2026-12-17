// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Decal"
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
        _BaseMap("Texture", 2D) = "white" {}
        _AmbientColor("Ambient", Vector) = (0.15686, 0.15686, 0.15686, 1)
        _DiffuseColor("Diffuse", Vector) = (0.78125, 0.78125, 0.78125, 1)
        _EmissionColor("Emission", Vector) = (0, 0, 0, 1)
        _SpecularColor("Specular", Vector) = (0, 0, 0, 1)
        _Shininess("Shininess", Float) = 16
        _NoLighting("No lighting", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
        }

        Pass
        {
            Name "Forward"
            Tags { "LightMode" = "UniversalForward" }

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest Less
            Cull Back

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Assets/C3Rendering/C3Lighting.hlsl"
            #include "Assets/C3Rendering/C3ShotLight.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);

            CBUFFER_START(UnityPerMaterial)
                float _C3Drape;
                float _C3DrapeLift;
                float _C3TerrainGrid;
                float4 _C3GridBounds;
                float4 _C3GridUvX;
                float4 _C3GridUvZ;
                float4 _C3GridUvOrigin;
                float4 _AmbientColor;
                float4 _DiffuseColor;
                float4 _EmissionColor;
                float4 _SpecularColor;
                float _Shininess;
                float _NoLighting;
            CBUFFER_END
            #define C3_DRAPE_MATERIAL_BUFFER
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float2 uv : TEXCOORD1;
                half3 lighting : TEXCOORD3;
                half3 specular : TEXCOORD4;
                float2 footprint : TEXCOORD5;
            };

            Varyings Vertex(Attributes input)
            {
                Varyings output;
                VertexPositionInputs positions = GetVertexPositionInputs(input.positionOS.xyz);
                output.footprint = 0.5;
                output.uv = input.uv;
                if (_C3TerrainGrid > 0.5)
                {
                    float2 minimum = TransformObjectToWorld(float3(_C3GridBounds.x, 0, _C3GridBounds.y)).xz;
                    float2 maximum = TransformObjectToWorld(float3(_C3GridBounds.z, 0, _C3GridBounds.w)).xz;
                    float2 gridOrigin = -_C3SurfaceSize.xy * 0.5;
                    float2 first = floor(minimum - gridOrigin) + gridOrigin;
                    float2 last = ceil(maximum - gridOrigin) + gridOrigin;
                    // Large authored rectangles relax spacing but keep the draw bounded.
                    float2 step = max(1, ceil((last - first) / 32));
                    float2 gridPosition = min(first + input.positionOS.xz * step, last);
                    positions.positionWS = float3(gridPosition.x, 0, gridPosition.y);
                    float2 local = TransformWorldToObject(positions.positionWS).xz;
                    output.uv = _C3GridUvOrigin.xy + local.x * _C3GridUvX.xy + local.y * _C3GridUvZ.xy;
                    output.footprint = (local - _C3GridBounds.xy) / (_C3GridBounds.zw - _C3GridBounds.xy);
                }
                positions.positionWS = C3DrapePosition(positions.positionWS, input.positionOS.y);
                positions.positionCS = TransformWorldToHClip(positions.positionWS);
                VertexNormalInputs normals = GetVertexNormalInputs(input.normalOS);
                output.positionCS = positions.positionCS;
                output.positionWS = positions.positionWS;

                half3 normalWS = C3DrapeNormal(positions.positionWS, normalize(normals.normalWS));
                half3 lightDirection = normalize(
                    _C3LightVector.xyz +
                    _WorldSpaceCameraPos -
                    positions.positionWS);
                half3 viewDirection = normalize(
                    _WorldSpaceCameraPos - positions.positionWS);
                half3 halfDirection = normalize(lightDirection + viewDirection);
                half diffuse = max(dot(lightDirection, normalWS), 0.0h);
                half specular = pow(
                    max(dot(halfDirection, normalWS), 0.0h),
                    max(_Shininess, 0.0001));
                half3 ambient = _EmissionColor.rgb * C3SkyEmissionGain() + _AmbientColor.rgb *
                    (_C3LightModelAmbient.rgb + _C3LightAmbient.rgb);
                half3 direct = _DiffuseColor.rgb * _C3LightDiffuse.rgb * diffuse;
                half3 stages = saturate(_C3LightingStages.xyz);
                output.lighting =
                    C3AmbientStageTerm(ambient) * stages.x + direct * stages.y;
                output.specular =
                    _SpecularColor.rgb * _C3LightSpecular.rgb * specular * stages.z;
                return output;
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                clip(min(input.footprint, 1 - input.footprint));
                half4 texel = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
                half3 color = texel.rgb;
                if (_NoLighting < 0.5)
                {
                    half3 stages = saturate(_C3LightingStages.xyz);
                    color = lerp(
                        color,
                        color * input.lighting + input.specular,
                        saturate(stages.x + stages.y + stages.z));

                    float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                    Light mainLight = GetMainLight(shadowCoord);
                    color *= lerp(
                        half3(1.0h, 1.0h, 1.0h),
                        C3ShadowTint(mainLight.shadowAttenuation),
                        saturate(_C3LightingStages.w));
                    color += texel.rgb * C3ShotLight(input.positionWS, float3(0, 1, 0));
                }

                return half4(color, texel.a * _DiffuseColor.a);
            }
            ENDHLSL
        }
    }
}
