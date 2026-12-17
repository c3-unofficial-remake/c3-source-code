// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Terrain;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Presentation
{
    // The client's terrain after a patch it applied (C3TerrainPatchQueue):
    // the shared heightmap, the GPU heights terrain, drapes and coast read,
    // the touched terrain chunks, the replicas' ground and the minimap, once
    // edits pause. Only the patch's rectangle and its normals' margin, the
    // painted cells, and the water chunks its new water changed.
    internal sealed class C3TerrainPatchPresentation : IDisposable
    {
        internal static readonly ProfilerMarker PatchMarker = new("C3.Editor.TerrainPatch.Present");
        private readonly C3TerrainPatchQueue queue;
        private readonly C3TerrainInstance terrain;
        private readonly C3EntitiesGraphicsWorldPresentation world;
        private readonly C3MinimapPresentation? minimap;
        private readonly Action? edited;
        private readonly C3Water.C3WaterInstance? water;

        public C3TerrainPatchPresentation(EntityManager entities, C3TerrainInstance terrain,
            C3EntitiesGraphicsWorldPresentation world, C3MinimapPresentation? minimap, Action? edited = null,
            C3Water.C3WaterInstance? water = null)
        {
            this.water = water;
            this.terrain = terrain;
            this.world = world;
            this.minimap = minimap;
            this.edited = edited;
            queue = C3TerrainPatchQueue.Of(entities);
            queue.Subscribe(Apply);
        }

        private void Apply(C3TerrainPatch patch)
        {
            using var scope = PatchMarker.Auto();
            C3Heightmap heightmap = terrain.Heightmap;
            if (patch.Heights.Length != 0)
            {
                heightmap.SetHeights(patch.Vertex.x, patch.Vertex.y, patch.Vertices.x, patch.Vertices.y, patch.Heights);
                water?.Surface?.SetHeights(heightmap, patch.Vertex.x, patch.Vertex.y, patch.Vertices.x, patch.Vertices.y);
                if (patch.Water == null && water != null &&
                    water.RefreshShore(patch.Vertex.x, patch.Vertex.y, patch.Vertices.x, patch.Vertices.y))
                    world.WaterPatched(water, Array.Empty<UnityEngine.Mesh>());
                Present(patch, terrain.RebuildArea(patch.Vertex.x, patch.Vertex.y, patch.Vertex.x + patch.Vertices.x - 1,
                    patch.Vertex.y + patch.Vertices.y - 1));
            }
            if (patch.Materials.Length != 0)
            {
                var materials = new List<C3TerrainCell>(patch.Materials.Length);
                bool seasons = false;
                for (int x = 0; x < patch.Painted.x; x++)
                    for (int y = 0; y < patch.Painted.y; y++)
                    {
                        C3TerrainCell cell = patch.Materials[x * patch.Painted.y + y].Terrain();
                        seasons |= heightmap.BaseCell(patch.Cell.x + x, patch.Cell.y + y).Season != cell.Season;
                        heightmap.SetBaseCell(patch.Cell.x + x, patch.Cell.y + y, cell);
                        materials.Add(cell);
                    }
                terrain.UseMaterials(materials);
                // The cells' vertices, in data coordinates (rows from the south).
                Present(patch, terrain.RebuildArea(patch.Cell.x, heightmap.Height - patch.Cell.y - patch.Painted.y,
                    patch.Cell.x + patch.Painted.x, heightmap.Height - patch.Cell.y));
                // The cells in Unity metres, rows from the north.
                if (seasons)
                    world.SeasonsPatched(heightmap,
                        new float2(patch.Cell.x - heightmap.Width * 0.5f, heightmap.Height * 0.5f - patch.Cell.y - patch.Painted.y),
                        new float2(patch.Cell.x + patch.Painted.x - heightmap.Width * 0.5f, heightmap.Height * 0.5f - patch.Cell.y));
            }
            if (patch.Water != null && water != null)
                world.WaterPatched(water, water.SetFields(C3PresentationAttachment.WaterFields(patch.Water)));
            if (minimap != null) minimap.TerrainEdited();
            edited?.Invoke();
        }

        private void Present(in C3TerrainPatch patch, List<(int Chunk, UnityEngine.Mesh? Old)> rebuilt)
        {
            world.TerrainPatched(patch, terrain, rebuilt);
            foreach ((int _, UnityEngine.Mesh? old) in rebuilt)
                if (old != null) C3Runtime.C3GeneratedObject.Destroy(old);
        }

        public void Dispose() => queue.Unsubscribe(Apply);
    }
}
