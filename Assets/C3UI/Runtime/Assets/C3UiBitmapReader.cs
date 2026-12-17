// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Runtime;
using UnityEngine;

namespace C3UI.Assets
{
    internal static class C3UiBitmapReader
    {
        public static Texture2D Read(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            // A bottom-up, uncompressed BMP holds a BGRA32 texture's rows in
            // its own order: 32-bit ones upload as they are, 24-bit ones gain an
            // opaque alpha. The general decode costs tens of milliseconds an
            // atlas, on the main thread as a screen first draws.
            int bits = data.Length >= 54 ? BitConverter.ToUInt16(data, 28) : 0;
            if (data.Length >= 54 && data[0] == 'B' && data[1] == 'M' && BitConverter.ToInt32(data, 14) >= 40 &&
                BitConverter.ToUInt16(data, 26) == 1 && bits is 24 or 32 && BitConverter.ToUInt32(data, 30) == 0)
            {
                int offset = BitConverter.ToInt32(data, 10);
                int width = BitConverter.ToInt32(data, 18);
                int height = BitConverter.ToInt32(data, 22);
                long stride = (width * (long)bits / 8 + 3) & ~3L;
                if (width > 0 && height > 0 && offset >= 0 && stride * height <= data.Length - offset)
                {
                    if (bits == 32)
                        return Upload(path, width, height, TextureFormat.BGRA32, texture => texture.SetPixelData(data, 0, offset));
                    var pixels = new byte[width * height * 4];
                    for (int row = 0, target = 0; row < height; row++)
                        for (int source = offset + row * (int)stride, end = source + width * 3; source < end; source += 3)
                        {
                            pixels[target++] = data[source];
                            pixels[target++] = data[source + 1];
                            pixels[target++] = data[source + 2];
                            pixels[target++] = byte.MaxValue;
                        }
                    return Upload(path, width, height, TextureFormat.BGRA32, texture => texture.SetPixelData(pixels, 0));
                }
            }
            return Decode(path);
        }

        private static Texture2D Decode(string path)
        {
            C3DecodedBitmap bitmap = C3BitmapReader.ReadBmp(
                path,
                C3BitmapOrigin.BottomLeft);
            Color32[] pixels = new Color32[bitmap.Pixels.Length];
            for (int index = 0; index < pixels.Length; index++)
            {
                C3Rgba32 pixel = bitmap.Pixels[index];
                pixels[index] = new Color32(pixel.R, pixel.G, pixel.B, pixel.A);
            }

            return Upload(path, bitmap.Width, bitmap.Height, TextureFormat.RGBA32,
                texture => texture.SetPixels32(pixels));
        }

        private static Texture2D Upload(string path, int width, int height, TextureFormat format, Action<Texture2D> fill)
        {
            Texture2D texture = C3GeneratedObject.Mark(new Texture2D(
                width,
                height,
                format,
                mipChain: false,
                linear: false)
            {
                name = $"C3 HUD {Path.GetFileNameWithoutExtension(path)}",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Repeat
            });
            try
            {
                fill(texture);
                texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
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
