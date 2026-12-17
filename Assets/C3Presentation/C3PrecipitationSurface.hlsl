// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3_PRECIPITATION_SURFACE_INCLUDED
#define C3_PRECIPITATION_SURFACE_INCLUDED
// What the weather's precipitation does to the water and the ground it
// falls on (C3PrecipitationSurface, set by C3PrecipitationSystem).

// x: the precipitation's strength, 0 to 1; y: how wet the ground under rain
// is, 0 to 1; z: the presented match time (s), wrapped to an hour.
float4 _C3PrecipSurface;
// Rain in red, snow in green, a texel a cell (C3PrecipitationSystem.Kinds);
// xy: its size in cells, centred on the map.
TEXTURE2D(_C3PrecipSurfaceKinds);
SAMPLER(sampler_C3PrecipSurfaceKinds);
float4 _C3PrecipSurfaceKindsSize;

// A rain ring's cell (m), how many rings a cell starts a second, how far a
// ring spreads within its cell, and how sharp its crest is.
static const float C3RippleCell = 0.55;
static const float C3RippleRate = 1.4;
static const float C3RippleSpread = 0.42;
static const float C3RippleCrest = 0.028;
// The share of cells ringing under the heaviest rain; lighter rain rings
// fewer still and fainter, as its square.
static const float C3RippleShare = 0.35;
// How much darker wet ground reads.
static const float C3WetDarkening = 0.28;
// A splash speckle's cell (m), and how many a cell throws a second.
static const float C3SplashCell = 0.35;
static const float C3SplashRate = 3.0;

float C3PrecipHash(float2 p)
{
    p = frac(p * float2(443.897, 441.423));
    p += dot(p, p.yx + 19.19);
    return frac((p.x + p.y) * p.x);
}

// How much of the precipitation over a point is rain, and how much snow.
float2 C3PrecipKindsAt(float2 world)
{
    if (_C3PrecipSurface.x <= 0.0 && _C3PrecipSurface.y <= 0.0) return float2(0.0, 0.0);
    float2 size = max(_C3PrecipSurfaceKindsSize.xy, float2(1.0, 1.0));
    float2 uv = float2((world.x + size.x * 0.5) / size.x, (size.y * 0.5 - world.y) / size.y);
    return SAMPLE_TEXTURE2D_LOD(_C3PrecipSurfaceKinds, sampler_C3PrecipSurfaceKinds, uv, 0).rg;
}

// Rain's rings on water at a point: xy, the slope they give the surface;
// z, how bright their crests read. A grid of cells in offset layers, each
// cell starting a ring in turn at its own phase, a cell's turn taken as
// often as the rain is strong: no particle per drop. Three layers keep
// the rings from lining up on the grid.
float3 C3RainRipples(float2 world)
{
    float rain = _C3PrecipSurface.x * C3PrecipKindsAt(world).r;
    float3 rings = float3(0.0, 0.0, 0.0);
    if (rain <= 0.001) return rings;
    [unroll]
    for (int layer = 0; layer < 3; layer++)
    {
        float2 p = world / C3RippleCell + layer * float2(0.33, 0.61);
        float2 cell = floor(p) + layer * 71.0;
        float2 inside = frac(p);
        float cycle = _C3PrecipSurface.z * C3RippleRate + C3PrecipHash(cell);
        float turn = floor(cycle);
        float age = cycle - turn;
        float shown = step(C3PrecipHash(cell + turn * 3.17), rain * rain * C3RippleShare) * rain;
        float2 centre = 0.3 + 0.4 * float2(C3PrecipHash(cell + turn), C3PrecipHash(cell - turn));
        float2 offset = inside - centre;
        float distance = length(offset);
        float crest = (distance - age * C3RippleSpread) / C3RippleCrest;
        float ring = exp(-crest * crest) * (1.0 - age) * (1.0 - age) * shown;
        rings.xy += offset / max(distance, 0.0001) * ring * -crest;
        rings.z += ring;
    }
    return rings;
}

// Rain on the ground at a point: wet ground darkens, and faint splashes
// speckle it while the rain falls.
half3 C3RainOnGround(half3 color, float2 world)
{
    float rain = C3PrecipKindsAt(world).r;
    if (rain <= 0.0) return color;
    color *= 1.0 - C3WetDarkening * _C3PrecipSurface.y * rain;
    float2 p = world / C3SplashCell;
    float2 cell = floor(p);
    float cycle = _C3PrecipSurface.z * C3SplashRate + C3PrecipHash(cell);
    float turn = floor(cycle);
    float age = cycle - turn;
    float shown = step(C3PrecipHash(cell + turn * 5.31), _C3PrecipSurface.x * rain * 0.6);
    float2 offset = frac(p) - (0.25 + 0.5 * float2(C3PrecipHash(cell + turn), C3PrecipHash(cell + turn + 9.0)));
    float splash = saturate(1.0 - length(offset) / (0.12 + 0.1 * age)) * (1.0 - age) * shown;
    return color + splash * 0.18 * (half3(0.82, 0.85, 0.9) - color);
}
#endif
