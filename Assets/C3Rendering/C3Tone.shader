// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "Hidden/C3/Tone"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Cull Off
        ZWrite Off
        ZTest Always

        HLSLINCLUDE
        // The fog reads a structured buffer.
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

        TEXTURE2D_X(_C3BlurTexture);
        TEXTURE2D_X(_C3HdrTexture);
        TEXTURE2D_X_FLOAT(_C3DepthTexture);
        TEXTURE2D_X_FLOAT(_C3OcclusionTexture);
        // NativeSsaoDepth at the half-resolution occlusion's pixels.
        TEXTURE2D_X_FLOAT(_C3SsaoDepthTexture);

        float _C3BlurOffset;
        float4 _C3HdrFilterColor;
        float4 _C3HdrFilterRange;
        float4 _C3Tone;
        float4 _C3ToneColor;
        float4 _C3Contrast;
        float4 _C3AverageLuminance;
        float4 _C3Vignette;
        float _C3FxaaEnabled;
        // 0 when the camera's target is a frame that keeps the original's
        // gamma values for the interface to blend on (C3ScreenFrame).
        float _C3ToneEncode;
        float4 _C3Ssao;
        float4 _C3SsaoDepth;
        float3 _C3SsaoColor;
        float4 _C3OcclusionSize;
        // A lightning strike's glare: its colour and how far it covers (C3Lightning).
        float4 _C3ScreenFlash;

        float3 ToneOutput(float3 color)
        {
            return _C3ToneEncode > 0.5 ? SRGBToLinear(color) : color;
        }

        // C3_FOG draws the fog of war; C3_FOG_EDGE, when the map is revealed,
        // only the fog forced past the map edge, with no cells to read.
        #if defined(C3_FOG) || defined(C3_FOG_EDGE)
        float4x4 _C3FogInverseViewProjection;
        // xy: world XZ of the grid's corner; zw: columns and rows of its
        // one-unit cells.
        float4 _C3FogGrid;
        // Cells the grid reaches past the map on each side.
        float _C3FogMargin;
        // The fog clouds (C3FogClouds): the original's cloud sprites and
        // their accumulated drift in world XZ.
        TEXTURE2D(_C3FogCloudSoft);
        TEXTURE2D(_C3FogCloudVolume);
        float4 _C3FogCloudOffset;

        void FogRay(float2 uv, out float3 nearPoint, out float3 ray)
        {
            nearPoint = ComputeWorldSpacePosition(uv, UNITY_NEAR_CLIP_VALUE, _C3FogInverseViewProjection);
        #if UNITY_REVERSED_Z
            float3 farPoint = ComputeWorldSpacePosition(uv, 0.0, _C3FogInverseViewProjection);
        #else
            float3 farPoint = ComputeWorldSpacePosition(uv, 1.0, _C3FogInverseViewProjection);
        #endif
            ray = farPoint - nearPoint;
        }

        // Past the map edge the fog is forced, whatever the sight: a gradient
        // from the edge into full fog FogEdgeCells out, rounded around the
        // corners (distance to the map's rectangle).
        static const float FogEdgeCells = 72.0;
        float FogPastEdge(float2 grid)
        {
            float past = length(max(max(_C3FogMargin - grid, grid - (_C3FogGrid.zw - _C3FogMargin)), 0.0));
            return smoothstep(0.0, FogEdgeCells, past);
        }

        #if defined(C3_FOG)
        // Per original fog cell (C3ClientFogSystem): x, when its fade started; y,
        // the alpha it fades from plus 2 when it fades to fog.
        StructuredBuffer<float2> _C3FogCells;
        // When the viewed player last switched: cells re-targeted then
        // cross-fade faster (C3ClientFogSystem.SwitchSeconds).
        float _C3FogSwitch;
        float _C3FogSeconds;

        // A cell's overlay alpha now (C3ClientFogSystem.CellAlpha); fog past
        // the grid, which reaches past the map by the farthest sight.
        float FogCellAlpha(int2 cell)
        {
            if (any(cell < 0) || any(cell >= int2(_C3FogGrid.zw))) return 1.0;
            float2 state = _C3FogCells[cell.y * int(_C3FogGrid.z) + cell.x];
            float target = state.y >= 1.5 ? 1.0 : 0.0;
            float from = state.y - 2.0 * target;
            float t = saturate((_C3FogSeconds - state.x) * (state.x == _C3FogSwitch ? 1.0 / 0.3 : 1.0));
            return clamp(lerp(from, target, t), min(from, target), max(from, target));
        }

        // The cells' alpha at a grid point, bilinear between cell centres.
        float FogCellsBilinear(float2 grid)
        {
            float2 tap = grid - 0.5;
            int2 cell = int2(floor(tap));
            float2 blend = tap - cell;
            return lerp(
                lerp(FogCellAlpha(cell), FogCellAlpha(cell + int2(1, 0)), blend.x),
                lerp(FogCellAlpha(cell + int2(0, 1)), FogCellAlpha(cell + 1), blend.x),
                blend.y);
        }
        #endif

        // The original's black overlay (C3ClientFogSystem.OverlayAlpha): a
        // flat mesh at world height 0, drawn without a depth test, so a pixel
        // is fogged by the cell its view ray crosses height 0 in, whatever it
        // shows (terrain, a unit, a balloon in the air). Then the nine
        // vertices of that cell (centre, edge midpoints, corners) and the
        // triangle of the eight-triangle fan the point falls in. The original
        // draws no overlay outside the grid; past the map the edge world
        // (C3EdgeWorld) shows what sight reaches past it.
        float FogAlpha(float2 uv)
        {
            float3 nearPoint;
            float3 ray;
            FogRay(uv, nearPoint, ray);
            float along = abs(ray.y) > 1e-6 ? -nearPoint.y / ray.y : -1.0;
            if (along < 0.0 || along > 1.0) return 0.0;
            float2 grid = (nearPoint + along * ray).xz - _C3FogGrid.xy;
        #if defined(C3_FOG_EDGE)
            return FogPastEdge(grid);
        #else
            int2 cell = int2(floor(grid));
            float2 offset = grid - cell - 0.5;
            int2 side = int2(offset.x >= 0.0 ? 1 : -1, offset.y >= 0.0 ? 1 : -1);
            float centre = FogCellAlpha(cell);
            float alongX = FogCellAlpha(cell + int2(side.x, 0));
            float alongZ = FogCellAlpha(cell + int2(0, side.y));
            float diagonal = FogCellAlpha(cell + side);
            float edgeX = 0.5 * (centre + alongX);
            float edgeZ = 0.5 * (centre + alongZ);
            float corner = 0.25 * (centre + alongX + alongZ + diagonal);
            float2 distance = abs(offset);
            float alpha = distance.x >= distance.y
                ? centre * (1.0 - 2.0 * distance.x) + edgeX * 2.0 * (distance.x - distance.y) + corner * 2.0 * distance.y
                : centre * (1.0 - 2.0 * distance.y) + edgeZ * 2.0 * (distance.y - distance.x) + corner * 2.0 * distance.x;

            return max(alpha, FogPastEdge(grid));
        #endif
        }

        // A cloud layer's coordinates where the view ray crosses its height,
        // turned and scaled so the layers' tiles never line up.
        float2 FogCloudUv(float3 nearPoint, float3 ray, float height, float drift, float angle, float size)
        {
            float2 position = (nearPoint + ray * ((height - nearPoint.y) / ray.y)).xz +
                _C3FogCloudOffset.xy * drift;
            float s, c;
            sincos(angle, s, c);
            return float2(c * position.x - s * position.y, s * position.x + c * position.y) / size;
        }

        static const float FogCloudBlurRadius = 6.0;

        // The fog as clouds: colour and cover. Three layers of the original's
        // sprites drift at their own speeds, so the shapes change as they
        // pass. Cover is the fog blurred over a few cells, ramping from
        // nothing at the edge of sight to full a few metres into unseen
        // ground, so the edge follows the vision circle instead of its cells
        // and seen ground stays clear; thin cloud gives way first, so edges
        // and reveals dissolve along the cloud shapes. Seen ground skips the
        // clouds, and deep fog skips most of the blur.
        float4 FogClouds(float2 uv, float fog)
        {
            float3 nearPoint;
            float3 ray;
            FogRay(uv, nearPoint, ray);
            // Gradients before any branch: the layers' mips need the
            // neighbouring pixels' coordinates.
            float2 highUv = FogCloudUv(nearPoint, ray, 12.0, 1.0, 0.6, 70.0);
            float2 middleUv = FogCloudUv(nearPoint, ray, 8.0, 1.35, 2.1, 110.0);
            float2 lowUv = FogCloudUv(nearPoint, ray, 4.0, 0.7, 4.0, 43.0);
            float4 highGradient = float4(ddx(highUv), ddy(highUv));
            float4 middleGradient = float4(ddx(middleUv), ddy(middleUv));
            float4 lowGradient = float4(ddx(lowUv), ddy(lowUv));

            if (fog <= 0.0) return float4(0.0, 0.0, 0.0, 0.0);
            float along = abs(ray.y) > 1e-6 ? -nearPoint.y / ray.y : -1.0;
            if (along < 0.0 || along > 1.0) return float4(0.0, 0.0, 0.0, fog);
            float2 grid = (nearPoint + along * ray).xz - _C3FogGrid.xy;

        #if defined(C3_FOG_EDGE)
            float blurred = 0.0;
        #else
            // Deep fog: no sight reaches the blur's taps when the cells on a
            // ring just past them are all fogged (every sight disk is far wider
            // than the ring's gaps).
            float far = 0.0;
            UNITY_BRANCH
            if (fog >= 1.0)
            {
                UNITY_UNROLL
                for (int index = 0; index < 8; index++)
                {
                    float s, c;
                    sincos(index * (PI / 4.0), s, c);
                    far += FogCellAlpha(int2(floor(grid + 7.5 * float2(c, s))));
                }
            }
            // Twelve bilinear taps on two rings: sparse, but each tap's blend
            // keeps the sum free of cell steps. C3ClientFogSystem.CloudBlurRadius
            // holds the same radius to know when the clouds cover a place.
            float blurred = 1.0;
            UNITY_BRANCH
            if (far < 8.0)
            {
                float around = fog;
                UNITY_UNROLL
                for (int index = 0; index < 4; index++)
                {
                    float s, c;
                    sincos(PI / 4.0 + index * (PI / 2.0), s, c);
                    around += FogCellsBilinear(grid + 0.5 * FogCloudBlurRadius * float2(c, s));
                }
                UNITY_UNROLL
                for (int index = 0; index < 8; index++)
                {
                    float s, c;
                    sincos(PI / 8.0 + index * (PI / 4.0), s, c);
                    around += FogCellsBilinear(grid + FogCloudBlurRadius * float2(c, s));
                }
                blurred = around / 13.0;
            }
        #endif

            float4 high = SAMPLE_TEXTURE2D_GRAD(_C3FogCloudSoft, sampler_LinearRepeat,
                highUv, highGradient.xy, highGradient.zw);
            float4 low = SAMPLE_TEXTURE2D_GRAD(_C3FogCloudSoft, sampler_LinearRepeat,
                lowUv, lowGradient.xy, lowGradient.zw);
            float4 middle = SAMPLE_TEXTURE2D_GRAD(_C3FogCloudVolume, sampler_LinearRepeat,
                middleUv, middleGradient.xy, middleGradient.zw);
            float density = saturate(0.5 * high.a + 0.45 * middle.a + 0.35 * low.a);
            // Where every layer is empty, a mid grey rather than a ratio of
            // nothing, which would cut hard-edged holes.
            float shade = (high.r * high.a + middle.r * middle.a + low.r * low.a + 0.2) /
                (high.a + middle.a + low.a + 0.25);
            float3 colour = lerp(float3(0.6, 0.64, 0.72), 1.0,
                pow(saturate(0.3 + 0.55 * density + 0.35 * shade), 1.5));
            // The blur is a half at the edge of sight, so cover starts there
            // and never reaches over seen ground; thin cloud starts later.
            float cover = smoothstep(0.6 - 0.1 * density, 0.98, blurred);
            return float4(colour, max(cover, FogPastEdge(grid)));
        }
        #endif

        float4 SampleSource(float2 uv)
        {
            return SAMPLE_TEXTURE2D_X_LOD(
                _BlitTexture,
                sampler_LinearClamp,
                saturate(uv),
                0);
        }

        float3 ContrastSaturationBrightness(float3 color)
        {
            const float3 luminance = float3(0.2125, 0.7154, 0.0721);
            float3 brightColor = color * _C3Contrast.x;
            float3 intensity = dot(brightColor, luminance).xxx;
            float3 saturated = lerp(intensity, brightColor, _C3Contrast.y);
            return lerp(_C3AverageLuminance.rgb, saturated, _C3Contrast.z);
        }

        float SampleEyeDepth(float2 uv)
        {
            float depth = SAMPLE_TEXTURE2D_X_LOD(
                _C3DepthTexture,
                sampler_PointClamp,
                saturate(uv),
                0).r;
            return LinearEyeDepth(depth, _ZBufferParams);
        }

        float4 NativeFxaa(float2 uv)
        {
            const float edgeSensitivity = 1.0 / 64.0;
            float2 texel = rcp(_ScaledScreenParams.xy);
            float2 corner = uv - texel * 0.5;
            float2 northwest = corner;
            float2 northeast = corner + float2(texel.x, 0.0);
            float2 southwest = corner + float2(0.0, texel.y);
            float2 southeast = corner + texel;

            float averageDepth = (
                SampleEyeDepth(northwest) +
                SampleEyeDepth(northeast) +
                SampleEyeDepth(southwest) +
                SampleEyeDepth(southeast)) * 0.25;
            if (SampleEyeDepth(uv) - averageDepth < edgeSensitivity)
            {
                return SampleSource(uv);
            }

            const float3 luminance = float3(0.299, 0.587, 0.114);
            float northwestLuminance = dot(SampleSource(northwest).rgb, luminance);
            float northeastLuminance = dot(SampleSource(northeast).rgb, luminance);
            float southwestLuminance = dot(SampleSource(southwest).rgb, luminance);
            float southeastLuminance = dot(SampleSource(southeast).rgb, luminance);
            float centerLuminance = dot(SampleSource(uv).rgb, luminance);
            float minimumLuminance = min(
                centerLuminance,
                min(
                    min(northwestLuminance, northeastLuminance),
                    min(southwestLuminance, southeastLuminance)));
            float maximumLuminance = max(
                centerLuminance,
                max(
                    max(northwestLuminance, northeastLuminance),
                    max(southwestLuminance, southeastLuminance)));

            float2 direction;
            direction.x = -(
                northwestLuminance + northeastLuminance -
                southwestLuminance - southeastLuminance);
            direction.y =
                northwestLuminance + southwestLuminance -
                northeastLuminance - southeastLuminance;
            float reciprocalMinimumDirection = rcp(
                min(abs(direction.x), abs(direction.y)) + 1.0 / 128.0);
            direction = clamp(
                direction * reciprocalMinimumDirection,
                -8.0,
                8.0) * texel;

            float3 colorA = 0.5 * (
                SampleSource(uv + direction * (1.0 / 3.0 - 0.5)).rgb +
                SampleSource(uv + direction * (2.0 / 3.0 - 0.5)).rgb);
            float3 colorB = colorA * 0.5 + 0.25 * (
                SampleSource(uv + direction * -0.5).rgb +
                SampleSource(uv + direction * 0.5).rgb);
            float colorBLuminance = dot(colorB, luminance);
            return float4(
                colorBLuminance < minimumLuminance ||
                colorBLuminance > maximumLuminance
                    ? colorA
                    : colorB,
                1.0);
        }

        float2 NativeSsaoNoise(float2 uv)
        {
            float noiseX = frac(
                sin(dot(uv, float2(12.9898, 78.233))) * 43758.5453);
            float noiseY = frac(
                sin(dot(uv, float2(12.9898, 78.233) * 2.0)) * 43758.5453);
            return float2(noiseX, noiseY) * 0.007;
        }

        float NativeSsaoDepth(float2 uv)
        {
            float depth = SAMPLE_TEXTURE2D_X_LOD(
                _C3DepthTexture,
                sampler_LinearClamp,
                saturate(uv),
                0).r;
#if UNITY_REVERSED_Z
            depth = 1.0 - depth;
#endif
            return 0.2 / (
                _C3SsaoDepth.y + _C3SsaoDepth.x -
                depth * (_C3SsaoDepth.y - _C3SsaoDepth.x));
        }

        float NativeSsaoCompareDepths(float centerDepth, float sampleDepth)
        {
            float difference = sqrt(saturate(
                1.0 - (centerDepth - sampleDepth) /
                (_C3SsaoDepth.z / (_C3SsaoDepth.y - _C3SsaoDepth.x))));
            return min(
                _C3Ssao.z,
                max(
                    0.0,
                    centerDepth - sampleDepth - _C3Ssao.y) * _C3Ssao.w) *
                difference;
        }

        // The taps reach tens of pixels out: at half resolution they read
        // the half-resolution depth, a quarter of the full one's texels, or
        // most of them miss the texture cache.
        float NativeSsaoTapDepth(float2 uv, bool halfDepth)
        {
            if (halfDepth)
            {
                return SAMPLE_TEXTURE2D_X_LOD(
                    _C3SsaoDepthTexture,
                    sampler_LinearClamp,
                    saturate(uv),
                    0).r;
            }
            return NativeSsaoDepth(uv);
        }

        float NativeSsao(float2 uv, bool halfDepth)
        {
            const int samples = 3;
            const int rings = 3;
            const float pi = 3.14159265;
            float depth = NativeSsaoDepth(uv);
            float aspect = _ScaledScreenParams.x / _ScaledScreenParams.y;
            float2 noise = NativeSsaoNoise(uv);
            float width =
                rcp(_ScaledScreenParams.x) / clamp(depth, 0.05, 1.0) +
                noise.x * (1.0 - noise.x);
            float height =
                rcp(_ScaledScreenParams.y) / clamp(depth, 0.05, 1.0) +
                noise.y * (1.0 - noise.y);
            float ao = 0.0;
            float sampleCount = 0.0;

            [unroll]
            for (int ring = -rings; ring < rings; ring++)
            {
                // The radius-one samples repeat after three steps, and
                // radius two visits the same six points in both directions.
                if (ring == 0 || ring == 2)
                {
                    continue;
                }

                [unroll]
                for (int sample = -samples; sample < samples; sample++)
                {
                    if (abs(ring) == 1 && sample >= 0)
                    {
                        continue;
                    }

                    float weight = ring == -3 ? 1.0 : 2.0;
                    float step = pi * 2.0 / (float(samples) * float(ring));
                    float offsetX = cos(float(sample) * step) * float(ring);
                    float offsetY =
                        sin(float(sample) * step) * float(ring) * aspect;
                    float sampleDepth = NativeSsaoTapDepth(
                        uv + float2(offsetX * width, offsetY * height), halfDepth);
                    ao += NativeSsaoCompareDepths(depth, sampleDepth) * weight;
                    sampleCount += weight;
                }
            }

            // The original's radius-zero ring divides by zero: its six taps read
            // no texel and count as depth zero, the near plane. Six samples of the
            // screen's bottom-left depth instead darken it well past the original.
            ao += NativeSsaoCompareDepths(depth, 0.2 / (_C3SsaoDepth.y + _C3SsaoDepth.x)) * 6.0;
            sampleCount += 6.0;

            return 1.0 - ao / sampleCount;
        }

        float Vignette(float2 uv)
        {
            float radius = length(2.0 * uv - 1.0);
            return _C3Vignette.z - smoothstep(
                _C3Vignette.x,
                _C3Vignette.y,
                radius);
        }

        float UpsampleSsao(float2 uv)
        {
            float2 position = uv * _C3OcclusionSize.xy - 0.5;
            float2 corner = floor(position);
            float2 fraction = frac(position);
            float2 a = SAMPLE_TEXTURE2D_X_LOD(_C3OcclusionTexture, sampler_PointClamp,
                (corner + 0.5) * _C3OcclusionSize.zw, 0).rg;
            float2 b = SAMPLE_TEXTURE2D_X_LOD(_C3OcclusionTexture, sampler_PointClamp,
                (corner + float2(1.5, 0.5)) * _C3OcclusionSize.zw, 0).rg;
            float2 c = SAMPLE_TEXTURE2D_X_LOD(_C3OcclusionTexture, sampler_PointClamp,
                (corner + float2(0.5, 1.5)) * _C3OcclusionSize.zw, 0).rg;
            float2 d = SAMPLE_TEXTURE2D_X_LOD(_C3OcclusionTexture, sampler_PointClamp,
                (corner + 1.5) * _C3OcclusionSize.zw, 0).rg;
            float4 differences = abs(float4(a.y, b.y, c.y, d.y) - NativeSsaoDepth(uv));
            differences *= _C3Ssao.w;
            UNITY_BRANCH
            if (max(max(differences.x, differences.y), max(differences.z, differences.w)) > _C3Ssao.z)
                return NativeSsao(uv, false);
            float4 weights = float4(
                (1.0 - fraction.x) * (1.0 - fraction.y),
                fraction.x * (1.0 - fraction.y),
                (1.0 - fraction.x) * fraction.y,
                fraction.x * fraction.y);
            weights /= 1.0 + differences * differences;
            return dot(float4(a.x, b.x, c.x, d.x), weights) / dot(weights, 1.0);
        }

        ENDHLSL

        Pass
        {
            Name "HDR Filter"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FilterFragment

            float4 FilterFragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float4 color = SampleSource(input.texcoord);
                float weighted = dot(color.rgb, _C3HdrFilterColor.rgb);
                color.rgb *= 1.0 - smoothstep(
                    _C3HdrFilterRange.x,
                    _C3HdrFilterRange.y,
                    weighted);
                float sum = color.r + color.g + color.b;
                color.rgb *= smoothstep(
                    _C3HdrFilterRange.z,
                    _C3HdrFilterRange.w,
                    sum);
                return float4(color.rgb, 1.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Gaussian Blur"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment BlurFragment

            float4 BlurFragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float2 uv = input.texcoord;
                float2 offset = _C3BlurOffset.xx;
                float4 color = 0.0;
                color += SampleSource(uv + float2(offset.x, offset.y));
                color += SampleSource(uv + float2(offset.x, -offset.y));
                color += SampleSource(uv + float2(-offset.x, offset.y));
                color += SampleSource(uv + float2(-offset.x, -offset.y));
                color += SampleSource(uv + float2(offset.x, 0.0));
                color += SampleSource(uv + float2(-offset.x, 0.0));
                color += SampleSource(uv + float2(0.0, offset.y));
                color += SampleSource(uv + float2(0.0, -offset.y));
                return color * 0.125;
            }
            ENDHLSL
        }

        Pass
        {
            Name "Tone"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment ToneFragment
            #pragma multi_compile_local_fragment _ C3_SSAO_UPSAMPLE
            #pragma multi_compile_local_fragment _ C3_FOG C3_FOG_EDGE
            #pragma multi_compile_local_fragment _ C3_FOG_CLOUDS

            float4 ToneFragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float2 uv = input.texcoord;
                float4 original = SampleSource(uv);
                // A pixel under full fog is black, or cloud, whatever the
                // effects do.
                #if defined(C3_FOG) || defined(C3_FOG_EDGE)
                float4 fog = float4(0.0, 0.0, 0.0, FogAlpha(uv));
                #if defined(C3_FOG_CLOUDS)
                fog = FogClouds(uv, fog.a);
                #endif
                UNITY_BRANCH
                if (fog.a >= 1.0)
                {
                    return float4(ToneOutput(fog.rgb), original.a);
                }
                #endif

                float4 source = original;
                UNITY_BRANCH
                if (_C3FxaaEnabled > 0.5)
                {
                    source = NativeFxaa(uv);
                }
                float alpha = original.a;
                float ao = 1.0;
                UNITY_BRANCH
                if (_C3Ssao.x > 0.5)
                {
#if defined(C3_SSAO_UPSAMPLE)
                    ao = UpsampleSsao(uv);
#else
                    ao = SAMPLE_TEXTURE2D_X_LOD(
                        _C3OcclusionTexture, sampler_LinearClamp, uv, 0).r;
#endif
                }

                if (_C3Tone.w > 0.5)
                {
                    float4 blurred = SAMPLE_TEXTURE2D_X_LOD(
                        _C3BlurTexture,
                        sampler_LinearClamp,
                        uv,
                        0);
                    float4 hdr = SAMPLE_TEXTURE2D_X_LOD(
                        _C3HdrTexture,
                        sampler_LinearClamp,
                        uv,
                        0);
                    source += blurred * _C3Tone.x;

                    float brightMax = max(_C3Tone.z, 0.0001);
                    float gain = _C3Tone.y * (_C3Tone.y / brightMax + 1.0) /
                        max(_C3Tone.y + 1.0, 0.0001);
                    gain *= _C3Ssao.x > 0.5 ? _C3SsaoDepth.w : 1.0;
                    float vignetteAdjust = _C3Vignette.w > 0.5
                        ? max(_C3Vignette.z, 0.0001)
                        : 1.0;
                    source *= gain / vignetteAdjust + hdr * _C3ToneColor;

                    if (_C3AverageLuminance.w > 0.5)
                    {
                        source.rgb = ContrastSaturationBrightness(source.rgb);
                        source = lerp(source, blurred, _C3Contrast.w);
                    }

                    if (_C3Ssao.x > 0.5)
                    {
                        source.rgb *= ao + _C3SsaoColor * (1.0 - ao);
                    }

                    if (_C3Vignette.w > 0.5)
                    {
                        source *= Vignette(uv);
                    }
                }
                else if (_C3Ssao.x > 0.5)
                {
                    source.rgb *= ao + _C3SsaoColor * (1.0 - ao);
                }

                // A lightning strike's glare over the world, under the fog so
                // it lights nothing the fog hides, and never full white.
                source.rgb = lerp(source.rgb, _C3ScreenFlash.rgb, _C3ScreenFlash.a);

                // The original blends its black overlay over the finished frame,
                // before the interface: (1 - alpha) * colour.
                #if defined(C3_FOG) || defined(C3_FOG_EDGE)
                source.rgb = lerp(source.rgb, fog.rgb, fog.a);
                #endif

                // The original's output is gamma encoded; the camera target is not,
                // unless it is a gamma frame.
                return float4(ToneOutput(saturate(source.rgb)), alpha);
            }
            ENDHLSL
        }

        // A gamma frame's conversion for an sRGB target: the minimap capture's
        // and the screen's (C3ScreenFrame); a camera's frame converts in Tone.
        Pass
        {
            Name "Present"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment PresentFragment

            float4 PresentFragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float4 source = SampleSource(input.texcoord);
                // Some objects write no alpha; at a minimap's zoom detail
                // their texels would show the background through. What was
                // drawn is opaque; only what nothing covers stays clear.
                source.a = max(source.a, step(1e-5, max(source.r, max(source.g, source.b))));
                source.rgb = SRGBToLinear(saturate(source.rgb));
                return source;
            }
            ENDHLSL
        }
        Pass
        {
            Name "SSAO"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment SsaoFragment
            #pragma multi_compile_local_fragment _ C3_SSAO_UPSAMPLE

            float2 SsaoFragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
#if defined(C3_SSAO_UPSAMPLE)
                return float2(NativeSsao(input.texcoord, true), NativeSsaoDepth(input.texcoord));
#else
                return float2(NativeSsao(input.texcoord, false), 0.0);
#endif
            }
            ENDHLSL
        }

        Pass
        {
            Name "Water Reflection Mask"
            ZWrite On
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex MaskVertex
            #pragma fragment MaskFragment

            // How far a wave moves the water's reflection lookup, in clip
            // space.
            float _C3WaterMaskMargin;

            float2 MaskCorner(float3 positionWS, inout bool behind)
            {
                float4 positionCS = mul(UNITY_MATRIX_VP, float4(positionWS, 1.0));
                behind = behind || positionCS.w <= 0.0;
                return positionCS.xy / positionCS.w;
            }

            // The reflection camera sees the water plane where the main camera
            // does, so the water footprint, grown by the margin, is the only
            // part of the reflection that is sampled. Each quad of the mask
            // mesh (world XZ corners in its position and first texture
            // coordinate) becomes its screen bounds plus the margin, and opens
            // the depth there to the far plane; the rest stays at the near
            // plane and rejects every reflected draw.
            float4 MaskVertex(float3 nearCorner : POSITION, float4 farCornerAndSide : TEXCOORD0) : SV_POSITION
            {
                float y = nearCorner.y;
                float2 near = nearCorner.xz;
                float2 far = farCornerAndSide.xy;
                bool behind = false;
                float2 a = MaskCorner(float3(near.x, y, near.y), behind);
                float2 b = MaskCorner(float3(far.x, y, near.y), behind);
                float2 c = MaskCorner(float3(near.x, y, far.y), behind);
                float2 d = MaskCorner(float3(far.x, y, far.y), behind);
                float2 low = min(min(a, b), min(c, d)) - _C3WaterMaskMargin;
                float2 high = max(max(a, b), max(c, d)) + _C3WaterMaskMargin;
                float2 side = farCornerAndSide.zw;
                float2 position = behind ? side * 2.0 - 1.0 : lerp(low, high, side);
                return float4(position, UNITY_RAW_FAR_CLIP_VALUE, 1.0);
            }

            half4 MaskFragment() : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "SSAO Depth"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment SsaoDepthFragment

            float SsaoDepthFragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                return NativeSsaoDepth(input.texcoord);
            }
            ENDHLSL
        }
    }
}
