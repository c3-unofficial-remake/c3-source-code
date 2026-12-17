// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;

namespace C3Presentation
{
    // What a spectator's view keys choose.
    internal static class C3SpectatorViewKeys
    {
        // Alt+N and numpad N: the N-th country that plays, in slot order,
        // whatever slots it holds. Null past the last: the view stays.
        public static PlayerSlotId? Country(IReadOnlyList<PlayerSlotId> playing, int number) =>
            number >= 1 && number <= playing.Count ? playing[number - 1] : null;

        // Ctrl+F: the fog off, or back on, over the same watched country.
        public static (PlayerSlotId Watched, bool FogHidden) ToggleFog(PlayerSlotId watched, bool fogHidden) =>
            (watched, !fogHidden);

        // Alt+`: everyone, which draws no fog.
        public static PlayerSlotId Everyone => default;
    }
}
