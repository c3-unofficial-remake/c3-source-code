// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_OBJECT_SKINNING_INCLUDED
#define C3_OBJECT_SKINNING_INCLUDED

// Match time of the presented client world (C3AnimationClock): it follows
// the server match speed and stands still while the match is paused.
float _C3AnimationTime;

float4 C3LoadBonePoseRow(uint rowIndex)
{
    uint textureWidth = max((uint)_C3AnimationInfo.w, 1u);
    uint2 coordinate = uint2(
        rowIndex % textureWidth,
        rowIndex / textureWidth);
    return _C3BonePoses.Load(int3(coordinate, 0));
}

void C3ResolveAnimationFrames(
    float4 animationState,
    out uint firstFrame,
    out uint secondFrame,
    out float blend)
{
    uint frameCount = max((uint)_C3AnimationInfo.x, 1u);
    uint clipStart = min(
        (uint)max(floor(animationState.y), 0.0),
        frameCount - 1u);
    uint requestedClipCount = animationState.w > 0.5
        ? max((uint)round(animationState.w), 1u)
        : frameCount;
    uint clipFrameCount = min(requestedClipCount, frameCount - clipStart);
    float intervalMilliseconds = max(_C3AnimationInfo.y, 1.0);
    float elapsedSeconds = max(_C3AnimationTime - animationState.x, 0.0) *
        abs(animationState.z);
    float frame = elapsedSeconds * 1000.0 / intervalMilliseconds;
    frame = animationState.z < 0.0
        ? min(frame, (float)(clipFrameCount - 1u))
        : frac(frame / clipFrameCount) * clipFrameCount;
    uint localFirstFrame = (uint)floor(frame);
    firstFrame = clipStart + localFirstFrame;
    secondFrame = animationState.z < 0.0
        ? clipStart + min(localFirstFrame + 1u, clipFrameCount - 1u)
        : clipStart + ((localFirstFrame + 1u) % clipFrameCount);
    blend = animationState.z < 0.0 &&
        localFirstFrame + 1u >= clipFrameCount
        ? 0.0
        : frac(frame);
}

void C3LoadAnimatedBonePose(
    uint boneIndex,
    uint boneCount,
    uint firstFrame,
    uint secondFrame,
    float frameBlend,
    out float4 row0,
    out float4 row1,
    out float4 row2)
{
    uint firstPose = (firstFrame * boneCount + boneIndex) * 3u;
    uint secondPose = (secondFrame * boneCount + boneIndex) * 3u;
    row0 = lerp(
        C3LoadBonePoseRow(firstPose),
        C3LoadBonePoseRow(secondPose),
        frameBlend);
    row1 = lerp(
        C3LoadBonePoseRow(firstPose + 1u),
        C3LoadBonePoseRow(secondPose + 1u),
        frameBlend);
    row2 = lerp(
        C3LoadBonePoseRow(firstPose + 2u),
        C3LoadBonePoseRow(secondPose + 2u),
        frameBlend);
}

// A morph vertex's position and normal in a frame: two rows per vertex,
// the position and the normal (C3ObjectSkinningData).
void C3LoadMorphVertex(
    uint vertexIndex,
    uint vertexCount,
    uint firstFrame,
    uint secondFrame,
    float frameBlend,
    out float3 position,
    out float3 normal)
{
    uint first = (firstFrame * vertexCount + vertexIndex) * 2u;
    uint second = (secondFrame * vertexCount + vertexIndex) * 2u;
    position = lerp(C3LoadBonePoseRow(first), C3LoadBonePoseRow(second), frameBlend).xyz;
    normal = lerp(C3LoadBonePoseRow(first + 1u), C3LoadBonePoseRow(second + 1u), frameBlend).xyz;
}

uint C3Hash(uint value)
{
    value ^= value >> 16;
    value *= 0x7feb352du;
    value ^= value >> 15;
    value *= 0x846ca68bu;
    value ^= value >> 16;
    return value;
}

float C3Random(uint seed, uint index)
{
    return (C3Hash(seed + index * 0x9e3779b9u) & 0xffffffu) / 16777216.0;
}

// A copy's own number, from where it stands (see C3PhasedAnimationState).
uint C3CopySeed()
{
    float2 origin = GetObjectToWorldMatrix()._m03_m23;
    return C3Hash((uint)(int)floor(origin.x * 8.0) * 73856093u ^ (uint)(int)floor(origin.y * 8.0) * 19349663u);
}

// A flying scenery object (_C3Flight, a mod's birds): it rises its height
// over where it stands and loops, at its speed, round a smooth closed path
// through its random points near there, facing along it. Its height, points
// and place on the loop come from where it stands, so every copy flies its
// own loop with no data of its own. The original turns toward each point at
// a fixed rate; a smooth path through them stands in for that.
#define C3_FLIGHT_POINTS 8
void C3Fly(inout float3 positionWS, inout float3 normalWS)
{
    if (_C3Flight.w <= 0.0)
    {
        return;
    }

    float3 origin = GetObjectToWorldMatrix()._m03_m13_m23;
    uint seed = C3CopySeed();
    uint count = min((uint)_C3FlightTrack.x + (uint)floor(C3Random(seed, 0u) * (_C3FlightTrack.y + 1.0)),
        (uint)C3_FLIGHT_POINTS);
    count = max(count, 3u);
    float2 points[C3_FLIGHT_POINTS];
    float lengths[C3_FLIGHT_POINTS];
    [unroll]
    for (uint index = 0u; index < C3_FLIGHT_POINTS; index++)
    {
        points[index] = origin.xz + (float2(C3Random(seed, 2u + index * 2u), C3Random(seed, 3u + index * 2u)) * 2.0 - 1.0) * _C3Flight.x;
    }

    float total = 0.0;
    [unroll]
    for (uint segment = 0u; segment < C3_FLIGHT_POINTS; segment++)
    {
        lengths[segment] = segment < count ? max(distance(points[segment], points[(segment + 1u) % count]), 0.01) : 0.0;
        total += lengths[segment];
    }

    float travelled = frac(_C3AnimationTime * _C3Flight.w / total + C3Random(seed, 1u)) * total;
    uint at = 0u;
    [unroll]
    for (uint step = 0u; step < C3_FLIGHT_POINTS; step++)
    {
        if (step + 1u < count && travelled > lengths[at])
        {
            travelled -= lengths[at];
            at++;
        }
    }

    float u = saturate(travelled / lengths[at]);
    float2 p0 = points[(at + count - 1u) % count];
    float2 p1 = points[at];
    float2 p2 = points[(at + 1u) % count];
    float2 p3 = points[(at + 2u) % count];
    float u2 = u * u;
    float u3 = u2 * u;
    float2 position = 0.5 * (2.0 * p1 + (p2 - p0) * u + (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * u2 +
        (3.0 * p1 - p0 - 3.0 * p2 + p3) * u3);
    float2 tangent = 0.5 * ((p2 - p0) + 2.0 * (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * u +
        3.0 * (3.0 * p1 - p0 - 3.0 * p2 + p3) * u2);

    // Turn the model from its standing front to the way it flies.
    float2 front = mul((float3x3)GetObjectToWorldMatrix(), _C3FlightForward.xyz).xz;
    float turn = atan2(tangent.y, tangent.x) - atan2(front.y, front.x);
    float s = sin(turn);
    float c = cos(turn);
    float2 offset = positionWS.xz - origin.xz;
    positionWS.xz = position + float2(offset.x * c - offset.y * s, offset.x * s + offset.y * c);
    positionWS.y += _C3Flight.y + C3Random(seed, 31u) * _C3Flight.z;
    normalWS.xz = float2(normalWS.x * c - normalWS.z * s, normalWS.x * s + normalWS.z * c);
}

// Whether a state plays the idle that has a sequence of steps
// (_C3AnimationSequence, C3ObjectSkinningData).
bool C3PlaysSequence(float4 animationState)
{
    return _C3AnimationSequence.y > 0.5 && animationState.z > 0.0 &&
        abs(animationState.y - _C3AnimationSequence.w) < 0.5;
}

// The idle as its cycle plays it: each step's clip its number of times,
// the whole looping. The steps play in the cycle's order, or, where the
// cycle plays them at random (_C3AnimationSequence.z negative), in an
// order each loop of each copy draws for itself from where the copy
// stands. A state playing the idle becomes the clip of the step it has
// reached, at the frame it is on.
#define C3_IDLE_STEPS 8
float4 C3SequencedAnimationState(float4 animationState)
{
    if (!C3PlaysSequence(animationState))
    {
        return animationState;
    }

    float interval = max(_C3AnimationInfo.y, 1.0) / 1000.0;
    float frames = max(_C3AnimationTime - animationState.x, 0.0) * animationState.z / interval;
    float total = max(abs(_C3AnimationSequence.z), 1.0);
    float loops = floor(frames / total);
    float at = frames - loops * total;
    uint first = (uint)_C3AnimationSequence.x;
    uint count = min((uint)_C3AnimationSequence.y, (uint)C3_IDLE_STEPS);
    uint order[C3_IDLE_STEPS];
    [unroll]
    for (uint slot = 0u; slot < C3_IDLE_STEPS; slot++)
    {
        order[slot] = slot;
    }

    if (_C3AnimationSequence.z < 0.0)
    {
        uint seed = C3Hash(C3CopySeed() ^ ((uint)loops * 0x85ebca6bu));
        [unroll]
        for (uint swap = C3_IDLE_STEPS - 1u; swap > 0u; swap--)
        {
            if (swap < count)
            {
                uint other = min((uint)floor(C3Random(seed, swap) * (swap + 1u)), swap);
                uint kept = order[swap];
                order[swap] = order[other];
                order[other] = kept;
            }
        }
    }

    float4 step = C3LoadBonePoseRow(first + order[0]);
    [loop]
    for (uint index = 0u; index < count; index++)
    {
        step = C3LoadBonePoseRow(first + order[index]);
        float length = step.y * step.z;
        if (at < length || index + 1u == count)
        {
            break;
        }

        at -= length;
    }

    float local = fmod(at, max(step.y, 1.0));
    return float4(_C3AnimationTime - local * interval / animationState.z, step.x, animationState.z, step.y);
}

// A loop started earlier by a random share of its clip where the material
// asks (_C3AnimationPhase, scenery), so a herd does not move in step. The
// share comes from the copy's position, so an entity and an instanced copy
// past the map's edge need no data of their own.
float4 C3PhasedAnimationState(float4 animationState)
{
    if (_C3AnimationPhase < 0.5 || animationState.z <= 0.0)
    {
        return animationState;
    }

    float2 origin = GetObjectToWorldMatrix()._m03_m23;
    uint hash = (uint)(int)floor(origin.x * 8.0) * 73856093u ^ (uint)(int)floor(origin.y * 8.0) * 19349663u;
    hash ^= hash >> 16;
    hash *= 0x7feb352du;
    hash ^= hash >> 15;
    hash *= 0x846ca68bu;
    hash ^= hash >> 16;
    float share = (hash & 0xffffffu) / 16777216.0;
    float frames = C3PlaysSequence(animationState) ? abs(_C3AnimationSequence.z) :
        animationState.w > 0.5 ? round(animationState.w) : max(_C3AnimationInfo.x, 1.0);
    animationState.x -= share * frames * max(_C3AnimationInfo.y, 1.0) / 1000.0 / animationState.z;
    return animationState;
}

void C3ApplyObjectSkinning(
    float3 sourcePosition,
    float3 sourceNormal,
    float4 boneIndices,
    float4 boneWeights,
    float4 animationState,
    float4 blendSource,
    float4 transition,
    out float3 position,
    out float3 normal)
{
    if (_C3SkinEnabled < 0.5)
    {
        position = sourcePosition;
        normal = sourceNormal;
        return;
    }

    animationState = C3SequencedAnimationState(C3PhasedAnimationState(animationState));
    blendSource = C3SequencedAnimationState(C3PhasedAnimationState(blendSource));
    uint firstFrame;
    uint secondFrame;
    float frameBlend;
    C3ResolveAnimationFrames(
        animationState,
        firstFrame,
        secondFrame,
        frameBlend);

    float transitionDuration = max(transition.y, 0.0);
    float sourceWeight = transitionDuration > 0.0
        ? saturate(1.0 - max(_C3AnimationTime - transition.x, 0.0) / transitionDuration)
        : 0.0;
    uint sourceFirstFrame = 0u;
    uint sourceSecondFrame = 0u;
    float sourceFrameBlend = 0.0;
    if (sourceWeight > 0.0)
    {
        C3ResolveAnimationFrames(
            blendSource,
            sourceFirstFrame,
            sourceSecondFrame,
            sourceFrameBlend);
    }

    // A morph model (_C3SkinEnabled 2) names its model vertex in the first
    // bone index and plays whole-mesh frames.
    if (_C3SkinEnabled > 1.5)
    {
        uint vertexCount = max((uint)_C3AnimationInfo.z, 1u);
        uint vertexIndex = (uint)(boneIndices.x + 0.5);
        C3LoadMorphVertex(vertexIndex, vertexCount, firstFrame, secondFrame, frameBlend, position, normal);
        if (sourceWeight > 0.0)
        {
            float3 sourceMorphPosition;
            float3 sourceMorphNormal;
            C3LoadMorphVertex(vertexIndex, vertexCount, sourceFirstFrame, sourceSecondFrame, sourceFrameBlend,
                sourceMorphPosition, sourceMorphNormal);
            position = lerp(position, sourceMorphPosition, sourceWeight);
            normal = lerp(normal, sourceMorphNormal, sourceWeight);
        }

        normal = dot(normal, normal) > 0.0 ? normalize(normal) : sourceNormal;
        return;
    }

    float4 sourcePoint = float4(sourcePosition, 1.0);
    float4 sourceVector = float4(sourceNormal, 0.0);
    uint boneCount = max((uint)_C3AnimationInfo.z, 1u);
    position = 0.0;
    normal = 0.0;
    float totalWeight = 0.0;
    [unroll]
    for (uint influence = 0u; influence < 4u; influence++)
    {
        float weight = boneWeights[influence];
        if (weight <= 0.0)
        {
            continue;
        }

        uint boneIndex = (uint)(boneIndices[influence] + 0.5);
        float4 row0;
        float4 row1;
        float4 row2;
        C3LoadAnimatedBonePose(
            boneIndex,
            boneCount,
            firstFrame,
            secondFrame,
            frameBlend,
            row0,
            row1,
            row2);
        if (sourceWeight > 0.0)
        {
            float4 sourceRow0;
            float4 sourceRow1;
            float4 sourceRow2;
            C3LoadAnimatedBonePose(
                boneIndex,
                boneCount,
                sourceFirstFrame,
                sourceSecondFrame,
                sourceFrameBlend,
                sourceRow0,
                sourceRow1,
                sourceRow2);
            row0 = lerp(row0, sourceRow0, sourceWeight);
            row1 = lerp(row1, sourceRow1, sourceWeight);
            row2 = lerp(row2, sourceRow2, sourceWeight);
        }
        position += float3(
            dot(row0, sourcePoint),
            dot(row1, sourcePoint),
            dot(row2, sourcePoint)) * weight;
        normal += float3(
            dot(row0, sourceVector),
            dot(row1, sourceVector),
            dot(row2, sourceVector)) * weight;
        totalWeight += weight;
    }

    if (totalWeight <= 0.0)
    {
        position = sourcePosition;
        normal = sourceNormal;
    }
}

// A corpse's death stages (C3CorpseStages) in _C3AnimationTime seconds.
// Fade: alpha 1 to 0.4 from x to y, 0.4 to 0 from z to w; zero for none.
float C3CorpseAlpha(float4 fade)
{
    if (fade.w <= 0.0)
    {
        return 1.0;
    }

    return _C3AnimationTime < fade.z
        ? lerp(1.0, 0.4, saturate((_C3AnimationTime - fade.x) / max(fade.y - fade.x, 0.001)))
        : lerp(0.4, 0.0, saturate((_C3AnimationTime - fade.z) / max(fade.w - fade.z, 0.001)));
}

// Sink: from x down y per second, at most z.
float C3CorpseSinkDepth(float4 sink)
{
    return min(max(_C3AnimationTime - sink.x, 0.0) * sink.y, sink.z);
}

#endif
