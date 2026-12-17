// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // The ground a Landscape template would set, as its ghost: the cells it
    // changes built as the terrain builds its chunks
    // (C3TerrainBuilder.BuildChunkMeshData) from the ground with the
    // template's heights and tiles written over their rectangle for the build
    // and put back, drawn with the terrain's own material in
    // its ghost variant (C3TerrainLayers.shader, C3_TERRAIN_GHOST): its new
    // tiles at half opacity, fading out over the border cells, open where
    // its deposits will cut their holes (C3DepositTerrainSystem's cutouts,
    // through which their pits show). Ground it lowers lies under the real
    // ground: the ghost draws it at the real ground's depth (C3GhostDepth),
    // over the terrain and behind what stands on it. A lake's ghost carries
    // the water its placement floods (C3TerrainEditAuthority.LakeCells, asked
    // with the template's ground), drawn with the map's water material in its
    // ghost variant (C3Water.shader, C3_WATER_GHOST) over the template's
    // ground, see-through. Built again only when the template, its pose or the map changes.
    internal sealed class C3PatternTerrainGhost
    {
        private const float Opacity = 0.5f, Lift = 0.03f;
        // Its water nearer opaque: at the ground's half it reads paler than
        // the placed lake's blue.
        private const float WaterOpacity = 0.75f;
        // The cells over which its ground fades in from the edge of what it changes.
        private const int Fade = 4;
        private readonly GameObject root;
        private readonly MeshFilter filter;
        private readonly MeshRenderer renderer;
        private Mesh? mesh;
        private Material? material;
        private Texture2D? mask;
        private object? shown;
        private readonly GameObject waterRoot;
        private readonly MeshFilter waterFilter;
        private readonly MeshRenderer waterRenderer;
        private Mesh? waterMesh;
        private Material? waterMaterial;
        // The camera whose reflection takes in its water.
        private Camera? waterCamera;
        // The chunk builder's vertex normals, kept for the next build.
        private Vector3[] normals = Array.Empty<Vector3>();

        public C3PatternTerrainGhost()
        {
            root = new GameObject("C3 Pattern Terrain Ghost");
            filter = root.AddComponent<MeshFilter>();
            renderer = root.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            root.transform.position = new Vector3(0f, Lift, 0f);
            waterRoot = new GameObject("C3 Pattern Water Ghost");
            waterRoot.transform.SetParent(root.transform, false);
            waterFilter = waterRoot.AddComponent<MeshFilter>();
            waterRenderer = waterRoot.AddComponent<MeshRenderer>();
            waterRenderer.shadowCastingMode = ShadowCastingMode.Off;
            waterRenderer.receiveShadows = false;
            C3GeneratedObject.MarkHierarchy(root);
            root.SetActive(false);
        }

        // The ghost for this key; the regions are read only when it changes.
        public void Show(Camera camera, object key, Func<List<C3TerrainPatch>?> regions, C3TerrainInstance terrain,
            Func<List<(int[] Corners, byte Hole)>> holes, Func<(HashSet<int2> Bed, float Ground)?> lake, C3Water.C3WaterInstance? water)
        {
            if (!Equals(key, shown))
            {
                shown = key;
                Build(regions(), terrain, holes(), lake(), water);
            }
            root.SetActive(mesh != null);
            if (waterCamera != null && waterCamera != camera) C3Rendering.C3ToneRendererFeature.SetPreviewWater(waterCamera, null);
            waterCamera = camera;
            C3Rendering.C3ToneRendererFeature.SetPreviewWater(camera, mesh != null ? waterMesh : null);
        }

        public void Hide()
        {
            shown = null;
            HideWater();
            root.SetActive(false);
        }

        private void HideWater()
        {
            if (waterCamera != null) C3Rendering.C3ToneRendererFeature.SetPreviewWater(waterCamera, null);
            waterCamera = null;
        }

        public void Destroy()
        {
            C3GeneratedObject.Destroy(root);
            HideWater();
            Clear();
            if (material != null) C3GeneratedObject.Destroy(material);
            if (waterMaterial != null) C3GeneratedObject.Destroy(waterMaterial);
        }

        private void Clear()
        {
            if (mesh != null) C3GeneratedObject.Destroy(mesh);
            if (mask != null) C3GeneratedObject.Destroy(mask);
            if (waterMesh != null) C3GeneratedObject.Destroy(waterMesh);
            mesh = null;
            mask = null;
            waterMesh = null;
            if (waterRoot != null) waterRoot.SetActive(false);
        }

        // The deposit corners the last ghost left open.
        internal int Holes { get; private set; }
        // Counts the ghost's builds: what it shows changed.
        internal int Builds { get; private set; }
        // Whether the last ghost lowers ground, and the cells its water floods.
        internal bool Lowers { get; private set; }
        internal IReadOnlyList<int2> Flooded { get; private set; } = Array.Empty<int2>();

        private void Build(List<C3TerrainPatch>? regions, C3TerrainInstance terrain, List<(int[] Corners, byte Hole)> holes,
            (HashSet<int2> Bed, float Ground)? lake, C3Water.C3WaterInstance? water)
        {
            Clear();
            Builds++;
            Holes = 0;
            Flooded = Array.Empty<int2>();
            Lowers = false;
            if (regions == null) return;
            C3Heightmap ground = terrain.Heightmap;
            int width = ground.Width, height = ground.Height;
            // The cells the regions reach, rows from the north, as chunks count them.
            int2 low = int.MaxValue, high = int.MinValue;
            var painted = new List<C3TerrainCell>();
            foreach (C3TerrainPatch region in regions)
            {
                if (region.Heights.Length != 0)
                {
                    // Vertices x..x+n, z from the south, touch cells x-1..x+n-1 and rows from the north the same way.
                    low = math.min(low, new int2(region.Vertex.x - 1, height - region.Vertex.y - region.Vertices.y));
                    high = math.max(high, new int2(region.Vertex.x + region.Vertices.x - 1, height - region.Vertex.y));
                }
                if (region.Materials.Length != 0)
                {
                    low = math.min(low, region.Cell);
                    high = math.max(high, region.Cell + region.Painted - 1);
                    foreach (WorldTerrainCell cell in region.Materials) painted.Add(cell.Terrain());
                }
            }
            if (math.any(high < low)) return;
            low = math.max(low, 0);
            high = math.min(high, new int2(width, height) - 1);
            // The chunk builder's index buffer is 16-bit: four vertices a cell.
            int2 cells = math.min(high - low + 1, new int2(127, 127));
            terrain.UseMaterials(painted);
            // The template's ground in the terrain's own map for the build, and
            // back: only its rectangle is kept aside and written.
            float[] samples = ground.HeightSamples;
            var heightsKept = new List<(int Index, float Value)>();
            var cellsKept = new List<(int2 Cell, C3TerrainCell Value)>();
            var changed = new HashSet<int2>();
            foreach (C3TerrainPatch region in regions)
            {
                for (int x = 0; x < region.Vertices.x; x++)
                    for (int z = 0; z < region.Vertices.y; z++)
                    {
                        int index = (region.Vertex.x + x) * (height + 1) + region.Vertex.y + z;
                        float next = region.Heights[x * region.Vertices.y + z];
                        if (samples[index] == next) continue;
                        Lowers |= next < samples[index];
                        heightsKept.Add((index, samples[index]));
                        samples[index] = next;
                        // The four cells around the vertex, rows from the north.
                        int column = region.Vertex.x + x, row = height - region.Vertex.y - z;
                        for (int dx = -1; dx <= 0; dx++)
                            for (int dy = -1; dy <= 0; dy++) changed.Add(new int2(column + dx, row + dy));
                    }
                for (int x = 0; x < region.Painted.x; x++)
                    for (int y = 0; y < region.Painted.y; y++)
                    {
                        WorldTerrainCell cell = region.Materials[x * region.Painted.y + y];
                        int2 at = region.Cell + new int2(x, y);
                        C3TerrainCell now = ground.BaseCell(at.x, at.y);
                        if (now.Material0 == cell.Material0 && now.Material1 == cell.Material1 && now.Material2 == cell.Material2 &&
                            now.Material3 == cell.Material3 && now.Season == cell.Season) continue;
                        cellsKept.Add((at, now));
                        ground.SetBaseCell(at.x, at.y, cell.Terrain());
                        changed.Add(at);
                    }
            }
            // The deposits' cutouts, as placed deposits cut the ground.
            var opened = new List<int>();
            foreach ((int[] corners, byte hole) in holes)
                foreach (int corner in corners)
                    if (ground.DepositHoles.TryAdd(corner, (1, hole)))
                    {
                        opened.Add(corner);
                        changed.Add(new int2(corner / 4 / height, corner / 4 % height));
                    }
            Holes = opened.Count;
            C3TerrainBuilder.ChunkMeshData data;
            List<int2> flooded = new();
            float level = 0f;
            // Each flooded cell's corners: the ground the template sets there.
            var beds = new List<Vector2>();
            try
            {
                if (lake is { } reach)
                {
                    (flooded, level) = C3World.C3TerrainEditAuthority.LakeCells(reach.Bed, reach.Ground,
                        vertex => samples[math.clamp(vertex.x, 0, width) * (height + 1) + math.clamp(vertex.y, 0, height)]);
                    foreach (int2 cell in flooded)
                        for (int corner = 0; corner < 4; corner++)
                        {
                            int2 vertex = cell + new int2(corner & 1, 1 - (corner >> 1));
                            beds.Add(new Vector2(samples[vertex.x * (height + 1) + vertex.y], 0f));
                        }
                }
                if (normals.Length != (width + 1) * (height + 1)) normals = new Vector3[(width + 1) * (height + 1)];
                for (int z = math.max(height - low.y - cells.y - 1, 0); z <= math.min(height - low.y + 1, height); z++)
                    C3TerrainBuilder.CalculateHeightNormals(ground, normals, z, math.max(low.x - 1, 0), math.min(low.x + cells.x + 1, width));
                data = C3TerrainBuilder.BuildChunkMeshData(ground, normals, terrain.Registry, terrain.TextureSet.DiffuseIndices,
                    terrain.TextureSet.AlphaIndices, low.x, low.x + cells.x, low.y, low.y + cells.y, CancellationToken.None);
            }
            finally
            {
                foreach ((int index, float value) in heightsKept) samples[index] = value;
                foreach ((int2 at, C3TerrainCell value) in cellsKept) ground.SetBaseCell(at.x, at.y, value);
                foreach (int corner in opened) ground.DepositHoles.Remove(corner);
            }
            if (changed.Count == 0) return;
            mesh = C3GeneratedObject.Mark(C3TerrainBuilder.UploadChunkMesh(data));
            filter.sharedMesh = mesh;
            // Each cell's opacity, fading in over Fade cells from the edge of
            // what changes (a template's tiles often cover a stepped
            // rectangle), by distance to the nearest unchanged cell; the
            // texture filters between.
            mask = C3GeneratedObject.Mark(new Texture2D(cells.x, cells.y, TextureFormat.Alpha8, false)
                { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp });
            var alpha = new byte[cells.x * cells.y];
            for (int x = 0; x < cells.x; x++)
                for (int y = 0; y < cells.y; y++)
                {
                    int2 cell = low + new int2(x, y);
                    if (!changed.Contains(cell)) continue;
                    float nearest = Fade;
                    for (int dx = -Fade; dx <= Fade; dx++)
                        for (int dy = -Fade; dy <= Fade; dy++)
                            if (!changed.Contains(cell + new int2(dx, dy)))
                                nearest = math.min(nearest, math.length(new float2(dx, dy)));
                    alpha[(cells.y - 1 - y) * cells.x + x] = (byte)(255 * math.smoothstep(0f, Fade, nearest - .5f));
                }
            mask.SetPixelData(alpha, 0);
            mask.Apply();
            if (material == null)
            {
                material = C3GeneratedObject.Mark(new Material(terrain.Material) { name = "C3 Pattern Terrain Ghost" });
                material.EnableKeyword("C3_TERRAIN_GHOST");
                material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                material.SetFloat("_ZWrite", 0f);
                material.SetFloat("_C3GhostAlpha", Opacity);
                material.renderQueue = (int)RenderQueue.Transparent;
            }
            // The terrain's textures as they are now: a new tile reloads them (UseMaterials).
            material.SetTexture("_DiffuseTextures", terrain.Material.GetTexture("_DiffuseTextures"));
            material.SetTexture("_AlphaTextures", terrain.Material.GetTexture("_AlphaTextures"));
            material.SetTexture("_C3GhostMask", mask);
            // World x and z of the masked cells' south-west corner, and their size.
            material.SetVector("_C3GhostRect", new Vector4(low.x - width * 0.5f, height * 0.5f - low.y - cells.y, cells.x, cells.y));
            renderer.sharedMaterial = material;
            if (flooded.Count != 0 && water?.Material is { } surface) BuildWater(flooded, beds, level, ground, water, surface);
        }

        // A quad a flooded cell at the lake's level, as the water draws its
        // fields (C3WaterBuilder), over the ground ghost; its corners carry
        // the ground under them, so its shore fades out where the ground
        // rises through the level, as the water's own does over its ground.
        private void BuildWater(List<int2> flooded, List<Vector2> beds, float level, C3Heightmap ground, C3Water.C3WaterInstance water,
            Material surface)
        {
            float y = level + water.SurfaceOffset - Lift;
            var vertices = new List<Vector3>(flooded.Count * 4);
            var uvs = new List<Vector2>(flooded.Count * 4);
            var triangles = new List<int>(flooded.Count * 6);
            foreach (int2 cell in flooded)
            {
                int first = vertices.Count;
                for (int corner = 0; corner < 4; corner++)
                {
                    // Its corners as the water's quads run (C3WaterBuilder): north-west first.
                    float2 at = cell + new float2(corner & 1, 1 - (corner >> 1));
                    vertices.Add(new Vector3(at.x - ground.Width * 0.5f, y, at.y - ground.Height * 0.5f));
                    uvs.Add(new Vector2(at.x / ground.Width, at.y / ground.Height));
                }
                triangles.AddRange(new[] { first, first + 1, first + 2, first + 1, first + 3, first + 2 });
            }
            waterMesh = C3GeneratedObject.Mark(new Mesh { name = "C3 Pattern Water Ghost", indexFormat = IndexFormat.UInt32 });
            waterMesh.SetVertices(vertices);
            waterMesh.SetUVs(0, uvs);
            waterMesh.SetUVs(1, beds);
            waterMesh.SetTriangles(triangles, 0, calculateBounds: true);
            waterFilter.sharedMesh = waterMesh;
            if (waterMaterial == null)
            {
                waterMaterial = C3GeneratedObject.Mark(new Material(surface) { name = "C3 Pattern Water Ghost" });
                waterMaterial.EnableKeyword("C3_WATER_GHOST");
                waterMaterial.SetFloat("_C3GhostAlpha", WaterOpacity);
                waterMaterial.renderQueue = (int)RenderQueue.Transparent + 1;
            }
            waterRenderer.sharedMaterial = waterMaterial;
            waterRoot.SetActive(true);
            Flooded = flooded;
        }
    }
}
