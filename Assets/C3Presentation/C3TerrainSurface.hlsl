// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_TERRAIN_SURFACE_INCLUDED
#define C3_TERRAIN_SURFACE_INCLUDED
Texture2D<float> _C3SurfaceHeights;
Texture2D<float2> _C3SurfaceWaterBuckets;
StructuredBuffer<float4> _C3SurfaceWaterFields;
float4 _C3SurfaceSize;
float _C3SurfaceReady;
float _C3MarkerCameraEnabled;
float _C3MarkerToneGain;
#if defined(C3_MARKER_OVERLAY)
TEXTURE2D_X_FLOAT(_C3MarkerTerrainDepth);
#endif

// Overlay markers ignore object depth, but retain terrain occlusion.
void C3ClipMarker(float4 positionCS)
{
#if defined(C3_MARKER_OVERLAY)
    clip(_C3MarkerCameraEnabled - 0.5);
    float terrainDepth = LOAD_TEXTURE2D_X(_C3MarkerTerrainDepth, (uint2)positionCS.xy).r;
    #if UNITY_REVERSED_Z
        clip(positionCS.z - terrainDepth + 0.000001);
    #else
        clip(terrainDepth - positionCS.z + 0.000001);
    #endif
#endif
}
#ifndef C3_DRAPE_MATERIAL_BUFFER
float _C3Drape;
float _C3DrapeLift;
#endif

// Whether a point lies over the map the surface covers.
bool C3OnSurface(float2 world)
{
    return all(abs(world) <= _C3SurfaceSize.xy * 0.5 + 0.001);
}

float C3TerrainHeight(float2 world)
{
    float2 p = clamp(world + _C3SurfaceSize.xy * 0.5, 0, _C3SurfaceSize.xy);
    int2 cell = min((int2)floor(p), (int2)_C3SurfaceSize.xy - 1);
    float2 f = p - cell;
    float a = _C3SurfaceHeights.Load(int3(cell, 0));
    float b = _C3SurfaceHeights.Load(int3(cell + int2(1, 0), 0));
    float c = _C3SurfaceHeights.Load(int3(cell + int2(0, 1), 0));
    float d = _C3SurfaceHeights.Load(int3(cell + 1, 0));
    return f.x + f.y <= 1 ? a + f.x * (b-a) + f.y * (c-a)
        : d + (1-f.x) * (c-d) + (1-f.y) * (b-d);
}

// The depth a Landscape template's ghost (C3PatternTerrainGhost) draws a
// point at: where its ground or water lies under the real ground, the
// depth of the real ground the view ray meets first, lifted a little, so
// it draws over the terrain there and stays behind anything standing on
// it. A point over the ground keeps its own depth.
float C3GhostDepth(float3 world, float lift)
{
    float3 ray = world - _WorldSpaceCameraPos;
    float3 hit = world;
    if (_C3SurfaceReady > 0.5 && C3OnSurface(world.xz) && ray.y < -0.0001 &&
        C3TerrainHeight(world.xz) + lift > world.y)
    {
        // Where the ray rises to the ground's height under the last guess:
        // a few steps settle on a slope.
        [unroll]
        for (int step = 0; step < 4; step++)
            hit = world + ray * (C3TerrainHeight(hit.xz) + lift - world.y) / ray.y;
    }
    float4 clip = TransformWorldToHClip(hit);
    return clip.z / clip.w;
}

float C3SurfaceHeight(float2 world)
{
    float height = C3TerrainHeight(world);
    int2 bucket = clamp((int2)floor((world + _C3SurfaceSize.xy * 0.5) / 8),
        int2(0, 0), (int2)_C3SurfaceSize.zw - 1);
    uint2 range = (uint2)_C3SurfaceWaterBuckets.Load(int3(bucket, 0));
    for (uint i = 0; i < range.y; i++)
    {
        float4 rectangle = _C3SurfaceWaterFields[range.x + i * 2];
        if (all(world >= rectangle.xy) && all(world <= rectangle.zw))
            height = max(height, _C3SurfaceWaterFields[range.x + i * 2 + 1].x);
    }
    return height;
}

float3 C3DrapePosition(float3 world, float relief)
{
    if (_C3Drape > 0.5 && _C3SurfaceReady > 0.5)
        world.y = C3SurfaceHeight(world.xz) + _C3DrapeLift + relief;
    return world;
}

float3 C3DrapeNormal(float3 world, float3 normal)
{
    if (_C3Drape <= 0.5 || _C3SurfaceReady <= 0.5) return normal;
    world.xz = clamp(world.xz, -_C3SurfaceSize.xy * 0.5, _C3SurfaceSize.xy * 0.5);
    // Terrain normals use neighbours one metre away. Clamp both ends and
    // divide by their actual separation to keep map-edge slopes correct.
    float2 lower = max(world.xz - 1, -_C3SurfaceSize.xy * 0.5);
    float2 upper = min(world.xz + 1, _C3SurfaceSize.xy * 0.5);
    float dx = (C3SurfaceHeight(float2(upper.x, world.z)) -
        C3SurfaceHeight(float2(lower.x, world.z))) / max(upper.x - lower.x, 0.0001);
    float dz = (C3SurfaceHeight(float2(world.x, upper.y)) -
        C3SurfaceHeight(float2(world.x, lower.y))) / max(upper.y - lower.y, 0.0001);
    return normalize(float3(-dx, 1, -dz));
}
#endif
