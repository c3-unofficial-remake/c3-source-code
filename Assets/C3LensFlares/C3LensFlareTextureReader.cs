// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.IO;
using C3Runtime;
using StbImageSharp;
using UnityEngine;

namespace C3LensFlares
{
    internal static class C3LensFlareTextureReader
    {
        public static Texture2D Read(string path)
        {
            StbImage.stbi_set_flip_vertically_on_load_thread(1);
            ImageResult image;
            using (FileStream stream = File.OpenRead(path))
            {
                image = ImageResult.FromStream(
                    stream,
                    ColorComponents.RedGreenBlueAlpha);
            }

            PremultiplyAlpha(image.Data);
            Texture2D texture = new(
                image.Width,
                image.Height,
                TextureFormat.RGBA32,
                mipChain: true,
                linear: true)
            {
                name = Path.GetFileNameWithoutExtension(path),
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 1
            };
            try
            {
                texture.SetPixelData(image.Data, mipLevel: 0);
                texture.Apply(updateMipmaps: true, makeNoLongerReadable: true);
                return texture;
            }
            catch
            {
                C3GeneratedObject.Destroy(texture);
                throw;
            }
        }

        private static void PremultiplyAlpha(byte[] pixels)
        {
            for (int index = 0; index < pixels.Length; index += 4)
            {
                int alpha = pixels[index + 3];
                pixels[index] = (byte)((pixels[index] * alpha + 127) / 255);
                pixels[index + 1] = (byte)((pixels[index + 1] * alpha + 127) / 255);
                pixels[index + 2] = (byte)((pixels[index + 2] * alpha + 127) / 255);
            }
        }
    }
}
