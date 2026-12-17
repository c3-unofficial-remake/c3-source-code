// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Lua;

namespace C3Decals
{
    [C3LuaRecord(Columns = true)]
    internal struct C3DecalRow
    {
        public string Name { get; set; }
        public float Width { get; set; }
        public float Height { get; set; }

        public string MaterialName { get; set; }

        public string SummerMaterialName { get; set; }

        public string AutumnMaterialName { get; set; }

        public string WinterMaterialName { get; set; }

        public string SpringMaterialName { get; set; }
    }
}
