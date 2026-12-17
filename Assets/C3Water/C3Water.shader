// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "C3/Water"
{
    Properties
    {
        _DiffuseMap("Diffuse waves", 2D) = "gray" {}
        _WaveMap("Wave noise", 2D) = "gray" {}
        _HeightMap("Terrain heights", 2D) = "black" {}
        [HideInInspector] _HeightRange("Height range", Vector) = (0, 1, 0, 0)
        [HideInInspector] _MapSize("Map size", Vector) = (1, 1, 0, 0)
        [HideInInspector] _DepthParams("Depth parameters", Vector) = (0.5, 1, 1, 1)
        [HideInInspector] _WaterParams("Water parameters", Vector) = (0.1, 0.01, 1, 1)
        [HideInInspector] _WaveParams("Wave parameters", Vector) = (0.2, 3, -1.5, 0)
        [HideInInspector] _HeightUvTransform("Height UV transform", Vector) = (1, 1, 0, 0)
        [HideInInspector] _C3GhostAlpha("Ghost alpha", Float) = 0.5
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
            Name "Water"
            Tags { "LightMode" = "UniversalForward" }

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Back

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment
            #pragma multi_compile _ DOTS_INSTANCING_ON
            #pragma multi_compile _ C3_MINIMAP_PASS
            #pragma multi_compile_local _ C3_WATER_GHOST
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #define _SURFACE_TYPE_TRANSPARENT 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Assets/C3Rendering/C3Lighting.hlsl"
            #include "Assets/C3Presentation/C3RangeZones.hlsl"
            #include "Assets/C3EdgeWorld/C3EdgeMist.hlsl"
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"
            #include "Assets/C3Presentation/C3PrecipitationSurface.hlsl"

            TEXTURE2D(_DiffuseMap);
            SAMPLER(sampler_DiffuseMap);
            TEXTURE2D(_WaveMap);
            SAMPLER(sampler_WaveMap);
            TEXTURE2D(_HeightMap);
            SAMPLER(sampler_HeightMap);
            TEXTURE2D(_C3WaterReflectionTexture);
            SAMPLER(sampler_C3WaterReflectionTexture);

            float4x4 _C3WaterReflectionMatrix;
            // The wakes' foam around the view (C3WakeFoam): its world
            // rectangle (x, y its corner, z one over its span) and whether
            // it holds anything, so with wakes off the water is untouched.
            TEXTURE2D(_C3WakeFoam);
            SAMPLER(sampler_C3WakeFoam);
            float4 _C3WakeFoamRect;
            float _C3WakeFoamOn;

            CBUFFER_START(UnityPerMaterial)
                float4 _HeightRange;
                float4 _MapSize;
                float4 _DepthParams;
                float4 _WaterParams;
                float4 _WaveParams;
                float _C3GhostAlpha;
                // Height UVs onto _HeightMap: the edge world's water samples
                // a texture wider than the map (C3EdgeWorldBuilder).
                float4 _HeightUvTransform;
            CBUFFER_END

            // The Windows install's water program; the Linux install ships
            // another with brighter tuning, and we follow Windows.
            static const float3 NativeWaterColor = float3(0.1, 0.24, 0.24);
            static const float3 NativeDeepWaterColor = float3(0.0, 0.025, 0.05);
            static const float3 NativeSpecularColor = float3(0.4, 0.4, 0.4);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 uv : TEXCOORD0;
                #if defined(C3_WATER_GHOST)
                // A ghost's (C3PatternTerrainGhost): x, the ground it would set.
                float2 ghost : TEXCOORD1;
                #endif
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float2 uv : TEXCOORD1;
                float4 reflectionPosition : TEXCOORD3;
                #if defined(C3_MINIMAP_PASS)
                float waveLap : TEXCOORD5;
                #endif
                #if defined(C3_WATER_GHOST)
                float2 ghost : TEXCOORD4;
                #endif
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float WaterTime()
            {
                return _Time.y * _WaterParams.z;
            }

            float2 TransformNoise(float2 value)
            {
                return float2(
                    0.72 * value.x - 1.60 * value.y,
                    1.60 * value.x + 0.72 * value.y);
            }

            float Noise(float2 value)
            {
                return SAMPLE_TEXTURE2D(
                    _WaveMap,
                    sampler_WaveMap,
                    value * (1.0 / 256.0)).r;
            }

            float TerrainHeight(float2 uv)
            {
                float sampled = SAMPLE_TEXTURE2D(
                    _HeightMap,
                    sampler_HeightMap,
                    saturate(uv * _HeightUvTransform.xy + _HeightUvTransform.zw)).r;
                return lerp(_HeightRange.x, _HeightRange.y, sampled);
            }

            float3 TerrainMap(float2 uv)
            {
                return float3(0.175, 0.1375, 0.1) + SAMPLE_TEXTURE2D(
                    _WaveMap,
                    sampler_WaveMap,
                    uv * 8.0).rgb * 0.25;
            }

            float3 NativeLightPosition()
            {
                // The original hands the shader its light as the fixed-function
                // light stores it: turned into eye space by the view the light
                // was set under. So the sun the water sees turns with the camera.
                float3 eye = mul((float3x3)UNITY_MATRIX_V, _C3LightVector.xyz);
                return float3(eye.x * 0.25, eye.z * 0.5, eye.y);
            }

            float3 NativeLightRay(float2 uv, float height)
            {
                return normalize(
                    NativeLightPosition() - float3(uv - 0.5, height));
            }

            float NativeShadow(float3 positionWS)
            {
                #if defined(MAIN_LIGHT_CALCULATE_SHADOWS)
                    float4 shadowCoord = TransformWorldToShadowCoord(positionWS);
                    if (BEYOND_SHADOW_FAR(shadowCoord))
                    {
                        return 1.0;
                    }

                    float2 texel = _MainLightShadowmapSize.xy;
                    float center = SAMPLE_TEXTURE2D_SHADOW(
                        _MainLightShadowmapTexture,
                        sampler_LinearClampCompare,
                        shadowCoord.xyz);
                    float positive = SAMPLE_TEXTURE2D_SHADOW(
                        _MainLightShadowmapTexture,
                        sampler_LinearClampCompare,
                        shadowCoord.xyz + float3(texel, 0.0));
                    float negative = SAMPLE_TEXTURE2D_SHADOW(
                        _MainLightShadowmapTexture,
                        sampler_LinearClampCompare,
                        shadowCoord.xyz - float3(texel, 0.0));
                    float visibility = (
                        step(0.999, center) +
                        step(0.999, positive) +
                        step(0.999, negative)) / 3.0;
                    visibility = lerp(
                        visibility,
                        1.0,
                        GetMainLightShadowFade(positionWS));
                    return LerpWhiteTo(
                        visibility,
                        _MainLightShadowParams.x);
                #else
                    return 1.0;
                #endif
            }

            float3 CalculateTerrain(float2 uv, float height)
            {
                float3 color = TerrainMap(uv);
                float h1 = TerrainHeight(uv - float2(0.0, 0.01));
                float h2 = TerrainHeight(uv + float2(0.0, 0.01));
                float h3 = TerrainHeight(uv - float2(0.01, 0.0));
                float h4 = TerrainHeight(uv + float2(0.01, 0.0));
                float3 normal = normalize(float3(h3 - h4, h1 - h2, 1.0));
                float gradient = dot(normal, NativeLightRay(uv, height));
                color *= gradient + pow(max(gradient, 0.0), 8.0);
                return color;
            }

            float WaterMap(float2 inputValue, float waveHeight)
            {
                float waterTime = WaterTime();
                float2 value = inputValue;
                float2 largeValue = value * 2.0;
                float2 shift1 = 0.001 * float2(waterTime * 320.0, waterTime * 240.0);
                float2 shift2 = 0.001 * float2(waterTime * 380.0, -waterTime * 260.0);

                float largeWave = 0.0;
                // Each water field is horizontal, so this branch is uniform per primitive.
                UNITY_BRANCH
                if (waveHeight > 0.0)
                {
                    float noiseValue = 0.6000 * Noise(value);
                    noiseValue += 0.2500 * Noise(TransformNoise(value));
                    noiseValue += 0.1666 * Noise(TransformNoise(TransformNoise(value)));
                    largeWave = sin(
                        largeValue.x * 0.622 +
                        largeValue.y * 0.622 +
                        shift2.x * 4.269) * 0.5 * noiseValue * waveHeight * waveHeight;
                }


                value *= 0.5;
                float smallWave = 0.0;
                float amplitude = 1.0;
                float speed = 0.5;
                int smallWaveCount = C3UsesShaderModel3() ? 9 : 4;
                [unroll]
                for (int index = 0; index < 9; index++)
                {
                    if (index >= smallWaveCount)
                    {
                        break;
                    }

                    value = TransformNoise(value) * 0.947;
                    smallWave -= amplitude * abs(
                        sin((Noise(value + shift1 * speed) - 0.5) * 2.0));
                    amplitude *= 0.59;
                    speed *= -1.329;
                }

                return largeWave + smallWave * 0.5;
            }

            float Nautic(float2 inputValue)
            {
                float2 value = inputValue * 18.0;
                float result = 0.0;
                float amplitude = 1.0;
                float speed = 0.5;
                int iterationCount = C3UsesShaderModel3() ? 3 : 1;
                [unroll]
                for (int index = 0; index < 3; index++)
                {
                    if (index >= iterationCount)
                    {
                        break;
                    }

                    value = TransformNoise(value) * 1.2;
                    result += amplitude * abs(
                        smoothstep(0.0, 1.0, Noise(value + WaterTime() * speed)) - 0.5);
                    amplitude *= 0.5;
                    speed *= -1.227;
                }

                return pow(saturate(1.0 - result), 5.0);
            }

            float Particles(float2 inputValue)
            {
                float2 value = inputValue * 200.0;
                float result = 0.0;
                float amplitude = 1.0;
                float speed = 1.5;
                int iterationCount = C3UsesShaderModel3() ? 3 : 1;
                [unroll]
                for (int index = 0; index < 3; index++)
                {
                    if (index >= iterationCount)
                    {
                        break;
                    }

                    value = TransformNoise(value) * 1.2;
                    result += amplitude * Noise(value + WaterTime() * speed);
                    amplitude *= 0.5;
                    speed *= -1.227;
                }

                return pow(max(result * 0.35, 0.0), 7.0) * 30.0;
            }

            // Smooth value noise spread evenly between 0 and 1. The wave
            // texture comes from the install with whatever spread it has,
            // so how much it thins the foam would depend on the install.
            float FoamHash(float2 cell)
            {
                return frac(sin(dot(cell, float2(127.1, 311.7))) * 43758.5453);
            }

            float FoamNoise(float2 position)
            {
                float2 cell = floor(position);
                float2 blend = frac(position);
                blend = blend * blend * (3.0 - 2.0 * blend);
                return lerp(
                    lerp(FoamHash(cell), FoamHash(cell + float2(1.0, 0.0)), blend.x),
                    lerp(FoamHash(cell + float2(0.0, 1.0)), FoamHash(cell + 1.0), blend.x),
                    blend.y);
            }

            // How much of the surface the wakes' foam covers here. The
            // buffer already holds the trail's shape, streaks and all: fine
            // grain only breaks it up, a third of a metre and finer, so it
            // never shows as patches. The arms'
            // crests and the churn around the foam only lighten the water.
            float2 WakeFoam(float2 positionXZ)
            {
                float2 uv = (positionXZ - _C3WakeFoamRect.xy) * _C3WakeFoamRect.z;
                if (_C3WakeFoamOn < 0.5 || any(uv < 0.0) || any(uv > 1.0))
                {
                    return 0.0;
                }

                float2 churn = saturate(SAMPLE_TEXTURE2D_LOD(_C3WakeFoam, sampler_C3WakeFoam, uv, 0).rg);
                float drift = WaterTime() * 0.4;
                // Three octaves, each turned against the last, so no cell
                // grid shows through.
                float2 turned = TransformNoise(positionXZ);
                float grain = 0.45 * FoamNoise(positionXZ * 2.5 + float2(drift, -drift * 0.7)) +
                    0.35 * FoamNoise(turned * 2.6 - drift) +
                    0.2 * FoamNoise(TransformNoise(turned) * 3.1 + drift);
                // The grain only thins the foam, never cuts it: a little
                // where the churn is dense, more as it thins toward the
                // trail's tail, so the trail breaks up gradually there and
                // nowhere turns into islands.
                float breakup = saturate(1.0 - churn.r * 2.0);
                float foam = churn.r * lerp(0.85 + 0.15 * grain, saturate(grain * 1.6 - 0.3), breakup);
                // The arms are faint broken foam: thinned by the grain like
                // the trail's tail.
                foam = max(foam, churn.g * 0.35 * saturate(grain * 1.6 - 0.3));
                return float2(foam, churn.g * 0.5 + churn.r * 0.25);
            }

            Varyings Vertex(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                VertexPositionInputs positions = GetVertexPositionInputs(input.positionOS.xyz);
                output.positionCS = positions.positionCS;
                output.positionWS = positions.positionWS;
                output.uv = input.uv.xy;
                #if defined(C3_MINIMAP_PASS)
                output.waveLap = input.uv.z;
                #endif
                #if defined(C3_WATER_GHOST)
                output.ghost = input.ghost;
                #endif
                output.reflectionPosition = mul(
                    _C3WaterReflectionMatrix,
                    float4(positions.positionWS, 1.0));
                return output;
            }

            #if defined(C3_WATER_GHOST)
            half4 Fragment(Varyings input, out float ghostDepth : SV_Depth) : SV_Target
            #else
            half4 Fragment(Varyings input) : SV_Target
            #endif
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                #if defined(C3_MINIMAP_PASS)
                // Map captures show the flooded footprint.
                clip(0.5 - input.waveLap);
                #endif
                float2 heightUv = input.uv;
                float terrainHeight = TerrainHeight(heightUv);
                float baseWaterLevel = input.positionWS.y;
                // A ghost's water (C3PatternTerrainGhost) lies over ground not
                // yet dug, which the height map does not hold: it takes the
                // ground the template would set, and it draws over the real
                // ground only (C3GhostDepth).
                #if defined(C3_WATER_GHOST)
                terrainHeight = input.ghost.x;
                ghostDepth = C3GhostDepth(input.positionWS, 0.06);
                #endif
                float waveHeight = saturate(baseWaterLevel * _WaveParams.y + _WaveParams.z);
                float level = baseWaterLevel + _WaveParams.x * WaterMap(
                    heightUv * 15.0 + float2(WaterTime() * 0.1, 0.0),
                    waveHeight);

                if (_WaterParams.w > 0.5)
                {
                    clip(level - terrainHeight);
                }

                float2 wavePosition = heightUv * 15.0 / _WaterParams.x *
                    (_MapSize.x / 128.0) + WaterTime() * 0.01;
                float2 difference = float2(0.0, 0.01);
                float h1 = WaterMap(wavePosition - difference, waveHeight);
                float h2 = WaterMap(wavePosition + difference, waveHeight);
                float h3 = WaterMap(wavePosition - difference.yx, waveHeight);
                float h4 = WaterMap(wavePosition + difference.yx, waveHeight);
                float3 waterNormal = normalize(float3(h3 - h4, h1 - h2, 0.15));
                float3 ripples = float3(0.0, 0.0, 0.0);
                #if !defined(C3_MINIMAP_PASS)
                ripples = C3RainRipples(input.positionWS.xz);
                waterNormal = normalize(waterNormal + float3(ripples.xy * 0.25, 0.0));
                #endif
                float depth = max(level - terrainHeight, 0.0);
                float2 waveJitter = waterNormal.xy * _WaterParams.y * depth;

                float coastFade = saturate(depth / max(_DepthParams.x, 0.0001));
                float deepFade = saturate(depth / max(_DepthParams.y, 0.0001));
                float shadowVisibility = lerp(
                    1.0,
                    NativeShadow(input.positionWS),
                    saturate(_C3LightingStages.w));
                float waterShade = shadowVisibility + _C3ShadowColor.r * 0.7 *
                    (1.0 - shadowVisibility);
                float2 surfaceUv = heightUv + waveJitter;
                float3 terrainColor = CalculateTerrain(surfaceUv, terrainHeight);
                terrainColor *= lerp(0.25, 1.0, waterShade);
                float intensity = dot(terrainColor, float3(0.2126, 0.7152, 0.0722));
                float3 waterColor = lerp(
                    NativeWaterColor * intensity,
                    NativeDeepWaterColor,
                    smoothstep(0.0, 1.0, deepFade));

                #if defined(C3_MINIMAP_PASS)
                    return half4(
                        max(lerp(terrainColor, waterColor, coastFade), 0.0),
                        deepFade);
                #endif

                float3 reflectionPosition = input.reflectionPosition.xyw;
                reflectionPosition.xy -= waveJitter * reflectionPosition.z;
                float2 reflectionUv = reflectionPosition.xy /
                    max(abs(reflectionPosition.z), 0.0001);
                // The original's squared weighting clips light sails to hard
                // white cutouts once the water gain below applies:
                // blur the mirror a little and roll its brightness off.
                const float2 blur = float2(0.003, -0.003);
                float3 reflectionColor = 0.25 * (
                    SAMPLE_TEXTURE2D(_C3WaterReflectionTexture, sampler_C3WaterReflectionTexture, reflectionUv + blur.xx).rgb +
                    SAMPLE_TEXTURE2D(_C3WaterReflectionTexture, sampler_C3WaterReflectionTexture, reflectionUv + blur.xy).rgb +
                    SAMPLE_TEXTURE2D(_C3WaterReflectionTexture, sampler_C3WaterReflectionTexture, reflectionUv + blur.yx).rgb +
                    SAMPLE_TEXTURE2D(_C3WaterReflectionTexture, sampler_C3WaterReflectionTexture, reflectionUv + blur.yy).rgb);
                reflectionColor *= dot(reflectionColor, 1.0) * _DepthParams.w;
                reflectionColor /= 1.0 + 8.0 * reflectionColor;
                waterColor += reflectionColor;

                float3 lightRay = NativeLightRay(surfaceUv, baseWaterLevel);
                float gradient = dot(waterNormal, lightRay);
                float litGradient = max(gradient, 0.0);
                float softSpecular = pow(litGradient, 170.0);
                float glossySpecular = pow(litGradient, 120.0);
                float diffuseCorona = smoothstep(
                    0.0,
                    1.0,
                    pow(max(dot(float3(0.0, 0.0, 1.0), lightRay), 0.0), 5.0));
                waterColor *= 2.2 + waterShade;
                waterColor += (0.2 + 0.8 * waterShade) *
                    ((gradient - 1.0) * 0.5 + softSpecular) * 0.25;
                waterColor /= 1.0 + diffuseCorona * 1.25;
                waterColor += waterShade * glossySpecular * NativeSpecularColor;
                waterColor += (0.3 + 0.7 * waterShade) * ripples.z * 0.12;
                waterColor += waterShade * coastFade * (1.0 - deepFade) *
                    (float3(0.5, 0.6, 0.7) * Nautic(surfaceUv) +
                     Particles(surfaceUv));

                #if !defined(C3_WATER_GHOST)
                float2 wake = WakeFoam(input.positionWS.xz);
                UNITY_BRANCH
                if (wake.x + wake.y > 0.0)
                {
                    float3 sun = normalize(_C3LightVector.xyz);
                    half3 stages = saturate(_C3LightingStages.xyz);
                    half3 ambient = C3AmbientStageTerm(_C3LightModelAmbient.rgb + _C3LightAmbient.rgb) * stages.x;
                    half3 direct = _C3LightDiffuse.rgb * saturate(sun.y) * stages.y * waterShade;
                    half3 light = min(ambient + direct, 1.15h);
                    // Churned water reads lighter than the water around it
                    // whatever the light, never darker.
                    waterColor *= 1.0 + saturate(wake.y) * 0.35;
                    // Translucent: even the densest foam lets the water show.
                    waterColor = lerp(waterColor, half3(0.82h, 0.88h, 0.9h) * light, saturate(wake.x) * 0.55);
                }
                #endif

                float3 color = max(
                    lerp(terrainColor, waterColor, coastFade),
                    0.0);
                // The palette lights no water: the night and the overcast
                // dim it as they dim the ground.
                color *= C3SkyLightGain();
                // Ships' ranges; the ground below carries them in shallows.
                color = C3ApplyRangeZones(color, input.positionWS.xz);
                float alpha = deepFade;
                #if defined(C3_WATER_GHOST)
                // Under the ghost lies the ground not yet dug, not its bed:
                // the water takes the look it has over its bed (the bed's
                // colour as it shades it), and only then shows see-through,
                // fading at its shore.
                color = lerp(terrainColor, color, alpha);
                alpha = _C3GhostAlpha * coastFade;
                #endif
                half mist = C3EdgeMistAmount(input.positionWS);
                return half4(lerp(color, C3EdgeMistColor(), mist), lerp(alpha, 1.0, mist));
            }
            ENDHLSL
        }
    }
}
