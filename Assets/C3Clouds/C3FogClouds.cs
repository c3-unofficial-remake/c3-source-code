// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Runtime;
using Unity.Mathematics;
using UnityEngine;

namespace C3Clouds
{
    // The fog of war's clouds (C3Tone.shader): two of the original's cloud
    // sprites, tiled in drifting layers along the map's wind.
    public sealed class C3FogClouds
    {
        private static readonly int SoftId = Shader.PropertyToID("_C3FogCloudSoft");
        private static readonly int VolumeId = Shader.PropertyToID("_C3FogCloudVolume");
        private static readonly int OffsetId = Shader.PropertyToID("_C3FogCloudOffset");

        private readonly Texture2D soft;
        private readonly Texture2D volume;

        private C3FogClouds(Texture2D soft, Texture2D volume)
        {
            this.soft = soft;
            this.volume = volume;
        }

        // Null where the device cannot sample the original's DXT5 textures (a
        // batch run without graphics) or the install lacks them; the fog
        // stays black there.
        public static C3FogClouds? Bind(string gameRoot)
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.DXT5)) return null;
            Texture2D? soft = null;
            Texture2D volume;
            try
            {
                C3CloudCatalog catalog = C3CloudCatalog.Load(gameRoot);
                C3Assets.C3AssetSet assets = C3Assets.C3AssetSet.ForGameRoot(gameRoot);
                soft = Read(gameRoot, catalog, assets.NamedValue("fog cloud soft"));
                volume = Read(gameRoot, catalog, assets.NamedValue("fog cloud volume"));
            }
            catch (Exception exception) when (exception is IOException or KeyNotFoundException or InvalidDataException)
            {
                if (soft != null) C3GeneratedObject.Destroy(soft);
                Debug.LogWarning($"Fog clouds need the original's cloud textures; the fog stays black. {exception.Message}");
                return null;
            }

            Shader.SetGlobalTexture(SoftId, soft);
            Shader.SetGlobalTexture(VolumeId, volume);
            Shader.SetGlobalVector(OffsetId, Vector4.zero);
            return new C3FogClouds(soft, volume);
        }

        public void Present(double2 offset) =>
            Shader.SetGlobalVector(OffsetId, new Vector4((float)offset.x, (float)offset.y, 0f, 0f));

        public void Destroy()
        {
            // A newer match may have bound its own already. The bound soft
            // texture is what turns the clouds on (C3ToneRendererFeature.FogCloudsShown).
            if (Shader.GetGlobalTexture(SoftId) == soft)
            {
                Shader.SetGlobalTexture(SoftId, null);
                Shader.SetGlobalTexture(VolumeId, null);
            }
            C3GeneratedObject.Destroy(soft);
            C3GeneratedObject.Destroy(volume);
        }

        private static Texture2D Read(string gameRoot, C3CloudCatalog catalog, string material)
        {
            C3CloudMaterialDefinition definition = catalog.Materials[material];
            Texture2D texture = C3CloudTextureReader.Read(
                C3FileResolver.Existing(gameRoot, definition.TexturePath),
                definition);
            C3GeneratedObject.Mark(texture);
            return texture;
        }
    }
}
