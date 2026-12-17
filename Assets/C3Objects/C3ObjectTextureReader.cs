// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;
using Unity.Profiling;

namespace C3Objects
{
    internal static class C3ObjectTextureReader
    {
        private const uint DdsMagic = 0x20534444;
        private const uint Dxt1FourCc = 0x31545844;
        private const uint Dxt3FourCc = 0x33545844;
        private const uint Dxt5FourCc = 0x35545844;
        private const int MinimumParallelDecodeBlockCount = 1_024;
        private static readonly ParallelOptions DecodeParallelism = new()
        {
            MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount)
        };
        private static readonly ProfilerMarker DecodeMarker = new(
            "C3.Objects.Texture.Decode");
        private static readonly ProfilerMarker RealizeMarker = new(
            "C3.Objects.Texture.Realize");

        public static Texture2D Read(C3SettingsValues settings, string path, C3ObjectMaterialDefinition material)
        {
            return Read(
                settings,
                path,
                material.WrapMode,
                material.FilterMode,
                material.IgnoreDdsDetailLevel);
        }

        public static Texture2D Read(
            C3SettingsValues settings,
            string path,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            bool ignoreDetailLevel)
        {
            C3DecodedObjectTexture decoded = Decode(
                path,
                wrapMode,
                filterMode,
                ignoreDetailLevel,
                settings.TextureMipOffset,
                SystemInfo.SupportsTextureFormat(TextureFormat.DXT1),
                SystemInfo.SupportsTextureFormat(TextureFormat.DXT5),
                CancellationToken.None,
                null);
            return Realize(decoded, settings);
        }

        public static ValueTask<C3DecodedObjectTexture> ReadAsync(
            C3SettingsValues settings,
            string path,
            C3ObjectMaterialDefinition material,
            CancellationToken cancellationToken, SemaphoreSlim? workers = null, C3LoadProgress? progress = null)
        {
            return DecodeAsync(
                settings,
                path,
                material.WrapMode,
                material.FilterMode,
                material.IgnoreDdsDetailLevel,
                cancellationToken, workers, progress);
        }

        public static async ValueTask<Texture2D> ReadAsync(
            C3SettingsValues settings,
            string path,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            bool ignoreDetailLevel,
            C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            C3DecodedObjectTexture decoded = await DecodeAsync(
                settings,
                path,
                wrapMode,
                filterMode,
                ignoreDetailLevel,
                cancellationToken,
                progress: budget.Progress);
            await budget.YieldIfExceededAsync(cancellationToken);
            return Realize(decoded, settings, budget.Progress);
        }

        internal static ValueTask<C3DecodedObjectTexture> DecodeAsync(
            C3SettingsValues settings,
            string path,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            bool ignoreDetailLevel,
            CancellationToken cancellationToken, SemaphoreSlim? workers = null, C3LoadProgress? progress = null)
        {
            int mipOffset = settings.TextureMipOffset;
            bool supportsDxt1 = SystemInfo.SupportsTextureFormat(
                TextureFormat.DXT1);
            bool supportsDxt5 = SystemInfo.SupportsTextureFormat(
                TextureFormat.DXT5);
            return new ValueTask<C3DecodedObjectTexture>(Task.Run(async () =>
            {
                if (workers != null) await workers.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using var marker = DecodeMarker.Auto();
                    return Decode(
                        path,
                        wrapMode,
                        filterMode,
                        ignoreDetailLevel,
                        mipOffset,
                        supportsDxt1,
                        supportsDxt5,
                        cancellationToken,
                        progress);
                }
                finally { workers?.Release(); }
            }, cancellationToken));
        }

        public static Texture2D Realize(C3DecodedObjectTexture source, C3SettingsValues settings,
            C3LoadProgress? progress = null)
        {
            using var timing = C3LoadProfiler.Measure(progress, "preload/Unity texture creation");
            using var marker = RealizeMarker.Auto();
            return source.Realize(settings.TextureFiltering);
        }

        private static C3DecodedObjectTexture Decode(
            string path,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            bool ignoreDetailLevel,
            int textureMipOffset,
            bool supportsDxt1,
            bool supportsDxt5,
            CancellationToken cancellationToken,
            C3LoadProgress? progress)
        {
            using var timing = C3LoadProfiler.Measure(progress, "preload/worker texture decode");
            cancellationToken.ThrowIfCancellationRequested();
            using FileStream stream = File.OpenRead(path);
            if (stream.Length < 128)
            {
                throw InvalidTexture(path, "file is shorter than the DDS header");
            }

            using BinaryReader reader = new(stream);
            if (reader.ReadUInt32() != DdsMagic || reader.ReadUInt32() != 124)
            {
                throw InvalidTexture(path, "invalid DDS header");
            }

            reader.BaseStream.Position = 12;
            int height = reader.ReadInt32();
            int width = reader.ReadInt32();
            reader.BaseStream.Position = 28;
            int mipCount = Math.Max(reader.ReadInt32(), 1);
            reader.BaseStream.Position = 76;
            if (reader.ReadUInt32() != 32)
            {
                throw InvalidTexture(path, "invalid DDS pixel format header");
            }

            reader.BaseStream.Position = 84;
            uint fourCc = reader.ReadUInt32();
            if (width <= 0 || height <= 0)
            {
                throw InvalidTexture(path, $"invalid dimensions {width}x{height}");
            }

            return fourCc switch
            {
                Dxt1FourCc => DecodeCompressed(
                    stream,
                    path,
                    width,
                    height,
                    TextureFormat.DXT1,
                    mipCount,
                    8,
                    ignoreDetailLevel,
                    textureMipOffset,
                    supportsDxt1,
                    wrapMode,
                    filterMode,
                    cancellationToken),
                Dxt5FourCc => DecodeDxt5(
                    stream,
                    path,
                    width,
                    height,
                    mipCount,
                    ignoreDetailLevel,
                    textureMipOffset,
                    supportsDxt5,
                    wrapMode,
                    filterMode,
                    cancellationToken),
                Dxt3FourCc => DecodeDxt3(
                    stream,
                    path,
                    width,
                    height,
                    mipCount,
                    ignoreDetailLevel,
                    textureMipOffset,
                    wrapMode,
                    filterMode,
                    cancellationToken),
                _ => throw InvalidTexture(path, $"unsupported DDS FourCC 0x{fourCc:x8}")
            };
        }

        public static Texture2D CreateWhite()
        {
            Texture2D texture = new(1, 1, TextureFormat.RGBA32, mipChain: false, linear: true)
            {
                name = "C3 White",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear
            };
            texture.SetPixel(0, 0, Color.white);
            texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            return texture;
        }

        private static C3DecodedObjectTexture DecodeCompressed(
            FileStream stream,
            string path,
            int width,
            int height,
            TextureFormat format,
            int mipCount,
            int bytesPerBlock,
            bool ignoreDetailLevel,
            int textureMipOffset,
            bool supported,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            CancellationToken cancellationToken)
        {
            if (!supported)
            {
                throw new NotSupportedException(
                    $"This graphics device cannot load {format} Cossacks textures");
            }

            int fullMipCount = 1;
            int mipWidth = width;
            int mipHeight = height;
            while (mipWidth > 1 || mipHeight > 1)
            {
                mipWidth = Math.Max(mipWidth / 2, 1);
                mipHeight = Math.Max(mipHeight / 2, 1);
                fullMipCount++;
            }

            if (mipCount != 1 && mipCount != fullMipCount)
            {
                throw InvalidTexture(
                    path,
                    $"unsupported partial mip chain {mipCount}/{fullMipCount}");
            }

            int dataLength = 0;
            mipWidth = width;
            mipHeight = height;
            for (int mip = 0; mip < mipCount; mip++)
            {
                dataLength = checked(
                    dataLength +
                    Math.Max((mipWidth + 3) / 4, 1) *
                    Math.Max((mipHeight + 3) / 4, 1) *
                    bytesPerBlock);
                mipWidth = Math.Max(mipWidth / 2, 1);
                mipHeight = Math.Max(mipHeight / 2, 1);
            }

            if (stream.Length < 128L + dataLength)
            {
                throw InvalidTexture(path, "DDS mip chain is truncated");
            }

            int offset = 128;
            int detail = ignoreDetailLevel
                ? 0
                : Math.Min(textureMipOffset, mipCount - 1);
            for (int mip = 0; mip < detail; mip++)
            {
                int skipped = Math.Max((width + 3) / 4, 1) * Math.Max((height + 3) / 4, 1) * bytesPerBlock;
                offset += skipped;
                dataLength -= skipped;
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            mipCount -= detail;
            byte[] data = ReadFileRange(
                stream,
                path,
                offset,
                dataLength,
                cancellationToken);
            return C3DecodedObjectTexture.Compressed(
                path,
                width,
                height,
                format,
                mipCount > 1,
                data,
                wrapMode,
                filterMode);
        }

        private static C3DecodedObjectTexture DecodeDxt3(
            FileStream stream,
            string path,
            int width,
            int height,
            int mipCount,
            bool ignoreDetailLevel,
            int textureMipOffset,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            CancellationToken cancellationToken)
        {
            int offset = 128;
            int detail = ignoreDetailLevel
                ? 0
                : Math.Min(textureMipOffset, mipCount - 1);
            for (int mip = 0; mip < detail; mip++)
            {
                offset = checked(offset + Math.Max((width + 3) / 4, 1) * Math.Max((height + 3) / 4, 1) * 16);
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }
            int blocksWide = (width + 3) / 4;
            int blocksHigh = (height + 3) / 4;
            int dataLength = checked(blocksWide * blocksHigh * 16);
            if (stream.Length < (long)offset + dataLength)
            {
                throw InvalidTexture(path, "DDS base mip is truncated");
            }

            Color32[] pixels = new Color32[checked(width * height)];
            byte[] data = ReadFileRange(
                stream,
                path,
                offset,
                dataLength,
                cancellationToken);
            DecodeDxt3Blocks(
                data,
                pixels,
                width,
                height,
                blocksWide,
                blocksHigh,
                cancellationToken);
            return C3DecodedObjectTexture.Pixels(
                path,
                width,
                height,
                pixels,
                wrapMode,
                filterMode);
        }

        private static C3DecodedObjectTexture DecodeDxt5(
            FileStream stream,
            string path,
            int width,
            int height,
            int mipCount,
            bool ignoreDetailLevel,
            int textureMipOffset,
            bool supportsDxt5,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            CancellationToken cancellationToken)
        {
            int fullMipCount = 1;
            int mipWidth = width;
            int mipHeight = height;
            while (mipWidth > 1 || mipHeight > 1)
            {
                mipWidth = Math.Max(mipWidth / 2, 1);
                mipHeight = Math.Max(mipHeight / 2, 1);
                fullMipCount++;
            }

            if (mipCount != 1 && mipCount != fullMipCount)
            {
                throw InvalidTexture(
                    path,
                    $"unsupported partial mip chain {mipCount}/{fullMipCount}");
            }

            int sourceOffset = 128;
            int sourceMip = 0;
            int sourceWidth = width;
            int sourceHeight = height;
            int detailLevel = ignoreDetailLevel
                ? 0
                : Math.Min(textureMipOffset, mipCount - 1);
            while (sourceMip < detailLevel)
            {
                sourceOffset = checked(
                    sourceOffset +
                    Math.Max((sourceWidth + 3) / 4, 1) *
                    Math.Max((sourceHeight + 3) / 4, 1) *
                    16);
                sourceWidth = Math.Max(sourceWidth / 2, 1);
                sourceHeight = Math.Max(sourceHeight / 2, 1);
                sourceMip++;
            }

            int remainingMipCount = mipCount - sourceMip;
            int dataLength = 0;
            mipWidth = sourceWidth;
            mipHeight = sourceHeight;
            for (int mip = 0; mip < remainingMipCount; mip++)
            {
                dataLength = checked(
                    dataLength +
                    Math.Max((mipWidth + 3) / 4, 1) *
                    Math.Max((mipHeight + 3) / 4, 1) *
                    16);
                mipWidth = Math.Max(mipWidth / 2, 1);
                mipHeight = Math.Max(mipHeight / 2, 1);
            }

            if (stream.Length < (long)sourceOffset + dataLength)
            {
                throw InvalidTexture(
                    path,
                    $"DDS mip chain is truncated at mip {sourceMip} " +
                    $"({sourceWidth}x{sourceHeight})");
            }

            if (!supportsDxt5 ||
                sourceWidth % 4 != 0 ||
                sourceHeight % 4 != 0)
            {
                return DecodeDxt5Pixels(
                    stream,
                    path,
                    sourceOffset,
                    sourceWidth,
                    sourceHeight,
                    wrapMode,
                    filterMode,
                    cancellationToken);
            }

            byte[] data = ReadFileRange(
                stream,
                path,
                sourceOffset,
                dataLength,
                cancellationToken);
            return C3DecodedObjectTexture.Compressed(
                path,
                sourceWidth,
                sourceHeight,
                TextureFormat.DXT5,
                remainingMipCount > 1,
                data,
                wrapMode,
                filterMode);
        }

        private static C3DecodedObjectTexture DecodeDxt5Pixels(
            FileStream stream,
            string path,
            int sourceOffset,
            int width,
            int height,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            CancellationToken cancellationToken)
        {
            int blocksWide = (width + 3) / 4;
            int blocksHigh = (height + 3) / 4;
            int dataLength = checked(blocksWide * blocksHigh * 16);
            Color32[] pixels = new Color32[checked(width * height)];
            byte[] data = ReadFileRange(
                stream,
                path,
                sourceOffset,
                dataLength,
                cancellationToken);
            DecodeDxt5Blocks(
                data,
                pixels,
                width,
                height,
                blocksWide,
                blocksHigh,
                cancellationToken);
            return C3DecodedObjectTexture.Pixels(
                path,
                width,
                height,
                pixels,
                wrapMode,
                filterMode);
        }

        private static void DecodeDxt3Blocks(
            byte[] data,
            Color32[] pixels,
            int width,
            int height,
            int blocksWide,
            int blocksHigh,
            CancellationToken cancellationToken)
        {
            if (checked(blocksWide * blocksHigh) < MinimumParallelDecodeBlockCount)
            {
                for (int blockY = 0; blockY < blocksHigh; blockY++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DecodeDxt3Row(data, pixels, width, height, blocksWide, blockY);
                }

                return;
            }

            Parallel.For(0, blocksHigh, DecodeOptions(cancellationToken), blockY =>
            {
                DecodeDxt3Row(data, pixels, width, height, blocksWide, blockY);
            });
        }

        private static void DecodeDxt5Blocks(
            byte[] data,
            Color32[] pixels,
            int width,
            int height,
            int blocksWide,
            int blocksHigh,
            CancellationToken cancellationToken)
        {
            if (checked(blocksWide * blocksHigh) < MinimumParallelDecodeBlockCount)
            {
                for (int blockY = 0; blockY < blocksHigh; blockY++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DecodeDxt5Row(data, pixels, width, height, blocksWide, blockY);
                }

                return;
            }

            Parallel.For(0, blocksHigh, DecodeOptions(cancellationToken), blockY =>
            {
                DecodeDxt5Row(data, pixels, width, height, blocksWide, blockY);
            });
        }

        private static ParallelOptions DecodeOptions(
            CancellationToken cancellationToken)
        {
            return new ParallelOptions
            {
                MaxDegreeOfParallelism = DecodeParallelism.MaxDegreeOfParallelism,
                CancellationToken = cancellationToken
            };
        }

        private static void DecodeDxt3Row(
            byte[] data,
            Color32[] pixels,
            int width,
            int height,
            int blocksWide,
            int blockY)
        {
            int blockOffset = blockY * blocksWide * 16;
            for (int blockX = 0; blockX < blocksWide; blockX++)
            {
                DecodeDxt3Block(
                    data,
                    blockOffset,
                    pixels,
                    width,
                    height,
                    blockX * 4,
                    blockY * 4);
                blockOffset += 16;
            }
        }

        private static void DecodeDxt5Row(
            byte[] data,
            Color32[] pixels,
            int width,
            int height,
            int blocksWide,
            int blockY)
        {
            int blockOffset = blockY * blocksWide * 16;
            for (int blockX = 0; blockX < blocksWide; blockX++)
            {
                DecodeDxt5Block(
                    data,
                    blockOffset,
                    pixels,
                    width,
                    height,
                    blockX * 4,
                    blockY * 4);
                blockOffset += 16;
            }
        }

        private static void DecodeDxt3Block(
            byte[] source,
            int offset,
            Color32[] destination,
            int width,
            int height,
            int startX,
            int startY)
        {
            ulong alphaBits = BitConverter.ToUInt64(source, offset);
            ushort color0Value = BitConverter.ToUInt16(source, offset + 8);
            ushort color1Value = BitConverter.ToUInt16(source, offset + 10);
            uint colorBits = BitConverter.ToUInt32(source, offset + 12);
            Color32 color0 = DecodeRgb565(color0Value);
            Color32 color1 = DecodeRgb565(color1Value);
            Span<Color32> colors = stackalloc Color32[4];
            colors[0] = color0;
            colors[1] = color1;
            colors[2] = Interpolate(color0, color1, 2, 1);
            colors[3] = Interpolate(color0, color1, 1, 2);

            for (int pixel = 0; pixel < 16; pixel++)
            {
                int x = startX + pixel % 4;
                int y = startY + pixel / 4;
                if (x >= width || y >= height)
                {
                    continue;
                }

                Color32 color = colors[(int)((colorBits >> (pixel * 2)) & 0x3)];
                color.a = (byte)(((alphaBits >> (pixel * 4)) & 0xf) * 17);
                destination[y * width + x] = color;
            }
        }

        private static void DecodeDxt5Block(
            byte[] source,
            int offset,
            Color32[] destination,
            int width,
            int height,
            int startX,
            int startY)
        {
            byte alpha0 = source[offset];
            byte alpha1 = source[offset + 1];
            Span<byte> alphas = stackalloc byte[8];
            alphas[0] = alpha0;
            alphas[1] = alpha1;
            if (alpha0 > alpha1)
            {
                for (int index = 1; index <= 6; index++)
                {
                    alphas[index + 1] = (byte)(
                        (alpha0 * (7 - index) + alpha1 * index) / 7);
                }
            }
            else
            {
                for (int index = 1; index <= 4; index++)
                {
                    alphas[index + 1] = (byte)(
                        (alpha0 * (5 - index) + alpha1 * index) / 5);
                }

                alphas[6] = 0;
                alphas[7] = byte.MaxValue;
            }

            ulong alphaBits = 0;
            for (int index = 0; index < 6; index++)
            {
                alphaBits |= (ulong)source[offset + 2 + index] << (index * 8);
            }

            ushort color0Value = BitConverter.ToUInt16(source, offset + 8);
            ushort color1Value = BitConverter.ToUInt16(source, offset + 10);
            uint colorBits = BitConverter.ToUInt32(source, offset + 12);
            Color32 color0 = DecodeRgb565(color0Value);
            Color32 color1 = DecodeRgb565(color1Value);
            Span<Color32> colors = stackalloc Color32[4];
            colors[0] = color0;
            colors[1] = color1;
            colors[2] = Interpolate(color0, color1, 2, 1);
            colors[3] = Interpolate(color0, color1, 1, 2);

            for (int pixel = 0; pixel < 16; pixel++)
            {
                int x = startX + pixel % 4;
                int y = startY + pixel / 4;
                if (x >= width || y >= height)
                {
                    continue;
                }

                Color32 color = colors[(int)((colorBits >> (pixel * 2)) & 0x3)];
                color.a = alphas[(int)((alphaBits >> (pixel * 3)) & 0x7)];
                destination[y * width + x] = color;
            }
        }

        private static Color32 DecodeRgb565(ushort value)
        {
            int red = (value >> 11) & 0x1f;
            int green = (value >> 5) & 0x3f;
            int blue = value & 0x1f;
            return new Color32(
                (byte)((red << 3) | (red >> 2)),
                (byte)((green << 2) | (green >> 4)),
                (byte)((blue << 3) | (blue >> 2)),
                byte.MaxValue);
        }

        private static Color32 Interpolate(
            Color32 first,
            Color32 second,
            int firstWeight,
            int secondWeight)
        {
            int divisor = firstWeight + secondWeight;
            return new Color32(
                (byte)((first.r * firstWeight + second.r * secondWeight) / divisor),
                (byte)((first.g * firstWeight + second.g * secondWeight) / divisor),
                (byte)((first.b * firstWeight + second.b * secondWeight) / divisor),
                byte.MaxValue);
        }

        private static byte[] ReadFileRange(
            FileStream stream,
            string path,
            int offset,
            int length,
            CancellationToken cancellationToken)
        {
            byte[] data = new byte[length];
            stream.Position = offset;
            int read = 0;
            while (read < data.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int received = stream.Read(data, read, data.Length - read);
                if (received == 0)
                {
                    throw InvalidTexture(path, "DDS payload is truncated");
                }

                read += received;
            }

            return data;
        }

        private static InvalidDataException InvalidTexture(string path, string message)
        {
            return new InvalidDataException(
                $"Invalid Cossacks texture {Path.GetFileName(path)}: {message}");
        }
    }

    internal sealed class C3DecodedObjectTexture
    {
        private readonly byte[]? compressedData;
        private readonly Color32[]? pixels;

        private C3DecodedObjectTexture(
            string path,
            int width,
            int height,
            TextureFormat format,
            bool mipChain,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            byte[] sourceCompressedData)
        {
            Path = path;
            Width = width;
            Height = height;
            Format = format;
            MipChain = mipChain;
            WrapMode = wrapMode;
            FilterMode = filterMode;
            compressedData = sourceCompressedData;
        }

        private C3DecodedObjectTexture(
            string path,
            int width,
            int height,
            TextureWrapMode wrapMode,
            FilterMode filterMode,
            Color32[] sourcePixels)
        {
            Path = path;
            Width = width;
            Height = height;
            Format = TextureFormat.RGBA32;
            MipChain = true;
            WrapMode = wrapMode;
            FilterMode = filterMode;
            pixels = sourcePixels;
        }

        public string Path { get; }
        public int Width { get; }
        public int Height { get; }
        public TextureFormat Format { get; }
        public bool MipChain { get; }
        public TextureWrapMode WrapMode { get; }
        public FilterMode FilterMode { get; }

        public static C3DecodedObjectTexture Compressed(
            string path,
            int width,
            int height,
            TextureFormat format,
            bool mipChain,
            byte[] data,
            TextureWrapMode wrapMode,
            FilterMode filterMode)
        {
            return new C3DecodedObjectTexture(
                path,
                width,
                height,
                format,
                mipChain,
                wrapMode,
                filterMode,
                data);
        }

        public static C3DecodedObjectTexture Pixels(
            string path,
            int width,
            int height,
            Color32[] data,
            TextureWrapMode wrapMode,
            FilterMode filterMode)
        {
            return new C3DecodedObjectTexture(
                path,
                width,
                height,
                wrapMode,
                filterMode,
                data);
        }

        public Texture2D Realize(C3TextureFiltering filtering)
        {
            Texture2D texture = new(
                Width,
                Height,
                Format,
                MipChain,
                linear: true);
            try
            {
                if (compressedData != null)
                {
                    texture.LoadRawTextureData(compressedData);
                    texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                }
                else if (pixels != null)
                {
                    texture.SetPixels32(pixels);
                    texture.Apply(updateMipmaps: true, makeNoLongerReadable: true);
                }
                else
                {
                    throw new InvalidOperationException(
                        "Decoded texture has no payload.");
                }

                texture.name = System.IO.Path.GetFileNameWithoutExtension(Path);
                texture.wrapMode = WrapMode;
                texture.filterMode = FilterMode;
                texture.anisoLevel = FilterMode == FilterMode.Point ? 1 : 16;
                C3Rendering.C3GraphicsSettings.ApplyTextureFiltering(texture, filtering);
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
