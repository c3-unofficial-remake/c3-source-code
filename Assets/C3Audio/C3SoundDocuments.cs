// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Lua;
using C3Assets;

namespace C3Audio
{
    // A sound of one of the game's sound libraries.
    [C3LuaRecord(Columns = true)]
    internal struct C3SoundRow
    {
        public string Library;
        public string Name;
        // The bus it mixes on.
        public C3AudioBus Bus;
        public C3AssetPath Path;
        public int DefPriority;
        public float DefVolume;
        public int DefFrequency;
        public int DefRandomOffset;
    }

    // A sound the interface plays by what it is for.
    [C3LuaRecord(Columns = true)]
    internal struct C3NamedSoundRow
    {
        public string Name;
        public string Sound;
    }
}
