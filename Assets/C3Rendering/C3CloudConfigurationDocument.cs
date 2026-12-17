// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Materials;
using C3Lua;

namespace C3Rendering
{
    [C3LuaRecord(Columns = true)]
    internal struct C3CloudConfigurationRow
    {
        public bool Visible { get; set; }

        public bool Active { get; set; }

        public float Horizon { get; set; }

        public float Height { get; set; }

        public float SpeedFactor { get; set; }

        public C3TextureMaterialRow[] Materials { get; set; }

        public C3Clouds.C3CloudPresetRow[] Presets { get; set; }

        public IReadOnlyList<int> CloudCounts { get; set; }

        public IReadOnlyList<float> DeltaCreateTimes { get; set; }
    }
}
