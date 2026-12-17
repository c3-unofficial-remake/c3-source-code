// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Materials;
using C3Lua;
using C3Assets;

namespace C3UI.Assets
{
    // A building hotkey of the base game: the building's own part of its
    // name, its default key's name, empty for none, and the group whose
    // binding it shares.
    [C3LuaRecord(Columns = true)]
    internal struct C3BuildingHotkeyRow
    {
        public string Building;
        public string Key;
        public string? Group;
    }

    // The HUD's textures by name and its materials: a rectangle of one.
    [C3LuaRecord(Columns = true)]
    internal struct C3HudRow
    {
        public C3UiTextureRow[] Textures;
        public C3UiMaterialRow[] Materials;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3UiTextureRow
    {
        public string LibTextureName { get; set; }

        public C3AssetRef<C3TextureAsset> Image { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3UiMaterialRow
    {
        public string Name { get; set; }

        public string TextureName { get; set; }

        public C3UiTextureCoordinatesRow Coordinates { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3UiTextureCoordinatesRow
    {
        public float ImageWidth { get; set; }

        public float ImageHeight { get; set; }

        public float X { get; set; }

        public float Y { get; set; }

        public float Width { get; set; }

        public float Height { get; set; }
    }
}
