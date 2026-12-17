// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using UnityEngine;

namespace C3Water
{
    internal static class C3BitmapReader
    {
        // Whether a texture file is a bitmap, by its signature.
        public static bool IsBitmap(string path)
        {
            using System.IO.FileStream stream = System.IO.File.OpenRead(path);
            return stream.ReadByte() == 'B' && stream.ReadByte() == 'M';
        }

        public static Texture2D Read(string path, C3WaterTextureDefinition definition)
        {
            C3DecodedBitmap bitmap = C3Runtime.C3BitmapReader.ReadBmp(
                path,
                C3BitmapOrigin.BottomLeft);

            Color32[] pixels = new Color32[bitmap.Pixels.Length];
            for (int index = 0; index < pixels.Length; index++)
            {
                C3Rgba32 pixel = bitmap.Pixels[index];
                pixels[index] = new Color32(pixel.R, pixel.G, pixel.B, pixel.A);
            }

            Texture2D texture = new(
                bitmap.Width,
                bitmap.Height,
                TextureFormat.RGBA32,
                mipChain: true,
                linear: true)
            {
                name = definition.Name,
                filterMode = definition.FilterMode,
                wrapMode = definition.WrapMode,
                anisoLevel = definition.AnisoLevel
            };
            try
            {
                texture.SetPixels32(pixels);
                texture.Apply(updateMipmaps: true, makeNoLongerReadable: true);
                return texture;
            }
            catch
            {
                C3GeneratedObject.Destroy(texture);
                throw;
            }
        }
    }
}
