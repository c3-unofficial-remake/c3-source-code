// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Materials;
using C3Lua;

namespace C3Water
{
    [C3LuaRecord(Columns = true)]
    internal struct C3WaterLibraryRow
    {
        public IReadOnlyList<C3WaterRow>? Waters { get; set; }

        public IReadOnlyList<C3TextureMaterialRow>? Materials { get; set; }

        public int DefaultWaterIndex { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3WaterRow
    {
        public string Name { get; set; }

        public float MaxDepth { get; set; }

        public float MinDepth { get; set; }

        public float MaxAlpha { get; set; }

        public float HdrMultiplier { get; set; }

        public float TexScaleS { get; set; }

        public float TexScaleT { get; set; }

        public float Speed { get; set; }

        public float Offset { get; set; }

        public bool HeightMapEnable { get; set; }

        public string? DiffuseMapLibMaterialName { get; set; }
        public string? NormalMapLibMaterialName { get; set; }
    }
}
