// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Lua;

namespace C3Clouds
{
    [C3LuaRecord(Columns = true)]
    internal struct C3CloudPresetRow
    {
        public string? MaterialName { get; set; }

        public float MinimumHeight { get; set; }

        public float MaximumHeight { get; set; }

        public float MinimumWidth { get; set; }

        public float MaximumWidth { get; set; }

        public int MinimumWeather { get; set; }

        public int MaximumWeather { get; set; }

        public float MinimumUpHeight { get; set; }

        public float MaximumUpHeight { get; set; }

        public int Season { get; set; }
        public int Priority { get; set; }

        public float BillboardFactor { get; set; }

        public float SpeedFactor { get; set; }
    }
}
