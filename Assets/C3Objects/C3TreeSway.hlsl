// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_TREE_SWAY_INCLUDED
#define C3_TREE_SWAY_INCLUDED

#include "Assets/C3Objects/C3TreeBend.hlsl"
#include "Assets/C3Objects/C3TreeShake.hlsl"

// 1 while the tree sway enhancement is on (C3GraphicsSettings).
float _C3TreeSway;
// The one wind every shader that moves with it reads (C3TreeWind): x and
// z of the downwind direction in the world, the force from 0 (calm) to 1
// (a gale) with its gust in it, and the gust alone.
float4 _C3Wind;

float C3TreeSwayHash(float2 value)
{
    return frac(sin(dot(value, float2(12.9898, 78.233))) * 43758.5453);
}

// Moves a vertex of the tree shader profile, which draws trees, bushes and
// grass alike, with the wind. Models are z-up with the trunk or stem on
// the z axis, so the weights come from the model position and hold for
// every placed size; the movement scales with the object.
// The tree bends as one stiff beam: every vertex of it moves by the same
// slow sway of the whole tree, scaled by the square of its height, so the
// foot of the trunk stays planted and the top travels furthest. The bend
// turns each vertex and its normal about the foot instead of shearing it
// sideways, and its angle is capped, so the tree never stretches and
// however hard the wind and cannon fire push together, its top stays
// above its foot. Branches bob on top of that, a
// side of the crown at a time, and leaves flutter faster still and only a
// little. Plants (_C3TreeSwayMode, C3TreeSwayModes) bend blade by blade
// from the ground under each, sideways with the wind and fluttering
// sideways, never bobbing; fallen trunks and stumps stay still, and so does
// a tree that tilts as it falls. Each tree takes its own rate and phase
// from where it stands, and gusts roll across the map downwind, so
// neighbours lean together while each still keeps its own rhythm. Real
// time, like the water: the wind keeps blowing while the match is paused.
void C3SwayTree(float3 positionOS, inout float3 positionWS, inout float3 normalWS)
{
    if (_C3TreeSway < 0.5 || abs(_ShaderProfile - 6.0) > 0.5 || _C3TreeSwayMode < 0.5) return;
    bool plant = _C3TreeSwayMode > 1.5;
    float height = max(positionOS.z, 0.0);
    float spread = length(positionOS.xy);

    float4x4 objectToWorld = GetObjectToWorldMatrix();
    float3 root = objectToWorld._m03_m13_m23;
    float3 trunkAxis = objectToWorld._m02_m12_m22;
    float scale = length(trunkAxis);
    float3 axisScales = float3(length(objectToWorld._m00_m10_m20), length(objectToWorld._m01_m11_m21), scale);
    float upright = smoothstep(0.9, 0.98, trunkAxis.y / max(scale, 1e-5));
    if (upright <= 0.0) return;
    float seed = C3TreeSwayHash(root.xz);
    float time = _Time.y;

    float2 wind = dot(_C3Wind.xy, _C3Wind.xy) > 1e-6 ? normalize(_C3Wind.xy) : float2(0.94, 0.34);
    float2 side = float2(-wind.y, wind.x);
    float force = saturate(_C3Wind.z);

    // Two gust fronts of different lengths roll downwind, slightly skewed
    // so they never line up into stripes.
    float downwind = dot(root.xz, wind);
    float crosswind = dot(root.xz, side);
    float gust = saturate(0.5 +
        0.32 * sin((downwind - time * 6.0) * 0.075 + crosswind * 0.011) +
        0.18 * sin((downwind - time * 9.5) * 0.17 - crosswind * 0.027 + 1.3));
    float breeze = lerp(0.45, 1.0, force) * lerp(0.55, 1.25, gust);
    float narrowest = min(min(axisScales.x, axisScales.y), axisScales.z);
    float trunkRate = 6.2832 * lerp(0.32, 0.46, frac(seed * 7.31));

    if (plant)
    {
        // Leaning with the wind and swaying with it, then a quick small
        // flutter sideways that differs from blade to blade.
        float plantPhase = time * trunkRate * 2.2 + seed * 6.2832;
        float2 push = (wind * (0.4 * force + 0.7 * sin(plantPhase)) + side * 0.25 * sin(plantPhase * 0.83 + 2.1)) *
            (0.12 * breeze);
        float flutterPhase = time * 6.2832 * 2.7 + seed * 6.2832 + dot(positionOS.xy, float2(1.3, 1.7));
        push += side * (0.025 * (0.4 + 0.6 * force) * sin(flutterPhase));
        push *= upright;
        float3 foot = float3(0.0, height, 0.0);
        positionWS += (C3PlantBend(foot, push) - foot) * narrowest;
        normalWS = C3PlantNormal(normalWS, push, height);
        return;
    }

    // The whole tree's sway, as the top's offset at the reference height:
    // a lean downwind that the gusts push further, and the tree's own slow
    // rocking around it, mostly along the wind.
    float trunkPhase = time * trunkRate + seed * 6.2832;
    float rock = sin(trunkPhase) + 0.3 * sin(trunkPhase * 1.73 + 1.9);
    float lean = force * (0.25 + 0.75 * gust) * 0.9;
    float2 top = wind * (lean + rock * 0.35 * breeze) +
        side * (0.1 * breeze * sin(trunkPhase * 0.71 + seed * 4.1));
    float shakeRate = 6.2832 * lerp(1.5, 2.1, frac(seed * 3.17));
    top += C3TreeShake(root.xz, C3_TREE_HEIGHT * scale, shakeRate, wind);

    float2 offset = C3TreeStemTravel(top, 0.0, height, spread) * upright;
    float cap = C3TreeBendCap(axisScales);
    C3TreeBendRotation bend = C3TreeBendFor(offset, height, cap);
    positionWS = root + C3TreeBendApply(bend, positionWS - root);
    // How fast the angle grows up the trunk, along its axis in the world.
    float3 gradient = trunkAxis / max(scale * scale, 1e-6) *
        C3TreeStemAngleRise(top, 0.0, height, spread, upright, cap);
    normalWS = C3TreeBendNormal(bend, positionWS - root, gradient, normalWS);

    float3 sway = 0.0;

    // Branches: the outer crown bobs, each side of it on its own beat.
    float crown = smoothstep(0.4, 2.0, spread) * smoothstep(1.5, 3.5, height);
    float azimuth = atan2(positionOS.y, positionOS.x);
    float branchPhase = time * trunkRate * 2.9 + seed * 6.2832 + 2.2 * sin(azimuth + seed * 5.3);
    float branch = 0.08 * breeze * crown * min(spread, 3.0) * sin(branchPhase);
    sway += float3(wind.x * 0.5, 1.0, wind.y * 0.5) * branch;

    // Leaves: a quick small flutter sideways at the edge of the crown.
    float leaves = smoothstep(0.6, 2.2, spread) * smoothstep(2.0, 4.0, height);
    float leafPhase = time * 6.2832 * 3.6 + seed * 6.2832 + dot(positionOS, float3(2.3, 1.9, 2.7));
    float flutter = 0.03 * leaves * (0.4 + 0.6 * force) * lerp(0.6, 1.4, gust) * sin(leafPhase);
    sway += float3(side.x, 0.3, side.y) * flutter;

    // The mesh's bounds hold this much at its narrowest scale.
    positionWS += sway * (narrowest * upright);
}

#endif
