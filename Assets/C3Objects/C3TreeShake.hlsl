// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_TREE_SHAKE_INCLUDED
#define C3_TREE_SHAKE_INCLUDED

// C3TreeShakes.Capacity.
#define C3_TREE_SHAKE_CAPACITY 16

// Cannonballs that shook trees (C3TreeShakes): each is a stretch of the
// path a ball flew, a landing being a stretch of one point. Per shake: its
// start and end on the ground; the shake left at the end, the seconds since
// the ball was there, the seconds it took from start to end, and which
// neighbours the stretch has in its ball's flight (1: one before, 2: one
// after); and the ball's height over the ground at the start and at the
// end, 0 for a landing. A flight's stretches lie on one line on the ground
// and share their ends, so each covers the trees beside it up to, not
// including, its end where another takes over: a tree is shaken once by
// one passage however the flight is split. Shakes add up past one landing's strength (the knee) ever more
// slowly.
float _C3TreeShakeCount;
float _C3TreeShakeDecay;
float _C3TreeShakeKnee;
float4 _C3TreeShakePaths[C3_TREE_SHAKE_CAPACITY];
float4 _C3TreeShakeTimes[C3_TREE_SHAKE_CAPACITY];
float4 _C3TreeShakeHeights[C3_TREE_SHAKE_CAPACITY];

// Metres around a ball's path a tree still feels it, and how fast the
// blast travels out to it.
#define C3_TREE_SHAKE_REACH 11.0
#define C3_TREE_SHAKE_WAVE_SPEED 70.0

// The push of the shakes on a tree, summed, as they add up: up to one
// landing's strength (knee) as summed, above it each further shell adds
// less, growing with the logarithm. A barrage pushes harder than one shell
// but never runs away; the bend's own cap is only a safety net.
float2 C3TreeShakeCombine(float2 push, float knee)
{
    float strength = sqrt(dot(push, push));
    if (strength <= knee || knee <= 0.0) return push;
    return push * (knee * (1.0 + log(strength / knee)) / strength);
}

// How much a ball flying past at a height over the ground shakes a tree
// whose top stands at treeTop: fully through its crown and at its top,
// fading to nothing half its height again above it. A landing is at the
// ground.
float C3TreeShakeHeightReach(float ballHeight, float treeTop)
{
    return 1.0 - smoothstep(treeTop, treeTop * 1.5, ballHeight);
}

// One shake's hold on a tree standing at root with its top at treeTop,
// before it rings: how hard it pushes, where from, and how long since it
// reached the tree (negative before it has).
struct C3TreeShakeHold
{
    float level;
    float2 away;
    float age;
};

C3TreeShakeHold C3TreeShakeAt(uint index, float2 root, float treeTop)
{
    C3TreeShakeHold hold;
    float4 path = _C3TreeShakePaths[index];
    float4 times = _C3TreeShakeTimes[index];
    float4 heights = _C3TreeShakeHeights[index];
    float2 start = path.xy;
    float2 course = path.zw - start;
    float reach = dot(root - start, course) / max(dot(course, course), 1e-4);
    float along = saturate(reach);
    hold.away = root - (start + course * along);
    float gap = length(hold.away);
    float nearness = saturate(1.0 - gap / C3_TREE_SHAKE_REACH);
    hold.age = times.y + times.z * (1.0 - along) - gap / C3_TREE_SHAKE_WAVE_SPEED;
    uint neighbours = (uint)times.w;
    bool covered = !((neighbours & 1u) != 0u && reach < 0.0) && !((neighbours & 2u) != 0u && reach >= 1.0);
    hold.level = 0.0;
    if (nearness <= 0.0 || !covered) return hold;
    // Earlier points of the path have had longer to settle; the ball's
    // height is where it passed this tree.
    float ballHeight = lerp(heights.x, heights.y, along);
    hold.level = times.x * exp(-_C3TreeShakeDecay * times.z * (1.0 - along)) * nearness * nearness *
        C3TreeShakeHeightReach(ballHeight, treeTop);
    return hold;
}

// How a tree's top answers the cannonballs near it, in model units at the
// reference height: pushed away from the ball's path, then ringing back
// and forth to rest. The push arrives later the further the tree stands,
// and a ball flying higher than the tree reaches passes it by.
float2 C3TreeShake(float2 root, float treeTop, float frequency, float2 wind)
{
    float2 push = 0.0;
    uint count = (uint)_C3TreeShakeCount;
    for (uint index = 0; index < count && index < C3_TREE_SHAKE_CAPACITY; index++)
    {
        C3TreeShakeHold hold = C3TreeShakeAt(index, root, treeTop);
        if (hold.level <= 0.0 || hold.age <= 0.0) continue;
        float gap = length(hold.away);
        float2 direction = gap > 0.25 ? hold.away / gap : wind;
        push += direction * (hold.level * sin(hold.age * frequency));
    }
    return C3TreeShakeCombine(push, _C3TreeShakeKnee);
}

#endif
