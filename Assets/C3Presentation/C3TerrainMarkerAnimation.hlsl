// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

Texture2D<float4> _C3MarkerVertices;
#ifdef UNITY_INSTANCING_ENABLED
UNITY_INSTANCING_BUFFER_START(C3Marker)
    UNITY_DEFINE_INSTANCED_PROP(float4, _C3MarkerState)
UNITY_INSTANCING_BUFFER_END(C3Marker)
#endif

void C3MarkerCorner(uint vertex, out float3 position, out float3 normal)
{
    #ifdef UNITY_INSTANCING_ENABLED
    float4 state = UNITY_ACCESS_INSTANCED_PROP(C3Marker, _C3MarkerState);
    #else
    float4 state = _C3MarkerState;
    #endif
    C3ApplyObjectSkinning(_C3MarkerVertices.Load(int3(0, vertex, 0)).xyz,
        _C3MarkerVertices.Load(int3(1, vertex, 0)).xyz,
        _C3MarkerVertices.Load(int3(2, vertex, 0)),
        _C3MarkerVertices.Load(int3(3, vertex, 0)),
        state, state, float4(0, 0, 0, 0), position, normal);
}

void C3AnimateMarker(float4 corners, float2 bary, inout float3 position, inout float3 normal)
{
    if (_C3MarkerSource < 0.5) return;
    float3 a, b, c, na, nb, nc;
    C3MarkerCorner((uint)corners.x, a, na);
    C3MarkerCorner((uint)corners.y, b, nb);
    C3MarkerCorner((uint)corners.z, c, nc);
    position = a + (b-a) * corners.w + (c-a) * bary.x;
    normal = na + (nb-na) * corners.w + (nc-na) * bary.x;
    float4x4 markerTransform = float4x4(_C3MarkerRow0, _C3MarkerRow1, _C3MarkerRow2, _C3MarkerRow3);
    position = mul(markerTransform, float4(position, 1)).xyz;
    position.y -= _C3MarkerFloor;
    normal = normalize(mul((float3x3)markerTransform, normal));
}
