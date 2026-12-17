// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;

namespace C3Runtime
{
    public enum C3BitmapOrigin
    {
        TopLeft,
        BottomLeft,
    }

    public readonly struct C3Rgba32
    {
        public C3Rgba32(byte red, byte green, byte blue, byte alpha)
        {
            R = red;
            G = green;
            B = blue;
            A = alpha;
        }

        public byte R { get; }
        public byte G { get; }
        public byte B { get; }
        public byte A { get; }
    }

    public sealed class C3DecodedBitmap
    {
        internal C3DecodedBitmap(int width, int height, ushort bitsPerPixel, C3Rgba32[] pixels)
        {
            Width = width;
            Height = height;
            BitsPerPixel = bitsPerPixel;
            Pixels = pixels;
        }

        public int Width { get; }
        public int Height { get; }
        public ushort BitsPerPixel { get; }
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

    /// <summary>Decodes uncompressed 8-bit indexed, 24-bit BGR, or 32-bit BGRA BMP files.</summary>
    public static class C3BitmapReader
    {
        public static C3DecodedBitmap ReadBmp(
            string path,
            C3BitmapOrigin origin = C3BitmapOrigin.TopLeft)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 54 || data[0] != (byte)'B' || data[1] != (byte)'M')
            {
                throw new InvalidDataException($"unsupported BMP header: {path}");
            }

            int pixelOffset = ReadInt32(data, 10);
            int dibSize = ReadInt32(data, 14);
            if (dibSize < 40)
            {
                throw new InvalidDataException($"unsupported BMP DIB header: {path}");
            }

            int width = ReadInt32(data, 18);
            int storedHeight = ReadInt32(data, 22);
            ushort planes = ReadUInt16(data, 26);
            ushort bitsPerPixel = ReadUInt16(data, 28);
            uint compression = ReadUInt32(data, 30);
            if (width <= 0 || storedHeight == 0 || storedHeight == int.MinValue ||
                planes != 1 || bitsPerPixel is not (8 or 24 or 32) || compression != 0)
            {
                throw new InvalidDataException(
                    $"expected an uncompressed 8-bit, 24-bit, or 32-bit BMP: {path}");
            }

            int height = Math.Abs(storedHeight);
            int bytesPerPixel = bitsPerPixel / 8;
            int rowStride;
            int pixelSize;
            try
            {
                rowStride = checked((width * bytesPerPixel + 3) & ~3);
                pixelSize = checked(rowStride * height);
            }
            catch (OverflowException exception)
            {
                throw new InvalidDataException($"invalid BMP dimensions: {path}", exception);
            }

            if (pixelOffset < 0 || pixelOffset > data.Length ||
                data.Length - pixelOffset < pixelSize)
            {
                throw new InvalidDataException($"short BMP pixel data: {path}");
            }

            C3Rgba32[]? palette = bitsPerPixel == 8 ? ReadPalette(data, dibSize, pixelOffset, path) : null;
            C3Rgba32[] pixels = new C3Rgba32[checked(width * height)];
            for (int storedRow = 0; storedRow < height; storedRow++)
            {
                int destinationY = origin == C3BitmapOrigin.TopLeft
                    ? storedHeight > 0 ? height - 1 - storedRow : storedRow
                    : storedHeight > 0 ? storedRow : height - 1 - storedRow;
                int source = pixelOffset + storedRow * rowStride;
                int destination = destinationY * width;
                for (int x = 0; x < width; x++)
                {
                    if (palette != null)
                    {
                        byte index = data[source++];
                        if (index >= palette.Length)
                        {
                            throw new InvalidDataException($"invalid BMP palette index {index}: {path}");
                        }

                        pixels[destination + x] = palette[index];
                        continue;
                    }

                    byte blue = data[source++];
                    byte green = data[source++];
                    byte red = data[source++];
                    byte alpha = bitsPerPixel == 32 ? data[source++] : byte.MaxValue;
                    pixels[destination + x] = new C3Rgba32(red, green, blue, alpha);
                }
            }

            return new C3DecodedBitmap(width, height, bitsPerPixel, pixels);
        }

        private static C3Rgba32[] ReadPalette(byte[] data, int dibSize, int pixelOffset, string path)
        {
            uint colorsUsed = ReadUInt32(data, 46);
            uint count = colorsUsed == 0 ? 256 : colorsUsed;
            long start = 14L + dibSize;
            if (count > 256 || start + count * 4L > pixelOffset)
            {
                throw new InvalidDataException($"invalid BMP palette: {path}");
            }

            C3Rgba32[] palette = new C3Rgba32[count];
            for (int i = 0; i < palette.Length; i++)
            {
                int entry = (int)start + i * 4;
                palette[i] = new C3Rgba32(data[entry + 2], data[entry + 1], data[entry], byte.MaxValue);
            }

            return palette;
        }

        private static ushort ReadUInt16(byte[] data, int offset)
        {
            return (ushort)(data[offset] | (data[offset + 1] << 8));
        }

        private static uint ReadUInt32(byte[] data, int offset)
        {
            return (uint)(data[offset] |
                (data[offset + 1] << 8) |
                (data[offset + 2] << 16) |
                (data[offset + 3] << 24));
        }

        private static int ReadInt32(byte[] data, int offset)
        {
            return unchecked((int)ReadUInt32(data, offset));
        }
    }
}
