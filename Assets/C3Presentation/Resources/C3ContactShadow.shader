// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Shader "Hidden/C3/Contact Shadow"
{
    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent-12"
        }

        Pass
        {
            Name "ContactShadow"
            Tags { "LightMode" = "SRPDefaultUnlit" }

            // Darkens what is already drawn: the ground keeps its own light,
            // shadow maps and colour under the blob.
            Blend DstColor Zero
            Cull Off
            ZWrite Off
            ZTest LEqual

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vertex
            #pragma fragment Fragment

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Assets/C3Presentation/C3TerrainSurface.hlsl"

            // C3ContactShadowSystem.Shadow: where the unit stands, then its
            // forward axis on the ground (xy) and its half length and half
            // width (zw), then the rise per metre along x and z of a walkway
            // it stands on (xy) and whether it stands on one (z).
            struct Shadow
            {
                float4 centre;
                float4 shape;
                float4 walkway;
            };
            StructuredBuffer<Shadow> _C3ContactShadows;
            float _C3ContactShadowStrength;

            // A grid of Cells x Cells quads follows the ground's relief under
            // the blob; the ground's own grid is one metre.
            #define Cells 3
            #define VerticesPerShadow (Cells * Cells * 6)

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 local : TEXCOORD0;
            };

            Varyings Vertex(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)
            {
                static const uint2 corners[6] = { uint2(0, 0), uint2(0, 1), uint2(1, 0), uint2(1, 0), uint2(0, 1), uint2(1, 1) };
                uint cell = vertexId / 6;
                uint2 grid = uint2(cell % Cells, cell / Cells) + corners[vertexId % 6];
                float2 local = grid * (2.0 / Cells) - 1.0;

                Shadow shadow = _C3ContactShadows[instanceId];
                float3 centre = shadow.centre.xyz;
                float4 shape = shadow.shape;
                float2 forward = shape.xy;
                float2 right = float2(forward.y, -forward.x);
                float2 offset = forward * local.y * shape.z + right * local.x * shape.w;
                float3 world = centre;
                world.xz += offset;
                // A unit on a bridge stands over the terrain: its shadow lies
                // on the walkway, as its ring does. A unit on a slope can
                // stand a little off the drawn ground, which must not lift
                // its shadow off the slope.
                bool raised = _C3SurfaceReady < 0.5 || shadow.walkway.z > 0.5 ||
                    centre.y > C3SurfaceHeight(centre.xz) + 0.5;
                world.y = raised
                    ? centre.y + dot(offset, shadow.walkway.xy) + _C3DrapeLift
                    : C3SurfaceHeight(world.xz) + _C3DrapeLift;

                Varyings output;
                output.positionCS = TransformWorldToHClip(world);
                output.local = local;
                return output;
            }

            half4 Fragment(Varyings input) : SV_Target
            {
                // Darkest under the body and gone at the blob's rim, without
                // a visible edge.
                float distance = saturate(length(input.local));
                half fade = 1.0h - smoothstep(0.0h, 1.0h, distance);
                half darkness = _C3ContactShadowStrength * fade * fade;
                return half4((1.0h - darkness).xxx, 1.0h);
            }
            ENDHLSL
        }
    }
}
