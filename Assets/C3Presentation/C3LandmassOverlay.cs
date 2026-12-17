// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Navigation;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    // The editor's landmass view: the open land tinted on the ground, a
    // colour per region a land unit can walk across. One texel a cell,
    // which the terrain shader samples by world position
    // (C3EditorOverlay.hlsl), so the camera costs nothing: the texture is
    // refilled only when the regions or the tags change.
    internal sealed class C3LandmassOverlay : IDisposable
    {
        private static readonly Unity.Profiling.ProfilerMarker FillMarker = new("C3.Editor.LandmassOverlay");
        private static readonly int TextureId = Shader.PropertyToID("_C3EditorOverlay");
        private static readonly int RectId = Shader.PropertyToID("_C3EditorOverlayRect");
        private static readonly int EnabledId = Shader.PropertyToID("_C3EditorOverlayEnabled");

        private Texture2D? texture;
        private Color32[] texels = Array.Empty<Color32>();
        private (ulong, int) filled;
        internal Bounds Bounds { get; private set; }
        internal int LastDrawFrame { get; private set; } = -1;

        public void Draw(World world)
        {
            EntityManager entities = world.EntityManager;
            using EntityQuery maps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            if (!maps.TryGetSingleton(out C3NavigationMap navigation)) return;
            ref C3NavigationMapBlob map = ref navigation.Blob.Value;
            if (!C3NavigationTopologyQueries.TryGetSnapshot(entities, out C3NavigationTopologySnapshot topology)) return;
            var key = (topology.Revision, C3TerrainPatchQueue.Of(entities).Applied);
            if (texture == null || texture.width != map.Width || texture.height != map.Height || !key.Equals(filled))
            {
                filled = key;
                Fill(ref map, topology);
            }
            Shader.SetGlobalFloat(EnabledId, 1f);
            LastDrawFrame = Time.frameCount;
        }

        public void Hide() => Shader.SetGlobalFloat(EnabledId, 0f);

        // Texels run west to east and south to north, whichever way the map's rows run.
        private void Fill(ref C3NavigationMapBlob map, C3NavigationTopologySnapshot topology)
        {
            using var scope = FillMarker.Auto();
            if (texture == null || texture.width != map.Width || texture.height != map.Height)
            {
                if (texture != null) UnityEngine.Object.Destroy(texture);
                texture = new Texture2D(map.Width, map.Height, TextureFormat.RGBA32, false, linear: true)
                    { name = "C3 Landmass", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                texels = new Color32[map.Width * map.Height];
            }
            float3 first = C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(0, 0));
            float3 last = C3NavigationMapQueries.CellToWorld(ref map, new C3NavigationCell(map.Width - 1, map.Height - 1));
            float2 low = math.min(first.xz, last.xz) - map.CellSize * 0.5f;
            bool southward = last.z < first.z;
            for (int row = 0; row < map.Height; row++)
            {
                int line = (southward ? map.Height - 1 - row : row) * map.Width;
                for (int column = 0; column < map.Width; column++)
                {
                    int index = row * map.Width + column;
                    Color32 color = default;
                    if (C3NavigationTraversalProfiles.Land.CanEnterTag(map.Tags[index]) &&
                        (uint)topology.ZoneByCell[index] < (uint)topology.RegionByZone.Length &&
                        topology.RegionByZone[topology.ZoneByCell[index]] is var region and >= 0)
                        color = Region(region);
                    texels[line + column] = color;
                }
            }
            texture.SetPixels32(texels);
            texture.Apply(false);
            float2 size = new float2(map.Width, map.Height) * map.CellSize;
            Bounds = new Bounds(new Vector3(low.x + size.x * 0.5f, 0, low.y + size.y * 0.5f), new Vector3(size.x, 0, size.y));
            Shader.SetGlobalTexture(TextureId, texture);
            Shader.SetGlobalVector(RectId, new Vector4(low.x, low.y, 1f / size.x, 1f / size.y));
        }

        // A hue per region, spread by the golden ratio so neighbours differ,
        // from yellow to cyan.
        private static Color32 Region(int region)
        {
            Color color = Color.HSVToRGB(0.12f + region * 0.618034f % 1f * 0.4f, 0.75f, 1f);
            color.a = 0.35f;
            return color;
        }

        public void Dispose()
        {
            Hide();
            if (texture != null) UnityEngine.Object.Destroy(texture);
        }
    }
}
