// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using C3Assets;

namespace C3Terrain
{
    // Everything the terrain's palettes are built from.
    [C3LuaRecord(Columns = true)]
    internal struct C3TerrainRow
    {
        public C3TerrainPresetRow[] Presets;
        public C3TerrainTileBlockRow[] Blocks;
        public C3TerrainMaterialRow[] Materials;
        public C3TerrainAlphaRow[] Alphas;
    }

    // A season's palette: its tile blocks by name, in palette order.
    [C3LuaRecord(Columns = true)]
    internal struct C3TerrainPresetRow
    {
        public string SetName;
        public int DefaultIndex;
        public string[] Blocks;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3TerrainMaterialRow
    {
        public string Name;
        public C3AssetPath Texture;
        public string AlphaTextureName;
        // A cliff tile: it shows only where the ground is as steep as its
        // block's angle, else its palette's default.
        public bool Steep;
        // The editor paints it with its brush.
        public bool Paintable;
    }

    // The alpha texture tile materials blend with, by its name.
    [C3LuaRecord(Columns = true)]
    internal struct C3TerrainAlphaRow
    {
        public string Name;
        public C3AssetPath Texture;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3TerrainTileBlockRow
    {
        public static C3TerrainTileBlockRow Default => new()
        {
            Rows = 8,
            Columns = 8,
            AlphaTileSize = 64,
            AlphaRows = 4,
            AlphaColumns = 8,
            TileXOffset = 0.1f,
            TileYOffset = 0.2f
        };

        public string TileBlockName { get; set; }

        public int Rows { get; set; }

        public int Columns { get; set; }

        public int AlphaTileSize { get; set; }

        public int AlphaRows { get; set; }

        public int AlphaColumns { get; set; }

        public float TileXOffset { get; set; }

        public float TileYOffset { get; set; }

        public float AngleX { get; set; }

        public float AngleZ { get; set; }
    }
}
