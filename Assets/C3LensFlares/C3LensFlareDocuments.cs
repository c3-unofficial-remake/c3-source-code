// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Materials;
using C3Lua;
using C3Assets;

namespace C3LensFlares
{
    [C3LuaRecord(Columns = true)]
    internal struct C3LensFlareRow
    {
        // The configuration a map names the flare by.
        public string Key { get; set; }
        public string Error { get; set; }
        public C3LensFlareImageRow Glow { get; set; }

        public C3LensFlareImageRow GlowSecondary { get; set; }

        public C3LensFlareImageRow Rays { get; set; }

        public C3LensFlareImageRow Ring { get; set; }

        public C3LensFlareImageRow GeneratedSecondary { get; set; }

        public C3LensFlareImageRow Secondary0 { get; set; }

        public C3LensFlareImageRow Secondary1 { get; set; }

        public C3LensFlareImageRow Secondary2 { get; set; }

        public C3LensFlareImageRow Secondary3 { get; set; }

        public C3LensFlareImageRow Secondary4 { get; set; }

        public C3LensFlareImageRow Secondary5 { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3LensFlareImageRow
    {
        public C3AssetRef<C3TextureAsset> Image { get; set; }

        public float Brightness { get; set; }

        public float Gamma { get; set; }

        public bool Disabled { get; set; }
    }
}
