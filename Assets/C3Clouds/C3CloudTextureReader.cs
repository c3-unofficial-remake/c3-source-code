// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Runtime;
using UnityEngine;

namespace C3Clouds
{
    internal static class C3CloudTextureReader
    {
        private const uint DdsMagic = 0x20534444;
        private const uint Dxt5FourCc = 0x35545844;
        private const int HeaderSize = 128;

        public static Texture2D Read(
            string path,
            C3CloudMaterialDefinition definition)
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.DXT5))
            {
                throw new NotSupportedException(
                    "This graphics device cannot load DXT5 Cossacks cloud textures");
            }

            byte[] file = File.ReadAllBytes(path);
            if (file.Length < HeaderSize)
            {
                throw InvalidTexture(path, "file is shorter than the DDS header");
            }

            using BinaryReader reader = new(new MemoryStream(file, writable: false));
            if (reader.ReadUInt32() != DdsMagic || reader.ReadUInt32() != 124)
            {
                throw InvalidTexture(path, "invalid DDS header");
            }

            reader.BaseStream.Position = 12;
            int height = reader.ReadInt32();
            int width = reader.ReadInt32();
            reader.BaseStream.Position = 28;
            int mipCount = reader.ReadInt32();
            reader.BaseStream.Position = 76;
            if (reader.ReadUInt32() != 32)
            {
                throw InvalidTexture(path, "invalid DDS pixel format header");
            }

            reader.BaseStream.Position = 84;
            uint fourCc = reader.ReadUInt32();
            if (width <= 0 || height <= 0 || mipCount <= 0)
            {
                throw InvalidTexture(
                    path,
                    $"invalid dimensions or mip count {width}x{height}, {mipCount}");
            }

            if (fourCc != Dxt5FourCc)
            {
                throw InvalidTexture(path, $"unsupported DDS FourCC 0x{fourCc:x8}");
            }

            int dataLength = 0;
            int mipWidth = width;
            int mipHeight = height;
            for (int level = 0; level < mipCount; level++)
            {
                dataLength = checked(
                    dataLength +
                    Math.Max((mipWidth + 3) / 4, 1) *
                    Math.Max((mipHeight + 3) / 4, 1) * 16);
                mipWidth = Math.Max(mipWidth / 2, 1);
                mipHeight = Math.Max(mipHeight / 2, 1);
            }

            if (file.Length - HeaderSize != dataLength ||
                mipWidth != 1 ||
                mipHeight != 1)
            {
                throw InvalidTexture(path, "DDS mip chain has an unexpected size");
            }

            byte[] data = new byte[dataLength];
            Buffer.BlockCopy(file, HeaderSize, data, 0, dataLength);
            Texture2D texture = new(
                width,
                height,
                TextureFormat.DXT5,
                mipChain: true,
                linear: true)
            {
                name = definition.Name,
                filterMode = definition.FilterMode,
                wrapMode = definition.WrapMode,
                anisoLevel = 1
            };
            try
            {
                texture.LoadRawTextureData(data);
                texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                return texture;
            }
            catch
            {
                C3GeneratedObject.Destroy(texture);
                throw;
            }
        }

        private static InvalidDataException InvalidTexture(
            string path,
            string message)
        {
            return new InvalidDataException(
                $"Invalid Cossacks cloud texture {Path.GetFileName(path)}: {message}");
        }
    }
}
