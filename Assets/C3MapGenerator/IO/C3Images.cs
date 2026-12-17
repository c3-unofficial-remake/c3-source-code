// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Runtime;

namespace C3MapGenerator.IO
{
    public sealed class C3TgaImage
    {
        internal C3TgaImage(int width, int height, C3Rgba32[] pixels)
        {
            Width = width;
            Height = height;
            Pixels = pixels;
        }

        public int Width { get; }
        public int Height { get; }
        public C3Rgba32[] Pixels { get; }

        public C3Rgba32 Pixel(int x, int y)
        {
            if (x < 0 || x >= Width || y < 0 || y >= Height)
            {
                throw new IndexOutOfRangeException($"({x}, {y})");
            }

            return Pixels[y * Width + x];
        }
    }

    public static class C3ImageReader
    {
        public static C3TgaImage LoadTga(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 18)
            {
                throw new InvalidDataException($"short TGA header: {path}");
            }

            byte idLength = data[0];
            byte colorMapType = data[1];
            byte imageType = data[2];
            ushort width = ReadUInt16(data, 12);
            ushort height = ReadUInt16(data, 14);
            byte bitsPerPixel = data[16];
            byte descriptor = data[17];
            if (colorMapType != 0 || (imageType != 2 && imageType != 10) ||
                (bitsPerPixel != 24 && bitsPerPixel != 32))
            {
                throw new InvalidDataException(
                    $"unsupported TGA type={imageType} cmap={colorMapType} bpp={bitsPerPixel}: {path}");
            }

            int pixelSize = bitsPerPixel / 8;
            int pixelCount = checked(width * height);
            int position = 18 + idLength;
            C3Rgba32[] pixels = new C3Rgba32[pixelCount];
            if (imageType == 2)
            {
                int byteCount = checked(pixelCount * pixelSize);
                if (position < 0 || position > data.Length || data.Length - position < byteCount)
                {
                    throw new InvalidDataException($"short TGA pixel payload: {path}");
                }

                for (int index = 0; index < pixelCount; index++)
                {
                    pixels[index] = ReadPixel(data, position, pixelSize);
                    position += pixelSize;
                }
            }
            else
            {
                int written = 0;
                while (written < pixelCount)
                {
                    if (position >= data.Length)
                    {
                        throw new InvalidDataException($"short TGA RLE packet: {path}");
                    }

                    byte packet = data[position++];
                    int count = (packet & 0x7f) + 1;
                    if (count > pixelCount - written)
                    {
                        throw new InvalidDataException($"TGA RLE packet exceeded image size: {path}");
                    }

                    if ((packet & 0x80) != 0)
                    {
                        if (data.Length - position < pixelSize)
                        {
                            throw new InvalidDataException($"short TGA RLE pixel: {path}");
                        }

                        C3Rgba32 pixel = ReadPixel(data, position, pixelSize);
                        position += pixelSize;
                        for (int index = 0; index < count; index++)
                        {
                            pixels[written++] = pixel;
                        }
                    }
                    else
                    {
                        int byteCount = checked(count * pixelSize);
                        if (data.Length - position < byteCount)
                        {
                            throw new InvalidDataException($"short TGA raw packet: {path}");
                        }

                        for (int index = 0; index < count; index++)
                        {
                            pixels[written++] = ReadPixel(
                                data, position + index * pixelSize, pixelSize);
                        }

                        position += byteCount;
                    }
                }
            }

            // TGA stores rows bottom-to-top unless bit 5 is set, and stores
            // columns right-to-left when bit 4 is set. Orient the decoded
            // pixels in place instead of allocating another image.
            if ((descriptor & 0x20) == 0)
            {
                for (int row = 0; row < height / 2; row++)
                {
                    int first = row * width;
                    int last = (height - 1 - row) * width;
                    for (int column = 0; column < width; column++)
                    {
                        (pixels[first + column], pixels[last + column]) =
                            (pixels[last + column], pixels[first + column]);
                    }
                }
            }

            if ((descriptor & 0x10) != 0)
            {
                for (int row = 0; row < height; row++)
                {
                    Array.Reverse(pixels, row * width, width);
                }
            }

            return new C3TgaImage(width, height, pixels);
        }

        private static C3Rgba32 ReadPixel(byte[] data, int offset, int pixelSize)
        {
            return new C3Rgba32(
                data[offset + 2], data[offset + 1], data[offset],
                pixelSize == 4 ? data[offset + 3] : (byte)0);
        }

        private static ushort ReadUInt16(byte[] data, int offset)
        {
            return (ushort)(data[offset] | (data[offset + 1] << 8));
        }
    }
}
