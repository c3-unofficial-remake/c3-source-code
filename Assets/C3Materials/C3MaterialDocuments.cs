// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Assets;
using UnityEngine;

namespace C3Materials
{
    internal enum C3MaterialBlendMode
    {
        Opaque,
        AlphaTest50,
        AlphaTest100,
        Transparency,
        Additive
    }

    internal enum C3MaterialFaceCulling
    {
        BufferDefault,
        Cull,
        NoCull
    }

    internal enum C3MaterialTextureFormat
    {
        Default,
        Rgba,
        Alpha
    }

    internal enum C3TextureMinFilter
    {
        Linear,
        Nearest,
        LinearMipmapLinear,
        LinearMipmapNearest,
        NearestMipmapLinear,
        NearestMipmapNearest
    }

    internal enum C3TextureMagFilter
    {
        Linear,
        Nearest
    }

    internal enum C3TextureWrap
    {
        Both,
        None
    }

    internal enum C3TextureFilteringQuality
    {
        Isotropic,
        Anisotropic16x
    }

    internal readonly struct C3TextureAsset
    {
    }

    // A material that is only its texture and how to sample it.
    [C3Lua.C3LuaRecord(Columns = true)]
    internal struct C3TextureMaterialRow
    {
        public string Name;
        public C3AssetRef<C3TextureAsset> Texture;
        public C3TextureMinFilter MinFilter;
        public C3TextureMagFilter MagFilter;
        public C3TextureWrap TextureWrap;
        public C3TextureFilteringQuality FilteringQuality;

        public readonly FilterMode FilterMode => MinFilter switch
        {
            C3TextureMinFilter.LinearMipmapLinear or C3TextureMinFilter.NearestMipmapLinear => FilterMode.Trilinear,
            C3TextureMinFilter.Nearest or C3TextureMinFilter.NearestMipmapNearest
                when MagFilter == C3TextureMagFilter.Nearest => FilterMode.Point,
            _ => FilterMode.Bilinear
        };
    }

}
