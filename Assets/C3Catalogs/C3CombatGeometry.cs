// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3Gameplay
{
    public sealed class C3CombatGeometry
    {
        public C3CombatGeometry(float3 minimum, float3 maximum, float3[] triangles, C3CombatGeometry?[]? variants = null)
        {
            Variants = variants ?? Array.Empty<C3CombatGeometry?>();
            Minimum = minimum;
            Maximum = maximum;
            HitMinimum = minimum;
            HitMaximum = maximum;
            if (triangles.Length != 0)
            {
                HitMinimum = triangles[0];
                HitMaximum = triangles[0];
                foreach (float3 vertex in triangles)
                {
                    HitMinimum = math.min(HitMinimum, vertex);
                    HitMaximum = math.max(HitMaximum, vertex);
                }
            }
            Triangles = Array.AsReadOnly(triangles);
            GridDimensions = math.max(1, (int2)math.ceil((HitMaximum.xz - HitMinimum.xz) / C3CombatMeshGridBlob.CellSize));
            var cells = new List<int>[GridDimensions.x * GridDimensions.y];
            for (int triangle = 0; triangle < triangles.Length; triangle += 3)
            {
                float2 low = math.min(triangles[triangle].xz, math.min(triangles[triangle + 1].xz, triangles[triangle + 2].xz));
                float2 high = math.max(triangles[triangle].xz, math.max(triangles[triangle + 1].xz, triangles[triangle + 2].xz));
                int2 first = math.clamp((int2)math.floor((low - HitMinimum.xz) / C3CombatMeshGridBlob.CellSize), int2.zero, GridDimensions - 1);
                int2 last = math.clamp((int2)math.floor((high - HitMinimum.xz) / C3CombatMeshGridBlob.CellSize), int2.zero, GridDimensions - 1);
                for (int z = first.y; z <= last.y; z++)
                    for (int x = first.x; x <= last.x; x++)
                        (cells[z * GridDimensions.x + x] ??= new List<int>()).Add(triangle);
            }
            var ranges = new int2[cells.Length];
            var indices = new List<int>();
            for (int cell = 0; cell < cells.Length; cell++)
            {
                ranges[cell] = new int2(indices.Count, cells[cell]?.Count ?? 0);
                if (cells[cell] != null) indices.AddRange(cells[cell]);
            }
            TriangleCells = Array.AsReadOnly(ranges);
            CellTriangles = indices.AsReadOnly();
        }

        public IReadOnlyList<C3CombatGeometry?> Variants { get; }
        public float3 Minimum { get; }
        public float3 Maximum { get; }
        public float3 HitMinimum { get; }
        public float3 HitMaximum { get; }
        public IReadOnlyList<float3> Triangles { get; }
        public int2 GridDimensions { get; }
        public IReadOnlyList<int2> TriangleCells { get; }
        public IReadOnlyList<int> CellTriangles { get; }
    }
}
