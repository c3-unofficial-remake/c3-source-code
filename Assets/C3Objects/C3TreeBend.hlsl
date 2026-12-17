// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_TREE_BEND_INCLUDED
#define C3_TREE_BEND_INCLUDED

// The steepest a tree bends at any point, in radians: however hard the
// wind and the cannonballs push together, a top stays well above its foot.
#define C3_TREE_BEND_MAX 0.6

// A full-grown tree's height in model units: the bend's reference, where
// a tree's top travels the sway's offset.
#define C3_TREE_HEIGHT 8.0

// A bend about a tree's foot: a rotation about a level axis.
struct C3TreeBendRotation
{
    float3 axis;
    float sine;
    float cosine;
};

// The steepest a tree scaled by these along its own axes may bend: its
// mesh's bounds hold the full cap at its narrowest scale, so a tree
// stretched taller than it is wide bends that much less.
float C3TreeBendCap(float3 axisScales)
{
    float narrowest = min(min(axisScales.x, axisScales.y), axisScales.z);
    float widest = max(max(axisScales.x, axisScales.y), axisScales.z);
    return C3_TREE_BEND_MAX * narrowest / max(widest, 1e-5);
}

// The angle that carries a point standing reach above the foot the given
// level travel, capped at cap radians.
float C3TreeBendAngle(float2 travel, float reach, float cap)
{
    return min(sqrt(dot(travel, travel)) / max(reach, 0.5), cap);
}

// The bend that carries a point standing reach above the foot the given
// level travel (x, z) toward its direction, capped at cap radians.
C3TreeBendRotation C3TreeBendFor(float2 travel, float reach, float cap)
{
    C3TreeBendRotation bend;
    float travelled = sqrt(dot(travel, travel));
    float angle = C3TreeBendAngle(travel, reach, cap);
    float2 toward = travelled > 1e-6 ? travel / travelled : float2(1.0, 0.0);
    // Turns up toward the travel.
    bend.axis = float3(toward.y, 0.0, -toward.x);
    sincos(angle, bend.sine, bend.cosine);
    return bend;
}

// A rotation keeps the length of what it turns: an offset from the foot
// keeps its distance from it, and a normal stays a unit normal.
float3 C3TreeBendApply(C3TreeBendRotation bend, float3 value)
{
    return value * bend.cosine + cross(bend.axis, value) * bend.sine +
        bend.axis * dot(bend.axis, value) * (1.0 - bend.cosine);
}

// A surface's normal once bent. Each point turns by its own angle, which
// grows with height, so the bend is the rotation plus a shear along the
// angle's gradient (angleGradient, radians a world unit): its Jacobian is
// R + (axis x bentOffset) gradient^T, whose inverse transpose turns the
// normal (Sherman-Morrison), keeping it square to the bent surface.
float3 C3TreeBendNormal(C3TreeBendRotation bend, float3 bentOffset, float3 angleGradient, float3 normal)
{
    float3 turned = C3TreeBendApply(bend, normal);
    float3 swing = cross(bend.axis, bentOffset);
    float3 gradient = C3TreeBendApply(bend, angleGradient);
    float3 bent = turned - gradient * (dot(swing, turned) / max(1.0 + dot(gradient, swing), 1e-3));
    return normalize(bent);
}

// The level travel the whole-tree sway and the stem bend ask of a point at
// this height and spread: the top's offset, carried by a stiff beam that
// moves with the square of its height, and grass and the tips of bushes
// bending from the ground by lowPush.
float2 C3TreeStemTravel(float2 top, float2 lowPush, float height, float spread)
{
    // A tree taller than the reference bends further, up to a cap.
    float beam = min(height * height / (C3_TREE_HEIGHT * C3_TREE_HEIGHT), 2.5);
    float low = smoothstep(0.05, 0.9, height) * smoothstep(0.12, 0.5, spread) *
        (1.0 - smoothstep(2.0, 3.5, height));
    return top * beam + lowPush * low;
}

// How fast smoothstep(low, high, value) rises with value.
float C3TreeSmoothstepRise(float low, float high, float value)
{
    float t = saturate((value - low) / (high - low));
    return 6.0 * t * (1.0 - t) / (high - low);
}

// How fast the bend's angle grows with height at this point, radians a
// model unit: the derivative of C3TreeBendAngle over C3TreeStemTravel,
// zero where the angle holds at its cap. The bent normal needs it
// (C3TreeBendNormal).
float C3TreeStemAngleRise(float2 top, float2 lowPush, float height, float spread, float upright, float cap)
{
    float square = C3_TREE_HEIGHT * C3_TREE_HEIGHT;
    float reaching = height * height / square;
    float beam = min(reaching, 2.5);
    float beamRise = reaching < 2.5 ? 2.0 * height / square : 0.0;
    float spreading = smoothstep(0.12, 0.5, spread);
    float rising = smoothstep(0.05, 0.9, height);
    float falling = 1.0 - smoothstep(2.0, 3.5, height);
    float lowRise = spreading * (C3TreeSmoothstepRise(0.05, 0.9, height) * falling -
        rising * C3TreeSmoothstepRise(2.0, 3.5, height));
    float2 travel = (top * beam + lowPush * (rising * spreading * falling)) * upright;
    float2 travelRise = (top * beamRise + lowPush * lowRise) * upright;
    float reach = max(height, 0.5);
    float travelled = sqrt(dot(travel, travel));
    if (travelled / reach >= cap) return 0.0;
    if (travelled < 1e-6) return sqrt(dot(travelRise, travelRise)) / reach;
    float travelledRise = dot(travel, travelRise) / travelled;
    float reachRise = height > 0.5 ? 1.0 : 0.0;
    return (travelledRise * reach - travelled * reachRise) / (reach * reach);
}

// A plant's blades bend fully from this height up, model units.
#define C3_PLANT_HEIGHT 1.2

// How far a point of a plant at this height travels for the push: a blade
// bends from the ground under it, its tip furthest, never about the
// plant's middle, so a wide patch's far blades do not rise and sink.
float2 C3PlantTravel(float2 push, float height)
{
    float share = saturate(height / C3_PLANT_HEIGHT);
    return push * (share * share);
}

// A point of a plant, as an offset from its foot, bent: it swings sideways
// and drops a little as a bent blade does, keeping its length.
float3 C3PlantBend(float3 offset, float2 push)
{
    float2 travel = C3PlantTravel(push, offset.y);
    return offset + float3(travel.x, -dot(travel, travel) / (2.0 * max(offset.y, 0.2)), travel.y);
}

// A plant's normal once bent: the bend shears the blade sideways as it
// rises, so its normal leans against the shear.
float3 C3PlantNormal(float3 normal, float2 push, float height)
{
    float2 rise = height < C3_PLANT_HEIGHT ? push * (2.0 * height / (C3_PLANT_HEIGHT * C3_PLANT_HEIGHT)) : 0.0;
    return normalize(normal - float3(0.0, 1.0, 0.0) * dot(float3(rise.x, 0.0, rise.y), normal));
}

#endif
