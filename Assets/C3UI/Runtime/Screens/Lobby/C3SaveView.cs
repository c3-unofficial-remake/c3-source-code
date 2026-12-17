// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using C3World;

namespace C3UI.Screens.Lobby
{
    // Custom Game previews a save with it too.
    // The room's save's minimap terrain, its countries' colours, and what
    // this player's seat sees of it with the Full preview (null: nothing
    // yet).
    public sealed class C3SaveView
    {
        internal C3SaveView(C3SaveTerrain shown, IReadOnlyList<C3SavedCountry> countries, C3SavePreview? seen)
        {
            Terrain = shown.Image;
            Meta = new C3MatchMeta
            {
                map = new C3MatchMap { width = shown.MapWidth, height = shown.MapHeight },
                players = countries.Select(country => new C3MatchFilePlayer
                {
                    slot = (int)country.Slot.Value, color = country.Color
                }).ToArray()
            };
            Seen = seen;
        }

        internal byte[] Terrain { get; }
        internal C3MatchMeta Meta { get; }
        internal C3SavePreview? Seen { get; }
    }
}
