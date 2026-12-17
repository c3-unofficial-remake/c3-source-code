// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// Rain or snow around the view (C3PrecipitationSystem). No mesh: each
// instance is one tile of the world-anchored grid, each six vertices one
// drop or flake whose place, size and fall the vertex stage derives from
// its index, the match time and the wind's drift at that time
// (C3PrecipitationMotion), so the same time draws the same frame.
Shader "C3/Precipitation"
{
    Properties
    {
        _C3PrecipColor ("Colour", Vector) = (1, 1, 1, 1)
        // x: drop length (m), y: drop width (m), z: snow (1) or rain (0)
        _C3PrecipShape ("Shape", Vector) = (0.5, 0.02, 0, 0)
    }
    SubShader
    {
        // After the water: a sea is one translucent mesh, and drawn after
        // the drops it would paint over every one above it.
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent+50" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        Pass
        {
            Tags { "LightMode" = "SRPDefaultUnlit" }
            Blend SrcAlpha OneMinusSrcAlpha
            Cull Off
            ZWrite Off
            ZTest LEqual
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Assets/C3Rendering/C3Lighting.hlsl"
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            #define C3_PRECIP_MAX_TILES 256

            float4 _C3PrecipColor;
            float4 _C3PrecipShape;
            // x: metres from the camera drops start to dim at, y: over how
            // many, z: their share of full alpha past it
            float4 _C3PrecipFade;
            // x: seconds a flake rests on the ground before it is gone, y: on
            // water (C3PrecipitationSystem.SnowSettleSeconds, SnowMeltSeconds)
            float4 _C3PrecipLand;
            // xyz: the tile's world origin, w: the highest ground under it
            float4 _C3PrecipTiles[C3_PRECIP_MAX_TILES];
            // xyz: the tile's size (m), w: the share of drops drawn
            float4 _C3PrecipPeriod;
            // xyz: fall velocity (m/s), w: match time (s)
            float4 _C3PrecipMotion;
            // How far the wind has carried the drops along x and z by the
            // match time, wrapped to a tile (C3PrecipitationMotion).
            float4 _C3PrecipDrift;
            // xz: the view's focus on the ground, y: the radius drops fade out by, w: its fade band
            float4 _C3PrecipFocus;
            // Rain in red, snow in green, a texel a cell over the map and past
            // its edge; xy: the mask's size in cells, w: the height over a
            // tile's ground drops fade out by.
            TEXTURE2D(_C3PrecipKinds); SAMPLER(sampler_C3PrecipKinds);
            float4 _C3PrecipMap;
            // The edge world's water level past the map (C3PrecipitationSystem.EdgeWater).
            float _C3PrecipEdgeWater;

            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 corner : TEXCOORD0;
                float alpha : TEXCOORD1;
            };

            float4 Hash4(uint n)
            {
                uint4 v = uint4(n, n * 747796405u + 2891336453u, n ^ 0x9E3779B9u, n * 1664525u + 1013904223u);
                v = v * 1664525u + 1013904223u;
                v.x += v.y * v.w; v.y += v.z * v.x; v.z += v.x * v.y; v.w += v.y * v.z;
                v ^= v >> 16u;
                v.x += v.y * v.w; v.y += v.z * v.x; v.z += v.x * v.y; v.w += v.y * v.z;
                return float4(v & 0x00FFFFFFu) / 16777216.0;
            }

            Varyings Vert(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                Varyings output = (Varyings)0;
                uint drop = vertexId / 6u;
                uint corner = vertexId % 6u;
                // Two triangles: (0,0) (1,0) (1,1) and (0,0) (1,1) (0,1).
                float2 quad = float2(corner == 1u || corner == 2u || corner == 4u ? 1.0 : 0.0,
                    corner == 2u || corner == 4u || corner == 5u ? 1.0 : 0.0);
                float4 seed = Hash4(drop);
                if (seed.w >= _C3PrecipPeriod.w)
                {
                    output.position = float4(0, 0, -2, 1);
                    return output;
                }
                float time = _C3PrecipMotion.w;
                float3 period = _C3PrecipPeriod.xyz;
                float snow = _C3PrecipShape.z;
                float pace = lerp(0.85, 1.15, frac(seed.w * 7.31 + seed.x));
                float3 velocity = _C3PrecipMotion.xyz * pace;
                // The fall runs on the match time; the drift is the wind's
                // as it blew up to it, so a change of the wind turns the
                // drops without moving them.
                float3 local = frac(seed.xyz + float3(_C3PrecipDrift.x, velocity.y * time, _C3PrecipDrift.y) / period) * period;
                // A flake sways about its fall.
                float phase = seed.x * 6.2831 + time * lerp(0.6, 1.2, seed.y);
                local.xz += snow * 0.35 * float2(sin(phase), cos(phase * 0.8));
                float4 tile = _C3PrecipTiles[instanceId];
                float3 world = tile.xyz + local;
                // The ground under it decides, as its kind's share of the
                // cells there: the mask blends across borders, and a drop's
                // kind holds as it falls and as the camera moves.
                float2 cell = float2((world.x + _C3PrecipMap.x * 0.5) / _C3PrecipMap.x,
                    (_C3PrecipMap.y * 0.5 - world.z) / _C3PrecipMap.y);
                float4 kinds = SAMPLE_TEXTURE2D_LOD(_C3PrecipKinds, sampler_C3PrecipKinds, cell, 0);
                if (frac(seed.w * 13.7 + seed.y * 3.1) >= lerp(kinds.r, kinds.g, snow))
                {
                    output.position = float4(0, 0, -2, 1);
                    return output;
                }

                // A drop that has reached the water or the ground is gone
                // into it; past the map, the edge world's water ends it. A
                // flake lands instead: it rests where it met the surface,
                // fading over _C3PrecipLand's seconds, briefly on ground and
                // quicker still on water, where it melts.
                float landed = 1.0;
                bool onMap = C3OnSurface(world.xz);
                if (_C3SurfaceReady > 0.5)
                {
                    float surface = onMap ? C3SurfaceHeight(world.xz) : _C3PrecipEdgeWater;
                    float below = surface - world.y;
                    if (below > 0.0)
                    {
                        bool water = !onMap || surface > C3TerrainHeight(world.xz) + 0.01;
                        float since = below / max(-velocity.y, 0.01);
                        float last = snow > 0.5 ? (water ? _C3PrecipLand.y : _C3PrecipLand.x) : 0.0;
                        if (since >= last)
                        {
                            output.position = float4(0, 0, -2, 1);
                            return output;
                        }
                        // Where it met the surface, its fall and drift since undone.
                        world += float3(-velocity.x, 0.0, -velocity.z) * since;
                        world.y = surface + 0.02;
                        landed = 1.0 - since / last;
                    }
                }

                float3 toCamera = _WorldSpaceCameraPos - world;
                float range = length(toCamera);
                float3 view = toCamera / max(range, 0.0001);
                // A world metre a screen pixel covers at this distance; a drop
                // stays at least one wide, thinning its alpha to keep its weight.
                float pixel = range * 2.0 / (abs(UNITY_MATRIX_P._m11) * _ScreenParams.y);
                float width = max(_C3PrecipShape.y, pixel);
                float thin = _C3PrecipShape.y / width;
                float3 axis;
                float3 side;
                float extent;
                if (snow > 0.5)
                {
                    // A flake faces the camera.
                    side = normalize(cross(view, abs(view.y) > 0.99 ? float3(1, 0, 0) : float3(0, 1, 0)));
                    axis = cross(side, view);
                    extent = width;
                    thin *= thin;
                }
                else
                {
                    // A streak thins more gently than a flake, or rain at a
                    // distance fades to a haze.
                    thin = sqrt(thin);
                    axis = normalize(velocity);
                    side = cross(axis, view);
                    side *= rsqrt(max(dot(side, side), 0.000001));
                    extent = _C3PrecipShape.x;
                }
                float3 position = world + side * (quad.x - 0.5) * width + axis * (quad.y - 0.5) * extent;
                float horizontal = length(world.xz - _C3PrecipFocus.xz);
                float edge = saturate((_C3PrecipFocus.y - horizontal) / max(_C3PrecipFocus.w, 0.001));
                // Drops right before the lens would cross the screen as long bars.
                float near = saturate((range - 8.0) / 10.0);
                float low = saturate((tile.w + _C3PrecipMap.w - world.y) / 4.0);
                output.position = TransformWorldToHClip(position);
                output.corner = quad * 2.0 - 1.0;
                float far = lerp(1.0, _C3PrecipFade.z, saturate((range - _C3PrecipFade.x) / max(_C3PrecipFade.y, 0.001)));
                output.alpha = _C3PrecipColor.a * thin * edge * near * low * far * landed;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float shape;
                if (_C3PrecipShape.z > 0.5)
                    shape = saturate(1.0 - dot(input.corner, input.corner));
                else
                    shape = saturate(1.0 - abs(input.corner.x)) * saturate(1.2 - abs(input.corner.y));
                return half4(_C3PrecipColor.rgb * C3SkyLightGain(), input.alpha * shape);
            }
            ENDHLSL
        }
    }
}
