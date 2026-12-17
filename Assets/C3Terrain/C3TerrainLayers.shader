// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Terrain Layers"
{
    Properties
    {
        _DiffuseTextures("Diffuse textures", 2DArray) = "" {}
        _AlphaTextures("Alpha textures", 2DArray) = "" {}
        // The editor's ghost of the ground a template sets (C3PatternTerrainGhost):
        // drawn over the terrain at its own heights, faded by a mask over a rectangle.
        [HideInInspector] _C3GhostAlpha("Ghost alpha", Float) = 1
        [HideInInspector] _C3GhostMask("Ghost mask", 2D) = "white" {}
        [HideInInspector] _C3GhostRect("Ghost rectangle", Vector) = (0, 0, 1, 1)
        [HideInInspector] _SrcBlend("Source blend", Float) = 1
        [HideInInspector] _DstBlend("Destination blend", Float) = 0
        [HideInInspector] _ZWrite("Z write", Float) = 1
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
        }

        // Every pass's per-material constants, the same in each, as the SRP
        // batcher (and Entities Graphics) needs them.
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        CBUFFER_START(UnityPerMaterial)
        float _C3GhostAlpha;
        float4 _C3GhostRect;
        CBUFFER_END
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_fragment _ C3_MINIMAP_PASS
            #pragma multi_compile_local _ C3_TERRAIN_GHOST
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Assets/C3Rendering/C3Lighting.hlsl"
            #include "Assets/C3Rendering/C3ShotLight.hlsl"
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"
            #include "Assets/C3Presentation/C3PrecipitationSurface.hlsl"
            #include "Assets/C3Presentation/C3RangeZones.hlsl"
            #include "Assets/C3Presentation/C3EditorOverlay.hlsl"
            #include "Assets/C3EdgeWorld/C3EdgeMist.hlsl"

            TEXTURE2D_ARRAY(_DiffuseTextures);
            SAMPLER(sampler_DiffuseTextures);
            TEXTURE2D_ARRAY(_AlphaTextures);
            TEXTURE2D(_C3GhostMask);
            SAMPLER(sampler_C3GhostMask);
            SAMPLER(sampler_AlphaTextures);

            int _C3ShadowSampleCount;
            float _C3ShadowThreshold;
            float4 _C3ShadowSamples[16];

            half TerrainShadow(float4 shadowCoord, half defaultAttenuation)
            {
                half attenuation = defaultAttenuation;
                #if defined(MAIN_LIGHT_CALCULATE_SHADOWS) && !defined(_MAIN_LIGHT_SHADOWS_SCREEN)
                // URP's macro is unparenthesised. Without the parentheses, a coordinate
                // past the far plane (all of them over the empty map URP binds when no
                // shadow map renders) entered here with no samples and divided by zero.
                if (_C3ShadowSampleCount > 0 && !(BEYOND_SHADOW_FAR(shadowCoord)))
                {
                    half visibility = 0.0h;
                    [unroll]
                    for (int sampleIndex = 0; sampleIndex < 16; sampleIndex++)
                    {
                        if (sampleIndex < _C3ShadowSampleCount)
                        {
                            float3 coordinate = shadowCoord.xyz;
                            coordinate.xy += _C3ShadowSamples[sampleIndex].xy;
                            half sampleValue = SAMPLE_TEXTURE2D_SHADOW(_MainLightShadowmapTexture,
                                sampler_LinearClampCompare, coordinate);
                            visibility += sampleValue < _C3ShadowThreshold ? 0.0h : 1.0h;
                        }
                    }
                    attenuation = LerpWhiteTo(visibility / _C3ShadowSampleCount, GetMainLightShadowParams().x);
                }
                #endif
                return attenuation;
            }

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                // Packed by C3TerrainBuilder: diffuse UVs of two layers per
                // channel, alpha UVs of layers 1-3 (layer 0 is never blended),
                // texture slices with 255 for alphanull and missing layers.
                float4 diffuseUv01 : TEXCOORD0;
                float4 diffuseUv23 : TEXCOORD1;
                float4 alphaUv12 : TEXCOORD2;
                float2 alphaUv3 : TEXCOORD3;
                uint4 diffuseIndices : TEXCOORD4;
                uint4 alphaIndices : TEXCOORD5;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float4 layerUv0 : TEXCOORD2;
                float4 layerUv1 : TEXCOORD3;
                float4 layerUv2 : TEXCOORD4;
                float4 layerUv3 : TEXCOORD5;
                nointerpolation float4 diffuseIndices : TEXCOORD6;
                nointerpolation float4 alphaIndices : TEXCOORD7;
                half vertexDiffuse : TEXCOORD9;
            };

            Varyings Vertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                VertexPositionInputs positions = GetVertexPositionInputs(input.positionOS.xyz);
                // The surface covers the map; the edge world past it keeps its own heights.
                // A ghost keeps its own heights, the ground it would set.
                #if !defined(C3_TERRAIN_GHOST)
                if (_C3SurfaceReady > 0.5 && C3OnSurface(positions.positionWS.xz))
                {
                    positions.positionWS.y = C3TerrainHeight(positions.positionWS.xz);
                    positions.positionCS = TransformWorldToHClip(positions.positionWS);
                }
                #endif
                VertexNormalInputs normals = GetVertexNormalInputs(input.normalOS);
                output.positionCS = positions.positionCS;
                output.positionWS = positions.positionWS;
                output.normalWS = normals.normalWS;
                output.layerUv0 = float4(input.diffuseUv01.xy, 0, 0);
                output.layerUv1 = float4(input.diffuseUv01.zw, input.alphaUv12.xy);
                output.layerUv2 = float4(input.diffuseUv23.xy, input.alphaUv12.zw);
                output.layerUv3 = float4(input.diffuseUv23.zw, input.alphaUv3);
                output.diffuseIndices = input.diffuseIndices;
                output.alphaIndices = input.alphaIndices == 255u ? -1.0 : float4(input.alphaIndices);
                output.vertexDiffuse = saturate(dot(
                    normalize(normals.normalWS),
                    normalize(_C3LightDirection.xyz)));
                return output;
            }

            float4 LayerUv(Varyings input, uint layer)
            {
                if (layer == 0)
                {
                    return input.layerUv0;
                }

                if (layer == 1)
                {
                    return input.layerUv1;
                }

                if (layer == 2)
                {
                    return input.layerUv2;
                }

                return input.layerUv3;
            }

            float LayerIndex(float4 indices, uint layer)
            {
                if (layer == 0)
                {
                    return indices.x;
                }

                if (layer == 1)
                {
                    return indices.y;
                }

                if (layer == 2)
                {
                    return indices.z;
                }

                return indices.w;
            }

            // Diffuse fetches sit in branches, so they take gradients from outside.
            half3 SampleDiffuse(Varyings input, uint layer, float2 dx, float2 dy)
            {
                float4 uv = LayerUv(input, layer);
                return SAMPLE_TEXTURE2D_ARRAY_GRAD(
                    _DiffuseTextures,
                    sampler_DiffuseTextures,
                    uv.xy,
                    LayerIndex(input.diffuseIndices, layer),
                    dx,
                    dy).rgb;
            }

            // True for the whole 2x2 quad when any pixel of it is: a branch on
            // it keeps every quad lane active, so gradients stay valid inside
            // even where a driver sinks their computation into it.
            bool QuadAny(bool value)
            {
                // GLES 3 (and WebGL 2) has no fine derivatives to find the quad
                // with, so every pixel fetches as before.
                #if defined(SHADER_API_GLES3)
                return true;
                #else
                float any = value ? 1.0 : 0.0;
                any = max(any, abs(ddx_fine(any)));
                return max(any, abs(ddy_fine(any))) > 0.0;
                #endif
            }

            // The alpha atlas is point-sampled without mips: level 0 is the
            // texel an implicit-gradient fetch reads.
            half SampleAlpha(Varyings input, uint layer)
            {
                float4 uv = LayerUv(input, layer);
                return SAMPLE_TEXTURE2D_ARRAY_LOD(
                    _AlphaTextures,
                    sampler_AlphaTextures,
                    uv.zw,
                    LayerIndex(input.alphaIndices, layer),
                    0).r;
            }

            #if defined(C3_TERRAIN_GHOST)
            half4 Fragment(Varyings input, out float depth : SV_Depth) : SV_Target
            #else
            half4 Fragment(Varyings input) : SV_Target
            #endif
            {
                #if defined(C3_TERRAIN_GHOST)
                depth = C3GhostDepth(input.positionWS, 0.05);
                #endif
                // Every terrain cell has a base diffuse tile. Alpha textures describe
                // overlays, so the base starts opaque and each overlay is composited
                // over it in the original's layer order. A negative alpha index marks
                // an original alphanull tile: it covers nothing, so a cell whose base is
                // one is a hole that only neighbouring overlays fill.
                // Minimap and preview captures are complete overviews, so they keep
                // the tile's own diffuse where the world shows the object beneath.
                #if defined(C3_MINIMAP_PASS)
                bool opaqueBase = true;
                #else
                bool opaqueBase = LayerIndex(input.alphaIndices, 0) >= 0;
                #endif
                uint maximumLayerCount = C3UsesShaderModel3() ? 4 : 2;
                float2 dx[4];
                float2 dy[4];
                half alpha[4];
                [unroll]
                for (uint layer = 0; layer < 4; layer++)
                {
                    dx[layer] = ddx(LayerUv(input, layer).xy);
                    dy[layer] = ddy(LayerUv(input, layer).xy);
                    // A skipped overlay (alphanull, missing, beyond the shader
                    // model's layers) composites like a transparent one.
                    alpha[layer] = 0.0h;
                    [branch]
                    if (layer > 0 && layer < maximumLayerCount && LayerIndex(input.alphaIndices, layer) >= 0)
                    {
                        alpha[layer] = SampleAlpha(input, layer);
                    }
                }

                // A diffuse tile shows only where its overlay has alpha and no
                // later overlay is opaque; elsewhere its weight is exactly zero,
                // so skipping the fetch leaves the composite unchanged.
                half3 source[4];
                bool covered = false;
                [unroll]
                for (int top = 3; top > 0; top--)
                {
                    source[top] = half3(0, 0, 0);
                    bool shown = alpha[top] > 0.0h && !covered;
                    [branch]
                    if (QuadAny(shown))
                    {
                        half3 fetched = SampleDiffuse(input, top, dx[top], dy[top]);
                        source[top] = shown ? fetched : half3(0, 0, 0);
                    }
                    covered = covered || alpha[top] >= 1.0h;
                }

                half3 color = half3(0, 0, 0);
                bool baseShown = opaqueBase && !covered;
                [branch]
                if (QuadAny(baseShown))
                {
                    half3 fetched = SampleDiffuse(input, 0, dx[0], dy[0]);
                    color = baseShown ? fetched : half3(0, 0, 0);
                }
                half coverage = opaqueBase ? 1.0 : 0.0;
                [unroll]
                for (uint blended = 1; blended < 4; blended++)
                {
                    color = color * (1.0 - alpha[blended]) + source[blended] * alpha[blended];
                    coverage = coverage * (1.0 - alpha[blended]) + alpha[blended];
                }

                clip(coverage - 0.5);
                color /= max(coverage, 0.001);

                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord);
                half shadowAttenuation = TerrainShadow(shadowCoord, mainLight.shadowAttenuation);
                half diffuse = input.vertexDiffuse;
                half3 ambient = _C3TerrainAmbient.rgb *
                    (_C3LightModelAmbient.rgb + _C3LightAmbient.rgb);
                half3 direct = _C3TerrainDiffuse.rgb * _C3LightDiffuse.rgb * diffuse;
                half2 stages = saturate(_C3LightingStages.xy);
                half3 albedo = color;
                half3 lighting = clamp(
                    C3AmbientStageTerm(ambient) * stages.x +
                        direct * stages.y,
                    0.0h,
                    1.0h);
                color *= lerp(
                    half3(1.0h, 1.0h, 1.0h),
                    lighting,
                    saturate(stages.x + stages.y));
                color *= lerp(
                    half3(1.0h, 1.0h, 1.0h),
                    C3ShadowTint(shadowAttenuation),
                    saturate(_C3LightingStages.w));
                #if !defined(C3_MINIMAP_PASS)
                color += albedo * C3ShotLight(input.positionWS, normalize(input.normalWS));
                color = C3RainOnGround(color, input.positionWS.xz);
                color = C3ApplyRangeZones(color, input.positionWS.xz);
                color = C3ApplyEditorOverlay(color, input.positionWS.xz);
                color = C3ApplyDebugGround(color, input.positionWS.xz);
                color = lerp(color, C3EdgeMistColor(), C3EdgeMistAmount(input.positionWS));
                #endif
                #if defined(C3_TERRAIN_GHOST)
                return half4(color, _C3GhostAlpha * SAMPLE_TEXTURE2D(_C3GhostMask, sampler_C3GhostMask,
                    (input.positionWS.xz - _C3GhostRect.xy) / _C3GhostRect.zw).a);
                #endif
                return half4(color, 1.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Back

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ShadowVertex
            #pragma fragment ShadowFragment
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            struct ShadowAttributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct ShadowVaryings
            {
                float4 positionCS : SV_POSITION;
            };

            ShadowVaryings ShadowVertex(ShadowAttributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                ShadowVaryings output;
                float3 positionWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normalWS = TransformObjectToWorldNormal(input.normalOS);
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDirectionWS = normalize(_LightPosition - positionWS);
                #else
                    float3 lightDirectionWS = _LightDirection;
                #endif
                output.positionCS = TransformWorldToHClip(
                    ApplyShadowBias(positionWS, normalWS, lightDirectionWS));
                output.positionCS = ApplyShadowClamping(output.positionCS);
                return output;
            }

            half4 ShadowFragment(ShadowVaryings input) : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }
        Pass
        {
            Name "MarkerTerrainDepth"
            Tags { "LightMode" = "C3MarkerTerrainDepth" }
            ZWrite On
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MarkerDepthVertex
            #pragma fragment MarkerDepthFragment
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"
            struct MarkerDepthAttributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            float4 MarkerDepthVertex(MarkerDepthAttributes input) : SV_POSITION
            {
                UNITY_SETUP_INSTANCE_ID(input);
                float3 world = TransformObjectToWorld(input.positionOS.xyz);
                if (_C3SurfaceReady > 0.5 && C3OnSurface(world.xz)) world.y = C3TerrainHeight(world.xz);
                return TransformWorldToHClip(world);
            }
            half4 MarkerDepthFragment() : SV_Target { return 0; }
            ENDHLSL
        }

    }
}
