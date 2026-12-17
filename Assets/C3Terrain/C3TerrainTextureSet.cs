// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Assets;
using StbImageSharp;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Terrain
{
    internal sealed class C3TerrainTextureSet
    {
        private const uint DdsMagic = 0x20534444;
        private const uint Dxt1FourCc = 0x31545844;
        private const uint Dxt5FourCc = 0x35545844;
        internal const string NullAlphaTextureName = "alphanull";
        // Terrain vertices carry slices as bytes, with this value for no alpha.
        internal const int NoAlphaSlice = byte.MaxValue;

        private C3TerrainTextureSet(
            Texture2DArray diffuseTextures,
            Texture2DArray alphaTextures,
            int[] diffuseIndices,
            int[] alphaIndices)
        {
            DiffuseTextures = diffuseTextures;
            AlphaTextures = alphaTextures;
            DiffuseIndices = diffuseIndices;
            AlphaIndices = alphaIndices;
        }

        public Texture2DArray DiffuseTextures { get; }

        public Texture2DArray AlphaTextures { get; }

        public int[] DiffuseIndices { get; }

        public int[] AlphaIndices { get; }

        public static async ValueTask<C3TerrainTextureSet> CreateAsync(
            C3SettingsValues settings,
            C3Assets.C3AssetSet assets,
            C3TerrainMaterialRegistry registry,
            IReadOnlyCollection<int> usedMaterialIndices,
            C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            int[] diffuseIndices = new int[registry.Palette.Count];
            int[] alphaIndices = new int[registry.Palette.Count];
            // Deposits can introduce a transparent tile after the map loads.
            // Its lookup must clip even when no texture was needed at load time.
            for (int index = 0; index < registry.Palette.Count; index++)
                if (registry.Palette[index].AlphaTextureName.Equals(NullAlphaTextureName, StringComparison.OrdinalIgnoreCase))
                    alphaIndices[index] = -1;
            List<string> diffusePaths = new();
            List<string> alphaPaths = new();
            Dictionary<string, int> diffuseSlices = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> alphaSlices = new(StringComparer.OrdinalIgnoreCase);

            List<int> sortedMaterialIndices = new(usedMaterialIndices);
            sortedMaterialIndices.Sort();
            foreach (int materialIndex in sortedMaterialIndices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                C3TerrainMaterial material = registry.Palette[materialIndex];
                string diffusePath = assets.File(material.DiffuseTexturePath);
                if (!diffuseSlices.TryGetValue(diffusePath, out int diffuseSlice))
                {
                    diffuseSlice = diffusePaths.Count;
                    diffuseSlices.Add(diffusePath, diffuseSlice);
                    diffusePaths.Add(diffusePath);
                }

                string alphaPath = assets.File(registry.AlphaTexturePaths[material.AlphaTextureName]);
                if (!alphaSlices.TryGetValue(alphaPath, out int alphaSlice))
                {
                    alphaSlice = alphaPaths.Count;
                    alphaSlices.Add(alphaPath, alphaSlice);
                    alphaPaths.Add(alphaPath);
                }

                diffuseIndices[materialIndex] = diffuseSlice;
                // The alpha0a/b/c tiles use alphanull (data/terrain/tiles/tiles.mat,
                // an all-zero alpha in ref/reftilealpha.mat): the terrain is transparent
                // there and objects such as mines supply the ground.
                alphaIndices[materialIndex] = material.AlphaTextureName.Equals(
                    NullAlphaTextureName, StringComparison.OrdinalIgnoreCase) ? -1 : alphaSlice;
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            if (diffusePaths.Count > byte.MaxValue + 1 || alphaPaths.Count > NoAlphaSlice)
            {
                throw new InvalidDataException(
                    $"Terrain uses {diffusePaths.Count} diffuse and {alphaPaths.Count} alpha textures; " +
                    $"at most {byte.MaxValue + 1} and {NoAlphaSlice} fit the terrain vertex format");
            }

            List<Texture2D>? diffuseSources = null;
            List<Texture2D>? alphaSources = null;
            Texture2DArray? diffuseTextures = null;
            Texture2DArray? alphaTextures = null;
            try
            {
                diffuseSources = await LoadTexturesAsync(
                    diffusePaths,
                    LoadDds,
                    budget,
                    cancellationToken);
                alphaSources = await LoadTexturesAsync(
                    alphaPaths,
                    LoadBitmap,
                    budget,
                    cancellationToken);
                diffuseTextures = await BuildArrayAsync(
                    diffuseSources,
                    "C3 Terrain Diffuse Textures",
                    mipChain: true,
                    linear: true,
                    FilterMode.Bilinear,
                    settings.TextureMipOffset,
                    settings.TextureFiltering,
                    budget,
                    cancellationToken);
                alphaTextures = await BuildArrayAsync(
                    alphaSources,
                    "C3 Terrain Alpha Textures",
                    mipChain: false,
                    linear: true,
                    FilterMode.Point,
                    0,
                    settings.TextureFiltering,
                    budget,
                    cancellationToken);

                return new C3TerrainTextureSet(
                    diffuseTextures,
                    alphaTextures,
                    diffuseIndices,
                    alphaIndices);
            }
            catch
            {
                C3GeneratedObject.Destroy(diffuseTextures);
                C3GeneratedObject.Destroy(alphaTextures);
                throw;
            }
            finally
            {
                if (diffuseSources != null)
                {
                    foreach (Texture2D source in diffuseSources)
                    {
                        C3GeneratedObject.Destroy(source);
                    }
                }

                if (alphaSources != null)
                {
                    foreach (Texture2D source in alphaSources)
                    {
                        C3GeneratedObject.Destroy(source);
                    }
                }
            }
        }

        public void MarkGenerated()
        {
            C3GeneratedObject.Mark(DiffuseTextures);
            C3GeneratedObject.Mark(AlphaTextures);
        }

        public void Destroy()
        {
            C3GeneratedObject.Destroy(DiffuseTextures);
            C3GeneratedObject.Destroy(AlphaTextures);
        }

        private static async ValueTask<List<Texture2D>> LoadTexturesAsync(
            IReadOnlyList<string> paths,
            Func<string, Texture2D> load,
            C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            List<Texture2D> textures = new(paths.Count);
            try
            {
                foreach (string path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(path))
                    {
                        throw new FileNotFoundException(
                            "Cossacks 3 terrain texture was not found",
                            path);
                    }

                    textures.Add(load(path));
                    if (budget != null)
                    {
                        await budget.YieldIfExceededAsync(cancellationToken);
                    }
                }

                return textures;
            }
            catch
            {
                foreach (Texture2D texture in textures)
                {
                    C3GeneratedObject.Destroy(texture);
                }

                throw;
            }
        }

        // A DXT5 block's colour half as a DXT1 block: DXT5 always reads it
        // with four colours, DXT1 only while its first endpoint is the
        // greater, so a block in the other order swaps its endpoints and the
        // indices that name them.
        internal static void Dxt5Colours(byte[] source, int offset, byte[] target, int blocks)
        {
            for (int block = 0; block < blocks; block++)
            {
                int from = offset + block * 16 + 8, to = block * 8;
                Buffer.BlockCopy(source, from, target, to, 8);
                ushort first = (ushort)(target[to] | target[to + 1] << 8);
                ushort second = (ushort)(target[to + 2] | target[to + 3] << 8);
                if (first > second) continue;
                if (first == second)
                {
                    for (int index = 4; index < 8; index++) target[to + index] = 0;
                    continue;
                }

                (target[to], target[to + 1], target[to + 2], target[to + 3]) =
                    (target[to + 2], target[to + 3], target[to], target[to + 1]);
                // 0 and 1 trade places, as do 2 and 3: the low bit of every index flips.
                for (int index = 4; index < 8; index++) target[to + index] ^= 0x55;
            }
        }

        internal static Texture2D LoadDds(string path)
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.DXT1))
            {
                throw new NotSupportedException("This graphics device cannot load DXT1 terrain textures");
            }

            byte[] file = File.ReadAllBytes(path);
            if (file.Length < 128)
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
            int mipCount = Math.Max(1, reader.ReadInt32());
            reader.BaseStream.Position = 76;
            if (reader.ReadUInt32() != 32)
            {
                throw InvalidTexture(path, "invalid DDS pixel format header");
            }

            reader.BaseStream.Position = 84;
            uint fourCc = reader.ReadUInt32();
            // A mod's DXT5 texture draws as DXT1 from its colour blocks: the
            // terrain's diffuse array is DXT1 and takes no alpha.
            bool dxt5 = fourCc == Dxt5FourCc;
            if (fourCc != Dxt1FourCc && !dxt5)
            {
                throw InvalidTexture(path, "only DXT1 and DXT5 DDS textures are supported");
            }

            if (width <= 0 || height <= 0)
            {
                throw InvalidTexture(path, $"invalid dimensions {width}x{height}");
            }

            int maximumMips = 1 + (int)Math.Floor(Math.Log(Math.Max(width, height), 2));
            if (mipCount > maximumMips) throw InvalidTexture(path, "invalid DDS mip count");
            int blocks = 0;
            for (int mip = 0; mip < mipCount; mip++)
                blocks = checked(blocks + ((Math.Max(1, width >> mip) + 3) / 4) * ((Math.Max(1, height >> mip) + 3) / 4));
            int dataLength = checked(blocks * 8);
            if (file.Length < 128 + (long)blocks * (dxt5 ? 16 : 8))
            {
                throw InvalidTexture(path, "DDS mip chain is truncated");
            }

            byte[] data = new byte[dataLength];
            if (dxt5) Dxt5Colours(file, 128, data, blocks);
            else Buffer.BlockCopy(file, 128, data, 0, dataLength);
            Texture2D texture = new(width, height, TextureFormat.DXT1, mipCount, linear: true)
            {
                name = Path.GetFileNameWithoutExtension(path),
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Point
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

        private static Texture2D LoadBitmap(string path)
        {
            StbImage.stbi_set_flip_vertically_on_load_thread(1);
            ImageResult image;
            using (FileStream stream = File.OpenRead(path))
            {
                image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
            }

            Texture2D texture = new(
                image.Width,
                image.Height,
                TextureFormat.RGBA32,
                mipChain: false,
                linear: true)
            {
                name = Path.GetFileNameWithoutExtension(path),
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Point
            };
            try
            {
                texture.LoadRawTextureData(image.Data);
                texture.Apply(updateMipmaps: false, makeNoLongerReadable: false);
                return texture;
            }
            catch
            {
                C3GeneratedObject.Destroy(texture);
                throw;
            }
        }

        private static async ValueTask<Texture2DArray> BuildArrayAsync(
            IReadOnlyList<Texture2D> sources,
            string name,
            bool mipChain,
            bool linear,
            FilterMode filterMode,
            int mipOffset,
            C3TextureFiltering filtering,
            C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            if (sources.Count == 0)
            {
                throw new InvalidDataException($"No source textures were found for {name}");
            }

            int width = 1;
            int height = 1;
            foreach (Texture2D source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                width = Math.Max(width, source.width);
                height = Math.Max(height, source.height);
                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            if (mipChain)
            {
                width = Math.Max(4, width >> mipOffset);
                height = Math.Max(4, height >> mipOffset);
            }

            if (mipChain)
                return await BuildCompressedArrayAsync(sources, name, width, height, linear,
                    filtering, budget, cancellationToken);

            // Only alpha masks take this path, and the shader reads their red channel.
            Texture2DArray array = new(
                width,
                height,
                sources.Count,
                TextureFormat.R8,
                mipChain,
                linear)
            {
                name = name,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = filterMode,
                anisoLevel = filterMode == FilterMode.Point ? 1 : 16
            };

            try
            {
                for (int slice = 0; slice < sources.Count; slice++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    array.SetPixels32(
                        await ReadPixelsAsync(
                            sources[slice],
                            width,
                            height,
                            linear,
                            budget,
                            cancellationToken),
                        slice,
                        0);
                    if (budget != null)
                    {
                        await budget.YieldIfExceededAsync(cancellationToken);
                    }
                }

                array.Apply(updateMipmaps: mipChain, makeNoLongerReadable: true);
                return array;
            }
            catch
            {
                C3GeneratedObject.Destroy(array);
                throw;
            }
        }

        private static async ValueTask<Texture2DArray> BuildCompressedArrayAsync(
            IReadOnlyList<Texture2D> sources, string name, int width, int height, bool linear,
            C3TextureFiltering filtering, C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            Texture2DArray array = new(width, height, sources.Count, TextureFormat.DXT1,
                mipChain: true, linear) { name = name, wrapMode = TextureWrapMode.Repeat };
            try
            {
                // Upload allocation before GPU copies. Applying afterwards would overwrite the copies.
                array.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                for (int slice = 0; slice < sources.Count; slice++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Texture2D source = sources[slice];
                    int firstMip = 0;
                    while (firstMip < source.mipmapCount &&
                        (Math.Max(1, source.width >> firstMip) != width ||
                         Math.Max(1, source.height >> firstMip) != height)) firstMip++;
                    Texture2D? resized = null;
                    try
                    {
                        if (firstMip + array.mipmapCount > source.mipmapCount)
                        {
                            // Partial overrides can mix original and HD dimensions in one array.
                            resized = new Texture2D(width, height, TextureFormat.RGB24, true, linear);
                            resized.SetPixels32(await ReadPixelsAsync(source, width, height, linear,
                                budget, cancellationToken));
                            resized.Apply(updateMipmaps: true, makeNoLongerReadable: false);
                            resized.Compress(highQuality: true);
                            source = resized;
                            firstMip = 0;
                        }
                        for (int mip = 0; mip < array.mipmapCount; mip++)
                            Graphics.CopyTexture(source, 0, firstMip + mip, array, slice, mip);
                    }
                    finally { C3GeneratedObject.Destroy(resized); }
                    if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
                }
                C3Rendering.C3GraphicsSettings.ApplyTextureFiltering(array, filtering);
                return array;
            }
            catch
            {
                C3GeneratedObject.Destroy(array);
                throw;
            }
        }

        private static async ValueTask<Color32[]> ReadPixelsAsync(
            Texture2D source,
            int width,
            int height,
            bool linear,
            C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            RenderTexture? previous = RenderTexture.active;
            RenderTexture temporary = RenderTexture.GetTemporary(
                width,
                height,
                0,
                RenderTextureFormat.ARGB32,
                linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB);
            try
            {
                Graphics.Blit(source, temporary);
                if (SystemInfo.supportsAsyncGPUReadback)
                {
                    AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(
                        temporary,
                        mipIndex: 0,
                        TextureFormat.RGBA32);
                    if (budget == null)
                    {
                        request.WaitForCompletion();
                    }
                    else
                    {
                        while (!request.done)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await budget.YieldAsync(cancellationToken);
                        }
                    }

                    if (request.hasError)
                    {
                        throw new InvalidOperationException(
                            $"Could not read terrain texture {source.name} from the GPU.");
                    }

                    NativeArray<Color32> data = request.GetData<Color32>();
                    return data.ToArray();
                }

                RenderTexture.active = temporary;
                Texture2D readable = new(
                    width,
                    height,
                    TextureFormat.RGBA32,
                    mipChain: false,
                    linear);
                try
                {
                    readable.ReadPixels(
                        new Rect(0f, 0f, width, height),
                        0,
                        0,
                        recalculateMipMaps: false);
                    readable.Apply(
                        updateMipmaps: false,
                        makeNoLongerReadable: false);
                    return readable.GetPixels32();
                }
                finally
                {
                    C3GeneratedObject.Destroy(readable);
                }
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(temporary);
            }
        }

        private static InvalidDataException InvalidTexture(string path, string message)
        {
            return new InvalidDataException($"Invalid Cossacks 3 texture {path}: {message}");
        }
    }
}
