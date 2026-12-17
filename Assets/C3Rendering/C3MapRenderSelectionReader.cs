// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Rendering
{
    public readonly struct C3MapRenderSelection
    {
        public C3MapRenderSelection(int colorTableIndex, int postEffectIndex)
        {
            ColorTableIndex = colorTableIndex;
            PostEffectIndex = postEffectIndex;
        }

        public int ColorTableIndex { get; }
        public int PostEffectIndex { get; }

        // A generated map's look by its season (0 summer, 1 autumn,
        // 2 winter, 3 spring, 4 desert): winter and the desert have their
        // own; autumn and spring light as summer until a package brings theirs.
        public static C3MapRenderSelection ForGenerated(int season) => season switch
        {
            0 or 1 or 3 => new C3MapRenderSelection(1, 0),
            2 => new C3MapRenderSelection(7, 1),
            4 => new C3MapRenderSelection(8, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(season))
        };
    }

}
