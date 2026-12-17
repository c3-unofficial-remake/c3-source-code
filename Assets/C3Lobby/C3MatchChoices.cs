// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;

namespace C3Lobby
{
    // Labels of match settings by value, the presets' (C3MatchPresets); the
    // room's options (C3RoomOptions) and the room list share them.
    public static class C3MatchChoices
    {
        // The fields a list of rooms or saves names a generated map by,
        // where its generator has them: the shape and the size.
        public const string TerrainType = C3MatchPresets.ShapeField, MapSize = "size";

        // A row's label; '?' for a value these presets lack.
        public static string Label<T>(C3PresetList<T> list, string id) where T : C3MatchPreset => list.Find(id)?.Label ?? "?";

        // The label of a map's value of one of its generator's fields; '?'
        // where these presets have no such generator, field or value.
        public static string Label(C3MatchPresets presets, C3MapGenerator.MapParameters map, string field)
        {
            string label = presets.Label(map.Values, field);
            return label.Length == 0 ? "?" : label;
        }
    }
}
